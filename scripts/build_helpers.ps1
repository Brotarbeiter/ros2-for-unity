# Copyright (c) 2026 Jianbin Liu.
#
# Shared helper functions for build.ps1.

function Format-Duration {
    param([Parameter(Mandatory=$true)][TimeSpan]$Elapsed)
    return "{0:mm\:ss\.fff}" -f $Elapsed
}

function Invoke-Timed {
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][scriptblock]$Action
    )

    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        & $Action
    }
    finally {
        $watch.Stop()
        $script:TimingRows.Add([pscustomobject]@{
            Phase = $Name
            Elapsed = $watch.Elapsed
        }) | Out-Null
    }
}

function Write-TimingSummary {
    if ($script:TotalStopwatch.IsRunning) {
        $script:TotalStopwatch.Stop()
    }

    Write-Host ""
    Write-Host "Ros2ForUnity build timing summary:" -ForegroundColor Cyan
    foreach ($row in $script:TimingRows) {
        Write-Host ("  {0,-28} {1}" -f $row.Phase, (Format-Duration $row.Elapsed))
    }
    Write-Host ("  {0,-28} {1}" -f "total", (Format-Duration $script:TotalStopwatch.Elapsed))
}

function Invoke-RobocopyMirror {
    # Mirror the Unity asset tree with robocopy while normalizing robocopy's non-error success codes.
    param(
        [Parameter(Mandatory=$true)][string]$Source,
        [Parameter(Mandatory=$true)][string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source)) {
        throw "robocopy source does not exist: $Source"
    }

    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    $robocopyArgs = @(
        $Source,
        $Destination,
        "/MIR",
        # Eight worker threads keeps local staging fast without overwhelming smaller developer machines.
        "/MT:8",
        # Retry twice with a one-second wait so transient file locks fail quickly during CI/local packaging.
        "/R:2",
        "/W:1",
        "/NP"
    )
    if ($quiet -and -not $console_direct) {
        $robocopyArgs += @("/NFL", "/NDL")
    }

    & robocopy @robocopyArgs
    $robocopyExitCode = $LASTEXITCODE
    # Robocopy uses 0-7 for success / informational outcomes.
    if ($robocopyExitCode -gt 7) {
        throw "robocopy failed from '$Source' to '$Destination' with exit code $robocopyExitCode"
    }
    $global:LASTEXITCODE = 0
}

function Resolve-RequiredCommand {
    # Resolve tool paths early so missing ROS/Python tooling fails before the long colcon build.
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][string]$Hint
    )

    try {
        return (Get-Command $Name -ErrorAction Stop).Source
    } catch {
        throw "Required command '$Name' was not found. $Hint"
    }
}

# Return a stable full path for subst ownership checks without dereferencing a logical drive alias.
function Get-ComparablePath {
    param([Parameter(Mandatory=$true)][string]$Path)

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    if ($fullPath.Length -gt 3) {
        return $fullPath.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
    }
    return $fullPath
}

# Resolve subst.exe lazily so ordinary wrapper-provided builds do not need an extra tool lookup.
function Get-SubstExecutable {
    if ([string]::IsNullOrWhiteSpace($script:SubstExecutable)) {
        $script:SubstExecutable = Resolve-RequiredCommand "subst.exe" "Windows subst.exe is required for transparent long-path builds."
    }
    return $script:SubstExecutable
}

# Return the physical target for one active subst drive, or null when it is not subst-managed.
function Get-SubstDriveTarget {
    param([Parameter(Mandatory=$true)][string]$Drive)

    $normalizedDrive = $Drive.Trim().TrimEnd(':').ToUpperInvariant() + ":"
    $lines = @(& (Get-SubstExecutable) 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "subst.exe could not list active mappings (exit code $LASTEXITCODE)."
    }

    $prefixPattern = [regex]::Escape($normalizedDrive + "\") + ":"
    foreach ($line in $lines) {
        $match = [regex]::Match([string]$line, "^\s*$prefixPattern\s*=>\s*(.+?)\s*$", [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if ($match.Success) {
            return (Get-ComparablePath $match.Groups[1].Value)
        }
    }
    return $null
}

# Create an owned subst mapping only on a currently unused drive letter.
function New-OwnedSubstDrive {
    param(
        [Parameter(Mandatory=$true)][string]$Target,
        [Parameter(Mandatory=$true)][string]$Label
    )

    $fullTarget = Get-ComparablePath $Target
    if (-not (Test-Path -LiteralPath $fullTarget)) {
        throw "$Label subst target does not exist: $fullTarget"
    }

    $substExecutable = Get-SubstExecutable
    foreach ($letter in $script:SubstDriveCandidates) {
        $drive = "$letter`:"
        if ($null -ne (Get-SubstDriveTarget -Drive $drive) -or (Test-Path -LiteralPath "$drive\")) {
            continue
        }

        $output = @(& $substExecutable $drive $fullTarget 2>&1)
        if ($LASTEXITCODE -ne 0) {
            continue
        }

        $actualTarget = Get-SubstDriveTarget -Drive $drive
        if ($null -eq $actualTarget -or (Get-ComparablePath $actualTarget) -ne $fullTarget) {
            throw "$Label subst mapping was not created safely: $drive => $actualTarget"
        }

        $script:SubstMappings.Add([pscustomobject]@{
            drive = $drive
            target = $fullTarget
            label = $Label
        }) | Out-Null
        return "$drive\"
    }

    throw "No unused subst drive is available for $Label."
}

# Remove only subst mappings made by this script and still pointing at the registered target.
function Remove-OwnedSubstDrives {
    foreach ($mapping in @($script:SubstMappings | Sort-Object drive -Descending)) {
        try {
            $actualTarget = Get-SubstDriveTarget -Drive $mapping.drive
            if ($null -eq $actualTarget) {
                continue
            }
            if ((Get-ComparablePath $actualTarget) -ne $mapping.target) {
                Write-Warning "Refusing to remove changed subst mapping '$($mapping.drive)' for '$($mapping.label)'."
                continue
            }

            $output = @(& (Get-SubstExecutable) $mapping.drive "/D" 2>&1)
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Could not remove owned subst mapping '$($mapping.drive)': $($output -join ' ')"
            }
        } catch {
            Write-Warning "Could not inspect owned subst mapping '$($mapping.drive)': $($_.Exception.Message)"
        }
    }
    $script:SubstMappings.Clear()
}

function Resolve-Ros2csParallelWorkers {
    # Keep one colcon package active while this value bounds native compiler jobs inside Ninja.
    if ([string]::IsNullOrWhiteSpace($Env:ROS2CS_PARALLEL_WORKERS)) {
        return [Math]::Max(1, [System.Environment]::ProcessorCount)
    }

    [int]$workers = 0
    if (-not [int]::TryParse($Env:ROS2CS_PARALLEL_WORKERS, [ref]$workers) -or $workers -lt 1) {
        throw "ROS2CS_PARALLEL_WORKERS must be a positive integer when set."
    }
    return $workers
}

function Remove-DirectoryIfPresent {
    param(
        [Parameter(Mandatory=$true)][string]$Path,
        [Parameter(Mandatory=$true)][string]$Description
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw "Refusing to remove empty $Description path."
    }

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $root = [System.IO.Path]::GetPathRoot($fullPath)
    if ([string]::IsNullOrEmpty($root) -or ($fullPath.TrimEnd('\') -eq $root.TrimEnd('\'))) {
        throw "Refusing to remove unsafe $Description path: $fullPath"
    }

    if (Test-Path -LiteralPath $fullPath) {
        Write-Host "Removing ${Description}: $fullPath" -ForegroundColor White
        Remove-Item -LiteralPath $fullPath -Force -Recurse -ErrorAction Stop
    }
}

function Get-PinnedRos2csCommit {
    param([Parameter(Mandatory=$true)][string]$ReposPath)

    $reposText = Get-Content -LiteralPath $ReposPath -Raw
    if ($reposText -match '(?ms)src/ros2cs/:\s*.*?^\s+version:\s*([0-9a-fA-F]{40})\s*$') {
        return $matches[1].ToLowerInvariant()
    }
    throw "Could not find a pinned 40-character ros2cs commit in $ReposPath"
}

function Assert-Ros2csPin {
    param(
        [Parameter(Mandatory=$true)][string]$Ros2csPath,
        [Parameter(Mandatory=$true)][string]$ReposPath,
        [Parameter(Mandatory=$true)][bool]$Strict
    )

    $expectedCommit = Get-PinnedRos2csCommit -ReposPath $ReposPath
    $actualCommit = $null
    try {
        $actualCommit = (& git -C $Ros2csPath rev-parse HEAD 2>$null).Trim().ToLowerInvariant()
    } catch {
        # Handled below with a consistent warning/error message.
    }

    if ([string]::IsNullOrEmpty($actualCommit)) {
        $message = "Could not read src\ros2cs git HEAD; expected ros2cs.repos pin $expectedCommit."
        if ($Strict) { throw $message }
        Write-Warning $message
        return
    }

    if ($actualCommit -ne $expectedCommit) {
        $message = "src\ros2cs HEAD $actualCommit does not match ros2cs.repos pin $expectedCommit."
        if ($Strict) { throw $message }
        Write-Warning $message
    }
}

function Write-LatestColconLogTail {
    param([Parameter(Mandatory=$true)][string]$LogBase)

    if (-not (Test-Path -LiteralPath $LogBase)) {
        return
    }

    $latestLog = Get-ChildItem -LiteralPath $LogBase -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @(".log", ".txt") } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if ($null -eq $latestLog) {
        return
    }

    Write-Warning "Latest colcon log tail: $($latestLog.FullName)"
    Get-Content -LiteralPath $latestLog.FullName -Tail 80 | ForEach-Object {
        Write-Host $_ -ForegroundColor DarkGray
    }
}

function Copy-FileAtomically {
    param(
        [Parameter(Mandatory=$true)][string]$Source,
        [Parameter(Mandatory=$true)][string]$Destination
    )

    $tempPath = "$Destination.tmp.$PID"
    try {
        [System.IO.File]::Copy($Source, $tempPath, $true)
        if (Test-Path -LiteralPath $Destination -PathType Leaf) {
            # Windows PowerShell 5.1 converts $null to "" for .NET string parameters; use [NullString]::Value.
            [System.IO.File]::Replace($tempPath, $Destination, [NullString]::Value)
        } else {
            [System.IO.File]::Move($tempPath, $Destination)
        }
    } finally {
        if (Test-Path -LiteralPath $tempPath -PathType Leaf) {
            Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
        }
    }
}
