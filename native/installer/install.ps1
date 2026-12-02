param(
    [Parameter(Mandatory = $true)][string]$Msix,
    [Parameter(Mandatory = $true)][string]$RuntimeMsix,
    [Parameter(Mandatory = $true)][string]$Certificate,
    [switch]$RemoveTauri,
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

function Backup-TauriConfig {
    $legacy = Join-Path $env:APPDATA 'dev.loopdeck.launcher'
    if (-not (Test-Path $legacy)) { return }
    $backup = Join-Path $env:USERPROFILE ("Runvoke-backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    Copy-Item $legacy (Join-Path $backup 'dev.loopdeck.launcher') -Recurse -Force
    $target = Join-Path $env:LOCALAPPDATA 'Runvoke'
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    $projects = Join-Path $legacy 'projects.json'
    if (Test-Path $projects) {
        Copy-Item $projects (Join-Path $target 'projects.json') -Force
        Write-Log '已迁移 Tauri 项目配置。'
    }
    Write-Log "Tauri 配置备份：$backup"
}

function Remove-TauriInstallation {
    $roots = @(
        'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
    )
    $entries = @(foreach ($root in $roots) {
        Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object {
            Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
        } | Where-Object {
            $_.DisplayName -match '^Runvoke$' -and $_.UninstallString
        }
    })
    $entry = $entries | Select-Object -First 1
    if (-not $entry) {
        Write-Log '未检测到 Tauri 版，跳过迁移。'
        return
    }

    Backup-TauriConfig

    foreach ($process in @(Get-Process -Name runvoke -ErrorAction SilentlyContinue)) {
        Write-Log '等待 Tauri 版退出…'
        if (-not $process.WaitForExit(10000)) {
            Stop-Process -Id $process.Id -Force
            Write-Log '已结束 Tauri 进程。'
        }
    }

    $uninstaller = $null
    if ($entry.InstallLocation) {
        $location = $entry.InstallLocation.Trim('"').Trim()
        $candidate = Join-Path $location 'uninstall.exe'
        if (Test-Path $candidate) { $uninstaller = $candidate }
    }
    if (-not $uninstaller) {
        $candidate = ($entry.UninstallString -replace '"', '').Trim()
        if (Test-Path $candidate) { $uninstaller = $candidate }
    }
    if (-not $uninstaller) { throw '找到 Tauri 注册信息，但找不到卸载程序。' }

    Write-Log '正在卸载 Tauri 版…'
    $process = Start-Process -FilePath $uninstaller -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        Write-Log "Tauri 卸载退出码 $($process.ExitCode)，继续安装原生版。"
    }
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
    $rootTrusted = Get-ChildItem Cert:\CurrentUser\Root -ErrorAction SilentlyContinue |
        Where-Object Thumbprint -eq $certificateObject.Thumbprint
    if (-not $rootTrusted) {
        Import-Certificate -FilePath $Certificate -CertStoreLocation Cert:\CurrentUser\Root | Out-Null
        Write-Log '已将签名证书加入当前用户受信任根。'
    }
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        foreach ($store in @('Cert:\LocalMachine\TrustedPeople', 'Cert:\LocalMachine\Root')) {
            $installed = Get-ChildItem $store -ErrorAction SilentlyContinue |
                Where-Object Thumbprint -eq $certificateObject.Thumbprint
            if (-not $installed) {
                Import-Certificate -FilePath $Certificate -CertStoreLocation $store | Out-Null
                Write-Log "已信任签名证书到 $store。"
            }
        }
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

    $existing = Get-AppxPackage -Name Runvoke | Select-Object -First 1
    if ($existing -and ($existing.IsDevelopmentMode -or $existing.SignatureKind -eq 'None')) {
        Write-Log '检测到开发模式包，正在移除旧注册…'
        Remove-AppxPackage -Package $existing.PackageFullName -PreserveApplicationData
    }

    if ($RemoveTauri) {
        Remove-TauriInstallation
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
