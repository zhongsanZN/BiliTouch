#!/usr/bin/env bash
# Run from a Linux shell or Git Bash with MSYS=winsymlinks:lnk for simulated links.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
tests="$(mktemp -d "${TMPDIR:-/tmp}/bilitouch-check.XXXXXXXX")"
cleanup() {
    local actual prefix
    actual="$(readlink -f -- "$tests")"
    prefix="$(readlink -f -- "${TMPDIR:-/tmp}")"
    [[ "$actual" == "$prefix"/bilitouch-check.???????? ]] && rm -rf -- "$actual"
}
trap cleanup EXIT
export HOME="$tests/home dir"
app="$HOME/.local/share/bilitouch-app"
src="$tests/release"
mkdir -p "$src/Assets" "$HOME"
cp tools/linux-install.sh "$src/install.sh"
for f in BiliTouch BiliTouch.dll bilitouch-run.sh Assets/app.png; do printf initial > "$src/$f"; done
bash -n "$src/install.sh"
bash "$src/install.sh"
test -L "$HOME/.local/bin/bilitouch"
grep -q 'bilitouch-run.sh' "$HOME/.local/share/applications/bilitouch.desktop"
echo PASS_FRESH
bash "$app/install.sh"
test "$(cat "$app/BiliTouch")" = initial
echo PASS_SELF
printf second > "$src/BiliTouch"
bash "$src/install.sh"
test "$(cat "$HOME/.local/share"/.bilitouch-*.previous/BiliTouch)" = initial
test "$(cat "$app/BiliTouch")" = second
echo PASS_UPDATE_AND_BACKUP
printf third > "$src/BiliTouch"
mv() {
  if [[ "$3" == *install.* && "$3" != *.previous && "$4" == */bilitouch-app ]]; then return 1; fi
  command mv "$@"
}
export -f mv
if bash "$src/install.sh"; then exit 10; fi
test "$(cat "$app/BiliTouch")" = second
unset -f mv
echo PASS_ROLLBACK
: > "$src/BiliTouch.dll"
if bash "$src/install.sh"; then exit 11; fi
test "$(cat "$app/BiliTouch")" = second
echo PASS_BROKEN
printf dummy > "$src/BiliTouch.dll"
mv "$app" "$HOME/other"
ln -s "$HOME/other" "$app"
if bash "$src/install.sh"; then exit 12; fi
test "$(cat "$app/BiliTouch")" = second
echo PASS_SYMLINK
