# Kenny: coding agent instructions

Kenny is a private .NET 10 document archive. AirScan (eSCL) scans and PDF uploads go through OCR,
Mistral proposals and human review before filing. Paperless-ngx is a read-only migration source,
not the archive or identity provider. Import has its own policy (decision 30).

- Before changing behaviour, read the relevant [design](docs/design.md) and
  [owner decisions](docs/architecture/decisions/owner-decisions.md). See the [architecture](docs/architecture/overview.md)
  and [project layout](README.md#project-layout) for boundaries.
- Keep the change focused. Follow the [working agreements](docs/engineering/working-agreements.md#git):
  GitHub `origin` via `gh`, issue → linked branch from `dev` → PR into `dev` → merge.
  `main` is owner-controlled; never push to it directly. Forgejo `local-backup` is a mirror only.
- Update the [owning document](docs/engineering/working-agreements.md#documentation-and-evidence),
  review the diff and apply the [definition of done](docs/engineering/definition-of-done.md).
  Report only what you verified, especially for real devices and the NAS.

## Protect the archive

- Synthetic data only. Keep credentials, real documents, OCR text, prompts, model replies and the real
  `context.json` out of Git, fixtures, logs and chat. Only counts, IDs and field names from the archive
  may appear in chat. Never ask for a token; use a hidden prompt (`read -rs`).
- Use the fake scanner and mocked Mistral and Paperless first. No paid requests without owner approval.
  The standing allowance is for test documents only, up to 5 USD per development day (decision 20).
  Do not raise it or bypass the [OCR retention gate](docs/design.md#ocr).
- Use [development Paperless](docs/development.md#development-paperless) first. Production access,
  releases and cutover need the owner. The owner runs [NAS commands](docs/operations/nas.md).
  Preserve saved settings on upgrade; reset is not an upgrade step.
- Follow the [access and data rules](docs/security/access-and-data.md). Use `ILogger` message templates,
  not interpolation. Log IDs, counts, timings, status codes and costs, never usernames or content.

## Local loop

Follow [development setup](docs/development.md) first, including the database password file.
From the repository root on the workstation (the last two commands run in separate terminals):

```bash
docker compose -f deploy/dev/compose.yml up -d --wait
dotnet build
dotnet run --project tools/Kenny.FakeScanner
Kenny__Scanners__0__Name=Fake Kenny__Scanners__0__Url=http://localhost:5199 dotnet watch --project src/Kenny.Web
```

Create the [first account](docs/development.md#sign-in) once. A saved scanner list overrides configuration.
Build the Docker image locally only on request.

## Tests

Run only the [affected tests](docs/testing/verification.md), e.g.:

```bash
dotnet test --project tests/Kenny.Tests/Kenny.Tests.csproj -- --filter-namespace "Kenny.Tests.Jobs*"
dotnet format --verify-no-changes
```

- Before database-backed tests on rootless Docker, [set both socket variables](docs/testing/verification.md#rootless-docker)
  (`DOCKER_HOST`, `TESTCONTAINERS_DOCKER_SOCKET_OVERRIDE`); keep Ryuk enabled.
- Name xUnit v3 tests after behaviour, using underscores. Every bug fix needs a failing regression case.
  Preserve the ported OmNom rules; document deliberate differences and [regenerate parity fixtures](docs/testing/verification.md#parity-fixtures).

## Implementation rules

- Keep business logic in `Kenny.Core`, not `Kenny.Web`. Prefer a namespace folder over a new project.
  Run long work in server-side services, not a Blazor circuit. For web changes follow the
  [UI instructions](.github/instructions/web.instructions.md), including both `Messages` catalogs.
- Use English for code, comments, docs and commits. Use *Kenny* except in technical names. Archive metadata,
  Mistral prompts and schema keys stay German; map keys with `[JsonPropertyName]`. Owner-specific names belong in private context.
- Follow `.editorconfig`. Nullable is enabled; warnings are errors. Explain suppressions and null-forgiving `!`
  with a comment. Use file-scoped namespaces matching folders, one public type per matching file, sealed
  classes unless extensible, records for immutable data and short XML summaries for public types and non-obvious members.
- Prefer the BCL and existing packages. Centralize versions in `Directory.Packages.props`; justify additions in the commit.
- Use async throughout; pass `CancellationToken` last. No `.Result`, `.Wait()` or `async void` (except Blazor handlers).
  Return expected outcomes; never silently swallow failures. Inject `TimeProvider` and retry randomness.
- Use `IHttpClientFactory` clients with explicit timeouts and retries. Run external tools through `ExternalTool`
  with argument lists, timeout and cancellation, never a shell string. Write private files by temp file and rename; job directories use mode 700.
- Validate `KennyOptions` at startup; monitor editable settings. Access PostgreSQL through `IDbContextFactory<KennyDb>`,
  store UTC times and change the schema only by [committed EF migrations](docs/development.md#database), never `EnsureCreated`.
- New, changed or removed persistent user data needs a decision about the [portable export](docs/portable-archive.md#changing-the-format):
  map it in `Transfer/V1` or list it as excluded. Archives people already have must stay importable; never regenerate their fixtures.
