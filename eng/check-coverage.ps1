# Enforces the coverage gates from the Cobertura reports produced by
# `dotnet test --collect:"XPlat Code Coverage"`.
#
# Three gates are intentional:
#   * Protocol primitives: 80% line coverage. These are the byte-level
#     decoders, parameter formatting and reader primitives that can be fully
#     exercised offline. (Raised from the Rust driver's 70% parity gate.)
#   * Overall driver: a ratcheting floor (70% line). Bulk copy, external
#     tables and parts of the catalog/DDL surface require a live appliance
#     and are exercised by the conformance profile instead.
#   * Branch coverage: derived from the per-line condition data in the
#     Cobertura reports, so a line gate cannot be passed by touching lines
#     without exercising their alternatives.
# Raise thresholds only after checking comparable Windows and Linux runs.
[CmdletBinding()]
param(
    [string]$ResultsDirectory = 'TestResults/coverage',
    [double]$OverallMinimum = 70,
    [double]$CoreMinimum = 80,
    [double]$BranchMinimum = 60
)

$ErrorActionPreference = 'Stop'

$reports = @(Get-ChildItem -Path $ResultsDirectory -Recurse -Filter coverage.cobertura.xml -File -ErrorAction SilentlyContinue)
if ($reports.Count -eq 0) {
    throw "No coverage.cobertura.xml found under '$ResultsDirectory'."
}

# A partial class may have several files with the same line numbers.
# Keep the best hit count per physical line across reports.
$lines = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
foreach ($report in $reports) {
    [xml]$document = Get-Content -LiteralPath $report.FullName
    foreach ($package in $document.coverage.packages.package) {
        if ($package.name -cne 'JustyBase.NetezzaDriver') { continue }
        foreach ($class in $package.classes.class) {
            $file = ([string]$class.filename).Replace('\', '/')
            if (!$file) { throw "Missing source filename in $report" }
            foreach ($method in $class.methods.method) {
                foreach ($line in $method.lines.line) {
                    $key = '{0}|{1}|{2}' -f $package.name, $file, $line.number
                    $hits = [int]$line.hits
                    if (!$lines.ContainsKey($key)) {
                        $lines[$key] = [pscustomobject]@{
                            Class         = [string]$class.name
                            Hits          = $hits
                            BranchCovered = 0
                            BranchValid   = 0
                        }
                    }
                    $entry = $lines[$key]
                    $entry.Hits = [Math]::Max($entry.Hits, $hits)
                    # Counts alone cannot identify overlapping branch hits across runs.
                    if ($line.GetAttribute('condition-coverage') -match '\((\d+)/(\d+)\)') {
                        $entry.BranchCovered = [Math]::Max($entry.BranchCovered, [int]$Matches[1])
                        $entry.BranchValid = [Math]::Max($entry.BranchValid, [int]$Matches[2])
                    }
                }
            }
        }
    }
}

if ($lines.Count -eq 0) {
    throw "Coverage reports under '$ResultsDirectory' contain no line data."
}

$coreClasses = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($name in @(
        'NzReadBuffer',
        'ProtocolLengthValidator',
        'ProtocolCountingStream',
        'DbosTupleDesc',
        'RowDescriptionMessage',
        'RowValue',
        'NzConnectionHelpers',
        'NzParameterHelper',
        'NzParameter',
        'NzParameterCollection',
        'NzCommand',
        'NzDataReader'
    )) {
    [void]$coreClasses.Add($name)
}

$overallTotal = 0
$overallCovered = 0
$overallBranchCovered = 0
$overallBranchValid = 0
$coreTotal = 0
$coreCovered = 0
$coreBranchCovered = 0
$coreBranchValid = 0

foreach ($entry in $lines.Values) {
    $shortName = ($entry.Class -split '\.')[-1]
    $isCore = $coreClasses.Contains($shortName) -or $entry.Class.Contains('.TypeConvertions.', [StringComparison]::Ordinal)

    $overallTotal++
    if ($entry.Hits -gt 0) { $overallCovered++ }
    $overallBranchCovered += $entry.BranchCovered
    $overallBranchValid += $entry.BranchValid

    if ($isCore) {
        $coreTotal++
        if ($entry.Hits -gt 0) { $coreCovered++ }
        $coreBranchCovered += $entry.BranchCovered
        $coreBranchValid += $entry.BranchValid
    }
}

if (!$coreTotal) { throw "Missing protocol primitive coverage." }

function Format-Rate([int]$Covered, [int]$Total) {
    if ($Total -eq 0) { return 'n/a' }
    return '{0:P2}' -f ($Covered / $Total)
}

function Format-Line([string]$Label, [int]$Covered, [int]$Total, [double]$Minimum) {
    $rate = if ($Total -eq 0) { 100.0 } else { 100.0 * $Covered / $Total }
    $status = if ($rate -ge $Minimum) { 'PASS' } else { 'FAIL' }
    return '{0,-22} {1,8}  ({2}/{3})  minimum {4,5:P1}  {5}' -f `
        $Label, (Format-Rate $Covered $Total), $Covered, $Total, ($Minimum / 100.0), $status
}

$overallRate = if ($overallTotal -eq 0) { 100.0 } else { 100.0 * $overallCovered / $overallTotal }
$coreRate = if ($coreTotal -eq 0) { 100.0 } else { 100.0 * $coreCovered / $coreTotal }
$branchRate = if ($overallBranchValid -eq 0) { 100.0 } else { 100.0 * $overallBranchCovered / $overallBranchValid }
$coreBranchRate = if ($coreBranchValid -eq 0) { 100.0 } else { 100.0 * $coreBranchCovered / $coreBranchValid }

$summary = @(
    (Format-Line 'Overall driver' $overallCovered $overallTotal $OverallMinimum),
    (Format-Line 'Protocol primitives' $coreCovered $coreTotal $CoreMinimum),
    (Format-Line 'Branches (overall)' $overallBranchCovered $overallBranchValid $BranchMinimum),
    (Format-Line 'Branches (core)' $coreBranchCovered $coreBranchValid $BranchMinimum)
)
$summary | ForEach-Object { Write-Host $_ }

if ($env:GITHUB_STEP_SUMMARY) {
    @('## Coverage', '', '```', $summary, '```', '') | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}

if ($overallRate -lt $OverallMinimum -or $coreRate -lt $CoreMinimum -or $branchRate -lt $BranchMinimum -or $coreBranchRate -lt $BranchMinimum) {
    exit 1
}
exit 0
