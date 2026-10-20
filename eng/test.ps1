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

    # The G# worker tests run the pinned compilers and language servers (the worker image builds the same commits).
    $versions = Get-Content -Raw "profiles/versions.json" | ConvertFrom-Json
    foreach ($gsharp in $versions.toolchains.gsharp) {
        $source = "artifacts/source-cache/gsharp-v$($gsharp.version)"
        if ((Test-Path "$source/out/bin/Release/Compiler/gsc.dll") -and (Test-Path "$source/out/bin/Release/LanguageServer/GSharp.LanguageServer.dll")) { continue }
        $archive = "artifacts/downloads/gsharp-$($gsharp.commit).tar.gz"
        if (-not (Test-Path $archive)) {
            New-Item -ItemType Directory -Force "artifacts/downloads" | Out-Null
            Invoke-WebRequest "https://codeload.github.com/$($gsharp.repo)/tar.gz/$($gsharp.commit)" -OutFile $archive
        }
        if ((Get-FileHash -Algorithm SHA256 $archive).Hash -ne $gsharp.sha256) { throw "$archive does not match the pinned G# v$($gsharp.version) SHA-256." }
        New-Item -ItemType Directory -Force $source | Out-Null
        Invoke-Checked tar @("-xzf", $archive, "-C", $source, "--strip-components=1")
        foreach ($project in @("src/Compiler/Compiler.csproj", "src/LanguageServer/LanguageServer.csproj")) {
            Invoke-Checked dotnet @("restore", "$source/$project", "--configfile", "$source/nuget.config")
            Invoke-Checked dotnet @("build", "$source/$project", "-c", "Release", "--no-restore", "/p:SourceRevisionId=$($gsharp.commit)", "/p:Version=$($gsharp.version)")
        }
    }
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
