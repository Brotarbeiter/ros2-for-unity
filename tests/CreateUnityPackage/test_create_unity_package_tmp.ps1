# Copyright (c) 2026 Jianbin Liu.
#
# Regression tests for the temporary Unity project used by create_unity_package.ps1.
# A fake Unity batch shim records the project paths it is asked to create and open,
# so no Unity installation or licence is needed.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$scriptUnderTest = Join-Path $repoRoot 'create_unity_package.ps1'
$tempParent = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$work = Join-Path $tempParent ("r2fu_pkg_test_" + [Guid]::NewGuid().ToString('N'))
$unityVersion = '6000.0.1f1'
$fakeUnity = Join-Path $work "editors\$unityVersion\Editor\Unity.cmd"
$unityLog = Join-Path $work 'unity.log'
$packageLog = Join-Path $work 'package.log'
$packageFile = 'Ros2ForUnity_jazzy_windows_x86_64.unitypackage'
$shellExe = (Get-Process -Id $PID).Path
$failures = 0

function Report-Case {
    param(
        [string]$Name,
        [bool]$Passed
    )
    if ($Passed) {
        Write-Host "PASS $Name"
    } else {
        Write-Host "FAIL $Name" -ForegroundColor Red
        if (Test-Path -LiteralPath $unityLog) {
            Get-Content -LiteralPath $unityLog | ForEach-Object { Write-Host "  [unity] $_" }
        }
        if (Test-Path -LiteralPath $packageLog) {
            Get-Content -LiteralPath $packageLog | ForEach-Object { Write-Host "  [pkg]   $_" }
        }
        $script:failures++
    }
}

function Invoke-PackageScript {
    param(
        [string]$TmpRoot,
        [string]$OutputDir,
        [string]$Scenario = 'success'
    )
    New-Item -ItemType Directory -Force -Path $TmpRoot | Out-Null
    Set-Content -LiteralPath $unityLog -Value '' -Encoding ASCII

    $prevTemp = $env:TEMP
    $prevTmp = $env:TMP
    $prevFakeLog = $env:FAKE_UNITY_LOG
    $prevScenario = $env:FAKE_UNITY_SCENARIO
    try {
        $env:TEMP = $TmpRoot
        $env:TMP = $TmpRoot
        $env:FAKE_UNITY_LOG = $unityLog
        $env:FAKE_UNITY_SCENARIO = $Scenario

        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = & $shellExe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptUnderTest `
                -unity_path $fakeUnity `
                -input_asset (Join-Path $work 'asset\Ros2ForUnity') `
                -output_dir $OutputDir `
                -distro 'jazzy' 2>&1
            $exitCode = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $prevEap
        }
        ($output | Out-String) | Set-Content -LiteralPath $packageLog -Encoding UTF8
        return ($exitCode -eq 0)
    } finally {
        $env:TEMP = $prevTemp
        $env:TMP = $prevTmp
        if ($null -eq $prevFakeLog) { Remove-Item Env:FAKE_UNITY_LOG -ErrorAction SilentlyContinue } else { $env:FAKE_UNITY_LOG = $prevFakeLog }
        if ($null -eq $prevScenario) { Remove-Item Env:FAKE_UNITY_SCENARIO -ErrorAction SilentlyContinue } else { $env:FAKE_UNITY_SCENARIO = $prevScenario }
    }
}

function Get-ExportedProjectPath {
    if (-not (Test-Path -LiteralPath $unityLog)) {
        return $null
    }
    foreach ($line in (Get-Content -LiteralPath $unityLog)) {
        if ($line -match '^export\s+(.+)$') {
            return $Matches[1].Trim()
        }
    }
    return $null
}

function Get-CreatedProjectPath {
    if (-not (Test-Path -LiteralPath $unityLog)) {
        return $null
    }
    foreach ($line in (Get-Content -LiteralPath $unityLog)) {
        if ($line -match '^create\s+(.+)$') {
            return $Matches[1].Trim()
        }
    }
    return $null
}

function Test-PackageChecksum {
    param([string]$OutputDir)
    $pkgPath = Join-Path $OutputDir $packageFile
    $hashPath = "$pkgPath.sha256.txt"
    if (-not (Test-Path -LiteralPath $pkgPath -PathType Leaf) -or -not (Test-Path -LiteralPath $hashPath -PathType Leaf)) {
        return $false
    }
    if ((Get-Item -LiteralPath $pkgPath).Length -le 0) {
        return $false
    }
    $expectedHash = (Get-FileHash -LiteralPath $pkgPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $recorded = (Get-Content -LiteralPath $hashPath -Raw).Trim()
    return ($recorded -eq "$expectedHash  $packageFile")
}

try {
    $childMajor = (& $shellExe -NoProfile -NonInteractive -Command '$PSVersionTable.PSVersion.Major').Trim()
    if ($childMajor -ne $PSVersionTable.PSVersion.Major.ToString()) {
        throw "Child PowerShell engine mismatch: parent=$($PSVersionTable.PSVersion.Major) child=$childMajor ($shellExe)"
    }
    Write-Host "Testing create_unity_package.ps1 with PowerShell $($PSVersionTable.PSVersion) ($shellExe)"

    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $fakeUnity) | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $work 'asset\Ros2ForUnity\Plugins') | Out-Null
    Set-Content -LiteralPath (Join-Path $work 'asset\Ros2ForUnity\Plugins\plugin.txt') -Value 'stub' -Encoding ASCII

    $fakeUnityContent = @'
@echo off
if "%~1"=="-version" goto :version
if "%~1"=="-createProject" goto :create
if "%~1"=="-projectPath" goto :export
echo unexpected arguments: %* 1>&2
exit /b 2

:version
echo 6000.0.1f1
exit /b 0

:create
set "PROJECT=%~2"
mkdir "%PROJECT%\ProjectSettings" 2>nul
mkdir "%PROJECT%\Assets" 2>nul
>>"%FAKE_UNITY_LOG%" echo create %PROJECT%
echo fake Unity create %FAKE_UNITY_SCENARIO%
if "%FAKE_UNITY_SCENARIO%"=="create-failure" exit /b 1
>"%PROJECT%\ProjectSettings\ProjectVersion.txt" echo m_EditorVersion: 6000.0.1f1
exit /b 0

:export
set "PROJECT=%~2"
set "OUTPUT=%~5"
>>"%FAKE_UNITY_LOG%" echo export %PROJECT%
if exist "%PROJECT%\Packages\attacker.json" (
  >>"%FAKE_UNITY_LOG%" echo opened a project with foreign Packages
)
echo fake Unity export %FAKE_UNITY_SCENARIO%
if "%FAKE_UNITY_SCENARIO%"=="export-failure" exit /b 1
if "%FAKE_UNITY_SCENARIO%"=="missing-package" exit /b 0
if "%FAKE_UNITY_SCENARIO%"=="empty-package" (
  type nul >"%OUTPUT%"
  exit /b 0
)
>"%OUTPUT%" echo fake-unitypackage-payload
exit /b 0
'@
    Set-Content -LiteralPath $fakeUnity -Value $fakeUnityContent -Encoding ASCII

    # Case 1: A pre-created project at the old predictable path must be neither opened nor modified.
    $tmpRoot = Join-Path $work 'tmp-precreated'
    $legacy = Join-Path $tmpRoot "ros2cs_unity_project\$unityVersion"
    New-Item -ItemType Directory -Force -Path (Join-Path $legacy 'ProjectSettings'), (Join-Path $legacy 'Packages'), (Join-Path $legacy 'Assets') | Out-Null
    Set-Content -LiteralPath (Join-Path $legacy 'ProjectSettings\ProjectVersion.txt') -Value "m_EditorVersion: $unityVersion" -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $legacy 'Packages\attacker.json') -Value '{}' -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $legacy 'Assets\keep.txt') -Value 'keep' -Encoding ASCII

    $ok = $false
    if (Invoke-PackageScript -TmpRoot $tmpRoot -OutputDir (Join-Path $work 'out1')) {
        $project = Get-ExportedProjectPath
        $unityLogText = Get-Content -LiteralPath $unityLog -Raw
        if ($project -and
            ($project -ne $legacy) -and
            (Test-Path -LiteralPath (Join-Path $legacy 'Assets\keep.txt') -PathType Leaf) -and
            (-not (Test-Path -LiteralPath (Join-Path $legacy 'Assets\Ros2ForUnity'))) -and
            ($unityLogText -notmatch 'foreign Packages')) {
            $ok = $true
        }
    }
    Report-Case -Name 'pre-created predictable project is ignored' -Passed $ok

    # Case 2: A directory junction at the old path must not redirect Assets cleanup into another project.
    $tmpRoot = Join-Path $work 'tmp-junction'
    $victim = Join-Path $work 'victim-project'
    $legacyParent = Join-Path $tmpRoot 'ros2cs_unity_project'
    $legacyLink = Join-Path $legacyParent $unityVersion
    New-Item -ItemType Directory -Force -Path (Join-Path $victim 'ProjectSettings'), (Join-Path $victim 'Assets'), $legacyParent | Out-Null
    Set-Content -LiteralPath (Join-Path $victim 'ProjectSettings\ProjectVersion.txt') -Value "m_EditorVersion: $unityVersion" -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $victim 'Assets\keep.txt') -Value 'keep' -Encoding ASCII
    New-Item -ItemType Junction -Path $legacyLink -Target $victim | Out-Null

    $ok = $false
    if (Invoke-PackageScript -TmpRoot $tmpRoot -OutputDir (Join-Path $work 'out2')) {
        $project = Get-ExportedProjectPath
        if ($project -and
            ($project -ne $legacyLink) -and
            (Test-Path -LiteralPath (Join-Path $victim 'Assets\keep.txt') -PathType Leaf)) {
            $ok = $true
        }
    }
    Report-Case -Name 'junction at the predictable path is not followed' -Passed $ok

    # Case 3: Failure scenarios preserve the temporary project and Unity log, and write no checksum.
    $failureCases = @(
        @{ Scenario = 'create-failure';  Stage = 'create'; ExpectedError = 'Unity project creation failed' },
        @{ Scenario = 'export-failure';  Stage = 'export'; ExpectedError = 'Unity package export failed' },
        @{ Scenario = 'missing-package'; Stage = 'export'; ExpectedError = 'output package was not created' },
        @{ Scenario = 'empty-package';   Stage = 'export'; ExpectedError = 'Unity output package is empty' }
    )
    foreach ($fc in $failureCases) {
        $tmpRoot = Join-Path $work ("tmp-" + $fc.Scenario)
        $outDir = Join-Path $work ("out-" + $fc.Scenario)
        $ok = $false
        if (-not (Invoke-PackageScript -TmpRoot $tmpRoot -OutputDir $outDir -Scenario $fc.Scenario)) {
            $project = Get-CreatedProjectPath
            $pkgLogText = Get-Content -LiteralPath $packageLog -Raw
            $logMatches = @(Get-ChildItem -Path $tmpRoot -Filter ("{0}_{1}.log" -f $fc.Stage, $unityVersion) -Recurse -File -ErrorAction SilentlyContinue)
            $logHasMarker = $false
            foreach ($lm in $logMatches) {
                if ((Get-Content -LiteralPath $lm.FullName -Raw) -match ("fake Unity " + $fc.Stage + " " + $fc.Scenario)) {
                    $logHasMarker = $true
                }
            }
            if ($project -and
                (Test-Path -LiteralPath (Join-Path $project 'Assets') -PathType Container) -and
                (-not (Test-Path -LiteralPath (Join-Path $outDir "$packageFile.sha256.txt"))) -and
                ($pkgLogText -match [regex]::Escape($fc.ExpectedError)) -and
                $logHasMarker) {
                $ok = $true
            }
        }
        Report-Case -Name ("$($fc.Scenario) preserves the project and Unity log") -Passed $ok
    }

    # Case 4: Each successful run uses a fresh temporary project root and removes it afterwards.
    $tmpRoot = Join-Path $work 'tmp-fresh'
    $outDir = Join-Path $work 'out3'
    $ok = $false
    if (Invoke-PackageScript -TmpRoot $tmpRoot -OutputDir $outDir) {
        $first = Get-ExportedProjectPath
        $firstRoot = if ($first) { Split-Path -Parent $first } else { $null }
        if ($firstRoot -and (-not (Test-Path -LiteralPath $firstRoot)) -and (Test-PackageChecksum -OutputDir $outDir)) {
            if (Invoke-PackageScript -TmpRoot $tmpRoot -OutputDir $outDir) {
                $second = Get-ExportedProjectPath
                $secondRoot = if ($second) { Split-Path -Parent $second } else { $null }
                if ($secondRoot -and ($firstRoot -ne $secondRoot) -and (-not (Test-Path -LiteralPath $secondRoot)) -and (Test-PackageChecksum -OutputDir $outDir)) {
                    $ok = $true
                }
            }
        }
    }
    Report-Case -Name 'each run uses a fresh temporary project and removes it' -Passed $ok
} finally {
    if (Test-Path -LiteralPath $work) {
        # Remove junction before recursive delete so Windows PowerShell 5.1 does not traverse it.
        $junctionPath = Join-Path $work "tmp-junction\ros2cs_unity_project\$unityVersion"
        if (Test-Path -LiteralPath $junctionPath) {
            cmd /c rmdir "$junctionPath" 2>$null | Out-Null
        }
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($failures -ne 0) {
    Write-Error "$failures create_unity_package temporary project test(s) failed"
    exit 1
}
Write-Host "All create_unity_package temporary project tests passed (PowerShell $($PSVersionTable.PSVersion))"
exit 0
