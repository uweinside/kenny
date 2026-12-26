# Operating Kenny on the NAS

Kenny runs on the Synology DS918+ as one [Compose project](../../deploy/docker-compose.yml)
behind the DSM reverse proxy. Doco-CD on the NAS polls
the private repository `red-dot-camel/omnom-infrastructure` every five minutes and deploys the image digest that is
committed there. GitHub never connects to the NAS. See the [image and schema contract](../deployment.md)
and [release procedure](releases.md#publishing-a-release). For the workstation, use [development setup](../development.md).

**Verified:** workstation image tests on linux/amd64, Docker Engine 24.0.2 with Compose 2.20.1 and 5.8.1.
The owner confirmed Kenny v0.1.0 deployed on OmNomServer through Doco-CD on 2026-12-22: private GHCR pulls,
persistent PostgreSQL storage, EF Core migrations, both health endpoints, DNS, TLS and the reverse proxy work.
The owner confirmed [Kenny 0.2.0](https://github.com/red-dot-camel/kenny/releases/tag/v0.2.0) running there on 2026-12-23.
Doco-CD v0.143.0 embeds Compose 5.8.1 and runs against Engine 24.0.2 (API 1.43) on the NAS.
This does not verify a NAS restore rehearsal or the Paperless migration cutover.

The owner runs NAS commands in short interactive SSH sessions (`admin-user@omnom`).
`git` needs a login shell and `sudo` a terminal. Long tasks must run unattended.
Give repeatable commands that print no secrets.

## Configuration

Deployment settings are environment variables for Compose: copy [deploy/.env.example](../../deploy/.env.example) to
`.env` beside the Compose file, or set them in the deployment tool.

| Variable | Default | Meaning |
| --- | --- | --- |
| `KENNY_IMAGE` | required | Image to run, pinned by digest: `ghcr.io/red-dot-camel/kenny:<version>@sha256:…` |
| `KENNY_DIR` | `/volume1/docker/kenny` | Absolute host folder for data and secrets |
| `KENNY_BIND_ADDRESS` / `KENNY_PORT` | `127.0.0.1` / `8020` | Where the reverse proxy reaches Kenny |
| `KENNY_ALLOWED_HOSTS` | `*` | Host names Kenny answers to, `;`-separated. Include `localhost` for the health check |
| `TZ` | `Europe/Berlin` | Local time: displayed times and the daily Mistral limit |
| `KENNY_LOG_LEVEL` | `Information` | `Kenny__Logging__Level` |
| `KENNY_SCANNER_NAME` / `KENNY_SCANNER_URL` | the HP at `192.168.178.152` | Initial eSCL scanner; the saved scanner list takes precedence |
| `KENNY_UID` / `KENNY_GID` | `1654` | User of `kenny` and `migrate`; must own `data/`, `context/` and the secret files |
| `KENNY_MEMORY_LIMIT` / `KENNY_POSTGRES_MEMORY_LIMIT` | `2g` / `1g` | Memory limits |

Other [application settings](../design.md#configuration) can be added to the `environment` of the
`kenny` service; values saved on the settings pages override them. No CPU limit is set.
After signing in, use *Settings → Scanners* to add a reachable scanner by IP address without editing Compose;
see [scanner settings](../design.md#scanners-and-capabilities). The DS918+ has four Celeron J3455
cores and 8 GB RAM; the memory limits leave room for Paperless.

## Storage and secrets

Everything persistent is under `KENNY_DIR`. Compose creates none of it: a missing folder or file stops the
deployment instead of creating a root-owned one.

| Path | Contents | Owner, mode |
| --- | --- | --- |
| `data/` | Job folders, immutable archive blobs, sign-in keys, exports and uploaded archives for up to three days (`/data`) | 1654, 700 |
| `context/` | The private `context.json`; the folder is writable for atomic exports (`/config`) | 1654, directory 700, exported file 600 |
| `postgres/` | The database bind directory | UID:GID 999:999, 700 |
| `secrets/postgres_password` | Database password | 1654, 400 |
| `secrets/mistral_key` | Mistral API key; an empty file turns the AI off | 1654, 400 |

Secrets are mounted as files under `/run/secrets`; they are never environment variables, Compose values or Git
content. PostgreSQL reads the password only when it initialises an empty database: to change it later, run
`\password kenny` in `psql` first, then replace the file and recreate the containers.

## First installation

On the NAS, in a root shell (`sudo -i`). Safe to repeat; prints no secret.

```bash
K=/volume1/docker/kenny
mkdir -p $K/data $K/context $K/postgres $K/secrets
[ -s $K/secrets/postgres_password ] || (umask 077; openssl rand -hex 32 | tr -d '\n' > $K/secrets/postgres_password)
[ -e $K/secrets/mistral_key ] || (umask 077; : > $K/secrets/mistral_key)
# Then copy the private context.json to $K/context/.
chown -R 1654:1654 $K/data $K/context $K/secrets
chmod 700 $K/data $K/context $K/secrets
chmod 400 $K/secrets/*
chown 999:999 $K/postgres
chmod 700 $K/postgres
```

To store the Mistral key without echoing it:

```bash
(read -rs KEY; umask 077; printf '%s' "$KEY" > $K/secrets/mistral_key.new)
chown 1654:1654 $K/secrets/mistral_key.new && chmod 400 $K/secrets/mistral_key.new
mv $K/secrets/mistral_key.new $K/secrets/mistral_key
```

DSM shared folders carry ACLs that can grant access beyond these modes; keep the Kenny folder private.

Then, in the folder with the Compose file and `.env`:

```bash
docker compose up -d --wait
docker exec -it kenny /app/kenny accounts add username --admin --language de
```

Kenny needs `context.json` only for the first start, which imports it into the database.
Replace `username` with the intended administrator account name. The command prompts for the password without
echoing it; never put passwords in arguments. The PostgreSQL bind directory must be owned by `999:999` with mode
`700` before deployment; this was required by the NAS installation. Do not use Kenny's UID 1654 for that directory
or rely on a newly created root-owned bind directory being repaired by Doco-CD.

The same command supports [account recovery](../security/access-and-data.md#administration) with
`accounts set-password <username>` and `accounts list`. For jobs accepted before the archive existed,
`docker exec kenny /app/kenny archive backfill-done` runs the [repeatable backfill](../design.md#done-job-backfill).

### ASP.NET Core Data Protection keys

Kenny persists the sign-in/antiforgery key ring in `SignIn:KeyFolder` (production `/data/keys`, under the persistent
`data/` bind mount), with application name `kenny`. Keep that directory across container replacement and include it
in the private recovery set. Losing it invalidates existing cookies and protected tokens; do not delete old keys
as routine deployment cleanup. The app UID:GID `1654:1654` must own it, with directory mode `700` and no broader
DSM ACL access. Key files and backups are secrets: restrict access to the app and trusted administrators.

Persistence is **not** encryption at rest. The current file-system key repository does not configure an XML key
encryptor; the ASP.NET Core warning about keys being persisted unencrypted is therefore expected, not evidence
that persistence failed. Protect the NAS volume and backups with access controls and encryption at rest appropriate
to the threat model. If application-level key encryption is required, first add and configure a supported
Data Protection key encryptor (for example an X.509 certificate) and a separately protected, recoverable decryption
key; mounting a certificate alone does not enable it. Test restore with those keys before relying on that setup.

## Reverse proxy and HTTPS

An AdGuard DNS rewrite points `kenny.home.arpa` at the NAS. TLS ends at the DSM reverse proxy:
`https://kenny.home.arpa` to `http://localhost:8020`. Assign the mkcert certificate explicitly
instead of DSM's default. Clients must trust the issuing root CA.

- Add the WebSocket headers (*Custom Header → Create → WebSocket*); Blazor Server needs them.
- The proxy must send `X-Forwarded-Proto: https` and `X-Forwarded-For`, so cookies are marked `Secure` and sign-in
  throttling sees the client's address. Add them as custom headers if DSM does not, and check that the
  `kenny.session` cookie is `Secure`.
- Kenny trusts forwarded headers from whoever can reach its port. Keep the port on loopback; if the proxy is on
  another host, bind to an address only that host can reach.
- Uploading an [export](../portable-archive.md) sends requests of 16 MiB; a stricter body limit in the proxy stops it.
- Large PDF uploads may exceed a proxy's body size limit.

## Upgrades and rollback

**Upgrade:** [back up](#backup-and-restore) before the owner merges the infrastructure PR.
For manual Compose deployments, set the new `KENNY_IMAGE` and run `docker compose up -d --wait`.
The old `kenny` may still be running while [migrations](../deployment.md#database-migrations) run.
Keep the existing database, data and context. Saved limits, scanners and tags must survive an upgrade.
Never use the [administrator reset](../design.md#development-document-reset) as an upgrade step.

**A failed upgrade** leaves `kenny` stopped: Compose has already replaced its container and does not start it. Read
the `migrate` log, then fix the cause and deploy again, or restore the backup and pin the previous image.

**Rollback:** the deployment command applies pending migrations; it does not downgrade the schema.
If the database contains a migration unknown to the older image, that image refuses to start.
Restore the matching pre-upgrade backup before deploying the older image. A new PostgreSQL major
version needs a dump and restore, not just a new image.

## Health and shutdown

| Endpoint | Answers 200 when | Sign-in |
| --- | --- | --- |
| `/healthz` | The process serves requests (liveness) | none |
| `/readyz` | Also PostgreSQL answers and the job, archive and key folders are writable; else 503 | none |

The container is `healthy` when `/readyz` answers 200. Docker does not restart an unhealthy container by itself.
Both `/healthz` and `/readyz` were validated through the NAS deployment of v0.1.0.

On `docker stop`, Kenny cancels running scans and OCR, records them and exits; .NET allows 30 seconds and Compose
waits 40. Interrupted processing resumes at the next start; an interrupted scan keeps its pages.

## Logs

`docker compose logs kenny`. The Compose `json-file` driver rotates each container's logs at 10 MB and retains at
most three files, including the current file; retention is size-based, not time-based. Docker manages these files on
the host. Restrict access to them and to log exports.

Production defaults to `Information` and above. `KENNY_LOG_LEVEL` sets the global minimum; category settings can
only make it stricter. Framework request and HTTP-client logging default to `Warning`; EF Core categories default
to `None`, so failed commands and other potentially sensitive EF exceptions are not logged. EF sensitive-data logging is explicitly
disabled. Kenny avoids logging usernames, document contents, OCR results, prompts and credentials, but framework,
database-server and diagnostic logs can still include sensitive information; handle all logs as private.

For troubleshooting, temporarily set `KENNY_LOG_LEVEL=Debug` and `KENNY_CATEGORY_LOG_LEVEL=Debug` in the deployment
environment and recreate the Kenny container. To opt in to EF SQL statements as well, set
`KENNY_EF_COMMAND_LOG_LEVEL=Information` (or `Debug`); for other EF diagnostics set `KENNY_EF_LOG_LEVEL=Debug`.
The global minimum still applies. SQL and exceptions themselves can contain
literal values even with sensitive-data logging disabled. Use synthetic data, protect and review any logs before
sharing, then restore `KENNY_LOG_LEVEL=Information`, `KENNY_CATEGORY_LOG_LEVEL=Information` and
`KENNY_EF_LOG_LEVEL=None`, `KENNY_EF_COMMAND_LOG_LEVEL=None` and recreate the container. `Warning` framework category overrides in Compose
remain in effect unless explicitly changed there. See [private diagnostics](../security/access-and-data.md#secrets-and-diagnostics).

## Backup and restore

The PostgreSQL dump, `data/` (job folders, original and derivative blobs, sign-in keys) and `context/`
are **one private recovery set** for this installation. To move to another one, or to keep a copy that later versions and
people without Kenny can read, use an [export](../portable-archive.md) as well. `data/transfer` can be left out of a backup. Protect the backup directory from broader DSM ACLs. Keep `secrets/`
separately. A database-only dump is not sufficient, even for a scheduled nightly backup. Do not
allow writes or garbage collection between the dump and file copy. The example uses one directory
per day; do not overwrite an earlier backup. Stop Kenny while copying:

```bash
K=/volume1/docker/kenny; B=/volume1/backup/kenny/$(date +%F)
mkdir -p $B && chmod 700 $B
docker stop kenny
docker exec kenny-postgres pg_dump -U kenny -Fc kenny > $B/kenny.dump
tar -C $K -czf $B/files.tar.gz data context
docker start kenny
```

To restore, use empty `postgres/`, `data/` and `context/` folders with `secrets/` in place.
Check that the paths, port and container names refer to the restore target, not the live service.
The [Compose template](../../deploy/docker-compose.yml) fixes the names `kenny` and `kenny-postgres`;
a different project name alone does not isolate a rehearsal on the same host.
Start only the database
(`docker compose up -d --wait postgres`), load the dump
(`docker exec -i kenny-postgres pg_restore -U kenny -d kenny < $B/kenny.dump`), unpack the files with
`tar -C $K -xpzf $B/files.tar.gz`, then `docker compose up -d --wait` with the matching image.

### Restore rehearsal before cutover

The [synthetic local rehearsal](../testing/verification.md#local-recovery-rehearsal) is not proof of
a NAS restore. Before the Paperless cutover, the owner must separately rehearse a real backup:

1. Take one matching, dated recovery set with writes stopped as above.
2. Restore into a separate empty database and private data tree in an isolated project. Never overwrite
   the live database or volumes.
3. Start a separate Kenny instance. Open a representative draft and accepted history item, verify
   original and derivative SHA-256 values, then retrieve and search a representative document.
4. Treat any missing or mismatched file, row, draft, blob or read as failure. Record only counts and IDs.
   Leave live Kenny and Paperless unchanged. Do not proceed to cutover without a successful restore
   and owner sign-off.

## Notes for Doco-CD

- Doco-CD runs Compose from its own Git checkout, so every host path is absolute through `KENNY_DIR`.
- Doco-CD v0.143.0 uses its own Compose 5.8.1, not the one installed on the NAS. After updating Doco-CD, set the same
  version in [tools/image-test/run.sh](../../tools/image-test/run.sh).
- Secrets and `context.json` are created on the NAS as above; Git holds none of them.
- Pin `KENNY_IMAGE` to an approved digest, `ghcr.io/red-dot-camel/kenny:<version>@sha256:…`. A new release changes
  nothing on the NAS until that line changes. See [upgrades and rollback](#upgrades-and-rollback).
