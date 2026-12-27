# Testing Kenny

Run the checks affected by the change, not the whole suite per commit. Use synthetic data,
temporary folders and fakes. The [test project](../../tests/Kenny.Tests/Kenny.Tests.csproj)
uses xUnit v3 with Microsoft.Testing.Platform. Run commands from the repository root after
[workstation setup](../development.md#prerequisites).

## Choose a check

For a code change, build once after editing, then choose a namespace, class or xUnit trait.
The VS Code default test task prompts for a namespace. Use MTP options directly:

```bash
dotnet build
dotnet test --no-build --project tests/Kenny.Tests/Kenny.Tests.csproj --filter-namespace "Kenny.Tests.Jobs*"
dotnet test --no-build --project tests/Kenny.Tests/Kenny.Tests.csproj --filter-class Kenny.Tests.Tags.TagCatalogTests
dotnet test --no-build --project tests/Kenny.Tests/Kenny.Tests.csproj --filter-trait Area=display --minimum-expected-tests 1
dotnet format --verify-no-changes --no-restore
```

Run `Kenny.Tests.Data` for changes to the data model, migrations or database queries. Its tests
include applying migrations to an empty database, comparing the model with its snapshot,
UTC round trips, concurrent job updates, startup and schema failures, and the NAS image pin.
Other namespaces also use PostgreSQL, including the job and web harnesses. Excluding `Data` is **not**
a Docker-free check. For help content use `Area=help` (catalog and HTTP checks, including PostgreSQL).
For changes spanning components, run their integration and regression tests together. Broaden for schema,
backup/restore and transfer, document processing, access, privacy, AI providers, shared infrastructure,
dependencies or containers. When the impact is unclear, use the complete mandatory suite:

```bash
dotnet test --no-build --filter-not-trait Run=Manual --fail-skips on
```

Run that command on Linux as a non-root user with Docker and OCR/PDF tools available.
`Run=Manual` marks only live-provider exercises and the reference-archive **writer**, not the
archive compatibility tests. CI treats other skips (including missing prerequisites) as failures.
For the release-equivalent build **and image** on a GitHub-hosted runner, run `gh workflow run build.yml --ref dev`.
See the [PR and release gates](../operations/releases.md#pull-request-gates). Other checks:

```bash
tools/check-workflows.sh                                   # actionlint in a pinned container
dotnet format --verify-no-changes --no-restore             # after dotnet build
python3 -m unittest discover -s tests -p 'test_*.py'       # selector and tooling; Python deps below
```
Report skipped prerequisites rather than counting skipped tests as evidence.

### GitHub-hosted runner smoke test

After the workflow lands on `dev`, open **Actions → GitHub-hosted runner smoke test → Run workflow** and
select `dev`. This manual check reports results in its job summary. It checks
SDK provisioning, package restore, container building, disposable PostgreSQL, OCR/PDF tools and the
Python promotion tests. It does not build Kenny, publish anything or contact Mistral.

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
- **Providers:** WireMock.Net replaces Mistral for OCR, chat and embeddings and simulates an
  OpenAI-compatible chat-completions endpoint. Tests cover malformed replies, capability flags,
  retry and token limits, provider failures, missing keys, local metering, shared spending reservations,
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
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj --filter-namespace "Kenny.Tests.Rules*"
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
KENNY_LIVE_MISTRAL=1 dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj --filter-class Kenny.Tests.Live.LiveMistralTests
```

The default-tag check is the relevant live experiment after changing a default tag.
`KENNY_LIVE_REPORT=<file>` can write synthetic results; keep the report private and out of Git.

Local OpenAI-compatible prompt evaluation is opt-in and restricted to a loopback or `.local`
endpoint. It sends only three synthetic documents and checks valid required metadata JSON:

```bash
KENNY_LIVE_OPENAI_COMPATIBLE=1 \
KENNY_OPENAI_COMPATIBLE_URL=http://localhost:11434/v1/ \
KENNY_OPENAI_COMPATIBLE_MODEL=local-model \
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj \
  --filter-class Kenny.Tests.Live.LiveOpenAiCompatibleTests
```

Optional key-file and capability overrides are `KENNY_OPENAI_COMPATIBLE_KEY_FILE`,
`KENNY_OPENAI_COMPATIBLE_TEMPERATURE`, `KENNY_OPENAI_COMPATIBLE_JSON_OBJECT` and
`KENNY_OPENAI_COMPATIBLE_REASONING`; set a capability value to `0` to omit that request field.
No prompt, OCR or model reply report is written.

### Research page benchmark

The search benchmark measures `DocumentSearch` alone. The Research page benchmark measures what a person waits for in a
browser: from the key, click or navigation to painted results, through the Blazor circuit, the workspace service,
PostgreSQL, rendering and thumbnails. It is explicit and synthetic, and is not part of `dotnet test` or CI.

Fill a disposable database and archive folder, set a password for `anna` with Kenny's own command, and start a published
build against them without AI. Use the same PostgreSQL limits as above and a size of 500, 2000 or 10000:

```bash
docker run -d --name kenny-research-bench --memory 1g --cpus 4 -e POSTGRES_USER=kenny -e POSTGRES_DB=kenny -e POSTGRES_PASSWORD=bench \
  -p 127.0.0.1:5499:5432 "$(grep -oP 'image:\s*\K\S+' deploy/dev/compose.yml)"
KENNY_BENCH_SERVER='Host=127.0.0.1;Port=5499;Username=kenny;Password=bench' KENNY_BENCH_DATABASE=bench_2000 KENNY_BENCH_DOCUMENTS=2000 \
  KENNY_BENCH_ARCHIVE=/tmp/kenny-bench/archive_2000 dotnet test -c Release --project tests/Kenny.Tests/Kenny.Tests.csproj -- \
  --explicit only --filter-class Kenny.Tests.Search.ResearchBenchmarkData
dotnet publish src/Kenny.Web -c Release -o /tmp/kenny-bench/publish
```

Run the published `Kenny.Web.dll` with `ASPNETCORE_ENVIRONMENT=Production`, `ASPNETCORE_URLS=http://127.0.0.1:5090`,
`Kenny__Ai__Provider=None`, `Kenny__Ai__Embeddings__Provider=None`, the `Kenny__Database__*` settings of the container
(a password file containing `bench`) and `Kenny__Archive__Folder`, `Kenny__Jobs__Folder`, `Kenny__Transfer__Folder` and
`Kenny__SignIn__KeyFolder` below `/tmp/kenny-bench`. The seeded vocabulary differs from the example archive context, so
store it as already imported before the first start:
`INSERT INTO settings VALUES ('archive-context', '<examples/context.example.json>'::jsonb, 'import', now())`.
Set the password with `accounts set-password anna` (two lines on standard input from a mode-600 file), then measure:

```bash
KENNY_BENCH_PASSWORD_FILE=~/.config/kenny/bench_password node tools/research-benchmark/research-benchmark.mjs \
  --url http://127.0.0.1:5090 --rounds 5 --out /tmp/kenny-bench/desktop.json
# --enter presses Enter after typing; --mobile --cpu 4 --network 4g emulates a slower phone; --only load,search,filter,return,memory
```

The script starts its own headless Chrome through the DevTools protocol, signs in and reports p50/p95 for loading Research
(empty and warm browser cache, from Home), typing searches (about 8 characters per second, measured from the last key),
pasting, a tag filter, returning from a document and 100 mixed interactions with heap, DOM and listener counts. Results
contain timings and counts, never document content. Measure the base and the change with the same database, saved search
and options. For a closer look, open the same build in Chrome DevTools (or Chrome DevTools MCP): record a trace while
reloading Research or typing, and check LCP, long tasks and the circuit messages in the network panel.

Measured on 2026-12-27 against `dev` (`59a3007`) on the workstation of the search benchmark, Chrome 159, Release,
warm server, p50 / p95 in ms. *Typing* is measured from the last key, including the 150 ms pause; the base needed Enter:

| | 2,000 before | 2,000 after | 10,000 before | 10,000 after | 10,000 phone before | 10,000 phone after |
| --- | --- | --- | --- | --- | --- | --- |
| Open Research: LCP | 136 / 144 | 92 / 108 | 180 / 184 | 132 / 156 | 116 / 132 | 104 / 128 |
| Open Research: search box ready | 119 / 129 | 93 / 95 | 163 / 175 | 115 / 186 | 526 / 540 | 575 / 577 |
| From Home: page complete | 113 / 120 | 84 / 86 | 152 / 164 | 103 / 110 | 431 / 436 | 428 / 430 |
| Typical search, typing | – | 176 / 209 | – | 178 / 237 | – | 238 / 280 |
| Typical search, Enter | 31 / 64 | 25 / 57 | 34 / 106 | 26 / 84 | 112 / 143 | 115 / 129 |
| Misspelled, typing / Enter | 40 / 170 (Enter) | 181 / 225, 30 / 78 | 55 / 193 (Enter) | 196 / 338, 44 / 183 | 117 / 246 (Enter) | 253 / 380, 115 / 346 |
| Common words, typing / Enter | 69 / 77 (Enter) | 214 / 295, 65 / 167 | 180 / 195 (Enter) | 325 / 340, 173 / 187 | 240 / 250 (Enter) | 375 / 376, 226 / 227 |
| Pasted query | 29 / 33 (Enter) | 26 / 35 | 30 / 42 (Enter) | 30 / 34 | 88 / 99 (Enter) | 101 / 101 |
| Tag filter with text | 69 / 78 | 68 / 74 | 160 / 174 | 153 / 171 | 232 / 235 | 220 / 229 |
| Back from a document | 120 / 122 | 81 / 88 | 299 / 300 | 163 / 182 | 537 / 558 | 450 / 464 |

Before, opening or returning to Research searched twice and showed *Opening…* between the prerendered and the interactive
results (the result list was replaced two or three times); now it searches once and renders once. CLS was 0 and no long
task occurred in either version. 100 interactions left the heap at 3.1 MB and the DOM within five nodes. Two people
searching at once while all thumbnails were regenerated measured the same as one. On the throttled phone the search box
becomes ready about 50 ms later: the 16 KB handed-over result goes back over the slow upload when the circuit starts;
on a NAS, whose search takes longer, the saved search should outweigh it. Thumbnails stay `no-store`: lazy loading
already limits a phone to about seven (42 kB) that load after the text, and returning reuses them.

Targets of #252 missed here: a typed search is 150 ms plus the search, so typical typing searches reach 209–280 ms at
p95 (goal 150–200 ms) and misspelled ones 338–380 ms (goal 300 ms); Enter meets them. Phone loading is above 500 ms
to a usable box. Not measured: the NAS, a real phone, a cold disk cache, 25,000 documents in the browser.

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

## Search quality and speed

[HouseholdCorpus](../../tests/Kenny.Tests/Search/HouseholdCorpus.cs) is a synthetic household archive of 182 German and
English documents, and [HouseholdQueries](../../tests/Kenny.Tests/Search/HouseholdQueries.cs) holds 248 queries with
the documents a person would accept. `SearchRelevanceTests` runs them in a few seconds with the normal tests and fails below the
targets of #250. `HouseholdSearchTests` covers behaviour, access, migration and rebuild. To see every figure and miss:

```bash
KENNY_SEARCH_REPORT=/tmp/search.txt dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- --filter-class Kenny.Tests.Search.SearchRelevanceTests
```

Measured on 2026-12-27 against the search it replaced (`fd81caa`), with the same documents and queries:

| Queries | Known document first | In the first three | Right first result for an identifier | Answerable, but nothing found |
| --- | --- | --- | --- | --- |
| `All` (153) | 67.4 → 98.9 % | 67.4 → 100 % | 77.3 → 100 % | 28.8 → 0 % |
| `Later` (50) | 31.0 → 85.7 % (first run 73.8 %) | 31.0 → 90.5 % (first run 78.6 %) | 60.0 → 100 % | 66.0 → 4.3 % |
| `Validation` (45) | 37.5 → 97.5 % | 37.5 → 97.5 % | 66.7 → 100 % (first run 66.7 %) | 60.5 → 2.3 % |

The search was improved after looking at `All` and `Later`, so `Validation` is the most honest figure; one defect with identifiers
beside an unknown word was corrected after its first run. The same author wrote the documents, queries and search, so expect less from a real archive.
The remaining misses need knowledge of meaning, such as *Strafzettel* or *GEZ*. Label a new query from the documents,
not from the results, and never change a label to improve a figure.

### Search benchmark

`SearchBenchmark` is explicit and never runs with the other tests. It fills a PostgreSQL that you start for it, or migrates and
measures an existing benchmark database. Never point it at an archive.

```bash
docker run -d --name kenny-search-bench --memory 1g --cpus 4 -e POSTGRES_USER=kenny -e POSTGRES_DB=kenny -e POSTGRES_PASSWORD=bench \
  -p 127.0.0.1:5499:5432 "$(grep -oP 'image:\s*\K\S+' deploy/dev/compose.yml)"
KENNY_BENCH_SERVER='Host=127.0.0.1;Port=5499;Username=kenny;Password=bench' KENNY_BENCH_DATABASE=bench KENNY_BENCH_DOCUMENTS=10000 \
  KENNY_SEARCH_REPORT=/tmp/bench.txt dotnet test -c Release --project tests/Kenny.Tests/Kenny.Tests.csproj -- \
  --explicit only --filter-class Kenny.Tests.Search.SearchBenchmark
docker rm -fv kenny-search-bench
```

Measured on 2026-12-27 on a 16-core Linux workstation with PostgreSQL 19.0 limited to 4 cores and 1 GiB, .NET 10 in Release, warm
cache, one person, including passages (milliseconds, p50 / p95):

| | 2,000 before | 2,000 | 10,000 before | 10,000 | 25,000 |
| --- | --- | --- | --- | --- | --- |
| All queries | 64 / 2,862 | 5 / 39 | 5 / 12,777 | 7 / 76 | 13 / 130 |
| Misspelled | 63 / 3,528 | 11 / 56 | 5 / 16,798 | 24 / 132 | 51 / 247 |
| Common words | 3,183 / 3,259 | 76 / 107 | 15,556 / 15,908 | 177 / 204 | 336 / 369 |
| Filtered | – | 11 / 147 | – | 22 / 358 | 59 / 633 |
| Four people at once | – | 5 / 39 | – | 7 / 81 | 15 / 168 |
| Filing one document | 2.4 / 16 | 3.8 / 29 | 2.8 / 26 | 4.3 / 29 | 3.8 / 15 |
| Database size | 104 MB | 87 MB | 421 MB | 338 MB | 763 MB |

*Before* ran each query once, because a full run would have taken hours. *Filtered* often excludes the wanted document and then tries every
fallback; at 10,000 documents this misses the goal of 300 ms. PostgreSQL used at most 276 MB. With a quarter of one core, 2,000 documents
took 7 / 169 ms. This is not a measurement on the NAS, and a cold disk cache was not measured. The synthetic text repeats
common words on every page and has an artificially large vocabulary, which makes it harder than most archives.
