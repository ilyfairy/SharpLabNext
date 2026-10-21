# syntax=docker/dockerfile:1.7
# Service and language-worker images (built by docker-bake.hcl).
# .NET content is published on the host by eng/publish.proj and arrives through the `publish` context; reference sets
# are materialized by eng/tools/reference-sets.cs and arrive through the `reference-sets` context. Only toolchains that
# are not NuGet packages (G#, DotCL, JSIL) are fetched or built here.
ARG ASPNET_IMAGE
ARG SDK_IMAGE
ARG MONO_IMAGE

FROM ${ASPNET_IMAGE} AS service
ARG PROJECT
ARG REFERENCE_SETS=""
ENV ASPNETCORE_URLS=http://+:8080 DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 HOME=/tmp SHARPLABNEXT_ASSEMBLY=${PROJECT}.dll
COPY --chmod=0555 deploy/docker/service-entrypoint.sh /usr/local/bin/sharplabnext-service
COPY --from=publish ${PROJECT}/ /app/
RUN --mount=from=reference-sets,target=/mnt/reference-sets <<EOF
set -eu
mkdir -p /reference-sets /var/lib/sharplabnext
for id in ${REFERENCE_SETS}; do cp -a "/mnt/reference-sets/${id}" /reference-sets/; done
chown 1654:1654 /var/lib/sharplabnext
EOF
WORKDIR /app
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/sharplabnext-service"]

# Roslyn.Stable configured for .NET Framework 4.8 artifacts.
FROM service AS worker-roslyn-netfx48
COPY deploy/docker/roslyn-netfx48-appsettings.json /app/appsettings.json

# G# compilers and language servers; paths match the worker's appsettings.json.
FROM ${SDK_IMAGE} AS gsharp
# Space-separated "version:commit:sha256" entries.
ARG GSHARP_TOOLCHAINS
RUN --mount=type=cache,id=sharplabnext-gsharp-nuget,target=/root/.nuget/packages <<EOF
set -eu
for toolchain in ${GSHARP_TOOLCHAINS}; do
    version="${toolchain%%:*}"; rest="${toolchain#*:}"; commit="${rest%%:*}"; sha256="${rest#*:}"
    curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/gsharp.tar.gz "https://codeload.github.com/DavidObando/gsharp/tar.gz/${commit}"
    echo "${sha256}  /tmp/gsharp.tar.gz" | sha256sum --check --strict
    rm -rf /src && mkdir /src && tar --extract --gzip --file /tmp/gsharp.tar.gz --directory /src --strip-components=1
    properties="/p:UseAppHost=false /p:ContinuousIntegrationBuild=true /p:SourceRevisionId=${commit} /p:Version=${version}"
    dotnet publish /src/src/Compiler/Compiler.csproj --configfile /src/nuget.config -c Release -o "/opt/gsharp/${version}/compiler" ${properties}
    dotnet publish /src/src/LanguageServer/LanguageServer.csproj --configfile /src/nuget.config -c Release -o "/opt/gsharp/${version}/language-server" ${properties}
    cp /src/LICENSE "/opt/gsharp/${version}/GSharp-LICENSE.txt"
    test -s "/opt/gsharp/${version}/compiler/gsc.dll" && test -s "/opt/gsharp/${version}/language-server/GSharp.LanguageServer.dll"
done
EOF

FROM service AS worker-gsharp
COPY --from=gsharp /opt/gsharp/ /opt/gsharp/

# DotCL runtime payloads for Linux and Windows; paths match the worker's appsettings.json.
FROM ${SDK_IMAGE} AS dotcl
ARG DOTCL_VERSION
ARG DOTCL_LINUX_SHA512
ARG DOTCL_WINDOWS_SHA512
COPY eng/tools/extract-zip.cs /tools/extract-zip.cs
RUN <<EOF
set -eu
fetch() {
    curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output "/tmp/$1.nupkg" "https://api.nuget.org/v3-flatcontainer/dotcl.$1/${DOTCL_VERSION}/dotcl.$1.${DOTCL_VERSION}.nupkg"
    echo "$2  /tmp/$1.nupkg" | sha512sum --check --strict
    dotnet run /tools/extract-zip.cs -- "/tmp/$1.nupkg" "/tmp/$1"
}
fetch linux-x64 "${DOTCL_LINUX_SHA512}"
fetch win-x64 "${DOTCL_WINDOWS_SHA512}"
mkdir -p /opt/dotcl/win-x64
for file in runtime runtime.dll runtime.deps.json runtime.runtimeconfig.json DotCL.Runtime.dll dotcl.core; do cp "/tmp/linux-x64/tools/net10.0/linux-x64/${file}" /opt/dotcl/; done
for file in runtime.dll runtime.deps.json runtime.runtimeconfig.json DotCL.Runtime.dll dotcl.core; do cp "/tmp/win-x64/tools/net10.0/win-x64/${file}" /opt/dotcl/win-x64/; done
chmod -R a-w /opt/dotcl && chmod 0555 /opt/dotcl/runtime
EOF
COPY deploy/security/licenses/dotcl-MIT.txt /opt/dotcl/DotCL-MIT.txt

FROM service AS worker-lisp
COPY --from=dotcl /opt/dotcl/ /app/dotcl/
COPY deploy/security/licenses/dotcl-MIT.txt /licenses/DotCL-MIT.txt
COPY THIRD-PARTY-NOTICES.md /licenses/SharpLabNext-THIRD-PARTY-NOTICES.md

# JSIL compiler built with Mono's xbuild from pinned sources; it runs under a minimal Mono copied into the worker.
FROM ${SDK_IMAGE} AS jsil-source
# Space-separated "directory:repository:commit:sha256" entries; the first one is the JSIL root.
ARG JSIL_SOURCES
COPY eng/patches/jsil/0001-fix-mono-linux-path-handling.patch /tmp/jsil.patch
WORKDIR /jsil
RUN <<EOF
set -eu
for source in ${JSIL_SOURCES}; do
    directory="${source%%:*}"; rest="${source#*:}"; repository="${rest%%:*}"; rest="${rest#*:}"; commit="${rest%%:*}"; sha256="${rest#*:}"
    curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/source.tar.gz "https://codeload.github.com/${repository}/tar.gz/${commit}"
    echo "${sha256}  /tmp/source.tar.gz" | sha256sum --check --strict
    mkdir -p "${directory}" && tar --extract --gzip --file /tmp/source.tar.gz --directory "${directory}" --strip-components=1
done
git apply /tmp/jsil.patch
EOF

FROM ${MONO_IMAGE} AS jsil
COPY --from=jsil-source /jsil/ /jsil/
WORKDIR /jsil
RUN <<EOF
set -eu
xbuild Compiler/Compiler.csproj /property:Configuration=Release /property:Platform=AnyCPU /verbosity:minimal
mkdir -p /opt/jsil/licenses && cp -a bin/. /opt/jsil/
cp LICENSE /opt/jsil/licenses/JSIL-MIT.txt
cp Upstream/ILSpy/README.txt /opt/jsil/licenses/ILSpy-MIT.txt
cp Upstream/ILSpy/NRefactory/doc/license.txt /opt/jsil/licenses/NRefactory-MIT.txt
cp Upstream/ILSpy/cecil/LICENSE.md /opt/jsil/licenses/Mono-Cecil-MIT.txt
cp /usr/share/doc/mono-runtime-sgen/copyright /opt/jsil/licenses/Mono-runtime-sgen-copyright.txt
cp /usr/share/doc/mono-runtime-common/copyright /opt/jsil/licenses/Mono-runtime-common-copyright.txt
cp /usr/share/doc/libgssapi-krb5-2/copyright /opt/jsil/licenses/MIT-Kerberos-copyright.txt
cp /usr/share/doc/libkeyutils1/copyright /opt/jsil/licenses/keyutils-copyright.txt
cp /usr/share/common-licenses/LGPL-2 /opt/jsil/licenses/LGPL-2.0.txt
mono /opt/jsil/JSILc.AnyCPU.exe 2>&1 | grep --fixed-strings --quiet 'JSILc v'
EOF

FROM service AS worker-artifacts-jsil
COPY --from=jsil /opt/jsil/ /opt/jsil/
COPY --from=jsil /usr/bin/mono-sgen /usr/bin/mono-sgen
COPY --from=jsil /usr/lib/mono/4.5/ /usr/lib/mono/4.5/
COPY --from=jsil /usr/lib/mono/gac/ /usr/lib/mono/gac/
COPY --from=jsil /usr/lib/libMonoPosixHelper.so /usr/lib/libmono-native.so.0.0.0 /usr/lib/libmono-btls-shared.so /usr/lib/
COPY --from=jsil /usr/lib/x86_64-linux-gnu/libgssapi_krb5.so.2* /usr/lib/x86_64-linux-gnu/libkrb5.so.3* /usr/lib/x86_64-linux-gnu/libk5crypto.so.3* /usr/lib/x86_64-linux-gnu/libkrb5support.so.0* /usr/lib/x86_64-linux-gnu/
COPY --from=jsil /lib/x86_64-linux-gnu/libkeyutils.so.1* /lib/x86_64-linux-gnu/
COPY --from=jsil /etc/mono/ /etc/mono/
USER 0:0
RUN ln -s mono-sgen /usr/bin/mono && ln -s libmono-native.so.0.0.0 /usr/lib/libmono-native.so && mono --version | grep --quiet '6.12.0.182' && ! ldd /usr/lib/libmono-native.so.0.0.0 | grep --quiet 'not found'
USER 1654:1654

FROM service AS worker-artifacts-default
COPY --from=jsharp-reference-set / /reference-sets/jsharp20-ref/
