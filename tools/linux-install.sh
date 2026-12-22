#!/usr/bin/env bash
set -euo pipefail
src="$(dirname -- "$(readlink -f -- "${BASH_SOURCE[0]}")")"
base="${HOME:?}/.local/share"
dst="$base/bilitouch-app"
bin="$HOME/.local/bin"
apps="$base/applications"
mkdir -p "$base" "$bin" "$apps"
for f in BiliTouch BiliTouch.dll bilitouch-run.sh Assets/app.png; do
    [[ -s "$src/$f" ]] || { echo "Incomplete package: $f" >&2; exit 1; }
done
[[ ! -L "$dst" ]] || { echo "Refusing symlink: $dst" >&2; exit 1; }
if [[ -e "$bin/bilitouch" && ! -L "$bin/bilitouch" ]]; then
    echo "Existing non-link: $bin/bilitouch" >&2
    exit 1
fi
if [[ "$src" -ef "$dst" ]]; then
    chmod 755 "$dst/BiliTouch" "$dst/bilitouch-run.sh" "$dst/install.sh"
else
    parent="$(readlink -f -- "$base")"
    if [[ "$parent/" == "$src/"* || "$src/" == "$parent/bilitouch-app/"* ]]; then
        echo "Extract into an independent temporary folder" >&2
        exit 1
    fi
    stage="$(mktemp -d "$base/.bilitouch-install.XXXXXXXX")"
    cp -a "$src/." "$stage/"
    chmod 755 "$stage/BiliTouch" "$stage/bilitouch-run.sh" "$stage/install.sh"
    backup=""
    if [[ -e "$dst" ]]; then
        [[ -d "$dst" && -f "$dst/BiliTouch" ]] || { echo "Unknown destination: $dst" >&2; exit 1; }
        backup="$stage.previous"
        mv -T -- "$dst" "$backup"
        echo "Previous copy: $backup"
    fi
    if ! mv -T -- "$stage" "$dst"; then
        if [[ -n "$backup" && ! -e "$dst" ]]; then mv -T -- "$backup" "$dst"; fi
        exit 1
    fi
fi
ln -sfnT "$dst/bilitouch-run.sh" "$bin/bilitouch"
cat > "$apps/bilitouch.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=BiliTouch
Comment=BiliTouch (Uno Skia Linux)
Exec="$dst/bilitouch-run.sh" %U
Icon=$dst/Assets/app.png
Terminal=false
Categories=AudioVideo;Video;Network;
StartupWMClass=BiliTouch
EOF
echo "Installed to $dst"
