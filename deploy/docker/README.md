# Container Build Inputs

`docker-bake.hcl` at the repository root is the only caller of these files. Every external version, URL and hash
comes from `profiles/versions.json` (bake variable `V`); .NET content is published on the host by `eng/publish.proj`
and reference sets by `eng/tools/reference-sets.cs`, and both arrive through named contexts.

| File | Images |
| --- | --- |
| `services.Dockerfile` | Gateway, ArtifactStore, RuntimeSupervisor and the language/artifact workers (G#, DotCL and JSIL toolchain stages) |
| `runtimes.Dockerfile` | Linux runtime jobs: every .NET version (checked JIT for 6-9, native JIT profiler for 10+) and Mono |
| `wine.Dockerfile` | Wine runtime jobs: Windows .NET, one .NET Framework image with a prefix per release, J# (runtime and worker), the C++/CLI worker |
| `const-generics.Dockerfile` | The const-generics runtime, Roslyn worker and artifact worker, built from the forks |
| `*entrypoint.sh` | Service and runtime-job entrypoints |
| `netfx-install.sh`, `wine-netfx-framework-preflight.sh`, `hardlink-identical.sh` | Framework prefix installation, exact-version check and file sharing |
| `verify-linux-coreclr-runtime.sh` | Version and native-dependency check of an extracted Linux runtime |
| `cppcli-netfx-env.sh`, `extract-netfx48-sdk.py` | .NET Framework 4.8 SDK for MSVC |
| `certificates/` | Public intermediate certificates the Framework downloads need |

Images that contain Microsoft .NET Framework, Visual J# or MSVC payloads build only with
`ACCEPT_MICROSOFT_LICENSES=yes` (`eng/release.* -AcceptMicrosoftLicenses`).

To add a runtime or language: add its versions to `profiles/versions.json`, a stage to the Dockerfile of its family,
and a target (or matrix row) to `docker-bake.hcl`.
