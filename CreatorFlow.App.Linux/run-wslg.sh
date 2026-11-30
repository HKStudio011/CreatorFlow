#!/usr/bin/env bash
# Run CreatorFlow.App.Linux on WSLg (tested: Kali WSL2 + WSLg).
#
# Why these env vars (verified 2026-11-30, see specs/001-linux-gtk4-target/evidence):
#   - GDK_BACKEND=wayland: on WSLg the X11 backend leaves the GTK window at 1x1 px
#     (reproduced with the official maui-linux-gtk4 template too).
#   - Full WSLg env (WAYLAND_DISPLAY/XDG_RUNTIME_DIR/PULSE_SERVER): required for
#     the wayland path; non-login WSL shells don't always inherit them.
#   - GSK_RENDERER=cairo: /dev/dri is permission-denied on WSLg -> no GPU; software
#     rendering (same as maui-labs CI).
#   - dbus-run-session: GTK4 apps need a session bus; WSL has none by default.
set -euo pipefail

export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
# Prepend: the SDK installed by dotnet-install.sh must win over any older
# distro-provided dotnet (e.g. /usr/bin/dotnet on Ubuntu).
export PATH="$DOTNET_ROOT:$PATH"
export DISPLAY="${DISPLAY:-:0}"
export WAYLAND_DISPLAY="${WAYLAND_DISPLAY:-wayland-0}"
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/mnt/wslg/runtime-dir}"
export PULSE_SERVER="${PULSE_SERVER:-/mnt/wslg/PulseServer}"
export GDK_BACKEND="${GDK_BACKEND:-wayland}"
export GSK_RENDERER="${GSK_RENDERER:-cairo}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR/.."

# Frontend assets are gitignored (vite build output). Fail fast with guidance
# instead of opening an unstyled app (Tailwind CSS/JS missing).
for asset in main.js styles.css; do
  if [ ! -f "CreatorFlow.UI/wwwroot/build/assets/$asset" ]; then
    echo "ERROR: CreatorFlow.UI/wwwroot/build/assets/$asset not found." >&2
    echo "Build the frontend first (needs Node.js/npm):" >&2
    echo "  cd CreatorFlow.UI/vite-project && npm ci && npm run build" >&2
    echo "(can be done on the Windows host when running via /mnt/<drive>/...)" >&2
    exit 1
  fi
done

exec dbus-run-session -- dotnet run --project CreatorFlow.App.Linux/CreatorFlow.App.Linux.csproj "$@"
