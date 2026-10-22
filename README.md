# SharpLabNext

English | [简体中文](README.zh-CN.md)

SharpLabNext is a catalog-driven .NET compiler and runtime workbench. It keeps
language services, compilation, artifact processing, and execution behind
separate worker boundaries, while presenting them through a compact desktop and
mobile web interface.

The checked-in [Catalog](profiles/catalog/catalog.json) lists the installed
languages, toolchains, outputs, reference sets, runtimes, and approved
compatibility routes. It is generated from exact upstream versions and source
identities in [profiles/versions.json](profiles/versions.json) and the worker
descriptors; see [profiles/README.md](profiles/README.md).

## Highlights

- C#, Visual Basic, F#, G#, Common Lisp through DotCL, PeachPie PHP, IL,
  experimental x64 C++/CLI and J#, and a MiniLang SDK sample.
- Roslyn Stable, source-built Roslyn Main, and an atomic experimental C# const
  generics toolchain/runtime/ILSpy combination.
- Runtime coverage from .NET Core 2.0 through .NET 11 Preview, Windows .NET
  5-11 under Wine, every .NET Framework version from 2.0 through 4.8 under
  Wine, Mono 6.12, the J# CLR 2.0 runtime and the const-generics runtime.
- Decompiled C#, IL, IL verification, JavaScript through source-built JSIL,
  AST, Explain, Run, compact all-method JIT assembly with source navigation,
  execution flow, and rewritten Run IL where the selected pipeline supports
  them. Decompiled C# is the default result.
- Monaco on desktop and CodeMirror on compact/mobile viewports, with a manual
  persistent browser-local editor choice and shared source/result font size.
- Side-by-side desktop layout and a vertical source/results split on mobile.
- LSP 3.17 and live operation control over WebSocket. Safe outputs and Run use
  separate debounce windows; JIT and Execution Flow remain explicit actions.
- Per-language browser-local workspaces, multi-file editing, semantic tokens,
  diagnostics, completion, hover, signature help, and code actions according
  to each language capability manifest.
- SharpLab v1/v2 and legacy Gist import, plus a canonical SharpLabNext v3 share
  format. GitHub OAuth and authenticated Gist writes are optional.
- One `docker buildx bake` graph builds every image, and each release directory
  records the exact local image IDs that Compose and the identity checks use.

## Supported Languages And Runtimes

This section lists the exact versions available in the current checked-in
Catalog. Old and current runtimes are equally intentional: the playground keeps
them available for behavior comparison, compatibility experiments and
regression testing. Patch versions can change when
[profiles/versions.json](profiles/versions.json) is updated.

Current coverage starts at .NET Core 2.0 and .NET Framework 2.0 and ends at
.NET 11 Preview and .NET Framework 4.8. The current Catalog does not define
.NET Core/.NET Framework 1.x or .NET Framework 4.8.1 profiles.

DotCL currently uses the .NET 10 reference set and runs on .NET 10 for Linux
or Windows CoreCLR under Wine; it does not imply a route to every runtime
listed below.

### Languages And Toolchains

| Language | Toolchains | Current version and scope |
| --- | --- | --- |
| C# | `roslyn-stable`, `roslyn-main`, `roslyn-stable-netfx48`, `roslyn-const-generics` | Roslyn Stable 5.6.0, Roslyn Main 5.10.0 (`83ca1a6465bb`), all listed .NET/.NET Framework reference sets, and the atomic experimental const-generics profile. |
| Visual Basic | `roslyn-stable`, `roslyn-main`, `roslyn-stable-netfx48` | Roslyn Stable/Main LSP, AST and managed PE across the listed .NET and .NET Framework reference sets. |
| F# | `fsharp-stable` | FSharp.Compiler.Service 43.12.204, LSP/build, AST, source ordering and managed PE. |
| G# | `gsharp-stable`, `gsharp-legacy-0.3.8` | G# 0.3.33 by default and pinned 0.3.8 compatibility; both profiles produce managed PE/PDB artifacts. |
| Common Lisp | `dotcl-stable` | DotCL 0.1.26 compiles source to a managed FASL on .NET 10. `dotnet:new` and `dotnet:invoke` are supported; dynamic NuGet/Quicklisp loading, LSP, JIT ASM, Execution Flow, and Rewritten Run IL are not. |
| PHP | `peachpie-stable` | PeachPie 1.1.13 diagnostics and managed PE. Full PHP LSP capability is not claimed. |
| IL | `mobius-ilasm-stable` | ILSense 0.1.0 semantic services and isolated Mobius.ILasm 0.1.0 compilation to managed PE. |
| C++/CLI | `msvc-cppcli-netfx48` | Experimental x64 MSVC 19.51 `/clr` compilation to a real .NET Framework 4.8 mixed PE; Compile Check, focused IL/Decompiled C# and Wine Run. |
| J# | `vjc-jsharp20` | Visual J# 2.0 Second Edition (2.0.50727.937), AMD64 CLR 2.0 managed executable, focused IL/Decompiled C# and a dedicated Wine Run route. |
| MiniLang | `minilang-stable` | Version 1.0.0 SDK/conformance sample that emits CIL. |

### Native .NET Runtimes - Linux x64

Every row below is installed and healthy. A matching compiler reference set is
also installed for each standard .NET version.

| Runtime | Exact version | Runtime capabilities |
| --- | --- | --- |
| .NET Core 2.0 | 2.0.9 | Run |
| .NET Core 2.1 | 2.1.30 | Run |
| .NET Core 2.2 | 2.2.8 | Run |
| .NET Core 3.0 | 3.0.3 | Run |
| .NET Core 3.1 | 3.1.32 | Run |
| .NET 5 | 5.0.17 | Run |
| .NET 6 | 6.0.36 | Run, JIT ASM |
| .NET 7 | 7.0.20 | Run, JIT ASM |
| .NET 8 | 8.0.29 | Run, JIT ASM |
| .NET 9 | 9.0.18 | Run, JIT ASM |
| .NET 10 | 10.0.10 | Run, JIT ASM, Inspection, Execution Flow |
| .NET 11 Preview | 11.0.0-preview.6.26359.118 | Run, JIT ASM, Inspection, Execution Flow |

### .NET Runtimes Under Wine 9.0 - Linux x64

These profiles run the Windows x64 runtime under Wine. The .NET Core 2.x and
3.x Windows/Wine definitions are retained for historical coverage but are not
currently installed; their native Linux runtimes remain available.

| Runtime | Exact version | Runtime capabilities |
| --- | --- | --- |
| .NET 5 / Wine | 5.0.17 | Run |
| .NET 6 / Wine | 6.0.36 | Run |
| .NET 7 / Wine | 7.0.20 | Run, JIT ASM |
| .NET 8 / Wine | 8.0.29 | Run, JIT ASM |
| .NET 9 / Wine | 9.0.18 | Run, JIT ASM |
| .NET 10 / Wine | 10.0.10 | Run, JIT ASM |
| .NET 11 Preview / Wine | 11.0.0-preview.6.26359.118 | Run, JIT ASM |

### .NET Framework Runtimes Under Wine 9.0 - Linux x64

C# and Visual Basic have matching managed reference sets for every version in
this table. C++/CLI is limited to .NET Framework 4.8. J# uses its separate CLR
2.0 runtime described below.

| .NET Framework | CLR generation | Runtime capabilities |
| --- | --- | --- |
| 2.0 | CLR 2 | Run, JIT ASM |
| 3.0 | CLR 2 | Run, JIT ASM |
| 3.5 | CLR 2 | Run, JIT ASM |
| 4.0 | CLR 4 | Run, JIT ASM |
| 4.5 | CLR 4 | Run, JIT ASM |
| 4.5.1 | CLR 4 | Run, JIT ASM |
| 4.5.2 | CLR 4 | Run, JIT ASM |
| 4.6 | CLR 4 | Run, JIT ASM |
| 4.6.1 | CLR 4 | Run, JIT ASM |
| 4.6.2 | CLR 4 | Run, JIT ASM |
| 4.7 | CLR 4 | Run, JIT ASM |
| 4.7.1 | CLR 4 | Run, JIT ASM |
| 4.7.2 | CLR 4 | Run, JIT ASM |
| 4.8 | CLR 4 | Run, JIT ASM |

### Additional Runtimes

| Runtime | Version | Capabilities | Notes |
| --- | --- | --- | --- |
| Mono / Linux x64 | 6.12.0.182 | Run, JIT ASM | Uses the .NET Framework 4.8 managed reference set. |
| Const Generics Runtime | Locked atomic profile | Run, JIT ASM, Inspection | Must match the const-generics compiler, reference set and artifact processor. |
| Visual J# / CLR 2.0 / Wine 9.0 | J# 2.0.50727.937 | Run | Dedicated x64 J# runtime; not the general .NET Framework 2.0 profile. |

### Outputs And Compatibility

Current routable outputs include Compile Check for every installed language;
AST for C#, Visual Basic and F#; Explain for C#; Generated IL for MiniLang; IL,
Decompiled C# and IL Verify for compatible managed assemblies; JavaScript via
the source-built JSIL processor; Run; compact all-user-method JIT ASM;
Execution Flow; and Rewritten Run IL where the selected pipeline declares the
required capabilities. Decompiled C# is the default output.

Availability is resolved from the complete language, toolchain, reference set,
artifact processor, output and runtime selection. A runtime capability does not
make every producer compatible with it: for example, C++/CLI does not claim JIT
ASM or instrumentation even though the Framework 4.8 runtime can provide JIT
ASM for compatible managed artifacts.

The `roslyn-stable-netfx48` worker reuses the one locked Roslyn Stable version
and compiles C# or Visual Basic against the independently checked Framework
reference assemblies from 2.0 through 4.8. It emits IL-only framework PE files;
Run/JIT are handled by separate Wine runtime containers.

The J# route is x64-only. It invokes Framework64 `vjc.exe /platform:x64`; user
assemblies must be AMD64 PE32+, IL-only and free of 32-bit-required/preferred
flags. Visual J#, .NET Framework installers and MSVC/C++ build assets are
separately licensed and are not covered by this repository's BSD license. A
images built after accepting those licenses are not automatically
redistributable as a public GitHub Release; verify every applicable license
before publishing an image.

## Workbench And Transport

Both editors use the same workspace store. Editor choice, font size, and
inactive language workspaces are persisted in browser local storage and are not
written into share URLs or Gists. Switching language restores that language's
files and correct extensions instead of carrying an incompatible workspace
across languages.

`Ctrl+Space` opens completion in both editors. CodeMirror accepts an active
completion with `Tab` before falling back to indentation. Semantic highlighting
uses server-provided tokens when available and lexical grammars only as a
fallback.

The operation WebSocket at `/api/v1/operations/ws` carries selection
resolution, start, cancel, state, and resumable event subscriptions. LSP
sessions also use WebSocket. Large immutable result documents remain ordinary
HTTP downloads.

## Isolation Model

- Gateway does not load compiler, decompiler, runtime, or Docker SDK types.
- Production builds for Roslyn, F#, G#, PeachPie, IL, and J# run in bounded
  short-lived child processes inside their toolchain workers. DotCL (reader
  evaluation, macros, and compile-time forms) and MSVC C++/CLI (cl.exe under
  Wine) instead run in a fresh Runtime Supervisor-managed compiler container with
  no network, no service secrets, a read-only root filesystem, and fixed resource
  limits.
- JSIL reads immutable managed artifacts in its dedicated non-root worker and
  performs each translation in a bounded short-lived Mono child process. The
  generated JavaScript is not executed by the service.
- Run and JIT execute only in Runtime Supervisor-managed Linux containers with
  no network, read-only root filesystems, dropped capabilities,
  `no-new-privileges`, verified seccomp policy, and CPU/memory/PID/output limits.
  Ordinary CoreCLR jobs use non-root users. The Wine/.NET Framework profile is
  a documented root-in-container exception with only bounded executable tmpfs
  paths and no host filesystem, device, or Docker socket access.
- Runtime container reuse is enabled by default but is limited to compatible,
  serialized Run/JIT jobs on one operation WebSocket. Disconnect, browser
  refresh, or a language/toolchain/reference/output/runtime/pipeline change
  releases the generation. HTTP Run/JIT remains one-shot.
- Artifact identities, worker identities, reference-set attestations, and
  runtime/JIT identities are verified before a production pipeline is accepted.

## Requirements

| Purpose | Requirement |
| --- | --- |
| Host build and tests | .NET SDK 10.0.301 minimum baseline selected by `global.json`, with roll-forward to newer .NET 10 feature bands |
| Frontend | Node.js `>=24 <25` and npm `>=11 <12` from the host system |
| Full local stack | Docker Desktop or Docker Engine with Docker Compose v2 |
| Release image build | Docker BuildKit 0.13 or newer with `buildx bake` |
| Production host | Linux x64, Docker Engine, Compose v2 |

The repository uses the system .NET SDK, Node.js, and npm for host commands.
Versions inside Dockerfiles are reproducible image-build inputs, not additional
host installations.

The build requires the pinned `third_party/ILSense` source files to be present.

## Quick Start

### Entry Points

| Entry point | Responsibility |
| --- | --- |
| `eng/build.ps1` / `eng/build.sh` | Locked restore, solution build, and frontend `npm ci`, lint and build on the host. Pass `-SkipFrontend` / `--skip-frontend` to skip the frontend. |
| `eng/test.ps1` / `eng/test.sh` | Materialize the reference sets, then run `dotnet test` and the frontend tests. |
| `eng/release.ps1` / `eng/release.sh` | Build, test, publish, build every Docker image, and write the deployable release directory. |
| `eng/pack.ps1` / `eng/pack.sh` | Pack the SDK NuGet packages. |

### Build Images

`eng/release.ps1` is the normal way to build everything. To rebuild a single
image, publish the host projects first (`dotnet msbuild eng/publish.proj`
publishes every shipped .NET project to `artifacts/publish` in about 15
seconds, and the release script also produces `artifacts/reference-sets`), then
run Bake against the repository-root `docker-bake.hcl`:

```powershell
docker buildx bake -f docker-bake.hcl -f artifacts/versions.bake.json -f profiles/generated/workers.bake.json <target or group>
```

`artifacts/versions.bake.json` is `profiles/versions.json` wrapped as
`{"variable":{"V":{"default":<versions.json>}}}`. Groups are `services`,
`runtimes`, `wine` and `const-generics`; the default group builds everything.
The `PREFIX` (default `sharplabnext`), `TAG` (default `content`, the tag the committed profiles and Compose defaults use) and
`ACCEPT_MICROSOFT_LICENSES` variables are set through Bake as usual.

Images only `COPY` host-published output, so BuildKit's layer cache rebuilds
just the affected thin layers after a source change. The expensive source builds
(the const-generics runtime and Roslyn, the checked JITs for .NET 6-9, and the
.NET Framework installs) are separate stages that rebuild only when their
`profiles/versions.json` inputs change. A cold build of the const-generics
runtime takes a long time. Those stages stay cached only if BuildKit may keep
enough: set `builder.gc.defaultKeepStorage` to at least `150GB` in the Docker
daemon configuration (Docker Desktop: Settings > Docker Engine, or
`~/.docker/daemon.json`); the 20 GB default evicts them during a full build.

`profiles/versions.json` is the single hand-maintained file for external
inputs: base images with digests, every .NET runtime version, commit, URL and
SHA-512, reference packs, the Wine snapshot, Framework installers, and
toolchain sources such as G#, DotCL, JSIL, the const-generics forks and MSVC.
NuGet package versions stay in `Directory.Packages.props`. To upgrade, for
example, the .NET 11 preview, edit its row in `versions.json`, run
`dotnet run --project src/Tools/SharpLabNext.Generator` to refresh
`profiles/` and `deploy/compose.yaml` (including the compiler pins each worker
checks against the compiler in its image), and rebuild. CI runs the generator
with `--check`.

### Licensed Inputs

Images contain Microsoft .NET Framework redistributables, Visual J# 2.0 and
MSVC (downloaded by msvc-wine's `vsdownload.py` under the Visual Studio Build
Tools license), so the release and Bake builds require explicit acceptance
(`-AcceptMicrosoftLicenses`, or `ACCEPT_MICROSOFT_LICENSES=yes` for Bake).

Two exact binaries are versioned through Git LFS and must be present as
expanded bytes:

- `.NET Framework 2.0 x64`:
  `eng/prerequisites/dotnet-framework-2.0/NetFx64.exe` (seeds Winetricks'
  `dotnet20`)
- `Visual J# 2.0 Second Edition x64`:
  `eng/prerequisites/visual-jsharp-2.0-se-x64/vjredist64.exe`

Every other Microsoft installer (`dotnetfx35.exe` for 3.5 SP1, NDP451, NDP47,
the Visual Studio manifest and the NDP48 developer pack) is downloaded during
the image build from its public Microsoft URL and checked against the SHA-256
recorded in `profiles/versions.json`. There is no host download step.

### Release

Build and test on the host, then build every image and write the release:

```powershell
.\eng\release.ps1 -AcceptMicrosoftLicenses [-Tag <tag>] [-ImagePrefix sharplabnext] [-SkipTests]
```

```bash
./eng/release.sh --accept-microsoft-licenses [--tag <tag>] [--image-prefix sharplabnext] [--skip-tests]
```

The script runs the host build and tests, publishes every shipped .NET project,
materializes the reference sets, and runs `docker buildx bake`. The graph covers
the services and workers; Linux runtimes for .NET Core 2.0 through .NET 11 and
Mono; Wine runtimes for Windows .NET 5-11; one .NET Framework image with a
separate Wine prefix per release from 2.0 to 4.8; and the J#, C++/CLI and
const-generics images. `eng/tools/write-release.cs` then writes
`artifacts/release/<tag>/` containing:

- `compose.yaml`
- `.env`, with every image reference and its local image ID, used by Compose
  and by the Gateway and Runtime Supervisor identity checks
- `runtime-profiles/*.json`, the runtime profiles with image IDs filled in

The default tag is `yyyyMMdd-<12-char git sha>`.

### Deploy

From `artifacts/release/<tag>` (the release step writes a new random internal
service token to `secrets/internal-service-token`; the repository's
`deploy/secrets/internal-service-token` is only for local and CI testing). When
the host Docker socket is not owned by group 0, add `DOCKER_GID=<socket group ID>`
to `.env` so Runtime Supervisor can use it. Then start Compose:

```powershell
docker compose up -d
```

The images must already exist on the Docker host (Compose uses
`pull_policy: never`). To deploy on another machine, transfer the images (for
example with `docker save` / `docker load`, or through a registry via
`-ImagePrefix`) together with the release directory. Runtime Supervisor
creates runtime containers by image ID from `runtime-profiles`.

Open `http://127.0.0.1:8080/` by default. Run `docker compose port gateway
8080` to see the effective host port. Docker Compose gives variables from the
current shell precedence over the release `.env`; when reusing a shell from an
older deployment, remove stale `SHARPLABNEXT_*` overrides or update them
deliberately before creating the containers.

From the active deployment directory, stop the stack without deleting the
Artifact Store volume:

```powershell
docker compose down --remove-orphans
```

Do not add `--volumes` when the local Artifact Store data must be preserved.

### Frontend Development

For frontend-only iteration against the deployed backend:

```powershell
$env:SHARPLABNEXT_DEV_API_TARGET = "http://127.0.0.1:8080"
npm --prefix frontend ci
npm --prefix frontend run dev
```

Vite serves the frontend on its reported local URL and proxies HTTP and
WebSocket API traffic to the selected backend.

## Build And Test

Build the backend and frontend on the host:

```powershell
./eng/build.ps1
```

```bash
./eng/build.sh
```

Run the tests (this also builds unless `-SkipBuild` / `--skip-build` is passed):

```powershell
./eng/test.ps1
```

```bash
./eng/test.sh
```

With a ready Compose deployment, pass its URL to also run the full and security
Gateway smoke checks (`eng/smoke/gateway-compose.cs --full/--security`), the
runtime failure checks (`eng/smoke/runtime-failures.cs`) and Playwright e2e
against it:

```powershell
./eng/test.ps1 -SkipBuild -E2EBaseUrl http://127.0.0.1:8080
```

```bash
./eng/test.sh --skip-build --e2e-base-url http://127.0.0.1:8080
```

The compatibility resolver can also be checked directly:

```powershell
dotnet run --project src/Tools/SharpLabNext.CompatibilityCli -- validate
```

## Release And Deployment

`eng/release.ps1` and `eng/release.sh` build the complete image set and write
`artifacts/release/<tag>/` (see [Release](#release) and [Deploy](#deploy)).
Deploy from that directory rather than from the files under `deploy/`: its
`.env` and `runtime-profiles` supply the image identities that Compose, Gateway
and Runtime Supervisor verify at startup.

## Extending SharpLabNext

The public SDK package set includes transport contracts, worker hosting,
language/artifact worker SDKs, conformance tests, runtime profile schema, and
the `SharpLab.Runtime` compatibility API. Start a language integration from
[`samples/Languages/SharpLabNext.SampleLanguage.Worker`](samples/Languages/SharpLabNext.SampleLanguage.Worker)
and a runtime integration from
[`samples/Runtimes/dotnet-runtime-template`](samples/Runtimes/dotnet-runtime-template).

Extensions still require a capability manifest, Catalog entry, approved
compatibility edges, release image identity, and conformance/security tests.
They do not require compiler-specific dispatch code in Gateway.

## Contributing

Keep changes within the existing service boundaries, update capability/Catalog
contracts when behavior changes, and run focused tests plus the affected
conformance, compatibility, security, and browser checks. Do not execute or JIT
user code outside Runtime Supervisor-managed containers.

## Security

Each release directory gets its own random internal-service token at
`secrets/internal-service-token`; replace it only with another random secret.
The repository's `deploy/secrets/internal-service-token` is public, only for
local and CI testing, and must not be used elsewhere. GitHub OAuth remains disabled until its external
client secret is configured. Keep Gateway behind a trusted reverse proxy, do not
expose internal worker networks, and retain the supplied seccomp/AppArmor and
resource limits.

The repository does not currently publish a dedicated vulnerability-reporting
address. Do not post credentials or live exploit details in a public issue;
contact the repository owner privately until a formal security policy is
published.

## License

SharpLabNext's own code is licensed under the
[BSD 2-Clause License](LICENSE). Third-party components and copied compatibility
data retain their original licenses and notices; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
