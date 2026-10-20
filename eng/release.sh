#!/usr/bin/env bash
# Builds and tests on the host, builds every image with docker-bake.hcl, and writes a deployable release
# (compose.yaml, .env with pinned image IDs, runtime-profiles/) to artifacts/release/<tag>.
set -euo pipefail

tag=""
image_prefix="sharplabnext"
accept_microsoft_licenses=false
skip_tests=false
while (($# > 0)); do
    case "$1" in
        --tag) tag="${2:?--tag requires a value}"; shift 2 ;;
        --image-prefix) image_prefix="${2:?--image-prefix requires a value}"; shift 2 ;;
        --accept-microsoft-licenses) accept_microsoft_licenses=true; shift ;;
        --skip-tests) skip_tests=true; shift ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done
if [[ "$accept_microsoft_licenses" != true ]]; then
    echo "--accept-microsoft-licenses is required: the images contain Microsoft .NET Framework, Visual J# and MSVC payloads." >&2
    exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
if [[ -z "$tag" ]]; then tag="$(date +%Y%m%d)-$(git rev-parse --short=12 HEAD)"; fi
bash eng/build.sh --configuration Release
if [[ "$skip_tests" == false ]]; then bash eng/test.sh --configuration Release --skip-build; fi

rm -rf "$root/artifacts/publish"
dotnet msbuild eng/publish.proj -nologo -p:Configuration=Release
dotnet run eng/tools/reference-sets.cs -- profiles/versions.json src/RuntimeApi/SharpLabNext.Runtime/bin/Release/netstandard2.1/SharpLab.Runtime.dll artifacts/reference-sets artifacts/downloads

# Bake reads versions.json as the V variable.
printf '{"variable":{"V":{"default":%s}}}' "$(cat profiles/versions.json)" > artifacts/versions.bake.json
PREFIX="$image_prefix" TAG="$tag" ACCEPT_MICROSOFT_LICENSES=yes docker buildx bake -f docker-bake.hcl -f artifacts/versions.bake.json -f profiles/generated/workers.bake.json

dotnet run eng/tools/write-release.cs -- "$root" "$image_prefix" "$tag" "artifacts/release/$tag"
