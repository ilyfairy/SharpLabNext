# The complete image graph. eng/release.ps1 (or eng/release.sh) runs it after publishing on the host:
#   dotnet msbuild eng/publish.proj                       -> artifacts/publish
#   dotnet run eng/tools/reference-sets.cs -- ...         -> artifacts/reference-sets
#   docker buildx bake -f docker-bake.hcl -f artifacts/versions.bake.json
# V is profiles/versions.json; artifacts/versions.bake.json wraps it as {"variable":{"V":{"default":<versions.json>}}}.

variable "PREFIX" { default = "sharplabnext" }
variable "TAG" { default = "content" }
# "yes" accepts the Microsoft licences of the .NET Framework, J# and MSVC payloads (eng/release.* -AcceptMicrosoftLicenses).
variable "ACCEPT_MICROSOFT_LICENSES" { default = "" }

function "image" {
  params = [name]
  result = "${PREFIX}/${name}:${TAG}"
}

# Reference-set ids, by family.
function "modern_sets" {
  params = []
  result = "net10-ref net11-preview-ref"
}
function "coreclr_sets" {
  params = []
  result = join(" ", [for row in V.dotnet : row.refPack.id])
}
function "netfx_sets" {
  params = []
  result = join(" ", [for row in V.netfx : "${row.id}-managed-ref"])
}

group "default" {
  targets = ["services", "runtimes", "wine", "const-generics"]
}

target "_common" {
  platforms = ["linux/amd64"]
  args = {
    SDK_IMAGE = V.images.sdk
    ASPNET_IMAGE = V.images.aspnet
    RUNTIME_DEPS_IMAGE = V.images.runtimeDeps
    NATIVE_BUILD_IMAGE = V.images.nativeBuild
    MONO_IMAGE = V.images.mono
  }
  contexts = {
    publish = "artifacts/publish"
    reference-sets = "artifacts/reference-sets"
  }
}

group "services" {
  targets = ["service", "worker-artifacts-default"]
}

# Every service and language worker: the published project plus its reference sets and, for a few, a toolchain stage.
target "service" {
  name = item.name
  inherits = ["_common"]
  matrix = {
    item = [
      { name = "gateway", project = "SharpLabNext.Gateway", stage = "service", sets = "" },
      { name = "artifact-store", project = "SharpLabNext.ArtifactStore", stage = "service", sets = "" },
      { name = "runtime-supervisor", project = "SharpLabNext.RuntimeSupervisor", stage = "service", sets = "" },
      { name = "worker-roslyn-stable", project = "SharpLabNext.Worker.Roslyn.Stable", stage = "service", sets = coreclr_sets() },
      { name = "worker-roslyn-main", project = "SharpLabNext.Worker.Roslyn.Main", stage = "service", sets = coreclr_sets() },
      { name = "worker-roslyn-netfx48", project = "SharpLabNext.Worker.Roslyn.Stable", stage = "worker-roslyn-netfx48", sets = netfx_sets() },
      { name = "worker-fsharp", project = "SharpLabNext.Worker.FSharp", stage = "service", sets = modern_sets() },
      { name = "worker-gsharp", project = "SharpLabNext.Worker.GSharp", stage = "worker-gsharp", sets = "net10-ref" },
      { name = "worker-peachpie", project = "SharpLabNext.Worker.PeachPie", stage = "service", sets = "net10-ref" },
      { name = "worker-lisp", project = "SharpLabNext.Worker.Lisp", stage = "worker-lisp", sets = "net10-ref" },
      { name = "worker-il", project = "SharpLabNext.Worker.IL", stage = "service", sets = modern_sets() },
      { name = "worker-minilang", project = "SharpLabNext.SampleLanguage.Worker", stage = "service", sets = modern_sets() },
      { name = "worker-artifacts-il-assembler", project = "SharpLabNext.Worker.Artifacts.ILAssembler", stage = "service", sets = modern_sets() },
      { name = "worker-artifacts-jsil", project = "SharpLabNext.Worker.Artifacts.JSIL", stage = "worker-artifacts-jsil", sets = modern_sets() },
    ]
  }
  dockerfile = "deploy/docker/services.Dockerfile"
  target = item.stage
  args = {
    PROJECT = item.project
    REFERENCE_SETS = item.sets
    GSHARP_TOOLCHAINS = join(" ", [for t in V.toolchains.gsharp : "${t.version}:${t.commit}:${t.sha256}"])
    DOTCL_VERSION = V.toolchains.dotcl.version
    DOTCL_LINUX_SHA512 = V.toolchains.dotcl.linuxSha512
    DOTCL_WINDOWS_SHA512 = V.toolchains.dotcl.windowsSha512
    JSIL_SOURCES = join(" ", [
      ".:${V.toolchains.jsil.sources.jsil.repo}:${V.toolchains.jsil.sources.jsil.commit}:${V.toolchains.jsil.sources.jsil.sha256}",
      "Meta:${V.toolchains.jsil.sources.meta.repo}:${V.toolchains.jsil.sources.meta.commit}:${V.toolchains.jsil.sources.meta.sha256}",
      "Upstream/ILSpy:${V.toolchains.jsil.sources.ilspy.repo}:${V.toolchains.jsil.sources.ilspy.commit}:${V.toolchains.jsil.sources.ilspy.sha256}",
      "Upstream/ILSpy/NRefactory:${V.toolchains.jsil.sources.nrefactory.repo}:${V.toolchains.jsil.sources.nrefactory.commit}:${V.toolchains.jsil.sources.nrefactory.sha256}",
      "Upstream/ILSpy/cecil:${V.toolchains.jsil.sources.cecil.repo}:${V.toolchains.jsil.sources.cecil.commit}:${V.toolchains.jsil.sources.cecil.sha256}",
    ])
  }
  tags = [image(item.name)]
}

group "runtimes" {
  targets = ["runtime-coreclr", "runtime-mono"]
}

# One image per .NET row; image names match the runtime profile ids (profiles/runtimes/<id>-linux-x64.json).
target "runtime-coreclr" {
  name = "runtime-${replace(row.id, ".", "_")}"
  matrix = { row = V.dotnet }
  inherits = ["_common"]
  dockerfile = "deploy/docker/runtimes.Dockerfile"
  target = lookup({ none = "coreclr", checked = "coreclr-checked", profiler = "coreclr-profiler" }, row.jit, "unknown-jit-mode")
  args = {
    BASE_IMAGE = row.linux.baseImage
    DOTNET_VERSION = row.version
    DOTNET_COMMIT = row.commit
    DOTNET_URL = row.linux.url
    DOTNET_SHA512 = row.linux.sha512
    RUNTIME_API = substr(row.tfm, 0, 11) == "netcoreapp2" ? "false" : "true"
    CHECKED_JIT_BUILDER = try(row.checkedJit.builderImage, V.images.nativeBuild)
    CHECKED_JIT_SOURCE_SHA512 = try(row.checkedJit.sourceSha512, "")
    CHECKED_JIT_FLAGS = try(row.checkedJit.buildFlags, "")
    CHECKED_JIT_SOURCE_MAPPING = try(row.checkedJit.sourceMapping, "")
    BOOTSTRAP_SDK_URL = try(row.checkedJit.bootstrapSdk.url, "")
    BOOTSTRAP_SDK_SHA512 = try(row.checkedJit.bootstrapSdk.sha512, "")
  }
  tags = [image("runtime-${row.id}-linux-x64")]
}

target "runtime-mono" {
  inherits = ["_common"]
  dockerfile = "deploy/docker/runtimes.Dockerfile"
  target = "mono"
  tags = [image("runtime-${V.mono.id}-linux-x64")]
}

group "wine" {
  targets = ["runtime-wine-coreclr", "runtime-netfx", "runtime-wine-jsharp20", "worker-jsharp", "worker-cppcli"]
}

target "_wine" {
  inherits = ["_common"]
  dockerfile = "deploy/docker/wine.Dockerfile"
  args = {
    UBUNTU_SNAPSHOT = V.wine.ubuntuSnapshot
    WINE_VERSION = V.wine.version
    WINETRICKS_VERSION = V.wine.winetricks
    ACCEPT_MICROSOFT_LICENSES = ACCEPT_MICROSOFT_LICENSES
  }
}

target "runtime-wine-coreclr" {
  name = "runtime-wine-${row.id}"
  matrix = { row = [for r in V.dotnet : r if length(r.wineFeatures) > 0] }
  inherits = ["_wine"]
  target = "wine-coreclr"
  args = {
    DOTNET_VERSION = row.version
    DOTNET_WINDOWS_URL = row.windows.url
    DOTNET_WINDOWS_SHA512 = row.windows.sha512
  }
  tags = [image("runtime-wine-${row.id}-linux-x64")]
}

# One Wine prefix per .NET Framework release, assembled by runtime-netfx. Rows with the same recipe share one build.
target "netfx-prefix" {
  name = "netfx-prefix-${row.id}"
  matrix = { row = V.netfx }
  inherits = ["_wine"]
  target = "netfx-prefix"
  contexts = { netfx-payloads = "eng/prerequisites/dotnet-framework-2.0" }
  args = {
    NETFX_VERSION = row.version
    NETFX_VERB = row.install.verb
    NETFX_INSTALLER = try("${row.install.installer} ${row.install.arguments}", "")
    NETFX_DOWNLOADS = join(" ", [for path, d in V.wine.downloads : "${path} ${d.url} ${d.sha256}"])
  }
}

target "runtime-netfx" {
  inherits = ["_wine"]
  target = "netfx"
  contexts = merge(
    { publish = "artifacts/publish", reference-sets = "artifacts/reference-sets" },
    { for row in V.netfx : row.id => "target:netfx-prefix-${row.id}" })
  tags = [image("runtime-netfx-linux-x64")]
}

group "const-generics" {
  targets = ["runtime-const-generics", "worker-roslyn-const-generics", "worker-artifacts-const-generics"]
}

target "_const_generics" {
  inherits = ["_common"]
  dockerfile = "deploy/docker/const-generics.Dockerfile"
  args = {
    CONST_GENERICS_ASPNET_IMAGE = V.images.constGenericsAspnet
    REFERENCE_VERSION = V.toolchains.constGenerics.referenceVersion
    VERSION_TOOLS_VERSION = V.toolchains.constGenerics.versionToolsVersion
    RUNTIME_COMMIT = V.toolchains.constGenerics.runtime.commit
    RUNTIME_SHA256 = V.toolchains.constGenerics.runtime.sha256
    ROSLYN_VERSION = V.toolchains.constGenerics.roslyn.version
    ROSLYN_COMMIT = V.toolchains.constGenerics.roslyn.commit
    ROSLYN_SHA256 = V.toolchains.constGenerics.roslyn.sha256
    ILSPY_COMMIT = V.toolchains.constGenerics.ilspy.commit
    ILSPY_SHA256 = V.toolchains.constGenerics.ilspy.sha256
    FORK_PACKAGES = join(" ", [for p in V.toolchains.constGenerics.forkPackages : "${p.file} ${p.url} ${p.sha256}"])
  }
}

target "runtime-const-generics" {
  inherits = ["_const_generics"]
  target = "runtime-const-generics"
  tags = [image("runtime-const-generics-linux-x64")]
}

target "worker-roslyn-const-generics" {
  inherits = ["_const_generics"]
  target = "worker-roslyn-const-generics"
  tags = [image("worker-roslyn-const-generics")]
}

target "worker-artifacts-const-generics" {
  inherits = ["_const_generics"]
  target = "worker-artifacts-const-generics"
  tags = [image("worker-artifacts-const-generics")]
}

# Also carries the J# reference assemblies, which come out of the J# Wine prefix.
target "worker-artifacts-default" {
  inherits = ["_common"]
  dockerfile = "deploy/docker/services.Dockerfile"
  target = "worker-artifacts-default"
  contexts = {
    publish = "artifacts/publish"
    reference-sets = "artifacts/reference-sets"
    jsharp-reference-set = "target:jsharp-reference-set"
  }
  args = {
    PROJECT = "SharpLabNext.Worker.Artifacts.Default"
    REFERENCE_SETS = "${modern_sets()} ${netfx_sets()}"
  }
  tags = [image("worker-artifacts-default")]
}

target "_jsharp" {
  inherits = ["_wine"]
  contexts = {
    publish = "artifacts/publish"
    netfx35 = "target:netfx-prefix-netfx35"
    jsharp-payloads = "eng/prerequisites/visual-jsharp-2.0-se-x64"
  }
  args = {
    JSHARP_VERSION = V.toolchains.jsharp.version
    JSHARP_REDIST_SHA256 = V.toolchains.jsharp.redistSha256
  }
}

target "jsharp-reference-set" {
  inherits = ["_jsharp"]
  target = "jsharp-reference-set"
}

target "runtime-wine-jsharp20" {
  inherits = ["_jsharp"]
  target = "runtime-jsharp"
  tags = [image("runtime-wine-jsharp20-linux-x64")]
}

target "worker-jsharp" {
  inherits = ["_jsharp"]
  target = "worker-jsharp"
  tags = [image("worker-jsharp")]
}

target "worker-cppcli" {
  inherits = ["_wine"]
  target = "worker-cppcli"
  contexts = {
    publish = "artifacts/publish"
    netfx48 = "target:netfx-prefix-netfx48"
  }
  args = {
    CPPCLI_COMPILER_VERSION = V.toolchains.cppcli.compilerVersion
    MSVC_WINE_COMMIT = V.toolchains.cppcli.msvcWine.commit
    MSVC_WINE_SHA256 = V.toolchains.cppcli.msvcWine.sha256
    VS_MANIFEST_URL = V.toolchains.cppcli.visualStudioManifest.url
    VS_MANIFEST_SHA256 = V.toolchains.cppcli.visualStudioManifest.sha256
    DEVPACK_URL = V.toolchains.cppcli.netfx48DeveloperPack.url
    DEVPACK_SHA256 = V.toolchains.cppcli.netfx48DeveloperPack.sha256
    MSVC_COMPONENTS = V.toolchains.cppcli.components
  }
  tags = [image("worker-cppcli")]
}
