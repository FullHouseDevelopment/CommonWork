#!/usr/bin/env bash
set -euo pipefail
profile="$1"
url="$(jq -er .publicUrl "$profile")"
path="$(jq -er .healthPath "$profile")"
case "$(jq -er .healthKind "$profile")" in
  oidc) curl -q --proto '=https' --fail --silent --show-error --max-time 30 "$url$path" |
    jq -e --arg url "$url" '.issuer == ($url + "/realms/fullhouse") and (.jwks_uri | startswith($url + "/"))' >/dev/null ;;
  status) curl -q --proto '=https' --fail --silent --show-error --max-time 30 "$url$path" |
    jq -e '.status == "ok"' >/dev/null ;;
  *) exit 1 ;;
esac
