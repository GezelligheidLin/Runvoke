## 预览版说明

这是 WinUI 3 + C# 原生客户端的第二个预览版本，现有 Tauri 客户端仍作为稳定基线。

- 首次安装请使用发布中的 `Runvoke-Setup_<版本>.exe`。引导器会信任随包签名证书、安装 Windows App Runtime 和 Runvoke，不需要 App Installer。
- 引导器尚未做代码签名，Windows 可能显示 SmartScreen 提示，选择“更多信息 → 仍要运行”即可。
- 系统需要 .NET 8 运行时；缺失时安装器会提示并打开下载页面。
- 已经安装 `0.2.0-dev.1` 的用户需要手动安装一次本版本；从本版本开始，应用内更新不再依赖 `.msix` 文件关联。

## 新增功能

- 新增 NativeAOT 编写的 EXE 引导安装器，自动处理签名证书、Windows App Runtime 依赖和 MSIX 安装。
- 应用内更新改为直接调用 `Add-AppxPackage` 安装 MSIX，并在安装成功后自动重新启动 Runvoke。
- 预览更新继续使用独立的 `latest-native-prerelease.json`，不影响 Tauri 稳定更新。

## 问题修复

- 修复 `.msix` 未关联 App Installer 时，双击安装或应用内更新会弹出“选择打开方式”的问题。
- 修复更新安装失败时缺少明确日志入口的问题，安装日志写入 `%TEMP%\Runvoke\setup.log`。

## 体验优化

- 更新安装前继续停止全部项目任务，并使用 `-ForceApplicationShutdown` 避免包被占用导致更新失败。
- 引导安装器会跳过已受信任的证书，并在安装完成后自动启动应用。
