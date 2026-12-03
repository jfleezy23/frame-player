param(
    [string[]]$ScriptPaths = @(
        "scripts\Build-RustFfmpegProbe.ps1",
        "scripts\ffmpeg\Build-FFmpeg-8.1.ps1",
        "scripts\ffmpeg\Build-FFmpeg-ExportRuntime-8.1.ps1",
        "scripts\ffmpeg\Build-FFmpeg-Tools-8.1.ps1",
        "scripts\Ensure-DevRuntime.ps1",
        "scripts\Ensure-DevExportTools.ps1",
        "scripts\Ensure-DevExportRuntime.ps1",
        "scripts\Package-UnifiedWindows.ps1",
        "scripts\Run-UnifiedWindowsRustCorpus.ps1",
        "scripts\Assert-ExpectedTrxResults.ps1",
        "scripts\Test-WindowsReleaseGates.ps1",
        "scripts\Test-WorkflowActionPinning.ps1"
    )
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$parseErrors = New-Object System.Collections.Generic.List[object]

foreach ($relativePath in $ScriptPaths) {
    $resolvedPath = Join-Path $repoRoot $relativePath
    if (-not (Test-Path -LiteralPath $resolvedPath)) {
        throw "Required harness script not found: $relativePath"
    }

    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($resolvedPath, [ref]$tokens, [ref]$errors)

    foreach ($parseError in @($errors)) {
        [void]$parseErrors.Add([pscustomobject]@{
            File = $resolvedPath
            Message = $parseError.Message
            Line = $parseError.Extent.StartLineNumber
            Column = $parseError.Extent.StartColumnNumber
        })
    }
}

if ($parseErrors.Count -gt 0) {
    $details = $parseErrors | ForEach-Object {
        "{0}:{1}:{2} {3}" -f $_.File, $_.Line, $_.Column, $_.Message
    }

    throw "Harness script syntax validation failed.`n$($details -join [Environment]::NewLine)"
}

Write-Host "Repository harness scripts are present and syntactically valid."
