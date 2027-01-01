$ErrorActionPreference = "Stop"
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
$work = Join-Path $tempRoot ("r2fu-test-interface-filter-" + [Guid]::NewGuid().ToString("N"))
$fakeRepo = Join-Path $work "repo"
$install = Join-Path $work "install"
$asset = Join-Path $fakeRepo "install\asset\Ros2ForUnity"
$plugins = Join-Path $asset "Plugins"
$native = Join-Path $plugins "Windows\x86_64"
$streamingShare = Join-Path $fakeRepo "install\asset\StreamingAssets\Ros2ForUnity\share"
$index = "ament_index\resource_index"
$package = "ros2cs_abi_test_interfaces"
$neighbor = "$($package)_extra"
$managedExcluded = @("$($package)_assembly.dll", "$($package)_assembly.deps.json", "$($package)_assembly.runtimeconfig.json")
$managedKept = @("ros2cs_common.dll", "ros2cs_core.dll", "test_msgs_assembly.dll", "test_msgs_assembly.deps.json", "$($neighbor)_assembly.dll")
$nativeExcluded = @(
    "$($package)__rosidl_generator_c.dll"
    "$($package)__rosidl_generator_c.lib"
    "$($package)__rosidl_generator_c.exp"
    "$($package)__rosidl_generator_c.pdb"
    "$($package)_width_probe__rosidl_typesupport_c_native.dll"
    "$($package)_ab2_d__rosidl_typesupport_c_native.dll"
    "$($package)_srv_width_service__rosidl_typesupport_introspection_c_native.dll"
)
$nativeKept = @(
    "test_msgs__rosidl_generator_c.dll"
    "test_msgs__rosidl_generator_c.lib"
    "test_msgs__rosidl_generator_c.exp"
    "test_msgs__rosidl_generator_c.pdb"
    "test_msgs_basic_types__rosidl_typesupport_c_native.dll"
    "$($neighbor)__rosidl_generator_c.dll"
    "$($package)_other_msg__rosidl_typesupport_c_native.dll"
)

function New-FixtureFile([string]$Path) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    New-Item -ItemType File -Path $Path -Force | Out-Null
}

function Invoke-Deploy([string]$InstallRoot) {
    $ErrorActionPreference = "Continue"
    $output = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$fakeRepo\deploy_unity_plugins.ps1" $plugins $InstallRoot 2>&1 | Out-String
    return @{ ExitCode = $LASTEXITCODE; Output = $output }
}

function Assert-File([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Expected file is missing at '$Path'."
    }
}

function Assert-Absent([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        throw "Test interface package artifact was deployed at '$Path'."
    }
}

New-Item -ItemType Directory -Path $work | Out-Null
$previousRosRoot = $env:ROS2_ROOT
$previousAmentPrefixPath = $env:AMENT_PREFIX_PATH
$previousPath = $env:PATH
try {
    New-Item -ItemType Directory -Path $plugins, (Join-Path $fakeRepo "scripts") -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repoRoot "deploy_unity_plugins.ps1") -Destination $fakeRepo
    Copy-Item -LiteralPath (Join-Path $repoRoot "scripts\deploy_unity_plugins_helpers.ps1") -Destination (Join-Path $fakeRepo "scripts")
    New-FixtureFile "$fakeRepo\src\Ros2ForUnity\metadata_ros2cs.xml"
    foreach ($name in $managedExcluded + $managedKept) { New-FixtureFile "$install\lib\dotnet\$name" }
    foreach ($name in $nativeExcluded + $nativeKept) { New-FixtureFile "$install\bin\$name" }
    New-FixtureFile "$install\standalone\$($nativeExcluded[0])"
    New-FixtureFile "$install\resources\$($nativeExcluded[4])"
    $precedenceDll = "rosgraph_msgs__rosidl_typesupport_c.dll"
    New-FixtureFile "$install\bin\$precedenceDll"
    [IO.File]::WriteAllText("$install\bin\$precedenceDll", "built-by-ros2cs")
    New-FixtureFile "$install\standalone\$precedenceDll"
    [IO.File]::WriteAllText("$install\standalone\$precedenceDll", "stale-ros2-distro-fallback-copy")
    (Get-Item -LiteralPath "$install\standalone\$precedenceDll").LastWriteTime = (Get-Date).AddHours(-1)
    # Same byte length, timestamp, and attributes as standalone copy to verify same-metadata overwrite.
    $sameMetaDll = "statistics_msgs__rosidl_typesupport_c.dll"
    $sameMetaTime = (Get-Date "2026-01-01T00:00:00Z").ToUniversalTime()
    New-FixtureFile "$install\bin\$sameMetaDll"
    New-FixtureFile "$install\standalone\$sameMetaDll"
    [IO.File]::WriteAllText("$install\bin\$sameMetaDll", "built-bin-copy")
    [IO.File]::WriteAllText("$install\standalone\$sameMetaDll", "stale-old-copy")
    (Get-Item -LiteralPath "$install\bin\$sameMetaDll").LastWriteTimeUtc = $sameMetaTime
    (Get-Item -LiteralPath "$install\standalone\$sameMetaDll").LastWriteTimeUtc = $sameMetaTime
    $sameAttr = (Get-Item -LiteralPath "$install\standalone\$sameMetaDll").Attributes
    (Get-Item -LiteralPath "$install\bin\$sameMetaDll").Attributes = $sameAttr
    # Same byte length and timestamp with different attributes to verify tweaked-attribute overwrite.
    $tweakedAttrDll = "type_description_interfaces__rosidl_typesupport_c.dll"
    New-FixtureFile "$install\bin\$tweakedAttrDll"
    New-FixtureFile "$install\standalone\$tweakedAttrDll"
    [IO.File]::WriteAllText("$install\bin\$tweakedAttrDll", "built-bin-copy")
    [IO.File]::WriteAllText("$install\standalone\$tweakedAttrDll", "stale-old-copy")
    (Get-Item -LiteralPath "$install\bin\$tweakedAttrDll").LastWriteTimeUtc = $sameMetaTime
    (Get-Item -LiteralPath "$install\standalone\$tweakedAttrDll").LastWriteTimeUtc = $sameMetaTime
    (Get-Item -LiteralPath "$install\bin\$tweakedAttrDll").Attributes = [IO.FileAttributes]::Archive
    (Get-Item -LiteralPath "$install\standalone\$tweakedAttrDll").Attributes = [IO.FileAttributes]::Normal
    $pyExcluded = @("rosgraph_msgs__rosidl_generator_py.dll", "rmw_dds_common__rosidl_generator_py.dll", "custom_python.dll")
    foreach ($name in $pyExcluded) {
        New-FixtureFile "$install\standalone\$name"
        New-FixtureFile "$install\resources\$name"
    }
    foreach ($name in @("rcl.dll", "class_loader.dll", "fastrtps-2.14.dll", "rmw_implementation.dll",
                        "rcl_logging_interface.dll", "rcl_logging_noop.dll", "rcl_logging_spdlog.dll", "yaml.dll",
                        "ddsc.dll", "rmw_cyclonedds_cpp.dll")) {
        New-FixtureFile "$install\standalone\$name"
    }
    New-FixtureFile "$install\share\$package\package.xml"
    New-FixtureFile "$install\share\$index\packages\$package"
    New-FixtureFile "$install\share\$index\packages\rmw_implementation"
    New-FixtureFile "$install\share\$index\rmw_typesupport\rmw_fastrtps_cpp"
    $cycloneIndexes = @("packages", "package_run_dependencies", "parent_prefix_path", "rmw_output_patterns",
                        "rmw_typesupport", "rmw_typesupport_c", "rmw_typesupport_cpp")
    foreach ($idx in $cycloneIndexes) {
        New-FixtureFile "$install\share\$index\$idx\rmw_cyclonedds_cpp"
    }
    $interfaceIndex = "$install\share\$index\rosidl_interfaces\$package"
    New-FixtureFile $interfaceIndex
    [IO.File]::WriteAllLines($interfaceIndex, @("msg/WidthProbe.idl", "msg/AB2D.idl", "srv/WidthService.idl"))
    New-FixtureFile "$plugins\$($package)_assembly.deps.json"

    $env:ROS2_ROOT = ""
    $env:PATH = "bin;$install\bin;$previousPath"
    $result = Invoke-Deploy $install
    if ($result.ExitCode -ne 0) { throw $result.Output }
    foreach ($name in $managedExcluded) {
        Assert-Absent "$plugins\$name"
        Assert-File "$install\lib\dotnet\$name"
    }
    foreach ($name in $nativeExcluded) {
        Assert-Absent "$native\$name"
        Assert-File "$install\bin\$name"
    }
    foreach ($name in $managedKept) { Assert-File "$plugins\$name" }
    foreach ($name in $nativeKept) { Assert-File "$native\$name" }
    Assert-File "$native\$precedenceDll"
    if ([IO.File]::ReadAllText("$native\$precedenceDll") -ne "built-by-ros2cs") {
        throw "install/bin DLL must override standalone fallback copy for '$precedenceDll'."
    }
    Assert-File "$native\$sameMetaDll"
    if ([IO.File]::ReadAllText("$native\$sameMetaDll") -ne "built-bin-copy") {
        throw "install/bin DLL must override same-metadata standalone copy for '$sameMetaDll'."
    }
    Assert-File "$native\$tweakedAttrDll"
    if ([IO.File]::ReadAllText("$native\$tweakedAttrDll") -ne "built-bin-copy") {
        throw "install/bin DLL must override tweaked-attribute standalone copy for '$tweakedAttrDll'."
    }
    foreach ($name in $pyExcluded) {
        Assert-Absent "$native\$name"
    }
    Assert-File "$native\rcl.dll"
    foreach ($share in @("$native\share", $streamingShare)) {
        Assert-Absent "$share\$package"
        Assert-Absent "$share\$index\packages\$package"
        Assert-Absent "$share\$index\rosidl_interfaces\$package"
        Assert-File "$share\$index\packages\rmw_implementation"
        foreach ($idx in $cycloneIndexes) {
            Assert-File "$share\$index\$idx\rmw_cyclonedds_cpp"
        }
    }
    Assert-File "$install\share\$package\package.xml"
    Assert-File "$install\share\$index\packages\$package"
    Assert-File $interfaceIndex

    $orphan = Join-Path $work "orphan"
    foreach ($name in @("ros2cs_common.dll", "ros2cs_core.dll", "test_msgs_assembly.dll")) {
        New-FixtureFile "$orphan\lib\dotnet\$name"
    }
    $orphanShim = "$($package)_width_probe__rosidl_typesupport_c_native.dll"
    $neighborShim = "$($package)_other_msg__rosidl_typesupport_c_native.dll"
    New-FixtureFile "$orphan\bin\$orphanShim"
    New-FixtureFile "$orphan\bin\$neighborShim"
    $result = Invoke-Deploy $orphan
    if ($result.ExitCode -eq 0 -or $result.Output -notmatch "without a usable ROSIDL index") {
        throw "Deployment must reject an orphan ABI shim with an index diagnostic.$([Environment]::NewLine)$($result.Output)"
    }
    Assert-File "$orphan\bin\$orphanShim"
    Assert-File "$plugins\test_msgs_assembly.dll"
    Assert-File "$native\test_msgs__rosidl_generator_c.dll"

    Remove-Item -LiteralPath "$orphan\bin\$orphanShim"
    $result = Invoke-Deploy $orphan
    if ($result.ExitCode -ne 0) { throw $result.Output }
    Assert-File "$native\$neighborShim"
    Assert-File "$plugins\test_msgs_assembly.dll"

    # Multi-prefix AMENT_PREFIX_PATH test: Fast DDS in z_underlay, Cyclone DDS in a_overlay;
    # a_overlay must win for both share files and same-named native runtime DLLs despite sorting earlier.
    $underlay = Join-Path $work "z_underlay"
    $overlay = Join-Path $work "a_overlay"
    New-FixtureFile "$underlay\share\$index\packages\rmw_implementation"
    [IO.File]::WriteAllText("$underlay\share\$index\packages\rmw_implementation", "underlay")
    New-FixtureFile "$underlay\share\$index\rmw_typesupport\rmw_fastrtps_cpp"
    New-FixtureFile "$underlay\bin\class_loader.dll"
    [IO.File]::WriteAllText("$underlay\bin\class_loader.dll", "underlay-dll")
    New-FixtureFile "$overlay\share\$index\packages\rmw_implementation"
    [IO.File]::WriteAllText("$overlay\share\$index\packages\rmw_implementation", "overlay")
    foreach ($idx in $cycloneIndexes) {
        New-FixtureFile "$overlay\share\$index\$idx\rmw_cyclonedds_cpp"
    }
    New-FixtureFile "$overlay\bin\class_loader.dll"
    [IO.File]::WriteAllText("$overlay\bin\class_loader.dll", "overlay-dll")
    $env:AMENT_PREFIX_PATH = "$overlay;$underlay"
    $env:ROS2_ROOT = $underlay
    $result = Invoke-Deploy $install
    if ($result.ExitCode -ne 0) { throw $result.Output }
    foreach ($share in @("$native\share", $streamingShare)) {
        Assert-File "$share\$index\rmw_typesupport\rmw_fastrtps_cpp"
        foreach ($idx in $cycloneIndexes) {
            Assert-File "$share\$index\$idx\rmw_cyclonedds_cpp"
        }
        if ([IO.File]::ReadAllText("$share\$index\packages\rmw_implementation") -ne "overlay") {
            throw "Overlay prefix did not take precedence in '$share'."
        }
    }
    if ([IO.File]::ReadAllText("$native\class_loader.dll") -ne "overlay-dll") {
        throw "Overlay native DLL did not take precedence over underlay DLL."
    }
    Write-Host "PASS ABI fixture deployment exclusion, multi-prefix share, and missing-index guard"
} finally {
    $env:ROS2_ROOT = $previousRosRoot
    $env:AMENT_PREFIX_PATH = $previousAmentPrefixPath
    $env:PATH = $previousPath
    $item = Get-Item -LiteralPath $work
    if ($item.Parent.FullName -eq $tempRoot -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force
    }
}
