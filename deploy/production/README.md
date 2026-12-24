# Single-server installation

HAProxy, two web instances, one worker, PostgreSQL with WAL archiving, Valkey and OpenBao on one Linux machine. **It is not high availability**, and the project is not production-ready: read
`docs/requirements/security-integration-gaps.md` first, and "Not covered" at the end of this page.

`scripts/compose-production-check.py` installs it this way, with stand-ins (self-signed certificate, local backup folders, a mail catcher). It passed on rootless Podman on 2026-12-05.
**It has not been installed on a server, with Docker, or by following this page by hand.** Commands below use `docker compose`; `podman compose` is what was run.

## 1. Before you start
- A machine with Docker Engine and Compose 2.24 or later (or Podman), `openssl`, and this repository at the release you install.
- DNS: `auth.example.com` and `*.auth.example.com` point to the machine.
- A certificate covering both names, as `tls.crt` (full chain) and `tls.key` in one folder. Renewal is yours: replace the files and restart `proxy`.
- A mail server with StartTLS or TLS.
- Two folders **on storage kept elsewhere** (step 2).

## 2. Settings, secrets and folders
```
cd deploy/production
./generate-env.sh                       # writes .env (mode 0600) with new secrets; then edit its first block
```
`PUBLIC_ORIGIN` is `https://` plus `PLATFORM_HOSTNAME`. **Copy the generated keys somewhere that is not this machine**: restored data is unusable without them (`docs/operations/backup-recovery-dr.md` 1.2).

| Folder | Holds | Owner | Must be |
|---|---|---|---|
| `BACKUP_DIR` | base backups, WAL, OpenBao snapshots | created by `postgres` on start | storage that the web instances and worker cannot change (they do not mount it), on another machine, encrypted |
| `ANCHOR_DIR` | daily audit chain heads | `sudo chown 1654:1654 "$ANCHOR_DIR"` | storage that refuses changes and removal (`docs/operations/deployment.md`, "Audit anchors") |
| `TLS_DIR` | your certificate | `tls.key` readable by the proxy's account (uid 99 in the image) | kept private by the folder's permissions |

A folder on the machine's own disk protects nothing from whoever controls the machine.

Internal certificate, for the connection between the proxy and the application:
```
./internal-certs.sh internal-tls auth.example.com '*.auth.example.com'
```
**List every organization's host name, custom domains included.** The application calls itself and checks this certificate against the organization's name; a missing name breaks sign-in for that organization.
It is valid for 825 days: run it again before then and restart `proxy`, `web1` and `web2`.

## 3. Data services and OpenBao
```
docker compose build
docker compose up -d postgres valkey openbao
docker compose exec openbao bao operator init -key-shares=5 -key-threshold=3
```
Give each of the five unseal shares to a different person and keep the root token only for step 4. **Nothing prints them again.** Then three times, each custodian entering their own share when asked:
```
docker compose exec openbao bao operator unseal
```
**After every restart of `openbao` or the machine it is sealed again**, and no token is issued until three custodians unseal it.

## 4. OpenBao access for the services
Put the root token in your shell without writing it to history, then pass it through the environment:
```
read -rs BAO_TOKEN && export BAO_TOKEN
docker compose exec -e BAO_TOKEN openbao sh /openbao-setup/setup.sh
for s in web worker; do
  docker compose exec -e BAO_TOKEN openbao bao read -field=role_id auth/approle/role/synvro-$s/role-id; echo
  docker compose exec -e BAO_TOKEN openbao bao write -f -field=secret_id auth/approle/role/synvro-$s/secret-id; echo
done
```
Put the four values in `.env` (`OPENBAO_WEB_ROLE_ID`, `OPENBAO_WEB_SECRET_ID`, `OPENBAO_WORKER_ROLE_ID`, `OPENBAO_WORKER_SECRET_ID`). For snapshots, a token that can do nothing else:
```
docker compose exec -e BAO_TOKEN openbao bao policy write synvro-backup-operator /openbao-setup/policies/synvro-backup-operator.hcl
docker compose exec -e BAO_TOKEN openbao bao token create -orphan -no-default-policy -policy=synvro-backup-operator -period=24h
```
`-orphan` matters: without it the token ends when the root token is revoked. A periodic token must be renewed within its period. Finish with:
```
docker compose exec -e BAO_TOKEN openbao bao token revoke -self && unset BAO_TOKEN
```

## 5. Start, with one web instance for first-run setup
```
docker compose up -d web1 proxy
docker compose exec web1 dotnet Synvro.Host.Web.dll setup-token
```
The token is valid for 30 minutes. Create the owner (type the password where it is not recorded):
```
curl https://auth.example.com/setup/owner -H 'Content-Type: application/json' -d @owner.json    # {"setupToken":"…","email":"…","displayName":"…","password":"…"}
rm owner.json
docker compose up -d
```
Sign in at `https://auth.example.com/console/` and set up the authenticator. Then invite at least two more platform administrators (owner recovery needs three).

## 6. Backups
WAL is archived by itself, at the latest every 4 minutes. **Schedule the rest yourself** (cron or a systemd timer); the 5 minute data loss target needs the snapshot every 5 minutes:
```
docker compose exec -u postgres -e BACKUP_DIR=/backup -e PGUSER=synvro_migrator postgres sh /ops/backup.sh postgres      # daily
docker compose exec -e BACKUP_DIR=/backup -e BAO_ADDR=http://127.0.0.1:8200 -e BAO_TOKEN openbao sh /ops/backup.sh openbao   # every 5 minutes
```
Nothing removes old backups or tells you that one failed. Restore: `docs/operations/backup-recovery-dr.md` 2.1. **Restore once on a spare machine before you rely on this**, and record it.

## 7. Monitoring
Not part of this definition. Each web instance and the worker serve `/metrics` on port 9464 of the internal networks; run Prometheus and Alertmanager with `deploy/prometheus/*.yml` and route the
alerts to people (`docs/operations/deployment.md`; start with `operations-alerts.yml`). Without it you learn of failures from users.

## Upgrades
Back up, fetch the release, `docker compose build`, then `docker compose run --rm --no-deps migrate` (not `up -d migrate`, which under `podman-compose` can run the previous release's migrator again and apply nothing) and restart `web1`, `web2` and `worker` one at a time. Read the upgrade notes in `docs/operations/deployment.md` first. Not tried.

## Not covered
- Traffic inside the machine to PostgreSQL, Valkey and OpenBao is not encrypted. The `data` network has no route out and publishes no port.
- OpenBao's own audit device is not configured.
- Images are built and pulled by tag, not pinned by digest or signed.
- `.env` holds secrets in a file; use your secret manager if you have one.
- No monitoring, scheduling, certificate renewal, firewall or host hardening (`docs/operations/deployment.md` section 7).
- Behaviour after a reboot, a full disk or under load has not been tried.
