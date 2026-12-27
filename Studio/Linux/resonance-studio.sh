#!/usr/bin/env bash
# Runs Resonance Toolkit: Studio on Linux, through Proton (umu-launcher).
#
# Put this file next to ResonanceToolkitStudio.exe and run it. Nothing has to be installed on the system, so it also runs
# on image-based ones (Bazzite, SteamOS, Silverblue): it only needs bash and Python 3.10+. The first start downloads
# Microsoft's .NET Desktop Runtime, and umu-launcher when the system has none, and makes a Wine prefix of its own; the
# game's prefix and files are not changed.
#
#   PROTONPATH      the Proton to use (default: the newest installed GE-Proton, else umu downloads one)
#   WUWA_DIR        the game's folder, when it is not found in the Steam libraries
#   RESONANCE_HOME  where the prefix and the downloads go (default: ~/.local/share/resonance-studio)
set -euo pipefail

here=$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")" && pwd)
exe="$here/ResonanceToolkitStudio.exe"
data="${RESONANCE_HOME:-${XDG_DATA_HOME:-$HOME/.local/share}/resonance-studio}"
dotnet_version=10.0
steam_app=3513350
umu_version=1.4.4
umu_sha256=eb590691841f7fad3fc3ad8fd5db4ccb87849fe7948e62b28ece7a4ee48cc851

die() { echo "resonance-studio: $*" >&2; exit 1; }
download() {
    local try
    for try in 1 2 3 4; do
        python3 -c 'import sys, urllib.request; urllib.request.urlretrieve(sys.argv[1], sys.argv[2])' "$1" "$2" 2>"$tmp/error" && return
        [ "$try" = 4 ] || sleep 2
    done
    die "could not download $1: $(tail -n 1 "$tmp/error")"
}
winpath() { printf 'Z:%s' "${1//\//\\}"; }

[ -f "$exe" ] || die "ResonanceToolkitStudio.exe is not next to this script"
[ "$(uname -m)" = x86_64 ] || die "only x86_64 is supported"
[ "$(id -u)" != 0 ] || die "do not run this as root"
command -v python3 >/dev/null || die "python3 is missing, please install it"
python3 -c 'import sys; sys.exit(sys.version_info < (3, 10))' || die "Python 3.10 or newer is needed"
mkdir -p "$data"
data=$(cd "$data" && pwd)

# --- one start at a time ---------------------------------------------------------------------------------------------
# A Proton session lasts until its last window closes: a folder window left open would block the next start.
exec 9>>"$data/lock"
if ! flock -n 9; then
    ! grep -qsa '\\[R]esonanceToolkitStudio\.exe' /proc/[0-9]*/cmdline || die "the Studio is already running"
    kill "$(cat "$data/lock")" 2>/dev/null || true
    flock -w 20 9 || die "the last session is still closing, please try again"
fi
echo $$ > "$data/lock"

tmp=$(mktemp -d "$data/download.XXXXXX")
trap 'rm -rf "$tmp"' EXIT

# --- umu-launcher: the system's, else its portable build -------------------------------------------------------------
if command -v umu-run >/dev/null; then
    umu="umu-run"
else
    umu="$data/umu-$umu_version/umu/umu-run"
    if [ ! -x "$umu" ]; then
        echo "Downloading umu-launcher $umu_version..."
        download "https://github.com/Open-Wine-Components/umu-launcher/releases/download/$umu_version/umu-launcher-$umu_version-zipapp.tar" "$tmp/umu.tar"
        echo "$umu_sha256  $tmp/umu.tar" | sha256sum -c --quiet || die "the umu-launcher download is damaged"
        mkdir -p "$data/umu-$umu_version"
        python3 -c 'import sys, tarfile; tarfile.open(sys.argv[1]).extractall(sys.argv[2])' "$tmp/umu.tar" "$data/umu-$umu_version" 2>/dev/null
    fi
fi

# --- .NET Desktop Runtime --------------------------------------------------------------------------------------------
if [ ! -f "$data/dotnet/.complete" ]; then
    echo "Downloading the .NET $dotnet_version Desktop Runtime..."
    for name in dotnet-runtime windowsdesktop-runtime; do
        download "https://aka.ms/dotnet/$dotnet_version/$name-win-x64.zip" "$tmp/$name.zip"
        python3 -m zipfile -e "$tmp/$name.zip" "$data/dotnet"
    done
    touch "$data/dotnet/.complete"
fi

# --- Proton ---------------------------------------------------------------------------------------------------------
if [ -z "${PROTONPATH:-}" ]; then
    PROTONPATH=$(find -L "$HOME/.steam/root/compatibilitytools.d" "$HOME/.local/share/Steam/compatibilitytools.d" \
        -maxdepth 1 -type d -name 'GE-Proton[0-9]*' 2>/dev/null | sort -V | tail -n 1 || true)
fi
export PROTONPATH="${PROTONPATH:-GE-Proton}"
export WINEPREFIX="$data/prefix" GAMEID=umu-resonance-studio STORE=none
export DOTNET_ROOT; DOTNET_ROOT=$(winpath "$data/dotnet")

# --- the game: every Steam library that lists it --------------------------------------------------------------------
find_game() {
    local steam library name
    for steam in "$HOME/.local/share/Steam" "$HOME/.steam/steam" "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam"; do
        [ -f "$steam/steamapps/libraryfolders.vdf" ] || continue
        while IFS= read -r library; do
            [ -f "$library/steamapps/appmanifest_$steam_app.acf" ] || continue
            name=$(sed -n 's/^[[:space:]]*"installdir"[[:space:]]*"\(.*\)".*/\1/p' "$library/steamapps/appmanifest_$steam_app.acf" | head -n 1)
            [ -d "$library/steamapps/common/$name" ] && { printf '%s' "$library/steamapps/common/$name"; return; }
        done < <(echo "$steam"; sed -n 's/^[[:space:]]*"path"[[:space:]]*"\(.*\)".*/\1/p' "$steam/steamapps/libraryfolders.vdf")
    done
}
game="${WUWA_DIR:-$(find_game)}"
[ -n "$game" ] || echo "Wuthering Waves was not found in Steam: choose its folder in the Studio, or set WUWA_DIR."

# The map export reads Content/Paks and Content/HD but not Content/UHD, the game's Ultra HD textures: name the folders for
# it. Can go once wuwa_extract looks there itself.
for content in "$game/Wuthering Waves Game/Client/Content" "$game/Client/Content"; do
    if [ -n "$game" ] && [ -z "${WUWA_PAKS:-}" ] && [ -d "$content/Paks" ] && [ -d "$content/UHD" ]; then
        WUWA_PAKS="$(winpath "$content/Paks");$(winpath "$content/UHD")"
        [ ! -d "$content/HD" ] || WUWA_PAKS="$WUWA_PAKS;$(winpath "$content/HD")"
        export WUWA_PAKS
    fi
done

# --- settings of the prefix: written when they change ---------------------------------------------------------------
settings=$(
    echo 'Windows Registry Editor Version 5.00'
    echo
    # WPF draws in software: its Direct3D 9 output can close the window at start under Proton
    echo '[HKEY_CURRENT_USER\Software\Microsoft\Avalon.Graphics]'
    echo '"DisableHWAcceleration"=dword:00000001'
    echo
    # the icon font written below
    echo '[HKEY_LOCAL_MACHINE\Software\Microsoft\Windows NT\CurrentVersion\Fonts]'
    echo '"Segoe MDL2 Assets (TrueType)"="segmdl2.ttf"'
    if [ -n "$game" ]; then
        path=$(winpath "$game")
        echo
        # the Studio looks for the game in the list of installed programs
        echo '[HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\WutheringWavesLinux]'
        echo '"DisplayName"="Wuthering Waves"'
        printf '"InstallLocation"="%s"\n' "${path//\\/\\\\}"
    fi
)
if [ "$(cat "$data/settings.txt" 2>/dev/null)" != "$settings" ]; then
    echo "Setting up the Wine prefix..."
    printf '%s\n' "$settings" |
        python3 -c 'import sys; open(sys.argv[1], "w", encoding="utf-16", newline="\r\n").write(sys.stdin.buffer.read().decode())' "$tmp/settings.reg"
    "$umu" regedit /S "$(winpath "$tmp/settings.reg")"
    printf '%s\n' "$settings" > "$data/settings.txt"
fi

# --- the Studio's small icons ----------------------------------------------------------------------------------------
# Wine has no "Segoe MDL2 Assets" font. This stand-in holds just the 16 icons the Studio shows, drawn from Microsoft's
# Fluent UI System Icons (Copyright (c) 2020 Microsoft Corporation, MIT License).
fonts="$WINEPREFIX/drive_c/windows/Fonts"
if [ -d "$fonts" ] && [ ! -e "$fonts/segmdl2.ttf" ]; then
    python3 -c 'import base64, sys, zlib; open(sys.argv[1], "wb").write(zlib.decompress(base64.b64decode(sys.stdin.read())))' \
        "$fonts/segmdl2.ttf" <<'FONT'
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
Qvvrr/F6sCNW4=
FONT
fi

rm -rf "$tmp"
trap - EXIT
cd "$here"
exec "$umu" "$exe" "$@"
