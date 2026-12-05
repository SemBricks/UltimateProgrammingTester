#!/usr/bin/env bash
# Starts the virtual desktop, the VNC server (container-internal only), noVNC on :6080 and the app.
set -euo pipefail
Xvfb :1 -screen 0 1600x1000x24 -nolisten tcp &
sleep 1
fluxbox >/tmp/fluxbox.log 2>&1 &
# VNC listens on localhost inside the container only; noVNC is the single entry point.
x11vnc -display :1 -localhost -forever -shared -nopw -quiet -rfbport 5900 >/tmp/x11vnc.log 2>&1 &
websockify --web /usr/share/novnc 6080 localhost:5900 >/tmp/novnc.log 2>&1 &
# Keep the app running: if it is closed, start it again.
while true; do
  /opt/upt/UltimateProgrammingTester >/tmp/app.log 2>&1 || true
  sleep 2
done
