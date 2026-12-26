# Handover: foundations for the Kenny archive

**Completed handover, 2026-12-20. Not current instructions.** Phases 0 to 2
(`feature/dev-database`, `feature/postgres`, decision 23) and roadmap item 7 (decision 25)
are done. The prompt and permissions below applied only to that migration. See the current
[roadmap](../development-plan.md), [decisions](../architecture/decisions/owner-decisions.md)
and [working agreements](../engineering/working-agreements.md). Document paths have been updated.

Originally: ready for a new session, 2026-12-20. For a coding agent (or a person) starting cold. Covers the local environment with PostgreSQL and the move of Kenny's persistence from SQLite to PostgreSQL. Later phases are listed as a roadmap and get their own handovers.

**The current state does not need to stay stable** (owner, 2026-12-20). The deployed Kenny on the NAS keeps running its current version; development may break the scan app for a while, existing data is not carried over, and work in progress on other branches does not hold this up.

## Kick-off prompt

Paste this into a new session in `/home/uweb/git/kenny`:

> Read `AGENTS.md`, then `docs/history/archive-foundation-handover.md`, then the parts of `docs/history/paperless-architecture-review.md` and `docs/design.md` it points to. Carry out the handover phase by phase: check phase 0, then do phase 1, then phase 2. Each phase is its own branch and pull request. Stop and ask at every point marked **Ask the owner**, and before every commit, push, pull request and merge.

## Background

Kenny today is a scan app: it scans with eSCL, enhances, runs OCR, asks Mistral for metadata, lets a person review the proposal and, until 2026-12-20, uploaded to Paperless-ngx ([design.md](../design.md); the upload is gone since decision 24). The owner has decided to grow it into a document archive of its own, built around AI, that replaces Paperless after a one-time import. See the [architecture review](paperless-architecture-review.md) for the reasoning; the decisions that matter here:

| # | Decision | Consequence for this handover |
| --- | --- | --- |
| A1 | Paperless stays until a one-time import. Amended on 2026-12-20: Kenny no longer uploads to it (decision 24 in design.md) | The NAS keeps its current version and keeps uploading. In development, the flow may break between phases; say so in the pull request |
| A2 | PostgreSQL with `pgvector` as the only store; SQLite goes | This handover: replace both SQLite databases |
| A3 | Household first, kept simple, extensible to multi-user | No permission work now; do not design it out |
| A4 | Mistral only at first, modular for Lumo and local models later | Not in this handover (phase 4) |
| A5 | Review required for every document | Unchanged |
| A7 | The archive is developed in this repository | Same solution, same rules (`AGENTS.md`) |

## What exists today (verified 2026-12-20)

- **Two SQLite databases through EF Core** (`Microsoft.EntityFrameworkCore.Sqlite`):
  - `KennyDb` (`src/Kenny.Core/Jobs/KennyDb.cs`), file `Jobs:Database` (`/data/kenny.db`): `Jobs` and `Costs`. Registered with `AddDbContextFactory` in `src/Kenny.Core/KennyServices.cs`. Created by `JobStore.EnsureCreatedAsync`, which compares `PRAGMA user_version` with `KennyDb.SchemaVersion` and **deletes and recreates the database when they differ**; `JobRunner.StartAsync` then deletes the orphaned job folders.
  - `SettingsDb` (`src/Kenny.Core/Settings/SettingsDb.cs`), file `Settings:Database` (`/data/settings.db`): one row per settings section as JSON (`general`, and `context` from the tag-settings branch). Opened directly with `UseSqlite` in `SettingsStore.Open()`, created with a synchronous `EnsureCreated()` inside `SettingsStore.Rows()`, which the options pipeline calls (`SettingsOverlay`). Kept separate from `kenny.db` only because that one is recreated.
- **SQLite workarounds** to remove: the write semaphore in `JobStore` ("SQLite allows one writer"); `DateTimeOffset` stored as `long` in both contexts (see the comments there and the fix in PR #14); `PRAGMA` and `sqlite_master` queries; `SqliteConnection.ClearAllPools()` in tests.
- **Tests touching SQLite:** `tests/Kenny.Tests/Jobs/JobHarness.cs`, `Jobs/JobProcessingTests.cs` (reads the file with a raw `SqliteConnection`), `Ai/SpendingTests.cs`, `Web/KennyWebFactory.cs`, and the settings tests (`Web/TagSettingsTests.cs` and others using `SettingsStore`).
- **Local tooling:** Docker 29 with Compose 5 on the workstation; no `psql` installed (use `docker compose exec`). Local secrets live in `~/.config/kenny/`.
- **Deployment:** `deploy/docker-compose.yml`, a template for the NAS: one `kenny` container in the Paperless network, `./data` mounted at `/data`.

## Phase 0: starting point

1. **Clean working tree on `main`.** Run `git status`. If there are uncommitted changes or the branch is not `main`, stop and **ask the owner** what to do with them; never stash, commit or discard someone else's work on your own. `feature/settings-tags` (tag settings, unfinished when this was written) is not a precondition: it may be merged later and then adapted to the new persistence, or redone on top of it.
2. **Pull `main`** and run `dotnet build` and `dotnet test` once, to know the baseline. Failures found here are reported, not fixed in this phase.

## Phase 1: local environment

Branch `feature/dev-database`. Goal: one command starts a PostgreSQL with `pgvector` for development, without secrets in Git.

1. **Compose file for development**, `deploy/dev/compose.yml` (the NAS template stays separate):
   - Service `postgres` from the official `pgvector/pgvector` image for the current PostgreSQL major, **pinned by version and digest** (as the Tailwind CLI is pinned by SHA-256).
   - Database `kenny`, user `kenny`, password from a Compose secret read from `~/.config/kenny/postgres_password` through `POSTGRES_PASSWORD_FILE`. The file is created by the owner without echoing (`read -rs`), mode 600.
   - Port bound to `127.0.0.1` only, on `5433`, so a PostgreSQL already running on the workstation does not clash.
   - A named volume for the data, a `pg_isready` health check, `restart: unless-stopped`.
2. **Track the synthetic parity fixture.** `tests/Kenny.Tests/Rules/Parity/context.json` (synthetic, used by the parity tests) is caught by the `context.json` rule in `.gitignore`, so it is missing from Git and 51 tests fail in a fresh clone. Confirm the file is synthetic (compare it with `examples/context.example.json`; report only field names and counts, never content), add a negation for exactly this path after the rule, and track it. The real `context.json` stays ignored everywhere else. Check in a fresh worktree that `dotnet test` passes without copying anything in.
3. **Dev loop.** A VS Code task *Start database* (`docker compose -f deploy/dev/compose.yml up -d --wait`), and the launch configurations depend on it. Add rows to the dev loop table in `AGENTS.md` and `README.md`: start, stop, reset (`down -v`), and a `psql` shell through `docker compose exec`.
4. **Prerequisites** in `AGENTS.md` and `README.md`: Docker with Compose is now required for running Kenny locally and for the database tests.
5. Done when: on a clean workstation, the documented commands start the database, `docker compose exec postgres psql -U kenny -c 'select 1'` answers, and nothing secret is in the diff.

No application code changes in this phase, apart from the test fixture.

## Phase 2: persistence on PostgreSQL

Branch `feature/postgres`. Goal: Kenny runs on PostgreSQL only, with real migrations; behaviour for the user is unchanged.

### 2.1 Packages

- Add `Npgsql.EntityFrameworkCore.PostgreSQL` (the provider), `Microsoft.EntityFrameworkCore.Design` (migrations; private assets) and, for tests, `Testcontainers.PostgreSql`. Add the `dotnet-ef` CLI as a local tool (`dotnet new tool-manifest`), pinned. Give the reason for each package in the commit message (`AGENTS.md`).
- Remove `Microsoft.EntityFrameworkCore.Sqlite` once nothing uses it.
- Not yet: `Pgvector.EntityFrameworkCore`. The extension and the package come with the first vector column (phase 5), so nothing unused is added.

### 2.2 Configuration

- New `Database` section in `KennyOptions`: `Host`, `Port`, `Name`, `User`, `PasswordFile`. The connection string is built with `NpgsqlConnectionStringBuilder`; the password is read from the file, never written into a setting, a log or an exception message.
- Validated at start-up like every other option. Kenny waits briefly for the database at start (Compose starts both together), then refuses to start with a clear log message if it cannot connect or migrate.
- Remove `Jobs:Database` and `Settings:Database`. Development settings point at the dev container (`localhost:5433`, `~/.config/kenny/postgres_password`).
- The database settings are not editable in the UI (like addresses and secrets, decision 22).

### 2.3 One database, one context, migrations

- **Merge `KennyDb` and `SettingsDb` into one `KennyDb`** in a new folder `src/Kenny.Core/Data/` (namespace `Kenny.Core.Data`) with `Jobs`, `Costs` and `Settings`. The reason for two files (the job database was recreated on schema changes) disappears with migrations. **Ask the owner** before merging whether separate schemas are preferred; the recommendation is one context with one migration history.
- **EF Core migrations replace `EnsureCreated`, `SchemaVersion` and the recreate-on-change logic.** An archive must never drop data on a schema change. Delete `JobStore.EnsureCreatedAsync`, `KennyDb.SchemaVersion` and the orphan cleanup in `JobRunner.StartAsync` that depends on it. Migrations live in `src/Kenny.Core/Data/Migrations/`, generated with `dotnet ef`, committed, and formatted so `dotnet format --verify-no-changes` passes (exclude the generated files in `.editorconfig` only if needed, with a comment saying why).
- **Apply migrations before anything reads the database**: in `Program.cs`, after `Build()` and before `Run()`, because `SettingsOverlay` reads settings while options are built, before hosted services start. Use `MigrateAsync`. One process, so no extra locking is needed.
- `SettingsStore` takes `IDbContextFactory<KennyDb>` instead of opening SQLite itself, and loses its `EnsureCreated()`. Keep its own semaphore and the change-token logic: they order the cache update and the options rebuild, not SQLite writes. Remove the semaphore in `JobStore`.

### 2.4 Types and mappings

- **`DateTimeOffset` maps to `timestamptz`.** Remove the `long` conversion from the conventions. Npgsql writes only `DateTimeOffset` values with offset zero to `timestamptz` and throws otherwise, so every stored time must come from `TimeProvider.GetUtcNow()`; check every assignment (`Job`, `Cost`, `SettingRow`) and add a test that saves and reloads each entity with a fixed UTC time. `Spending.SummaryAsync` keeps converting local midnight to UTC (PR #14).
- Enums stay stored as strings (the existing `HaveConversion<string>()` conventions).
- Use PostgreSQL types where they are the natural fit, nothing more: `jsonb` for the settings JSON, `text` for strings. Names in `snake_case` (`EFCore.NamingConventions` is optional; ask before adding a package just for names).

### 2.5 Existing data

Not carried over: no importer, no SQLite left behind for one use. Kenny starts with an empty PostgreSQL database. Jobs start empty; general settings fall back to the configuration files until they are saved again; the archive context keeps coming from `context.json`, as on `main`. If the tag-settings work (which stores the context in the settings database) has been merged by then, the context is taken from `context.json` again on the next save. Write this in the upgrade notes.

### 2.6 Tests

- **One PostgreSQL container per test run** through Testcontainers, started by an xUnit v3 assembly fixture. Migrate once into a template database, then give each test class (or test, where it needs isolation) its own database with `CREATE DATABASE … TEMPLATE …`, which is fast. Use the same pinned image as the dev compose file.
- **When Docker is missing**, database tests skip with a clear message, like the tests that need `tesseract` (`AGENTS.md`). Update the test rules in `AGENTS.md`: unit tests still touch no network or real services; database tests use the Testcontainers PostgreSQL.
- Rework `JobHarness`, `SpendingTests`, `JobProcessingTests` (replace the raw SQLite read with a query through the context), `KennyWebFactory` and the settings tests.
- New tests: migrations apply to an empty database; the model has no changes missing from the migrations (`Database.HasPendingModelChanges()`); times round-trip in UTC; Kenny refuses to start when the database is unreachable (through the options validation or start-up check, without a real network).

### 2.7 Deployment template and documentation

- `deploy/docker-compose.yml`: add a `postgres` service (same pinned image, its own volume, password from a secret file next to the compose file, no published port), `depends_on` with `condition: service_healthy`, and the `Kenny__Database__*` settings. Mention a nightly `pg_dump` in the deployment notes. **Do not deploy**: the NAS changes only with the owner (`AGENTS.md`).
- `docs/design.md`: update *Architecture* (diagram and *Job store*), *Technology* (Persistence), *Settings* (storage and the note about deleting `settings.db`), *Configuration* (the table), *Tests*, *Development loop*, *Deployment on the NAS*. Record the change as an owner decision in the decisions table, pointing to A2.
- `README.md`: development set-up, the data folder note, upgrade notes (nothing is carried over, see 2.5).

### Done when

- `dotnet build` without warnings, `dotnet test` green with Docker running (and database tests skipped with a clear message without it), `dotnet format --verify-no-changes` clean.
- Kenny starts against the dev container with F5 and the settings pages save and reload. A scan with the fake scanner should still go through processing, review and upload to the development Paperless (mocked or allowed Mistral, `AGENTS.md`); if part of that flow breaks, the pull request says what and why, and it does not block the phase.
- No reference to SQLite remains in code, settings or docs, except in history and upgrade notes.
- The diff holds no secrets, no real context and no document content.

## Roadmap after this handover

Each item gets its own handover and branch; the order is a proposal for the owner.

3. **Archive core.** A `Document` model in PostgreSQL (originals and derived files, content per OCR engine, taxonomy: correspondents, document types, tags, typed custom fields), and a content-addressed blob store (SHA-256, immutable, temp file then rename; review section 5.3). A finished job files a `Document` in Kenny; there is no upload to Paperless (decision 24). Jobs accepted before this item keep their folders and are filed from them. The archive context moves from `context.json` into these tables.
4. **AI layer.** `Microsoft.Extensions.AI` (`IChatClient`) with Mistral as the implementation behind it; `MistralChatClient` and the OCR client become providers. Provenance per proposed value (model, prompt version, reviewer's decision) and the cost ledger per provider and task (review 5.5).
5. **Search.** PostgreSQL full text (`german` and `english`, `pg_trgm`), then embeddings with `pgvector` and hybrid ranking (review 5.2).
6. **Archive UI.** Browse, search and view documents; edit metadata with the same review components.
7. **Own sign-in.** Done on 2026-12-20, ahead of the other items: Kenny's own accounts replace the Paperless sign-in (decision 25 in design.md). The model stays open for multi-user (A3): accounts have IDs and an admin role, but no permissions per document yet.
8. **Paperless import.** One-time import through the Paperless exporter or REST API, with a dry run and a report of counts.
9. **More sources.** Upload, consume folder, mail, all as jobs through the same review.

## Rules for this work

`AGENTS.md` applies in full. In particular: ask before every commit, push, pull request and merge (the repository has since moved to GitHub, see `AGENTS.md`); no secrets, real documents or the real `context.json` in Git, logs or the conversation; synthetic test data; no paid requests beyond the standing go-ahead; nothing on the NAS without the owner; update `docs/design.md` and `README.md` with each change.
