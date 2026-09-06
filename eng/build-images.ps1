[CmdletBinding()]
param(
    [string]$ImagePrefix = "sharplabnext",
    [string]$SourceRevision,
    [string]$Target,
    [ValidateRange(1, 8)]
    [int]$MaxParallel = 5,
    [switch]$AcceptMicrosoftLicenses,
    [switch]$Offline,
    [switch]$PlanOnly,
    [switch]$All,
    [switch]$CleanupRegistry
)

$ErrorActionPreference = "Stop"
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$arguments = @(
    (Join-Path $repositoryRoot "eng/build-images.mjs"),
    "--repository-root", $repositoryRoot
)
if ($CleanupRegistry) {
    $arguments += "--cleanup-registry"
}
else {
    $arguments += @("--image-prefix", $ImagePrefix, "--max-parallel", [string]$MaxParallel)
    if (-not [string]::IsNullOrWhiteSpace($SourceRevision)) { $arguments += @("--source-revision", $SourceRevision) }
    if (-not [string]::IsNullOrWhiteSpace($Target)) { $arguments += @("--target", $Target) }
    if ($AcceptMicrosoftLicenses) { $arguments += "--accept-microsoft-licenses" }
    if ($Offline) { $arguments += "--offline" }
    if ($PlanOnly) { $arguments += "--plan-only" }
    if ($All) { $arguments += "--all" }
}

& node @arguments
if ($LASTEXITCODE -ne 0) {
    if ($CleanupRegistry) { throw "SharpLabNext local release registry cleanup failed." }
    throw "SharpLabNext image build failed."
}
