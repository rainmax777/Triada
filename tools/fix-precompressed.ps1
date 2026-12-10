param(
    [Parameter(Mandatory = $true)]
    [string]$Root
)

# The .NET build can leave a broken .gz in the obj cache (a file of zeros) and
# copy it into the published build. Check every .gz next to its source file and
# rebuild it with normal gzip when it cannot be decompressed.
$ErrorActionPreference = 'Stop'
# MSBuild passes PublishDir with a trailing backslash; in a quoted argument it
# can also leave a closing quote in the value. Trim both before using the path.
$Root = $Root.Trim().TrimEnd('"').TrimEnd('\')
$wwwroot = Join-Path $Root 'wwwroot'
if (-not (Test-Path -LiteralPath $wwwroot)) { exit 0 }

$fixed = 0
Get-ChildItem -LiteralPath $wwwroot -Recurse -File -Filter '*.gz' | ForEach-Object {
    $gz = $_.FullName
    $source = $gz.Substring(0, $gz.Length - 3)
    if (-not (Test-Path -LiteralPath $source)) { return }

    $valid = $false
    try {
        $read = [IO.File]::OpenRead($gz)
        try {
            $unzip = New-Object IO.Compression.GZipStream($read, [IO.Compression.CompressionMode]::Decompress)
            try {
                $buffer = New-Object byte[] 4096
                while ($unzip.Read($buffer, 0, $buffer.Length) -gt 0) { }
                $valid = $true
            } finally { $unzip.Dispose() }
        } finally { $read.Dispose() }
    } catch {
        $valid = $false
    }
    if ($valid) { return }

    $temp = $gz + '.tmp'
    $inFile = [IO.File]::OpenRead($source)
    try {
        $outFile = [IO.File]::Create($temp)
        try {
            $zip = New-Object IO.Compression.GZipStream($outFile, [IO.Compression.CompressionLevel]::Optimal, $false)
            try { $inFile.CopyTo($zip) } finally { $zip.Dispose() }
        } finally { $outFile.Dispose() }
    } finally { $inFile.Dispose() }

    Move-Item -LiteralPath $temp -Destination $gz -Force
    $fixed++
    Write-Host ("  rebuilt gzip: " + $gz.Substring($wwwroot.Length).TrimStart('\', '/'))
}

if ($fixed -gt 0) { Write-Host ("  fixed gzip files: " + $fixed) }
