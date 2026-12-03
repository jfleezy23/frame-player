#Requires -Version 7.0
$ErrorActionPreference = "Stop"

function Assert-Rejected {
    param(
        [scriptblock]$Command,
        [string]$ExpectedError
    )

    try {
        & $Command
    }
    catch {
        if ($_.Exception.Message -notlike "*$ExpectedError*") {
            throw
        }

        return
    }

    throw "Expected rejection: $ExpectedError"
}

$workspace = (New-Item -ItemType Directory -Path (
    Join-Path ([IO.Path]::GetTempPath()) ("frameplayer-release-gates-" + [Guid]::NewGuid().ToString("N")))).FullName
try {
    # Run the real corpus entry point with an empty requested corpus and an
    # incidental sample. Runtime restore must never be reached.
    $sandboxScripts = Join-Path $workspace "scripts"
    $emptyCorpus = Join-Path $workspace "empty-corpus"
    $sampleDirectory = Join-Path $workspace "dist\Frame Player"
    New-Item -ItemType Directory -Path $sandboxScripts, $emptyCorpus, $sampleDirectory | Out-Null
    New-Item -ItemType File -Path (Join-Path $sampleDirectory "sample-test.mp4") | Out-Null
    Set-Content -LiteralPath (Join-Path $sandboxScripts "Ensure-DevRuntime.ps1") -Value 'throw "Unexpected runtime restore."'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Run-UnifiedWindowsRustCorpus.ps1") -Destination $sandboxScripts
    $sandboxRunner = Join-Path $sandboxScripts "Run-UnifiedWindowsRustCorpus.ps1"
    Assert-Rejected -ExpectedError "Corpus path does not exist" -Command {
        & $sandboxRunner -CorpusPath (Join-Path $workspace "missing-corpus") -SkipPackage
    }
    Assert-Rejected -ExpectedError "No supported corpus files were found" -Command {
        & $sandboxRunner -CorpusPath $emptyCorpus -SkipPackage
    }

    $validator = Join-Path $PSScriptRoot "Assert-ExpectedTrxResults.ps1"
    $trxPath = Join-Path $workspace "test.trx"
    $expectedTests = @("FramePlayer.Tests.First", "FramePlayer.Tests.Second")
    $firstPassed = '<UnitTestResult testName="FramePlayer.Tests.First" outcome="Passed" />'
    $secondPassed = '<UnitTestResult testName="FramePlayer.Tests.Second" outcome="Passed" />'
    $secondSkipped = '<UnitTestResult testName="FramePlayer.Tests.Second" outcome="NotExecuted" />'

    Assert-Rejected -ExpectedError "Missing TRX" -Command {
        & $validator -Path $trxPath -ExpectedTestNames $expectedTests
    }

    foreach ($case in @(
        @{ Results = ""; Error = "Expected 2 test results, found 0" }
        @{ Results = $firstPassed; Error = "Expected 2 test results, found 1" }
        @{ Results = $firstPassed + $firstPassed; Error = "Unexpected test names" }
        @{ Results = $firstPassed + $secondSkipped; Error = "did not pass" }
        @{ Results = $firstPassed + $secondPassed; Error = "" }
    )) {
        Set-Content -LiteralPath $trxPath -Value @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>$($case.Results)</Results>
</TestRun>
"@
        if ($case.Error) {
            Assert-Rejected -ExpectedError $case.Error -Command {
                & $validator -Path $trxPath -ExpectedTestNames $expectedTests
            }
        }
        else {
            & $validator -Path $trxPath -ExpectedTestNames $expectedTests
        }
    }

    Write-Host "Windows release-gate regressions passed."
}
finally {
    # The directory was created exclusively for this invocation.
    Remove-Item -LiteralPath $workspace -Recurse -Force
}
