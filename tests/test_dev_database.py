import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]


class DevDatabaseTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        folder = Path(self.temp.name)
        self.calls = folder / "docker-arguments"
        docker = folder / "docker"
        docker.write_text(
            '#!/bin/sh\nprintf "%s\\n" "$@" > "$DOCKER_CALLS"\n'
            'exit "${DOCKER_EXIT_CODE:-0}"\n'
        )
        docker.chmod(0o700)
        self.env = os.environ.copy()
        self.env.update(
            PATH=f"{folder}:{self.env['PATH']}",
            HOME=str(folder),
            DOCKER_CALLS=str(self.calls),
            DOCKER_EXIT_CODE="0",
        )
        self.env.pop("Kenny__Database__Host", None)
        self.env.pop("Kenny__Database__Port", None)

    def run_task(self, *args):
        return subprocess.run(
            ["bash", str(ROOT / "tools/dev-database.sh"), *args],
            env=self.env,
            capture_output=True,
            text=True,
            check=False,
        )

    def use_container(self):
        self.env.update(Kenny__Database__Host="postgres", Kenny__Database__Port="5432")

    def test_container_start_uses_existing_service_without_a_password_bind_mount(self):
        self.use_container()
        result = self.run_task("start")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls.read_text().splitlines(), [
            "compose", "-p", "kenny-devcontainer", "-f",
            str(ROOT / ".devcontainer/docker-compose.yml"),
            "up", "-d", "--wait", "--no-recreate", "postgres",
        ])

    def test_container_stop_preserves_the_dev_service_and_volumes(self):
        self.use_container()
        result = self.run_task("stop")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls.read_text().splitlines(), [
            "compose", "-p", "kenny-devcontainer", "-f",
            str(ROOT / ".devcontainer/docker-compose.yml"), "stop", "postgres",
        ])

    def test_workstation_start_retains_the_password_file_stack(self):
        password = Path(self.env["HOME"]) / ".config/kenny/postgres_password"
        password.parent.mkdir(parents=True)
        password.write_text("synthetic-test-password")
        result = self.run_task("start")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls.read_text().splitlines(), [
            "compose", "-f", str(ROOT / "deploy/dev/compose.yml"), "up", "-d", "--wait",
        ])

    def test_workstation_stop_does_not_require_a_password_file(self):
        result = self.run_task("stop")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls.read_text().splitlines(), [
            "compose", "-f", str(ROOT / "deploy/dev/compose.yml"), "down",
        ])

    def test_missing_or_empty_workstation_password_fails_before_docker(self):
        for empty_file in (False, True):
            with self.subTest(empty_file=empty_file):
                if empty_file:
                    password = Path(self.env["HOME"]) / ".config/kenny/postgres_password"
                    password.parent.mkdir(parents=True)
                    password.touch()
                result = self.run_task("start")
                self.assertEqual(result.returncode, 1)
                self.assertIn("Create ~/.config/kenny/postgres_password first", result.stderr)
                self.assertFalse(self.calls.exists())

    def test_docker_failure_is_propagated(self):
        self.use_container()
        self.env["DOCKER_EXIT_CODE"] = "17"
        self.assertEqual(self.run_task("start").returncode, 17)

    def test_invalid_arguments_fail_before_docker(self):
        for args in ((), ("reset",), ("start", "extra")):
            with self.subTest(args=args):
                result = self.run_task(*args)
                self.assertEqual(result.returncode, 2)
                self.assertIn("Usage:", result.stderr)
                self.assertFalse(self.calls.exists())
