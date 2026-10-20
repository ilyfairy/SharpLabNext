# syntax=docker/dockerfile:1.7
# Const generics, from the hez2010 runtime/Roslyn forks and the ilyfairy ILSpy fork, built by docker-bake.hcl:
#   runtime-const-generics            the source-built .NET 9 runtime as a runtime-job image
#   worker-roslyn-const-generics      the Roslyn fork compiling against the fork's reference pack
#   worker-artifacts-const-generics   the ILSpy/ILVerification forks behind the artifact worker
# The runtime and Roslyn source builds take most of an hour; their stages only rebuild when versions.json changes.
ARG SDK_IMAGE
ARG ASPNET_IMAGE
ARG RUNTIME_DEPS_IMAGE
ARG NATIVE_BUILD_IMAGE
ARG CONST_GENERICS_ASPNET_IMAGE

# The fork's own System.Reflection.Metadata/System.Collections.Immutable packages, as "file url sha256" triples.
FROM ${SDK_IMAGE} AS fork-packages
ARG FORK_PACKAGES
RUN <<EOF
set -eu
mkdir /fork-packages
set -- ${FORK_PACKAGES}
while [ "$#" -gt 0 ]; do
    curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output "/fork-packages/$1" "$2"
    echo "$3  /fork-packages/$1" | sha256sum --check --strict
    shift 3
done
EOF

FROM ${SDK_IMAGE} AS runtime-source
ARG RUNTIME_COMMIT
ARG RUNTIME_SHA256
COPY eng/patches/const-generics-runtime/0001-use-local-fork-packages.patch /tmp/fork-packages.patch
WORKDIR /runtime-source
RUN <<EOF
set -eu
curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/source.tar.gz "https://codeload.github.com/hez2010/runtime/tar.gz/${RUNTIME_COMMIT}"
echo "${RUNTIME_SHA256}  /tmp/source.tar.gz" | sha256sum --check --strict
tar --extract --gzip --file /tmp/source.tar.gz --strip-components=1 && rm /tmp/source.tar.gz
git apply /tmp/fork-packages.patch
EOF

FROM ${NATIVE_BUILD_IMAGE} AS runtime-build
ARG RUNTIME_COMMIT
ARG REFERENCE_VERSION
# Overrides the fork's Microsoft.DotNet.VersionTools.Tasks version, as the original build did.
ARG VERSION_TOOLS_VERSION
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 NUGET_XMLDOC_MODE=skip SOURCE_DATE_EPOCH=1695171340
COPY --from=runtime-source /runtime-source/ /runtime-source/
COPY --from=fork-packages /fork-packages/ /const-generics-fork-packages/
WORKDIR /runtime-source
RUN --mount=type=cache,id=sharplabnext-const-generics-runtime-nuget,target=/root/.nuget/packages,sharing=locked <<EOF
set -eu
./build.sh --subset clr+libs+host.native+host.tools+host.pkg+packs.product --configuration Release --arch x64 --os linux \
    /p:ContinuousIntegrationBuild=true /p:OfficialBuildId=20230920.1 /p:PreReleaseVersionLabel=constgenerics /p:PreReleaseVersionIteration=1 \
    /p:SourceRevisionId="${RUNTIME_COMMIT}" /p:MicrosoftDotNetVersionToolsTasksVersion="${VERSION_TOOLS_VERSION}" /p:RestoreRetryCount=5 /p:EnableSourceLink=false /p:UseSharedCompilation=false
mkdir -p /out
cp "artifacts/packages/Release/Shipping/dotnet-runtime-${REFERENCE_VERSION}-linux-x64.tar.gz" /out/runtime.tar.gz
cp "artifacts/packages/Release/Shipping/Microsoft.NETCore.App.Ref.${REFERENCE_VERSION}.nupkg" /out/ref.nupkg
# The compilers need the fork's metadata reader, which understands const type arguments.
./dotnet.sh restore src/libraries/System.Reflection.Metadata/src/System.Reflection.Metadata.csproj --locked-mode /p:MicrosoftDotNetVersionToolsTasksVersion="${VERSION_TOOLS_VERSION}"
./dotnet.sh build src/libraries/System.Reflection.Metadata/src/System.Reflection.Metadata.csproj --configuration Release --framework netstandard2.0 --no-restore --no-incremental \
    /p:ContinuousIntegrationBuild=true /p:SourceRevisionId="${RUNTIME_COMMIT}" /p:MicrosoftDotNetVersionToolsTasksVersion="${VERSION_TOOLS_VERSION}" /p:MajorVersion=8 /p:MinorVersion=0 /p:AssemblyVersion=8.0.0.0 /p:FileVersion=8.0.0.0 /p:Version=8.0.0-dev
mkdir -p /out/metadata
cp artifacts/bin/System.Reflection.Metadata/Release/netstandard2.0/System.Reflection.Metadata.dll artifacts/bin/System.Collections.Immutable/Release/netstandard2.0/System.Collections.Immutable.dll /out/metadata/
EOF

# The runtime layout and the const-generics-ref reference set.
FROM ${SDK_IMAGE} AS runtime-assets
ARG REFERENCE_VERSION
COPY --from=runtime-build /out/ /out/
COPY eng/tools/extract-zip.cs /tools/extract-zip.cs
RUN --mount=from=publish,source=SharpLabNext.Runtime/netstandard2.1,target=/mnt/runtime-api <<EOF
set -eu
mkdir -p /dotnet /reference-set
tar --extract --gzip --file /out/runtime.tar.gz --directory /dotnet
dotnet run /tools/extract-zip.cs -- /out/ref.nupkg /tmp/ref
cp /tmp/ref/ref/net9.0/*.dll /mnt/runtime-api/SharpLab.Runtime.dll /reference-set/
printf '{"id":"const-generics-ref","targetFramework":"net9.0","version":"%s"}\n' "${REFERENCE_VERSION}" > /reference-set/reference-set.json
EOF

FROM ${NATIVE_BUILD_IMAGE} AS jit-profiler
COPY src/RuntimeJobs/SharpLabNext.JitProfiler.Native/ /profiler/
RUN CXX=/usr/lib/llvm-14/bin/clang++ sh /profiler/build.sh /out/SharpLabNext.JitProfiler.so

FROM ${RUNTIME_DEPS_IMAGE} AS runtime-const-generics
ARG REFERENCE_VERSION
ENV DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_ROLL_FORWARD=Major HOME=/tmp
COPY --from=runtime-assets /dotnet/ /usr/share/dotnet/
COPY --chmod=0555 deploy/docker/runtime-entrypoint.sh /opt/sharplabnext/runtime-entrypoint.sh
COPY --from=jit-profiler --chmod=0555 /out/SharpLabNext.JitProfiler.so /opt/sharplabnext/SharpLabNext.JitProfiler.so
COPY --from=jit-profiler --chmod=0444 /profiler/LICENSE.Microsoft.txt /opt/sharplabnext/licenses/jit-profiler-MIT.txt
# The net8.0 helpers roll forward onto the 9.0 fork runtime.
COPY --from=publish SharpLabNext.Runner/net8.0/ /opt/sharplabnext/
COPY --from=publish SharpLabNext.JitInspector/net8.0/ /opt/sharplabnext/
RUN <<EOF
set -eu
ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet
mkdir -p /workspace && chown 1654:1654 /workspace
dotnet --list-runtimes | grep --quiet "Microsoft.NETCore.App ${REFERENCE_VERSION} "
EOF
WORKDIR /workspace
USER 1654:1654
ENTRYPOINT ["/opt/sharplabnext/runtime-entrypoint.sh"]
CMD ["dotnet", "--info"]

FROM ${SDK_IMAGE} AS roslyn-build
ARG ROSLYN_COMMIT
ARG ROSLYN_SHA256
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 NUGET_XMLDOC_MODE=skip SOURCE_DATE_EPOCH=1694172012
COPY --from=runtime-build /out/metadata/ /const-generics-metadata/
COPY --from=fork-packages /fork-packages/ /const-generics-fork-packages/
COPY eng/patches/roslyn-const-generics/ /patches/
COPY eng/roslyn-const-generics.slnf /roslyn-source/SharpLabNext.Roslyn.ConstGenerics.slnf
WORKDIR /roslyn-source
RUN --mount=type=cache,id=sharplabnext-const-generics-roslyn-nuget,target=/root/.nuget/packages,sharing=locked <<EOF
set -eu
curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/source.tar.gz "https://codeload.github.com/hez2010/roslyn/tar.gz/${ROSLYN_COMMIT}"
echo "${ROSLYN_SHA256}  /tmp/source.tar.gz" | sha256sum --check --strict
tar --extract --gzip --file /tmp/source.tar.gz --strip-components=1 && rm /tmp/source.tar.gz
git apply /patches/0001-use-source-built-metadata.patch /patches/0002-use-local-fork-packages.patch
./build.sh --restore --configuration Release --solution SharpLabNext.Roslyn.ConstGenerics.slnf /p:OfficialBuild=true /p:SourceRevisionId="${ROSLYN_COMMIT}" \
    /p:ContinuousIntegrationBuild=true /p:SourceBuildTargetFrameworks= /p:UseSharedCompilation=false /p:UsingToolIbcOptimization=false /p:UsingToolVisualStudioIbcTraining=false
mkdir /roslyn-const-generics
for name in Microsoft.CodeAnalysis Microsoft.CodeAnalysis.CSharp Microsoft.CodeAnalysis.VisualBasic Microsoft.CodeAnalysis.Workspaces Microsoft.CodeAnalysis.CSharp.Workspaces \
    Microsoft.CodeAnalysis.VisualBasic.Workspaces Microsoft.CodeAnalysis.Features Microsoft.CodeAnalysis.CSharp.Features Microsoft.CodeAnalysis.VisualBasic.Features Microsoft.CodeAnalysis.Scripting; do
    cp "artifacts/bin/${name}/Release/netstandard2.0/${name}.dll" /roslyn-const-generics/
done
cp /const-generics-metadata/*.dll /roslyn-const-generics/
cp License.txt /roslyn-const-generics/Roslyn-LICENSE.txt
cp THIRD-PARTY-NOTICES.txt /roslyn-const-generics/Roslyn-THIRD-PARTY-NOTICES.txt
EOF

FROM ${SDK_IMAGE} AS ilspy-build
ARG ILSPY_COMMIT
ARG ILSPY_SHA256
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 NUGET_XMLDOC_MODE=skip SOURCE_DATE_EPOCH=1740740604
COPY --from=runtime-build /out/metadata/ /const-generics-metadata/
COPY eng/patches/ilspy-const-generics/0001-use-source-built-metadata.patch /tmp/metadata.patch
WORKDIR /ilspy-source
RUN --mount=type=cache,id=sharplabnext-const-generics-ilspy-nuget,target=/root/.nuget/packages,sharing=locked <<EOF
set -eu
curl --fail --location --retry 5 --retry-all-errors --proto '=https' --output /tmp/source.tar.gz "https://codeload.github.com/ilyfairy/ILSpy/tar.gz/${ILSPY_COMMIT}"
echo "${ILSPY_SHA256}  /tmp/source.tar.gz" | sha256sum --check --strict
tar --extract --gzip --file /tmp/source.tar.gz --strip-components=1 && rm /tmp/source.tar.gz
rm ICSharpCode.Decompiler/Library/System.Reflection.Metadata.dll
git apply --ignore-space-change /tmp/metadata.patch
properties="/p:ConstGenericsMetadataAssemblyPath=/const-generics-metadata/System.Reflection.Metadata.dll /p:ConstGenericsImmutableAssemblyPath=/const-generics-metadata/System.Collections.Immutable.dll"
dotnet restore ICSharpCode.Decompiler/ICSharpCode.Decompiler.csproj --locked-mode --runtime linux-x64 ${properties}
dotnet build ICSharpCode.Decompiler/ICSharpCode.Decompiler.csproj --configuration Release --no-restore --runtime linux-x64 --self-contained false --output /ilspy-output \
    /p:SourceRevisionId="${ILSPY_COMMIT}" /p:EnableSourceLink=false /p:PublishRepositoryUrl=false /p:EmbedUntrackedSources=false /p:UseSharedCompilation=false ${properties}
cp LICENSE /ilspy-output/ILSpy-LICENSE.txt
EOF

FROM ${SDK_IMAGE} AS ilverification-build
ARG RUNTIME_COMMIT
ARG VERSION_TOOLS_VERSION
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 NUGET_XMLDOC_MODE=skip SOURCE_DATE_EPOCH=1695171340
COPY --from=runtime-source /runtime-source/ /runtime-source/
COPY --from=fork-packages /fork-packages/ /const-generics-fork-packages/
COPY --from=runtime-build /out/metadata/ /const-generics-metadata/
COPY eng/patches/ilspy-const-generics/0002-ilverification-const-type-arguments.patch /tmp/ilverification.patch
WORKDIR /runtime-source
RUN --mount=type=cache,id=sharplabnext-const-generics-runtime-nuget,target=/root/.nuget/packages,sharing=locked <<EOF
set -eu
git apply /tmp/ilverification.patch
properties="/p:MicrosoftDotNetVersionToolsTasksVersion=${VERSION_TOOLS_VERSION} /p:ConstGenericsMetadataAssemblyPath=/const-generics-metadata/System.Reflection.Metadata.dll /p:ConstGenericsImmutableAssemblyPath=/const-generics-metadata/System.Collections.Immutable.dll"
dotnet restore src/coreclr/tools/ILVerification/ILVerification.csproj --locked-mode ${properties}
dotnet build src/coreclr/tools/ILVerification/ILVerification.csproj --configuration Release --no-restore --output /ilverification-output \
    /p:SourceRevisionId="${RUNTIME_COMMIT}" /p:EnableSourceLink=false /p:UseSharedCompilation=false /p:LangVersion=12.0 /p:_SkipUpgradeNetAnalyzersNuGetWarning=true ${properties}
EOF

# The two const-generics workers compile against the fork assemblies, so they are published here, not on the host.
FROM ${SDK_IMAGE} AS publish-workers
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 NUGET_XMLDOC_MODE=skip
WORKDIR /source
COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props NuGet.config SharpLabNext.slnx ./
COPY profiles/versions.props profiles/versions.props
COPY src/ src/
COPY --from=roslyn-build /roslyn-const-generics/ /roslyn-const-generics/
COPY --from=runtime-build /out/metadata/ /const-generics-dependencies/
COPY --from=ilspy-build /ilspy-output/ICSharpCode.Decompiler.dll /const-generics-dependencies/
COPY --from=ilverification-build /ilverification-output/ILVerification.dll /const-generics-dependencies/
ARG ILSPY_COMMIT
ARG RUNTIME_COMMIT
RUN --mount=type=cache,id=sharplabnext-dotnet-nuget,target=/root/.nuget/packages,sharing=locked <<EOF
set -eu
roslyn="/p:ConstGenericsSourceBuild=true /p:ConstGenericsAssemblyDirectory=/roslyn-const-generics /p:ConstGenericsMetadataAssemblyPath=/roslyn-const-generics/System.Reflection.Metadata.dll"
artifacts="/p:ConstGenericsDependenciesDirectory=/const-generics-dependencies /p:ConstGenericsIlSpyCommit=${ILSPY_COMMIT} /p:ConstGenericsRuntimeCommit=${RUNTIME_COMMIT}"
worker=src/Workers/Roslyn.ConstGenerics/SharpLabNext.Worker.Roslyn.ConstGenerics/SharpLabNext.Worker.Roslyn.ConstGenerics.csproj
processor=src/Workers/Artifacts.ConstGenerics/SharpLabNext.Worker.Artifacts.ConstGenerics.Processor/SharpLabNext.Worker.Artifacts.ConstGenerics.Processor.csproj
artifactWorker=src/Workers/Artifacts.ConstGenerics/SharpLabNext.Worker.Artifacts.ConstGenerics/SharpLabNext.Worker.Artifacts.ConstGenerics.csproj
dotnet restore "${worker}" --locked-mode ${roslyn}
dotnet publish "${worker}" -c Release --no-restore -o /app/roslyn /p:UseAppHost=false ${roslyn}
cp /roslyn-const-generics/System.Collections.Immutable.dll /app/roslyn/
dotnet restore "${processor}" --locked-mode ${artifacts}
dotnet publish "${processor}" -c Release --no-restore -o /app/processor /p:UseAppHost=false ${artifacts}
dotnet restore "${artifactWorker}" --locked-mode
dotnet publish "${artifactWorker}" -c Release --no-restore -o /app/artifacts /p:UseAppHost=false ${artifacts}
EOF

FROM ${CONST_GENERICS_ASPNET_IMAGE} AS const-generics-aspnet

# The Roslyn worker runs on the fork runtime plus the matching ASP.NET Core shared framework.
FROM ${RUNTIME_DEPS_IMAGE} AS worker-roslyn-const-generics
ARG ROSLYN_VERSION
ARG ROSLYN_COMMIT
ENV ASPNETCORE_URLS=http://+:8080 DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_ROLL_FORWARD=Major DOTNET_ROLL_FORWARD_TO_PRERELEASE=1 HOME=/tmp \
    SHARPLABNEXT_CONST_GENERICS_REF_PATH=/reference-sets/const-generics-ref RoslynWorker__CompilerVersion=${ROSLYN_VERSION} RoslynWorker__CompilerCommit=${ROSLYN_COMMIT}
COPY --from=runtime-assets /dotnet/ /usr/share/dotnet/
COPY --from=const-generics-aspnet /usr/share/dotnet/shared/Microsoft.AspNetCore.App/ /usr/share/dotnet/shared/Microsoft.AspNetCore.App/
COPY --from=const-generics-aspnet /usr/share/dotnet/LICENSE.txt /app/.sharplabnext/AspNetCore-LICENSE.txt
COPY --from=const-generics-aspnet /usr/share/dotnet/ThirdPartyNotices.txt /app/.sharplabnext/AspNetCore-ThirdPartyNotices.txt
COPY --from=roslyn-build /roslyn-const-generics/Roslyn-LICENSE.txt /roslyn-const-generics/Roslyn-THIRD-PARTY-NOTICES.txt /app/.sharplabnext/
COPY --from=runtime-assets /reference-set/ /reference-sets/const-generics-ref/
COPY --from=publish-workers /app/roslyn/ /app/
RUN mkdir -p /var/lib/sharplabnext && chown 1654:1654 /var/lib/sharplabnext
WORKDIR /app
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["/usr/share/dotnet/dotnet", "/app/SharpLabNext.Worker.Roslyn.ConstGenerics.dll"]

# The artifact worker runs on the regular ASP.NET image; its processor runs on the fork runtime.
FROM ${ASPNET_IMAGE} AS worker-artifacts-const-generics
ARG REFERENCE_VERSION
ARG ILSPY_COMMIT
ENV ASPNETCORE_URLS=http://+:8080 DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_ROLL_FORWARD=Major HOME=/tmp \
    ConstGenericsArtifactWorker__WorkerImageId=ilspy-const-generics-${ILSPY_COMMIT} \
    ConstGenericsArtifactWorker__ProcessorDotNetHostPath=/opt/const-runtime/dotnet \
    ConstGenericsArtifactWorker__ProcessorAssemblyPath=/app/processor/SharpLabNext.Worker.Artifacts.ConstGenerics.Processor.dll \
    ConstGenericsArtifactWorker__ReferenceRoot=/reference-sets/const-generics-ref \
    ConstGenericsArtifactWorker__RuntimeReferenceRoot=/opt/const-runtime/shared/Microsoft.NETCore.App/${REFERENCE_VERSION} \
    ConstGenericsArtifactWorker__FrameworkVersion=${REFERENCE_VERSION} \
    ArtifactStore__BaseUrl=http://artifact-store:8080
COPY --from=runtime-assets /dotnet/ /opt/const-runtime/
COPY --from=runtime-assets /reference-set/ /reference-sets/const-generics-ref/
COPY --from=ilspy-build /ilspy-output/ILSpy-LICENSE.txt /app/.sharplabnext/ILSpy-LICENSE.txt
COPY --from=publish-workers /app/artifacts/ /app/
COPY --from=publish-workers /app/processor/ /app/processor/
RUN mkdir -p /var/lib/sharplabnext && chown 1654:1654 /var/lib/sharplabnext
WORKDIR /app
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/SharpLabNext.Worker.Artifacts.ConstGenerics.dll"]
