# Linux GUI test container

Runs the published Linux build of the app on a virtual desktop that you open in your browser.

```bash
scripts/publish.sh linux-x64
docker build -f docker/linux-gui/Dockerfile -t upt-linux-gui .
docker run -d --name upt-linux-gui -p 127.0.0.1:6080:6080 --shm-size=1g \
  -v upt-linux-data:/home/tester/.local/share upt-linux-gui
```

Open <http://localhost:6080/vnc.html?autoconnect=1&resize=remote>. The port is bound to 127.0.0.1 only.
noVNC asks for a password: `docker logs upt-linux-gui` prints the random one generated at start
(or pass your own with `-e VNC_PASSWORD=...`).
Command line inside the container: `docker exec -it upt-linux-gui upt list`.
Downloaded runtimes and results live in the `upt-linux-data` volume. Stop: `docker rm -f upt-linux-gui`.
