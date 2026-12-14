#!/bin/bash
set -euo pipefail

kit_dir="$(cd "$(dirname "$0")/.." && pwd)"
project_root="${1:-$(pwd)}"
config_path="${2:-$project_root/desktop-kit.json}"
output_app="${3:-}"

if [[ ! -f "$config_path" ]]; then
  echo "Missing config file: $config_path" >&2
  exit 1
fi

read_cfg() {
  python3 - "$config_path" "$1" <<'PY'
import json, sys
data = json.load(open(sys.argv[1], encoding='utf-8'))
cur = data
for part in sys.argv[2].split('.'):
    cur = cur[part]
print(cur)
PY
}

app_name="$(read_cfg appName)"
app_id="$(read_cfg appId)"
version_file="$(read_cfg versionFile)"
ui_port="$(read_cfg ports.installedUi)"
api_port="$(read_cfg ports.installedApi)"
ui_ready="$(read_cfg healthCheck.uiReadyPath)"
api_ready="$(read_cfg healthCheck.apiReadyPath)"
start_entry="$(read_cfg startCommand.entry)"
mac_icon="$(read_cfg packaging.macIcon)"
min_os="$(read_cfg packaging.macMinimumSystemVersion)"
splash_rel="$(read_cfg packaging.splashHtml)"

if [[ -z "$output_app" ]]; then
  output_app="/Applications/${app_name}.app"
fi

cd "$project_root"
version="$(/usr/bin/plutil -extract version raw "$project_root/$version_file")"
NODE_OPTIONS="${NODE_OPTIONS:---max-old-space-size=1536}" npx vite build

staging="$(mktemp -d)"
trap 'rm -rf "$staging"' EXIT
bundle="$staging/${app_name}.app"
contents="$bundle/Contents"
mkdir -p "$contents/MacOS" "$contents/Resources"

/usr/bin/ditto "$project_root/dist" "$contents/Resources/Workbench"
if [[ -f "$project_root/$splash_rel" ]]; then
  cp "$project_root/$splash_rel" "$contents/Resources/Splash.html"
else
  cp "$kit_dir/templates/splash.html" "$contents/Resources/Splash.html"
fi

/usr/bin/swiftc -O "$kit_dir/host-mac/DesktopHost.swift" -o "$contents/MacOS/$app_name"

icon_src="$project_root/$mac_icon"
if [[ -f "$icon_src" ]]; then
  iconset="$staging/App.iconset"
  mkdir -p "$iconset"
  for size in 16 32 128 256 512; do
    /usr/bin/sips -z "$size" "$size" "$icon_src" --out "$iconset/icon_${size}x${size}.png" >/dev/null
    /usr/bin/sips -z "$((size * 2))" "$((size * 2))" "$icon_src" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
  done
  /usr/bin/iconutil -c icns "$iconset" -o "$contents/Resources/App.icns"
fi

plist="$contents/Info.plist"
/usr/bin/plutil -create xml1 "$plist"
/usr/bin/plutil -insert CFBundleName -string "$app_name" "$plist"
/usr/bin/plutil -insert CFBundleDisplayName -string "$app_name" "$plist"
/usr/bin/plutil -insert CFBundleIdentifier -string "$app_id" "$plist"
/usr/bin/plutil -insert CFBundleExecutable -string "$app_name" "$plist"
/usr/bin/plutil -insert CFBundlePackageType -string APPL "$plist"
/usr/bin/plutil -insert CFBundleIconFile -string App "$plist"
/usr/bin/plutil -insert CFBundleShortVersionString -string "$version" "$plist"
/usr/bin/plutil -insert CFBundleVersion -string "$version" "$plist"
/usr/bin/plutil -insert LSMinimumSystemVersion -string "$min_os" "$plist"
/usr/bin/plutil -insert DesktopAppName -string "$app_name" "$plist"
/usr/bin/plutil -insert DesktopWorkspace -string "$project_root" "$plist"
/usr/bin/plutil -insert DesktopUiPort -integer "$ui_port" "$plist"
/usr/bin/plutil -insert DesktopApiPort -integer "$api_port" "$plist"
/usr/bin/plutil -insert DesktopUiReadyPath -string "$ui_ready" "$plist"
/usr/bin/plutil -insert DesktopApiReadyPath -string "$api_ready" "$plist"
/usr/bin/plutil -insert DesktopStartEntry -string "$start_entry" "$plist"

/usr/bin/codesign --force --sign - "$bundle"
/usr/bin/codesign --verify "$bundle"

if [[ -e "$output_app" ]]; then
  backup="${output_app}.bak"
  rm -rf "$backup"
  mv "$output_app" "$backup"
  mv "$bundle" "$output_app"
  rm -rf "$backup"
else
  mv "$bundle" "$output_app"
fi

echo "Built macOS app: $output_app (v$version)"
