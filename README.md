# Kenny

*Kenny – fetch that paper*

Kenny is a private document archive for AirScan (eSCL) scans and PDF uploads.
Capture a stack of documents, review them later and search the filed originals and their text.

**Status:** operational alpha. The owner [confirmed version 0.2.0 on the NAS](docs/operations/nas.md)
on 23 December 2026. The features below describe development, not a particular release.

## What Kenny does

- **Capture:** scans over eSCL from the glass or the feeder, or takes several PDFs at once. Every PDF becomes a job of its own with an unchanged original; exact duplicates are flagged, never merged. Scanners are set up on *Settings → Scanners*.
- **Read:** enhances the pages and runs OCR, or reuses the text layer of a PDF when it is usable. Mistral proposes the metadata, and local rules ported from OmNom check it. A shared daily budget limits the cost.
- **Tag:** decides tags in a request of its own, by rules the household writes on *Settings → Tags*. Each tag is filled in, only suggested or left to people. Rules can be tried before saving, and a rule that is often wrong is demoted to suggestions.
- **Review:** every new scan and upload waits in the same inbox until a person accepts it. Drafts are saved, so a review can continue on another device.
- **Archive:** *Accept* files the document in Kenny's own archive, with a viewer and a correction history.
- **Research:** search with filters and saved selections, which can be exported. *Ask Kenny* answers questions about the selected or filtered documents, cites document and page, does the arithmetic locally and says when evidence is missing.
- **Maintenance:** ranked suggestions for improving the archive, in sessions that can be interrupted and resumed.
- **Move and keep:** exports everything into one documented ZIP file and restores it into a new Kenny, also years later ([export and import](docs/portable-archive.md)).

The web interface is in English and German. Users sign in with Kenny accounts, which admins manage on *Settings → Accounts*.

### Install Kenny as an app

On a supported browser, choose **Install Kenny** in the app. Kenny appears in the desktop application
launcher or mobile home screen and opens in standalone mode. If the browser does not expose a native
prompt, use its install-app menu; on iOS or iPadOS, use Safari's Share → **Add to Home Screen**.
Installation is optional and Kenny remains a normal server-rendered browser application.

PWA installation requires HTTPS and a certificate trusted by the device. For the private
`kenny.home.arpa` deployment, trust the NAS/private certificate chain on each device. Plain HTTP is
supported for development on `localhost`, but does not enable installation from another host.

The installed app is not an offline archive. It needs the Kenny server for sign-in, documents,
uploads, scanning, search and editing. If the server is unreachable, Kenny shows a branded page that
asks the user to reconnect; the service worker stores only that public page and PWA icons, never
private document or account responses. New application code is fetched from the network and workers
update without reloading active work.

Installation details and platform-dependent browser menus differ:

| Platform | Expected path | Validation needed |
| --- | --- | --- |
| Windows / Linux | Chrome or Edge: **Install Kenny** / install-site-as-app action | Real OS launcher and standalone check per device |
| macOS | Supported Chrome, Edge or Safari installation action; Safari menu names vary by release | Real Dock/launcher and trusted-certificate check |
| Android | Chrome or Edge native install prompt | Real home-screen and standalone check |
| iOS / iPadOS | Safari Share → **Add to Home Screen** | Real home-screen check; no programmatic prompt |

**Still open:** Kenny reads Paperless-ngx for a one-time migration; it does not upload to it.
A real development-export rehearsal and an owner-run NAS restore are still needed before
[cutover](docs/development-plan.md#4-maintenance-bring-the-paperless-archive-home).

## Documents

| Task | Start here |
| --- | --- |
| Understand the application | [Architecture and data flow](docs/architecture/overview.md), [owner decisions](docs/architecture/decisions/owner-decisions.md), [behaviour and configuration](docs/design.md) |
| Run and verify a change | [Workstation and dev container](docs/development.md), [tests and rehearsals](docs/testing/verification.md) |
| Contribute | [Agent instructions and coding conventions](AGENTS.md), [working agreements](docs/engineering/working-agreements.md), [definition of done](docs/engineering/definition-of-done.md) |
| Explore AI-assisted engineering | [Incremental HVE adoption](docs/engineering/hve-adoption.md) |
| Check access or data handling | [Accounts, archive visibility, provider requests and diagnostics](docs/security/access-and-data.md) |
| Move to another Kenny or read an export | [Export, restore, archive format and compatibility](docs/portable-archive.md) |
| Ship and operate | [Image and schema](docs/deployment.md), [CI and releases](docs/operations/releases.md), [NAS runbook](docs/operations/nas.md) |
| Understand product direction | [Vision](docs/vision.md), [roadmap and acceptance checks](docs/development-plan.md), [UI plan](docs/ui-plan.md) |
| Trace migration history | [Paperless import contracts](docs/paperless-import-notes.md), [architecture comparison](docs/history/paperless-architecture-review.md) and [earlier handovers](docs/history/) |

## Quick start

1. Install the [.NET 10, OCR, PDF and Docker prerequisites](docs/development.md#prerequisites)
   or open the [VS Code dev container](docs/development.md#vs-code-dev-container).
2. On the workstation, create the [database password file and start PostgreSQL](docs/development.md#database).
   The dev container has its own service.
3. Create the [first administrator](docs/development.md#sign-in) once.
4. [Build and run with the fake scanner](docs/development.md#build-test-run), or use **F5**
   with [Kenny + fake scanner](docs/development.md#vs-code). Sign in at `http://localhost:5080`.
   Use synthetic documents. No Mistral key or Paperless account is needed.

## Configuration

See the [configuration table](docs/design.md#configuration) and [saved settings](docs/design.md#settings)
for precedence. Configure secret file paths, not values. The [development context](examples/context.example.json)
is synthetic. Keep the real context outside Git.

## Deployment on the NAS

[Publishing a release](docs/operations/releases.md#publishing-a-release) publishes the tested
image privately to GHCR. A stable release proposes its digest in an infrastructure PR. Doco-CD
deploys after the owner merges that PR. See [first installation](docs/operations/nas.md#first-installation)
for the account and backfill commands. [Back up before upgrading](docs/operations/nas.md#upgrades-and-rollback).
The [local restore check](docs/testing/verification.md#local-recovery-rehearsal) uses synthetic data;
it does not replace the [NAS restore rehearsal](docs/operations/nas.md#restore-rehearsal-before-cutover).

## Project layout

| Path | Contents |
| --- | --- |
| `src/Kenny.Web` | Blazor Web App (interactive server): pages, sign-in, endpoints, hosting. No business logic |
| `src/Kenny.Core` | Domain services and workers by namespace: capture and jobs, OCR, AI, OmNom rules, tags, archive storage, research, maintenance, read-only Paperless import, settings and accounts, portable export and import (`Transfer`). `Data` holds `KennyDb` and migrations; `Backup` is a package foundation, not an application backup workflow |
| `tools/Kenny.FakeScanner` | Simulated eSCL scanner for tests and local runs |
| `tools/Kenny.RecoveryRehearsal` | Synthetic database, job and archive restore verifier; used by `tools/recovery-rehearsal.sh` |
| `tools/image-test`, `tools/publish-image.sh` | Test the production image on Docker Engine 24.0.2 and publish it; used by GitHub Actions |
| `tools/check-workflows.sh` | Lints the GitHub Actions workflows with a pinned actionlint container |
| `tools/promote-release.py` | Proposes a release for production in the infrastructure repository; used by GitHub Actions |
| `tools/dev-database.sh` | Starts and stops the development database; used by the VS Code tasks |
| `tools/omnom-parity` | Generates the parity fixtures from OmNom's own rule functions |
| `tools/paperless-dev` | Creates the `kenny` user in the development Paperless |
| `tests/Kenny.Tests` | The .NET tests |
| `tests/test_*.py` | Tests of the release promotion and development database scripts |
| `deploy/` | Production Compose project with its environment example and optional Paperless network, the container's `kenny` command and health check, the development database (`deploy/dev/compose.yml`) and the image smoke test |
| `.github/` | GitHub Actions workflows, Copilot guidance and the *Issue Scribe* and *Issue Fixer* agents |
| `.devcontainer/` | VS Code development container with .NET, OCR tools, PostgreSQL and isolated named storage |
| `docs/` | Documentation (above); `docs/context.example.json` is the format reference from the handover |
| `examples/` | Synthetic examples |

## Upgrade notes

Both changes predate the first release, 0.1.0; they matter only for a development installation from before then.

**2026-12: SQLite to PostgreSQL.** The pre-release switch did not import `kenny.db` or
`settings.db`. It started with an empty job list, configuration defaults and a one-time context
import. Cleanup of obsolete SQLite files and job folders was manual, not a step for subsequent
upgrades. `Kenny:Database:*` and a password file replaced `Jobs:Database` and `Settings:Database`.

**2026-12: Kenny's own accounts.** The Paperless sign-in is gone ([decision 25](docs/architecture/decisions/owner-decisions.md)). Nobody can sign in until the first account exists; create it as in the [quick start](#quick-start). The setting `Paperless:SignInGroup` is gone and a saved value is ignored. The Paperless group `kenny-users` and the permissions `view_user` and `view_group` of the Paperless user `kenny` are no longer needed.

## Licence

MIT; see [LICENSE](LICENSE).
