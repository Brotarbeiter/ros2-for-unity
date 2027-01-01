# Copyright (c) 2026 Jianbin Liu.
#
# Shared helper functions for deploy_unity_plugins.ps1.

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
    Write-Host "Ros2ForUnity plugin deployment timing summary:" -ForegroundColor Cyan
    foreach ($row in $script:TimingRows) {
        Write-Host ("  {0,-28} {1}" -f $row.Phase, (Format-Duration $row.Elapsed))
    }
    Write-Host ("  {0,-28} {1}" -f "total", (Format-Duration $script:TotalStopwatch.Elapsed))
}

function Get-TestInterfaceNativeFilePattern {
    $role = "[a-z0-9]+(?:_[a-z0-9]+)*"
    $targets = @("${testInterfacePackage}__rosidl_(?:generator|typesupport)_$role")
    $index = Join-Path $installRoot "share\ament_index\resource_index\rosidl_interfaces\$testInterfacePackage"
    $interfaceNames = @(
        if (Test-Path -LiteralPath $index -PathType Leaf) {
            foreach ($entry in Get-Content -LiteralPath $index) {
                if ($entry -cmatch '^(msg|srv)/([A-Za-z][A-Za-z0-9_]*)\.idl$') {
                    $kind = $Matches[1]
                    $name = $Matches[2] -creplace '(.)([A-Z][a-z]+)', '$1_$2'
                    $name = ($name -creplace '([a-z0-9])([A-Z])', '$1_$2').ToLowerInvariant()
                    if ($kind -eq "srv") { $name = "srv_$name" }
                    $name
                }
            }
        }
    )
    $hasInterfaceIndex = $interfaceNames.Count -gt 0
    if (-not $hasInterfaceIndex) {
        $interfaceNames = @("width_probe", "srv_width_service")
    }
    foreach ($name in $interfaceNames) {
        $targets += "${testInterfacePackage}_${name}__rosidl_typesupport_${role}_native"
    }
    $pattern = "^(?:$($targets -join '|'))\.(?:dll|lib|exp|pdb)$"

    if (-not $hasInterfaceIndex) {
        foreach ($directory in @("lib\dotnet", "bin", "standalone", "resources")) {
            $source = Join-Path $installRoot $directory
            if (-not (Test-Path -LiteralPath $source -PathType Container)) { continue }
            $artifact = Get-ChildItem -LiteralPath $source -File |
                Where-Object { $_.Name -like "$testInterfaceAssembly.*" -or $_.Name -match $pattern } |
                Select-Object -First 1
            if ($artifact) {
                throw "Cannot deploy '$($artifact.FullName)' without a usable ROSIDL index at '$index'."
            }
        }
    }
    return $pattern
}

function Copy-FilesWithRobocopy {
    param(
        [Parameter(Mandatory=$true)][string]$Source,
        [Parameter(Mandatory=$true)][string]$Destination,
        [string[]]$Includes = @("*.*"),
        [string[]]$Excludes = @(),
        [string]$ExcludeNamePattern,
        [switch]$ForceOverwrite
    )

    if (-not (Test-Path -LiteralPath $Source)) {
        throw "Copy source directory does not exist: $Source"
    }
    if ($ExcludeNamePattern) {
        $Excludes += @(Get-ChildItem -LiteralPath $Source -File |
            Where-Object { $_.Name -match $ExcludeNamePattern } |
            Select-Object -ExpandProperty Name)
    }
    $robocopyArgs = @($Source, $Destination)
    $robocopyArgs += $Includes
    if ($Excludes.Count -gt 0) {
        $robocopyArgs += "/XF"
        $robocopyArgs += $Excludes
    }
    # Copy retries are deliberately short: CI/local artifact builds should fail fast on persistent locks.
    $robocopyArgs += @("/R:1", "/W:0", "/NP", "/NFL", "/NDL", "/NJH", "/NJS")
    $existingFiles = $null
    if ($ForceOverwrite) {
        $existingFiles = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        if (Test-Path -LiteralPath $Destination -PathType Container) {
            foreach ($destItem in Get-ChildItem -LiteralPath $Destination -File) {
                $null = $existingFiles.Add($destItem.Name)
            }
        }
    }

    & robocopy @robocopyArgs
    $robocopyExitCode = $LASTEXITCODE
    # Robocopy success/informational codes are 0-7.
    if ($robocopyExitCode -gt 7) {
        throw "robocopy failed from '$Source' to '$Destination' with exit code $robocopyExitCode"
    }
    $global:LASTEXITCODE = 0

    if ($ForceOverwrite -and $existingFiles.Count -gt 0) {
        # Robocopy 10.0.19041 skips content overwrites on same-metadata and tweaked-attribute files
        # even with /IS /IT, so overwrite colliding destination files explicitly to preserve precedence.
        foreach ($srcFile in Get-ChildItem -LiteralPath $Source -File) {
            if (-not $existingFiles.Contains($srcFile.Name)) { continue }
            $included = $false
            foreach ($inc in $Includes) {
                if ($inc -eq "*.*" -or $srcFile.Name -like $inc) { $included = $true; break }
            }
            if (-not $included) { continue }
            $excluded = $false
            foreach ($exc in $Excludes) {
                if ($srcFile.Name -like $exc) { $excluded = $true; break }
            }
            if ($excluded) { continue }
            [System.IO.File]::Copy($srcFile.FullName, (Join-Path -Path $Destination -ChildPath $srcFile.Name), $true)
        }
    }
}

# Returns true only when no existing component of Path below Base is a symbolic link or junction.
function Test-NoReparsePointBelow {
    param(
        [Parameter(Mandatory=$true)][string]$Base,
        [Parameter(Mandatory=$true)][string]$Path
    )

    $basePath = [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Base)).TrimEnd('\', '/')
    $current = [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)).TrimEnd('\', '/')
    while (-not [string]::Equals($current, $basePath, [System.StringComparison]::OrdinalIgnoreCase)) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            return $false
        }
        $current = [System.IO.Path]::GetDirectoryName($current)
        if ([string]::IsNullOrEmpty($current)) {
            return $false
        }
    }
    return $true
}

function Remove-DeployedPluginOutputs {
    param(
        [Parameter(Mandatory=$true)][string]$PluginDir,
        [Parameter(Mandatory=$true)][string]$AssetRoot,
        [Parameter(Mandatory=$true)][string]$NativePluginDir,
        [Parameter(Mandatory=$true)][string]$StreamingAssetsShareDestination,
        [Parameter(Mandatory=$true)][string]$LegacyNestedStreamingAssets
    )

    if ((Split-Path -Leaf $PluginDir.TrimEnd('\', '/')) -ne "Plugins") {
        throw "Refusing to delete plugin outputs because '$PluginDir' is not a Plugins directory."
    }

    # Without asset metadata (first build), only the repository staging asset may be cleaned, and only when no
    # link or junction redirects the staging path.
    $sentinel = Join-Path -Path $AssetRoot -ChildPath "metadata_ros2_for_unity.xml"
    $stagingAssetRoot = [System.IO.Path]::GetFullPath((Join-Path -Path $scriptPath -ChildPath "install\asset\Ros2ForUnity"))
    $fullAssetRoot = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $AssetRoot).ProviderPath)
    if (-not (Test-Path -LiteralPath $sentinel -PathType Leaf) -and
        -not ([string]::Equals($fullAssetRoot.TrimEnd('\', '/'), $stagingAssetRoot.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase) -and
              (Test-NoReparsePointBelow -Base $scriptPath -Path $stagingAssetRoot))) {
        throw "Refusing to delete plugin outputs because '$AssetRoot' is not a Ros2ForUnity asset."
    }

    # All targets are derived from the asset's parent, so a link or junction on the asset root or below it would make
    # the deleted paths differ from the validated asset.
    $assetInstallRoot = Split-Path -Parent $AssetRoot
    if (-not (Test-NoReparsePointBelow -Base $assetInstallRoot -Path $NativePluginDir) -or
        -not (Test-NoReparsePointBelow -Base $assetInstallRoot -Path $LegacyNestedStreamingAssets) -or
        -not (Test-NoReparsePointBelow -Base $assetInstallRoot -Path $StreamingAssetsShareDestination)) {
        throw "Refusing to delete plugin outputs because a cleanup target path contains a symbolic link or junction."
    }

    if (Test-Path -LiteralPath $NativePluginDir) {
        Remove-Item -LiteralPath $NativePluginDir -Recurse -Force
    }

    if (Test-Path -LiteralPath $StreamingAssetsShareDestination) {
        Remove-Item -LiteralPath $StreamingAssetsShareDestination -Recurse -Force
    }

    Get-ChildItem -LiteralPath $PluginDir -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -eq ".dll" -or $_.Name -eq "metadata_ros2cs.xml" -or $_.Name -like "$testInterfaceAssembly.*" } |
        Remove-Item -Force
}

function Copy-MetadataFile {
    param(
        [Parameter(Mandatory=$true)][string]$Destination,
        [Parameter(Mandatory=$true)][string]$Description
    )

    $metadataSource = Join-Path -Path $scriptPath -ChildPath "src\Ros2ForUnity\metadata_ros2cs.xml"
    if (-not (Test-Path -LiteralPath $metadataSource)) {
        throw "metadata_ros2cs.xml source file is missing: $metadataSource"
    }

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Copy-Item -LiteralPath $metadataSource -Destination $Destination -Force
    Assert-RequiredFile (Join-Path -Path $Destination -ChildPath "metadata_ros2cs.xml")
    Write-Host "Copied ros2cs metadata to $Description" -ForegroundColor Green
}

function Copy-FilePreservingRelativePath {
    # Copy selected ament-index files without materializing the entire ROS 2 share tree.
    param(
        [Parameter(Mandatory=$true)][string]$SourceRoot,
        [Parameter(Mandatory=$true)][string]$DestinationRoot,
        [Parameter(Mandatory=$true)][string]$RelativePath
    )

    $parts = $RelativePath -split '[\\/]'
    if ($parts[0] -ceq $testInterfacePackage -or
        ($parts.Count -eq 4 -and $parts[0] -ceq "ament_index" -and
         $parts[1] -ceq "resource_index" -and $parts[3] -ceq $testInterfacePackage)) {
        return
    }
    $source = Join-Path -Path $SourceRoot -ChildPath $RelativePath
    if (-not (Test-Path -LiteralPath $source)) {
        return
    }

    $destination = Join-Path -Path $DestinationRoot -ChildPath $RelativePath
    # Keep files already copied from a higher-priority overlay prefix earlier in this deployment.
    if (Test-Path -LiteralPath $destination) {
        return
    }
    $destinationDir = Split-Path -Parent $destination
    New-Item -ItemType Directory -Path $destinationDir -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $destination -Force
}

function Copy-RosRuntimeShareClosure {
    # Deploy the minimum ament-index closure required for ROS 2 runtime discovery inside Unity players.
    param(
        [Parameter(Mandatory=$true)][string]$SourceShare,
        [Parameter(Mandatory=$true)][string]$DestinationShare
    )

    # These package entries cover RMW selection, typesupport lookup, and dynamic type backend discovery.
    $runtimePackages = @(
        "ament_index_cpp",
        "fastcdr",
        "fastdds",
        "foonathan_memory_vendor",
        "rcpputils",
        "rcutils",
        "rcl_logging_interface",
        "rcl_logging_noop",
        "rcl_logging_plugins",
        "rcl_logging_spdlog",
        "rmw",
        "rmw_cyclonedds_cpp",
        "rmw_dds_common",
        "rmw_fastrtps_cpp",
        "rmw_fastrtps_shared_cpp",
        "rmw_implementation",
        "rmw_implementation_cmake",
        "rmw_security_common",
        "rmw_zenoh_cpp",
        "rosidl_buffer_backend",
        "rosidl_dynamic_typesupport",
        "rosidl_dynamic_typesupport_fastrtps",
        "rosidl_runtime_c",
        "rosidl_runtime_cpp",
        "rosidl_typesupport_c",
        "rosidl_typesupport_cpp",
        "rosidl_typesupport_fastrtps_c",
        "rosidl_typesupport_fastrtps_cpp",
        "rosidl_typesupport_introspection_c",
        "rosidl_typesupport_introspection_cpp"
    )
    # Resource indexes are copied package-by-package to avoid pulling large unrelated share directories.
    $resourceIndexes = @(
        "packages",
        "package_run_dependencies",
        "parent_prefix_path",
        "rmw_output_patterns",
        "rmw_output_prefixes",
        "rmw_typesupport",
        "rmw_typesupport_c",
        "rmw_typesupport_cpp",
        "rosidl_typesupport_c",
        "rosidl_typesupport_cpp"
    )

    foreach ($packageName in $runtimePackages) {
        foreach ($resourceIndex in $resourceIndexes) {
            Copy-FilePreservingRelativePath `
                -SourceRoot $SourceShare `
                -DestinationRoot $DestinationShare `
                -RelativePath (Join-Path -Path "ament_index\resource_index\$resourceIndex" -ChildPath $packageName)
        }
    }

    # rmw_zenoh_cpp resolves its session/router config from share\rmw_zenoh_cpp\config at runtime
    # (FastRTPS needs no such file). These live outside ament_index, so copy them explicitly. The
    # copy helper early-returns on missing sources, so distros without rmw_zenoh (Jazzy) are unaffected.
    foreach ($zenohConfig in @(
        "rmw_zenoh_cpp\config\DEFAULT_RMW_ZENOH_SESSION_CONFIG.json5",
        "rmw_zenoh_cpp\config\DEFAULT_RMW_ZENOH_ROUTER_CONFIG.json5"
    )) {
        Copy-FilePreservingRelativePath `
            -SourceRoot $SourceShare `
            -DestinationRoot $DestinationShare `
            -RelativePath $zenohConfig
    }
}

function Assert-RequiredFile {
    param([Parameter(Mandatory=$true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Required deployed file is missing: $Path"
    }
}

function Assert-RequiredFileGlob {
    param(
        [Parameter(Mandatory=$true)][string]$Description,
        [Parameter(Mandatory=$true)][string]$Pattern
    )
    if ($null -eq (Get-ChildItem -Path $Pattern -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
        throw "Required deployed $Description is missing: expected $Pattern"
    }
}

function Assert-RequiredFileGlobAny {
    param(
        [Parameter(Mandatory=$true)][string]$Description,
        [Parameter(Mandatory=$true)][string[]]$Patterns
    )

    foreach ($pattern in $Patterns) {
        if ($null -ne (Get-ChildItem -Path $pattern -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
            return
        }
    }

    throw "Required deployed $Description is missing: expected one of $($Patterns -join ', ')"
}

function Get-RosRuntimeSearchDirs {
    # Respect AMENT_PREFIX_PATH overlay-before-underlay order via Find-RosRootCandidates,
    # then append remaining PATH entries without scrambling priority.
    $candidateDirs = New-Object System.Collections.Generic.List[string]
    $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $addDir = {
        param([string]$Dir)
        if ([string]::IsNullOrWhiteSpace($Dir)) { return }
        $normalized = $Dir.TrimEnd('\', '/')
        if ([string]::IsNullOrEmpty($normalized)) { $normalized = $Dir }
        if ($seen.Add($normalized)) {
            $candidateDirs.Add($normalized) | Out-Null
        }
    }

    foreach ($root in Find-RosRootCandidates) {
        & $addDir (Join-Path -Path $root -ChildPath "bin")
    }
    foreach ($pathDir in ($env:PATH -split [System.IO.Path]::PathSeparator)) {
        & $addDir $pathDir
    }

    return $candidateDirs
}

function Find-RosRuntimeDlls {
    # Locate runtime DLLs in priority order, keeping the first (highest-priority) match per filename.
    param([Parameter(Mandatory=$true)][string]$Pattern)

    $matches = New-Object System.Collections.Generic.List[string]
    $seenNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($dir in Get-RosRuntimeSearchDirs) {
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { continue }
        Get-ChildItem -LiteralPath $dir -Filter $Pattern -File -ErrorAction SilentlyContinue |
            ForEach-Object {
                if ($seenNames.Add($_.Name)) {
                    $matches.Add($_.FullName) | Out-Null
                }
            }
    }

    return $matches
}

function Find-RosRootCandidates {
    # Respect AMENT_PREFIX_PATH overlay-before-underlay priority, then ROS2_ROOT and PATH/bin fallbacks.
    $roots = New-Object System.Collections.Generic.List[string]
    $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $addRoot = {
        param([string]$Candidate)
        if ([string]::IsNullOrWhiteSpace($Candidate)) { return }
        $normalized = $Candidate.TrimEnd('\', '/')
        if ([string]::IsNullOrEmpty($normalized)) { $normalized = $Candidate }
        if ($seen.Add($normalized)) {
            $roots.Add($normalized) | Out-Null
        }
    }

    foreach ($prefixDir in ($env:AMENT_PREFIX_PATH -split [System.IO.Path]::PathSeparator)) {
        & $addRoot $prefixDir
    }
    & $addRoot $env:ROS2_ROOT

    foreach ($pathDir in ($env:PATH -split [System.IO.Path]::PathSeparator)) {
        if ([string]::IsNullOrWhiteSpace($pathDir)) {
            continue
        }
        if ((Split-Path -Leaf $pathDir) -ne "bin") {
            continue
        }

        $root = Split-Path -Parent $pathDir
        if ([string]::IsNullOrWhiteSpace($root)) {
            continue
        }
        if (Test-Path -LiteralPath (Join-Path -Path $root -ChildPath "share\ament_index")) {
            & $addRoot $root
        }
    }

    return $roots
}
