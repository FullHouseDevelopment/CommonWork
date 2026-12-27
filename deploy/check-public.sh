#!/usr/bin/env bash
set -euo pipefail
repo="$1"; tag="$2"; sha="$3"; shift 3
profile="$("$@" profile "$repo")"
url="$(jq -er .publicUrl <<< "$profile")"
path="$(jq -er .healthPath <<< "$profile")"
if [[ "$repo" == FullHouse.Billing ]]; then
  bash "$(dirname "${BASH_SOURCE[0]}")/check-public-boundary.sh" billing "$url" \
    /v1/privacy/capabilities /v1/privacy/operations /fullhouse-unlisted-probe
fi
curl -q --proto '=https' --fail --silent --show-error --max-time 5 "$url$path" |
  "$@" health "$repo" "$tag" "$sha"

