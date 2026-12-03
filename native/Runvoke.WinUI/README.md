# Runvoke.WinUI

这是 Runvoke 的 Windows 原生重写入口，目标平台为 **WinUI 3 + C#/.NET 8 + Windows App SDK**。

原生入口已接入共享 `projects.json` 配置模型和完整的 Windows 运行时边界：项目与任务编辑（支持手工路径和 manifest 名称/命令识别）、项目搜索、常驻/一次任务、临时命令、并发运行与运行实例隔离、停止全部和 Job Object 子进程树回收、隐藏 PowerShell、stdout/stderr 捕获、终端进度解析、敏感值脱敏、有界日志、日志筛选与清理、日志内联 HTTP 链接、自动滚动、按项目筛选运行实例、分组与排序、可键盘调整的侧栏、项目拖入、VS Code/Cursor 导入、Git 分支与状态复制、GitHub 入口、可配置软件源、主题/设置分类导航/开机启动、单实例与系统托盘、MCP Bearer 服务配置、稳定/预览更新清单、通知窗口和后台完成提示均已实现。首次启动会优先读取旧 Tauri 标识目录中的 `projects.json` 并迁移到原生配置目录。更新 EXE 必须通过 SHA-256 与内置公钥 minisign 验证。现有 Tauri 应用仍作为迁移期间的可用基线；最终打包验收需要安装 Visual Studio 的 Windows App SDK/MSIX 工具链。

## 本地构建

需要安装：

- Visual Studio 2022 17.10 或更高版本；
- .NET 8 SDK；
- Windows App SDK C# 工具和 Windows 11 SDK；
- x64 或 ARM64 Windows 环境。

构建命令：

```powershell
dotnet restore native/Runvoke.WinUI/Runvoke.WinUI.csproj
# 在 Visual Studio Developer PowerShell 中执行
MSBuild.exe native/Runvoke.WinUI/Runvoke.WinUI.csproj -restore -p:Configuration=Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64
```

完整 WinUI 编译还需要 Visual Studio 的 Windows App SDK/MSIX 工具链；仅有 .NET SDK 时，XAML 编译器或 `Microsoft.Build.AppxPackage.dll` 可能缺失。核心 C# 代码可用同一 SDK 独立编译检查，最终验收仍应在安装了上述工具链的 Windows 环境完成。

## 原生预览发布

原生预览通过 `native-v<版本>` 标签触发 `.github/workflows/release-native.yml`，预览标签使用 `-dev.N` 后缀，构建 x64 NSIS EXE 并发布到独立 `latest-native-prerelease.json`。

- WinUI 使用无包身份部署，.NET 和 Windows App SDK 双自包含，无需用户单独安装运行时。
- 本机运行 `powershell -File native/installer/build.ps1` 构建完整安装包；加入 `-Migration` 生成 Tauri 迁移变体，输出到 `native/Runvoke.WinUI/bin/nsis`。
- 使用完整 Visual Studio MSBuild 的 `-restore -t:Publish -p:Configuration=Release -p:Platform=x64 -p:RuntimeIdentifier=win-x64` 发布，须包含应用 PRI、XBF 与 Assets。
- NSIS 当前用户安装允许选择可写目录，默认 `%LOCALAPPDATA%/Programs/Runvoke`，升级继承原目录，卸载保留配置日志。
- `native/installer/runvoke.nsi` 负责界面、快捷方式和卸载注册；NativeAOT `Runvoke.Setup.exe` 负责进程等待、文件事务、迁移及清单卸载。
- 旧 MSIX 数据先备份再迁移并移除旧注册；冲突不覆盖，失败记录到 `%LOCALAPPDATA%/Runvoke/logs/setup.log`。
- 安装器不导入根证书，暂未提供受信任发布者 Authenticode 签名；Windows 可能提示未知发布者。
- 所有 EXE 更新使用 `TAURI_SIGNING_PRIVATE_KEY` 对应 minisign 签名，客户端内置公钥验证签名及 SHA256。
- 应用内更新先停止全部任务，启动安装器后退出；安装器等待原 PID 结束后安装并重启，不强杀进程。
- 已发布 MSIX 客户端首次接收 EXE 会显示安装向导，等待其退出后继续；新的 NSIS 客户端以后沿用原目录升级。
- `migration-v<版本>` 生成 Tauri 迁移变体，先备份配置再卸载 Tauri，只写 `latest-prerelease.json`，不得覆盖稳定 `latest.json`。
