#!/usr/bin/env bash
# Shared outputs for GitHub Releases, Velopack and Docker. A missing output must
# never implicitly enable a stable Docker alias on manual builds.
set -euo pipefail
tag=${1:?expected a web-v or desktop-v version tag}
case "$tag" in
  web-v*) version=${tag#web-v} ;;
  desktop-v*) version=${tag#desktop-v} ;;
  *) echo 'Expected a web-v or desktop-v tag' >&2; exit 1 ;;
esac

identifier='[a-zA-Z0-9-]+(\.[a-zA-Z0-9-]+)*'
if [[ ! $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-$identifier)?(\+$identifier)?$ ]]; then
    echo 'Expected a three-part version with optional prerelease and build identifiers' >&2
    exit 1
fi
pre=false
if [[ ${version%%+*} == *-* ]]; then pre=true; fi
printf 'version=%s\npre=%s\n' "$version" "$pre"
