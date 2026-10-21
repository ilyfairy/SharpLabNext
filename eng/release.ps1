# Builds and tests on the host, builds every image with docker-bake.hcl, and writes a deployable release
# (compose.yaml, .env with pinned image IDs, runtime-profiles/) to artifacts/release/<tag>.
[CmdletBinding()]
param(
    [string]$Tag,
    [string]$ImagePrefix = "sharplabnext",
    [switch]$AcceptMicrosoftLicenses,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $AcceptMicrosoftLicenses) { throw "-AcceptMicrosoftLicenses is required: the images contain Microsoft .NET Framework, Visual J# and MSVC payloads." }

function Invoke-Checked([string]$FilePath, [string[]]$Arguments) {
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')" }
}

Push-Location $root
try {
    if (-not $Tag) { $Tag = "$(Get-Date -Format yyyyMMdd)-$(Invoke-Checked git @("rev-parse", "--short=12", "HEAD"))" }
    & "$PSScriptRoot/build.ps1" -Configuration Release
    if (-not $SkipTests) { & "$PSScriptRoot/test.ps1" -Configuration Release -SkipBuild }

    $publish = Join-Path $root "artifacts/publish"
    if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
    Invoke-Checked dotnet @("msbuild", "eng/publish.proj", "-nologo", "-p:Configuration=Release")
    Invoke-Checked dotnet @("run", "eng/tools/reference-sets.cs", "--", "profiles/versions.json", "src/RuntimeApi/SharpLabNext.Runtime/bin/Release/netstandard2.1/SharpLab.Runtime.dll", "artifacts/reference-sets", "artifacts/downloads")

    # Bake reads versions.json as the V variable.
    $versions = Get-Content -Raw "profiles/versions.json"
    [System.IO.File]::WriteAllText((Join-Path $root "artifacts/versions.bake.json"), "{`"variable`":{`"V`":{`"default`":$versions}}}")
    $env:PREFIX = $ImagePrefix
    $env:TAG = $Tag
    $env:ACCEPT_MICROSOFT_LICENSES = "yes"
    Invoke-Checked docker @("buildx", "bake", "-f", "docker-bake.hcl", "-f", "artifacts/versions.bake.json", "-f", "profiles/generated/workers.bake.json")

    Invoke-Checked dotnet @("run", "eng/tools/write-release.cs", "--", $root, $ImagePrefix, $Tag, "artifacts/release/$Tag")
}
finally {
    Pop-Location
}
