#!/bin/sh
# The checks of run.sh, inside its Docker Engine 24.0.2: metadata, contents, OCR tools and a start with the production
# Compose project. Prints file names of the image at most, never contents.
set -eu
image=$1 version=$2 revision=$3
repo=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)

fail() { echo "FAIL: $1"; exit 1; }
field() { docker image inspect --format "$1" "$image"; }
expect() { [ "$2" = "$3" ] || fail "$1 is '$2', expected '$3'"; }

expect platform "$(field '{{.Os}}/{{.Architecture}}')" linux/amd64
expect user "$(field '{{.Config.User}}')" 1654
expect version "$(field '{{index .Config.Labels "org.opencontainers.image.version"}}')" "$version"
expect revision "$(field '{{index .Config.Labels "org.opencontainers.image.revision"}}')" "$revision"
expect source "$(field '{{index .Config.Labels "org.opencontainers.image.source"}}')" https://github.com/red-dot-camel/kenny
container=$(docker create "$image")
docker cp "$container:/app/Kenny.Web.dll" "$work/Kenny.Web.dll"
docker rm "$container" >/dev/null
grep -aqF 'SourceRevision' "$work/Kenny.Web.dll" || fail "web assembly has no source revision metadata"
grep -aqF 'BuildDateUtc' "$work/Kenny.Web.dll" || fail "web assembly has no build date metadata"
grep -aqF "$revision" "$work/Kenny.Web.dll" || fail "web assembly does not contain the source revision"
if field '{{range .Config.Env}}{{println .}}{{end}}' | cut -d= -f1 | grep -iE 'token|password|secret|api_?key|keyfile'; then
    fail "the image sets a credential variable"
fi
echo "OK: metadata"

# Every layer, not the final file system: a file deleted by a later layer can still be read from the image.
mkdir "$work/image"
docker save "$image" | tar -x -C "$work/image"
sed 's/.*"Layers":\[\([^]]*\)\].*/\1/' "$work/image/manifest.json" | tr -d '"' | tr ',' '\n' > "$work/layers"
while read -r layer; do tar -tf "$work/image/$layer"; done < "$work/layers" | sed 's|^\./||' > "$work/files"
grep -qx 'app/Kenny.Web.dll' "$work/files" || fail "cannot read the layers"

# /app is an allowlist: a new kind of file has to be added here on purpose. /data holds only the empty job folder.
{
    grep '^app/.' "$work/files" | grep -vE '^app/((wwwroot|de)/.*|[^/]+\.(dll|so|pdb|xml)|Kenny\.Web\.(deps|runtimeconfig|staticwebassets\.endpoints)\.json|appsettings\.json|kenny|healthcheck\.sh|smoke-test\.sh)$'
    grep '^data/.' "$work/files" | grep -vx 'data/jobs/'
    grep -E '^(config|src|run/secrets)/' "$work/files"
    grep -E '(^|/)(appsettings\.(Local|Development)\.json|context\.json|\.env[^/]*|[^/]+\.token|paperless_token|mistral_key|postgres_password)$' "$work/files"
    grep -iE '^app/.*\.(pdf|tiff?|jpe?g|db|dump|key|pem|pfx)$' "$work/files"
} > "$work/unexpected" || true
[ ! -s "$work/unexpected" ] || { sort -u "$work/unexpected" | head -n 20; fail "unexpected files in the image"; }
# CI plants files with this marker where private data lies on a workstation (.github/workflows/build.yml).
if grep -rqF KENNY-PRIVATE-CANARY "$work/image"; then fail "private files from the checkout reached the image"; fi
echo "OK: no private files in $(wc -l < "$work/layers") layers"

docker run --rm --entrypoint /app/smoke-test.sh "$image"

# The production Compose project with synthetic data. No scanner and no AI: port 9 refuses, and an empty key turns Mistral off.
export KENNY_IMAGE="$image" KENNY_DIR="$work/kenny" KENNY_SCANNER_URL=http://127.0.0.1:9
mkdir -p "$KENNY_DIR/data" "$KENNY_DIR/context" "$KENNY_DIR/postgres" "$KENNY_DIR/secrets"
openssl rand -hex 32 | tr -d '\n' > "$KENNY_DIR/secrets/postgres_password"
: > "$KENNY_DIR/secrets/mistral_key"
cp "$repo/examples/context.example.json" "$KENNY_DIR/context/context.json"
chown -R 1654:1654 "$KENNY_DIR/data" "$KENNY_DIR/context" "$KENNY_DIR/secrets"
chmod 700 "$KENNY_DIR/data" "$KENNY_DIR/context" "$KENNY_DIR/secrets"
chmod 400 "$KENNY_DIR"/secrets/*

compose() { docker compose -f "$repo/deploy/docker-compose.yml" "$@"; }
compose up -d --quiet-pull || { compose logs --tail 50; fail "the Compose project did not start"; }
for _ in $(seq 60); do
    health=$(docker inspect --format '{{.State.Health.Status}}' kenny)
    [ "$health" = starting ] || break
    sleep 2
done
[ "$health" = healthy ] || { compose logs --tail 50; fail "kenny is $health"; }
compose run --rm migrate database status >/dev/null || fail "migrations are not current"
for path in / /_framework/blazor.web.js; do
    wget -q -O /dev/null "http://127.0.0.1:8020$path" || fail "GET $path"
done
compose stop kenny
expect "exit code after docker stop" "$(docker inspect --format '{{.State.ExitCode}}' kenny)" 0
echo "OK: migrated, healthy, serves pages and stops cleanly"
