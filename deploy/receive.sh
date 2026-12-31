#!/usr/bin/env bash
# Installed together with the reviewed, self-contained helper and profiles.
# Only the root-owned, service-specific forced-command wrapper supplies $1.
receive() (
set -euo pipefail
umask 077
[[ $# -ge 1 && $# -le 2 && "$1" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]*$ ]]
repo="$1"
here="$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")"
helper="$here/FullHouse.Deployment"
profile="$("$helper" profile "$repo")"
value() { jq -er --arg key "$1" '.[$key]' <<< "$profile"; }
[[ "$(value repository)" == "$repo" ]]
service="$(value service)"
role="$(value role)"
project="$(value project)"
root="${2:-/srv/fullhouse/$service}"
compose_file="$(value compose)"
network_key="$(value networkKey)"
host_port="$(value hostPort)"
public_url="$(value publicUrl)"
health_path="$(value healthPath)"
health_kind="$(value healthKind)"
start_mode="$(value startMode)"
wait_seconds="$(value waitSeconds)"
image_prefix="$(value imagePrefix)"
backup_prefix="$(value backupPrefix)"
network="$(value network)"
set_runtime_variable() {
  local name="$1" contents="$2"
  [[ "$name" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]]
  printf -v "$name" '%s' "$contents"
  export "$name"
}
set_runtime_variable "$(value portEnvironment)" "$host_port"
set_runtime_variable "$(value networkEnvironment)" "$network"
[[ "$service" =~ ^[a-z][a-z0-9-]*$ && "$role" =~ ^[a-z][a-z0-9-]*$ ]]
[[ "$start_mode" == keycloak || "$start_mode" == migrate ]]
[[ "$health_kind" == oidc || "$health_kind" == status ]]
[[ "${SSH_ORIGINAL_COMMAND:-}" =~ ^deploy\ (v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*))\ ([0-9a-f]{40})\ ([0-9a-f]{40})$ ]] || { echo 'Invalid deployment request' >&2; exit 1; }
tag="${BASH_REMATCH[1]}"
sha="${BASH_REMATCH[5]}"
tag_object="${BASH_REMATCH[6]}"
test -d "$root"
test ! -L "$root"
[[ "$(stat -c '%u:%a' "$root")" == 0:700 ]]
secure_file() {
  test -f "$1"
  test ! -L "$1"
  [[ "$(stat -c '%u:%a' "$1")" == 0:600 ]]
}
secure_file "$root/runtime.env"
secure_file "$root/database.env"
secure_file "$root/release-signing.pub.pem"
[[ "$(docker info --format '{{.OSType}}/{{.Architecture}}')" == linux/x86_64 ]]
mkdir -p "$root/releases" "$root/backups" "$root/history"
exec 9>"$root/deploy.lock"
flock -n 9
test ! -e "$root/RECOVERY_REQUIRED" || { echo 'Unresolved deployment failure: operator reconciliation required.' >&2; exit 1; }
tmp="$(mktemp -d "$root/.incoming-XXXXXX")"
mutating=false
created=false
candidate="$root/releases/$tag-$sha"
current="$root/current"
compose_at() {
  local dir="$1"; shift
  docker compose --project-name "$project" --project-directory "$dir" --env-file "$root/runtime.env" -f "$dir/$compose_file" -f "$dir/deploy.override.yml" "$@"
}
cleanup() {
  local result=$?
  if [[ "$result" != 0 && "$mutating" == true ]]; then
    echo 'Deployment failed after state changes; leaving recovery marker and backup. No automatic database rollback.' >&2
    if [[ -f "$candidate/$compose_file" && -f "$candidate/deploy.override.yml" ]]; then
      compose_at "$candidate" stop "$role" >/dev/null 2>&1 || true
    fi
  elif [[ "$result" != 0 && "$created" == true ]]; then
    rm -rf -- "$candidate"
  fi
  rm -rf -- "$tmp"
}
trap cleanup EXIT
cat > "$tmp/incoming.tar"
mkdir "$tmp/verified"
"$helper" verify-bundle "$repo" "$tmp/incoming.tar" "$tmp/verified" "$tag" "$sha" "$tag_object" "$root/release-signing.pub.pem"
assets="$tmp/verified"
# Driver-specific runtime configuration comes from the same trusted DB file used for backup.
if [[ "$start_mode" == keycloak ]]; then
  set_runtime_variable "$(value originEnvironment)" "$public_url"
  if grep -Eiq '^[[:space:]]*(KC_DB_URL|KC_DB_USERNAME|KC_DB_PASSWORD|POSTGRES_PASSWORD)[[:space:]]*=' "$root/runtime.env"; then
    echo 'Move database credentials into database.env; duplicate configuration is forbidden.' >&2; exit 1
  fi
  db_values="$("$helper" database-connection "$repo" "$root/database.env")"
  mapfile -t db_fields <<< "$db_values"
  [[ "${#db_fields[@]}" == 3 ]]
  export KC_DB_URL="${db_fields[0]}" KC_DB_USERNAME="${db_fields[1]}" KC_DB_PASSWORD="${db_fields[2]}"
  unset db_values db_fields
else
  connection_variable="$(value connectionEnvironment)"
  issuer_variable="$(value issuerEnvironment)"
  [[ "$connection_variable" =~ ^[A-Za-z_][A-Za-z0-9_]*$ && "$issuer_variable" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]]
  set_runtime_variable "$(value envFileEnvironment)" "$root/runtime.env"
  if grep -Eiq "^[[:space:]]*$connection_variable[[:space:]]*=" "$root/runtime.env"; then
    echo 'Move database credentials into database.env; duplicate configuration is forbidden.' >&2; exit 1
  fi
  connection="$("$helper" database-connection "$repo" "$root/database.env")"
  set_runtime_variable "$connection_variable" "$connection"
  unset connection
fi
assert_health() { "$helper" health "$repo" "$tag" "$sha"; }
check_boundary() {
  if [[ "$repo" == FullHouse.Billing ]]; then
    bash "$here/check-public-boundary.sh" "$service" "$public_url" \
      /v1/privacy/capabilities /v1/privacy/operations /fullhouse-unlisted-probe
  fi
}
# The public boundary must already be in place, even on a fresh host.
# This probe does not contact the application and works before first startup.
check_boundary
check_public() {
  local -a headers=()
  if [[ "$health_kind" == oidc ]]; then
    local host="${public_url#https://}"
    headers=(-H "Host: $host" -H "X-Forwarded-Host: $host" -H 'X-Forwarded-Proto: https' -H 'X-Forwarded-Port: 443')
  fi
  curl -q --fail --silent --show-error --max-time 5 "${headers[@]}" "http://127.0.0.1:$host_port$health_path" | assert_health || return 1
  curl -q --proto '=https' --fail --silent --show-error --max-time 5 "$public_url$health_path" | assert_health || return 1
  check_boundary
}
verify_running() {
  local dir="$1" id
  id="$(compose_at "$dir" ps -q "$role")"
  test -n "$id"
  [[ "$(docker inspect --format '{{.State.Running}}' "$id")" == true ]]
  [[ "$(docker inspect --format '{{.Image}}' "$id")" == "$(jq -er --arg role "$role" '.images[$role]' "$dir/images.json")" ]]
}
if [[ -L "$current" && "$(readlink -f "$current")" == "$candidate" ]]; then
  cmp "$assets/images.json" "$candidate/images.json"
  cmp "$assets/release-identity.txt" "$candidate/release-identity.txt"
  verify_running "$candidate"
  check_public
  echo "Already deployed: $tag ($sha)"
  exit 0
fi
test ! -e "$candidate"
test ! -L "$candidate"
previous=''
if [[ -L "$current" ]]; then
  previous="$(readlink -f "$current")"
  [[ "$previous" == "$root/releases/"* ]]
  test -d "$previous"
else
  test ! -e "$current"
  [[ -z "$(docker ps -aq --filter "label=com.docker.compose.project=$project")" ]]
  if [[ "$start_mode" == keycloak ]] && docker volume inspect "${project}_postgres-data" >/dev/null 2>&1; then
    echo 'Existing unmanaged identity database; adopt manually.' >&2; exit 1
  fi
fi
mkdir "$candidate"
created=true
cp -a "$assets/$repo/." "$candidate/"
cp "$assets/images.json" "$assets/release-identity.txt" "$candidate/"
# Refuse a release-supplied override or runtime.env alias; only the receiver defines these.
test ! -e "$assets/$repo/deploy.override.yml"
test ! -e "$assets/$repo/.env"
if [[ "$start_mode" == keycloak ]]; then
  # The verified realm template contains configuration, not runtime secrets.
  # Keycloak runs as a non-root user and reads it through a read-only bind mount.
  # Keep the release directory private; grant read access only to this file.
  realm_file="$candidate/keycloak/fullhouse-realm.json"
  test -f "$realm_file"
  test ! -L "$realm_file"
  [[ "$(stat -c '%u:%g' "$realm_file")" == 0:0 ]]
  chmod 0644 "$realm_file"
  if [[ -n "$previous" ]]; then
    if ! cmp -s "$previous/keycloak/fullhouse-realm.json" "$realm_file"; then
      # Approval is local operator state, never supplied by the release or SSH caller.
      approval="$root/realm-transition.approved"
      secure_file "$approval"
      old_hash="$(sha256sum < "$previous/keycloak/fullhouse-realm.json")"
      new_hash="$(sha256sum < "$realm_file")"
      printf 'tag=%s\ncommit=%s\ntag_object=%s\nprevious=%s\nold_sha256=%s\nnew_sha256=%s\n' \
        "$tag" "$sha" "$tag_object" "${previous##*/}" "${old_hash%% *}" "${new_hash%% *}" > "$tmp/realm-transition.expected"
      cmp -s "$approval" "$tmp/realm-transition.expected" || {
        echo 'Realm transition approval does not match verified release and current realm.' >&2
        exit 1
      }
    fi
  else
    secure_file "$root/bootstrap.env"
  fi
  cat > "$candidate/deploy.override.yml" <<EOF
services:
  $role:
    image: $image_prefix:$tag
    pull_policy: never
EOF
else
  ln -s "$root/runtime.env" "$candidate/.env"
  cat > "$candidate/deploy.override.yml" <<EOF
services:
  $role:
    image: $image_prefix:$tag
    pull_policy: never
    build: !reset null
    env_file: !override
      - $root/runtime.env
    environment:
      $issuer_variable: $(value issuer)
      $connection_variable: \${$connection_variable:?}
    ports: !override
      - target: 8080
        published: "$host_port"
        host_ip: 127.0.0.1
        protocol: tcp
EOF
  # The credential is host-owned, never in the release archive. Only explicit
  # operator configuration enables the fixed read-only Billing mount.
  if [[ "$repo" == FullHouse.Billing ]] &&
     grep -Fxq 'GOOGLE_APPLICATION_CREDENTIALS=/run/secrets/google-play.json' "$root/runtime.env"; then
    play_credentials="$root/play-service-account.json"
    test -f "$play_credentials"
    test ! -L "$play_credentials"
    [[ "$(stat -c '%u:%g:%a:%h' "$play_credentials")" == 0:1654:640:1 ]]
    cat >> "$candidate/deploy.override.yml" <<EOF
    volumes:
      - type: bind
        source: $play_credentials
        target: /run/secrets/google-play.json
        read_only: true
        bind:
          create_host_path: false
EOF
  fi
fi
# Never print resolved configuration: it includes runtime credentials.
compose_at "$candidate" config --format json | "$helper" compose "$repo" "$candidate" "$root/runtime.env" "$tag"
if [[ "$start_mode" == keycloak && -z "$previous" ]]; then
  docker compose --project-name "$project" --project-directory "$candidate" --env-file "$root/runtime.env" --env-file "$root/bootstrap.env" -f "$candidate/$compose_file" -f "$candidate/deploy.override.yml" -f "$candidate/compose.bootstrap.yml" config --format json |
    "$helper" compose "$repo" "$candidate" "$root/runtime.env" "$tag"
fi
db_network="$network"
docker network inspect "$db_network" >/dev/null
image_name() { if [[ "$1" == backup ]]; then printf '%s:%s' "$backup_prefix" "$tag"; else printf '%s:%s' "$image_prefix" "$tag"; fi; }
for image_role in "$role" backup; do
  image="$(image_name "$image_role")"
  expected="$(jq -er --arg role "$image_role" '.images[$role]' "$assets/images.json")"
  if docker image inspect "$image" >/dev/null 2>&1; then
    [[ "$(docker image inspect --format '{{.Id}}' "$image")" == "$expected" ]]
  fi
done
docker load --input "$assets/$repo-$tag-images.tar.gz" >/dev/null
for image_role in "$role" backup; do
  image="$(image_name "$image_role")"
  [[ "$(docker image inspect --format '{{.Id}}' "$image")" == "$(jq -er --arg role "$image_role" '.images[$role]' "$assets/images.json")" ]]
done
backup_image="$(image_name backup)"
if [[ "$start_mode" == keycloak && -z "$previous" ]]; then
  tables="$(docker run --pull never --rm --network "$db_network" --env-file "$root/database.env" "$backup_image" psql -XAt -v ON_ERROR_STOP=1 -c "SELECT count(*) FROM pg_catalog.pg_tables WHERE schemaname NOT IN ('pg_catalog','information_schema')")"
  [[ "$tables" == 0 ]] || { echo 'Existing identity schema; adopt manually.' >&2; exit 1; }
fi
backup="$root/backups/$(date -u +%Y%m%dT%H%M%SZ)-$tag.dump"
printf 'tag=%s\ncommit=%s\nprevious=%s\nbackup=%s\n' "$tag" "$sha" "$previous" "$backup" > "$tmp/recovery"
mv "$tmp/recovery" "$root/RECOVERY_REQUIRED"
mutating=true
if [[ -n "$previous" ]]; then
  compose_at "$previous" stop "$role"
fi
docker run --pull never --rm --network "$db_network" --env-file "$root/database.env" "$backup_image" pg_dump --format=custom > "$backup.tmp"
test -s "$backup.tmp"
docker run --pull never --rm -i --network none "$backup_image" pg_restore -l < "$backup.tmp" >/dev/null
mv "$backup.tmp" "$backup"
if [[ "$start_mode" == keycloak && -z "$previous" ]]; then
  docker compose --project-name "$project" --project-directory "$candidate" --env-file "$root/runtime.env" --env-file "$root/bootstrap.env" -f "$candidate/$compose_file" -f "$candidate/deploy.override.yml" -f "$candidate/compose.bootstrap.yml" up -d --no-build --pull never --wait --wait-timeout "$wait_seconds"
else
  if [[ "$start_mode" == migrate ]]; then
    compose_at "$candidate" run --rm --no-deps --pull never "$role" --migrate
  fi
  compose_at "$candidate" up -d --no-build --pull never --wait --wait-timeout "$wait_seconds"
fi
verify_running "$candidate"
ready=false
deadline=$((SECONDS + 60))
while (( SECONDS < deadline )); do
  if check_public; then ready=true; break; fi
  sleep 1
done
[[ "$ready" == true ]]
ln -s "$candidate" "$root/current.new"
mv -Tf "$root/current.new" "$current"
printf 'tag=%s\ncommit=%s\ndeployed_at=%s\n' "$tag" "$sha" "$(date -u +%FT%TZ)" > "$tmp/history"
mv "$tmp/history" "$root/history/$tag-$sha"
rm "$root/RECOVERY_REQUIRED"
mutating=false
echo "Deployed $tag ($sha) to $public_url"

)
# Only the root-owned wrapper may invoke the executable; never expose a state
# root override to an SSH command. Tests source the function in isolation.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  [[ $# == 1 ]] || exit 1
  receive "$1"
fi
