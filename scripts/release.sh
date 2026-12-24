#!/usr/bin/env bash
#
# Build, check and package Moving Objects and, with --publish, release it.
#
#   Liftoff.MovingObjects-Race-<version>.zip  flies Moving Objects tracks, on Liftoff 1.x and 2.0
#
# It's laid out BepInEx-relative and carries the patcher, which is required to fly: it adds the
# mo_* fields to Assembly-CSharp that tracks are read into. From 1.4.0 only this race build is
# released. The full build with the track editor (the Release configuration) is retired: it works
# only on Liftoff 1.x, whose editor 2.0 replaced, and track authors are pointed at the JMT Track
# Builder (https://builder.jmtfpv.com) instead.
#
# The plugin compiles against Liftoff 1.x's own assemblies and runs on both games, so a release
# needs both: 1.x to build against, and 2.0 (the one Steam installs) to check the build on. Neither
# can be redistributed, so releases are built here.
#
# Usage:
#   LIFTOFF_DIR=<a Liftoff 1.x folder> scripts/release.sh              # build, check and package
#   LIFTOFF_DIR=<a Liftoff 1.x folder> scripts/release.sh --publish    # ... then publish: the zip
#                                                                      # on GitHub and the JMT site
#
# LIFTOFF_DIR needs only Liftoff_Data/Managed in it. LIFTOFF2_DIR overrides where 2.0 is; Steam's
# folders are tried without it. --publish needs a tag v<version> pushed and checked out, `gh` signed
# in, JMT's release signing key, and a JMT release key in JMT_RELEASE_TOKEN or as a
# `jmt-release-token:<key>` line in the .env of the folder above this repo. Neither key is ever
# printed. JMT_SITE_URL overrides the site.
#
# Needs: bash, git, dotnet, python 3, and for --publish curl, openssl and gh. Nothing else: no
# zip and no sha256sum, so it runs the same in Git Bash on Windows as on Linux.

set -euo pipefail

cd "$(dirname "$0")/.."

publish=0
[ "${1:-}" = "--publish" ] && publish=1

# Windows has a `python3` that only opens the Store; try it before trusting it.
if python3 -c '' >/dev/null 2>&1; then py=python3; else py=python; fi
"$py" -c 'import sys; sys.exit(0 if sys.version_info >= (3, 8) else 1)' \
  || { echo "!! python 3.8 or later is needed" >&2; exit 1; }

name=Liftoff.MovingObjects
product=movingobjects
version=$(grep -oP '(?<=<Version>)[^<]+' "$name/$name.csproj")
tag="v$version"
outdir="dist/$tag"
zip="$name-Race-$version.zip"
# The JMT site keeps one fixed name per product; the JMT FPV app installs by it.
site_zip="$name-Race.zip"

echo "==> version $version  tag $tag  revision $(git rev-parse --short HEAD)"

grep -q "^## \[$version\]" CHANGELOG.md \
  || { echo "!! CHANGELOG.md has no '## [$version]' section" >&2; exit 1; }

if [ "$publish" -eq 1 ]; then
  if [ -n "$(git status --porcelain)" ]; then
    echo "!! working tree is dirty: the build would not match any commit" >&2
    git status --short >&2
    exit 1
  fi
  if ! git rev-parse "$tag" >/dev/null 2>&1; then
    echo "!! tag $tag does not exist: create and push it first" >&2
    exit 1
  fi
  if [ "$(git rev-parse HEAD)" != "$(git rev-parse "$tag^{commit}")" ]; then
    echo "!! HEAD is not $tag: check out the tag before building a release" >&2
    exit 1
  fi
fi

# ---------------------------------------------------------------- the two games

managed="${LIFTOFF_DIR:-}/Liftoff_Data/Managed"
[ -n "${LIFTOFF_DIR:-}" ] && [ -f "$managed/Assembly-CSharp.dll" ] \
  || { echo "!! set LIFTOFF_DIR to a folder with Liftoff 1.x's Liftoff_Data/Managed in it" >&2; exit 1; }

if [ -z "${LIFTOFF2_DIR:-}" ]; then
  for dir in "$HOME/.local/share/Steam/steamapps/common/Liftoff" "$HOME/.steam/steam/steamapps/common/Liftoff" \
             "/c/Program Files (x86)/Steam/steamapps/common/Liftoff"; do
    [ -d "$dir/Liftoff_Data/Managed" ] && { LIFTOFF2_DIR=$dir; break; }
  done
fi
managed2="${LIFTOFF2_DIR:-}/Liftoff_Data/Managed"
[ -f "$managed2/Assembly-CSharp.dll" ] || { echo "!! Liftoff 2.0 not found; set LIFTOFF2_DIR" >&2; exit 1; }

# This before anything is built: a plugin compiled against 2.0 doesn't load on 1.x.
helper() { dotnet run --project tools/PatchHelper/PatchHelper.csproj -c Release -v quiet -- "$@"; }
is_2() { helper hastype "$1/Assembly-CSharp.dll" TrackBlueprintTrigger; }
found=0; is_2 "$managed" || found=$?
case $found in
  0) echo "!! LIFTOFF_DIR is Liftoff 2.0; the plugin is built against 1.x" >&2; exit 1 ;;
  3) ;;
  *) echo "!! could not tell which Liftoff LIFTOFF_DIR is" >&2; exit 1 ;;
esac
found=0; is_2 "$managed2" || found=$?
[ "$found" -eq 0 ] || { echo "!! $LIFTOFF2_DIR is not Liftoff 2.0; set LIFTOFF2_DIR" >&2; exit 1; }

# ---------------------------------------------------------------- build (as build.ps1 does)

echo "==> copying engine DLLs from $managed"
mkdir -p lib
for dll in UnityEngine UnityEngine.AssetBundleModule UnityEngine.CoreModule UnityEngine.IMGUIModule \
           UnityEngine.InputLegacyModule UnityEngine.PhysicsModule UnityEngine.UI \
           UnityEngine.TextRenderingModule UnityEngine.UIElementsModule \
           UnityEngine.ImageConversionModule UnityEngine.AudioModule \
           PhotonUnityNetworking PhotonRealtime Photon3Unity3D; do
  cp "$managed/$dll.dll" lib/
done

rm -rf bin

echo "==> building the patcher"
dotnet build "$name.Patcher/$name.Patcher.csproj" -c Release --no-incremental -v quiet -nologo

echo "==> patching both games' Assembly-CSharp.dll"
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
helper "$managed/Assembly-CSharp.dll" lib/Assembly-CSharp.dll
helper "$managed2/Assembly-CSharp.dll" "$scratch/Assembly-CSharp.dll"

echo "==> building the plugin (Race)"
dotnet build "$name/$name.csproj" -c Race --no-incremental -v quiet -nologo

plugin="bin/Race/BepInEx/plugins/$name.dll"
deps="bin/Race/BepInEx/plugins/$name.deps.json"
patcher="bin/Release/BepInEx/patchers/$name.Patcher.dll"
[ -f "$plugin" ] && [ -f "$deps" ] && [ -f "$patcher" ] || { echo "!! the build is missing a file" >&2; exit 1; }

# ---------------------------------------------------------------- check

echo "==> checking the rules"
dotnet run --project tools/MotionCheck/MotionCheck.csproj -c Release -v quiet \
  || { echo "!! MotionCheck failed: not packaging" >&2; exit 1; }

echo "==> checking the build against Liftoff 1.x"
helper linkcheck "$plugin" lib/Assembly-CSharp.dll "$managed" \
  || { echo "!! the build does not fit Liftoff 1.x: not packaging" >&2; exit 1; }
echo "==> checking the build against Liftoff 2.0"
helper linkcheck "$plugin" "$scratch/Assembly-CSharp.dll" "$managed2" \
  || { echo "!! the build does not fit Liftoff 2.0: not packaging" >&2; exit 1; }

# ---------------------------------------------------------------- package

echo "==> packaging"
rm -rf "$outdir" && mkdir -p "$outdir"
# Fixed dates and order: the same commit and game give the same zip, byte for byte.
"$py" - "$outdir/$zip" "$plugin" "$deps" "$patcher" <<'PACK'
import sys, zipfile
out, plugin, deps, patcher = sys.argv[1:5]
entries = [
    ("BepInEx/patchers/Liftoff.MovingObjects.Patcher.dll", patcher),
    ("BepInEx/plugins/Liftoff.MovingObjects.deps.json", deps),
    ("BepInEx/plugins/Liftoff.MovingObjects.dll", plugin),
]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
    for arcname, path in entries:
        info = zipfile.ZipInfo(arcname, date_time=(2026, 1, 1, 0, 0, 0))
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o644 << 16
        with open(path, "rb") as source:
            archive.writestr(info, source.read())
PACK
cp "$outdir/$zip" "$outdir/$site_zip"
# Written by Python, in the `hash  name` form with plain line ends, wherever this runs.
"$py" - "$outdir" "$zip" "$site_zip" <<'SUMS'
import hashlib, os, sys
folder, names = sys.argv[1], sys.argv[2:]
with open(os.path.join(folder, "SHA256SUMS.txt"), "w", newline="\n") as sums:
    for name in names:
        with open(os.path.join(folder, name), "rb") as f:
            sums.write("%s  %s\n" % (hashlib.sha256(f.read()).hexdigest(), name))
SUMS

echo
ls -l "$outdir"
cat "$outdir/SHA256SUMS.txt"
echo

if [ "$publish" -eq 0 ]; then
  echo "==> release files in $outdir; publish them with scripts/release.sh --publish"
  exit 0
fi

# The release notes are this version's CHANGELOG section.
notes=$(awk -v v="$version" '
  $0 ~ "^## \\[" v "\\]" { on = 1; next }
  on && /^## \[/ { exit }
  on { print }
' CHANGELOG.md | sed '/./,$!d')

# ---------------------------------------------------------------- keys, before anything is published

site="${JMT_SITE_URL:-https://jmtfpv.com}"
site="${site%/}"
token="${JMT_RELEASE_TOKEN:-}"
if [ -z "$token" ] && [ -f ../.env ]; then
  token=$(sed -n 's/^[[:space:]]*jmt-release-token[[:space:]]*[:=][[:space:]]*//p' ../.env | head -1 | tr -d '[:space:]')
fi
[ -n "$token" ] || { echo "!! no release key: make one at $site/admin, then set JMT_RELEASE_TOKEN or add jmt-release-token:<key> to ../.env" >&2; exit 1; }

# Each file is also signed with JMT's offline release signing key, which the JMT FPV app checks
# before installing: JMT_RELEASE_SIGNING_KEY, or ~/.jmtfpv-release-key/release-signing-key.pem.
# Its passphrase is asked for once (or read from JMT_RELEASE_KEY_PASSPHRASE). Without the key
# file it stops: the app refuses unsigned releases.
signing_key="${JMT_RELEASE_SIGNING_KEY:-$HOME/.jmtfpv-release-key/release-signing-key.pem}"
if [ -f "$signing_key" ]; then
  if [ -z "${JMT_RELEASE_KEY_PASSPHRASE:-}" ]; then
    read -rsp "    release signing key passphrase: " JMT_RELEASE_KEY_PASSPHRASE; echo
  fi
  export JMT_RELEASE_KEY_PASSPHRASE
  # Tried once before anything is uploaded, so a wrong passphrase leaves no half-made release.
  openssl pkey -in "$signing_key" -passin env:JMT_RELEASE_KEY_PASSPHRASE -noout 2>/dev/null \
    || { echo "!! could not open the release signing key at $signing_key: wrong passphrase?" >&2; exit 1; }
else
  echo "!! no release signing key at $signing_key: the app refuses unsigned releases" >&2
  exit 1
fi

# `&signature=...` for one file (product version name sha256).
signature_param() {
  local msg sig
  msg=$(mktemp)
  printf 'jmtfpv-release-v1\n%s\n%s\n%s\n%s' "$1" "$2" "$3" "$4" > "$msg"
  sig=$(openssl pkeyutl -sign -inkey "$signing_key" -passin env:JMT_RELEASE_KEY_PASSPHRASE -rawin -in "$msg" | base64 | tr -d '\n')
  rm -f "$msg"
  [ ${#sig} -eq 88 ] || { echo "!! signing $3 failed" >&2; exit 1; }
  sig=${sig//+/%2B}; sig=${sig//\//%2F}; sig=${sig//=/%3D}
  printf '&signature=%s' "$sig"
}

# One request; the answer body on stdout, and a refusal is fatal with the site's reason.
call() {
  local method=$1 path=$2; shift 2
  local out code
  out=$(mktemp)
  code=$(curl -sS -o "$out" -w '%{http_code}' -X "$method" -H "authorization: Bearer $token" "$@" "$site$path")
  if [ "$code" -lt 200 ] || [ "$code" -ge 300 ]; then
    echo "!! $method $path: $code $(head -c 300 "$out")" >&2
    rm -f "$out"
    exit 1
  fi
  cat "$out"
  rm -f "$out"
}

# ---------------------------------------------------------------- the JMT site's draft

# Made before GitHub is touched: if the site refuses, nothing has been published anywhere.
releases=$(call GET /api/admin/releases)
echo "==> publishing $product $version to $site"
existing=$(printf '%s' "$releases" | "$py" -c '
import json, sys
for r in json.load(sys.stdin):
    if r["product"] == sys.argv[1] and r["version"] == sys.argv[2]:
        print(r["id"], r["status"])
' "$product" "$version" | tr -d '\r')
id=${existing%% *}
status=${existing#* }

if [ "$status" = "published" ]; then
  echo "    $version is already published: nothing to do"
  exit 0
fi
if [ -z "$id" ]; then
  body=$("$py" -c 'import json, sys; print(json.dumps({"product": sys.argv[1], "version": sys.argv[2], "notes": sys.argv[3]}))' "$product" "$version" "$notes")
  created=$(call POST /api/admin/releases -H 'content-type: application/json' --data-binary "$body")
  id=$(printf '%s' "$created" | "$py" -c 'import json, sys; print(json.load(sys.stdin)["id"])' | tr -d '\r')
  echo "    created the draft"
else
  echo "    carrying on with the $status release already there"
fi

# ---------------------------------------------------------------- GitHub

echo "==> publishing $tag on GitHub"
if gh release view "$tag" >/dev/null 2>&1; then
  gh release upload "$tag" "$outdir/$zip" "$outdir/SHA256SUMS.txt" --clobber
  echo "    uploaded the zip to the existing release"
else
  gh release create "$tag" "$outdir/$zip" "$outdir/SHA256SUMS.txt" --title "$tag" --notes "$notes"
  echo "    created the release"
fi

# ---------------------------------------------------------------- the JMT site's file

sum=$(awk -v f="$site_zip" '$2 == f { print $1 }' "$outdir/SHA256SUMS.txt")
# Outside the call: a signing failure has to stop the script, not upload unsigned.
sigq=$(signature_param "$product" "$version" "$site_zip" "$sum") || exit 1
call PUT "/api/admin/releases/$id/files/$site_zip?sha256=$sum$sigq" \
  -H 'content-type: application/octet-stream' --data-binary "@$outdir/$site_zip" >/dev/null
echo "    uploaded $site_zip (checked, signed)"

call POST "/api/admin/releases/$id/publish" >/dev/null
echo "==> published $product $version; the JMT FPV app installs it from the JMT site"
