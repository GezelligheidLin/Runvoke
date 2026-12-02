param(
    [Parameter(Mandatory = $true)][string]$Msix,
    [Parameter(Mandatory = $true)][string]$RuntimeMsix,
    [Parameter(Mandatory = $true)][string]$Certificate,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$logDirectory = Join-Path $env:TEMP 'Runvoke'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$logPath = Join-Path $logDirectory 'setup.log'

function Write-Log([string]$Message) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'o'), $Message
    Add-Content -Path $logPath -Value $line -Encoding UTF8
    Write-Host $Message
}

try {
    Write-Log '检查签名证书…'
    $certificateObject = Get-PfxCertificate -FilePath $Certificate
    if (-not $certificateObject) { throw '无法读取签名证书。' }
    $trusted = Get-ChildItem Cert:\CurrentUser\TrustedPeople -ErrorAction SilentlyContinue |
        Where-Object Thumbprint -eq $certificateObject.Thumbprint
    if (-not $trusted) {
        Import-Certificate -FilePath $Certificate -CertStoreLocation Cert:\CurrentUser\TrustedPeople | Out-Null
        Write-Log "已信任签名证书 $($certificateObject.Thumbprint)。"
    } else {
        Write-Log '签名证书已受信任。'
    }

    Write-Log '检查 .NET 8 运行时…'
    $coreRoot = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.NETCore.App'
    $net8 = Get-ChildItem $coreRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^8\.' } | Select-Object -First 1
    if (-not $net8) {
        Start-Process 'https://dotnet.microsoft.com/download/dotnet/8.0'
        throw '缺少 .NET 8 运行时，已打开下载页面。安装后请重新运行安装器。'
    }
    Write-Log "检测到 .NET 运行时 $($net8.Name)。"

    if ($VerifyOnly) {
        Write-Log '检查通过（未安装）。'
        exit 0
    }

    if (Get-Process -Name Runvoke.WinUI -ErrorAction SilentlyContinue) {
        throw '检测到 Runvoke 正在运行。请先退出应用并停止所有任务，再重新运行安装器。'
    }

    Write-Log '正在安装 Windows App Runtime 与 Runvoke…'
    Add-AppxPackage -Path $Msix -DependencyPath $RuntimeMsix -ForceApplicationShutdown
    Write-Log '安装完成。'

    $package = Get-AppxPackage -Name Runvoke | Select-Object -First 1
    if ($package) {
        Start-Process ('shell:AppsFolder\' + $package.PackageFamilyName + '!App')
    }
    exit 0
}
catch {
    $_ | Out-String | Add-Content -Path $logPath -Encoding UTF8
    Write-Log "安装失败：$($_.Exception.Message)"
    exit 1
}
