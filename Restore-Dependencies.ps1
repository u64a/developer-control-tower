[CmdletBinding()]
param(
    [switch]$UpdateLocks
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$mode = if ($UpdateLocks) { '--force-evaluate' } else { '--locked-mode' }
Push-Location -LiteralPath $PSScriptRoot
try {
    # Match Build-ReleasePackages.ps1. Restore the portable solution last so
    # the next --no-restore build uses the ordinary project assets.
    $project = 'src\ControlTower.Desktop\ControlTower.Desktop.csproj'
    foreach ($rid in 'win-x64', 'win-arm64') {
        dotnet restore $project -r $rid $mode `
            -p:PublishReadyToRun=true `
            -p:SelfContained=true `
            "-p:NuGetLockFilePath=packages.$rid.lock.json" `
            --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "The $rid restore failed ($mode)."
        }
    }

    dotnet restore DeveloperControlTower.sln $mode --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "The solution restore failed ($mode)."
    }
}
finally {
    Pop-Location
}
