#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
check() {
    local output
    output=$(bash scripts/publish/release-version.sh "$1-v$2")
    [[ $output == "$(printf 'version=%s\npre=%s' "$2" "$3")" ]] || {
        echo "Unexpected release classification for $1-v$2" >&2
        exit 1
    }
}
for product in web desktop; do
    check "$product" 0.3.0-preview.1 true
    check "$product" 0.3.0-rc.2 true
    check "$product" 0.3.0-alpha.1+build.7 true
    check "$product" 0.3.0-nightly.5 true
    check "$product" 0.3.0 false
    check "$product" 1.4.0+build-42 false
done
for invalid in v1.2.3 web-v0.3.0- desktop-v0.3.0-preview..1 web-vlatest; do
    if bash scripts/publish/release-version.sh "$invalid" >/dev/null 2>&1; then
        echo "Unexpectedly accepted $invalid" >&2
        exit 1
    fi
done
