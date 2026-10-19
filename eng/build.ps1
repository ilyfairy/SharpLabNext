# Restores and builds the solution and the frontend on the host.
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$SkipFrontend
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

function Invoke-Checked([string]$FilePath, [string[]]$Arguments) {
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')" }
}

Push-Location $root
try {
    Invoke-Checked dotnet @("restore", "SharpLabNext.slnx", "--locked-mode")
    Invoke-Checked dotnet @("build", "SharpLabNext.slnx", "--configuration", $Configuration, "--no-restore")
    if (-not $SkipFrontend) {
        Invoke-Checked npm @("--prefix", "frontend", "ci", "--no-audit", "--no-fund")
        Invoke-Checked npm @("--prefix", "frontend", "run", "lint")
        Invoke-Checked npm @("--prefix", "frontend", "run", "build")
    }
}
finally {
    Pop-Location
}
