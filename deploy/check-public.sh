#!/usr/bin/env bash
set -euo pipefail
repo="$1"; shift
profile="$("$@" profile "$repo")"
url="$(jq -er .publicUrl <<< "$profile")"
path="$(jq -er .healthPath <<< "$profile")"
curl -q --proto '=https' --fail --silent --show-error --max-time 30 "$url$path" |
  "$@" health "$repo"
