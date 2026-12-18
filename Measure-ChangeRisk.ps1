#Requires -Version 7.0
[CmdletBinding()]
param([switch]$Check)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-Coverage($Report, $Methods) {
    [xml]$document = Get-Content -LiteralPath $Report -Raw
    $modules = @()
    foreach ($module in $document.SelectNodes('/CoverageSession/Modules/Module')) {
        $name = $module.ModuleName
        if ($name -notin 'ControlTower.Core', 'ControlTower.Infrastructure', 'ControlTower.Desktop') { continue }
        $hasPoints = $false
        $files = @{}
        foreach ($file in $module.SelectNodes('Files/File')) {
            $relative = [IO.Path]::GetRelativePath($PSScriptRoot, $file.fullPath)
            if ($relative -like "src\$name\*.cs" -and $relative -notlike '*\obj\*') {
                $files[$file.uid] = $relative
            }
        }

        foreach ($method in $module.SelectNodes('Classes/Class/Methods/Method')) {
            $file = $files[$method.FileRef.uid]
            if (!$file) { continue }
            $signature = $method.GetElementsByTagName('Name')[0].InnerText
            $key = "$file|$signature"
            if (!$Methods.ContainsKey($key)) {
                $Methods[$key] = @{
                    Layer = $name.Split('.')[-1]; File = $file; Signature = $signature
                    Lines = @{}; Outcomes = @{}; CoverletCC = [int]$method.cyclomaticComplexity
                }
            }
            $entry = $Methods[$key]
            foreach ($point in $method.SelectNodes('SequencePoints/SequencePoint')) {
                $hasPoints = $true
                $line = [int]$point.sl
                $entry.Lines[$line] = $entry.Lines[$line] -or [int]$point.vc -gt 0
            }
            # Offsets can repeat in nested functions mapped to different lines.
            foreach ($point in $method.SelectNodes('BranchPoints/BranchPoint')) {
                $decision = "$($point.sl):$($point.offset)"
                if (!$entry.Outcomes.ContainsKey($decision)) { $entry.Outcomes[$decision] = @{} }
                $paths = $entry.Outcomes[$decision]
                $paths[$point.path] = $paths[$point.path] -or [int]$point.vc -gt 0
            }
        }
        if (!$hasPoints) { throw "No production source points for $name in $Report." }
        $modules += $name
    }
    return $modules
}

Push-Location -LiteralPath $PSScriptRoot
try {
    $output = Join-Path $PSScriptRoot '.artifacts\change-risk'
    $run = Join-Path $output ([guid]::NewGuid().ToString('N'))
    dotnet test DeveloperControlTower.sln -c Debug --no-restore --nologo `
        --collect:'XPlat Code Coverage;Format=opencover' --results-directory $run -- `
        DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.SkipAutoProps=true `
        'DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.ExcludeByFile=**/*.g.cs,**/*.g.i.cs,**/obj/**'
    if ($LASTEXITCODE) { throw 'Coverage test run failed.' }

    $reports = @(Get-ChildItem -LiteralPath $run -Recurse -File -Filter 'coverage.opencover.xml')
    if ($reports.Count -ne 2) { throw 'Expected one coverage report from each test project.' }
    $methods = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $modules = foreach ($report in $reports) {
        Read-Coverage $report.FullName $methods
    }
    foreach ($name in 'ControlTower.Core', 'ControlTower.Infrastructure') {
        if (@($modules -eq $name).Count -ne 2) { throw "Missing coverage for $name." }
    }
    if ('ControlTower.Desktop' -notin $modules) { throw 'Missing Desktop coverage.' }

    $lines = @{ Core = @{}; Infrastructure = @{}; Desktop = @{} }
    $scores = foreach ($m in $methods.Values) {
        $total = $m.Lines.Count
        if (!$total) { continue }
        $covered = 0
        $layerLines = $lines[$m.Layer]
        foreach ($line in $m.Lines.GetEnumerator()) {
            $key = "$($m.File):$($line.Key)"
            $layerLines[$key] = $layerLines[$key] -or $line.Value
            if ($line.Value) { $covered++ }
        }
        $cc = 1
        foreach ($paths in $m.Outcomes.Values) { $cc += $paths.Count - 1 }
        $miss = [Math]::Pow(($total - $covered) / $total, 3)
        $risk = $cc + $cc * $cc * $miss
        [pscustomobject]@{
            Layer = $m.Layer; File = $m.File; Line = ($m.Lines.Keys | Measure-Object -Minimum).Minimum
            CC = $cc; Lines = $total; Covered = $covered; Coverage = [Math]::Round(100 * $covered / $total, 2)
            CRAP = [Math]::Round($risk, 4); AtLeast30 = $risk -ge 30; AtLeast100 = $risk -ge 100
            Coverlet_CC = $m.CoverletCC; Signature = $m.Signature
        }
    }
    $csv = Join-Path $output 'scores.csv'
    $scores | Sort-Object @{Expression='CRAP'; Descending=$true}, File, Line, Signature |
        Export-Csv -LiteralPath $csv
    Write-Host "Method scores: $csv"
    $summary = foreach ($layer in 'Core', 'Infrastructure', 'Desktop', 'All') {
        $rows = @($scores | Where-Object { $layer -eq 'All' -or $_.Layer -eq $layer })
        $hits = if ($layer -eq 'All') { foreach ($table in $lines.Values) { $table.Values } } else { $lines[$layer].Values }
        if (!$rows.Count -or $true -notin $hits) { throw "No usable coverage for $layer." }
        [pscustomobject]@{
            Layer = $layer; Methods = $rows.Count
            LinePct = [Math]::Round(100 * @($hits -eq $true).Count / $hits.Count, 2)
            CRAP30 = @($rows | Where-Object AtLeast30).Count
            CRAP100 = @($rows | Where-Object AtLeast100).Count
            CC30 = @($rows | Where-Object CC -ge 30).Count
        }
    }
    $summary | Format-Table -AutoSize | Out-Host
    $all = $summary[-1]
    if ($Check -and ($all.CRAP30 -gt 165 -or $all.CRAP100 -gt 41 -or $all.CC30 -gt 11)) {
        throw 'Change-risk budget exceeded. Review the highest scores in scores.csv.'
    }
}
finally {
    if ($run -and (Test-Path -LiteralPath $run)) {
        Remove-Item -LiteralPath $run -Recurse -Force
    }
    Pop-Location
}
