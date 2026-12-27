#!/usr/bin/env bash
# Pushes the image of this release: push-image.sh <built image> <image name in the registry>
set -euo pipefail
version="${GITHUB_REF_NAME#v}"
tags=("$version")
# A pre-release never becomes "latest".
case "$version" in *-*) ;; *) tags+=(latest) ;; esac

for tag in "${tags[@]}"; do
  docker tag "$1:$version" "$2:$tag"
  docker push "$2:$tag"
done
