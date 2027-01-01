#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

fake_repo="$work/repo"
install="$work/install"
asset="$fake_repo/install/asset/Ros2ForUnity"
plugins="$asset/Plugins"
native="$plugins/Linux/x86_64"
streaming_share="$fake_repo/install/asset/StreamingAssets/Ros2ForUnity/share"
package=ros2cs_abi_test_interfaces
neighbor="${package}_extra"

managed_excluded=("${package}_assembly.dll" "${package}_assembly.deps.json" "${package}_assembly.runtimeconfig.json")
managed_kept=(ros2cs_common.dll ros2cs_core.dll test_msgs_assembly.dll test_msgs_assembly.deps.json "${neighbor}_assembly.dll")
native_excluded=(
  "lib${package}__rosidl_generator_c.so"
  "lib${package}__rosidl_typesupport_fastrtps_cpp.so.1"
  "lib${package}_width_probe__rosidl_typesupport_c_native.so"
  "lib${package}_ab2_d__rosidl_typesupport_c_native.so"
  "lib${package}_srv_width_service__rosidl_typesupport_introspection_c_native.so"
)
native_kept=(
  libtest_msgs__rosidl_generator_c.so
  libtest_msgs_basic_types__rosidl_typesupport_c_native.so
  "lib${neighbor}__rosidl_generator_c.so"
  "lib${package}_other_msg__rosidl_typesupport_c_native.so"
)
index=ament_index/resource_index

mkdir -p "$plugins" "$fake_repo/src/Ros2ForUnity" "$fake_repo/scripts" "$install/lib/dotnet" \
  "$install/standalone" "$install/resources" "$install/share/$package" \
  "$install/share/$index"/{packages,package_run_dependencies,parent_prefix_path,rmw_output_patterns,rosidl_interfaces,rmw_typesupport,rmw_typesupport_c,rmw_typesupport_cpp}
cp "$repo_root/deploy_unity_plugins.sh" "$fake_repo/"
cp "$repo_root/scripts/deploy_unity_plugins_helpers.sh" "$fake_repo/scripts/"
touch "$fake_repo/src/Ros2ForUnity/metadata_ros2cs.xml"

for file in "${managed_excluded[@]}" "${managed_kept[@]}"; do
  touch "$install/lib/dotnet/$file"
done
for file in "${native_excluded[@]}" "${native_kept[@]}"; do
  touch "$install/lib/$file"
done
touch "$install/standalone/${native_excluded[0]}" "$install/resources/${native_excluded[2]}"
touch "$install/standalone"/{librcl.so,libclass_loader.so,libfastrtps.so,librmw_implementation.so,librcl_logging_noop.so,libyaml.so,libdl-2.31.so,libdl.so,libddsc.so,librmw_cyclonedds_cpp.so}
ln -s libdl-2.31.so "$install/standalone/libdl.so.2"
touch "$install/lib/libdl.so.2"
touch "$install/share/$package/package.xml" "$install/share/$index/packages/$package" \
  "$install/share/$index/packages/rmw_implementation" "$install/share/$index/rmw_typesupport/rmw_fastrtps_cpp" \
  "$install/share/$index"/{packages,package_run_dependencies,parent_prefix_path,rmw_output_patterns,rmw_typesupport,rmw_typesupport_c,rmw_typesupport_cpp}/rmw_cyclonedds_cpp
printf 'msg/WidthProbe.idl\nmsg/AB2D.idl\nsrv/WidthService.idl\n' > "$install/share/$index/rosidl_interfaces/$package"
touch "$plugins/${package}_assembly.deps.json"

env -u AMENT_PREFIX_PATH -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH ROS2_ROOT="$install" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$install"

failed=0
assert_absent() {
  if [[ -e "$1" || -L "$1" ]]; then
    echo "FAIL test-only package file was deployed: $1" >&2
    failed=1
  fi
}
assert_file() {
  if [[ ! -f "$1" ]]; then
    echo "FAIL expected file is missing: $1" >&2
    failed=1
  fi
}

for file in "${managed_excluded[@]}"; do
  assert_absent "$plugins/$file"
  assert_file "$install/lib/dotnet/$file"
done
for file in "${native_excluded[@]}"; do
  assert_absent "$native/$file"
  assert_file "$install/lib/$file"
done
for file in "${managed_kept[@]}"; do
  assert_file "$plugins/$file"
done
for file in "${native_kept[@]}"; do
  assert_file "$native/$file"
done
assert_absent "$native/libdl-2.31.so"
assert_absent "$native/libdl.so"
assert_absent "$native/libdl.so.2"
assert_file "$install/standalone/libdl-2.31.so"
assert_file "$install/lib/libdl.so.2"
for share in "$native/share" "$streaming_share"; do
  assert_absent "$share/$package"
  assert_absent "$share/$index/packages/$package"
  assert_absent "$share/$index/rosidl_interfaces/$package"
  assert_file "$share/$index/packages/rmw_implementation"
  for idx in packages package_run_dependencies parent_prefix_path rmw_output_patterns rmw_typesupport rmw_typesupport_c rmw_typesupport_cpp; do
    assert_file "$share/$index/$idx/rmw_cyclonedds_cpp"
  done
done
assert_file "$install/share/$package/package.xml"
assert_file "$install/share/$index/packages/$package"
assert_file "$install/share/$index/rosidl_interfaces/$package"

orphan="$work/orphan"
mkdir -p "$orphan/lib/dotnet"
touch "$orphan/lib/dotnet/"{ros2cs_common.dll,ros2cs_core.dll,test_msgs_assembly.dll}
orphan_shim="lib${package}_srv_width_service__rosidl_typesupport_c_native.so.1"
neighbor_shim="lib${package}_other_msg__rosidl_typesupport_c_native.so"
touch "$orphan/lib/$orphan_shim" "$orphan/lib/$neighbor_shim"
if env -u AMENT_PREFIX_PATH -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH ROS2_ROOT="$install" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$orphan" >"$work/orphan.log" 2>&1; then
  echo "FAIL deployment accepted an orphan ABI shim without an interface index" >&2
  failed=1
elif ! grep -Fq 'without a usable ROSIDL index' "$work/orphan.log"; then
  cat "$work/orphan.log" >&2
  failed=1
fi
assert_file "$orphan/lib/$orphan_shim"
assert_file "$plugins/test_msgs_assembly.dll"
assert_file "$native/libtest_msgs__rosidl_generator_c.so"

rm -- "$orphan/lib/$orphan_shim"
env -u AMENT_PREFIX_PATH -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH ROS2_ROOT="$install" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$orphan"
assert_file "$native/$neighbor_shim"
assert_file "$plugins/test_msgs_assembly.dll"

# Multi-prefix AMENT_PREFIX_PATH test: Fast DDS in z_underlay, Cyclone DDS in a_overlay;
# a_overlay must win for both share files and same-named native runtime libraries despite sorting earlier.
underlay="$work/z_underlay"
overlay="$work/a_overlay"
mkdir -p "$underlay/share/$index"/{packages,rmw_typesupport} "$underlay/lib" \
  "$overlay/share/$index"/{packages,package_run_dependencies,parent_prefix_path,rmw_output_patterns,rmw_typesupport,rmw_typesupport_c,rmw_typesupport_cpp} "$overlay/lib"
printf 'underlay' > "$underlay/share/$index/packages/rmw_implementation"
touch "$underlay/share/$index/rmw_typesupport/rmw_fastrtps_cpp"
printf 'underlay-lib' > "$underlay/lib/libclass_loader.so"
printf 'overlay' > "$overlay/share/$index/packages/rmw_implementation"
touch "$overlay/share/$index"/{packages,package_run_dependencies,parent_prefix_path,rmw_output_patterns,rmw_typesupport,rmw_typesupport_c,rmw_typesupport_cpp}/rmw_cyclonedds_cpp
printf 'overlay-lib' > "$overlay/lib/libclass_loader.so"
env -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH \
  AMENT_PREFIX_PATH="$overlay:$underlay" ROS2_ROOT="$underlay" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$install"
for share in "$native/share" "$streaming_share"; do
  assert_file "$share/$index/rmw_typesupport/rmw_fastrtps_cpp"
  for idx in packages package_run_dependencies parent_prefix_path rmw_output_patterns rmw_typesupport rmw_typesupport_c rmw_typesupport_cpp; do
    assert_file "$share/$index/$idx/rmw_cyclonedds_cpp"
  done
  if [[ "$(cat "$share/$index/packages/rmw_implementation")" != "overlay" ]]; then
    echo "FAIL overlay prefix did not take precedence in $share" >&2
    failed=1
  fi
done
if [[ "$(cat "$native/libclass_loader.so")" != "overlay-lib" ]]; then
  echo "FAIL overlay native library did not take precedence over lexicographically later underlay" >&2
  failed=1
fi

# Negative Cyclone checks: versioned-only .so.1, missing libddsc, and missing Cyclone index must fail.
cyclone_ver_only="$work/cyclone_ver_only"
cp -a "$install" "$cyclone_ver_only"
rm -- "$cyclone_ver_only/standalone/librmw_cyclonedds_cpp.so"
touch "$cyclone_ver_only/standalone/librmw_cyclonedds_cpp.so.1"
if env -u AMENT_PREFIX_PATH -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH ROS2_ROOT="$cyclone_ver_only" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$cyclone_ver_only" >"$work/cyclone_ver.log" 2>&1; then
  echo "FAIL deployment accepted librmw_cyclonedds_cpp.so.1 without unversioned .so" >&2
  failed=1
fi

cyclone_no_ddsc="$work/cyclone_no_ddsc"
cp -a "$install" "$cyclone_no_ddsc"
rm -- "$cyclone_no_ddsc/standalone/libddsc.so"
if env -u AMENT_PREFIX_PATH -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH ROS2_ROOT="$cyclone_no_ddsc" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$cyclone_no_ddsc" >"$work/cyclone_ddsc.log" 2>&1; then
  echo "FAIL deployment accepted rmw_cyclonedds_cpp without libddsc" >&2
  failed=1
fi

cyclone_no_idx="$work/cyclone_no_idx"
cp -a "$install" "$cyclone_no_idx"
rm -- "$cyclone_no_idx/share/$index/packages/rmw_cyclonedds_cpp"
if env -u AMENT_PREFIX_PATH -u CMAKE_PREFIX_PATH -u ROS_DISTRO -u LD_LIBRARY_PATH ROS2_ROOT="$cyclone_no_idx" \
  "$fake_repo/deploy_unity_plugins.sh" "$plugins" "$cyclone_no_idx" >"$work/cyclone_idx.log" 2>&1; then
  echo "FAIL deployment accepted rmw_cyclonedds_cpp without package index" >&2
  failed=1
fi

if [[ "$failed" -ne 0 ]]; then
  exit 1
fi
echo "PASS ABI fixture deployment exclusion, libdl filtering, multi-prefix share, and Cyclone guards"
