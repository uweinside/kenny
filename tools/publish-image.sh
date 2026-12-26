#!/bin/bash
# Copies a tested image unchanged to a registry and prints its digest (.github/workflows/publish.yml).
# Needs skopeo, signed in to the registry. A released version never changes: publishing other content under it fails.
# Usage: tools/publish-image.sh <oci-archive> <repository> <version> <revision>
set -euo pipefail

archive=${1:?OCI archive missing}
repository=${2:?repository missing}
version=${3:?version missing}
revision=${4:?revision missing}

digest_of() { skopeo inspect --raw "$1" | sha256sum | sed 's/ .*//; s/^/sha256:/'; }

digest=$(digest_of "oci-archive:$archive")
errors=$(mktemp)
trap 'rm -f "$errors"' EXIT
if published=$(digest_of "docker://$repository:$version" 2>"$errors"); then
    [ "$published" = "$digest" ] || { echo "$version is already published as $published; release a new version" >&2; exit 1; }
# GHCR refuses access to a package that does not exist yet, instead of calling it unknown.
elif ! grep -qiE 'manifest unknown|name unknown|not found|denied|forbidden' "$errors"; then
    cat "$errors" >&2
    exit 1
fi

for tag in "sha-$revision" "$version"; do
    skopeo copy --preserve-digests "oci-archive:$archive" "docker://$repository:$tag" >&2
    [ "$(digest_of "docker://$repository:$tag")" = "$digest" ] || { echo "$tag does not have the tested digest" >&2; exit 1; }
done
echo "$digest"
