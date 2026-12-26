#!/bin/bash
# Lints the GitHub Actions workflows (and the shell in their steps) with a pinned actionlint, in a container without network access.
# Usage: tools/check-workflows.sh
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
exec docker run --rm --network none --read-only --cap-drop ALL \
    -v "$root:/repo:ro" -w /repo \
    rhysd/actionlint:1.7.12@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667 -color
