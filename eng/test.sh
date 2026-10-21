#!/usr/bin/env bash
# Builds (unless --skip-build), materializes the reference sets the tests compile against, and runs all tests.
# --e2e-base-url additionally runs the end-to-end checks against a running deployment.
set -euo pipefail

configuration="Release"
skip_build=false
skip_frontend=false
e2e_base_url=""
while (($# > 0)); do
    case "$1" in
        --configuration) configuration="${2:?--configuration requires a value}"; shift 2 ;;
        --skip-build) skip_build=true; shift ;;
        --skip-frontend) skip_frontend=true; shift ;;
        --e2e-base-url) e2e_base_url="${2:?--e2e-base-url requires a value}"; shift 2 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

cd "$(dirname "${BASH_SOURCE[0]}")/.."
if [[ "$skip_build" == false ]]; then
    if [[ "$skip_frontend" == true ]]; then bash eng/build.sh --configuration "$configuration" --skip-frontend; else bash eng/build.sh --configuration "$configuration"; fi
fi

runtime_api="src/RuntimeApi/SharpLabNext.Runtime/bin/$configuration/netstandard2.1/SharpLab.Runtime.dll"
dotnet run eng/tools/reference-sets.cs -- profiles/versions.json "$runtime_api" artifacts/reference-sets artifacts/downloads
dotnet run eng/tools/gsharp-tools.cs -- profiles/versions.json artifacts/downloads artifacts/source-cache
dotnet test SharpLabNext.slnx --configuration "$configuration" --no-build
if [[ "$skip_frontend" == false ]]; then npm --prefix frontend run test --if-present; fi

if [[ -n "$e2e_base_url" ]]; then
    dotnet run eng/smoke/gateway-compose.cs -- "$e2e_base_url" --full
    dotnet run eng/smoke/gateway-compose.cs -- "$e2e_base_url" --security
    dotnet run eng/smoke/runtime-failures.cs -- "$e2e_base_url"
    if [[ "$skip_frontend" == false ]]; then
        SHARPLABNEXT_E2E_BASE_URL="$e2e_base_url" npm --prefix frontend run test:e2e
    fi
fi
