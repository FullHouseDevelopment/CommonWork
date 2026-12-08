#!/usr/bin/env bash
# Disposable heavy/forced CI only. Synthetic tag/identity, no Git tag created.
set -euo pipefail
shared="$(realpath "$1")"
source_dir="$(realpath "$2")"
repo="${GH_REPO##*/}"
[[ "$repo" == FullHouse.Billing || "$repo" == FullHouse.Auth ]]
cd "$source_dir"
export SOURCE_SHA="$(git rev-parse HEAD)"
tag=v0.0.0
# No publication; the synthetic tag object is explicitly only a fixture.
obj="$(printf '0%.0s' {1..40})"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
tool="$shared/tools/Release/Release.csproj"
dotnet build "$tool" --configuration Release
helper="$shared/tools/Deployment/bin/Release/net10.0/FullHouse.Deployment"
profile="$("$helper" profile "$repo")"
mapfile -t paths < <(jq -er '.archivePaths[]' <<< "$profile")
(( ${#paths[@]} > 0 ))
git archive --format=tar --prefix="$repo/" "$SOURCE_SHA" -- "${paths[@]}" | gzip -n > "$out/$repo-$tag-deployment.tar.gz"
export COMMONWORK_IMAGE_LIBRARY="$shared/deploy/image-library.sh"
bash .github/deploy/build-images.sh "$out" "$tag"
printf 'tag=%s\ncommit=%s\ntag_object=%s\nservice_only=true\n' "$tag" "$SOURCE_SHA" "$obj" > "$out/release-identity.txt"
export LC_ALL=C
(cd "$out" && sha256sum -- * > SHA256SUMS.tmp && mv SHA256SUMS.tmp SHA256SUMS)
dotnet run --project "$tool" --configuration Release --no-build --no-launch-profile -- verify "$out" "$tag" "$SOURCE_SHA" "$obj" true
sudo bash "$shared/deploy/rehearse-bundle.sh" "$shared" "$source_dir" "$out" "$repo" "$tag" "$SOURCE_SHA" "$obj"
