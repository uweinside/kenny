# CI, releases and production promotion

## GitHub Actions

| Workflow | Runs on | Does |
| --- | --- | --- |
| [ci.yml](../../.github/workflows/ci.yml) | Pull requests into `dev` or `main` | Chooses the validation for `dev` PRs and calls `build.yml`; `main` PRs use a merge gate. Both end in one gate check and publish nothing. |
| [release.yml](../../.github/workflows/release.yml) | Manual preparation on `dev`; push to `main` | Opens or updates the owner-reviewed `dev` → `main` PR, or performs the one release build and publishes/promotes the exact merge commit. |
| [build.yml](../../.github/workflows/build.yml) | Called by `ci.yml` or `release.yml`; manual on `dev` | Builds once, formats without restore and tests without rebuilding. `full` includes workflow lint, Python tests and the [production image tests](../deployment.md#testing-the-image). |
| [publish.yml](../../.github/workflows/publish.yml) | Manual retry dispatch | Publishes or retries the existing tested image from a successful `release.yml` run, then proposes stable releases in an infrastructure PR. It never builds or tests. |
| [runner-smoke-test.yml](../../.github/workflows/runner-smoke-test.yml) | Manual on `dev` | Runner diagnosis: isolated cold restore, disposable Docker/PostgreSQL and synthetic OCR probes. Not an application gate. |

### Pull request gates

Feature branch pushes run nothing; validate locally while developing, and CI runs once the pull request exists.
Build jobs run on fresh GitHub-hosted Ubuntu 24.04 runners, and newer pushes cancel superseded PR runs.
OCR and image tools are installed per job; no NuGet cache is shared between jobs.

| Trigger / change | Before #244 | Now |
| --- | --- | --- |
| Push to feature or `dev` | No push build | Unchanged. Updates to an open PR run PR CI once; newer runs cancel older ones for that PR. |
| `dev` PR, repository prose or agent instructions | Skip build for any `.md` | `docs`: no application/image job. Only known non-runtime documentation qualifies. |
| `dev` PR, About page/date presentation | Whole solution suite | `display`: build, format, xUnit display and bUnit regressions. No Docker or OCR. |
| `dev` PR, shipped help Markdown | Incorrectly skipped as prose | `help`: build, format, catalog and web/DB help regressions. No image or OCR. |
| `dev` PR, localized catalogs or mixed display/help edits | Whole solution suite | `ui-copy`: localization, help and display tests together, including German/English resources and request culture. |
| `dev` PR, known application logic or a presentation change mixed with it | Full .NET, Python and workflow lint | `solution`: full mandatory .NET suite (including PostgreSQL, migration, archive, provider and OCR checks), build and format; no unrelated tooling or image job. |
| `dev` PR, schema/shared build inputs, containers, workflow/tool edits or unknown impact | Image only for a matched path; otherwise solution only | `full`: solution plus Python, workflow lint and production image compatibility, migration and private-file checks. |
| `main` PR / `main` push | Merge gate / one full release build plus retained image | The PR gate validates the full classified change without rebuilding. The exact merge commit is built, tested and retained once by the push to `main`. |
| Manual `Build and test` on `dev` | Full | Full; `gh workflow run build.yml --ref dev`. Never release-eligible. |
| Stable or pre-release publication | Publish the tested main artifact | The push-to-main release run creates the release and promotes stable releases. Manual retries reuse the exact artifact and never rebuild or retest. |
| Manual runner smoke / schedule | Manual only / none | Unchanged. No automatic retry or nightly repetition. |

The [selector](../../tools/ci_scope.py) uses both sides of renames in the tested merge diff. Add a narrow
case only with an identified test boundary. An empty or unreadable diff gets full validation; a failed
classifier, untrusted fork, missing mandatory test result or missing mandatory image fails the gate.
Only the explicitly classified documentation skip counts as success without tests. The stable check
names are `Dev gate` and `Release gate`; require only the corresponding gate if enabling protection.
At the #244 audit neither branch had required checks. Release publication is independently gated even
without a branch rule. The image job cannot start until the solution job reports success.

**Cost baseline.** In [a dev PR](https://github.com/red-dot-camel/kenny/actions/runs/52012789870)
CI took 7m55s: build 56s, format 75s, .NET tests 308s. In the [release PR](https://github.com/red-dot-camel/kenny/actions/runs/52017437941)
CI took 13m56s, including image build 171s and image validation 163s. The
[main run](https://github.com/red-dot-camel/kenny/actions/runs/52019064408) took 14m46s (64s to retain
the tested image). On the workstation the no-build display/help/combined UI selections took
2.6s/18.2s/20.6s (8/24/51 tests), versus 5m03s for all 898 mandatory cases. Holding
build/format constant, estimate **about five minutes saved per display PR**; not a runner benchmark
or a project-wide percentage. Shipped help deliberately gains checks rather than saving time.
Most recent features crossed high-risk boundaries. No equivalent substitute was found for the database
template tests, OCR pipeline, portable archive round trip or Engine 24 image rehearsal. Browser install
checks are manual. These measurements predate the move to GitHub-hosted runners and are not estimates
of current timings. Do not reuse PR binaries or image layers in release builds. The historical `trial.yml` has no workflow
file on either integration branch and is not a current gate.

**GitHub AI review.** Kenny is personal-account owned. The review-only `Copilot review for default
branch` ruleset was disabled in #244; do not re-enable it. There is no repository review workflow,
CODEOWNERS assignment, required AI approval or review webhook. The historical dynamic Copilot workflow
is not itself an automatic trigger. Do not disable unrelated Copilot features. When auditing, check
**Settings → Rules → Rulesets**, **Branches**, **Webhooks**, and **Settings → Integrations → GitHub Apps**.
For an installed reviewer, configure its Kenny-specific automatic review, update and retry settings
off (or remove Kenny from that review integration). Account installations are not exhaustively
enumerated by the repository API. Each contributor must also check **profile → Copilot settings →
Code review → Automatic Copilot code review** is off; personal settings are independent of rulesets.

Intentionally deferred as scheduled or on-demand workflows: dependency vulnerability
audit (restore already audits and fails on advisories), large synthetic document batches and extended OCR,
browser regression (there is no automated browser suite yet), performance and search benchmarks, and live-API tests
(never in CI).

### Runner trust

GitHub-hosted jobs run on fresh virtual machines; Docker access controls that job's VM. Workflows skip forks,
avoid `pull_request_target` and do not share NuGet caches between pull requests and releases.
In repository settings, require approval for workflow runs from forks and outside collaborators and keep
approval for Copilot-agent workflow runs. Review workflow changes before trusting their results.

The built-in `GITHUB_TOKEN` reads Kenny; only the publishing
job has `packages: write`. Promotion uses `packages: read` and a short-lived infrastructure-only
GitHub App token. Actions are pinned to full commit SHAs with a version comment. To update a pin,
take the SHA from the action's repository: `gh api repos/actions/checkout/commits/<tag> --jq .sha`.
Release images are built without a layer cache, with current packages.

## Publishing a release

Use the [release-kenny skill](../../.github/skills/release-kenny/SKILL.md) to calculate the
next SemVer, prepare `VERSION`, and follow the release workflow. It derives patch/minor/major
from commits since the latest stable tag but requires owner confirmation before version or release changes.

Set [VERSION](../../VERSION) in the release PR to the intended new version, without `v`,
such as `0.4.1` or `0.5.0-rc.1`. The main build bakes it into the image; the GitHub release tag
must match it with a leading `v`. Publication cannot substitute an image from another commit or version.

1. Start the **Release** workflow manually on `dev` with the version. It verifies `VERSION`,
   verifies dev is ahead of main and opens or updates one owner-reviewed `dev` → `main` PR.
   It never merges the PR.
2. The owner reviews and merges the release PR with a merge commit. No application build or image
   job runs in the release PR; the exact merge commit is built once by the **Release** workflow
   on its push to `main`.
3. Wait for the **Build release commit once** job, private-package check and release creation.
   The publish job copies that exact tested OCI artifact byte for byte to GHCR and creates
   `v<version>` at the merge SHA. Stable releases then propose the exact digest in an infrastructure PR.
   A version suffix creates a pre-release and excludes promotion, not publication.
4. Review the infrastructure PR's **current head**, [back up production](nas.md#backup-and-restore),
   then have the owner approve and merge it when ready. Doco-CD deploys only after the infrastructure
   default branch changes. Kenny's workflow never merges that PR or connects to the NAS.

The image is tagged with the version (`0.1.0`) and commit (`sha-<full SHA>`); there is no `latest`.
The publisher refuses to overwrite a version. Fix a bad release with a new version. Only the digest is immutable.

If publishing fails, use *Re-run failed jobs* on the **Release** run while the tested artifact is available.
If only promotion fails, rerun the **Release** promotion job or the manual **Publish image** retry
workflow; neither path rebuilds or retests. If the artifact expired, rerun the release from the merge
commit, producing a fresh digest only for a genuinely unpublished version. A rebuild never replaces
an already-published version.

The workflow copies the image tested on Docker Engine 24.0.2 byte for byte to GHCR.
To check the published manifest after signing in to GHCR, replace `<digest>` with the hex digest:

```bash
skopeo inspect --raw 'docker://ghcr.io/red-dot-camel/kenny@sha256:<digest>' | jq '{mediaType, layers: [.layers[].mediaType]}'
```

Expect `application/vnd.oci.image.manifest.v1+json` and only `…tar+gzip` layers.

### Checking that the package is private

Package visibility is separate from repository visibility. The workflow checks anonymous access
**after** publication, so a failed check does not unpublish the image. To check it yourself:

```bash
curl -s -o /dev/null -w '%{http_code}\n' 'https://ghcr.io/token?service=ghcr.io&scope=repository:red-dot-camel/kenny:pull'
```

`401` or `403` means anonymous access is refused. With `200`, check for public access immediately.
The package page (GitHub → profile → *Packages* → `kenny`) must show *Private*, and *Package settings*
must list only `kenny` and intended accounts. With `read:packages` (`gh auth refresh -s read:packages`):

```bash
gh api user/packages/container/kenny --jq .visibility    # private
```

Doco-CD needs its own classic personal access token with only `read:packages` on the NAS.
Keep it out of Git and GitHub Actions.

### Production promotion setup

[tools/promote-release.py](../../tools/promote-release.py) changes only the shared Kenny image
scalar in `red-dot-camel/omnom-infrastructure`'s `kenny/compose.yml` for both app and migrator.
Pinned PyYAML locates the scalar; the script does not reserialize the YAML. Comments, anchors,
database pins, secret references, settings, quoting and line endings outside it stay byte-for-byte
unchanged. Ambiguous, unpinned or unshared images fail closed. Compose validates the result with
`config --no-env-resolution --quiet` before any push, without reading NAS secret or service env
files, pulling images, running containers or printing private configuration.

1. Register a dedicated GitHub App owned by `red-dot-camel`. Disable webhooks. No callback, webhook
   secret, organization permissions or account permissions are needed.
2. Grant only these **repository permissions**:

   | Permission | Access | Reason |
   | --- | --- | --- |
   | Contents | Read and write | Read Compose and update the reserved branch |
   | Pull requests | Read and write | Find, create and update the review-only PR |
   | Metadata | Read (implicit) | Find the infrastructure default branch |

   Install the App on **only** `red-dot-camel/omnom-infrastructure` using *Only select repositories*.
   Do not grant Actions, Workflows, Administration, Secrets or Packages permissions. Contents
   permissions cannot be limited to a path; the script, reserved branch and owner review narrow the edit.
3. Generate an App private key. In **Kenny's** repository settings under *Secrets and variables → Actions*,
   set `KENNY_PROMOTION_APP_CLIENT_ID` to the client ID, not the installation ID, and
   `KENNY_PROMOTION_APP_PRIVATE_KEY` to the complete PEM key. Use the settings UI or
   `gh secret set KENNY_PROMOTION_APP_PRIVATE_KEY < /secure/path/app.pem`. Never put the key in Git or logs.
   Rotate and revoke keys through App settings. The token action requests only the two write permissions
   above for one repository and revokes the short-lived token when the job ends.
4. Reserve `promote/kenny-production` in the infrastructure repository. The PR targets its default
   branch. Where repository rules permit, restrict App pushes to the reserved branch. Never give it a
   default-branch bypass. Keep auto-merge disabled and require owner review of the current head.
5. On an owner-approved stable release, check the summary and infrastructure PR: one changed file,
   one image scalar, release version, source commit, exact published digest and release URL.
   Missing setup fails only promotion; the published image remains available.
   [Synthetic regression tests](../testing/verification.md#script-and-image-checks) need no live release.

### Retry and ordering safeguards

Publishing and promotion share one serialized workflow. Retries reuse the reserved branch and at most
one open PR, including when a push succeeded but PR creation failed. If infrastructure changed, retry
starts from the latest default branch and reapplies only the image scalar. A lease refuses concurrent
promotion-branch changes; a default-branch change detected before push requires another retry.

The script reads version labels for the current production and promotion images through authenticated
GHCR access, including the original digest-only v0.1.0 pin. It skips lower versions (numeric ordering,
so `0.10.0` follows `0.9.0`) and rejects equal versions with different digests. An already-deployed
digest is a no-op. A retry does not reopen a PR closed without merging for that release. A newer release
updates the same open PR. These safeguards do not cover manual pin edits, reopening old PRs or merging
an outdated head.
