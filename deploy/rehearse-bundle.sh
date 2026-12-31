#!/usr/bin/env bash
# Real receiver rehearsal on a clean disposable GitHub-hosted runner only.
# No production credentials, host, SSH, or publication. HTTPS is mapped to the
# local fixture; all Docker, Compose, archive and PostgreSQL operations are real.
set -euo pipefail
umask 077
[[ $# == 7 && "$(id -u)" == 0 ]]
shared="$(realpath "$1")"; source_dir="$(realpath "$2")"; out="$(realpath "$3")"
repo="$4"; tag="$5"; sha="$6"; obj="$7"
[[ -d /home/runner/work && -n "${SUDO_USER:-}" && "$SUDO_USER" == runner ]]
[[ "$shared" == /home/runner/work/* && "$source_dir" == /home/runner/work/* ]]
[[ ( "$repo" == FullHouse.Billing || "$repo" == FullHouse.Auth ) && "$tag" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ && "$sha" =~ ^[0-9a-f]{40}$ && "$obj" =~ ^[0-9a-f]{40}$ ]]
helper="$shared/tools/Deployment/bin/Release/net10.0/FullHouse.Deployment"
profile="$("$helper" profile "$repo")"
start_mode="$(jq -er .startMode <<< "$profile")"
[[ "$start_mode" == migrate || "$start_mode" == keycloak ]]
network="$(jq -er .network <<< "$profile")"
project="$(jq -er .project <<< "$profile")"
role="$(jq -er .role <<< "$profile")"
database="$(jq -er .database <<< "$profile")"
user="$(jq -er .databaseUser <<< "$profile")"
public="$(jq -er .publicUrl <<< "$profile")$(jq -er .healthPath <<< "$profile")"
port="$(jq -er .hostPort <<< "$profile")"
backup="$(jq -er .backupPrefix <<< "$profile"):$tag"
# Fail rather than reuse or remove resources we do not own.
if docker network inspect "$network" >/dev/null 2>&1; then echo 'Rehearsal requires an unused production-shaped network.' >&2; exit 1; fi
[[ -z "$(docker ps -aq --filter "label=com.docker.compose.project=$project")" ]]
root="$(mktemp -d)"
fixture="$(mktemp -d)"
if [[ "$start_mode" == migrate ]]; then
  db="fullhouse-billing-rehearsal-$$"
  db_alias=billing-fixture-db
else
  db="fullhouse-auth-rehearsal-$$"
  db_alias=auth-fixture-db
fi
network_owned=false
cleanup() {
  local result=$?
  if [[ "$network_owned" == true ]]; then
    mapfile -t ids < <(docker ps -aq --filter "label=com.docker.compose.project=$project")
    if (( ${#ids[@]} )); then docker rm -f "${ids[@]}" >/dev/null 2>&1 || true; fi
    docker rm -f "$db" >/dev/null 2>&1 || true
    docker network rm "$network" >/dev/null 2>&1 || true
  fi
  rm -rf -- "$root" "$fixture"
  return "$result"
}
trap cleanup EXIT
mkdir "$fixture/tools" "$fixture/bin" "$fixture/assets"
cp -a "$shared/tools/Deployment/bin/Release/net10.0/." "$fixture/tools/"
cp "$shared/deploy/"{receive,check-public-boundary}.sh "$fixture/tools/"
cp "$out/SHA256SUMS" "$out/release-identity.txt" "$out/images.json" \
  "$out/$repo-$tag-deployment.tar.gz" "$out/$repo-$tag-images.tar.gz" "$fixture/assets/"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$fixture/private.pem" 2>/dev/null
openssl pkey -in "$fixture/private.pem" -pubout -out "$root/release-signing.pub.pem"
chmod 600 "$root/release-signing.pub.pem"
openssl dgst -sha256 -sign "$fixture/private.pem" -out "$fixture/assets/SHA256SUMS.sig" "$fixture/assets/SHA256SUMS"
rm -f "$fixture/private.pem"
"$helper" bundle "$fixture/assets" "$repo" "$tag" > "$fixture/bundle.tar"
password="$(openssl rand -hex 32)"
if [[ "$start_mode" == migrate ]]; then
  grep -vE '^(ConnectionStrings__Billing|BILLING_DB_NETWORK|BILLING_PORT|Billing__Issuer)=' "$source_dir/.env.example" > "$root/runtime.env"
else
  # Current production Auth must start without any consumer client settings.
  # Older tags with the legacy Compose contract still need synthetic clients.
  printf 'SMTP_HOST=\nSMTP_FROM=no-reply@example.invalid\n' > "$root/runtime.env"
  if grep -q 'WEB_CLIENT_SECRET:' "$source_dir/compose.production.yml"; then
    grep -E '^(WEB_REDIRECT_URI|WEB_LOGOUT_URI|WEB_ORIGIN|PUBLIC_REDIRECT_URI|PUBLIC_LOGOUT_URI|PUBLIC_ORIGIN)=' "$source_dir/.env.example" >> "$root/runtime.env"
    printf 'WEB_CLIENT_SECRET=%s\n' "$(openssl rand -hex 32)" >> "$root/runtime.env"
  fi
  printf 'KC_BOOTSTRAP_ADMIN_USERNAME=rehearsal-admin\nKC_BOOTSTRAP_ADMIN_PASSWORD=%s\n' "$(openssl rand -hex 32)" > "$root/bootstrap.env"
fi
printf 'PGHOST=%s\nPGPORT=5432\nPGDATABASE=%s\nPGUSER=%s\nPGPASSWORD=%s\nPGSSLMODE=disable\n' "$db_alias" "$database" "$user" "$password" > "$root/database.env"
docker network create "$network" >/dev/null
network_owned=true
if [[ "$start_mode" == keycloak ]]; then
  gateway="$(docker network inspect "$network" --format '{{(index .IPAM.Config 0).Gateway}}')"
  printf 'PROXY_TRUSTED_ADDRESSES=%s/32\n' "$gateway" >> "$root/runtime.env"
fi
docker run --pull never --rm -d --name "$db" --network "$network" --network-alias "$db_alias" \
  -e POSTGRES_DB="$database" -e POSTGRES_USER="$user" -e POSTGRES_PASSWORD="$password" "$backup" >/dev/null
for attempt in {1..40}; do
  if docker exec "$db" pg_isready -h 127.0.0.1 -U "$user" -d "$database" >/dev/null 2>&1; then break; fi
  sleep 1
done
docker exec "$db" pg_isready -h 127.0.0.1 -U "$user" -d "$database" >/dev/null
# The production receiver validates the canonical public URL; in rehearsal
# only the exact health request is redirected, preserving its real response
# check. Model the three known Billing ingress denials explicitly, since this
# disposable database/image rehearsal does not install a public ingress. The
# separate real Nginx integration tests exercise the actual ingress policy.
cat > "$fixture/bin/curl" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
url="${!#}"
case "$url" in
  "$REHEARSAL_ORIGIN/v1/privacy/capabilities"|"$REHEARSAL_ORIGIN/v1/privacy/operations"|"$REHEARSAL_ORIGIN/fullhouse-unlisted-probe")
    [[ "$REHEARSAL_MODE" == migrate && "$REHEARSAL_ORIGIN" == https://billing.full-house.dev ]]
    printf 'HTTP/2 404\r\nx-fullhouse-public-ingress: v1-billing-%064d\r\n\r\n\n404\n' 0 ;;
  "$REHEARSAL_PUBLIC")
    if [[ "$REHEARSAL_MODE" == keycloak ]]; then
      exec "$REHEARSAL_CURL" -q --fail --silent --show-error --max-time 5 \
        -H "Host: $REHEARSAL_HOST" -H "X-Forwarded-Host: $REHEARSAL_HOST" \
        -H 'X-Forwarded-Proto: https' -H 'X-Forwarded-Port: 443' "$REHEARSAL_LOCAL"
    fi
    exec "$REHEARSAL_CURL" -q --fail --silent --show-error --max-time 5 "$REHEARSAL_LOCAL" ;;
  "$REHEARSAL_LOCAL") exec "$REHEARSAL_CURL" "$@" ;;
  *) echo 'Unexpected network request during rehearsal' >&2; exit 1 ;;
esac
MOCK
chmod 755 "$fixture/bin/curl"
real_curl="$(command -v curl)"
local_url="http://127.0.0.1:$port$(jq -er .healthPath <<< "$profile")"
export REHEARSAL_MODE="$start_mode"
origin="$(jq -er .publicUrl <<< "$profile")"
export REHEARSAL_HOST="${origin#https://}"
run_receiver() {
  env PATH="$fixture/bin:$PATH" REHEARSAL_PUBLIC="$public" REHEARSAL_ORIGIN="$origin" REHEARSAL_LOCAL="$local_url" REHEARSAL_CURL="$real_curl" \
    SSH_ORIGINAL_COMMAND="deploy $tag $sha $obj" bash -c 'source "$1"; receive "$2" "$3"' \
    _ "$fixture/tools/receive.sh" "$repo" "$root" < "$fixture/bundle.tar"
}
run_receiver
candidate="$root/releases/$tag-$sha"
[[ "$(readlink -f "$root/current")" == "$candidate" && ! -e "$root/RECOVERY_REQUIRED" ]]
test -s "$root/history/$tag-$sha"
[[ "$(find "$root/backups" -name '*.dump' | wc -l)" == 1 ]]
run_receiver
[[ "$(find "$root/backups" -name '*.dump' | wc -l)" == 1 ]]
if [[ "$start_mode" == migrate ]]; then
  # Consumer hook verifies real application data after restoration.
  bash "$source_dir/.github/deploy/verify-restored-data.sh" "$db" "$candidate" "$root" "$tag" "$sha"
  echo 'Signed exact-image receiver rehearsal and representative restore passed.'
else
  # Use the actual image's non-root process identity, not a root readability check.
  container="$(docker ps -q --filter "label=com.docker.compose.project=$project" --filter "label=com.docker.compose.service=$role")"
  test -n "$container"
  docker exec "$container" /bin/bash -ec '[[ "$(id -u)" != 0 ]]; test -r /opt/keycloak/data/import/fullhouse-realm.json'
  [[ "$(stat -c '%u:%g:%a' "$candidate/keycloak/fullhouse-realm.json")" == 0:0:644 ]]
  for file in runtime.env database.env bootstrap.env release-signing.pub.pem; do
    [[ "$(stat -c '%u:%a' "$root/$file")" == 0:600 ]]
  done
  # Discovery proves the FullHouse realm was imported. Verify the initial
  # administrator exists without exposing credentials, then recreate without
  # the bootstrap override using the same trusted database configuration.
  admin_count="$(docker exec "$db" psql -XAt -U "$user" -d "$database" -c "SELECT count(*) FROM user_entity u JOIN realm r ON r.id=u.realm_id WHERE r.name='master' AND u.username='rehearsal-admin'")"
  [[ "$admin_count" == 1 ]]
  db_values="$("$helper" database-connection "$repo" "$root/database.env")"
  mapfile -t db_fields <<< "$db_values"
  [[ "${#db_fields[@]}" == 3 ]]
  export KC_DB_URL="${db_fields[0]}" KC_DB_USERNAME="${db_fields[1]}" KC_DB_PASSWORD="${db_fields[2]}"
  unset db_values db_fields
  export AUTH_PORT="$port" AUTH_DB_NETWORK="$network" AUTH_ORIGIN="$origin"
  docker compose --project-name "$project" --project-directory "$candidate" --env-file "$root/runtime.env" \
    -f "$candidate/compose.production.yml" -f "$candidate/deploy.override.yml" \
    up -d --force-recreate --no-build --pull never --wait --wait-timeout 300 "$role"
  container="$(docker ps -q --filter "label=com.docker.compose.project=$project" --filter "label=com.docker.compose.service=$role")"
  docker inspect --format '{{json .Config.Env}}' "$container" | jq -e 'all(.[]; startswith("KC_BOOTSTRAP_ADMIN_") | not)' >/dev/null
  run_receiver
  [[ "$(find "$root/backups" -name '*.dump' | wc -l)" == 1 ]]
  echo 'Signed exact-image Auth receiver rehearsal and bootstrap-free recreation passed.'
fi
