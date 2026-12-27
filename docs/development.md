# Kenny: development

Build and run Kenny **locally** on the workstation (owner, 2026-12-19). For a first run, set up the
[database](#database), create the [first account](#sign-in) and [start the app](#build-test-run).
Paperless, a physical scanner and a paid provider are not required. See [verification](testing/verification.md)
for tests and [the NAS runbook](operations/nas.md) for production.

## Prerequisites

- .NET 10 SDK (the version is pinned in `global.json`)
- `tesseract` with the `deu` and `eng` language data, `ocrmypdf`, `ghostscript`, Poppler's `pdfinfo`, `pdftotext` and `pdftoppm`
- Docker with Compose: for the development PostgreSQL, the database tests and building the container
- Internet access on the first build: it downloads the Tailwind CSS CLI (pinned by SHA-256 in `src/Kenny.Web/Tailwind.targets`) into `src/Kenny.Web/obj/`

On CachyOS/Arch:

```bash
sudo pacman -S tesseract tesseract-data-deu tesseract-data-eng ghostscript poppler
uv tool install ocrmypdf
```

No `psql` is needed on the workstation; use `docker compose exec` (below).

### Windows with WSL

Run the local loop inside a Linux WSL distribution with systemd, .NET 10, Docker Engine
and the OCR/PDF tools above installed in that distribution. Docker Desktop is not required.
Use Linux paths and the WSL user's home for the password file; open the repository in a
WSL terminal or VS Code's WSL extension. Shell scripts and embedded AI prompts are checked out
with LF line endings, including on Windows.
The development database and application data are separate from any Windows installations.

### VS Code dev container

For a repeatable workstation setup, open the repository in VS Code and choose **Dev Containers: Reopen in Container**. The definition in `.devcontainer/` provides the .NET 10 SDK, OCR tools, Docker CLI access for Testcontainers, PostgreSQL with pgvector and isolated Kenny data.

The dev container has its own disposable infrastructure:

- PostgreSQL data is kept in the `postgres-data` named volume.
- Job folders, archive blobs and sign-in keys are kept in the `kenny-jobs`, `kenny-archive` and `kenny-keys` named volumes.
- NuGet packages and .NET tools are kept in separate named volumes.
- The container creates a synthetic-only PostgreSQL password at `~/.config/kenny/postgres_password`; it is not written to the repository.
- Synthetic documents from `docs/assets/samples/` remain available in the workspace.

Kenny is forwarded at `http://localhost:5080`, the fake scanner at `http://localhost:5199`, and PostgreSQL at `127.0.0.1:5434`. Inside the container Kenny connects to `postgres:5432`. F5 and the database tasks use this existing service, not the workstation stack in `deploy/dev/compose.yml`: Docker outside the container cannot bind-mount the container's password file from its host. From a terminal in the container, use `psql -h postgres -U kenny -d kenny` if `psql` is installed, or `docker compose -p kenny-devcontainer -f .devcontainer/docker-compose.yml exec postgres psql -U kenny -d kenny`. Rebuild the container after changing `.devcontainer/`; reset its database and document volumes with:

```bash
docker compose -f .devcontainer/docker-compose.yml down -v
```

## Private files

Secrets and private data are never in the repository, configuration files or the conversation. The non-secret file paths are configured; the files live in `~/.config/kenny/` with mode 600. The archive context is additionally stored in PostgreSQL as the private `archive-context` settings section. Each command below creates a file without the value appearing on screen or in the shell history (they work from fish too).

| File | Used for | Create |
| --- | --- | --- |
| `postgres_password` | The development database (`Kenny:Database:PasswordFile`) | see [Database](#database) |
| `mistral_key` | Optional Mistral OCR, chat and embeddings (`Kenny:Ai:KeyFile` and `Kenny:Ocr:KeyFile`) | see [Mistral](#mistral) |
| `context.json` | The one-time import source and export target for the archive vocabulary (`Kenny:Context:File`) | see [Archive context](#archive-context) |
| `paperless_token` | Optional development Paperless account (`Kenny:Paperless:TokenFile`); not sufficient for the full import | see [Development Paperless](#development-paperless) |
| `paperless_import_token` | Separate development token for full read coverage | see [import setup](#import-the-development-archive) |

## Database

[Development Compose](../deploy/dev/compose.yml) runs PostgreSQL with `pgvector` on `127.0.0.1:5433`,
separate from a workstation server on the default port. The image is pinned by version and digest.
Kenny applies migrations at startup in development; an empty database is sufficient. A missing
password or unreachable database stops startup.

Create the password file once:

```bash
bash -c 'umask 077; mkdir -p ~/.config/kenny; read -rsp "PostgreSQL password for Kenny: " p; printf "%s" "$p" > ~/.config/kenny/postgres_password; echo'
```

The password is set when the database is first created; changing the file later needs a matching
password change in PostgreSQL or a reset of the disposable database. Run only the command you need:

```bash
docker compose -f deploy/dev/compose.yml up -d --wait                # start (waits for the health check)
docker compose -f deploy/dev/compose.yml down                        # stop, data kept
docker compose -f deploy/dev/compose.yml down -v                     # reset: deletes all data
docker compose -f deploy/dev/compose.yml exec postgres psql -U kenny # psql shell
```

**Migrations.** After changing the model in `src/Kenny.Core/Data/KennyDb.cs` (or an entity), add a migration and commit it with the change; a test fails while the model has changes no migration covers. Adding a migration needs no database; Kenny applies it at the next development start. Replace `MigrationName` with a descriptive name:

```bash
dotnet tool restore
dotnet ef migrations add MigrationName --project src/Kenny.Core --startup-project src/Kenny.Core --output-dir Data/Migrations
```

For general settings use *Use the default* or the [section-specific reset](design.md#settings).
Do not clear the whole settings table: it also holds scanner and archive-context state.

## Build, test, run

Run `dotnet build` from the repository root. Choose the [affected tests](testing/verification.md#choose-a-check);
configure [rootless Docker](testing/verification.md#rootless-docker) before database-backed tests.

Start the fake scanner and Kenny in separate terminals. On a fresh workstation database, override
the configured HP so that Kenny actually probes the fake at `http://localhost:5199`:

```bash
dotnet run --project tools/Kenny.FakeScanner
Kenny__Scanners__0__Name=Fake Kenny__Scanners__0__Url=http://localhost:5199 dotnet watch --project src/Kenny.Web
```

Open `http://localhost:5080`. Once saved, the database scanner list wins over these overrides;
see [Scanners](#scanners). Without the overrides, `dotnet watch --project src/Kenny.Web` uses
the configured scanners.

Every build turns `src/Kenny.Web/Styles/app.css` into `wwwroot/app.css` with Tailwind.
Hot reload does not. When adding classes under `dotnet watch`, use a third terminal:

```bash
dotnet msbuild src/Kenny.Web -t:TailwindWatch
```

### Logging

Development uses `Kenny:Logging:Level=Error`, but specific categories in `appsettings.Development.json`
can emit more verbose messages. See [allowed levels](design.md#configuration) and the
[different production minimum](operations/nas.md#logs).

In VS Code, use **Kenny (full logging)** to run at `Trace`; the regular **Kenny** profile uses the `Error` default and disables the Debug logging provider. The provider override keeps messages out of the debugger output window; other providers, such as the console, are unaffected.

Framework diagnostics can include private data. Use synthetic documents and
[protect the logs](security/access-and-data.md#secrets-and-diagnostics).

### Backfill accepted jobs

After the database migrations and a Kenny account exist, file all accepted `Done` jobs into the independent archive:

```bash
dotnet run --project src/Kenny.Web -- archive backfill-done
```

The command leaves job folders intact. For skipped jobs, fix the reported gap and rerun.
See [backfill outcomes and exit codes](design.md#done-job-backfill).

### VS Code

Open the folder with C# Dev Kit and choose a [launch profile](../.vscode/launch.json) before pressing **F5**:

- **Kenny**: builds, starts Kenny with the debugger and opens `http://localhost:5080`.
- **Kenny (full logging)**: same with [verbose logging](#logging).
- **Fake scanner**: runs just the simulator.
- **Kenny + fake scanner**: starts both with debuggers and adds the simulator on port 5199 as a second configured scanner. Stopping one stops both.

Kenny launch profiles start the development database first. VS Code remembers the selection.
*Terminal → Run Task* offers build, [test selectors](testing/verification.md#choose-a-check),
format check, *watch kenny* (hot reload without the debugger), *Start database* and *Stop database*.

The database tasks call `bash tools/dev-database.sh start|stop`. With the dev container's `Kenny__Database__Host=postgres` and `Kenny__Database__Port=5432`, start waits for its existing PostgreSQL service without recreating it; stop stops only PostgreSQL, preserving the development container and all volumes. On a workstation they start or stop `deploy/dev/compose.yml`; start requires the password file described under [Database](#database). See the [script checks](testing/verification.md#script-and-image-checks).

### Filing issues with Issue Scribe

To report a bug or a wish, choose **Issue Scribe** in the agent drop-down of the chat (Copilot CLI: `/agent`) and **Copilot Fusion** (High) in the model picker, then describe it and attach screenshots if useful. The agent drafts the issue and creates it on GitHub only after you confirm; it does not fix anything. It needs a signed-in `gh`. An agent file cannot select Copilot Fusion itself, so choose it each time it is not already selected. The agent's rules are in [issue-scribe.agent.md](../.github/agents/issue-scribe.agent.md).

### Working on issues with Issue Fixer

Choose **Issue Fixer** in the agent drop-down of the chat. It suggests an order for the open issues, lets you choose, plans them and asks for your approval. Each issue is then fixed in its own worktree and branch, one after the other unless the plan shows that two are independent. It asks again before it publishes each finished issue to `dev`.

It plans, reviews and integrates on the strong model set in its file, so leave the model picker alone; the fix sessions it starts run on Copilot Fusion. That needs the Agents window or chat in VS Code with the Copilot harness, because only its nested sessions can run on Fusion; subagents cannot. It needs a signed-in `gh`. The agent's rules are in [issue-fixer.agent.md](../.github/agents/issue-fixer.agent.md).

## Development settings

[Development defaults](../src/Kenny.Web/appsettings.Development.json) select the HP, `Compare` OCR
with test documents only, the workstation database and development Paperless. Job folders,
archive blobs and sign-in keys go to the Git-ignored `src/Kenny.Web/data/`. A complete reset of a
disposable workstation instance removes both that data and the development database volume.
Use only synthetic documents for development and tests.

`src/Kenny.Web/appsettings.Local.json` is ignored by Git and read only in the Development environment, after `appsettings.Development.json`; environment variables and the command line still win. It is the place for workstation-specific values such as the archive context below.

See [settings precedence](design.md#settings) and the [configuration table](design.md#configuration)
before changing a value already saved in PostgreSQL.

### Mistral

Leave the key absent for local OCR and manual review without paid calls. Providing a key can also
enable [background embeddings](security/access-and-data.md#external-requests). For authorized testing:

```bash
bash -c 'umask 077; mkdir -p ~/.config/kenny; read -rsp "Mistral API key: " k; printf "%s" "$k" > ~/.config/kenny/mistral_key; echo'
```

Check *Settings → Usage & costs* and the [shared budget](design.md#costs).
The [paid live checks](testing/verification.md#paid-live-checks) are opt-in.

### OpenAI-compatible local model

Set `Kenny:Ai:Provider=OpenAiCompatible`, an API base such as
`http://localhost:11434/v1/`, and `Kenny:Ai:Model` to the loaded model. Keep
`Kenny:Ai:Embeddings:Provider=None` unless a separately configured embedding provider is intended.
A loopback or `.local` endpoint is unmetered and needs no key. For endpoints that reject optional
request fields, set the corresponding `Kenny:Ai:SupportsTemperature`,
`Kenny:Ai:SupportsJsonObject` or `Kenny:Ai:SupportsReasoningEffort` value to `false`.

Run the small synthetic [local prompt evaluation](testing/verification.md#paid-live-checks)
against the configured endpoint before relying on it for archive metadata. It verifies the
JSON contract, but human review and the normal synthetic test suite remain required.

### Archive context

On first startup Kenny imports the synthetic [development example](../examples/context.example.json)
into PostgreSQL. Context saves also export to the configured file, so never enter private data with
that tracked example as the target. To use OmNom's development vocabulary instead, copy the private
context before the first start against a new database. This local snapshot is a deliberate exception
to the original handover's “no second copy” rule. The command prints only the number of tag rules:

```bash
bash -c 'umask 077 && mkdir -p ~/.config/kenny && ssh admin-user@omnom "cat /var/services/homes/admin-user/omnom-dev/context.json" > ~/.config/kenny/context.json.tmp && python3 -I -c "import json,sys; c=json.load(open(sys.argv[1])); print(len(c[\"tagregeln\"]), \"tag rules\")" ~/.config/kenny/context.json.tmp && mv ~/.config/kenny/context.json.tmp ~/.config/kenny/context.json'
```

Then point Kenny at it in `src/Kenny.Web/appsettings.Local.json`:

```json
{ "Kenny": { "Context": { "File": "~/.config/kenny/context.json" } } }
```

After import, editing the file alone does not change [stored settings](design.md#settings).
With this override a save updates only the local export, never the NAS. See [Tags](design.md#tags)
for the separate import of `tagregeln`.

### Sign-in

With the development database running, create the first administrator. Replace `username` and
the display name; choose `en` or `de`. The command asks for the password twice without echo:

```bash
dotnet run --project src/Kenny.Web -- accounts add username --admin --name "Your Name" --language de
```

Then sign in at `http://localhost:5080/sign-in`. Further accounts come from *Settings → Accounts*.
See [account recovery and permissions](security/access-and-data.md#administration).

## Scanners

The [fake eSCL scanner](../tools/Kenny.FakeScanner) serves synthetic JPEG pages. Choose a
scenario under `FakeScanner` in its configuration or on the command line, for example:

```bash
dotnet run --project tools/Kenny.FakeScanner -- --FakeScanner:Platen=false      # no glass
dotnet run --project tools/Kenny.FakeScanner -- --FakeScanner:Busy=true         # scanner busy
dotnet run --project tools/Kenny.FakeScanner -- --FakeScanner:JamAfterPage=2    # paper jam
dotnet run --project tools/Kenny.FakeScanner -- --FakeScanner:PagesInFeeder=0   # empty feeder
dotnet run --project tools/Kenny.FakeScanner -- --FakeScanner:PageDelayMs=8000  # slow pages
dotnet run --project tools/Kenny.FakeScanner -- --FakeScanner:SettleMs=2000     # the HP's pause after each job
```

To check a real scanner, add it under *Settings → Scanners*, or replace `<scanner-ip>` with
its address for one run:

```bash
dotnet watch --project src/Kenny.Web -- --Kenny:Scanners:1:Name=HP '--Kenny:Scanners:1:Url=http://<scanner-ip>'
```

Once scanner settings have been saved, the database list overrides the configured list; see
[scanner settings](design.md#scanners-and-capabilities).

## Development Paperless

The development import reads `https://dev.paperless.home.arpa` (OmNom's development instance, a copy
of the production archive; see OmNom's `docs/dev-instance.md`). The steps below are private owner
operations, not test fixtures. For an import, [skip directly to the export and read-access steps](#import-the-development-archive).

### Legacy development account

The existing `kenny` user has permissions for the former upload, **not** full archive coverage.
Only to set up that legacy account, copy the script to the NAS (on the workstation):

```bash
ssh admin-user@omnom 'mkdir -p ~/kenny-dev && chmod 700 ~/kenny-dev && cat > ~/kenny-dev/kenny_user.py' < tools/paperless-dev/kenny_user.py
```

Run it in the development Paperless (in an SSH session on the NAS; it prints names and counts and writes the token to a private file; Django's shell may add a line of its own there, so the commands pick the token line):

```bash
( set -e; cd /volume1/docker/paperless-dev && [ "$PWD" = /volume1/docker/paperless-dev ]; umask 077
  sudo docker compose exec -T webserver python3 manage.py shell < ~/kenny-dev/kenny_user.py > ~/kenny-dev/token.json
  python3 -c 'import json,sys; t=[json.loads(l)["token"] for l in open(sys.argv[1]) if l.startswith("{")][-1]; print("token characters:", len(t))' ~/kenny-dev/token.json )
```

Fetch the token (on the workstation; prints only its length):

```bash
bash -c 'umask 077 && mkdir -p ~/.config/kenny && ssh admin-user@omnom "cat ~/kenny-dev/token.json" | python3 -I -c "import json,sys; sys.stdout.write([json.loads(l)[\"token\"] for l in sys.stdin if l.startswith(\"{\")][-1])" > ~/.config/kenny/paperless_token && wc -c < ~/.config/kenny/paperless_token'
```

All three are safe to repeat. The script refuses to run anywhere but the development instance and grants the permissions the former upload needed (see [paperless-import-notes.md](paperless-import-notes.md)).

### Import the development archive

The import needs **both** a complete, independent Paperless export and API access to the same archive. The export
establishes what should exist; a Paperless API token alone cannot prove this, because its document list only contains
what that account can see. The `kenny` token created above lacks access to the existing archive.

These steps use the development instance only. Keep the archive unchanged from the start of the export until the
import finishes. An export contains private documents and metadata and can also contain credentials: never list its
filenames or share its contents, and keep it outside Git. The exporter integration has been tested with synthetic
data, but has not yet been observed against the real development exporter.

#### 1. Prepare an API token on the workstation

Sign in to `https://dev.paperless.home.arpa` with a development account that can view **every document** and all
correspondents, document types, tags, storage paths and custom fields. A development superuser is an option if no
fully authorised read-only account exists. Paperless tokens have all permissions of their account: a superuser token
can also write, although Kenny's import sends only reads. Do not use a production token.

In the Paperless user menu, open **My Profile** and copy **API Auth Token**. If the account has no token, create one
there. Do not regenerate an existing token used by another integration: regeneration invalidates it. On the
workstation, run this block and paste the token only at the hidden terminal prompt, never into chat or a command line:

```bash
bash <<'BASH'
set -eu
umask 077
mkdir -p "$HOME/.config/kenny"
file="$HOME/.config/kenny/paperless_import_token"
if [ -e "$file" ] || [ -L "$file" ]; then
    echo "Import token file already exists; leaving it unchanged."
    exit 1
fi
IFS= read -r -s -p "Paste the development Paperless API token: " token < /dev/tty
printf '\n'
if [ -z "$token" ]; then
    echo "No token entered."
    exit 1
fi
(set -C; printf '%s' "$token" > "$file")
unset token
echo "Private import token file created."
BASH
```

The file is separate from the existing `paperless_token` and is created with mode 600. If it already exists, the
block leaves it untouched; use the existing file only if it holds the intended development token.

#### 2. Start a complete export on the NAS

Open an interactive terminal with `ssh -t admin-user@omnom`, then run the following there. The development
Paperless container exports to a new private directory on its existing export mount. The export runs unattended
inside the container; you can close the SSH session after it starts. Output is suppressed because it can contain
document filenames. The command refuses to overwrite an existing export or status marker.

```bash
( set -eu
  cd /volume1/docker/paperless-dev
  [ "$PWD" = /volume1/docker/paperless-dev ]
  if [ -e export/kenny-import ] || [ -e export/kenny-import.done ] || [ -e export/kenny-import.failed ]; then
      echo "An export or status marker already exists; nothing changed."
      exit 1
  fi
  umask 077
  mkdir -m 700 export/kenny-import
  sudo docker compose exec -d -T --user "$(id -u):$(id -g)" webserver sh -c '
    umask 077
    if document_exporter ../export/kenny-import --no-progress-bar >/dev/null 2>&1; then
        : > ../export/kenny-import.done
    else
        : > ../export/kenny-import.failed
    fi'
  echo "Development export started."
)
```

The exporter uses its default single `manifest.json` and includes originals; do not add split-manifest, data-only or
ZIP options. To check its state later, reconnect to the NAS and run:

```bash
( set -eu
  cd /volume1/docker/paperless-dev
  [ "$PWD" = /volume1/docker/paperless-dev ]
  if [ -f export/kenny-import.done ]; then
      echo "Export finished."
  elif [ -f export/kenny-import.failed ]; then
      echo "Export failed; inspect the NAS locally without sharing private data."
  else
      echo "Export is still running or was interrupted."
  fi
)
```

Wait for **Export finished**. If the start command refuses an existing path, it has changed nothing: use the
completed export if appropriate, or move the old export and its marker to another private location before starting
again. Do not replace an export while Kenny is using it.

#### 3. Copy the export to the workstation

After the export finishes, run this on the workstation. It copies over SSH without printing filenames, stages the
copy in a private directory and publishes it only after the transfer and manifest check succeed. It does not
overwrite an existing `paperless-export` directory.

```bash
bash <<'BASH'
set -euo pipefail
umask 077
config="$HOME/.config/kenny"
destination="$config/paperless-export"
mkdir -p "$config"
if [ -e "$destination" ] || [ -L "$destination" ]; then
    echo "The destination already exists; leaving it unchanged."
    exit 1
fi
stage=$(mktemp -d "$config/.paperless-export.XXXXXXXX")
if ! ssh admin-user@omnom \
    'test -f /volume1/docker/paperless-dev/export/kenny-import.done && tar -C /volume1/docker/paperless-dev/export/kenny-import -cf - . 2>/dev/null' \
    | tar --no-same-owner --no-same-permissions -xf - -C "$stage" 2>/dev/null; then
    echo "Copy failed; the incomplete private staging directory is $stage."
    exit 1
fi
if [ ! -s "$stage/manifest.json" ]; then
    echo "Manifest missing; the incomplete private staging directory is $stage."
    exit 1
fi
mv -T -n "$stage" "$destination"
if [ -d "$stage" ]; then
    echo "Destination appeared during the copy; staging remains at $stage."
    exit 1
fi
echo "Private export copied."
BASH
```

To use a different absolute directory, merge the following into the existing `Kenny` section of the Git-ignored
`src/Kenny.Web/appsettings.Local.json`; replace the example path and keep any other settings already there:

```json
{
  "Kenny": {
    "DevSupport": {
      "PaperlessExportFolder": "/absolute/path/to/private-export"
    }
  }
}
```

Keep the complete export, including files Kenny does not map.

#### 4. Run and check the import

Stop an already running Kenny. Check that you are using the intended development database and
private storage. A Mistral key can enable [background embedding](security/access-and-data.md#external-requests)
even for an exact import. Keep paid services off for private data unless separately approved.
Start from the repository root on the workstation with the separate import token file:

```bash
env Kenny__Paperless__TokenFile="$HOME/.config/kenny/paperless_import_token" dotnet watch --project src/Kenny.Web
```

Sign in to Kenny as an administrator, open **Settings → Development**, select **Import
documents**, and use **Refresh status**. Kenny first compares the export with the development API; a missing
permission or mismatch stops filing. An unavailable export means the configured directory, `manifest.json` or an
original cannot be read. The page shows mapping issues without source values.

Leave **Rerun Kenny OCR and replace metadata with AI** off for an exact migration. The separate
[AI-refresh policy](design.md#development-paperless) can make paid OCR and chat requests for
every document and run for hours. It is subject to the [OCR gate](design.md#ocr) and owner
approval; a real export is not covered by the standing allowance for test documents.

The import belongs to the signed-in Kenny administrator. After a failure or restart, use the same account and the
same policy and unchanged export and select **Import documents** again; completed checkpoints are not duplicated.
After the daily limit pauses an AI-refresh run, start it again on a later day with the same checkbox state. A
different export or policy is rejected once this import is prepared. Import behavior and limitations are in
[design.md](design.md#development-paperless).

## Resetting a disposable instance

**This is not part of import or upgrade.** Read the [scope and failure recovery](design.md#development-document-reset)
first. The same irreversible action is available in production. On a disposable instance only,
wait for active work to finish and stop other Kenny processes and external tools using the same
storage. An administrator can type `DELETE DOCUMENTS` in *Settings → Development* and select
*Delete all data except accounts*. Do not add data until Kenny confirms completion.

## Container

Build the [production image](deployment.md#the-image) locally only on request. Unlike the smoke test,
the app needs PostgreSQL. To try the production Compose template locally, set `KENNY_DIR` to a scratch
folder with synthetic data, not the development database or a production mount.
