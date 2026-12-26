#!/bin/sh
set -eu

root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
compose=$root/deploy/dev/compose.yml
image=$(awk '$1 == "image:" && $2 ~ /^pgvector\/pgvector:/ { print $2; exit }' "$compose")
if [ -z "$image" ]; then
    echo "Could not find the pinned pgvector image in $compose." >&2
    exit 1
fi
command -v docker >/dev/null 2>&1 || { echo "Docker is required." >&2; exit 1; }
command -v dotnet >/dev/null 2>&1 || { echo ".NET 10 is required." >&2; exit 1; }

work=$(mktemp -d "${TMPDIR:-/tmp}/kenny-recovery-rehearsal.XXXXXX")
source_name=
restore_name=
cleanup() {
    if [ -n "$source_name" ]; then
        docker rm -f "$source_name" >/dev/null 2>&1 || true
    fi
    if [ -n "$restore_name" ]; then
        docker rm -f "$restore_name" >/dev/null 2>&1 || true
    fi
    rm -rf "$work"
}
trap cleanup EXIT HUP INT TERM

wait_for_postgres() {
    name=$1
    attempts=0
    until docker exec "$name" pg_isready -U kenny -d kenny >/dev/null 2>&1; do
        attempts=$((attempts + 1))
        if [ "$attempts" -ge 60 ]; then
            echo "PostgreSQL container $name did not become ready." >&2
            exit 1
        fi
        sleep 1
    done
}

start_postgres() {
    name=$1
    docker run --rm -d \
        --name "$name" \
        -e POSTGRES_DB=kenny \
        -e POSTGRES_USER=kenny \
        -e POSTGRES_HOST_AUTH_METHOD=trust \
        -p 127.0.0.1::5432 \
        "$image" >/dev/null
    wait_for_postgres "$name"
}

connection_for() {
    port=$(docker port "$1" 5432/tcp | sed 's/.*://')
    printf 'Host=127.0.0.1;Port=%s;Database=kenny;Username=kenny;Application Name=kenny-recovery-rehearsal' "$port"
}

run_tool() {
    KENNY_RECOVERY_CONNECTION=$1 dotnet run \
        --project "$root/tools/Kenny.RecoveryRehearsal" \
        --no-build \
        -- "$2" "$3"
}

source_name=kenny-recovery-source-$$
restore_name=kenny-recovery-restore-$$

dotnet build "$root/tools/Kenny.RecoveryRehearsal" --nologo

start_postgres "$source_name"
source_connection=$(connection_for "$source_name")
run_tool "$source_connection" seed "$work/source"

docker exec "$source_name" pg_dump -U kenny -d kenny -Fc > "$work/database.dump"
tar -C "$work/source" -cf "$work/files.tar" jobs archive recovery-manifest.json
docker rm -f "$source_name" >/dev/null
source_name=

start_postgres "$restore_name"
restore_connection=$(connection_for "$restore_name")
docker exec -i "$restore_name" pg_restore --no-owner --no-acl -U kenny -d kenny \
    < "$work/database.dump"
mkdir -m 700 "$work/restored"
tar -C "$work/restored" -xf "$work/files.tar"
run_tool "$restore_connection" verify "$work/restored"

echo "Local clean-environment recovery rehearsal passed."
