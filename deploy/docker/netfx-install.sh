#!/bin/sh
# Installs one .NET Framework release into a new 64-bit Wine prefix and verifies its exact identity.
# Usage: netfx-install.sh PREFIX VERSION WINETRICKS_VERB [INSTALLER ARGUMENT...]
# The winetricks cache is pre-seeded from /payloads (vendored NetFx64.exe) and /downloads (pinned Microsoft
# installers), so the pinned copies win over whatever the upstream URLs serve today. INSTALLER names a file in
# /downloads that runs after the verb (for releases winetricks lacks, such as 4.5.1 and 4.7).
set -eu

prefix=$1 version=$2 verb=$3
shift 3

cache=/tmp/winetricks-cache
mkdir -p "${cache}/dotnet20" "${cache}/dotnet35sp1"
cp /payloads/NetFx64.exe "${cache}/dotnet20/NetFx64.exe"
cp /downloads/dotnet35sp1/dotnetfx35.exe "${cache}/dotnet35sp1/dotnetfx35.exe"

export WINEPREFIX="${prefix}" W_CACHE="${cache}"
install() {
    rm -rf "${prefix}"
    timeout --signal=KILL 1800 xvfb-run -a winetricks --optout --unattended "${verb}" || return 1
    "${WINESERVER}" -w
    if [ "$#" -gt 0 ]; then
        installer=$1
        shift
        WINEDLLOVERRIDES=fusion=b timeout --signal=KILL 1200 xvfb-run -a wine-stable "/downloads/${installer}" "$@" || return 1
        "${WINESERVER}" -w
    fi
}
# The Microsoft installers occasionally hang under Wine (4.5.2 did once); retry once in a new prefix.
if ! install "$@"; then
    "${WINESERVER}" -k || true
    echo "Retrying the .NET Framework ${version} installation in a new prefix." >&2
    install "$@"
fi

# NGen services would start background compilation under Wine; disable them.
case "${version}" in
    2.0|3.0|3.5) clr=v2.0.50727 ;;
    *) clr=v4.0.30319 ;;
esac
for architecture in 32 64; do
    timeout --signal=KILL 60 /usr/lib/wine/wine64 reg.exe add "HKLM\\System\\CurrentControlSet\\Services\\clr_optimization_${clr}_${architecture}" /v Start /t REG_DWORD /d 4 /f
done
"${WINESERVER}" -k || true
"${WINESERVER}" -w

for temporary in "${prefix}/drive_c/windows/temp" "${prefix}/drive_c/users/root/Temp"; do
    if [ -d "${temporary}" ]; then find "${temporary}" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; fi
done
find "${prefix}/drive_c/windows/Microsoft.NET" -type d -name SetupCache -prune -exec rm -rf -- {} +
find "${prefix}" -type f \( -iname 'dotnetfx*.exe' -o -iname 'netfx*.exe' -o -iname 'ndp*.exe' \) -delete
rm -rf "${cache}"

sh /usr/local/bin/wine-netfx-framework-preflight "${prefix}" "${version}"
