import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import yaml


ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("promotion", ROOT / "tools/promote-release.py")
promotion = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(promotion)
OLD_DIGEST = "sha256:" + "1" * 64
DIGEST = "sha256:" + "2" * 64
NEW_DIGEST = "sha256:" + "3" * 64
REVISION = "a" * 40
COMPOSE = f"""# Synthetic infrastructure; comments and anchors must survive.
x-logging: &logging
  driver: json-file
x-kenny: &kenny
  image: '{promotion.IMAGE}@{OLD_DIGEST}' # shared by the app and migrator
  environment:
    Kenny__Database__MigrateOnStartup: "false"
    SyntheticSetting: keep-this-value
  logging: *logging
  secrets: [postgres_password]
services:
  kenny:
    <<: *kenny
    ports: ["127.0.0.1:8020:8080"]
  migrate:
    <<: *kenny
    command: ["database", "migrate"]
  postgres:
    image: pgvector/pgvector:1.0.0-pg19-trixie@sha256:{'4' * 64}
    environment:
      POSTGRES_PASSWORD_FILE: /run/secrets/postgres_password
    secrets: [postgres_password]
secrets:
  postgres_password:
    file: /nonexistent-synthetic-nas/secrets/postgres_password
"""


class ImageEditingTests(unittest.TestCase):
    def test_only_the_shared_scalar_changes_including_crlf_quotes_and_comments(self):
        image = f"{promotion.IMAGE}:0.2.0@{DIGEST}"
        for ending in ("\n", "\r\n"):
            for quote in ("'", '"', ""):
                with self.subTest(ending=repr(ending), quote=quote):
                    original = COMPOSE.replace(
                        f"'{promotion.IMAGE}@{OLD_DIGEST}'",
                        f"{quote}{promotion.IMAGE}@{OLD_DIGEST}{quote}",
                    ).replace("\n", ending)
                    result = promotion.replace_image(original, image)
                    self.assertEqual(result, original.replace(
                        f"{promotion.IMAGE}@{OLD_DIGEST}", image
                    ))
                    parsed = yaml.safe_load(result)
                    self.assertEqual(parsed["services"]["kenny"]["image"], image)
                    self.assertEqual(parsed["services"]["migrate"]["image"], image)
                    self.assertEqual(parsed["services"]["postgres"], yaml.safe_load(original)["services"]["postgres"])

    def test_ambiguous_unpinned_or_unshared_images_fail_closed(self):
        invalid = [
            COMPOSE.replace(f"@{OLD_DIGEST}", ":latest"),
            COMPOSE.replace("    <<: *kenny", f"    image: {promotion.IMAGE}@{OLD_DIGEST}", 1),
            COMPOSE.replace("  image:", "  image: broken\n  image:", 1),
            COMPOSE.replace("    <<: *kenny", "    image: unrelated", 1),
            COMPOSE + "\nbroken: [",
        ]
        for text in invalid:
            with self.subTest(text=invalid.index(text)):
                with self.assertRaises(promotion.PromotionError):
                    promotion.replace_image(text, f"{promotion.IMAGE}:0.2.0@{DIGEST}")

    def test_version_order_is_numeric_and_rejects_nonstable_versions(self):
        self.assertGreater(promotion.version_key("0.10.0"), promotion.version_key("0.9.9"))
        for version in ("0.2.0-rc.1", "v0.2.0", "00.2.0", "0.2", "0.2.0+build"):
            with self.subTest(version=version), self.assertRaises(promotion.PromotionError):
                promotion.version_key(version)

    def test_digest_only_deployment_reads_immutable_version_metadata(self):
        with patch.object(promotion, "command", return_value=json.dumps({
            "config": {"Labels": {"org.opencontainers.image.version": "0.1.0"}}
        })) as run:
            self.assertEqual(
                promotion.deployed_version(f"{promotion.IMAGE}@{OLD_DIGEST}"),
                ("0.1.0", OLD_DIGEST),
            )
            self.assertEqual(run.call_args.args[0][-1], f"docker://{promotion.IMAGE}@{OLD_DIGEST}")

    def test_version_tag_is_never_used_for_the_registry_lookup(self):
        with patch.object(promotion, "command", return_value=json.dumps({
            "config": {"Labels": {"org.opencontainers.image.version": "0.2.0"}}
        })) as run:
            promotion.deployed_version(f"{promotion.IMAGE}:0.2.0@{DIGEST}")
            self.assertEqual(run.call_args.args[0][-1], f"docker://{promotion.IMAGE}@{DIGEST}")

    def test_metadata_must_match_the_pin_and_have_a_stable_version(self):
        for labels in ({}, {"org.opencontainers.image.version": "0.3.0"},
                       {"org.opencontainers.image.version": "0.2.0-rc.1"}):
            with patch.object(promotion, "command", return_value=json.dumps({"config": {"Labels": labels}})):
                with self.assertRaises(promotion.PromotionError):
                    promotion.deployed_version(f"{promotion.IMAGE}:0.2.0@{DIGEST}")

    def test_invalid_release_inputs_fail_before_accessing_infrastructure(self):
        inputs = ("0.2.0", DIGEST, REVISION,
                  "https://github.com/red-dot-camel/kenny/releases/tag/v0.2.0")
        for index, value in ((0, "0.2.0-rc.1"), (1, "sha256:invalid"),
                             (2, "not-a-commit"), (3, "https://example.invalid/release")):
            invalid = list(inputs)
            invalid[index] = value
            with patch.object(promotion, "api") as api:
                with self.assertRaises(promotion.PromotionError):
                    promotion.promote(*invalid, Path("/unused"))
                api.assert_not_called()

    @unittest.skipUnless(shutil.which("docker"), "Docker Compose CLI is unavailable")
    def test_result_is_valid_compose_without_access_to_nas_secrets(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            (folder / "kenny").mkdir()
            (folder / promotion.COMPOSE).write_text(promotion.replace_image(
                COMPOSE, f"{promotion.IMAGE}:0.2.0@{DIGEST}"
            ))
            promotion.validate_compose(folder)


class PrivatePackageTests(unittest.TestCase):
    def test_only_explicit_anonymous_access_refusal_allows_promotion(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/publish.yml").read_text())
        verify = next(step["run"] for step in workflow["jobs"]["publish"]["steps"]
                      if step.get("name") == "Require a private package")
        for status in ("401", "403", "200", "429", "500", "000"):
            with self.subTest(status=status):
                result = subprocess.run(
                    ["bash", "-e", "-c", 'curl() { printf "%s" "$STATUS"; }\n' + verify],
                    env={**os.environ, "STATUS": status, "IMAGE": promotion.IMAGE},
                    text=True, capture_output=True, check=False,
                )
                self.assertEqual(result.returncode == 0, status in ("401", "403"))


class PromotionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.remote = self.root / "infrastructure.git"
        self.seed = self.root / "seed"
        self.real_command = promotion.command
        self.pulls = []
        self.pushes = 0
        self.fail_create = False
        self.race_branch = False
        self.race_base = False
        env = patch.dict(os.environ, {
            "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_SYSTEM": "/dev/null",
            "GIT_AUTHOR_NAME": "Synthetic test", "GIT_AUTHOR_EMAIL": "test@example.invalid",
            "GIT_COMMITTER_NAME": "Synthetic test", "GIT_COMMITTER_EMAIL": "test@example.invalid",
        })
        env.start()
        self.addCleanup(env.stop)
        self.git("init", "--bare", "--quiet", str(self.remote))
        self.git("init", "--quiet", "-b", "main", str(self.seed))
        self.git("-C", str(self.seed), "remote", "add", "origin", str(self.remote))
        (self.seed / "kenny").mkdir()
        (self.seed / promotion.COMPOSE).write_text(COMPOSE)
        (self.seed / "unrelated.yml").write_text("synthetic: unchanged\n")
        self.base_commit()
        for target, replacement in (
            ("command", self.command), ("api", self.api),
            ("deployed_version", self.version),
            ("validate_compose", lambda folder: None),
        ):
            mock = patch.object(promotion, target, side_effect=replacement)
            mock.start()
            self.addCleanup(mock.stop)

    def git(self, *args):
        return self.real_command(["git", *args]).strip()

    def base_commit(self):
        self.git("-C", str(self.seed), "add", ".")
        self.git("-C", str(self.seed), "commit", "--quiet", "-m", "Synthetic configuration")
        self.git("-C", str(self.seed), "push", "--quiet", "origin", "main")

    def ref(self, name=promotion.BRANCH):
        return self.git("--git-dir", str(self.remote), "rev-parse", f"refs/heads/{name}")

    def read(self, ref=promotion.BRANCH, file=promotion.COMPOSE):
        return self.git("--git-dir", str(self.remote), "show", f"refs/heads/{ref}:{file}")

    def command(self, args, *, cwd=None, data=None):
        args = list(args)
        if args[0] != "git":
            self.fail(f"Unexpected external tool: {args[0]}")
        if "remote" in args and "add" in args:
            args[-1] = str(self.remote)
        if "push" in args:
            self.pushes += 1
            if self.race_branch:
                self.git("--git-dir", str(self.remote), "update-ref",
                         f"refs/heads/{promotion.BRANCH}", self.ref("main"))
        if "ls-remote" in args and args[-1] == "refs/heads/main" and self.race_base:
            (self.seed / "unrelated.yml").write_text("synthetic: owner-updated\n")
            self.base_commit()
            self.race_base = False
        return self.real_command(args, cwd=cwd, data=data)

    def api(self, endpoint, *, method="GET", payload=None):
        if endpoint == "":
            return {"default_branch": "main"}
        if method == "GET" and endpoint.startswith("/pulls?"):
            return self.pulls
        if method == "POST":
            if self.fail_create:
                raise promotion.PromotionError("Synthetic API failure.")
            pull = {
                **payload, "number": len(self.pulls) + 1, "state": "open", "merged_at": None,
                "html_url": "https://github.com/synthetic/infrastructure/pull/1",
            }
            self.pulls.append(pull)
            return pull
        if method == "PATCH":
            self.pulls[0].update(payload)
            return self.pulls[0]
        self.fail(f"Unexpected API operation: {method} {endpoint}")

    def version(self, image):
        match = promotion.IMAGE_PATTERN.fullmatch(image)
        return match["version"] or "0.1.0", match["digest"]

    def promote(self, version="0.2.0", digest=DIGEST):
        folder = self.root / f"attempt-{len(list(self.root.glob('attempt-*')))}"
        folder.mkdir()
        with contextlib.redirect_stdout(io.StringIO()):
            promotion.promote(version, digest, REVISION,
                              f"https://github.com/red-dot-camel/kenny/releases/tag/v{version}", folder)

    def test_retry_reuses_branch_and_pr_without_touching_deployment_branch(self):
        base = self.ref("main")
        self.promote()
        head = self.ref()
        self.promote()
        self.assertEqual(self.ref(), head)
        self.assertEqual(self.pushes, 1)
        self.assertEqual(self.ref("main"), base)
        self.assertEqual(len(self.pulls), 1)
        self.assertEqual(self.read() + "\n", COMPOSE.replace(
            f"{promotion.IMAGE}@{OLD_DIGEST}", f"{promotion.IMAGE}:0.2.0@{DIGEST}"
        ))
        self.assertEqual(self.git("--git-dir", str(self.remote), "diff", "--name-only", base, head),
                         promotion.COMPOSE)
        for value in ("0.2.0", REVISION, DIGEST, "/releases/tag/v0.2.0"):
            self.assertIn(value, self.pulls[0]["body"])

    def test_retry_recovers_after_push_succeeded_but_pr_creation_failed(self):
        self.fail_create = True
        with self.assertRaises(promotion.PromotionError):
            self.promote()
        head = self.ref()
        self.fail_create = False
        self.promote()
        self.assertEqual(self.ref(), head)
        self.assertEqual(self.pushes, 1)
        self.assertEqual(len(self.pulls), 1)

    def test_new_release_updates_one_pr_and_older_retry_cannot_replace_it(self):
        self.promote()
        self.promote("0.10.0", NEW_DIGEST)
        head = self.ref()
        self.promote("0.9.0", DIGEST)
        self.assertEqual(self.ref(), head)
        self.assertEqual(self.pushes, 2)
        self.assertEqual(len(self.pulls), 1)
        self.assertIn("0.10.0", self.pulls[0]["title"])

    def test_newer_production_and_already_promoted_releases_do_not_open_a_pr(self):
        file = self.seed / promotion.COMPOSE
        file.write_text(COMPOSE.replace(
            f"{promotion.IMAGE}@{OLD_DIGEST}", f"{promotion.IMAGE}:0.3.0@{NEW_DIGEST}"
        ))
        self.base_commit()
        self.promote()
        self.promote("0.3.0", NEW_DIGEST)
        self.assertEqual(self.pushes, 0)
        self.assertEqual(self.pulls, [])

    def test_a_version_with_different_content_is_refused_on_branch_or_base(self):
        with self.assertRaises(promotion.PromotionError):
            self.promote("0.1.0", DIGEST)
        self.promote()
        with self.assertRaises(promotion.PromotionError):
            self.promote("0.2.0", NEW_DIGEST)
        self.assertEqual(self.pushes, 1)

    def test_retry_uses_latest_base_configuration_without_overwriting_settings(self):
        self.promote()
        file = self.seed / promotion.COMPOSE
        file.write_text(COMPOSE.replace("keep-this-value", "new-synthetic-setting"))
        (self.seed / "unrelated.yml").write_text("synthetic: owner-updated\n")
        self.base_commit()
        self.promote()
        self.assertIn("new-synthetic-setting", self.read())
        self.assertEqual(self.read(file="unrelated.yml"), "synthetic: owner-updated")
        self.assertEqual(self.git("--git-dir", str(self.remote), "diff", "--name-only",
                                  self.ref("main"), self.ref()), promotion.COMPOSE)

    def test_closed_rejected_pr_is_not_reopened_on_retry(self):
        self.promote()
        self.pulls[0]["state"] = "closed"
        self.promote()
        self.assertEqual(self.pulls[0]["state"], "closed")
        self.assertEqual(self.pushes, 1)

    def test_invalid_compose_prevents_branch_or_pr_changes(self):
        with patch.object(promotion, "validate_compose", side_effect=promotion.PromotionError("Invalid Compose.")):
            with self.assertRaises(promotion.PromotionError):
                self.promote()
        self.assertEqual(self.pushes, 0)
        self.assertEqual(self.pulls, [])

    def test_changed_branch_fails_the_lease_and_changed_base_fails_before_push(self):
        self.promote()
        self.race_branch = True
        with self.assertRaises(promotion.PromotionError):
            self.promote("0.3.0", NEW_DIGEST)
        self.assertEqual(self.ref(), self.ref("main"))
        self.race_branch = False
        self.race_base = True
        with self.assertRaises(promotion.PromotionError):
            self.promote("0.3.0", NEW_DIGEST)
        self.assertEqual(self.pushes, 2)


if __name__ == "__main__":
    unittest.main()
