#!/usr/bin/env bash
# Source on the unprivileged release build runner only.
release_require_host() {
  [[ "$1" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]
  [[ "$(docker info --format '{{.OSType}}/{{.Architecture}}')" == linux/x86_64 ]]
}
release_start_database() {
  local network="$1" db="$2" database="$3" user="$4" password="$5" backup="$6"
  docker network create "$network" >/dev/null
  docker pull --platform linux/amd64 postgres:18.7-bookworm >&2
  docker tag postgres:18.7-bookworm "$backup"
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
  jq -n --arg tag "$tag" --arg role "$role" --arg id "$(docker image inspect --format '{{.Id}}' "$image")" \
    --arg backup "$(docker image inspect --format '{{.Id}}' "$backup")" \
    '{tag:$tag,platform:"linux/amd64",images:{($role):$id,backup:$backup}}' > "$out/images.json"
  docker save "$image" "$backup" | gzip -n > "$out/$repo-$tag-images.tar.gz"
}
