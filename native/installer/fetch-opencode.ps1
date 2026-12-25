param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$version = '1.19.6'
$expectedLength = 213026184L
$expectedHash = '9A735720499BFAED8FC62DB6F45123AEBFF929F33AF885038068E8068DA51CF5'
$url = "https://registry.npmjs.org/opencode-windows-x64/-/opencode-windows-x64-$version.tgz"
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
$temporaryPath = "$OutputPath.$([guid]::NewGuid().ToString('N')).tmp"
$client = [Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromMinutes(10)

try {
    $response = $client.GetAsync($url, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    $null = $response.EnsureSuccessStatusCode()
    $payload = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    $gzip = [IO.Compression.GZipStream]::new($payload, [IO.Compression.CompressionMode]::Decompress)
    $archive = [System.Formats.Tar.TarReader]::new($gzip)
    $found = $false
    try {
        while ($entry = $archive.GetNextEntry($false)) {
            if ($entry.Name -ne 'package/bin/opencode.exe' -or $null -eq $entry.DataStream) { continue }
            if ($entry.Length -ne $expectedLength) { throw 'OpenCode package length mismatch.' }
            $output = [IO.File]::Open($temporaryPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            try {
                $entry.DataStream.CopyTo($output)
                $output.Flush()
                $output.Position = 0
                $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($output))
            }
            finally { $output.Dispose() }
            if ($hash -ne $expectedHash) { throw 'OpenCode package checksum mismatch.' }
            New-Item -ItemType Directory -Path (Split-Path -Parent $OutputPath) -Force | Out-Null
            Move-Item -LiteralPath $temporaryPath -Destination $OutputPath -Force
            $found = $true
            break
        }
        if (-not $found) { throw 'OpenCode executable was not found in the npm package.' }
    }
    finally {
        $archive.Dispose()
        $gzip.Dispose()
        $payload.Dispose()
        $response.Dispose()
    }
}
finally {
    $client.Dispose()
    if (Test-Path -LiteralPath $temporaryPath) { Remove-Item -LiteralPath $temporaryPath -Force }
}
