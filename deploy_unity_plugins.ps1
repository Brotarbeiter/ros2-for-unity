# Copyright (c) 2026 Jianbin Liu.
#
# Purpose:
# - Added fail-fast plugin deployment with an explicit install root.
# - Made optional standalone-library copies non-fatal when the source directory is absent.
# - Replaced PowerShell -Exclude directory filtering with explicit file-name predicates.
# - Added deployment timing and required managed/native file checks.
# - Excluded Python binding DLLs from standalone/resource deploys and deployed install/bin last so built DLLs win.

Param (
    [Parameter(Mandatory=$false, Position=0)][string]$pluginDir = "",
    [Parameter(Mandatory=$false, Position=1)][string]$installRoot = "",
    [Parameter(Mandatory=$false)][switch]$help=$false
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$scriptPath = Split-Path -Parent $MyInvocation.MyCommand.Definition
if ([string]::IsNullOrEmpty($installRoot)) {
    $installRoot = Join-Path -Path $scriptPath -ChildPath "install"
}
$testInterfacePackage = "ros2cs_abi_test_interfaces"
$testInterfaceAssembly = "${testInterfacePackage}_assembly"
$script:TimingRows = New-Object System.Collections.Generic.List[object]
$script:TotalStopwatch = [System.Diagnostics.Stopwatch]::StartNew()

$helpersPath = Join-Path -Path $scriptPath -ChildPath "scripts\deploy_unity_plugins_helpers.ps1"
if (-not (Test-Path -LiteralPath $helpersPath -PathType Leaf)) {
    throw "Required plugin deployment helper script is missing: $helpersPath"
}
. $helpersPath

function Print-Help {
"
Usage:
deploy_unity_plugins.ps1 <PLUGINS_DIR> [INSTALL_ROOT]

PLUGINS_DIR - Ros2ForUnity/Plugins.
INSTALL_ROOT - ros2cs install prefix. Defaults to this repository's install directory.
"
}

if ($help -or $pluginDir -eq "--help" -Or $pluginDir -eq "-h")
{
    Print-Help
    exit 0
}

if ([string]::IsNullOrEmpty($pluginDir))
{
    Print-Help
    exit 1
}

try {
    if (Test-Path -LiteralPath $pluginDir) {
        $windowsPluginDir = Join-Path -Path $pluginDir -ChildPath "Windows\x86_64"
        $assetRoot = Split-Path -Parent $pluginDir
        $shareDestination = Join-Path -Path $windowsPluginDir -ChildPath "share"
        $assetInstallRoot = Split-Path -Parent $assetRoot
        $legacyNestedStreamingAssets = Join-Path -Path $assetRoot -ChildPath "StreamingAssets"
        $streamingAssetsShareDestination = Join-Path -Path $assetInstallRoot -ChildPath "StreamingAssets\Ros2ForUnity\share"

        $testInterfaceNativePattern = Get-TestInterfaceNativeFilePattern
        Invoke-Timed "stale plugin cleanup" {
            Remove-DeployedPluginOutputs `
                -PluginDir $pluginDir `
                -AssetRoot $assetRoot `
                -NativePluginDir $windowsPluginDir `
                -StreamingAssetsShareDestination $streamingAssetsShareDestination `
                -LegacyNestedStreamingAssets $legacyNestedStreamingAssets
            # Remove the old nested asset-local StreamingAssets shape; current builds use install/asset/StreamingAssets.
            if (Test-Path -LiteralPath $legacyNestedStreamingAssets) {
                Remove-Item -LiteralPath $legacyNestedStreamingAssets -Recurse -Force
            }
        }

        Write-Host "Copying plugins to: '$pluginDir' ..."
        $dotnetDir = Join-Path -Path $installRoot -ChildPath "lib\dotnet"
        if (-not (Test-Path -LiteralPath $dotnetDir)) {
            throw "Managed plugin source directory does not exist: $dotnetDir"
        }
        Invoke-Timed "managed DLL deploy" {
            Copy-FilesWithRobocopy -Source $dotnetDir -Destination $pluginDir -Includes @("*.*") -Excludes @("*.pdb", "$testInterfaceAssembly.*")
        }
        Assert-RequiredFile (Join-Path -Path $pluginDir -ChildPath "ros2cs_common.dll")
        Assert-RequiredFile (Join-Path -Path $pluginDir -ChildPath "ros2cs_core.dll")

        Write-Host "Plugins copied to: '$pluginDir'" -ForegroundColor Green
        Write-Host "Copying libraries to: '$windowsPluginDir' ..."
        # Standalone/resource outputs are optional; deploy them before install/bin so freshly
        # built ros2cs libraries always win over fallback copies from the ROS 2 installation.
        $standaloneDir = Join-Path -Path $installRoot -ChildPath "standalone"
        $hasStandaloneDir = Test-Path -LiteralPath $standaloneDir
        if($hasStandaloneDir) {
            Invoke-Timed "standalone DLL deploy" {
                Copy-FilesWithRobocopy -Source $standaloneDir -Destination $windowsPluginDir -Includes @("*.dll") -Excludes @("*_py.dll", "*_python.dll") -ExcludeNamePattern $testInterfaceNativePattern
            }
        }
        $resourcesDir = Join-Path -Path $installRoot -ChildPath "resources"
        $hasResourcesDir = Test-Path -LiteralPath $resourcesDir
        if($hasResourcesDir) {
            Invoke-Timed "resource DLL deploy" {
                Copy-FilesWithRobocopy -Source $resourcesDir -Destination $windowsPluginDir -Includes @("*.dll") -Excludes @("*_py.dll", "*_python.dll") -ExcludeNamePattern $testInterfaceNativePattern
            }
        }
        $binDir = Join-Path -Path $installRoot -ChildPath "bin"
        if (-not (Test-Path -LiteralPath $binDir)) {
            throw "Native library source directory does not exist: $binDir"
        }
        Invoke-Timed "native bin DLL deploy" {
            Copy-FilesWithRobocopy -Source $binDir -Destination $windowsPluginDir -Includes @("*.*") -Excludes @("*_py.dll", "*_python.dll") -ExcludeNamePattern $testInterfaceNativePattern -ForceOverwrite
        }

        foreach ($ros2Root in Find-RosRootCandidates) {
            $ros2Share = Join-Path -Path $ros2Root -ChildPath "share"
            if (Test-Path -LiteralPath $ros2Share) {
                Invoke-Timed "ROS2 runtime share deploy" {
                    Copy-RosRuntimeShareClosure -SourceShare $ros2Share -DestinationShare $shareDestination
                    Copy-RosRuntimeShareClosure -SourceShare $ros2Share -DestinationShare $streamingAssetsShareDestination
                }
                break
            }
        }

        # These DLLs are resolved from the active ROS root/PATH. Jazzy still ships Fast RTPS
        # as fastrtps-*.dll, while Lyrical ships Fast DDS as fastdds-*.dll.
        $rosRootRuntimeDllPatterns = @(
            "class_loader.dll",
            "fastdds*.dll",
            "fastrtps*.dll",
            "rcl_logging_implementation.dll",
            "rcl_logging_interface.dll",
            "rcl_logging_noop.dll",
            "rcl_logging_spdlog.dll",
            "rmw_zenoh_cpp.dll",
            "zenohc.dll",
            "rosidl_buffer_backend_registry.dll",
            "rosidl_dynamic_typesupport_fastrtps.dll"
        )
        $rosRootRuntimeSources = @()
        $runtimeSearchDirs = @(Get-RosRuntimeSearchDirs)
        foreach ($dllPattern in $rosRootRuntimeDllPatterns) {
            $runtimeDlls = @(Find-RosRuntimeDlls $dllPattern)
            if ($runtimeDlls.Count -eq 0) {
                Write-Warning "Could not find required ROS2 runtime DLL pattern '$dllPattern'. Searched: $($runtimeSearchDirs -join '; ')"
            } else {
                $rosRootRuntimeSources += $runtimeDlls
            }
        }
        if ($rosRootRuntimeSources.Count -gt 0) {
            Invoke-Timed "ROS2 root runtime DLL deploy" {
                foreach ($runtimeDll in $rosRootRuntimeSources) {
                    Copy-Item -LiteralPath $runtimeDll -Destination $windowsPluginDir -Force
                }
            }
        }

        Invoke-Timed "ros2cs metadata deploy" {
            # Keep metadata next to native Windows DLLs and at Plugins root for platform-agnostic runtime readers.
            Copy-MetadataFile -Destination $pluginDir -Description "Plugins root"
            Copy-MetadataFile -Destination $windowsPluginDir -Description "Windows/x86_64 plugin directory"
        }

        if ($hasStandaloneDir -or $hasResourcesDir -or (Test-Path -LiteralPath (Join-Path -Path $binDir -ChildPath "rcl.dll"))) {
            Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "rcl.dll")
            Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "class_loader.dll")
            Assert-RequiredFileGlobAny -Description "Fast DDS/Fast RTPS runtime" -Patterns @(
                (Join-Path -Path $windowsPluginDir -ChildPath "fastdds*.dll"),
                (Join-Path -Path $windowsPluginDir -ChildPath "fastrtps*.dll")
            )
            Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "rmw_implementation.dll")
            Assert-RequiredFileGlobAny -Description "rcl logging runtime" -Patterns @(
                (Join-Path -Path $windowsPluginDir -ChildPath "rcl_logging_implementation.dll"),
                (Join-Path -Path $windowsPluginDir -ChildPath "rcl_logging_spdlog.dll"),
                (Join-Path -Path $windowsPluginDir -ChildPath "rcl_logging_noop.dll")
            )
            Assert-RequiredFile (Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\packages\rmw_implementation")
            Assert-RequiredFile (Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\rmw_typesupport\rmw_fastrtps_cpp")
            Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\packages\rmw_implementation")
            Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\rmw_typesupport\rmw_fastrtps_cpp")
            if (Test-Path -LiteralPath (Join-Path -Path $windowsPluginDir -ChildPath "rosidl_buffer_backend_registry.dll")) {
                Assert-RequiredFile (Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\packages\rosidl_buffer_backend")
                Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\packages\rosidl_buffer_backend")
            }
            if (Test-Path -LiteralPath (Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\packages\rosidl_dynamic_typesupport_fastrtps")) {
                Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "rosidl_dynamic_typesupport_fastrtps.dll")
                Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\packages\rosidl_dynamic_typesupport_fastrtps")
            }
            $zenohIndex = Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\rmw_typesupport\rmw_zenoh_cpp"
            if (Test-Path -LiteralPath $zenohIndex) {
                Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "rmw_zenoh_cpp.dll")
                Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "zenohc.dll")
                Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\rmw_typesupport\rmw_zenoh_cpp")
            }
            $cycloneDll = Join-Path -Path $windowsPluginDir -ChildPath "rmw_cyclonedds_cpp.dll"
            $cycloneIndex = Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\rmw_typesupport\rmw_cyclonedds_cpp"
            if ((Test-Path -LiteralPath $cycloneDll) -or (Test-Path -LiteralPath $cycloneIndex)) {
                Assert-RequiredFile (Join-Path -Path $windowsPluginDir -ChildPath "ddsc.dll")
                Assert-RequiredFile $cycloneDll
                Assert-RequiredFile (Join-Path -Path $shareDestination -ChildPath "ament_index\resource_index\packages\rmw_cyclonedds_cpp")
                Assert-RequiredFile $cycloneIndex
                Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\packages\rmw_cyclonedds_cpp")
                Assert-RequiredFile (Join-Path -Path $streamingAssetsShareDestination -ChildPath "ament_index\resource_index\rmw_typesupport\rmw_cyclonedds_cpp")
            }
            $yamlDll = Join-Path -Path $windowsPluginDir -ChildPath "yaml.dll"
            $yamlCppDll = Join-Path -Path $windowsPluginDir -ChildPath "yaml-cpp.dll"
            if (-not ((Test-Path -LiteralPath $yamlDll) -or (Test-Path -LiteralPath $yamlCppDll))) {
                throw "Required deployed YAML runtime is missing: expected yaml.dll or yaml-cpp.dll under $windowsPluginDir"
            }
        }

        $managedCount = (Get-ChildItem -LiteralPath $pluginDir -File | Measure-Object).Count
        $nativeCount = (Get-ChildItem -LiteralPath $windowsPluginDir -File | Measure-Object).Count
        Write-Host "Libraries copied to '$windowsPluginDir'" -ForegroundColor Green
        Write-Host "Deployment file counts: managed=$managedCount native=$nativeCount" -ForegroundColor Green
    } else {
        throw "Plugins directory: '$pluginDir' doesn't exist. Please create it first manually."
    }
}
finally {
    Write-TimingSummary
}
