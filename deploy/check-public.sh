#!/usr/bin/env bash
set -euo pipefail
repo="$1"; tag="$2"; sha="$3"; shift 3
profile="$("$@" profile "$repo")"
url="$(jq -er .publicUrl <<< "$profile")"
path="$(jq -er .healthPath <<< "$profile")"
curl -q --proto '=https' --fail --silent --show-error --max-time 5 "$url$path" |
  "$@" health "$repo" "$tag" "$sha"
