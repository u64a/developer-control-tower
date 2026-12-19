[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$notices = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'THIRD_PARTY_NOTICES.md') -Raw
$versions = @{}
foreach ($line in $notices -split '\r?\n') {
    if (-not $line.StartsWith('|')) { continue }
    $cells = $line.Trim('|').Split('|').Trim()
    if ($cells[0] -in 'Component', '---') { continue }
    if ($cells.Count -ne 4 -or $cells -contains '') {
        throw "Incomplete component row in THIRD_PARTY_NOTICES.md: $line"
    }
    $versions.Add($cells[0], $cells[1])
}

# The Desktop graphs include transitive dependencies but not test-only packages.
$shipped = @{}
foreach ($rid in 'win-x64', 'win-arm64') {
    $path = Join-Path $PSScriptRoot "src\ControlTower.Desktop\packages.$rid.lock.json"
    $lock = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    foreach ($target in $lock.dependencies.PSObject.Properties) {
        foreach ($package in $target.Value.PSObject.Properties) {
            if ($package.Value.type -eq 'Project') { continue }
            $name = $package.Name
            $version = $package.Value.resolved
            if ($shipped.ContainsKey($name) -and $shipped[$name] -ne $version) {
                throw "Conflicting release versions for $name ($($shipped[$name]) and $version)."
            }
            $shipped[$name] = $version
        }
    }
}

$runtime = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'licenses') -Directory -Filter 'dotnet-runtime-*')
if ($runtime.Count -ne 1) { throw 'Expected one versioned .NET runtime licence directory.' }
$runtimeName = '.NET Runtime and Windows Desktop Runtime'
$shipped[$runtimeName] = $runtime[0].Name -replace '^dotnet-runtime-', ''

$issues = @(
    foreach ($name in $shipped.Keys) {
        $version = $shipped[$name]
        if ($versions[$name] -ne $version) {
            "Expected a notice for $name $version."
        }

        if ($name -eq $runtimeName) { continue }

        # Both Microsoft.Extensions packages share one tagged licence link.
        $label = if ($name -like 'Microsoft.Extensions.*') { 'Microsoft.Extensions' } else { $name }
        $source = [regex]::Escape($label)
        $tag = [regex]::Escape($version)
        if ($notices -notmatch "(?m)^- ${source}:\s*<https://github\.com/[^>\s]+/blob/(?:v|release-)?$tag/[^>\s]+>") {
            "Review the licence source link for $label $version."
        }
    }
    foreach ($name in $versions.Keys) {
        if (-not $shipped.ContainsKey($name)) {
            "Unexpected component in the release table: $name."
        }
    }
)
if ($issues.Count -gt 0) {
    throw "Update THIRD_PARTY_NOTICES.md:`n$($issues -join "`n")"
}

Write-Host 'Third-party notices match both release graphs.' -ForegroundColor Green
