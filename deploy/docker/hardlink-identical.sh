#!/bin/sh
# Replaces identical regular files under the given directories with hard links to a single copy.
# Wine prefixes for different .NET Framework releases share most of their files; the runtime root file
# system is read-only, so shared inodes cannot be modified through one prefix.
set -eu

find "$@" -type f -size +0 -print0 | xargs -0 sha256sum | sort | awk '
    /^\\/ { next }
    { hash = substr($0, 1, 64); path = substr($0, 67) }
    hash == previous { print first; print path; next }
    { previous = hash; first = path }
' | xargs -r -d '\n' -n 2 ln -f
