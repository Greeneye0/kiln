# Kiln Enshrouded Dedicated Server (Docker)

Docker image, Compose setup, lifecycle manager, and tests for hosting a Kiln-modded Enshrouded dedicated server.

- Full guide and configuration reference (single UDP `QUERY_PORT`, Kilnwarden reverse proxy settings, and external-orchestrator supervision): [`docs/kiln/docker-server.md`](../../docs/kiln/docker-server.md)
- Quick start: copy `compose.yml` and `.env.example` (to `.env`), then run `docker compose up -d`
- Community HashiCorp Nomad example (Docker/Podman, Traefik, optional Consul Connect & Vault, contributed by [sneh0nja](https://github.com/sneh0nja)): [`examples/nomad/`](examples/nomad/) (walkthrough in [`docs/kiln/docker-server.md#hashicorp-nomad-community-example`](../../docs/kiln/docker-server.md#hashicorp-nomad-community-example))
- Control port (manage the server from the Kiln Launcher on another PC): `KILN_CONTROL=on` and `KILN_CONTROL_PUBLISH=0.0.0.0` in `.env`; the pin and a generated password show once in `docker logs`. TCP on the query port's number (`EXPOSE 15637/tcp`). `kiln-cmd stop` now holds the server stopped until `kiln-cmd start`. See "Control port" in the guide
- `PUID`/`PGID`: any non-zero UID/GID, also one that an account in the image already has (`games` 5:60, `nobody` 65534:65534); that account gets the writable home `/data/state/home`, which SteamCMD needs. `0` is refused
- Build & push helpers: `./build.sh` and `./push.sh` (`push.sh` uses `scripts/oci_push.py` for `registry.frostdev.io` with 16 MiB chunked blob uploads and auto-loads `~/.config/kiln-release/registry.env`, while `--ghcr` pushes mirrors via `docker push`)
- Run unit tests: `python3 -m unittest discover -s docker/server/tests -v`
