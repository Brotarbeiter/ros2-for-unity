#!/usr/bin/env bash
# Copyright (c) 2026 Jianbin Liu.
#
# Regression tests for tests/UnityTestHost/prepare_host.sh.
# Runs entirely inside a temporary sandbox so the repository test host is not modified.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source_script="$repo_root/tests/UnityTestHost/prepare_host.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failures=0

report() {
  local name="$1" ok="$2"
  if [[ "$ok" == "yes" ]]; then
    echo "PASS $name"
  else
    echo "FAIL $name"
    failures=$((failures + 1))
  fi
}

# Build a minimal standalone asset ZIP whose path contains spaces to exercise quoting and json_escape.
zip_fixture="$work/zip fixture"
mkdir -p "$zip_fixture/Ros2ForUnity/Plugins" "$zip_fixture/Ros2ForUnity/Scripts"
printf 'plugin-bytes' > "$zip_fixture/Ros2ForUnity/Plugins/fixture.so"
printf '// zip script\n' > "$zip_fixture/Ros2ForUnity/Scripts/Original.cs"
printf '<linker/>\n' > "$zip_fixture/Ros2ForUnity/link.xml"
zip_path="$work/standalone asset.zip"
python3 - "$zip_fixture" "$zip_path" <<'PY'
import os, sys, zipfile
root, out_zip = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for dirpath, _, filenames in os.walk(root):
        for name in filenames:
            full = os.path.join(dirpath, name)
            zf.write(full, os.path.relpath(full, root))
PY
expected_sha="$(sha256sum "$zip_path" | awk '{print $1}')"

# Case 1: Release ZIP only (no source checkout overlay).
host_zip_only="$work/host-zip-only"
mkdir -p "$host_zip_only"
cp "$source_script" "$host_zip_only/prepare_host.sh"
chmod +x "$host_zip_only/prepare_host.sh"
ok=no
if bash "$host_zip_only/prepare_host.sh" "$zip_path" &&
   [[ ! -e "$host_zip_only/.asset-extract" ]] &&
   [[ -f "$host_zip_only/Assets/Ros2ForUnity/Plugins/fixture.so" ]] &&
   [[ -f "$host_zip_only/Assets/Ros2ForUnity/Scripts/Original.cs" ]] &&
   [[ -f "$host_zip_only/Assets/Ros2ForUnity/Ros2ForUnity.asmdef" ]] &&
   python3 - "$host_zip_only/test-input.json" "$zip_path" "$expected_sha" <<'PY'
import json, sys
data = json.load(open(sys.argv[1], encoding="utf-8"))
assert data["zip"] == sys.argv[2], data
assert data["zipSha256"] == sys.argv[3], data
assert data["r2fuCommit"] == "unknown", data
assert data["r2fuScriptsDirty"] is None, data
PY
then
  ok=yes
fi
report "release ZIP only extracts asset and records unknown commit" "$ok"

# Create a temporary source checkout repository for Cases 2 and 3.
checkout="$work/source-checkout"
mkdir -p "$checkout/src/Ros2ForUnity/Scripts"
printf '// checkout script\n' > "$checkout/src/Ros2ForUnity/Scripts/Overlay.cs"
printf '<linker><assembly fullname="Ros2ForUnity"/></linker>\n' > "$checkout/src/Ros2ForUnity/link.xml"
printf 'fileFormatVersion: 2\nguid: 00000000000000000000000000000001\n' > "$checkout/src/Ros2ForUnity/link.xml.meta"
git -C "$checkout" init -q
git -C "$checkout" config user.email "test@example.invalid"
git -C "$checkout" config user.name "Test Runner"
git -C "$checkout" add .
git -C "$checkout" commit -q -m "Initial test fixture"
expected_commit="$(git -C "$checkout" rev-parse HEAD)"

# Case 2: Release ZIP + clean source checkout overlays Scripts and link.xml.
host_clean="$work/host-clean-checkout"
mkdir -p "$host_clean"
cp "$source_script" "$host_clean/prepare_host.sh"
chmod +x "$host_clean/prepare_host.sh"
ok=no
if bash "$host_clean/prepare_host.sh" "$zip_path" "$checkout" &&
   [[ ! -e "$host_clean/Assets/Ros2ForUnity/Scripts/Original.cs" ]] &&
   [[ -f "$host_clean/Assets/Ros2ForUnity/Scripts/Overlay.cs" ]] &&
   [[ -f "$host_clean/Assets/Ros2ForUnity/link.xml.meta" ]] &&
   grep -q 'Ros2ForUnity' "$host_clean/Assets/Ros2ForUnity/link.xml" &&
   python3 - "$host_clean/test-input.json" "$zip_path" "$expected_sha" "$expected_commit" <<'PY'
import json, sys
data = json.load(open(sys.argv[1], encoding="utf-8"))
assert data["zip"] == sys.argv[2], data
assert data["zipSha256"] == sys.argv[3], data
assert data["r2fuCommit"] == sys.argv[4], data
assert data["r2fuScriptsDirty"] is False, data
PY
then
  ok=yes
fi
report "clean source checkout overlays Scripts and link.xml" "$ok"

# Case 3: Dirty Scripts in source checkout records r2fuScriptsDirty=true.
printf '// modified\n' >> "$checkout/src/Ros2ForUnity/Scripts/Overlay.cs"
host_dirty="$work/host-dirty-checkout"
mkdir -p "$host_dirty"
cp "$source_script" "$host_dirty/prepare_host.sh"
chmod +x "$host_dirty/prepare_host.sh"
ok=no
if bash "$host_dirty/prepare_host.sh" "$zip_path" "$checkout" &&
   python3 - "$host_dirty/test-input.json" "$expected_commit" <<'PY'
import json, sys
data = json.load(open(sys.argv[1], encoding="utf-8"))
assert data["r2fuCommit"] == sys.argv[2], data
assert data["r2fuScriptsDirty"] is True, data
PY
then
  ok=yes
fi
report "dirty source checkout sets r2fuScriptsDirty true" "$ok"

if [[ "$failures" -ne 0 ]]; then
  echo "$failures prepare_host.sh test(s) failed" >&2
  exit 1
fi
echo "All prepare_host.sh tests passed"
