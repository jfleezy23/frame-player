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

    # A release candidate can be validated before its runtime archive is published.
    $fixturePayload = Join-Path $workspace "playback-payload"
    $fixtureArtifacts = Join-Path $workspace "artifacts"
    New-Item -ItemType Directory -Path $fixturePayload, $fixtureArtifacts | Out-Null
    $playbackFiles = @{}
    foreach ($name in @("avcodec-62.dll", "avformat-62.dll", "avutil-60.dll",
        "libwinpthread-1.dll", "swresample-6.dll", "swscale-9.dll")) {
        $path = Join-Path $fixturePayload $name
        Set-Content -LiteralPath $path -Value "Archive restore fixture for $name"
        $playbackFiles[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    }
    $archive = Join-Path $fixtureArtifacts "playback-candidate.zip"
    Compress-Archive -Path (Join-Path $fixturePayload "*.dll") -DestinationPath $archive
    $fixtureManifestPath = Join-Path $workspace "playback-manifest.json"
    $fixtureManifest = @{
        assetName = "playback-candidate.zip"
        assetSha256 = ""
        files = $playbackFiles
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Ensure-DevRuntime.ps1") -Destination $sandboxScripts -Force
    $restoreRuntime = Join-Path $sandboxScripts "Ensure-DevRuntime.ps1"
    $fixtureManifest | ConvertTo-Json | Set-Content -LiteralPath $fixtureManifestPath
    Assert-Rejected -ExpectedError "missing assetSha256" -Command {
        & $restoreRuntime -ManifestPath $fixtureManifestPath
    }
    $fixtureManifest.assetSha256 = "not-a-hash"
    $fixtureManifest | ConvertTo-Json | Set-Content -LiteralPath $fixtureManifestPath
    Assert-Rejected -ExpectedError "64 hexadecimal digits" -Command {
        & $restoreRuntime -ManifestPath $fixtureManifestPath
    }
    $fixtureManifest.assetSha256 = "0" * 64
    $fixtureManifest | ConvertTo-Json | Set-Content -LiteralPath $fixtureManifestPath
    Assert-Rejected -ExpectedError "archive failed SHA256" -Command {
        & $restoreRuntime -ManifestPath $fixtureManifestPath
    }
    $fixtureManifest.assetSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    $fixtureManifest.assetName = "missing-candidate.zip"
    $fixtureManifest | ConvertTo-Json | Set-Content -LiteralPath $fixtureManifestPath
    Assert-Rejected -ExpectedError "missing both tag and assetUrl" -Command {
        & $restoreRuntime -ManifestPath $fixtureManifestPath
    }
    $fixtureManifest.assetName = "playback-candidate.zip"
    $fixtureManifest | ConvertTo-Json | Set-Content -LiteralPath $fixtureManifestPath
    & $restoreRuntime -ManifestPath $fixtureManifestPath
    foreach ($entry in $playbackFiles.GetEnumerator()) {
        $restoredPath = Join-Path $workspace "Runtime\ffmpeg\$($entry.Key)"
        if ((Get-FileHash -LiteralPath $restoredPath -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "Offline playback runtime restore staged unexpected bytes for $($entry.Key)."
        }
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
