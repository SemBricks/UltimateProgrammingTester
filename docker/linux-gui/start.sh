#!/usr/bin/env bash
# Starts the virtual desktop, the VNC server (container-internal only), noVNC on :6080 and the app.
set -euo pipefail
Xvfb :1 -screen 0 1600x1000x24 -nolisten tcp &
sleep 1
fluxbox >/tmp/fluxbox.log 2>&1 &
# VNC listens on localhost inside the container only; noVNC is the single entry point.
# A password is required, so a web page open in your browser cannot silently connect to localhost:6080.
# Set VNC_PASSWORD yourself, or a random one is generated and printed (see: docker logs upt-linux-gui).
VNC_PASSWORD="${VNC_PASSWORD:-$(head -c 12 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 12)}"
mkdir -p "$HOME/.vnc"
x11vnc -storepasswd "$VNC_PASSWORD" "$HOME/.vnc/passwd" >/dev/null 2>&1
echo "noVNC password: $VNC_PASSWORD"
unset VNC_PASSWORD
x11vnc -display :1 -localhost -forever -shared -rfbauth "$HOME/.vnc/passwd" -quiet -rfbport 5900 >/tmp/x11vnc.log 2>&1 &
websockify --web /usr/share/novnc 6080 localhost:5900 >/tmp/novnc.log 2>&1 &
# Keep the app running: if it is closed, start it again.
while true; do
  /opt/upt/UltimateProgrammingTester >/tmp/app.log 2>&1 || true
  sleep 2
done
