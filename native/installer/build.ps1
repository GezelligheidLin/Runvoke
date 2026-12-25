param(
    [string]$OutputDirectory,
    [switch]$Migration
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$projectPath = Join-Path $repository 'native/Runvoke.WinUI/Runvoke.WinUI.csproj'
$project = [xml](Get-Content $projectPath -Raw)
$version = [string]$project.Project.PropertyGroup.Version
$fileVersion = [string]$project.Project.PropertyGroup.FileVersion
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repository 'native/Runvoke.WinUI/bin/nsis' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$payload = Join-Path $OutputDirectory ('payload-' + [guid]::NewGuid().ToString('N'))
$openCodePath = Join-Path $OutputDirectory ('opencode-' + [guid]::NewGuid().ToString('N') + '.exe')
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'Visual Studio MSBuild was not found.' }
$nsis = Join-Path ${env:ProgramFiles(x86)} 'NSIS/makensis.exe'
if (-not (Test-Path $nsis)) { throw 'NSIS was not found.' }
New-Item -ItemType Directory -Path $payload -Force | Out-Null
try {
    & (Join-Path $PSScriptRoot 'fetch-opencode.ps1') -OutputPath $openCodePath
    & $msbuild $projectPath -restore -t:Publish -p:Configuration=Release -p:Platform=x64 -p:RuntimeIdentifier=win-x64 "-p:RunvokeOpenCodePath=$openCodePath" "-p:PublishDir=$payload/" -v:m
    if ($LASTEXITCODE -ne 0) { throw 'Native publish failed.' }
    dotnet publish (Join-Path $repository 'native/Runvoke.Setup/Runvoke.Setup.csproj') -c Release -r win-x64 "-p:Version=$version" -p:StripSymbols=true -o $payload
    if ($LASTEXITCODE -ne 0) { throw 'Installer helper publish failed.' }
    foreach ($file in @('Runvoke.WinUI.exe', 'Runvoke.Setup.exe', 'coreclr.dll', 'Microsoft.UI.Xaml.dll', 'Runvoke.WinUI.pri', 'App.xbf', 'MainWindow.xbf', 'tools/opencode.exe')) {
        if (-not (Test-Path (Join-Path $payload $file))) { throw "Missing runtime file $file." }
    }
    Get-ChildItem $payload -Filter '*.pdb' -Recurse | Remove-Item
    $files = @(Get-ChildItem $payload -File -Recurse | ForEach-Object { $_.FullName.Substring($payload.Length + 1) })
    ConvertTo-Json -InputObject $files | Set-Content (Join-Path $payload 'install-files.json') -Encoding utf8
}
finally {
    if (Test-Path -LiteralPath $openCodePath) { Remove-Item -LiteralPath $openCodePath -Force }
}
$name = if ($Migration) { 'Runvoke-Migrate' } else { 'Runvoke-Setup' }
$setup = Join-Path $OutputDirectory "${name}_${version}_x64.exe"
if (Test-Path $setup) {
    try {
        $handle = [IO.File]::Open($setup, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $handle.Dispose()
    } catch {
        $setup = Join-Path $OutputDirectory ("${name}_${version}_x64_" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.exe')
    }
}
$arguments = @('/INPUTCHARSET', 'UTF8', "/DAPP_VERSION=$version", "/DFILE_VERSION=$fileVersion", "/DPAYLOAD_DIR=$payload", "/DOUTPUT_FILE=$setup")
if ($Migration) { $arguments += '/DMIGRATE_TAURI' }
& $nsis @arguments (Join-Path $PSScriptRoot 'runvoke.nsi')
if ($LASTEXITCODE -ne 0) { throw 'NSIS build failed.' }
Write-Output "Installer: $setup"
Write-Output 'Publisher signing is not configured. Release updates must be minisign signed before distribution.'
