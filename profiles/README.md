# Profiles

| Path | Contents |
| --- | --- |
| `versions.json` | Every external build input: base images (digest-pinned), .NET runtimes and reference packs, Mono, Wine, .NET Framework installers, toolchain sources. `docker-bake.hcl` reads it as `V`; `eng/tools/reference-sets.cs` reads its reference packs. |
| `runtimes/*.json` | Runtime profiles the Runtime Supervisor loads. `image` is the image name; `runtimeImageId` holds the same name in the repository and is replaced with the built image ID by `eng/tools/write-release.cs`. |
| `catalog/catalog.json`, `lock.json` | The Gateway catalog of languages, toolchains, reference sets and runtimes, and its release lock. |
| `runtime-matrix.json`, `versions.props` | Version data still read by code and tests; scheduled to be derived from `versions.json`. |

To upgrade a runtime, for example a .NET preview: update its row in `versions.json` (version, commit, URLs and
hashes), keep the matching catalog entry and `runtimes/` profile in step, and rebuild. Image IDs are never committed;
they exist only in a release directory.
