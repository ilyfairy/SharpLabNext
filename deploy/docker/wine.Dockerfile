# syntax=docker/dockerfile:1.7
# Wine runtime-job images, built by docker-bake.hcl:
#   wine-coreclr  Windows .NET (5 and later) under Wine, one image per version
#   netfx-prefix  intermediate: one .NET Framework release installed into its own Wine prefix
#   netfx         every .NET Framework release (2.0 .. 4.8), prefix per release under /opt/wine-netfx/<id>
# Helpers are published on the host (eng/publish.proj) and arrive through the `publish` context.
ARG RUNTIME_DEPS_IMAGE
ARG SDK_IMAGE
ARG ASPNET_IMAGE

FROM ${ASPNET_IMAGE} AS aspnet

# 64-bit Wine from a dated Ubuntu snapshot, so every rebuild resolves the same packages.
FROM ${RUNTIME_DEPS_IMAGE} AS wine
ARG UBUNTU_SNAPSHOT
ARG WINE_VERSION
ENV WINEARCH=win64 WINEDEBUG=-all WINELOADER=/usr/lib/wine/wine64 WINESERVER=/usr/lib/wine/wineserver64 \
    DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 HOME=/tmp
RUN <<EOF
set -eu
cat > /etc/apt/sources.list.d/ubuntu.sources <<SOURCES
Types: deb
URIs: https://snapshot.ubuntu.com/ubuntu/${UBUNTU_SNAPSHOT}/
Suites: noble noble-updates noble-security
Components: main universe
Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg
SOURCES
# The snapshot service refuses connections for a while under a cold build's parallel load; every later stage inherits this.
echo 'Acquire::Retries "10";' > /etc/apt/apt.conf.d/80-retries
apt-get update
apt-get install -y --no-install-recommends "wine=${WINE_VERSION}" "wine64=${WINE_VERSION}" "fonts-wine=${WINE_VERSION}"
rm -rf /var/lib/apt/lists/* /usr/lib/x86_64-linux-gnu/wine/i386-windows
mkdir -p /workspace /opt/sharplabnext
EOF
COPY --chmod=0555 deploy/docker/runtime-entrypoint.sh /opt/sharplabnext/runtime-entrypoint.sh
WORKDIR /workspace
ENTRYPOINT ["/opt/sharplabnext/runtime-entrypoint.sh"]

# Build-only: an X server for wineboot and the installers.
FROM wine AS wine-build
RUN apt-get update && apt-get install -y --no-install-recommends xvfb xauth && rm -rf /var/lib/apt/lists/*

FROM wine-build AS wine-dotnet-prefix
ENV WINEPREFIX=/opt/wine-dotnet
RUN xvfb-run -a wineboot-stable --init && "${WINESERVER}" -w && grep --quiet '^#arch=win64' /opt/wine-dotnet/system.reg

FROM ${SDK_IMAGE} AS wine-coreclr-download
ARG DOTNET_WINDOWS_URL
ARG DOTNET_WINDOWS_SHA512
COPY eng/tools/extract-zip.cs /tools/extract-zip.cs
RUN <<EOF
set -eu
curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/runtime.zip "${DOTNET_WINDOWS_URL}"
echo "${DOTNET_WINDOWS_SHA512}  /tmp/runtime.zip" | sha512sum --check --strict
dotnet run /tools/extract-zip.cs -- /tmp/runtime.zip /runtime
test -f /runtime/dotnet.exe
EOF

FROM wine AS wine-coreclr
ARG DOTNET_VERSION
ENV WINEPREFIX=/opt/wine-dotnet SHARPLABNEXT_CAPTURE_DIRECTORY="Z:\\tmp" SHARPLABNEXT_PREPARE_WINE_XDG_RUNTIME_DIR=1
# The prefix belongs to the job user: Wine refuses a prefix owned by someone else.
COPY --from=wine-dotnet-prefix --chown=1654:1654 /opt/wine-dotnet/ /opt/wine-dotnet/
COPY --from=wine-coreclr-download --chown=1654:1654 /runtime/ /opt/wine-dotnet/drive_c/dotnet/
COPY --from=publish SharpLabNext.LegacyJitInspector/ /opt/sharplabnext/
RUN <<EOF
set -eu
echo "${DOTNET_VERSION}" > /opt/sharplabnext/runtime-version.txt && chmod 0444 /opt/sharplabnext/runtime-version.txt
mkdir -p /run/user && ln -s /tmp/sharplabnext-wine-runtime-1654 /run/user/1654
chown 1654:1654 /workspace
EOF
USER 1654:1654
RUN <<EOF
set -eu
mkdir -p /workspace/.sharplabnext && touch /workspace/.sharplabnext/ready
/opt/sharplabnext/runtime-entrypoint.sh /usr/lib/wine/wine64 'Z:\opt\wine-dotnet\drive_c\dotnet\dotnet.exe' --list-runtimes | grep --quiet "Microsoft.NETCore.App ${DOTNET_VERSION} "
rm -rf /workspace/.sharplabnext
EOF

# Build-only: 32-bit Wine and winetricks, which the Microsoft installers need.
FROM wine-build AS netfx-installer
ARG WINE_VERSION
ARG WINETRICKS_VERSION
ENV WINE=/usr/lib/wine/wine
COPY deploy/docker/certificates/ /usr/local/share/ca-certificates/
COPY --chmod=0555 deploy/docker/netfx-install.sh /usr/local/bin/netfx-install
COPY deploy/docker/wine-netfx-framework-preflight.sh /usr/local/bin/wine-netfx-framework-preflight
RUN <<EOF
set -eu
dpkg --add-architecture i386
apt-get update
apt-get install -y --no-install-recommends "wine32:i386=${WINE_VERSION}" "winetricks=${WINETRICKS_VERSION}" cabextract unzip curl ca-certificates
update-ca-certificates
rm -rf /var/lib/apt/lists/*
EOF

# The pinned Microsoft installers, as space-separated "path url sha256" triples.
FROM ${SDK_IMAGE} AS netfx-downloads
ARG NETFX_DOWNLOADS
RUN <<EOF
set -eu
set -- ${NETFX_DOWNLOADS}
while [ "$#" -gt 0 ]; do
    mkdir -p "/downloads/$(dirname "$1")"
    curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output "/downloads/$1" "$2"
    echo "$3  /downloads/$1" | sha256sum --check --strict
    shift 3
done
EOF

# One release per prefix: 4.5 .. 4.8 upgrade CLR 4 in place, so each needs its own prefix to keep its exact version.
FROM netfx-installer AS netfx-prefix
ARG NETFX_VERSION
ARG NETFX_VERB
ARG NETFX_INSTALLER=""
RUN --mount=from=netfx-downloads,source=/downloads,target=/downloads --mount=from=netfx-payloads,target=/payloads \
    netfx-install /opt/prefix "${NETFX_VERSION}" "${NETFX_VERB}" ${NETFX_INSTALLER}

FROM wine AS netfx
ARG ACCEPT_MICROSOFT_LICENSES
ENV TEMP="Z:\\tmp" TMP="Z:\\tmp" SHARPLABNEXT_CAPTURE_DIRECTORY="Z:\\tmp"
# WineRunner and the JIT capture run on the .NET control runtime of the ASP.NET image.
COPY --from=aspnet /usr/share/dotnet/ /usr/share/dotnet/
COPY --from=publish SharpLabNext.TargetRuntimeRunner/ SharpLabNext.DesktopClrJitInspector/ SharpLabNext.WineRunner/net10.0/ /opt/sharplabnext/
COPY --chmod=0555 deploy/docker/hardlink-identical.sh /usr/local/bin/hardlink-identical
# One mount per versions.json netfx row; each is that row's netfx-prefix target.
RUN --mount=from=netfx20,source=/opt/prefix,target=/mnt/prefixes/netfx20 \
    --mount=from=netfx30,source=/opt/prefix,target=/mnt/prefixes/netfx30 \
    --mount=from=netfx35,source=/opt/prefix,target=/mnt/prefixes/netfx35 \
    --mount=from=netfx40,source=/opt/prefix,target=/mnt/prefixes/netfx40 \
    --mount=from=netfx45,source=/opt/prefix,target=/mnt/prefixes/netfx45 \
    --mount=from=netfx451,source=/opt/prefix,target=/mnt/prefixes/netfx451 \
    --mount=from=netfx452,source=/opt/prefix,target=/mnt/prefixes/netfx452 \
    --mount=from=netfx46,source=/opt/prefix,target=/mnt/prefixes/netfx46 \
    --mount=from=netfx461,source=/opt/prefix,target=/mnt/prefixes/netfx461 \
    --mount=from=netfx462,source=/opt/prefix,target=/mnt/prefixes/netfx462 \
    --mount=from=netfx47,source=/opt/prefix,target=/mnt/prefixes/netfx47 \
    --mount=from=netfx471,source=/opt/prefix,target=/mnt/prefixes/netfx471 \
    --mount=from=netfx472,source=/opt/prefix,target=/mnt/prefixes/netfx472 \
    --mount=from=netfx48,source=/opt/prefix,target=/mnt/prefixes/netfx48 <<EOF
set -eu
# The prefixes contain the Microsoft .NET Framework redistributables.
test "${ACCEPT_MICROSOFT_LICENSES}" = yes
mkdir -p /opt/wine-netfx /opt/sharplabnext/control-dotnet
cp -a /mnt/prefixes/. /opt/wine-netfx/
ln -s /usr/share/dotnet/dotnet /opt/sharplabnext/control-dotnet/dotnet
# Prove a CLR 2 and a CLR 4 prefix can run the helpers before their files are shared.
for id in netfx20 netfx48; do
    WINEPREFIX="/opt/wine-netfx/${id}" /usr/lib/wine/wine64 'Z:\opt\sharplabnext\SharpLabNext.TargetRuntimeRunner.exe' self-test
    WINEPREFIX="/opt/wine-netfx/${id}" "${WINESERVER}" -w
done
cp /opt/sharplabnext/SharpLabNext.DesktopClrJitInspector.exe* /workspace/
frames="$(WINEPREFIX=/opt/wine-netfx/netfx48 /usr/share/dotnet/dotnet /opt/sharplabnext/SharpLabNext.WineRunner.dll desktop-jit /workspace/SharpLabNext.DesktopClrJitInspector.exe WindowsAbi)"
test "$(printf '%s\n' "${frames}" | grep --count .)" -eq 3
printf '%s\n' "${frames}" | sed -n 1p | base64 -d | grep --quiet --text rcx
rm -f /workspace/SharpLabNext.DesktopClrJitInspector.exe*
WINEPREFIX=/opt/wine-netfx/netfx48 "${WINESERVER}" -w
hardlink-identical /opt/wine-netfx
EOF

# Visual J# 2.0 SE, installed over the .NET Framework 3.5 prefix (the netfx35 netfx-prefix target).
FROM netfx-installer AS jsharp-prefix
ARG ACCEPT_MICROSOFT_LICENSES
ARG JSHARP_REDIST_SHA256
RUN --mount=from=netfx35,source=/opt/prefix,target=/mnt/netfx35 --mount=from=jsharp-payloads,target=/payloads <<EOF2
set -eu
test "${ACCEPT_MICROSOFT_LICENSES}" = yes
echo "${JSHARP_REDIST_SHA256}  /payloads/vjredist64.exe" | sha256sum --check --strict
cp -a /mnt/netfx35 /opt/wine-jsharp20
cabextract -q -d /tmp/vjredist /payloads/vjredist64.exe
cd /tmp/vjredist && WINEPREFIX=/opt/wine-jsharp20 timeout --signal=KILL 600 xvfb-run -a wine-stable install.exe /q
WINEPREFIX=/opt/wine-jsharp20 "${WINESERVER}" -w
framework=/opt/wine-jsharp20/drive_c/windows/Microsoft.NET/Framework64/v2.0.50727
for file in vjc.exe vjc.exe.config vjsc.dll vjslib.dll vjscor.dll vjsnativ.dll; do test -s "${framework}/${file}"; done
find /opt/wine-jsharp20/drive_c/windows/temp /opt/wine-jsharp20/drive_c/users/root/Temp -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +
find /opt/wine-jsharp20/drive_c/windows/Microsoft.NET -type d -name SetupCache -prune -exec rm -rf -- {} +
mkdir -p /jsharp20-ref
cp "${framework}/mscorlib.dll" "${framework}/System.dll" "${framework}/vjslib.dll" "${framework}/vjscor.dll" /jsharp20-ref/
printf '{"id":"jsharp20-ref","targetFramework":"net20","version":"2.0"}\n' > /jsharp20-ref/reference-set.json
EOF2

# The J# 2.0 reference assemblies, also copied into the default artifact worker.
FROM scratch AS jsharp-reference-set
COPY --from=jsharp-prefix /jsharp20-ref/ /

FROM wine AS jsharp-base
ENV WINEPREFIX=/opt/wine-jsharp20 TEMP="Z:\\tmp" TMP="Z:\\tmp"
COPY --from=aspnet /usr/share/dotnet/ /usr/share/dotnet/
COPY --from=jsharp-prefix /opt/wine-jsharp20/ /opt/wine-jsharp20/
# Link the whole Framework directory: Wine looks for vjc.exe's DLLs (vjsc.dll ...) next to the path it was started from.
RUN ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet \
    && mkdir -p /opt/sharplabnext/control-dotnet \
    && ln -s /opt/wine-jsharp20/drive_c/windows/Microsoft.NET/Framework64/v2.0.50727 /opt/sharplabnext/jsharp20 \
    && ln -s /usr/share/dotnet/dotnet /opt/sharplabnext/control-dotnet/dotnet

FROM jsharp-base AS runtime-jsharp
COPY --from=publish SharpLabNext.WineRunner/net10.0/ /opt/sharplabnext/

# The J# compiler runs under Wine as root inside the worker, like the runtime jobs.
FROM jsharp-base AS worker-jsharp
ARG JSHARP_VERSION
ENV ASPNETCORE_URLS=http://+:8080 SHARPLABNEXT_ASSEMBLY=SharpLabNext.Worker.JSharp.dll Worker__CompilerVersion=${JSHARP_VERSION}
COPY --chmod=0555 deploy/docker/service-entrypoint.sh /usr/local/bin/sharplabnext-service
COPY --from=publish SharpLabNext.Worker.JSharp/ /app/
COPY --from=jsharp-reference-set / /reference-sets/jsharp20-ref/
WORKDIR /app
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/sharplabnext-service"]

# MSVC (via msvc-wine) and the .NET Framework 4.8 SDK for C++/CLI. vsdownload.py fetches the compiler from Microsoft
# under the Visual Studio Build Tools licence, which ACCEPT_MICROSOFT_LICENSES=yes accepts.
FROM netfx-installer AS cppcli-toolchain
ARG ACCEPT_MICROSOFT_LICENSES
ARG MSVC_WINE_COMMIT
ARG MSVC_WINE_SHA256
ARG VS_MANIFEST_URL
ARG VS_MANIFEST_SHA256
ARG DEVPACK_URL
ARG DEVPACK_SHA256
ARG MSVC_COMPONENTS
RUN apt-get update && apt-get install -y --no-install-recommends msitools python3 perl && rm -rf /var/lib/apt/lists/*
COPY deploy/docker/extract-netfx48-sdk.py /usr/local/bin/extract-netfx48-sdk.py
COPY --chmod=0555 deploy/docker/cppcli-netfx-env.sh /tmp/netfx-env.sh
RUN --mount=type=cache,id=sharplabnext-msvc-packages,target=/var/cache/msvc,sharing=locked --mount=from=netfx48,source=/opt/prefix,target=/mnt/netfx48 <<EOF2
set -eu
test "${ACCEPT_MICROSOFT_LICENSES}" = yes
cp -a /mnt/netfx48 /tmp/prefix
export WINEPREFIX=/tmp/prefix
fetch() {
    curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output "$1" "$2"
    echo "$3  $1" | sha256sum --check --strict
}
fetch /tmp/msvc-wine.tar.gz "https://codeload.github.com/mstorsjo/msvc-wine/tar.gz/${MSVC_WINE_COMMIT}" "${MSVC_WINE_SHA256}"
fetch /tmp/VisualStudio.vsman "${VS_MANIFEST_URL}" "${VS_MANIFEST_SHA256}"
fetch /tmp/devpack.exe "${DEVPACK_URL}" "${DEVPACK_SHA256}"
mkdir /tmp/msvc-wine && tar --extract --gzip --file /tmp/msvc-wine.tar.gz --directory /tmp/msvc-wine --strip-components=1
# The distribution names its launcher wine-stable.
sed -i 's/command -v wine64 || command -v wine || false/command -v wine-stable || command -v wine64 || command -v wine || false/' /tmp/msvc-wine/wrappers/wine-msvc.sh
PYTHONUNBUFFERED=1 python3 /tmp/msvc-wine/vsdownload.py --accept-license --manifest /tmp/VisualStudio.vsman --cache /var/cache/msvc --dest /opt/msvc \
    --architecture x64 --host-arch x64 --language en --skip-patch ${MSVC_COMPONENTS}
xvfb-run -a /tmp/msvc-wine/install.sh /opt/msvc
cabextract -q -d /tmp/devpack /tmp/devpack.exe
python3 /usr/local/bin/extract-netfx48-sdk.py --bundle-root /tmp/devpack --output /tmp/netfxsdk-payloads
msiextract -C /tmp/netfxsdk /tmp/netfxsdk-payloads/sdk_tools48.msi > /dev/null
mscoree="$(find /tmp/netfxsdk -type f -iname mscoree.lib | grep -i '/netfxsdk/4.8/lib/um/x64/mscoree.lib$' | head -n 1)"
mkdir /opt/netfxsdk && cp -a "$(dirname "$(dirname "$(dirname "$(dirname "${mscoree}")")")")/." /opt/netfxsdk/
install -m 0555 /tmp/netfx-env.sh /opt/msvc/netfx-env.sh
find /opt/msvc/bin -mindepth 2 -maxdepth 2 -type f -name msvcenv.sh -exec sh -c 'printf "\n. /opt/msvc/netfx-env.sh\n" >> "$1"' sh {} \;
rm -rf /tmp/prefix /tmp/msvc-wine* /tmp/devpack* /tmp/netfxsdk* /tmp/VisualStudio.vsman
EOF2

# The worker sends each build to a Runtime Supervisor compiler container of this image, where cl.exe runs under Wine as
# root (all capabilities dropped, no network, no service secrets) against the .NET Framework 4.8 prefix. Its drives only
# reach what a build needs: Z: is a view holding opt/msvc and opt/netfxsdk (the paths msvc-wine writes as z:\opt\...),
# M: holds the compiler binaries and D: is the job root.
FROM wine AS worker-cppcli
ARG CPPCLI_COMPILER_VERSION
ENV WINEPREFIX=/opt/wine-dotnet ASPNETCORE_URLS=http://+:8080 SHARPLABNEXT_ASSEMBLY=SharpLabNext.Worker.CppCli.dll Worker__CompilerVersion=${CPPCLI_COMPILER_VERSION} Worker__WorkRoot=/tmp/sharplabnext-cppcli
COPY --from=aspnet /usr/share/dotnet/ /usr/share/dotnet/
COPY --from=netfx48 /opt/prefix/ /opt/wine-dotnet/
COPY --from=cppcli-toolchain /opt/msvc/ /opt/msvc/
COPY --from=cppcli-toolchain /opt/netfxsdk/ /opt/netfxsdk/
COPY --chmod=0555 deploy/docker/service-entrypoint.sh /usr/local/bin/sharplabnext-service
COPY --from=publish SharpLabNext.Worker.CppCli/ /app/
RUN <<EOF2
set -eu
ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet
mkdir -p /opt/wine-view/opt
ln -s /opt/msvc /opt/wine-view/opt/msvc
ln -s /opt/netfxsdk /opt/wine-view/opt/netfxsdk
ln -sfn /opt/wine-view "${WINEPREFIX}/dosdevices/z:"
ln -s /opt/msvc "${WINEPREFIX}/dosdevices/m:"
ln -s "${Worker__WorkRoot}" "${WINEPREFIX}/dosdevices/d:"
test "$(ls "${WINEPREFIX}/dosdevices")" = "$(printf 'c:\nd:\nm:\nz:')"
mkdir -p "${Worker__WorkRoot}/probe" && cd "${Worker__WorkRoot}/probe"
printf '#using <mscorlib.dll>\nusing namespace System;\nint main() { Console::WriteLine("SharpLabNext C++/CLI"); return 0; }\n' > probe.cpp
WINE_MSVC_RAW_STDOUT=1 timeout --signal=KILL 180 /opt/msvc/bin/x64/cl /nologo /EHa /clr /MD /O2 /Z7 /utf-8 probe.cpp /Feprobe.exe /link /Brepro
test -s probe.exe
"${WINESERVER}" -w
cd / && rm -rf "${Worker__WorkRoot}"
EOF2
WORKDIR /app
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/sharplabnext-service"]
