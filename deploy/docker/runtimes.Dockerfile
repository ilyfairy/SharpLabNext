# syntax=docker/dockerfile:1.7
# Linux runtime-job images (one-shot containers that execute user code), built by docker-bake.hcl:
#   coreclr          every .NET Core / .NET version (2.0 .. 11), from the official runtime tarball
#   coreclr-checked  + a checked libclrjit.so built from the runtime's own commit (.NET 6 .. 9, JIT disassembly)
#   coreclr-profiler + the native JIT profiler and modern Runner/JitInspector helpers (.NET 10+)
#   mono             Mono 6.12 with the net20 TargetRuntimeRunner
# Helpers are published on the host (eng/publish.proj) and arrive through the `publish` context.
ARG SDK_IMAGE
ARG ASPNET_IMAGE
ARG NATIVE_BUILD_IMAGE
ARG MONO_IMAGE
ARG RUNTIME_DEPS_IMAGE
# The per-version Linux base (versions.json dotnet[].linux.baseImage).
ARG BASE_IMAGE=${RUNTIME_DEPS_IMAGE}
ARG CHECKED_JIT_BUILDER=${NATIVE_BUILD_IMAGE}

FROM ${SDK_IMAGE} AS runtime-download
ARG DOTNET_VERSION
ARG DOTNET_COMMIT
ARG DOTNET_URL
ARG DOTNET_SHA512
COPY --chmod=0555 deploy/docker/verify-linux-coreclr-runtime.sh /usr/local/bin/verify-linux-coreclr-runtime
RUN <<EOF
set -eu
curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/runtime.tar.gz "${DOTNET_URL}"
echo "${DOTNET_SHA512}  /tmp/runtime.tar.gz" | sha512sum --check --strict
mkdir /runtime && tar --extract --gzip --file /tmp/runtime.tar.gz --directory /runtime
EOF

FROM ${BASE_IMAGE} AS coreclr
ARG DOTNET_VERSION
ARG DOTNET_COMMIT
# Whether the netstandard2.1 SharpLab.Runtime.dll applies (.NET Core 3.0 and later).
ARG RUNTIME_API=true
ENV DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_ROLL_FORWARD=Major HOME=/tmp
COPY --from=runtime-download /runtime/ /opt/sharplabnext/target-dotnet/
COPY --from=runtime-download /usr/local/bin/verify-linux-coreclr-runtime /usr/local/bin/verify-linux-coreclr-runtime
COPY --chmod=0555 deploy/docker/runtime-entrypoint.sh /opt/sharplabnext/runtime-entrypoint.sh
COPY --from=publish SharpLabNext.LegacyJitInspector/ /opt/sharplabnext/
COPY --from=publish SharpLabNext.CheckedJitBridge/ /opt/sharplabnext/
RUN --mount=from=publish,source=SharpLabNext.Runtime/netstandard2.1,target=/mnt/runtime-api <<EOF
set -eu
rm -rf /usr/share/dotnet /usr/bin/dotnet
if [ "${RUNTIME_API}" = true ]; then install -m 0444 /mnt/runtime-api/SharpLab.Runtime.dll /opt/sharplabnext/; fi
echo "${DOTNET_VERSION}" > /opt/sharplabnext/runtime-version.txt && chmod 0444 /opt/sharplabnext/runtime-version.txt
verify-linux-coreclr-runtime /opt/sharplabnext/target-dotnet "${DOTNET_VERSION}" "${DOTNET_COMMIT}" "${DOTNET_COMMIT}"
rm /usr/local/bin/verify-linux-coreclr-runtime
mkdir -p /workspace && chown 1654:1654 /workspace
EOF
WORKDIR /workspace
USER 1654:1654
ENTRYPOINT ["/opt/sharplabnext/runtime-entrypoint.sh"]
CMD ["/opt/sharplabnext/target-dotnet/dotnet", "--info"]

# A checked JIT compiled from the runtime's own commit; it prints disassembly through DOTNET_JitDisasm.
FROM ${CHECKED_JIT_BUILDER} AS checked-jit
# The Ubuntu 20.04 builders ship a curl without --retry-all-errors.
ARG DOTNET_COMMIT
ARG CHECKED_JIT_SOURCE_SHA512
ARG CHECKED_JIT_FLAGS=""
ARG BOOTSTRAP_SDK_URL=""
ARG BOOTSTRAP_SDK_SHA512=""
RUN <<EOF
set -eu
curl --fail --location --retry 5 --proto '=https' --output /tmp/source.tar.gz "https://github.com/dotnet/runtime/archive/${DOTNET_COMMIT}.tar.gz"
echo "${CHECKED_JIT_SOURCE_SHA512}  /tmp/source.tar.gz" | sha512sum --check --strict
mkdir /runtime-source && tar --extract --gzip --file /tmp/source.tar.gz --directory /runtime-source --strip-components=1 && rm /tmp/source.tar.gz
if [ -n "${BOOTSTRAP_SDK_URL}" ]; then
    curl --fail --location --retry 5 --proto '=https' --output /tmp/sdk.tar.gz "${BOOTSTRAP_SDK_URL}"
    echo "${BOOTSTRAP_SDK_SHA512}  /tmp/sdk.tar.gz" | sha512sum --check --strict
    mkdir /bootstrap-dotnet && tar --extract --gzip --file /tmp/sdk.tar.gz --directory /bootstrap-dotnet && rm /tmp/sdk.tar.gz
fi
EOF
RUN --network=none <<EOF
set -eu
if [ -d /bootstrap-dotnet ]; then export DOTNET_INSTALL_DIR=/bootstrap-dotnet DOTNET_ROOT=/bootstrap-dotnet DOTNET_MULTILEVEL_LOOKUP=0 PATH="/bootstrap-dotnet:${PATH}"; fi
/runtime-source/src/coreclr/build-runtime.sh -component jit -x64 -Checked -gcc -os Linux ${CHECKED_JIT_FLAGS}
# The output directory is Linux.x64.Checked before .NET 8 and linux.x64.Checked since.
install -D -m 0555 /runtime-source/artifacts/bin/coreclr/[Ll]inux.x64.Checked/libclrjit.so /checked-jit/libclrjit.so
EOF

FROM coreclr AS coreclr-checked
ARG DOTNET_VERSION
ARG CHECKED_JIT_SOURCE_MAPPING
ENV SHARPLABNEXT_CHECKED_JIT_SOURCE_MAPPING_KIND=${CHECKED_JIT_SOURCE_MAPPING}
USER 0:0
RUN --mount=from=checked-jit,source=/checked-jit,target=/mnt/checked-jit <<EOF
set -eu
jit="/opt/sharplabnext/target-dotnet/shared/Microsoft.NETCore.App/${DOTNET_VERSION}/libclrjit.so"
! cmp -s /mnt/checked-jit/libclrjit.so "${jit}"
install -m 0555 /mnt/checked-jit/libclrjit.so "${jit}"
/opt/sharplabnext/target-dotnet/dotnet /opt/sharplabnext/SharpLabNext.CheckedJitBridge.dll --verify-runtime-version "${DOTNET_VERSION}"
EOF
USER 1654:1654

FROM ${NATIVE_BUILD_IMAGE} AS jit-profiler
COPY src/RuntimeJobs/SharpLabNext.JitProfiler.Native/ /profiler/
RUN CXX=/usr/lib/llvm-14/bin/clang++ sh /profiler/build.sh /out/SharpLabNext.JitProfiler.so

FROM coreclr AS coreclr-profiler
USER 0:0
COPY --from=jit-profiler --chmod=0555 /out/SharpLabNext.JitProfiler.so /opt/sharplabnext/SharpLabNext.JitProfiler.so
COPY --from=jit-profiler --chmod=0444 /profiler/LICENSE.Microsoft.txt /opt/sharplabnext/licenses/jit-profiler-MIT.txt
# Runner's output already carries the net10.0 SharpLab.Runtime.dll; the files shared with JitInspector are identical.
COPY --from=publish SharpLabNext.Runner/net10.0/ /opt/sharplabnext/
COPY --from=publish SharpLabNext.JitInspector/net10.0/ /opt/sharplabnext/
USER 1654:1654

FROM ${ASPNET_IMAGE} AS aspnet

FROM ${MONO_IMAGE} AS mono
ENV DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 HOME=/tmp TMPDIR=/tmp MONO_LOG_LEVEL=error
# MonoJitInspector runs on the .NET control runtime of the ASP.NET image.
COPY --from=aspnet /usr/share/dotnet/ /usr/share/dotnet/
COPY --chmod=0555 deploy/docker/runtime-entrypoint.sh /opt/sharplabnext/runtime-entrypoint.sh
COPY --from=publish SharpLabNext.TargetRuntimeRunner/ /opt/sharplabnext/
COPY --from=publish SharpLabNext.MonoJitInspector/ /opt/sharplabnext/
RUN <<EOF
set -eu
mkdir -p /opt/sharplabnext/control-dotnet /workspace && chown 1654:1654 /workspace
ln -s /usr/share/dotnet/dotnet /opt/sharplabnext/control-dotnet/dotnet
mono /opt/sharplabnext/SharpLabNext.TargetRuntimeRunner.exe self-test
/usr/share/dotnet/dotnet /opt/sharplabnext/SharpLabNext.MonoJitInspector.dll self-test
EOF
WORKDIR /workspace
ENTRYPOINT ["/opt/sharplabnext/runtime-entrypoint.sh"]
CMD ["/usr/bin/mono", "--version"]
