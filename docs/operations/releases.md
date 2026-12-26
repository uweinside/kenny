# CI, releases and production promotion

## GitHub Actions

| Workflow | Runs on | Does |
| --- | --- | --- |
| [ci.yml](../../.github/workflows/ci.yml) | Pull requests into `dev` or `main` | Chooses the validation for the change, calls `build.yml` and ends in one gate check. Uploads and publishes nothing. |
| [build.yml](../../.github/workflows/build.yml) | Push to `main` after a release PR is merged; called by `ci.yml`; manual on `dev` | The single implementation of build and test: workflow lint, Python tests, build, `dotnet format --verify-no-changes`, the full .NET suite with `KENNY_LIVE_MISTRAL=0`, then the production image and its [image tests](../deployment.md#testing-the-image). Only a push to `main` keeps the image as an artifact for seven days. Does not publish to GHCR. |
| [publish.yml](../../.github/workflows/publish.yml) | Published GitHub release | Publishes the existing tested image from the successful `main` run for the tagged commit, then proposes stable releases in an infrastructure PR. Does not build an image or run tests. |

### Pull request gates

Feature branch pushes run nothing; validate locally while developing, and CI runs once the pull request exists.
Both build jobs run on the self-hosted `omnombuild` runner, one at a time, and newer pushes cancel superseded PR runs.

| Pull request | Validation | Required check |
| --- | --- | --- |
| Into `dev`, documentation or agent instructions only | None; the gate passes in seconds | `Dev gate` |
| Into `dev`, other changes | Workflow lint, Python tests, build, formatting, full .NET suite including PostgreSQL migrations and OCR/PDF tests | `Dev gate` |
| Into `dev`, changes to Dockerfile, `.dockerignore`, props, projects, `deploy/`, image tooling, migrations, web assets or the build workflows | The above plus production image build, compatibility tests and private-file canary | `Dev gate` |
| Into `main` | Everything, always, including the image | `Release gate` |

The gate fails when the needed validation failed, was cancelled, never ran, or the pull request comes from a fork.
A skipped job is never a pass. Unknown changes, an unreadable file list and workflow edits get the full validation.
Ordinary C# changes reach the image tests at the release PR; the `main` build still validates the exact merged commit.
Branch protection should require `Dev gate` for `dev` and `Release gate` for `main`. GitHub Copilot code review
remains a separate, advisory ruleset review and must not be a required approval.

Intentionally deferred until the runner is profiled, as scheduled or on-demand workflows: dependency vulnerability
audit (restore already audits and fails on advisories), large synthetic document batches and extended OCR,
browser regression (there is no automated browser suite yet), performance and search benchmarks, and live-API tests
(never in CI).

### Runner trust

`omnombuild` is trusted infrastructure: Docker access is administrative control of the runner VM, and pull request
code from this repository runs as the same account that builds `main`. Workflows therefore skip forks, avoid
`pull_request_target`, keep separate NuGet caches for PR and `main` builds and remove job leftovers on every run.
YAML cannot enforce the rest, because a pull request can edit the workflow. In the repository settings, require approval
for workflow runs from forks and outside collaborators, keep approval for Copilot-agent workflow runs, and limit the
runner group to this repository. Untrusted code needs a separate runner or VM.

The built-in `GITHUB_TOKEN` reads Kenny; only the publishing
job has `packages: write`. Promotion uses `packages: read` and a short-lived infrastructure-only
GitHub App token. Actions are pinned to full commit SHAs with a version comment. To update a pin,
take the SHA from the action's repository: `gh api repos/actions/checkout/commits/<tag> --jq .sha`.
Release images are built without a layer cache, with current packages.

## Publishing a release

Set [VERSION](../../VERSION) in the release PR to the intended new version, without `v`,
such as `0.4.1` or `0.5.0-rc.1`. The main build bakes it into the image; the GitHub release tag
must match it with a leading `v`. Publication cannot substitute an image from another commit or version.

1. Follow the [owner-controlled merge and backup](../engineering/working-agreements.md#releases).
   Wait for *Build and test* to succeed for the exact merge commit on `main`.
2. Within seven days of that build, publish the version from the merge commit. Replace the example
   version, title and full merge SHA, and add `--prerelease` for a pre-release:

   ```bash
   merge_sha=REPLACE_WITH_FULL_MERGE_SHA
   gh release create v0.4.1 --target "$merge_sha" --title "Kenny 0.4.1" --generate-notes
   ```

3. Check the image digest in the corresponding *Publish image* run summary. After the private-package check, stable releases
   can propose that digest in an infrastructure PR. A GitHub pre-release flag **or** a version
   suffix excludes promotion, not publication.
4. Review the infrastructure PR's **current head**, [back up production](nas.md#backup-and-restore),
   then have the owner approve and merge it when ready. Doco-CD deploys only after the infrastructure
   default branch changes. Kenny's workflow never merges that PR or connects to the NAS.

The image is tagged with the version (`0.1.0`) and commit (`sha-<full SHA>`); there is no `latest`.
The publisher refuses to overwrite a version. Fix a bad release with a new version. Only the digest is immutable.

If publishing fails, use *Re-run failed jobs* while the main build's artifact is available.
If it expired and that version was not published, the owner can re-run the original *Build and test*
run on `main` before retrying publication. A rebuild may produce a different digest and cannot
replace a published version. If only promotion fails, *Re-run failed jobs* reuses the successful
publisher's digest without downloading the artifact or resolving a mutable tag.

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
