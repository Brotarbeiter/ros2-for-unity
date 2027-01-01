#!/bin/bash
# Copyright (c) 2026 Jianbin Liu.
#
# Shared helper functions for deploy_unity_plugins.sh.

now_ns() {
  # Bash 5+ exposes EPOCHREALTIME without spawning date; older shells use date as a fallback.
  if [ -n "${EPOCHREALTIME:-}" ]; then
    local realtime="$EPOCHREALTIME"
    local seconds="${realtime%%[.,]*}"
    local micros="${realtime#*[.,]}"
    printf '%s%06d000\n' "$seconds" "$((10#$micros))"
  else
    date +%s%N
  fi
}

elapsed_ms() {
  local start_ns="$1"
  local end_ns
  end_ns=$(now_ns)
  echo $(((end_ns - start_ns) / 1000000))
}

record_timing() {
  TIMING_NAMES+=("$1")
  TIMING_MS+=("$2")
}

print_timing_summary() {
  local total_ms
  total_ms=$(elapsed_ms "$TOTAL_START_NS")
  echo ""
  echo "Ros2ForUnity plugin deployment timing summary:"
  local i
  for ((i = 0; i < ${#TIMING_NAMES[@]}; i++)); do
    printf '  %-28s %5d.%03ds\n' "${TIMING_NAMES[$i]}" "$((TIMING_MS[$i] / 1000))" "$((TIMING_MS[$i] % 1000))"
  done
  printf '  %-28s %5d.%03ds\n' "total" "$((total_ms / 1000))" "$((total_ms % 1000))"
}

run_timed() {
  local name="$1"
  shift
  local start_ns
  local status
  start_ns=$(now_ns)
  # Temporarily relax errexit so timing is recorded before the original status is returned.
  set +e
  "$@"
  status=$?
  set -e
  record_timing "$name" "$(elapsed_ms "$start_ns")"
  return "$status"
}

copy_find_batch() {
  local source_dir="$1"
  local destination_dir="$2"
  local source_root
  shift 2
  if [ ! -d "$source_dir" ]; then
    echo "Copy source directory does not exist: $source_dir" >&2
    return 1
  fi
  mkdir -p "$destination_dir"
  source_root="${source_dir%/}"
  if command -v rsync > /dev/null 2>&1; then
    local files=()
    local file
    while IFS= read -r -d '' file; do
      files+=("${file#"$source_root"/}")
    done < <(find "$source_root" -maxdepth 1 "$@" -printf '%p\0')
    if [ ${#files[@]} -eq 0 ]; then
      return 0
    fi
    printf '%s\0' "${files[@]}" | rsync -a --checksum --copy-links --from0 --files-from=- "$source_root/" "$destination_dir/"
    return
  fi
  find "$source_dir" -maxdepth 1 "$@" -exec cp -L -t "$destination_dir" {} +
}

canonical_dir() {
  (cd -P -- "$1" 2>/dev/null && pwd -P)
}

# Succeeds only when no existing component of path below base is a symbolic link.
path_has_no_link_below() {
  local base="$1"
  local path="$2"
  local parent
  while [[ "$path" != "$base" ]]; do
    if [[ -L "$path" ]]; then
      return 1
    fi
    parent=$(dirname -- "$path")
    if [[ "$parent" == "$path" ]]; then
      return 1
    fi
    path="$parent"
  done
}

remove_deployed_plugin_outputs() {
  if [[ "$(basename -- "$pluginDir")" != "Plugins" ]]; then
    echo "Refusing to delete plugin outputs because '$pluginDir' is not a Plugins directory." >&2
    return 1
  fi
  # Without asset metadata (first build), only the repository staging asset may be cleaned, and only when no
  # link redirects the staging path. SCRIPTPATH is already physical.
  local stagingAssetRoot="$SCRIPTPATH/install/asset/Ros2ForUnity"
  if [[ ! -f "$assetRoot/metadata_ros2_for_unity.xml" ]] &&
     ! { [[ "$(canonical_dir "$assetRoot")" == "$stagingAssetRoot" ]] &&
         path_has_no_link_below "$SCRIPTPATH" "$stagingAssetRoot"; }; then
    echo "Refusing to delete plugin outputs because '$assetRoot' is not a Ros2ForUnity asset." >&2
    return 1
  fi
  # All targets are derived from the asset's parent, so a link on the asset root or below it would make the
  # deleted paths differ from the validated asset.
  if ! path_has_no_link_below "$assetInstallRoot" "$nativePluginDir" ||
     ! path_has_no_link_below "$assetInstallRoot" "$legacyNestedStreamingAssets" ||
     ! path_has_no_link_below "$assetInstallRoot" "$streamingAssetsShareDestination"; then
    echo "Refusing to delete plugin outputs because a cleanup target path contains a symbolic link." >&2
    return 1
  fi
  # Remove both the current native output and the legacy nested StreamingAssets layout from older builds.
  rm -rf "$nativePluginDir" "$streamingAssetsShareDestination" "$legacyNestedStreamingAssets" || return
  find "$pluginDir" -maxdepth 1 -type f \( -name "*.dll" -o -name "metadata_ros2cs.xml" -o -name "$test_interface_assembly.*" \) -delete || return
}

copy_file_preserving_relative_path() {
  # Copy selected ament-index files while preserving their resource_index-relative names.
  local source_root="$1"
  local destination_root="$2"
  local relative_path="$3"
  case "$relative_path" in
    "$test_interface_package"/*|ament_index/resource_index/*/"$test_interface_package") return 0 ;;
  esac
  local source_file="$source_root/$relative_path"
  local destination_file="$destination_root/$relative_path"

  if [ ! -f "$source_file" ] || [ -e "$destination_file" ]; then
    return 0
  fi

  mkdir -p "$(dirname "$destination_file")" || return
  cp -f "$source_file" "$destination_file"
}

copy_ros_runtime_share_closure() {
  local source_share="$1"
  local destination_share="$2"
  # These package entries cover RMW selection, typesupport lookup, and dynamic type backend discovery.
  local runtime_packages=(
    ament_index_cpp
    fastcdr
    fastdds
    foonathan_memory_vendor
    rcpputils
    rcutils
    rcl_logging_interface
    rcl_logging_noop
    rcl_logging_plugins
    rcl_logging_spdlog
    rmw
    rmw_cyclonedds_cpp
    rmw_dds_common
    rmw_fastrtps_cpp
    rmw_fastrtps_shared_cpp
    rmw_implementation
    rmw_implementation_cmake
    rmw_security_common
    rmw_zenoh_cpp
    rosidl_buffer_backend
    rosidl_dynamic_typesupport
    rosidl_dynamic_typesupport_fastrtps
    rosidl_runtime_c
    rosidl_runtime_cpp
    rosidl_typesupport_c
    rosidl_typesupport_cpp
    rosidl_typesupport_fastrtps_c
    rosidl_typesupport_fastrtps_cpp
    rosidl_typesupport_introspection_c
    rosidl_typesupport_introspection_cpp
  )
  # Resource indexes are copied package-by-package to avoid pulling large unrelated share directories.
  local resource_indexes=(
    packages
    package_run_dependencies
    parent_prefix_path
    rmw_output_patterns
    rmw_output_prefixes
    rmw_typesupport
    rmw_typesupport_c
    rmw_typesupport_cpp
    rosidl_typesupport_c
    rosidl_typesupport_cpp
  )
  local package_name
  local resource_index

  for package_name in "${runtime_packages[@]}"; do
    for resource_index in "${resource_indexes[@]}"; do
      copy_file_preserving_relative_path \
        "$source_share" \
        "$destination_share" \
        "ament_index/resource_index/$resource_index/$package_name" || return
    done
  done

  local zenoh_config
  for zenoh_config in \
    "rmw_zenoh_cpp/config/DEFAULT_RMW_ZENOH_SESSION_CONFIG.json5" \
    "rmw_zenoh_cpp/config/DEFAULT_RMW_ZENOH_ROUTER_CONFIG.json5"; do
    copy_file_preserving_relative_path \
      "$source_share" \
      "$destination_share" \
      "$zenoh_config" || return
  done
}

deploy_ros_runtime_share_closure() {
  local source_share="$1"
  copy_ros_runtime_share_closure "$source_share" "${nativePluginDir}/share" &&
    copy_ros_runtime_share_closure "$source_share" "$streamingAssetsShareDestination"
}

deploy_ros_runtime_shares_from_candidates() {
  local ros_root
  while IFS= read -r ros_root; do
    if [ -d "$ros_root/share" ]; then
      deploy_ros_runtime_share_closure "$ros_root/share" || return
    fi
  done < <(emit_ros_root_candidates_unique)
}

emit_ros_root_candidates_unique() {
  emit_ros_root_candidates | awk '
    {
      path = $0
      while (length(path) > 1 && substr(path, length(path), 1) == "/") {
        path = substr(path, 1, length(path) - 1)
      }
      if (length(path) > 0 && !seen[path]++) {
        print path
      }
    }'
}

emit_ros_root_candidates() {
  # Respect AMENT_PREFIX_PATH overlay-before-underlay priority first.
  if [ -n "${AMENT_PREFIX_PATH:-}" ]; then
    local old_ifs="$IFS"
    local prefix_dir
    IFS=:
    for prefix_dir in $AMENT_PREFIX_PATH; do
      IFS="$old_ifs"
      if [ -n "$prefix_dir" ]; then
        printf '%s\n' "$prefix_dir"
      fi
      IFS=:
    done
    IFS="$old_ifs"
  fi

  if [ -n "${ROS2_ROOT:-}" ]; then
    printf '%s\n' "$ROS2_ROOT"
  fi

  if [ -n "${LD_LIBRARY_PATH:-}" ]; then
    local old_ifs="$IFS"
    local lib_dir
    IFS=:
    for lib_dir in $LD_LIBRARY_PATH; do
      IFS="$old_ifs"
      if [ -n "$lib_dir" ] && [ "$(basename "$lib_dir")" = "lib" ]; then
        dirname "$lib_dir"
      fi
      IFS=:
    done
    IFS="$old_ifs"
  fi

  if [ -n "${ROS_DISTRO:-}" ] && [ -d "/opt/ros/$ROS_DISTRO" ]; then
    printf '%s\n' "/opt/ros/$ROS_DISTRO"
  fi
}

emit_ros_library_search_dirs_unique() {
  emit_ros_library_search_dirs | awk '
    {
      path = $0
      while (length(path) > 1 && substr(path, length(path), 1) == "/") {
        path = substr(path, 1, length(path) - 1)
      }
      if (length(path) > 0 && !seen[path]++) {
        print path
      }
    }'
}

emit_ros_library_search_dirs() {
  local root
  while IFS= read -r root; do
    if [ -n "$root" ]; then
      printf '%s\n' "$root/lib"
    fi
  done < <(emit_ros_root_candidates_unique)

  if [ -n "${LD_LIBRARY_PATH:-}" ]; then
    local old_ifs="$IFS"
    local lib_dir
    IFS=:
    for lib_dir in $LD_LIBRARY_PATH; do
      IFS="$old_ifs"
      if [ -n "$lib_dir" ]; then
        printf '%s\n' "$lib_dir"
      fi
      IFS=:
    done
    IFS="$old_ifs"
  fi
}

find_ros_runtime_files() {
  local pattern="$1"
  local search_dir
  while IFS= read -r search_dir; do
    if [ -d "$search_dir" ]; then
      compgen -G "$search_dir/$pattern" || true
    fi
  done < <(emit_ros_library_search_dirs_unique)
}

copy_ros_root_runtime_libs() {
  # Resolve runtime libraries from prefixes in AMENT_PREFIX_PATH overlay-before-underlay order;
  # keep the first match for each filename so lower-priority underlays never overwrite overlays.
  local patterns=(
    "libclass_loader.so*"
    "libfastdds.so*"
    "libfastrtps.so*"
    "librmw_zenoh_cpp.so*"
    "libzenohc.so*"
    "librcl_logging_implementation.so*"
    "librcl_logging_spdlog.so*"
    "librcl_logging_noop.so*"
    "librosidl_buffer_backend_registry.so*"
  )
  local pattern
  local files
  local file
  local base
  local search_dirs
  declare -A copied_libs=()
  search_dirs=$(emit_ros_library_search_dirs_unique | paste -sd ';' -)

  for pattern in "${patterns[@]}"; do
    files=$(find_ros_runtime_files "$pattern")
    if [ -z "$files" ]; then
      echo "WARNING: Could not find ROS2 runtime library candidate pattern '$pattern'. Searched: $search_dirs" >&2
      continue
    fi
    while IFS= read -r file; do
      [ -z "$file" ] && continue
      base=$(basename -- "$file")
      if [ -n "${copied_libs[$base]+x}" ]; then
        continue
      fi
      copied_libs[$base]=1
      cp -Lf "$file" "$nativePluginDir/" || return
    done <<< "$files"
  done
}

copy_ldconfig_runtime_libs() {
  # Some ROS Linux packages depend on distribution-provided shared libraries that
  # are outside the ROS prefix. Copy only the known runtime names needed by the
  # standalone plugin closure.
  if ! command -v ldconfig > /dev/null 2>&1; then
    echo "WARNING: ldconfig is unavailable; skipping system runtime library copy." >&2
    return 0
  fi

  local sonames=(
    "libyaml-cpp.so"
    "libyaml-cpp.so.0.8"
    "libyaml-cpp.so.0.7"
    "libyaml-0.so.2"
  )
  local soname
  local file

  for soname in "${sonames[@]}"; do
    file=$(ldconfig -p 2>/dev/null | awk -v name="$soname" '$1 == name { print $NF; exit }')
    if [ -z "$file" ]; then
      continue
    fi
    cp -Lf "$file" "$nativePluginDir/" || return
  done
}

copy_metadata_file() {
  local destination="$1"
  local metadata_source="$SCRIPTPATH/src/Ros2ForUnity/metadata_ros2cs.xml"

  if [ ! -f "$metadata_source" ]; then
    echo "metadata_ros2cs.xml source file is missing: $metadata_source" >&2
    return 1
  fi

  mkdir -p "$destination" || return
  cp -f "$metadata_source" "$destination/" || return
  if [ ! -f "$destination/metadata_ros2cs.xml" ]; then
    echo "Required deployed ros2cs metadata is missing: $destination/metadata_ros2cs.xml" >&2
    return 1
  fi
}

deploy_metadata_files() {
  # Keep metadata next to platform native libraries and at Plugins root for platform-agnostic readers.
  copy_metadata_file "$pluginDir" &&
    copy_metadata_file "$nativePluginDir"
}


require_file_glob() {
  local description="$1"
  local pattern="$2"
  if ! compgen -G "$pattern" > /dev/null; then
    echo "Required deployed ${description} is missing: expected ${pattern}" >&2
    exit 1
  fi
}

require_any_file_glob() {
  local description="$1"
  shift
  local pattern
  for pattern in "$@"; do
    if compgen -G "$pattern" > /dev/null; then
      return 0
    fi
  done
  echo "Required deployed ${description} is missing: expected one of: $*" >&2
  exit 1
}
