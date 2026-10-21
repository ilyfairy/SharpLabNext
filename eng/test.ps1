# Builds (unless -SkipBuild), materializes the reference sets the tests compile against, and runs all tests.
# -E2EBaseUrl additionally runs the end-to-end checks against a running deployment.
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$SkipBuild,
    [switch]$SkipFrontend,
    [string]$E2EBaseUrl
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Invoke-Checked([string]$FilePath, [string[]]$Arguments) {
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')" }
}

Push-Location $root
try {
    if (-not $SkipBuild) { & "$PSScriptRoot/build.ps1" -Configuration $Configuration -SkipFrontend:$SkipFrontend }

    $runtimeApi = "src/RuntimeApi/SharpLabNext.Runtime/bin/$Configuration/netstandard2.1/SharpLab.Runtime.dll"
    Invoke-Checked dotnet @("run", "eng/tools/reference-sets.cs", "--", "profiles/versions.json", $runtimeApi, "artifacts/reference-sets", "artifacts/downloads")

    Invoke-Checked dotnet @("run", "eng/tools/gsharp-tools.cs", "--", "profiles/versions.json", "artifacts/downloads", "artifacts/source-cache")
    Invoke-Checked dotnet @("test", "SharpLabNext.slnx", "--configuration", $Configuration, "--no-build")
    if (-not $SkipFrontend) { Invoke-Checked npm @("--prefix", "frontend", "run", "test", "--if-present") }

    if ($E2EBaseUrl) {
        Invoke-Checked dotnet @("run", "eng/smoke/gateway-compose.cs", "--", $E2EBaseUrl, "--full")
        Invoke-Checked dotnet @("run", "eng/smoke/gateway-compose.cs", "--", $E2EBaseUrl, "--security")
        Invoke-Checked dotnet @("run", "eng/smoke/runtime-failures.cs", "--", $E2EBaseUrl)
        if (-not $SkipFrontend) {
            $env:SHARPLABNEXT_E2E_BASE_URL = $E2EBaseUrl
            Invoke-Checked npm @("--prefix", "frontend", "run", "test:e2e")
        }
    }
}
finally {
    Pop-Location
}
