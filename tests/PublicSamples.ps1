# Pass a folder containing the two public raw.pixls.us fixtures, named 4466.ARW and 4467.ARW.
param([Parameter(Mandatory=$true)][string]$Samples)
$ErrorActionPreference = 'Stop'
$fixtures = @{
    '4466.ARW' = '4012536ee0f938d8c5c5e932bb7953a03134abbd9f3f4c664cb2526c1903d492'
    '4467.ARW' = 'ebc775fd757a853d018c18664fda4258be87a9597af3f7a260182ddbcbec985e'
}
$files = foreach ($name in $fixtures.Keys) {
    $file = (Resolve-Path -LiteralPath (Join-Path $Samples $name)).Path
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $fixtures[$name]) {
        throw "Expected unmodified public fixture $name"
    }
    $file
}
$cli = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\bin\arw.exe')).Path
$temp = Join-Path ([IO.Path]::GetTempPath()) ('arwc-' + [Guid]::NewGuid().ToString('N'))
$converted = Join-Path $temp 'converted'
$restored = Join-Path $temp 'restored'
Write-Output "Test output: $temp"
& $cli auto -o $converted @files
if ($LASTEXITCODE) { throw 'Conversion failed.' }
& $cli auto -o $restored $converted
if ($LASTEXITCODE) { throw 'Reverse conversion failed.' }
foreach ($name in $fixtures.Keys) {
    if ((Get-FileHash -LiteralPath (Join-Path $restored $name) -Algorithm SHA256).Hash -ne $fixtures[$name]) {
        throw "Round trip mismatch: $name"
    }
}
foreach ($dir in $converted, $restored) {
    $report = @(Get-ChildItem -LiteralPath $dir -Filter '*.csv')
    if ($report.Count -ne 1) { throw 'Missing report.' }
    $rows = @(Import-Csv -LiteralPath $report[0].FullName)
    if ($rows.Count -ne 2) { throw 'Missing record.' }
    foreach ($row in $rows) {
        $inHash = if ($dir -eq $converted) { $fixtures[$row.File] } else {
            (Get-FileHash -LiteralPath (Join-Path $converted $row.File) -Algorithm SHA256).Hash
        }
        if ($row.OriginalSHA256 -ne $inHash -or $row.RoundTripSHA256 -ne $inHash -or
            $row.OutputSHA256 -ne (Get-FileHash -LiteralPath (Join-Path $dir $row.File) -Algorithm SHA256).Hash) {
            throw "Report hash mismatch: $($row.File)"
        }
    }
}
Write-Output 'PASS 4466 and 4467, both directions, all report digests.'
