
<#
.SYNOPSIS
    Builds Ros2ForUnity asset
.DESCRIPTION
    This script builds Ros2ForUnity asset
.PARAMETER with_tests
    Build tests
.PARAMETER standalone
    Add ros2 binaries. Currently standalone flag is fixed to true, so there is no way to build without standalone libs. Parameter kept for future releases
.PARAMETER clean_install
    Makes a clean installation. Removes R2FU install plus ros2cs build/install/log roots before deploying.
.PARAMETER quiet
    Reduce live colcon console output. Full logs are still written under the configured colcon log base.
.PARAMETER console_direct
    Preserve the chatty console_direct+ colcon output. This is the default for compatibility.
.PARAMETER strict_pin
    Fail when the local src\ros2cs checkout does not match ros2cs.repos. By default this is a warning.
.PARAMETER skip_ros2cs_clean
    Let an outer release wrapper clean ros2cs build roots before it supplies subst-drive mappings.

Copyright (c) 2026 Jianbin Liu.

Purpose:
- Added strict/fail-fast behavior for Windows builds.
- Routed ros2cs builds through the canonical ros2cs workspace with caller-supplied build roots.
- Preserved standalone asset deployment as the public Windows packaging path.
- Added phase timing, quiet/verbose output control, and robocopy-based asset staging.
- Bound colcon and Ninja parallelism through ROS2CS_PARALLEL_WORKERS for stable parallel Windows release builds.
- Honors a caller-supplied ros2cs root so long-path aliases stay intact through colcon.
- Adds temporary subst-drive aliases for direct standalone builds when an outer release wrapper did not supply them.
#>
Param (
    [Parameter(Mandatory=$false)][switch]$with_tests=$false,
    [Parameter(Mandatory=$false)][switch]$standalone=$false,
    [Parameter(Mandatory=$false)][switch]$clean_install=$false,
    [Parameter(Mandatory=$false)][switch]$quiet=$false,
    [Parameter(Mandatory=$false)][switch]$console_direct=$false,
    [Parameter(Mandatory=$false)][switch]$strict_pin=$false,
    [Parameter(Mandatory=$false)][switch]$skip_ros2cs_clean=$false
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$scriptPath = Split-Path -Parent $MyInvocation.MyCommand.Definition
$script:TimingRows = New-Object System.Collections.Generic.List[object]
$script:TotalStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$script:SubstMappings = New-Object System.Collections.Generic.List[object]
$script:SubstExecutable = $null
$script:SubstDriveCandidates = @("R", "S", "T", "U", "V", "W", "X", "Y", "Z", "Q", "P", "O", "N", "M", "L", "K", "J", "I", "H", "G", "F")

$helpersPath = Join-Path -Path $scriptPath -ChildPath "scripts\build_helpers.ps1"
if (-not (Test-Path -LiteralPath $helpersPath -PathType Leaf)) {
    throw "Required build helper script is missing: $helpersPath"
}
. $helpersPath

try {
    if(-Not (Test-Path -LiteralPath "$scriptPath\src\ros2cs")) {
        throw "Pull repositories with 'pull_repositories.ps1' first."
    }

    if ([string]::IsNullOrEmpty($Env:ROS_DISTRO)) {
        throw "Can't detect ROS2 version. Source your ROS 2 distro first."
    }

    Write-Host "Building Ros2ForUnity asset..." -ForegroundColor Green
    $tests_switch = if ($with_tests) { 1 } else { 0 }
    $standalone_switch = if ($standalone) { 1 } else { 0 }

    $ros2csItem = Get-Item "$scriptPath\src\ros2cs" -Force
    $canonicalRos2csPath = if ($ros2csItem.Target -and $ros2csItem.Target.Count -gt 0) { $ros2csItem.Target[0] } else { $ros2csItem.FullName }
    # Preserve an outer wrapper's logical alias; direct standalone builds create an owned alias for the canonical source root.
    $ros2csPath = if (-not [string]::IsNullOrWhiteSpace($Env:R2FU_ROS2CS_ROOT)) {
        [System.IO.Path]::GetFullPath($Env:R2FU_ROS2CS_ROOT)
    } else {
        New-OwnedSubstDrive -Target $canonicalRos2csPath -Label "default ros2cs source"
    }
    $ros2csSourcePath = Join-Path -Path $ros2csPath -ChildPath "src"
    # R2FU_ROS2CS_* overrides let outer validation scripts map source/build/install/log roots together.
    $ros2csInstallPath = if ([string]::IsNullOrEmpty($Env:R2FU_ROS2CS_INSTALL_BASE)) {
        Join-Path -Path $ros2csPath -ChildPath "install"
    } else { $Env:R2FU_ROS2CS_INSTALL_BASE }
    # Keep default scratch repository-owned and map it only when the caller did not supply both output roots.
    $mappedDefaultWorkRoot = $null
    if ([string]::IsNullOrEmpty($Env:R2FU_ROS2CS_BUILD_BASE) -or [string]::IsNullOrEmpty($Env:R2FU_ROS2CS_LOG_BASE)) {
        $defaultWorkRoot = Join-Path -Path $scriptPath -ChildPath ".build"
        New-Item -ItemType Directory -Force -Path $defaultWorkRoot | Out-Null
        $mappedDefaultWorkRoot = New-OwnedSubstDrive -Target $defaultWorkRoot -Label "default ros2cs build/log"
    }
    $ros2csBuildBase = if ([string]::IsNullOrEmpty($Env:R2FU_ROS2CS_BUILD_BASE)) { Join-Path -Path $mappedDefaultWorkRoot -ChildPath "r2fu_b" } else { $Env:R2FU_ROS2CS_BUILD_BASE }
    $ros2csLogBase = if ([string]::IsNullOrEmpty($Env:R2FU_ROS2CS_LOG_BASE)) { Join-Path -Path $mappedDefaultWorkRoot -ChildPath "r2fu_l" } else { $Env:R2FU_ROS2CS_LOG_BASE }
    Assert-Ros2csPin -Ros2csPath $ros2csPath -ReposPath (Join-Path -Path $scriptPath -ChildPath "ros2cs.repos") -Strict ([bool]$strict_pin)

    if($clean_install) {
        Invoke-Timed "clean install" {
            Remove-DirectoryIfPresent -Path (Join-Path -Path $scriptPath -ChildPath "install") -Description "R2FU install directory"
            if (-not $skip_ros2cs_clean) {
                Remove-DirectoryIfPresent -Path $ros2csBuildBase -Description "ros2cs build base"
                Remove-DirectoryIfPresent -Path $ros2csLogBase -Description "ros2cs log base"
                Remove-DirectoryIfPresent -Path $ros2csInstallPath -Description "ros2cs install base"
            }
        }
    }

    Invoke-Timed "metadata generation" {
        if($standalone) {
          & "python" "$scriptPath\src\scripts\metadata_generator.py" --standalone --ros2cs-path $ros2csPath
        } else {
          & "python" "$scriptPath\src\scripts\metadata_generator.py" --ros2cs-path $ros2csPath
        }
        if ($LASTEXITCODE -ne 0) {
            throw "metadata_generator.py failed with exit code $LASTEXITCODE"
        }
    }

    $pythonExecutable = if ([string]::IsNullOrEmpty($Env:COLCON_PYTHON_EXECUTABLE)) {
        Resolve-RequiredCommand "python" "Run this script from a sourced ROS 2 environment, or set COLCON_PYTHON_EXECUTABLE."
    } else { $Env:COLCON_PYTHON_EXECUTABLE }
    $colconExecutable = Resolve-RequiredCommand "colcon" "Run this script from a sourced ROS 2 environment so colcon is on PATH."
    $ros2csParallelWorkers = Resolve-Ros2csParallelWorkers

    $ros2csPackageTargets = @(
        "ros2cs_tests",
        "ros2cs_examples",
        "std_msgs",
        "std_srvs",
        "rosgraph_msgs",
        "builtin_interfaces",
        "unique_identifier_msgs",
        "action_msgs",
        "example_interfaces",
        "test_msgs",
        "geometry_msgs",
        "sensor_msgs",
        "nav_msgs",
        "diagnostic_msgs",
        "statistics_msgs",
        "shape_msgs",
        "trajectory_msgs",
        "tf2",
        "tf2_msgs",
        "tf2_ros",
        "visualization_msgs",
        "composition_interfaces",
        "lifecycle_msgs",
        "stereo_msgs"
    )

    $availableRos2csPackages = & $colconExecutable list --base-paths $ros2csSourcePath --names-only
    if ($LASTEXITCODE -ne 0) {
        throw "colcon list failed while checking ros2cs package availability."
    }
    foreach ($optionalPackage in @(
        "actionlib_msgs",
        "service_msgs",
        "type_description_interfaces"
    )) {
        if ($availableRos2csPackages -contains $optionalPackage) {
            $ros2csPackageTargets += $optionalPackage
        }
    }

    $customMessagePath = Join-Path -Path $ros2csSourcePath -ChildPath "custom_messages"
    $legacyCustomMessagePath = Join-Path -Path $ros2csPath -ChildPath "custom_messages"
    if (Test-Path -LiteralPath $legacyCustomMessagePath -PathType Container) {
        throw "Custom messages use the legacy path '$legacyCustomMessagePath'. Move them to '$customMessagePath' and re-import before building."
    }
    if (Test-Path -LiteralPath $customMessagePath -PathType Container) {
        $customMessagePackages = @(& $colconExecutable list --base-paths $customMessagePath --names-only)
        if ($LASTEXITCODE -ne 0) {
            throw "colcon list failed while checking custom message packages."
        }
        $ros2csPackageTargets += @(
            $customMessagePackages |
                Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
        )
    }
    $ros2csPackageTargets = @($ros2csPackageTargets | Sort-Object -Unique)

    $colconArgs = @(
        "--log-base", $ros2csLogBase,
        "build",
        "--base-paths", $ros2csSourcePath,
        "--build-base", $ros2csBuildBase,
        "--install-base", $ros2csInstallPath,
        "--merge-install",
        # Serial package scheduling prevents colcon package workers and Ninja jobs from multiplying.
        "--parallel-workers", "1",
        "--packages-up-to"
    )
    $colconArgs += $ros2csPackageTargets
    if ($console_direct -or -not $quiet) {
        $colconArgs += @("--event-handlers", "console_direct+")
    }
    $colconArgs += @(
        "--packages-skip",
        "rosidl_dynamic_typesupport_fastrtps",
        "rosidl_generator_py"
    )
    $colconArgs += @(
        "--cmake-args",
        "-G", "Ninja",
        "-DSTANDALONE_BUILD:int=$standalone_switch",
        "-DCMAKE_BUILD_TYPE=Release",
        "-DBUILD_TESTING:int=$tests_switch",
        "-DPython3_EXECUTABLE:FILEPATH=$pythonExecutable",
        "--no-warn-unused-cli"
    )

    Write-Host "Building ros2cs from '$ros2csPath' with Ninja/Release (one package, $ros2csParallelWorkers native jobs)..." -ForegroundColor Green
    if ($quiet -and -not $console_direct) {
        Write-Host "Quiet mode: colcon console_direct+ is disabled; inspect logs under '$ros2csLogBase' on failure." -ForegroundColor Yellow
    }

    $previousMakeflags = $env:MAKEFLAGS
    $previousCmakeBuildParallelLevel = $env:CMAKE_BUILD_PARALLEL_LEVEL
    try {
        # colcon_cmake forwards MAKEFLAGS to CMake/Ninja; restore the caller's value after this build.
        $env:MAKEFLAGS = "-j$ros2csParallelWorkers -l$ros2csParallelWorkers"
        $env:CMAKE_BUILD_PARALLEL_LEVEL = "$ros2csParallelWorkers"
        Invoke-Timed "ros2cs colcon build" {
            & $colconExecutable @colconArgs
            if($LASTEXITCODE -ne 0) {
                Write-LatestColconLogTail -LogBase $ros2csLogBase
                throw "Ros2cs build failed with exit code $LASTEXITCODE"
            }
        }
    } finally {
        if ($null -eq $previousMakeflags) {
            Remove-Item Env:MAKEFLAGS -ErrorAction SilentlyContinue
        } else {
            $env:MAKEFLAGS = $previousMakeflags
        }
        if ($null -eq $previousCmakeBuildParallelLevel) {
            Remove-Item Env:CMAKE_BUILD_PARALLEL_LEVEL -ErrorAction SilentlyContinue
        } else {
            $env:CMAKE_BUILD_PARALLEL_LEVEL = $previousCmakeBuildParallelLevel
        }
    }

    $assetRoot = Join-Path -Path $scriptPath -ChildPath "install\asset"
    $assetSource = Join-Path -Path $scriptPath -ChildPath "src\Ros2ForUnity"
    $assetDestination = Join-Path -Path $assetRoot -ChildPath "Ros2ForUnity"
    Invoke-Timed "Unity asset staging" {
        Invoke-RobocopyMirror -Source $assetSource -Destination $assetDestination
    }

    $pluginPath = Join-Path -Path $assetDestination -ChildPath "Plugins"
    Write-Host "Deploying build to $pluginPath" -ForegroundColor Green
    Invoke-Timed "plugin deploy" {
        & "$scriptPath\deploy_unity_plugins.ps1" $pluginPath $ros2csInstallPath
        if ($LASTEXITCODE -ne 0) {
            throw "deploy_unity_plugins.ps1 failed with exit code $LASTEXITCODE"
        }
    }

    Invoke-Timed "metadata copy" {
        if($standalone) {
          & "python" "$scriptPath\src\scripts\metadata_generator.py" --standalone --ros2cs-path $ros2csPath --plugins-dir $pluginPath
        } else {
          & "python" "$scriptPath\src\scripts\metadata_generator.py" --ros2cs-path $ros2csPath --plugins-dir $pluginPath
        }
        if ($LASTEXITCODE -ne 0) {
            throw "metadata_generator.py failed with exit code $LASTEXITCODE"
        }
        $metadataSource = Join-Path -Path $scriptPath -ChildPath "src\Ros2ForUnity\metadata_ros2cs.xml"
        $metadataTargets = @(
            (Join-Path -Path $scriptPath -ChildPath "install\asset\Ros2ForUnity\Plugins\Windows\x86_64\metadata_ros2cs.xml"),
            (Join-Path -Path $scriptPath -ChildPath "install\asset\Ros2ForUnity\Plugins\metadata_ros2cs.xml")
        )
        # Keep one metadata copy beside platform native DLLs and one at Plugins root, replacing atomically.
        foreach ($metadataTarget in $metadataTargets) {
            Copy-FileAtomically -Source $metadataSource -Destination $metadataTarget
        }
    }
}
finally {
    try {
        Write-TimingSummary
    }
    finally {
        Remove-OwnedSubstDrives
    }
}
