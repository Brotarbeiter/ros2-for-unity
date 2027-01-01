#!/bin/bash
# Copyright (c) 2026 Jianbin Liu.
#
# Purpose:
# - Added fail-fast plugin deployment.
# - Made optional standalone-library copies non-fatal when the source directory is absent.
# - Added deployment timing and batched copy operations.

set -euo pipefail

SCRIPT=$(readlink -f "$0")
SCRIPTPATH=$(dirname "$SCRIPT")
TIMING_NAMES=()
TIMING_MS=()
HELPERS_PATH="$SCRIPTPATH/scripts/deploy_unity_plugins_helpers.sh"
if [ ! -f "$HELPERS_PATH" ]; then
  echo "Required plugin deployment helper script is missing: $HELPERS_PATH" >&2
  exit 1
fi
# shellcheck source=scripts/deploy_unity_plugins_helpers.sh
source "$HELPERS_PATH"

TOTAL_START_NS=$(now_ns)

# Always print timing, including failing deployments, so long-running phases are visible in CI logs.
trap print_timing_summary EXIT

if [ $# -gt 0 ] && { [ "$1" = "-h" ] || [ "$1" = "--help" ]; }; then
  echo "Usage:"
  echo "deploy_unity_plugins.sh <PLUGINS_DIR> [INSTALL_ROOT]"
  echo ""
  echo "PLUGINS_DIR - Ros2ForUnity/Plugins folder."
  echo "INSTALL_ROOT - ros2cs install root, default = '<script dir>/install'."
  exit 0
fi

if [ $# -eq 0 ]; then
  echo "Usage:"
  echo "deploy_unity_plugins.sh <PLUGINS_DIR> [INSTALL_ROOT]"
  echo ""
  echo "PLUGINS_DIR - Ros2ForUnity/Plugins folder."
  echo "INSTALL_ROOT - ros2cs install root, default = '<script dir>/install'."
  exit 1
fi

pluginDir=${1%/}
installRoot=${2:-"$SCRIPTPATH/install"}
test_interface_package=ros2cs_abi_test_interfaces
test_interface_assembly="${test_interface_package}_assembly"
nativePluginDir="${pluginDir}/Linux/x86_64"
assetRoot=$(dirname "$pluginDir")
assetInstallRoot=$(dirname "$assetRoot")
legacyNestedStreamingAssets="${assetRoot}/StreamingAssets"
streamingAssetsShareDestination="${assetInstallRoot}/StreamingAssets/Ros2ForUnity/share"

if [ ! -d "$pluginDir" ]; then
  echo "Plugins directory: '$pluginDir' doesn't exist. Please create it first manually." >&2
  exit 1
fi


role='[a-z0-9]+(_[a-z0-9]+)*'
test_interface_targets="${test_interface_package}__rosidl_(generator|typesupport)_$role"
interface_index="$installRoot/share/ament_index/resource_index/rosidl_interfaces/$test_interface_package"
interface_names=()
if [[ -f "$interface_index" ]]; then
  while IFS= read -r entry || [[ -n "$entry" ]]; do
    if [[ "$entry" =~ ^(msg|srv)/([A-Za-z][A-Za-z0-9_]*)\.idl$ ]]; then
      kind="${BASH_REMATCH[1]}"
      name="$(printf '%s' "${BASH_REMATCH[2]}" | sed -E 's/(.)([A-Z][a-z]+)/\1_\2/g; s/([a-z0-9])([A-Z])/\1_\2/g' | tr '[:upper:]' '[:lower:]')"
      if [[ "$kind" == srv ]]; then name="srv_$name"; fi
      interface_names+=("$name")
    fi
  done < "$interface_index"
fi
has_interface_index=true
if [[ "${#interface_names[@]}" -eq 0 ]]; then
  has_interface_index=false
  interface_names=(width_probe srv_width_service)
fi
for name in "${interface_names[@]}"; do
  test_interface_targets+="|${test_interface_package}_${name}__rosidl_typesupport_${role}_native"
done
test_interface_native_pattern=".*/lib($test_interface_targets)\.(so(\.[0-9]+)*|a)"
native_files=(-regextype posix-extended \( -type f -o -type l \) -not -regex "$test_interface_native_pattern")

if [[ "$has_interface_index" == false ]]; then
  for source in "$installRoot/lib/dotnet" "$installRoot/lib" "$installRoot/standalone" "$installRoot/resources"; do
    if [[ ! -d "$source" ]]; then continue; fi
    artifact="$(find "$source" -regextype posix-extended -maxdepth 1 \( -type f -o -type l \) \
      \( -name "$test_interface_assembly.*" -o -regex "$test_interface_native_pattern" \) -print -quit)"
    if [[ -n "$artifact" ]]; then
      echo "Cannot deploy '$artifact' without a usable ROSIDL index at '$interface_index'." >&2
      exit 1
    fi
  done
fi

run_timed "stale plugin cleanup" remove_deployed_plugin_outputs
mkdir -p "${nativePluginDir}/"
run_timed "managed DLL deploy" copy_find_batch "$installRoot/lib/dotnet/" "${pluginDir}" -type f -not -name "*.pdb" -not -name "$test_interface_assembly.*"
for required_managed in ros2cs_common.dll ros2cs_core.dll; do
  if [ ! -f "${pluginDir}/${required_managed}" ]; then
    echo "Required deployed managed file is missing: ${pluginDir}/${required_managed}" >&2
    exit 1
  fi
done
# Standalone/resource outputs are optional; non-standalone builds must still deploy the core plugins.
# libdl belongs to the system C library (glibc) and must not be redistributed; ros2cs up to 1.3.0 can place it in standalone/.
if [ -d "$installRoot/standalone" ]; then
  run_timed "standalone native deploy" copy_find_batch "$installRoot/standalone" "${nativePluginDir}/" "${native_files[@]}" -not -name "libdl-*.so"
fi
run_timed "native lib deploy" copy_find_batch "$installRoot/lib/" "${nativePluginDir}/" "${native_files[@]}" -not -name "*_python.so"
if [ -d "$installRoot/resources" ]; then
  run_timed "resource native deploy" copy_find_batch "$installRoot/resources" "${nativePluginDir}/" "${native_files[@]}" -name "*.so"
fi

while IFS= read -r ros_root; do
  if [ -d "$ros_root/share" ]; then
    run_timed "ROS2 runtime share deploy" deploy_ros_runtime_share_closure "$ros_root/share"
    break
  fi
done < <(emit_ros_root_candidates | sort -u)

run_timed "ROS2 root runtime lib deploy" copy_ros_root_runtime_libs
run_timed "system runtime lib deploy" copy_ldconfig_runtime_libs
run_timed "ros2cs metadata deploy" deploy_metadata_files

if [ -d "$installRoot/standalone" ] || [ -d "$installRoot/resources" ] || compgen -G "$installRoot/lib/librcl.so*" > /dev/null; then
  require_file_glob "rcl runtime" "${nativePluginDir}/librcl.so*"
  require_file_glob "class_loader runtime" "${nativePluginDir}/libclass_loader.so*"
  require_any_file_glob "Fast DDS/Fast RTPS runtime" "${nativePluginDir}/libfastdds.so*" "${nativePluginDir}/libfastrtps.so*"
  require_file_glob "rmw implementation runtime" "${nativePluginDir}/librmw_implementation.so*"
  require_any_file_glob "rcl logging runtime" "${nativePluginDir}/librcl_logging_implementation.so*" "${nativePluginDir}/librcl_logging_spdlog.so*" "${nativePluginDir}/librcl_logging_noop.so*"
  require_file_glob "rmw_implementation package index" "${nativePluginDir}/share/ament_index/resource_index/packages/rmw_implementation"
  require_file_glob "rmw_fastrtps_cpp typesupport index" "${nativePluginDir}/share/ament_index/resource_index/rmw_typesupport/rmw_fastrtps_cpp"
  require_file_glob "StreamingAssets rmw_implementation package index" "${streamingAssetsShareDestination}/ament_index/resource_index/packages/rmw_implementation"
  require_file_glob "StreamingAssets rmw_fastrtps_cpp typesupport index" "${streamingAssetsShareDestination}/ament_index/resource_index/rmw_typesupport/rmw_fastrtps_cpp"
  if compgen -G "${nativePluginDir}/librosidl_buffer_backend_registry.so*" > /dev/null; then
    require_file_glob "rosidl_buffer_backend package index" "${nativePluginDir}/share/ament_index/resource_index/packages/rosidl_buffer_backend"
    require_file_glob "StreamingAssets rosidl_buffer_backend package index" "${streamingAssetsShareDestination}/ament_index/resource_index/packages/rosidl_buffer_backend"
  fi
  if [ -f "${nativePluginDir}/share/ament_index/resource_index/rmw_typesupport/rmw_zenoh_cpp" ]; then
    require_file_glob "rmw_zenoh_cpp runtime" "${nativePluginDir}/librmw_zenoh_cpp.so*"
    require_file_glob "zenohc runtime" "${nativePluginDir}/libzenohc.so*"
    require_file_glob "rmw_zenoh_cpp config" "${nativePluginDir}/share/rmw_zenoh_cpp/config/DEFAULT_RMW_ZENOH_SESSION_CONFIG.json5"
    require_file_glob "rmw_zenoh_cpp router config" "${nativePluginDir}/share/rmw_zenoh_cpp/config/DEFAULT_RMW_ZENOH_ROUTER_CONFIG.json5"
    require_file_glob "StreamingAssets rmw_zenoh_cpp config" "${streamingAssetsShareDestination}/rmw_zenoh_cpp/config/DEFAULT_RMW_ZENOH_SESSION_CONFIG.json5"
    require_file_glob "StreamingAssets rmw_zenoh_cpp router config" "${streamingAssetsShareDestination}/rmw_zenoh_cpp/config/DEFAULT_RMW_ZENOH_ROUTER_CONFIG.json5"
  fi
  if compgen -G "${nativePluginDir}/librmw_cyclonedds_cpp.so*" > /dev/null || [ -f "${nativePluginDir}/share/ament_index/resource_index/rmw_typesupport/rmw_cyclonedds_cpp" ]; then
    require_file_glob "Cyclone DDS runtime" "${nativePluginDir}/libddsc.so*"
    require_file_glob "rmw_cyclonedds_cpp runtime" "${nativePluginDir}/librmw_cyclonedds_cpp.so*"
    require_file_glob "rmw_cyclonedds_cpp package index" "${nativePluginDir}/share/ament_index/resource_index/packages/rmw_cyclonedds_cpp"
    require_file_glob "rmw_cyclonedds_cpp typesupport index" "${nativePluginDir}/share/ament_index/resource_index/rmw_typesupport/rmw_cyclonedds_cpp"
    require_file_glob "StreamingAssets rmw_cyclonedds_cpp package index" "${streamingAssetsShareDestination}/ament_index/resource_index/packages/rmw_cyclonedds_cpp"
    require_file_glob "StreamingAssets rmw_cyclonedds_cpp typesupport index" "${streamingAssetsShareDestination}/ament_index/resource_index/rmw_typesupport/rmw_cyclonedds_cpp"
  fi
  if ! compgen -G "${nativePluginDir}/libyaml.so*" > /dev/null && ! compgen -G "${nativePluginDir}/libyaml-cpp.so*" > /dev/null; then
    echo "Required deployed YAML runtime is missing: expected libyaml.so* or libyaml-cpp.so* under ${nativePluginDir}/" >&2
    exit 1
  fi
fi

managed_count=$(find "${pluginDir}" -maxdepth 1 -type f | wc -l)
native_count=$(find "${nativePluginDir}/" -maxdepth 1 \( -type f -o -type l \) | wc -l)
echo "Deployment file counts: managed=${managed_count} native=${native_count}"
