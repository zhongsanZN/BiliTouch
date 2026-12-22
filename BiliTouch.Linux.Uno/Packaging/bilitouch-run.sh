#!/usr/bin/env bash
set -euo pipefail

SELF_PATH="$(readlink -f -- "${BASH_SOURCE[0]}")"
APP_DIR="$(dirname -- "$SELF_PATH")"

export LC_NUMERIC=C
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="${XDG_CACHE_HOME:-$HOME/.cache}/bilitouch-net"

# Map Windows Fluent/MDL2 icon font names to Uno's bundled uno-fluentui-assets.ttf ("Symbols")
# and register bundled HarmonyOS Sans SC / JingNanBoBoHei fonts without mutating system fontconfig.
CACHE_DIR="${XDG_CACHE_HOME:-$HOME/.cache}/bilitouch"
mkdir -p "$CACHE_DIR"
FC_FILE="$CACHE_DIR/fonts.conf"
cat > "$FC_FILE" <<EOF
<?xml version="1.0"?>
<!DOCTYPE fontconfig SYSTEM "urn:fontconfig:fonts.dtd">
<fontconfig>
  <include ignore_missing="yes">/etc/fonts/fonts.conf</include>
  <dir>${APP_DIR}/Assets/Fonts</dir>
  <dir>${APP_DIR}/Uno.Fonts.Fluent/Fonts</dir>
  <alias>
    <family>Segoe Fluent Icons</family>
    <prefer><family>Symbols</family></prefer>
  </alias>
  <alias>
    <family>Segoe MDL2 Assets</family>
    <prefer><family>Symbols</family></prefer>
  </alias>
  <alias>
    <family>Segoe UI Variable Text</family>
    <prefer><family>HarmonyOS Sans SC</family></prefer>
  </alias>
  <alias>
    <family>Microsoft YaHei UI</family>
    <prefer><family>Microsoft YaHei UI</family><family>HarmonyOS Sans SC</family></prefer>
  </alias>
</fontconfig>
EOF

export FONTCONFIG_FILE="$FC_FILE"

# Ensure Uno.UI.WebView.X11 (WebKitGTK 4.1) always embeds cleanly into X11 windows
# and resolves libwebkit2gtk-4.1.so even on distros without -dev symlinks (Debian/Ubuntu).
if [[ -n "${DISPLAY:-}" ]]; then
  export GDK_BACKEND=x11
fi
LIB_SHIM_DIR="$CACHE_DIR/lib"
if [[ ! -e /usr/lib/libwebkit2gtk-4.1.so ]]; then
  for cand in /usr/lib/aarch64-linux-gnu/libwebkit2gtk-4.1.so.0 /usr/lib/x86_64-linux-gnu/libwebkit2gtk-4.1.so.0 /usr/lib64/libwebkit2gtk-4.1.so.0 /usr/lib/libwebkit2gtk-4.1.so.0; do
    if [[ -e "$cand" ]]; then
      mkdir -p "$LIB_SHIM_DIR"
      ln -sf "$cand" "$LIB_SHIM_DIR/libwebkit2gtk-4.1.so"
      break
    fi
  done
fi
export LD_LIBRARY_PATH="${APP_DIR}${LIB_SHIM_DIR:+:$LIB_SHIM_DIR}${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"

exec "$APP_DIR/BiliTouch" "$@"
