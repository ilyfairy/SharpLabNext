#!/usr/bin/env bash
# Restores and builds the solution and the frontend on the host.
set -euo pipefail

configuration="Release"
skip_frontend=false
while (($# > 0)); do
    case "$1" in
        --configuration) configuration="${2:?--configuration requires a value}"; shift 2 ;;
        --skip-frontend) skip_frontend=true; shift ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

cd "$(dirname "${BASH_SOURCE[0]}")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

dotnet restore SharpLabNext.slnx --locked-mode
dotnet build SharpLabNext.slnx --configuration "$configuration" --no-restore
if [[ "$skip_frontend" == false ]]; then
    npm --prefix frontend ci --no-audit --no-fund
    npm --prefix frontend run lint
    npm --prefix frontend run build
fi
