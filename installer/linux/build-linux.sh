#!/usr/bin/env bash
set -euo pipefail

project_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
dotnet_bin=${DOTNET_BIN:-dotnet}
cc_bin=${CC_BIN:-cc}
objcopy_bin=${OBJCOPY_BIN:-objcopy}
readelf_bin=${READELF_BIN:-readelf}
curl_bin=${CURL_BIN:-curl}
output_root="$project_root/publish/linux"
dist_root="$project_root/dist"
mkdir -p -- "$dist_root"
mkdir -p -- "$output_root"
final="$output_root/AccessibilityModManager-linux-x64"
stage=$(mktemp -d "${TMPDIR:-/tmp}/amm-linux-stage-XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT

"$dotnet_bin" publish \
    "$project_root/src/AccessibilityModManager.LinuxApp/AccessibilityModManager.LinuxApp.csproj" \
    --configuration Release --runtime linux-x64 --self-contained true \
    --output "$stage/manager" --verbosity quiet
"$dotnet_bin" publish \
    "$project_root/src/AccessibilityModManager.AuthorCli/AccessibilityModManager.AuthorCli.csproj" \
    --configuration Release --runtime linux-x64 --self-contained true \
    --output "$stage/author" --verbosity quiet
DOTNET_BIN="$dotnet_bin" bash "$project_root/installer/linux/build-avalonia-atspi.sh" "$stage/manager"
DOTNET_BIN="$dotnet_bin" bash "$project_root/installer/linux/build-xivlauncher.sh" "$stage/manager"
"$cc_bin" -std=c11 -O2 -Wall -Wextra -Werror \
    -o "$stage/manager/steam-proton-launch" \
    "$project_root/installer/linux/steam-proton-launch.c"
# Distributions built for newer CPUs (CachyOS's x86-64-v4 packages, for example) ship C startup
# files whose GNU property note says "x86 ISA needed: x86-64-v4". The linker copies that note into
# the wrapper, and glibc then refuses to start it on any CPU without AVX-512, such as the Steam
# Deck's, with "CPU ISA level is lower than required": every Proton mod fails to launch there. The
# wrapper's own code is built for baseline x86-64, so drop the note and check nothing else asks
# for more.
"$objcopy_bin" --remove-section .note.gnu.property "$stage/manager/steam-proton-launch"
if LC_ALL=C "$readelf_bin" --notes "$stage/manager/steam-proton-launch" | grep -q 'x86 ISA needed: .*x86-64-v[234]'; then
    echo "steam-proton-launch still requires a newer CPU than baseline x86-64." >&2
    exit 1
fi
chmod 755 "$stage/manager/AccessibilityModManager.LinuxApp" \
    "$stage/manager/steam-proton-launch" \
    "$stage/author/amm-author"

# The author workflow uses gh for repository discovery and release publishing. Bundle the
# official pinned CLI so a fresh desktop installation works without an administrator account.
cache_root="${XDG_CACHE_HOME:-$HOME/.cache}/accessibility-mod-manager-build"
mkdir -p -- "$cache_root"
gh_archive="$cache_root/gh_2.102.0_linux_amd64.tar.gz"
gh_hash=bb766f710eef8ede859c18578c72c327597cd4c8a85b06001b1f3843c6019386
if [[ ! -f "$gh_archive" ]] || ! printf '%s  %s\n' "$gh_hash" "$gh_archive" | sha256sum -c --status; then
    "$curl_bin" -fL --retry 2 -o "$gh_archive" \
        https://github.com/cli/cli/releases/download/v2.102.0/gh_2.102.0_linux_amd64.tar.gz
fi
printf '%s  %s\n' "$gh_hash" "$gh_archive" | sha256sum -c --status
mkdir -p -- "$stage/author/tools"
tar -xOf "$gh_archive" gh_2.102.0_linux_amd64/bin/gh > "$stage/author/tools/gh"
tar -xOf "$gh_archive" gh_2.102.0_linux_amd64/LICENSE > "$stage/author/tools/gh-LICENSE"
chmod 755 "$stage/author/tools/gh"

backup=""
if [[ -d "$final" ]]; then
    backup="$output_root/AccessibilityModManager-linux-x64-backup-$(date -u +%Y%m%dT%H%M%SZ)"
    mv -- "$final" "$backup"
    printf 'Previous build saved: %s\n' "$backup"
fi
if ! cp -a -- "$stage" "$final" || ! diff -qr -- "$stage" "$final" >/dev/null; then
    rm -rf -- "$final"
    if [[ -n "$backup" ]]; then mv -- "$backup" "$final"; fi
    printf 'Could not verify the copied package directory. The previous build was restored.\n' >&2
    exit 1
fi
rm -rf -- "$stage"
trap - EXIT
printf 'Linux manager and author CLI built: %s\n' "$final"

# The Steam plugin keeps one file name across releases, so the setup guide's
# releases/latest/download address always reaches the newest plugin. It needs Node.js.
# Built before dist changes, so a failed plugin build leaves dist as it was.
plugin_build=${PLUGIN_BUILD_DIR:-"$cache_root/steam-plugin"}
PLUGIN_BUILD_DIR="$plugin_build" sh "$project_root/steam-plugin/build.sh"

# Keep dist limited to versioned downloads and their checksums. Build trees stay in publish.
python3 "$project_root/installer/linux/package-release.py" "$project_root" "$final" "$dist_root"
cp -- "$plugin_build/out/accessibility-mod-manager-steam.zip" "$dist_root/accessibility-mod-manager-steam.zip"
printf 'Steam plugin built: %s\n' "$dist_root/accessibility-mod-manager-steam.zip"
