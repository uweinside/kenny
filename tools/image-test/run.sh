#!/bin/bash
# Tests the production image in Docker Engine 24.0.2 with Compose 5.8.1, as Doco-CD deploys on the NAS (docs/deployment.md, "Testing the image").
# The engine pulls the image from a local registry, so the exact manifest that is published later is what gets tested.
# Needs Docker, skopeo and Python 3. Uses synthetic data only and leaves nothing behind.
# Usage: tools/image-test/run.sh <oci-archive> <version> <revision> <source-url>
set -euo pipefail

archive=${1:?OCI archive missing}
version=${2:?version missing}
revision=${3:?revision missing}
source=${4:?source URL missing}
root=$(cd "$(dirname "$0")/../.." && pwd)
run=${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}
name=kenny-image-test-$run-$$
label=${KENNY_IMAGE_TEST_LABEL:-$name}
engine=docker:24.0.2-dind@sha256:1d148deae16a6bb4c89224c636e1fd1799a4d5925f545861ce0d7bea3a527b5d
# Not the Compose 2.19.1 in the engine's image: it sometimes loses the second network of a container, and with it the port.
compose=docker/compose-bin:v5.8.1@sha256:37ba7d58d1177e10aa5a1bd0053aab6b8c4e09f20f24f5f27b5684bd430164cb
registry=registry:3@sha256:5632e29d4a6e320ed59c1a137df0eb5180f5902d27f737f7ff0e337b5c4efa04
manifest=

cleanup() {
    [ -z "$manifest" ] || rm -f -- "$manifest"
    docker rm -fv "$name-compose" "$name-registry" "$name" >/dev/null 2>&1 || true
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

manifest=$(mktemp)
skopeo inspect --raw "oci-archive:$archive" > "$manifest"
digest=sha256:$(sha256sum "$manifest" | cut -d' ' -f1)
# One image, not an index: nothing for an old engine to choose from. Engine 24 reads gzip layers in OCI and Docker manifests.
summary=$(
    python3 - "$manifest" <<'PY'
import json
import re
import sys

with open(sys.argv[1], encoding="utf-8") as stream:
    manifest = json.load(stream)
layers = manifest.get("layers")
if not layers or any(not re.search(r"tar([.+]gzip)?$", layer.get("mediaType", "")) for layer in layers):
    raise SystemExit("not a single-platform manifest with gzip layers")
size = sum(layer.get("size", 0) for layer in layers) // 1048576
print(f'{manifest.get("mediaType", "unknown")}, {len(layers)} layers, {size} MiB')
PY
) || { echo "FAIL: not a single-platform manifest with gzip layers"; exit 1; }
echo "Manifest $digest, $summary"
rm "$manifest"

docker run -d --privileged --name "$name" --label "kenny.image-test=$label" \
    -p 127.0.0.1::5000 -v "$root:/kenny:ro" "$engine" >/dev/null
# In the engine's network, so that the engine reaches it on localhost and accepts it without TLS.
docker run -d --name "$name-registry" --label "kenny.image-test=$label" \
    --network "container:$name" "$registry" >/dev/null
port=$(docker port "$name" 5000/tcp | head -n1 | sed 's/.*://')
for _ in $(seq 60); do
    if docker exec "$name" docker info >/dev/null 2>&1 && curl -fs "http://127.0.0.1:$port/v2/" >/dev/null; then ready=1; break; fi
    sleep 1
done
[ -n "${ready:-}" ] || { echo "FAIL: Docker Engine 24.0.2 or the registry did not start"; docker logs --tail 20 "$name"; exit 1; }

docker create --name "$name-compose" --label "kenny.image-test=$label" "$compose" none >/dev/null
docker cp -q "$name-compose:/docker-compose" - | docker cp -q - "$name:/usr/local/libexec/docker/cli-plugins/"
skopeo copy -q --preserve-digests --dest-tls-verify=false "oci-archive:$archive" "docker://127.0.0.1:$port/kenny:test"
echo "Docker Engine $(docker exec "$name" docker version --format '{{.Server.Version}}, API {{.Server.APIVersion}}'), Compose $(docker exec "$name" docker compose version --short)"
docker exec "$name" docker pull -q "localhost:5000/kenny@$digest"
docker exec "$name" sh /kenny/tools/image-test/checks.sh "localhost:5000/kenny@$digest" "$version" "$revision" "$source"
echo "OK: $digest works on Docker Engine 24.0.2"
