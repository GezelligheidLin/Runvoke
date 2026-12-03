param(
    [Parameter(Mandatory = $true)][string]$Installer,
    [string]$InstallDirectory,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Installer).Path
if ([IO.Path]::GetExtension($path) -ne '.exe') { throw 'Use a Runvoke NSIS EXE installer.' }
if ($InstallDirectory -and ($InstallDirectory.Contains('"') -or $InstallDirectory.Contains("`n") -or -not [IO.Path]::IsPathRooted($InstallDirectory))) {
    throw 'InstallDirectory must be an absolute local directory without quotes or newlines.'
}
if ($VerifyOnly) {
    Write-Output 'Installer file exists. This check does not verify its publisher or update signature.'
    exit 0
}
$arguments = if ($InstallDirectory) { '/D=' + $InstallDirectory } else { '' }
$process = Start-Process -FilePath $path -ArgumentList $arguments -Wait -PassThru
exit $process.ExitCode
