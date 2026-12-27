import ast
import importlib.util
import os
from pathlib import Path
import subprocess
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("ci_scope", ROOT / "tools/ci_scope.py")
ci_scope = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci_scope)


class ScopeTests(unittest.TestCase):
    def test_workflow_jobs_use_github_hosted_runners(self):
        workflows = sorted((ROOT / ".github/workflows").glob("*.yml"))
        self.assertTrue(workflows)
        for path in workflows:
            workflow = yaml.safe_load(path.read_text())
            for name, job in workflow["jobs"].items():
                with self.subTest(workflow=path.name, job=name):
                    if "uses" not in job:
                        self.assertEqual("ubuntu-24.04", job.get("runs-on"))

    def test_build_jobs_follow_caller_events_and_keep_only_release_artifacts(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/build.yml").read_text())
        jobs = workflow["jobs"]
        upload = next(step for step in jobs["image"]["steps"] if step.get("name") == "Keep the tested image for publishing")

        def evaluate(expression, values):
            for name in sorted(values, key=len, reverse=True):
                expression = expression.replace(name, repr(values[name]))
            expression = expression.replace("&&", " and ").replace("||", " or ")

            def visit(node):
                if isinstance(node, ast.Expression):
                    return visit(node.body)
                if isinstance(node, ast.Constant):
                    return node.value
                if isinstance(node, ast.BoolOp):
                    results = [visit(value) for value in node.values]
                    return all(results) if isinstance(node.op, ast.And) else any(results)
                if isinstance(node, ast.Compare) and len(node.ops) == 1 and isinstance(node.ops[0], ast.Eq):
                    return visit(node.left) == visit(node.comparators[0])
                raise ValueError(f"Unsupported workflow expression: {ast.dump(node)}")

            return visit(ast.parse(expression.strip(), mode="eval"))

        baseline = {
            "github.event_name": "pull_request",
            "github.ref": "refs/pull/1/merge",
            "github.event.pull_request.head.repo.full_name": "owner/kenny",
            "github.repository": "owner/kenny",
            "inputs.scope": "full",
            "needs.test.outputs.passed": "true",
        }
        cases = [
            ({}, (True, True, False)),
            ({"inputs.scope": "solution"}, (True, False, False)),
            ({"github.event.pull_request.head.repo.full_name": "fork/kenny"}, (False, False, False)),
            ({"github.event_name": "push", "github.ref": "refs/heads/main"}, (True, True, True)),
            ({"github.event_name": "push", "github.ref": "refs/heads/dev"}, (False, False, False)),
            ({"github.event_name": "workflow_dispatch", "github.ref": "refs/heads/dev"}, (True, True, False)),
            ({"needs.test.outputs.passed": "false"}, (True, False, False)),
        ]
        for overrides, expected in cases:
            with self.subTest(overrides=overrides):
                values = baseline | overrides
                self.assertEqual(expected, tuple(evaluate(expression, values) for expression in
                                                (jobs["test"]["if"], jobs["image"]["if"], upload["if"])))

    def test_release_build_can_read_the_private_repository(self):
        release = yaml.safe_load((ROOT / ".github/workflows/release.yml").read_text())
        self.assertEqual("read", release["jobs"]["build"]["permissions"]["contents"])

    def test_prose_is_not_embedded_help_or_a_fixture(self):
        docs = ["docs/design.md", "README.md", ".github/agents/issue-scribe.agent.md"]
        self.assertEqual("docs", ci_scope.classify(docs))
        self.assertEqual("help", ci_scope.classify(docs + ["src/Kenny.Core/Help/Content/en/inbox.md"]))
        self.assertEqual("full", ci_scope.classify(docs + ["docs/context.example.json"]))

    def test_presentation_scopes_combine_but_access_broadens(self):
        display = ["src/Kenny.Web/DateDisplay.cs", "tests/Kenny.Tests/Web/AboutTests.cs"]
        self.assertEqual("display", ci_scope.classify(display))
        self.assertEqual("ui-copy", ci_scope.classify(display + ["src/Kenny.Web/Resources/Messages.resx"]))
        self.assertEqual("solution", ci_scope.classify(display + ["src/Kenny.Core/Access/AccountService.cs"]))

    def test_unknown_and_delivery_inputs_are_never_fast(self):
        self.assertEqual("full", ci_scope.classify([]))
        for path in ["Dockerfile", "Directory.Packages.props", ".github/workflows/build.yml",
                     "src/Kenny.Core/Data/Migrations/new.cs", "new-component/README.md",
                     "src/Kenny.Web/Program.cs", "tools/new\nREADME.md"]:
            with self.subTest(path=path):
                self.assertEqual("full", ci_scope.classify(["README.md", path]))

    def test_gate_distinguishes_intentional_skips_from_missing_evidence(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())
        gate, = workflow["jobs"]["gate"]["steps"]
        baseline = dict(BASE="dev", SCOPE="docs", CHANGES="success", BUILD="skipped",
                        TESTS_PASSED="", IMAGE_PASSED="")
        for overrides, expected in [
            ({}, True),
            ({"CHANGES": "skipped"}, False),  # fork
            ({"CHANGES": "cancelled"}, False),
            ({"SCOPE": ""}, False),
            ({"SCOPE": "help"}, False),
            ({"SCOPE": "solution", "BUILD": "success"}, False),
            ({"SCOPE": "ui-copy", "BUILD": "success", "TESTS_PASSED": "true"}, True),
            ({"BASE": "main"}, False),
            ({"BASE": "main", "SCOPE": "full", "BUILD": "skipped"}, True),
            ({"BASE": "main", "SCOPE": "full", "BUILD": "success", "TESTS_PASSED": "true", "IMAGE_PASSED": "true"}, False),
            ({"BASE": "main", "SCOPE": "solution", "BUILD": "skipped"}, False),
        ]:
            with self.subTest(overrides=overrides):
                result = subprocess.run(["bash", "-eu", "-c", gate["run"]], env=os.environ | baseline | overrides,
                                        capture_output=True, text=True, check=False)
                self.assertEqual(expected, result.returncode == 0, result.stdout + result.stderr)
