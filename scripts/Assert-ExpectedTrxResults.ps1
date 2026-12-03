param(
    [Parameter(Mandatory = $true)]
    [string]$Path,

    [Parameter(Mandatory = $true)]
    [string[]]$ExpectedTestNames
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "Missing TRX: '$Path'."
}

[xml]$trx = Get-Content -LiteralPath $Path -Raw
$namespaces = [System.Xml.XmlNamespaceManager]::new($trx.NameTable)
$namespaces.AddNamespace("trx", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
$results = $trx.SelectNodes("/trx:TestRun/trx:Results/trx:UnitTestResult", $namespaces)
if ($results.Count -ne $ExpectedTestNames.Count) {
    throw "Expected $($ExpectedTestNames.Count) test results, found $($results.Count) in '$Path'."
}

$actualTestNames = foreach ($result in $results) {
    if ($result.outcome -cne "Passed") {
        throw "Test '$($result.testName)' did not pass (outcome '$($result.outcome)') in '$Path'."
    }

    $result.testName
}

$differences = @(Compare-Object -ReferenceObject $ExpectedTestNames -DifferenceObject $actualTestNames -CaseSensitive)
if ($differences.Count -ne 0) {
    throw "Unexpected test names in '$Path': $($differences.InputObject -join ', ')."
}
