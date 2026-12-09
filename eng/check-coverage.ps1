# Enforces the coverage gates from the Cobertura reports produced by
# `dotnet test --collect:"XPlat Code Coverage"`.
#
# Three gates are intentional:
#   * Protocol primitives: 75% line coverage. These are the byte-level
#     decoders, parameter formatting and reader primitives that can be fully
#     exercised offline. (Raised from the Rust driver's 70% parity gate.)
#   * Overall driver: a ratcheting floor (60% line). Bulk copy, external
#     tables and parts of the catalog/DDL surface require a live appliance
#     and are exercised by the conformance profile instead.
#   * Branch coverage: derived from the per-line condition data in the
#     Cobertura reports, so a line gate cannot be passed by touching lines
#     without exercising their alternatives.
# Gates sit a few points below the measured baseline (overall ~63% line /
# ~53% branch, core ~79% line / ~70% branch) to absorb platform variance
# between the windows and ubuntu runners; raise them as coverage grows.
[CmdletBinding()]
param(
    [string]$ResultsDirectory = 'TestResults/coverage',
    [double]$OverallMinimum = 60,
    [double]$CoreMinimum = 75,
    [double]$BranchMinimum = 50
)

$ErrorActionPreference = 'Stop'

$reports = @(Get-ChildItem -Path $ResultsDirectory -Recurse -Filter coverage.cobertura.xml -File -ErrorAction SilentlyContinue)
if ($reports.Count -eq 0) {
    throw "No coverage.cobertura.xml found under '$ResultsDirectory'."
}

# Merge reports by class + source line, keeping the highest hit count. This
# handles multi-target runs and repeated test invocations without double
# counting the same line.
$lines = @{}
foreach ($report in $reports) {
    [xml]$document = Get-Content -LiteralPath $report.FullName
    foreach ($package in $document.coverage.packages.package) {
        foreach ($class in $package.classes.class) {
            foreach ($method in $class.methods.method) {
                foreach ($line in $method.lines.line) {
                    $key = '{0}|{1}' -f $class.name, $line.number
                    $hits = [int]$line.hits
                    if (-not $lines.ContainsKey($key) -or $hits -gt $lines[$key].Hits) {
                        # Cobertura line branch data: condition-coverage="50% (1/2)".
                        $branchCovered = 0
                        $branchValid = 0
                        $conditionCoverage = $line.GetAttribute('condition-coverage')
                        if ($conditionCoverage -match '\((\d+)/(\d+)\)') {
                            $branchCovered = [int]$Matches[1]
                            $branchValid = [int]$Matches[2]
                        }
                        $lines[$key] = [pscustomobject]@{
                            Class         = [string]$class.name
                            Hits          = $hits
                            BranchCovered = $branchCovered
                            BranchValid   = $branchValid
                        }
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
