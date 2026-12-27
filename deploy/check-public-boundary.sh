#!/usr/bin/env bash
# A deployment guard: an upstream 404 alone is not evidence that the route
# was denied at ingress. Require the managed policy marker on every probe.
set -euo pipefail
service="$1"; url="$2"; shift 2
[[ "$service" =~ ^[a-z][a-z0-9-]*$ && "$url" =~ ^https://[a-z0-9.-]+$ && $# -gt 0 ]]
expected=''
for path in "$@"; do
  [[ "$path" =~ ^/[A-Za-z0-9/._~-]+$ ]]
  result="$(curl -q --proto '=https' --silent --show-error --max-time 8 \
      -H 'Cache-Control: no-cache' -D - -o /dev/null -w '\n%{http_code}\n' "$url$path")"
  marker="$(awk 'tolower($1) == "x-fullhouse-public-ingress:" {sub(/\r$/, "", $2); print $2}' <<< "$result")"
  if [[ "${result##*$'\n'}" != 404 || ! "$marker" =~ ^v1-$service-[a-f0-9]{64}$ ||
        ( -n "$expected" && "$marker" != "$expected" ) ]]; then
    echo "Public ingress boundary missing or inconsistent for $service ($path)." >&2
    exit 1
  fi
  expected="$marker"
done
