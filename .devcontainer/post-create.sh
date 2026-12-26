#!/usr/bin/env bash
set -euo pipefail

CURRENT_USER="$(id -un)"
CURRENT_GROUP="$(id -gn)"

mkdir -p "$HOME/.config/kenny"
if [[ ! -f "$HOME/.config/kenny/postgres_password" ]]; then
  umask 077
  printf '%s' 'kenny-dev-password' > "$HOME/.config/kenny/postgres_password"
fi
chmod 600 "$HOME/.config/kenny/postgres_password"

sudo install -d -o "$CURRENT_USER" -g "$CURRENT_GROUP" -m 700 \
  /workspaces/kenny/src/Kenny.Web/data/jobs \
  /workspaces/kenny/src/Kenny.Web/data/archive \
  /workspaces/kenny/src/Kenny.Web/data/transfer \
  /workspaces/kenny/src/Kenny.Web/data/keys

sudo mkdir -p "$HOME/.nuget/packages" "$HOME/.dotnet/tools"
sudo chown -R "$CURRENT_USER":"$CURRENT_GROUP" "$HOME/.nuget" "$HOME/.dotnet"

dotnet tool restore
dotnet restore kenny.slnx
