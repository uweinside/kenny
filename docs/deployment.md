# Deployment: production image and schema

The [Dockerfile](../Dockerfile) and [production Compose template](../deploy/docker-compose.yml)
define the runtime contract below. For setup, configuration, upgrades, health, logs and recovery
use the [NAS runbook](operations/nas.md). For the workstation use [development setup](development.md).

## The image

Build locally only on request. The smoke test needs no running database:

```bash
docker build -t kenny:local .
docker run --rm --entrypoint /app/smoke-test.sh kenny:local
```

- Multi-stage build on the official .NET 10 Ubuntu 24.04 images, `linux/amd64` only. The runtime
  adds `ocrmypdf`, Tesseract (`deu`, `eng`), Ghostscript and Poppler. The classic builder also works.
- Runs as non-root UID 1654 on port 8080. Data is under `/data`, the archive context under `/config`.
- [.dockerignore](../.dockerignore) is an allowlist: local data, settings and secrets stay out of the build context.
- `HEALTHCHECK` asks `/readyz` with Bash, so the image needs no `curl`.

### PWA delivery

The PWA is contained in the published web application and needs no additional container, port or
volume. The reverse proxy must forward these root paths with their response content types:

| Path | Content type | Policy |
| --- | --- | --- |
| `/manifest.webmanifest` | `application/manifest+json` | Public static asset |
| `/service-worker.js` | `text/javascript` | Public, `no-cache, no-store`, `nosniff`, root scope |
| `/offline.html` and `/img/pwa-*.png` | HTML or PNG | Public static assets |

Service workers require a secure context. Production installation therefore requires HTTPS with a
certificate trusted by the device. The supported NAS deployment already terminates HTTPS at its
reverse proxy; for a private `kenny.home.arpa` name the device must trust that private certificate
chain. `localhost` is the only normal plain-HTTP development exception. Forwarded HTTPS must continue
to reach ASP.NET Core so cookie and session security stay unchanged.

No reverse-proxy cache should add caching to `/service-worker.js`, and no proxy rule should rewrite
the PWA root paths. Normal ASP.NET static-asset versioning serves manifest and app assets. The worker
itself is generated from the build and versioned by release, so an old worker cannot retain a stale
offline shell after update activation. A browser which cannot register a worker simply remains a
conventional browser client.

### Testing the image

[tools/image-test/run.sh](../tools/image-test/run.sh) starts Docker Engine 24.0.2 with Compose 5.8.1
in a privileged container. It pulls the release candidate by digest from a local registry and checks:

- **Manifest:** one `linux/amd64` manifest with gzip layers, not an index with attestations or other platforms.
- **Metadata:** version, revision and source labels, non-root user and no credential variables.
- **Contents, in every layer:** only known kinds of files in `/app`, an empty `/data`, and no local settings,
  context, tokens or secrets. CI first plants synthetic private files to expose gaps in `.dockerignore`.
- **Behaviour:** [smoke test](../deploy/smoke-test.sh) of the Blazor script and OCR tools, then the production
  Compose project with synthetic data: migrations, health, pages and a clean stop.

To run the full check locally, use `skopeo`, `jq` and Docker's containerd image store:

```bash
source_url="https://github.com/<owner>/<repository>"
docker build -t kenny:local --label org.opencontainers.image.version=local \
  --label org.opencontainers.image.revision="$(git rev-parse HEAD)" \
  --label org.opencontainers.image.source="$source_url" .
docker save kenny:local -o /tmp/kenny.tar
tools/image-test/run.sh /tmp/kenny.tar local "$(git rev-parse HEAD)" "$source_url"
```

## Publishing a release

Only a published GitHub release produces a private GHCR image. Deploy the tested digest, not
a floating tag. See [CI, publication and promotion](operations/releases.md) for the owner-controlled
steps and retry safeguards.

## Services

| Service | Role |
| --- | --- |
| `postgres` | Pinned PostgreSQL 19 with `pg_trgm` and `vector`, on the internal network only, no published port |
| `migrate` | Runs `database migrate` once and exits |
| `kenny` | App, published on `127.0.0.1:8020` by default |

`kenny` and `migrate` use the same image, drop Linux capabilities and set `no-new-privileges`.
`init` reaps OCR subprocesses. The PostgreSQL entry point starts as root to own its data directory,
then runs the server as `postgres`.

Use Compose 2.20 or later. Compose 2.19.1 in `docker:24.0.2` sometimes starts `kenny` without
its second network: the container is healthy but the port is not published, even after a restart.
The [optional Paperless override](../deploy/compose.paperless.yml) provides a network and token
mount, not a production import procedure. Normal operation does not require it.

## Database migrations

The schema changes only through committed EF Core migrations built into the image.
Development defaults to migrating on startup. In production:

1. `migrate` waits for PostgreSQL, applies pending migrations and exits. It refuses a database
   newer than the image.
2. `kenny` starts only after `migrate` succeeds. With `Kenny__Database__MigrateOnStartup=false`
   it refuses a database with pending or unknown migrations.

```bash
docker compose run --rm migrate database status    # applied and pending migrations; exit 1 if not current
docker compose logs migrate                        # what the last deployment did
```

See [upgrades and rollback](operations/nas.md#upgrades-and-rollback) before changing the image.

### Search data

The search indexes and the word list are derived from the documents. PostgreSQL keeps them current; no regular maintenance is needed.
If search misses documents that are there, for example after damage to an index, rebuild them:

```bash
docker compose run --rm migrate database rebuild-search
```

It changes no document, can be repeated, and leaves the previous state when interrupted. Searches and saving wait while it runs.
The migration `ImproveDocumentSearch` (#250) computes the search data of all documents once, in one transaction: about 5 s for 2,000 and
25 s for 10,000 synthetic documents on a workstation; expect a multiple on a NAS. Until it commits, PostgreSQL needs free space for a second copy of the page text
table. If it is interrupted, the database is unchanged and the next start applies it again.
