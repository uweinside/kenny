#!/usr/bin/env bash
set -euo pipefail

root="$(cd -- "$(dirname -- "$0")/.." && pwd)"
action="${1:-}"
if [[ $# -ne 1 || ( "$action" != start && "$action" != stop ) ]]; then
  echo "Usage: bash tools/dev-database.sh start|stop" >&2
  exit 2
fi

if [[ "${Kenny__Database__Host:-}" == postgres && "${Kenny__Database__Port:-}" == 5432 ]]; then
  compose=(docker compose -p kenny-devcontainer -f "$root/.devcontainer/docker-compose.yml")
  if [[ "$action" == start ]]; then
    exec "${compose[@]}" up -d --wait --no-recreate postgres
  fi
  exec "${compose[@]}" stop postgres
fi

compose=(docker compose -f "$root/deploy/dev/compose.yml")
if [[ "$action" == start ]]; then
  if [[ ! -s "$HOME/.config/kenny/postgres_password" ]]; then
    echo "Create ~/.config/kenny/postgres_password first; see docs/development.md (Database)." >&2
    exit 1
  fi
  exec "${compose[@]}" up -d --wait
fi
exec "${compose[@]}" down
