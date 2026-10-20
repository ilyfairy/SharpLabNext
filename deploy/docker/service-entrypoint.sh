#!/bin/bash
# bash, not sh: dash drops environment variables whose names contain '-', such as
# Services__LanguageWorkers__fsharp-stable__BaseAddress, before exec reaches dotnet.
set -eu

case "${SHARPLABNEXT_ASSEMBLY:-}" in
    *.dll) ;;
    *)
        echo "SHARPLABNEXT_ASSEMBLY must name a published .dll." >&2
        exit 64
        ;;
esac

exec dotnet "/app/${SHARPLABNEXT_ASSEMBLY}" "$@"
