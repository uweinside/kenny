# Testing Kenny

Run the checks affected by the change, not the whole suite per commit. Use synthetic data,
temporary folders and fakes. The [test project](../../tests/Kenny.Tests/Kenny.Tests.csproj)
uses xUnit v3 with Microsoft.Testing.Platform. Run commands from the repository root after
[workstation setup](../development.md#prerequisites).

## Choose a check

For a code change, build first, then choose a namespace or class. For example:

```bash
dotnet build
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- --filter-namespace "Kenny.Tests.Jobs*"
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- --filter-class Kenny.Tests.Tags.TagCatalogTests
dotnet format --verify-no-changes
```

Run `Kenny.Tests.Data` for changes to the data model, migrations or database queries. Its tests
include applying migrations to an empty database, comparing the model with its snapshot,
UTC round trips, concurrent job updates, startup and schema failures, and the NAS image pin.
Other namespaces also use PostgreSQL, including the job and web harnesses. For a broader
development check when warranted, the reduced suite is:

```bash
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- \
  --filter-not-namespace Kenny.Tests.Data \
  --filter-not-class Kenny.Tests.Live.LiveMistralTests
```

This is a namespace exclusion, **not** a guarantee of no Docker use. The VS Code task
*test (fast, no Docker)* uses these filters; *test (namespace)* selects the changed area.
Run the relevant checks locally before opening a PR; the [pull request gates](../operations/releases.md#pull-request-gates)
then repeat them on the self-hosted runner, and the same build runs again after a merge to `main`. The CI-only extras reproduce with:

```bash
tools/check-workflows.sh                                   # actionlint in a pinned container
dotnet format --verify-no-changes --no-restore             # after dotnet build
python3 -m unittest discover -s tests -p 'test_*.py'       # dev database and release promotion tooling
```
Report skipped prerequisites rather than counting skipped tests as evidence.

### Self-hosted runner smoke test

After the workflow lands on `dev`, open **Actions → Self-hosted runner smoke test → Run workflow** and
select `dev`. This manual check targets `omnombuild` and reports results in its job summary. It checks
SDK provisioning, package restore, container building, disposable PostgreSQL, OCR/PDF tools and the
Python promotion tests. It does not build Kenny, publish anything or contact Mistral.
Only trusted workflows should target this persistent, Docker-capable runner; the branch condition
guards this workflow, not access to the runner itself.

### Rootless Docker

Before running database-backed tests on a rootless workstation, point both variables to the
socket and check it. Keep Ryuk enabled. Otherwise it tries to mount the missing
`/var/run/docker.sock` and fails with `invalid mount config for type "bind"`.

```bash
export DOCKER_HOST=unix:///run/user/$(id -u)/docker.sock
export TESTCONTAINERS_DOCKER_SOCKET_OVERRIDE=/run/user/$(id -u)/docker.sock
test -S "/run/user/$(id -u)/docker.sock" && docker version --format '{{.Server.Version}}'
```

[PostgresFixture](../../tests/Kenny.Tests/Data/PostgresFixture.cs) starts one Testcontainers
PostgreSQL on first use per run, using the image pinned in [development Compose](../../deploy/dev/compose.yml).
It migrates a template once. Each test or harness gets its own copy or an explicitly empty database;
the workstation database is not used. Docker unavailability at fixture setup causes a skip.
Tests requiring missing Tesseract, OCRmyPDF or Poppler tools also report skips.

## Test boundaries

- **Capture and processing:** the [fake scanner](../development.md#scanners) runs in process or
  standalone, serving synthetic JPEG pages. Exercise busy, empty, jammed, slow, cancelled and
  interrupted scans. Generated images and PDFs cover enhancement, blank-page mapping, embedded
  text, OCR fallback, duplicate originals and isolation of a failed upload. Tool tests cover
  argument handling, missing programs, exit codes, timeouts and cancellation.
- **Providers:** WireMock.Net replaces Mistral for OCR, chat and embeddings. Tests cover malformed
  replies, retry and token limits, provider failures, missing keys, shared spending reservations,
  safe provenance and manual review on failure. Tag tests cover signal combination, rule trials,
  demotion and access. Correction reuse uses held-out synthetic examples.
- **Paperless:** [FakePaperless](../../tests/Kenny.Tests/Paperless/FakePaperless.cs) supplies a
  permission-filtered read API and independent export data. [Import tests](../../tests/Kenny.Tests/Paperless)
  exercise incomplete access, dry runs, originals, exact and AI-refresh policies, pause/retry and
  reconciliation without live services. They do not verify a real export.
- **Web and access:** the test host and bUnit cover authentication, account changes, resource
  parity, keyboard navigation, autosave, stale revisions, validation and the review queue.
  `Kenny.Tests.Web.PwaTests` verifies the manifest, icon dimensions and types, public PWA shell,
  service-worker scope and headers, build-specific update identity, cache allowlist and protected
  deep links.
  Check archive permissions separately from job access. After building, open the offline
  [PDF intake fixture](../../tests/Kenny.Tests/Web/Fixtures/pdf-intake.html) in a browser;
  it reports `PASS` or a failure and is not part of `dotnet test`.

### PWA browser checks

Automated manifest and HTTP tests are not an installation test. On a device where Kenny's trusted
HTTPS origin is reachable:

1. Use the browser application panel to confirm manifest identity, installability and the root worker
   scope; confirm that only the offline page and PWA icons appear in service-worker storage.
2. Install Kenny, launch it from the operating-system launcher, and confirm a standalone window opens
   on root, deep links, sign-in and sign-out routes without browser navigation chrome.
3. With the network or backend unavailable, navigate to a new page and confirm the branded
   connection-required offline page. Restore the connection and retry.
4. Use a new build to confirm the waiting worker, activation and obsolete Kenny cache cleanup without
   reloading an active upload, scan or metadata edit.
5. Inspect a signed-out installed app and confirm no archive response, user details or authenticated
   HTML appears in service-worker storage.

Install-capable current Chromium and Edge releases cover Windows and Linux; current Chrome and Edge
cover the same flow on Android. Safari on iOS/iPadOS uses Share → Add to Home Screen and does not
expose `beforeinstallprompt`. Desktop Safari/macOS and Android browser variants can have different
menu names and installation support. Verify those combinations on the actual operating system;
browser emulation alone is not evidence of launcher integration, certificate trust or standalone
window behaviour.
- **Export and import:** [Kenny.Tests.Transfer](../../tests/Kenny.Tests/Transfer) runs complete instances with their own
  database and folders. A round trip compares every column and file; other tests tamper with archives, kill, cancel and
  repeat restores, fill the disk and add data meanwhile. The version 1 archive and member list in `Fixtures` are
  [permanent](../portable-archive.md#changing-the-format): never regenerate them.
- **Filing and research:** PostgreSQL and private temporary files exercise retry-safe filing,
  tampering, metadata history, scoped search, saved selections, citations, local arithmetic and
  maintenance checkpoints. Include interruption or concurrency cases when the change affects them.

### Parity fixtures

OmNom's `intelligence.sh` and `tests/test_offline.py` specify the [ported checks](../design.md#local-checks-port-of-omnom).
For each rule change, add a case to [cases.json](../../tests/Kenny.Tests/Rules/Parity/cases.json).
With `~/git/omnom-intelligence` available, regenerate the expected results from OmNom itself:

```bash
python3 -I tools/omnom-parity/generate.py
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- --filter-namespace "Kenny.Tests.Rules*"
```

Commit [expected.json](../../tests/Kenny.Tests/Rules/Parity/expected.json) with the case. The fixture
records the OmNom revision. Regenerate when its rules change; document and test deliberate differences.

### Script and image checks

The development database script tests use a mocked Docker CLI. The promotion tests use pinned
Python dependencies and local Compose validation, not a GitHub App credential, live release,
running Docker daemon or NAS. Run only the relevant group:

```bash
python3 -m unittest discover -s tests -p test_dev_database.py
```

```bash
python3 -m venv /tmp/kenny-promotion-tools
/tmp/kenny-promotion-tools/bin/pip install -r tools/release-promotion-requirements.txt
/tmp/kenny-promotion-tools/bin/python -m unittest discover -s tests -p test_release_promotion.py
```

For image changes see the [smoke and full image tests](../deployment.md#testing-the-image).
Build the image locally only on request.

### Paid live checks

Only on request, with [development Mistral setup](../development.md#mistral), synthetic data and
the [owner's allowance](../../AGENTS.md#protect-the-archive). CI disables these checks.
[LiveMistralTests](../../tests/Kenny.Tests/Live/LiveMistralTests.cs) exercises the OCR/chat pipeline,
default tags on English and German letters, and embeddings, hybrid retrieval and a cited answer.
Select just the relevant case when possible. The whole class is opt-in:

```bash
KENNY_LIVE_MISTRAL=1 dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- --filter-class Kenny.Tests.Live.LiveMistralTests
```

The default-tag check is the relevant live experiment after changing a default tag.
`KENNY_LIVE_REPORT=<file>` can write synthetic results; keep the report private and out of Git.

## Local recovery rehearsal

```bash
tools/recovery-rehearsal.sh
```

This P4 check builds [Kenny.RecoveryRehearsal](../../tools/Kenny.RecoveryRehearsal), starts the
pinned PostgreSQL image, seeds a draft, an accepted job and an archive document, then dumps the
database and archives the jobs, archive blobs and synthetic manifest. It restores them into a
second, empty database and folder. Temporary containers and data are removed on exit.

Verification checks manifest SHA-256 values, the draft, inbox and history, document access,
originals, derivatives and search. Missing rows, files or hash mismatches fail the command.
[Recovery tests](../../tests/Kenny.Tests/Recovery/RecoveryRehearsalTests.cs) inject missing job
material, a missing database job and a damaged blob. No scanner, Paperless or provider is involved.

For diagnosis the tool also accepts `seed <clean-data-folder>` or `verify <restored-data-folder>`
after `dotnet run --project tools/Kenny.RecoveryRehearsal --`, with `KENNY_RECOVERY_CONNECTION`
set to a disposable synthetic database. Never seed live data. This does **not** exercise the
[owner-run NAS restore](../operations/nas.md#restore-rehearsal-before-cutover) or an application backup UI.

## Classic search benchmark

Measure the [R1 contract](../design.md#classic-archive-search) on a disposable database with the
pinned development image. This is a method, not a reported measurement.

1. Record the generator revision and seed. Start with 10,000 synthetic documents of 1–8 pages,
   roughly half German and half English. Include labels, dates, typed fields, varied term frequencies
   and lengths, multiple engines and private and household-visible documents across at least two
   accounts. Repeat at representative scale. Run `ANALYZE` after seeding.
2. Fix the caller, first 25 results and request list. Check IDs, order and citations for rare and
   common stems, a substring, a one-edit typo, combined tag/date/numeric filters, filter-only date
   order, a no-hit query and a private-only term.
3. In Release, time `DocumentSearch.SearchAsync` with `Stopwatch` on the server, including the database
   round trip, sorting and passage materialization, excluding UI and startup. Warm up each request
   20 times, then collect at least 100 samples each, cycling serially. Repeat during synthetic batch
   writes using unrelated terms and filters; record batch size and rate.
4. Record CPU, memory, PostgreSQL version and locale, row counts for documents, pages and texts,
   table/index sizes and per-request median and p95 for both runs. Compare typical queries with the
   [200 ms target](../vision.md#8-speed-and-friction-budgets). Diagnose with `EXPLAIN (ANALYZE, BUFFERS)`
   on parameterized synthetic SQL with normal planner settings. The integration test checks GIN
   eligibility, not an index plan on a tiny dataset or production latency.
