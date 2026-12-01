#!/usr/bin/env bash
# Contract tests: real archive/signature verifier, isolated filesystem and
# simulated Docker/HTTPS. Never calls Docker or the network.
set -euo pipefail
source_dir="$(realpath "$1")"
[[ "$(id -u)" == 0 ]]
fixture="$(mktemp -d)"
trap 'rm -rf -- "$fixture"' EXIT
mkdir "$fixture/tools" "$fixture/bin" "$fixture/keys"
cp -a "$source_dir/tools/Deployment/bin/Release/net10.0/." "$fixture/tools/"
cp "$source_dir/deploy/receive.sh" "$fixture/tools/"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$fixture/keys/private.pem" 2>/dev/null
openssl pkey -in "$fixture/keys/private.pem" -pubout -out "$fixture/keys/public.pem"
cat > "$fixture/bin/docker" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$TEST_TRACE"
role="$TEST_ROLE"
if [[ "$TEST_REPO" == FullHouse.Auth ]]; then prefix=fullhouse-auth; else prefix=fullhouse-billing; fi
case "$1" in
  info) echo linux/x86_64 ;;
  ps) : ;;
  volume) exit 1 ;;
  network) : ;;
  load) touch "$TEST_ROOT/loaded" ;;
  image)
    [[ -e "$TEST_ROOT/loaded" ]] || exit 1
    if [[ "$*" == *backup:* ]]; then printf 'sha256:%064d\n' 2; else printf 'sha256:%064d\n' 1; fi ;;
  inspect)
    if [[ "$*" == *State.Running* ]]; then echo true; else printf 'sha256:%064d\n' 1; fi ;;
  compose)
    for arg in "$@"; do
      case "$arg" in
        config)
          [[ "$TEST_FAIL" != pre ]] || exit 1
          if [[ "$*" == *--format* ]]; then
            if [[ "$TEST_SERVICE" == auth ]]; then
              jq -n --arg project "$prefix" --arg role "$role" --arg source "$TEST_ROOT/releases/v1.2.3-$(printf 'a%.0s' {1..40})/keycloak/fullhouse-realm.json" \
                --arg url "$KC_DB_URL" --arg user "$KC_DB_USERNAME" --arg password "$KC_DB_PASSWORD" \
                '{name:$project,services:{($role):{image:"fullhouse-auth-keycloak:v1.2.3",pull_policy:"never",command:["start","--import-realm"],environment:{KC_DB:"postgres",KC_HOSTNAME:"https://auth.full-house.dev",KC_DB_URL:$url,KC_DB_USERNAME:$user,KC_DB_PASSWORD:$password},ports:[{target:8080,published:"8082",host_ip:"127.0.0.1",protocol:"tcp"}],networks:{"auth-db":null},volumes:[{type:"bind",source:$source,target:"/opt/keycloak/data/import/fullhouse-realm.json",read_only:true}]}},networks:{"auth-db":{name:"fullhouse-backend",external:true}}}'
            else
              jq -n --arg project "$prefix" --arg role "$role" --arg connection "$ConnectionStrings__Billing" \
                '{name:$project,services:{($role):{image:"fullhouse-billing:v1.2.3",pull_policy:"never",environment:{ConnectionStrings__Billing:$connection,Billing__Issuer:"https://auth.full-house.dev/realms/fullhouse",ASPNETCORE_URLS:"http://+:8080"},ports:[{target:8080,published:"8083",host_ip:"127.0.0.1",protocol:"tcp"}],networks:{"billing-db":null},read_only:true,tmpfs:["/tmp"],security_opt:["no-new-privileges:true"],cap_drop:["ALL"]}},networks:{"billing-db":{name:"fullhouse-backend",external:true}}}'
            fi
          fi
          exit 0 ;;
        ps) echo test-container; exit 0 ;;
        stop) exit 0 ;;
        run|up) [[ "$TEST_FAIL" != post ]]; exit ;;
      esac
    done
    exit 1 ;;
  run)
    if [[ "$*" == *pg_dump* ]]; then echo fixture-dump
    elif [[ "$*" == *pg_restore* ]]; then cat >/dev/null
    elif [[ "$*" == *psql* ]]; then echo 0
    else exit 1; fi ;;
  *) exit 1 ;;
esac
MOCK
cat > "$fixture/bin/curl" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
printf 'curl %s\n' "$*" >> "$TEST_TRACE"
if [[ "$TEST_REPO" == FullHouse.Auth ]]; then
  echo '{"issuer":"https://auth.full-house.dev/realms/fullhouse","jwks_uri":"https://auth.full-house.dev/realms/fullhouse/protocol/openid-connect/certs"}'
else
  echo '{"status":"ok"}'
fi
MOCK
chmod +x "$fixture/bin/"*
tag=v1.2.3
sha="$(printf 'a%.0s' {1..40})"
obj="$(printf 'b%.0s' {1..40})"
export SSH_ORIGINAL_COMMAND="deploy $tag $sha $obj"
for repo in FullHouse.Auth FullHouse.Billing; do
  if [[ "$repo" == FullHouse.Auth ]]; then
    role=keycloak; service=auth; database=fullhouse_auth; compose=compose.production.yml
  else
    role=billing; service=billing; database=fullhouse_billing; compose=docker-compose.yml
  fi
  assets="$fixture/$service-assets"
  mkdir -p "$assets/tree/$repo"
  printf 'services: {}\n' > "$assets/tree/$repo/$compose"
  if [[ "$service" == auth ]]; then
    mkdir "$assets/tree/$repo/keycloak"
    echo '{}' > "$assets/tree/$repo/keycloak/fullhouse-realm.json"
    printf 'services: {}\n' > "$assets/tree/$repo/compose.bootstrap.yml"
  fi
  tar -czf "$assets/$repo-$tag-deployment.tar.gz" -C "$assets/tree" "$repo"
  rm -rf "$assets/tree"
  printf 'fixture-image\n' > "$assets/$repo-$tag-images.tar.gz"
  printf '{"tag":"%s","platform":"linux/amd64","images":{"%s":"sha256:%064d","backup":"sha256:%064d"}}\n' "$tag" "$role" 1 2 > "$assets/images.json"
  printf 'tag=%s\ncommit=%s\ntag_object=%s\nservice_only=true\n' "$tag" "$sha" "$obj" > "$assets/release-identity.txt"
  (cd "$assets" && sha256sum -- * > SHA256SUMS && openssl dgst -sha256 -sign "$fixture/keys/private.pem" -out SHA256SUMS.sig SHA256SUMS)
  tar -cf "$fixture/$service.tar" -C "$assets" SHA256SUMS SHA256SUMS.sig images.json release-identity.txt "$repo-$tag-deployment.tar.gz" "$repo-$tag-images.tar.gz"
  for scenario in pre post success; do
    root="$fixture/$service-$scenario"
    mkdir -m 700 "$root"
    : > "$root/runtime.env"
    printf 'PGHOST=db\nPGPORT=5432\nPGDATABASE=%s\nPGUSER=%s\nPGPASSWORD=%064d\nPGSSLMODE=require\n' "$database" "$database" 1 > "$root/database.env"
    cp "$fixture/keys/public.pem" "$root/release-signing.pub.pem"
    : > "$root/bootstrap.env"
    chmod 600 "$root/"*.env "$root/release-signing.pub.pem"
    trace="$fixture/$service-$scenario.trace"
    run_receiver() {
      # New shell: do not invoke the receiver function directly in an if/||,
      # which would disable errexit in the function.
      env PATH="$fixture/bin:$PATH" TEST_REPO="$repo" TEST_ROLE="$role" TEST_SERVICE="$service" \
        TEST_ROOT="$root" TEST_TRACE="$trace" TEST_FAIL="$scenario" \
        bash -c 'source "$1"; receive "$2" "$3"' _ "$fixture/tools/receive.sh" "$repo" "$root" < "$fixture/$service.tar"
    }
    candidate="$root/releases/$tag-$sha"
    case "$scenario" in
      pre)
        if run_receiver; then echo 'Preflight failure accepted' >&2; exit 1; fi
        test ! -e "$candidate"
        test ! -e "$root/RECOVERY_REQUIRED"
        test ! -e "$root/current"
        ! grep -q 'pg_dump' "$trace"
        # Same release can be attempted again without manual candidate cleanup.
        if run_receiver; then exit 1; fi
        test ! -e "$candidate" ;;
      post)
        if run_receiver; then echo 'Mutation failure accepted' >&2; exit 1; fi
        test -d "$candidate"
        test -s "$root/RECOVERY_REQUIRED"
        test ! -e "$root/current"
        test "$(find "$root/backups" -name '*.dump' | wc -l)" -eq 1
        grep -q 'pg_dump' "$trace"
        grep -q 'stop' "$trace"
        if run_receiver; then echo 'Recovery marker ignored' >&2; exit 1; fi ;;
      success)
        run_receiver
        test "$(readlink -f "$root/current")" = "$candidate"
        test -s "$root/history/$tag-$sha"
        test ! -e "$root/RECOVERY_REQUIRED"
        test "$(find "$root/backups" -name '*.dump' | wc -l)" -eq 1
        run_receiver
        test "$(find "$root/backups" -name '*.dump' | wc -l)" -eq 1
        test "$(grep -c 'pg_dump' "$trace")" -eq 1 ;;
    esac
    echo "$repo: $scenario passed"
  done
done
