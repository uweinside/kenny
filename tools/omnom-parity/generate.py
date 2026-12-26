#!/usr/bin/env python3
"""Generate parity fixtures for kenny's port of the OmNom rules.

Runs OmNom's own functions (from the worker embedded in intelligence.sh) on the synthetic
cases in tests/Kenny.Tests/Rules/Parity/cases.json with the synthetic context.json next to it,
and writes their results to expected.json. The C# tests must produce the same results.

Synthetic data only. No network, Docker, Django or private files are used.

Usage: python3 -I tools/omnom-parity/generate.py [path/to/omnom-intelligence]
"""
import contextlib
import datetime
import io
import json
import subprocess
import sys
import tempfile
import types
from pathlib import Path
from unittest import mock

KENNY = Path(__file__).resolve().parents[2]
PARITY = KENNY / "tests" / "Kenny.Tests" / "Rules" / "Parity"
OMNOM = Path(sys.argv[1] if len(sys.argv) > 1 else Path.home() / "git" / "omnom-intelligence")


def worker(root):
    """Load the worker the way OmNom's offline tests do, with stub Django modules."""
    launcher = (OMNOM / "intelligence.sh").read_text(encoding="utf-8")
    source = launcher.split("<<'PY'\n", 1)[1].split("\nPY\n", 1)[0].replace("/oi", str(root))
    modules = {name: types.ModuleType(name) for name in ("django", "django.db", "documents", "documents.models")}
    scope = {"__name__": "worker"}
    with mock.patch.dict(sys.modules, modules), contextlib.redirect_stdout(io.StringIO()):
        exec(compile(source, "worker", "exec"), scope)
    return scope


def omnom_version():
    try:
        return subprocess.run(["git", "-C", str(OMNOM), "rev-parse", "--short", "HEAD"],
                              capture_output=True, text=True, check=True).stdout.strip()
    except (OSError, subprocess.CalledProcessError):
        return "unknown"


def plain(value):
    """Tuples and sets as lists, so the results are JSON."""
    if isinstance(value, (list, tuple)):
        return [plain(v) for v in value]
    if isinstance(value, dict):
        return {k: plain(v) for k, v in value.items()}
    return value


def main():
    cases = json.loads((PARITY / "cases.json").read_text(encoding="utf-8"))
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "context.json").write_text((PARITY / "context.json").read_text(encoding="utf-8"), encoding="utf-8")
        w = worker(root)
        day = datetime.date.fromisoformat

        def review(case):
            r = case["reply"]
            out, checks, tags, notes = w["review"](r, case["text"])
            status = "Prüfen" if w["UNREAD"].search(r["titel"]) else w["priority_checked"](r, out, checks, [])
            return {"out": list(out.items()), "checks": checks, "tags": tags, "notes": notes, "status": status}

        def request(case):
            # Capture the request OmNom would send, without the network: the first pass, no previous title.
            sent = {}

            def chat(data, key, docid, timeout):
                sent.update(data)
                raise RuntimeError("captured")

            w["chat"] = chat
            with contextlib.suppress(RuntimeError):
                w["analyse"](case["text"], "no-key")
            system = sent["messages"][0]["content"]
            head, rules = system.split("Regeln und zulässige Werte:\n", 1)
            return {"head": head + "Regeln und zulässige Werte:\n", "rules": json.loads(rules),
                    "user": json.loads(sent["messages"][1]["content"]),
                    "settings": {k: sent[k] for k in ("model", "temperature", "response_format")}}

        run = {
            "context": lambda c: w["context"](c["text"]),
            "evidence": lambda c: w["evidence"](c["quote"], c["text"]),
            "date_matches": lambda c: w["date_matches"](day(c["date"]), c["quote"]),
            "period_matches": lambda c: w["period_matches"](day(c["date"]), c["quote"], c["end"]),
            "customer_label_nearby": lambda c: w["customer_label_nearby"](c["value"], c["text"]),
            "name_in_text": lambda c: w["name_in_text"](c["name"], c["text"]),
            "company": lambda c: w["company"](c["name"]),
            "match_partners": lambda c: w["match_partners"](c["names"], c["existing"]),
            "without_party": lambda c: w["without_party"](c["title"], c["names"]),
            "amount": lambda c: w["amount"](c["text"]),
            "field_value": lambda c: w["field_value"](c["kind"], c["value"]),
            "unread": lambda c: bool(w["UNREAD"].search(c["title"])),
            "review": review,
            "request": request,
        }
        results = {name: [{**case, "expected": plain(run[name](case))} for case in group]
                   for name, group in cases.items() if not name.startswith("_")}

    expected = {"_generated": {"omnom": omnom_version(), "by": "tools/omnom-parity/generate.py"}, **results}
    (PARITY / "expected.json").write_text(json.dumps(expected, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"expected.json: {sum(len(g) for g in results.values())} cases from OmNom {expected['_generated']['omnom']}")


if __name__ == "__main__":
    main()
