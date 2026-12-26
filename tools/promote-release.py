#!/usr/bin/env python3
"""Open a review-only infrastructure PR for a privately verified release image."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

import yaml


REPOSITORY = "red-dot-camel/omnom-infrastructure"
IMAGE = "ghcr.io/red-dot-camel/kenny"
BRANCH = "promote/kenny-production"
COMPOSE = "kenny/compose.yml"
VERSION = r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
IMAGE_PATTERN = re.compile(
    re.escape(IMAGE) + rf"(?::(?P<version>{VERSION}))?@(?P<digest>sha256:[0-9a-f]{{64}})"
)


class PromotionError(Exception):
    """A promotion failed safely, without exposing infrastructure configuration."""


def version_key(value):
    if not re.fullmatch(VERSION, value):
        raise PromotionError("Production promotion requires a stable semantic version.")
    return tuple(int(part) for part in value.split("."))


def command(args, *, cwd=None, data=None):
    result = subprocess.run(
        args, cwd=cwd, input=data, text=True, capture_output=True, check=False
    )
    if result.returncode:
        # Compose and registry errors can include private configuration or credentials.
        raise PromotionError(f"{args[0]} failed (exit {result.returncode}); no configuration printed.")
    return result.stdout


def api(endpoint, *, method="GET", payload=None):
    args = ["gh", "api", f"repos/{REPOSITORY}{endpoint}", "--method", method]
    if payload is not None:
        args += ["--input", "-"]
    return json.loads(command(args, data=json.dumps(payload) if payload is not None else None))


def image_scalar(text):
    """Find one physical image scalar, including one shared by YAML aliases."""
    try:
        document = yaml.compose(text, Loader=yaml.SafeLoader)
        effective = yaml.safe_load(text)
    except yaml.YAMLError:
        raise PromotionError("The infrastructure Compose YAML is invalid.") from None
    nodes = []
    visited = set()

    def visit(node):
        if id(node) in visited:
            return
        visited.add(id(node))
        if isinstance(node, yaml.MappingNode):
            keys = set()
            for key, value in node.value:
                if not isinstance(key, yaml.ScalarNode) or key.value in keys:
                    raise PromotionError("Ambiguous YAML mapping keys in Compose.")
                keys.add(key.value)
                if key.value == "image" and isinstance(value, yaml.ScalarNode):
                    if value.value.startswith(IMAGE):
                        nodes.append(value)
                visit(value)
        elif isinstance(node, yaml.SequenceNode):
            for value in node.value:
                visit(value)

    visit(document)
    if len(nodes) != 1 or not IMAGE_PATTERN.fullmatch(nodes[0].value):
        raise PromotionError("Expected one shared, digest-pinned Kenny image scalar.")
    node = nodes[0]
    if node.style not in (None, "'", '"') or node.start_mark.line != node.end_mark.line:
        raise PromotionError("The Kenny image must be a single-line YAML scalar.")
    if not isinstance(effective, dict) or not isinstance(effective.get("services"), dict):
        raise PromotionError("Compose services are missing.")
    for service in ("kenny", "migrate"):
        settings = effective["services"].get(service)
        if not isinstance(settings, dict) or settings.get("image") != node.value:
            raise PromotionError("Kenny and migrate must use the shared Kenny image.")
    return node


def replace_image(text, image):
    node = image_scalar(text)
    quote = node.style or ""
    updated = text[:node.start_mark.index] + quote + image + quote + text[node.end_mark.index:]
    image_scalar(updated)
    return updated


def deployed_version(image):
    match = IMAGE_PATTERN.fullmatch(image)
    if match is None:
        raise PromotionError("The existing Kenny image is not pinned by digest.")
    # Read the immutable image's own metadata, not a mutable version tag. This also
    # supports the initial production deployment, which has no version in its pin.
    config = json.loads(command([
        "skopeo", "inspect", "--config", f"docker://{IMAGE}@{match['digest']}",
    ]))
    value = config.get("config", {}).get("Labels", {}).get("org.opencontainers.image.version")
    if not isinstance(value, str):
        raise PromotionError("The existing image has no release version label.")
    version_key(value)
    if match["version"] is not None and match["version"] != value:
        raise PromotionError("The existing image tag disagrees with its immutable version label.")
    return value, match["digest"]


def guard_version(version, digest, existing):
    current_version, current_digest = deployed_version(existing)
    if version_key(version) < version_key(current_version):
        return False
    if version == current_version and digest != current_digest:
        raise PromotionError("A release version cannot be promoted with a different digest.")
    return True


def validate_compose(folder):
    command([
        "docker", "compose", "--env-file", "/dev/null", "-f", COMPOSE,
        "config", "--no-env-resolution", "--quiet",
    ], cwd=folder)


def promote(version, digest, revision, release_url, folder):
    version_key(version)
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
        raise PromotionError("The publishing job did not supply a valid immutable digest.")
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise PromotionError("The release source commit is invalid.")
    if release_url != f"https://github.com/red-dot-camel/kenny/releases/tag/v{version}":
        raise PromotionError("The release URL does not match the release version.")
    image = f"{IMAGE}:{version}@{digest}"
    base = api("")["default_branch"]

    def git(*args):
        return command([
            "git", "-c", "credential.helper=",
            "-c", "credential.helper=!gh auth git-credential", *args,
        ], cwd=folder).strip()

    def remote_ref(branch):
        result = git("ls-remote", "--heads", "origin", f"refs/heads/{branch}")
        return result.split()[0] if result else ""

    git("init", "--quiet")
    git("remote", "add", "origin", f"https://github.com/{REPOSITORY}.git")
    git("fetch", "--quiet", "--depth=1", "origin", f"refs/heads/{base}")
    base_sha = git("rev-parse", "FETCH_HEAD")
    git("checkout", "--quiet", "--detach", base_sha)
    file = folder / COMPOSE
    if file.is_symlink() or not file.is_file():
        raise PromotionError("The infrastructure Compose file must be a regular file.")
    original = file.read_bytes().decode("utf-8")
    base_image = image_scalar(original).value
    if not guard_version(version, digest, base_image):
        print("Skipped: production already pins a newer release.")
        return

    previous_sha = remote_ref(BRANCH)
    if previous_sha:
        git("fetch", "--quiet", "--depth=1", "origin", f"refs/heads/{BRANCH}")
        previous_sha = git("rev-parse", "FETCH_HEAD")
        previous = git("show", f"{previous_sha}:{COMPOSE}")
        if not guard_version(version, digest, image_scalar(previous).value):
            print("Skipped: the promotion branch already pins a newer release.")
            return

    if IMAGE_PATTERN.fullmatch(base_image)["digest"] == digest:
        print("Already promoted: production pins this digest.")
        return

    pulls = api(f"/pulls?state=all&head=red-dot-camel:{BRANCH}&base={base}&per_page=100")
    opened = [pull for pull in pulls if pull["state"] == "open"]
    if len(opened) > 1:
        raise PromotionError("Multiple open production promotion PRs require owner review.")
    # A rejected PR is an owner decision, not an invitation to reopen it on retry.
    if not opened and any(
        pull["state"] == "closed" and not pull["merged_at"]
        and f"<!-- kenny-release:{version} -->" in (pull["body"] or "")
        for pull in pulls
    ):
        print("Skipped: the owner closed this release's promotion PR.")
        return

    file.write_bytes(replace_image(original, image).encode("utf-8"))
    validate_compose(folder)
    git("add", "--", COMPOSE)
    tree = git("write-tree")
    if not previous_sha or tree != git("rev-parse", f"{previous_sha}^{{tree}}"):
        git("-c", "user.name=kenny-release[bot]", "-c",
            "user.email=kenny-release[bot]@users.noreply.github.com",
            "commit", "--quiet", "-m", f"Promote Kenny {version}")
        if remote_ref(base) != base_sha:
            raise PromotionError("The infrastructure base changed; retry against its new configuration.")
        # Only the reserved promotion branch is rewritten, and only if nobody
        # changed it since we inspected it. Never write the deployment branch.
        git("push", "--quiet", f"--force-with-lease=refs/heads/{BRANCH}:{previous_sha}",
            "origin", f"HEAD:refs/heads/{BRANCH}")

    body = (
        f"<!-- kenny-release:{version} -->\n"
        f"## Kenny {version}\n\n"
        f"- Release: {release_url}\n"
        f"- Source commit: [{revision}](https://github.com/red-dot-camel/kenny/commit/{revision})\n"
        f"- Image digest: `{digest}`\n"
        f"- Image: `{image}`\n\n"
        "The published image passed private-package verification. Compose configuration "
        "was validated without reading NAS secret files. Only the shared Kenny image "
        "scalar changed; application, migration and database settings are preserved.\n\n"
        "**Owner review required.** Take the production backup before approving and "
        "merging. Merging lets Doco-CD deploy; this workflow never merges or contacts the NAS.\n"
    )
    payload = {"title": f"deploy: Promote Kenny {version}", "body": body}
    if opened:
        pull = api(f"/pulls/{opened[0]['number']}", method="PATCH", payload=payload)
    else:
        pull = api("/pulls", method="POST", payload={**payload, "head": BRANCH, "base": base})
    print(f"Production promotion awaits review: {pull['html_url']}")
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write(f"\nProduction promotion PR (not merged): {pull['html_url']}\n")


def main():
    try:
        with tempfile.TemporaryDirectory(prefix="kenny-promotion-") as directory:
            promote(
                os.environ["VERSION"], os.environ["DIGEST"], os.environ["SOURCE_COMMIT"],
                os.environ["RELEASE_URL"], Path(directory),
            )
    except (PromotionError, KeyError, ValueError, OSError) as error:
        # Unexpected data may contain private infrastructure values. Keep diagnostics
        # to our own safe messages, and always make a failed promotion a failed job.
        print(f"::error::{error if isinstance(error, PromotionError) else 'Invalid promotion input or tool response.'}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
