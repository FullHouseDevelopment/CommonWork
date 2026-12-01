#!/usr/bin/env bash
# Source on the unprivileged release build runner only.
release_require_host() {
  [[ "$1" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]
  [[ "$(docker info --format '{{.OSType}}/{{.Architecture}}')" == linux/x86_64 ]]
}
# Resolve a mutable registry tag once per build; subsequent operations use its digest.
release_resolve_image() {
  local image="$1" resolved
  docker pull --platform linux/amd64 "$image" >&2
  resolved="$(docker image inspect --format '{{index .RepoDigests 0}}' "$image")"
  [[ "$resolved" =~ ^[A-Za-z0-9./:_-]+@sha256:[0-9a-f]{64}$ ]]
  [[ "$(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$resolved")" == linux/amd64 ]]
  printf '%s\n' "$resolved"
}
release_start_database() {
  local network="$1" db="$2" database="$3" user="$4" password="$5" backup="$6"
  docker network create "$network" >/dev/null
  local postgres
  postgres="$(release_resolve_image postgres:18.7-bookworm)"
  docker tag "$postgres" "$backup"
  docker run --pull never --rm -d --name "$db" --network "$network" \
    -e POSTGRES_DB="$database" -e POSTGRES_USER="$user" -e POSTGRES_PASSWORD="$password" "$backup" >/dev/null
  for attempt in {1..60}; do
    if docker exec "$db" pg_isready -h 127.0.0.1 -U "$user" -d "$database" >/dev/null 2>&1; then break; fi
    sleep 1
  done
  docker exec "$db" pg_isready -h 127.0.0.1 -U "$user" -d "$database" >/dev/null
}
release_pack_images() {
  local out="$1" repo="$2" tag="$3" role="$4" image="$5" backup="$6"
  local network="$7" db="$8" database="$9" user="${10}" password="${11}" dump="${12}"
  docker run --pull never --rm --network "$network" -e PGHOST="$db" -e PGUSER="$user" \
    -e PGPASSWORD="$password" -e PGDATABASE="$database" -e PGSSLMODE=disable "$backup" pg_dump --format=custom > "$dump"
  test -s "$dump"
  docker run --pull never --rm -i --network none "$backup" pg_restore -l < "$dump" >/dev/null
  # Restore into a second database on the disposable release fixture only.
  local restore_database=release_restore_fixture
  local -a client=(--pull never --rm --network "$network" -e PGHOST="$db" -e PGUSER="$user" -e PGPASSWORD="$password" -e PGSSLMODE=disable)
  docker run "${client[@]}" -e PGDATABASE="$database" "$backup" createdb "$restore_database"
  docker run "${client[@]}" -i -e PGDATABASE="$restore_database" "$backup" pg_restore --dbname="$restore_database" --exit-on-error < "$dump"
  docker run "${client[@]}" -e PGDATABASE="$database" "$backup" dropdb "$restore_database"
  release_export_images "$out" "$repo" "$tag" "$role" "$image" "$backup"
}
release_export_images() {
  local out="$1" repo="$2" tag="$3" role="$4" image="$5" backup="$6"
  for selected in "$image" "$backup"; do
    [[ "$(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$selected")" == linux/amd64 ]]
  done
  jq -n --arg tag "$tag" --arg role "$role" --arg id "$(docker image inspect --format '{{.Id}}' "$image")" \
    --arg backup "$(docker image inspect --format '{{.Id}}' "$backup")" \
    '{tag:$tag,platform:"linux/amd64",images:{($role):$id,backup:$backup}}' > "$out/images.json"
  docker save "$image" "$backup" | gzip -n > "$out/$repo-$tag-images.tar.gz"
}
