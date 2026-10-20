# Build Support

| Entry point | Does |
| --- | --- |
| `build.ps1` / `build.sh` | Restores (locked) and builds the solution and the frontend on the host |
| `test.ps1` / `test.sh` | Materializes the reference sets, runs all tests; `-E2EBaseUrl` adds the deployment smoke tests |
| `release.ps1` / `release.sh` | Build, test, host publish, `docker buildx bake`, and a deployable `artifacts/release/<tag>` |
| `pack.ps1` / `pack.sh` | Packs the language-worker SDK packages |
| `publish.proj` | Publishes every shipped project to `artifacts/publish/<project>/[<tfm>/]` for the images |

| Directory | Contents |
| --- | --- |
| `tools/` | File-based .NET utilities: reference sets, release output, zip extraction, packing |
| `smoke/` | Smoke programs run against a deployment or a worker |
| `performance/` | Gateway performance gate and its thresholds |
| `patches/` | Reviewed source patches applied to upstream forks during image builds |
| `prerequisites/` | Licensed Microsoft redistributables (Git LFS) used by the Framework and J# images |

A release, end to end:

```text
eng/release.ps1 -AcceptMicrosoftLicenses       # or: eng/release.sh --accept-microsoft-licenses
cd artifacts/release/<tag>                       # compose.yaml, .env, runtime-profiles/
# provide secrets/internal-service-token, then
docker compose up -d
```

Versions of external inputs live in `profiles/versions.json`; NuGet package versions in `Directory.Packages.props`.
