#!/bin/sh
# Installs PhoneDots for this user, without root. "./install.sh remove" takes it away again.
set -e
here=$(cd "$(dirname "$0")" && pwd)
data=${XDG_DATA_HOME:-$HOME/.local/share}
app=$data/phonedots-app
if [ "$1" = remove ]; then
    rm -rf "$app"
    rm -f "$data/applications/phonedots.desktop" "$HOME/.local/bin/phonedots" "$data"/icons/hicolor/*/apps/phonedots.png "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/phonedots.desktop"
    echo "PhoneDots is removed."
    exit 0
fi
command -v pactl >/dev/null || echo "PhoneDots needs pactl. Install pulseaudio-utils (Fedora, Debian) or libpulse (Arch)."
mkdir -p "$data/applications" "$HOME/.local/bin"
rm -rf "$app"
cp -r "$here/app" "$app"
cp -r "$here/share/icons" "$data/"
sed "s|@PROGRAM@|\"$app/PhoneDots\"|" "$here/phonedots.desktop" > "$data/applications/phonedots.desktop"
ln -sf "$app/PhoneDots" "$HOME/.local/bin/phonedots"
update-desktop-database "$data/applications" 2>/dev/null || true
gtk-update-icon-cache -q "$data/icons/hicolor" 2>/dev/null || true
echo "PhoneDots is installed. Find it in the applications menu."
