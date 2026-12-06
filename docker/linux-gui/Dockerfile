# Linux test desktop for Ultimate Programming Tester.
# Runs the published linux-x64 build on a virtual X display, viewable in a browser via noVNC.
#   build:  docker build -f docker/linux-gui/Dockerfile -t upt-linux-gui .        (after scripts/publish.sh linux-x64)
#   run:    docker run -d --name upt-linux-gui -p 127.0.0.1:6080:6080 -v upt-linux-data:/home/tester/.local/share upt-linux-gui
#   open:   http://localhost:6080/vnc.html?autoconnect=1&resize=remote
# Pinned to an exact image (ubuntu:26.04 as of 2026-12-06) so a rebuild cannot silently pull something else.
FROM ubuntu:26.04@sha256:a8417def3fc37c2d8cf513fe69ef871d415a45a27847779fae461c5047710edd

ENV DEBIAN_FRONTEND=noninteractive \
    LANG=C.UTF-8 \
    DISPLAY=:1

# Desktop: Xvfb (virtual screen), fluxbox (window manager), x11vnc + noVNC (browser access).
# Toolchain: build-essential + clang — Rust, C and C++ need the system C compiler/linker on Linux.
# Runtime libraries the self-contained .NET/Avalonia app needs: ICU, fontconfig, fonts, X11 client libs.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      xvfb fluxbox x11vnc novnc websockify xterm x11-apps imagemagick \
      build-essential clang ca-certificates \
      fontconfig fonts-dejavu-core fonts-liberation \
      libfontconfig1 libx11-6 libx11-xcb1 libxrandr2 libxi6 libxcursor1 libxext6 libice6 libsm6 libgl1 \
      $(apt-cache search --names-only '^libicu[0-9]+$' | cut -d' ' -f1 | head -n1) \
 && rm -rf /var/lib/apt/lists/*

# Run as an ordinary user, never root.
RUN useradd --create-home --shell /bin/bash tester
COPY --chown=root:root publish/linux-x64/ /opt/upt/
COPY --chmod=755 docker/linux-gui/start.sh /usr/local/bin/start-desktop
RUN chmod 755 /opt/upt/UltimateProgrammingTester /opt/upt/upt \
 && ln -s /opt/upt/upt /usr/local/bin/upt

USER tester
WORKDIR /home/tester
RUN mkdir -p /home/tester/.local/share
EXPOSE 6080
CMD ["/usr/local/bin/start-desktop"]
