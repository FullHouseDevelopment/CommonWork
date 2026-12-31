#!/usr/bin/env bash
# Contract tests: real archive/signature verifier, isolated filesystem and
# simulated Docker mutations/HTTPS, with the real Compose configuration renderer.
# No Docker containers, images or network operations are performed.
set -euo pipefail
source_dir="$(realpath "$1")"
[[ "$(id -u)" == 0 ]]
real_docker="$(command -v docker)"
"$real_docker" compose version
fixture="$(mktemp -d)"
trap 'rm -rf -- "$fixture"' EXIT
mkdir "$fixture/tools" "$fixture/bin" "$fixture/keys"
cp -a "$source_dir/tools/Deployment/bin/Release/net10.0/." "$fixture/tools/"
cp "$source_dir/deploy/"{receive,check-public-boundary}.sh "$fixture/tools/"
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
          if [[ "$TEST_FAIL" == policy ]]; then
            "$TEST_DOCKER" "$@" | jq --arg role "$role" '.services[$role].privileged = true'
          elif [[ "$TEST_FAIL" == play-wrong-source ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].source = "/etc/passwd"'
          elif [[ "$TEST_FAIL" == play-writable ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].read_only = false'
          elif [[ "$TEST_FAIL" == play-bind-empty ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].bind = {}' | tee "$TEST_ROOT/resolved.json"
          elif [[ "$TEST_FAIL" == play-bind-explicit-false ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].bind = {"create_host_path":false}' | tee "$TEST_ROOT/resolved.json"
          elif [[ "$TEST_FAIL" == play-bind-true ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].bind.create_host_path = true'
          elif [[ "$TEST_FAIL" == play-bind-null ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].bind.create_host_path = null'
          elif [[ "$TEST_FAIL" == play-bind-missing ]]; then
            "$TEST_DOCKER" "$@" | jq 'del(.services.billing.volumes[0].bind)'
          elif [[ "$TEST_FAIL" == play-bind-propagation ]]; then
            "$TEST_DOCKER" "$@" | jq '.services.billing.volumes[0].bind.propagation = "shared"'
          else
            "$TEST_DOCKER" "$@" | tee "$TEST_ROOT/resolved.json"
          fi
          exit ;;
        ps) echo test-container; exit 0 ;;
        stop) exit 0 ;;
        run|up)
          if [[ "$TEST_REPO" == FullHouse.Auth ]]; then
            realm_file="$TEST_CANDIDATE/keycloak/fullhouse-realm.json"
            [[ "$(stat -c '%u:%g:%a' "$realm_file")" == 0:0:644 ]]
          fi
          [[ "$TEST_FAIL" != post ]]; exit ;;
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
if [[ "$*" == *"/v1/privacy/"* || "$*" == *"/fullhouse-unlisted-probe"* ]]; then
  if [[ "$TEST_FAIL" == boundary ]]; then
    printf 'HTTP/2 401\r\n\r\n\n401\n'
  elif [[ "$TEST_FAIL" == boundary-unmarked ]]; then
    printf 'HTTP/2 404\r\n\r\n\n404\n'
  else
    printf 'HTTP/2 404\r\nx-fullhouse-public-ingress: v1-billing-%064d\r\n\r\n\n404\n' 0
  fi
  exit 0
fi
if [[ "$TEST_REPO" == FullHouse.Auth ]]; then
  echo '{"issuer":"https://auth.full-house.dev/realms/fullhouse","jwks_uri":"https://auth.full-house.dev/realms/fullhouse/protocol/openid-connect/certs"}'
else
  echo '{"status":"ok","tag":"v1.2.3","commit":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}'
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
  if [[ "$service" == auth ]]; then
    mkdir "$assets/tree/$repo/keycloak"
    echo '{}' > "$assets/tree/$repo/keycloak/fullhouse-realm.json"
    cat > "$assets/tree/$repo/$compose" <<'YAML'
name: fullhouse-auth
services:
  keycloak:
    image: quay.io/keycloak/keycloak:fixture
    command: [start, --import-realm]
    restart: unless-stopped
    environment:
      KC_DB: postgres
      KC_DB_URL: ${KC_DB_URL:?}
      KC_DB_USERNAME: ${KC_DB_USERNAME:?}
      KC_DB_PASSWORD: ${KC_DB_PASSWORD:?}
      KC_HOSTNAME: ${AUTH_ORIGIN:?}
      KC_HTTP_ENABLED: 'true'
    ports:
      - target: 8080
        published: "${AUTH_PORT:-8082}"
        host_ip: 127.0.0.1
        protocol: tcp
    volumes:
      - ./keycloak/fullhouse-realm.json:/opt/keycloak/data/import/fullhouse-realm.json:ro
    networks: [auth-db]
    healthcheck:
      test: [CMD, /bin/true]
      interval: 15s
networks:
  auth-db:
    external: true
    name: ${AUTH_DB_NETWORK:-fullhouse-backend}
YAML
    cat > "$assets/tree/$repo/compose.bootstrap.yml" <<'YAML'
services:
  keycloak:
    environment:
      KC_BOOTSTRAP_ADMIN_USERNAME: ${KC_BOOTSTRAP_ADMIN_USERNAME:?}
      KC_BOOTSTRAP_ADMIN_PASSWORD: ${KC_BOOTSTRAP_ADMIN_PASSWORD:?}
YAML
  else
    cat > "$assets/tree/$repo/$compose" <<'YAML'
services:
  billing:
    build: .
    env_file: ${BILLING_ENV_FILE:-.env}
    environment:
      ASPNETCORE_URLS: http://+:8080
    ports:
      - "127.0.0.1:${BILLING_PORT:-8083}:8080"
    networks: [billing-db]
    restart: unless-stopped
    read_only: true
    tmpfs:
      - /tmp
    security_opt:
      - no-new-privileges:true
    cap_drop: [ALL]
networks:
  billing-db:
    external: true
    name: ${BILLING_DB_NETWORK:-billing-private}
YAML
  fi
  tar -czf "$assets/$repo-$tag-deployment.tar.gz" -C "$assets/tree" "$repo"
  rm -rf "$assets/tree"
  printf 'fixture-image\n' > "$assets/$repo-$tag-images.tar.gz"
  printf '{"tag":"%s","platform":"linux/amd64","images":{"%s":"sha256:%064d","backup":"sha256:%064d"}}\n' "$tag" "$role" 1 2 > "$assets/images.json"
  printf 'tag=%s\ncommit=%s\ntag_object=%s\nservice_only=true\n' "$tag" "$sha" "$obj" > "$assets/release-identity.txt"
  (cd "$assets" && sha256sum -- * > SHA256SUMS && openssl dgst -sha256 -sign "$fixture/keys/private.pem" -out SHA256SUMS.sig SHA256SUMS)
  tar -cf "$fixture/$service.tar" -C "$assets" SHA256SUMS SHA256SUMS.sig images.json release-identity.txt "$repo-$tag-deployment.tar.gz" "$repo-$tag-images.tar.gz"
  scenarios=(pre policy post success)
  if [[ "$service" == auth ]]; then scenarios+=(realm-denied realm-wrong realm-approved); else scenarios+=(boundary boundary-unmarked play-success play-bind-empty play-bind-explicit-false play-missing play-symlink play-bad-mode play-wrong-source play-writable play-bind-true play-bind-null play-bind-missing play-bind-propagation); fi
  for scenario in "${scenarios[@]}"; do
    root="$fixture/$service-$scenario"
    mkdir -m 700 "$root"
    : > "$root/runtime.env"
    printf 'PGHOST=db\nPGPORT=5432\nPGDATABASE=%s\nPGUSER=%s\nPGPASSWORD=%064d\nPGSSLMODE=require\n' "$database" "$database" 1 > "$root/database.env"
    cp "$fixture/keys/public.pem" "$root/release-signing.pub.pem"
    printf 'KC_BOOTSTRAP_ADMIN_USERNAME=fixture\nKC_BOOTSTRAP_ADMIN_PASSWORD=fixture\n' > "$root/bootstrap.env"
    chmod 600 "$root/"*.env "$root/release-signing.pub.pem"
    if [[ "$scenario" == play-* ]]; then
      printf 'GOOGLE_APPLICATION_CREDENTIALS=/run/secrets/google-play.json\n' >> "$root/runtime.env"
      if [[ "$scenario" != play-missing ]]; then
        printf '{}\n' > "$root/play-service-account.json"
        chown 0:1654 "$root/play-service-account.json"
        chmod 640 "$root/play-service-account.json"
        if [[ "$scenario" == play-bad-mode ]]; then chmod 644 "$root/play-service-account.json"; fi
        if [[ "$scenario" == play-symlink ]]; then
          mv "$root/play-service-account.json" "$root/other.json"
          ln -s "$root/other.json" "$root/play-service-account.json"
        fi
      fi
    fi
    trace="$fixture/$service-$scenario.trace"
    run_receiver() {
      # New shell: do not invoke the receiver function directly in an if/||,
      # which would disable errexit in the function.
      env PATH="$fixture/bin:$PATH" TEST_REPO="$repo" TEST_ROLE="$role" TEST_SERVICE="$service" \
        TEST_ROOT="$root" TEST_CANDIDATE="$candidate" TEST_TRACE="$trace" TEST_FAIL="$scenario" TEST_DOCKER="$real_docker" \
        bash -c 'source "$1"; receive "$2" "$3"' _ "$fixture/tools/receive.sh" "$repo" "$root" < "$fixture/$service.tar"
    }
    candidate="$root/releases/$tag-$sha"
    if [[ "$scenario" == realm-* ]]; then
      previous="$root/releases/v1.2.2-previous"
      mkdir -p "$previous/keycloak"
      printf '{"realm":"fullhouse"}\n' > "$previous/keycloak/fullhouse-realm.json"
      cp "$root/runtime.env" "$previous/deploy.override.yml"
      ln -s "$previous" "$root/current"
      if [[ "$scenario" != realm-denied ]]; then
        old_hash="$(sha256sum < "$previous/keycloak/fullhouse-realm.json")"
        new_hash="$(printf '{}\n' | sha256sum)"
        if [[ "$scenario" == realm-wrong ]]; then new_hash="$old_hash"; fi
        printf 'tag=%s\ncommit=%s\ntag_object=%s\nprevious=%s\nold_sha256=%s\nnew_sha256=%s\n' "$tag" "$sha" "$obj" "${previous##*/}" "${old_hash%% *}" "${new_hash%% *}" > "$root/realm-transition.approved"
        chmod 600 "$root/realm-transition.approved"
      fi
    fi
    case "$scenario" in
      realm-denied|realm-wrong)
        if run_receiver; then echo "Unapproved realm transition accepted" >&2; exit 1; fi
        test ! -e "$candidate"
        test ! -e "$root/RECOVERY_REQUIRED"
        test "$(readlink -f "$root/current")" = "$previous"
        ! grep -Eq "pg_dump|compose.*stop|compose.*up" "$trace" ;;
      realm-approved)
        run_receiver
        test "$(readlink -f "$root/current")" = "$candidate"
        test ! -e "$root/RECOVERY_REQUIRED"
        test "$(find "$root/backups" -name "*.dump" | wc -l)" -eq 1 ;;
      pre|policy|boundary|boundary-unmarked|play-missing|play-symlink|play-bad-mode|play-wrong-source|play-writable|play-bind-true|play-bind-null|play-bind-missing|play-bind-propagation)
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
        if [[ ! -s "$root/RECOVERY_REQUIRED" ]]; then
          echo "Post-mutation scenario stopped before mutation; resolved synthetic fixture (environment values omitted):" >&2
          if [[ -s "$root/resolved.json" ]]; then jq 'del(.services[].environment)' "$root/resolved.json" >&2; fi
          exit 1
        fi
        test -d "$candidate"
        test -s "$root/RECOVERY_REQUIRED"
        test ! -e "$root/current"
        test "$(find "$root/backups" -name '*.dump' | wc -l)" -eq 1
        grep -q 'pg_dump' "$trace"
        grep -q 'stop' "$trace"
        if run_receiver; then echo 'Recovery marker ignored' >&2; exit 1; fi ;;
      success|play-success|play-bind-empty|play-bind-explicit-false)
        run_receiver
        if [[ "$scenario" == play-* ]]; then
          # Actual receiver YAML must always disable host path creation.
          grep -Fxq '          create_host_path: false' "$candidate/deploy.override.yml"
          # Some Compose releases serialize the false value as an empty bind object.
          jq -e --arg source "$root/play-service-account.json" '
            .services.billing.volumes | length == 1 and
            .[0].source == $source and .[0].target == "/run/secrets/google-play.json" and
            .[0].read_only == true and
            (.[0].bind | type == "object" and
                (if has("create_host_path") then .create_host_path == false else true end))
          ' "$root/resolved.json" >/dev/null
        fi
        test "$(readlink -f "$root/current")" = "$candidate"
        for file in runtime.env database.env bootstrap.env release-signing.pub.pem; do
          [[ "$(stat -c '%u:%a' "$root/$file")" == 0:600 ]]
        done
        [[ "$(stat -c '%u:%a' "$root")" == 0:700 ]]
        [[ "$(stat -c '%u:%a' "$candidate")" == 0:700 ]]
        if [[ "$service" == auth ]]; then
          [[ "$(stat -c '%u:%g:%a' "$candidate/keycloak/fullhouse-realm.json")" == 0:0:644 ]]
          [[ "$(stat -c '%a' "$candidate/keycloak")" == 700 ]]
          [[ "$(stat -c '%a' "$candidate/$compose")" == 600 ]]
          printf '{}\n' | cmp - "$candidate/keycloak/fullhouse-realm.json"
        fi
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
