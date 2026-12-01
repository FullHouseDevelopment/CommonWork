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
[[ "$repo" == FullHouse.Billing && "$tag" =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ && "$sha" =~ ^[0-9a-f]{40}$ && "$obj" =~ ^[0-9a-f]{40}$ ]]
helper="$shared/tools/Deployment/bin/Release/net10.0/FullHouse.Deployment"
profile="$("$helper" profile "$repo")"
[[ "$(jq -er .startMode <<< "$profile")" == migrate ]]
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
db="fullhouse-billing-rehearsal-$$"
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
cp "$shared/deploy/receive.sh" "$fixture/tools/"
cp "$out/SHA256SUMS" "$out/release-identity.txt" "$out/images.json" \
  "$out/$repo-$tag-deployment.tar.gz" "$out/$repo-$tag-images.tar.gz" "$fixture/assets/"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$fixture/private.pem" 2>/dev/null
openssl pkey -in "$fixture/private.pem" -pubout -out "$root/release-signing.pub.pem"
chmod 600 "$root/release-signing.pub.pem"
openssl dgst -sha256 -sign "$fixture/private.pem" -out "$fixture/assets/SHA256SUMS.sig" "$fixture/assets/SHA256SUMS"
rm -f "$fixture/private.pem"
tar -cf "$fixture/bundle.tar" -C "$fixture/assets" SHA256SUMS SHA256SUMS.sig release-identity.txt images.json "$repo-$tag-deployment.tar.gz" "$repo-$tag-images.tar.gz"
password="$(openssl rand -hex 32)"
grep -vE '^(ConnectionStrings__Billing|BILLING_DB_NETWORK|BILLING_PORT|Billing__Issuer)=' "$source_dir/.env.example" > "$root/runtime.env"
printf 'PGHOST=billing-fixture-db\nPGPORT=5432\nPGDATABASE=%s\nPGUSER=%s\nPGPASSWORD=%s\nPGSSLMODE=disable\n' "$database" "$user" "$password" > "$root/database.env"
docker network create "$network" >/dev/null
network_owned=true
docker run --pull never --rm -d --name "$db" --network "$network" --network-alias billing-fixture-db \
  -e POSTGRES_DB="$database" -e POSTGRES_USER="$user" -e POSTGRES_PASSWORD="$password" "$backup" >/dev/null
for attempt in {1..40}; do
  if docker exec "$db" pg_isready -h 127.0.0.1 -U "$user" -d "$database" >/dev/null 2>&1; then break; fi
  sleep 1
done
docker exec "$db" pg_isready -h 127.0.0.1 -U "$user" -d "$database" >/dev/null
# The production receiver validates the canonical public URL; in rehearsal
# only that exact request is redirected, preserving its real response check.
cat > "$fixture/bin/curl" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
url="${!#}"
case "$url" in
  "$REHEARSAL_PUBLIC") exec "$REHEARSAL_CURL" -q --fail --silent --show-error --max-time 5 "$REHEARSAL_LOCAL" ;;
  "$REHEARSAL_LOCAL") exec "$REHEARSAL_CURL" "$@" ;;
  *) echo 'Unexpected network request during rehearsal' >&2; exit 1 ;;
esac
MOCK
chmod 755 "$fixture/bin/curl"
real_curl="$(command -v curl)"
local_url="http://127.0.0.1:$port$(jq -er .healthPath <<< "$profile")"
run_receiver() {
  env PATH="$fixture/bin:$PATH" REHEARSAL_PUBLIC="$public" REHEARSAL_LOCAL="$local_url" REHEARSAL_CURL="$real_curl" \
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
# Consumer hook verifies real application data after restoration, without
# duplicating the trusted receiver lifecycle or requiring production secrets.
bash "$source_dir/.github/deploy/verify-restored-data.sh" "$db" "$candidate" "$root" "$tag" "$sha"
echo 'Signed exact-image receiver rehearsal and representative restore passed.'
