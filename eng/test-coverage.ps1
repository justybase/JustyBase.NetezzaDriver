$ErrorActionPreference = 'Stop'
$summary = $env:GITHUB_STEP_SUMMARY
$root = [System.IO.Directory]::CreateTempSubdirectory().FullName
try {
    $env:GITHUB_STEP_SUMMARY = $null
    foreach ($run in 1, 2) {
        $dir = New-Item -ItemType Directory -Path "$root/$run"
        $file = if ($run -eq 1) { 'src\a.cs' } else { 'src/a.cs' }
        $covered = $run - 1
        @"
<coverage><packages>
<package name="JustyBase.NetezzaDriver"><classes>
<class name="Driver.NzCommand" filename="$file"><methods><method><lines>
<line number="1" hits="$run" condition-coverage="50% (1/2)"/>
</lines></method></methods></class>
<class name="Driver.NzCommand" filename="src/b.cs"><methods><method><lines>
<line number="1" hits="0" condition-coverage="0% (0/2)"/>
<line number="2" hits="$covered"/>
</lines></method></methods></class>
</classes></package>
<package name="JustyBase.NetezzaDriver.TestSupport"><classes>
<class name="Helper" filename="helper.cs"><methods><method><lines>
<line number="3" hits="1"/>
</lines></method></methods></class>
</classes></package>
</packages></coverage>
"@ | Set-Content -LiteralPath "$dir/coverage.cobertura.xml"
    }
    $output = & pwsh -NoProfile -File "$PSScriptRoot/check-coverage.ps1" -ResultsDirectory $root -OverallMinimum 66 -CoreMinimum 66 -BranchMinimum 25
    if ($LASTEXITCODE -ne 0 -or ($output -match '\(2/3\)').Count -ne 2 -or ($output -match '\(1/4\)').Count -ne 2) {
        throw "Unexpected coverage summary $output"
    }
} finally {
    $env:GITHUB_STEP_SUMMARY = $summary
    [System.IO.Directory]::Delete($root, $true)
}
