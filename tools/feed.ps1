[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidatePattern("^\d+\.\d+\.\d+$")]
    [string]$Version,

    [string]$Notes = ""
)

# Kept as the entry point for the release workflow. All work (GitHub release,
# asset upload, feed.json in branch releases) lives in tools/publish.ps1.
$ErrorActionPreference = "Stop"

if (-not $Notes) {
    $notesFile = Join-Path (Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))) "dist\releases") ("Triada-" + $Version + ".notes.txt")
    if (Test-Path -LiteralPath $notesFile) {
        $Notes = [IO.File]::ReadAllText($notesFile, [Text.Encoding]::UTF8).Trim()
    }
}

& (Join-Path $PSScriptRoot "publish.ps1") -Version $Version -Notes $Notes -SkipLocal

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
