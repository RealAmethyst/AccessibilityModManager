#!/bin/sh
# Builds the Steam plugin: the folder Decky Loader loads, out/accessibility-mod-manager, and the
# ZIP users install from, out/accessibility-mod-manager-steam.zip. The build runs in a local
# folder because pnpm's dependency links need a filesystem with symlinks, which network shares
# often lack. Set PLUGIN_BUILD_DIR to choose that folder.
set -eu
source_dir=$(cd "$(dirname "$0")" && pwd)
build_dir=${PLUGIN_BUILD_DIR:-"$HOME/.cache/accessibility-mod-manager-steam-build"}
mkdir -p "$build_dir"
rsync -a --delete --exclude node_modules --exclude dist --exclude out --exclude .git "$source_dir/" "$build_dir/"
cd "$build_dir"
# The plugin carries the manager's version, so Decky's plugin list shows which release it matches.
manager_project="$source_dir/../src/AccessibilityModManager.LinuxApp/AccessibilityModManager.LinuxApp.csproj"
if [ -f "$manager_project" ]; then
    python3 -I - "$manager_project" package.json <<'PY'
import json, sys, xml.etree.ElementTree as ET
version = ET.parse(sys.argv[1]).findtext(".//Version")
if not version:
    raise SystemExit("The manager project has no version")
with open(sys.argv[2], encoding="utf-8") as file:
    package = json.load(file)
package["version"] = version
with open(sys.argv[2], "w", encoding="utf-8") as file:
    json.dump(package, file, indent=2)
    file.write("\n")
PY
fi
npx -y pnpm@9 install --frozen-lockfile
npx -y pnpm@9 exec tsc --noEmit
npx -y pnpm@9 run build
package_dir="$build_dir/out/accessibility-mod-manager"
rm -rf "$package_dir" "$build_dir/out/accessibility-mod-manager-steam.zip"
mkdir -p "$package_dir/dist"
cp dist/index.js "$package_dir/dist/"
cp main.py plugin.json package.json LICENSE README.md "$package_dir/"
# Decky Loader installs a ZIP whose single top folder holds the plugin.
python3 -I - "$build_dir/out" <<'PY'
import os, sys, zipfile
out = sys.argv[1]
with zipfile.ZipFile(os.path.join(out, "accessibility-mod-manager-steam.zip"), "w", zipfile.ZIP_DEFLATED) as archive:
    for root, _, files in os.walk(os.path.join(out, "accessibility-mod-manager")):
        for name in sorted(files):
            path = os.path.join(root, name)
            archive.write(path, os.path.relpath(path, out))
PY
echo "Built $package_dir and $build_dir/out/accessibility-mod-manager-steam.zip"
