using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Runvoke.WinUI.Core;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Runvoke.WinUI;

public sealed partial class CompanionWindow
{
    private string? _agentFolder;
    private AgentAccess _access = AgentAccess.Review;
    private string? _approvedBaseUrl;

    private async void UseSelectedProject(object sender, RoutedEventArgs args)
    {
        if (_owner.SelectedProject is { } selected) await ActivateAgent(selected.Directory);
        else PickAgentFolder(sender, args);
    }

    private async void PickAgentFolder(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is { } folder && !_closed) await ActivateAgent(folder.Path);
        }
        catch { if (!_closed) await Confirm("无法打开文件夹", "请重新选择本机目录。"); }
    }

    private async Task ActivateAgent(string folder)
    {
        if (_closed || Session.Busy) return;
        try
        {
            if (!File.Exists(AiOpenCode.Executable))
            {
                if (!File.Exists(AiOpenCode.BundledExecutable) &&
                    !await Confirm("安装项目工具", $"从 npm registry 下载 OpenCode {AiOpenCode.Version}（Windows x64），校验后保存到本机 Runvoke 工具目录。", "安装")) return;
                Actions.IsEnabled = false;
                await AiOpenCode.Install();
                if (_closed || Session.Busy) return;
            }
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var drive = AiWorkspace.IsDriveRoot(folder);
            var scope = drive ? "将读取盘符顶层的可用文本和目录名，以及消息中指定的子目录或文件。" : "将复制此目录中的可用文本文件，大目录优先加载消息中指定的路径。";
            if (!await Confirm("允许访问项目？",
                $"{folder}\n\n{scope}模型可接收项目内容和终端输出。请仅选择可与模型共享的目录。\n\n终端命令在真实目录执行。默认在每条命令、文件写入及外部访问前请求批准。", "使用此目录")) return;
            if (_closed || Session.Busy) return;
            _agentFolder = folder;
            FolderLabel.Text = drive ? folder : Path.GetFileName(folder);
            ToolTipService.SetToolTip(AgentFolder, folder);
            AgentBar.Visibility = AccessButton.Visibility = Visibility.Visible;
            SetAccess(AgentAccess.Review);
            Render();
        }
        catch { if (!_closed) await Confirm("项目工具启用失败", "请检查网络、磁盘空间及系统架构后重试。"); }
        finally { if (!_closed) UpdateButton(); }
    }

    private void ExitAgent(object sender, RoutedEventArgs args)
    {
        _agentFolder = null;
        AgentBar.Visibility = AccessButton.Visibility = Visibility.Collapsed;
        SetAccess(AgentAccess.Review);
        Render();
    }

    private async void ExplainAccess(object sender, RoutedEventArgs args)
    {
        AccessFlyout.Hide();
        await Confirm("如何批准 AI 操作？", "请求批准\n每条 PowerShell 命令、项目文件写入、外部路径或网页访问都要确认。\n\n帮我批准\n当前模型以独立会话审核每条命令，可能产生额外费用。有风险、审核失败或不确定时交给你决定。小型文档新建和追加可自动批准。\n\n完全访问权限\n命令、文件操作和网页访问直接执行。新对话、切换模型或项目、关闭窗口后恢复请求批准。\n\n终端在真实目录执行，可修改文件、访问网络，输出会发给模型。AI 审核可能误判。");
    }

    private Task<bool> ApproveTool(string description, CancellationToken token) =>
        Confirm("批准这次操作？", new ScrollViewer
        {
            MaxHeight = Math.Max(100, Canvas.ActualHeight * .48),
            Content = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
        }, "允许一次", token);

    private void ReviewAccess(object sender, RoutedEventArgs args) => SetAccess(AgentAccess.Review);
    private void AssistedAccess(object sender, RoutedEventArgs args) => SetAccess(AgentAccess.Assisted);
    private async void FullAccess(object sender, RoutedEventArgs args)
    {
        AccessFlyout.Hide();
        if (_access == AgentAccess.Full || _agentFolder == null) return;
        var profile = Profile;
        if (await Confirm("允许完全访问？", $"当前项目：{_agentFolder}\n\nAI 可直接执行终端命令、读写项目外文件和联网，不再询问或审核。操作可能删除文件或发送敏感数据，停止对话不会撤销。\n\n授权在当前对话中持续生效，随时可在菜单中更改。", "允许完全访问")
            && ReferenceEquals(profile, Profile))
            SetAccess(AgentAccess.Full);
    }

    private void SetAccess(AgentAccess access)
    {
        _access = access;
        _approvedBaseUrl = access == AgentAccess.Review ? null : Profile?.BaseUrl;
        AccessFlyout.Hide();
        AccessLabel.Text = access == AgentAccess.Assisted ? "帮我批准" : "请求批准";
        AccessLabel.Visibility = access == AgentAccess.Full ? Visibility.Collapsed : Visibility.Visible;
        FullLabel.Visibility = FullCheck.Visibility = access == AgentAccess.Full ? Visibility.Visible : Visibility.Collapsed;
        AssistedCheck.Visibility = access == AgentAccess.Assisted ? Visibility.Visible : Visibility.Collapsed;
        ReviewCheck.Visibility = access == AgentAccess.Review ? Visibility.Visible : Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AccessButton,
            "操作权限，" + (access == AgentAccess.Full ? FullLabel.Text : AccessLabel.Text));
    }

    private async Task<bool> ReviewChange(AgentChange change, CancellationToken token)
    {
        var preview = await Task.Run(() =>
        {
            var lines = InlineDiffBuilder.Diff(change.Before ?? "", change.After, ignoreWhiteSpace: false).Lines;
            var result = new StringBuilder();
            var previous = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].Type == ChangeType.Unchanged) continue;
                var start = Math.Max(previous + 1, i - 3);
                if (start > previous + 1) result.AppendLine("…");
                for (var j = start; j <= Math.Min(lines.Count - 1, i + 3); j++)
                {
                    result.Append(lines[j].Type switch
                    {
                        ChangeType.Inserted => "+ ", ChangeType.Deleted => "- ", _ => "  "
                    }).AppendLine(lines[j].Text);
                    previous = j;
                }
            }
            return result.Length == 0 ? "仅文件编码标记、换行或空文件发生变化" : result.ToString();
        }, token);
        token.ThrowIfCancellationRequested();
        var viewer = new ScrollViewer
        {
            MaxHeight = Math.Max(100, Canvas.ActualHeight * .48),
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Text = preview,
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            }
        };
        return await Confirm((change.Before == null ? "新建 " : "修改 ") + change.Path, viewer, "写入项目", token);
    }

    private async Task<bool> Confirm(string title, object content, string? accept = null, CancellationToken token = default)
    {
        if (_closed || token.IsCancellationRequested) return false;
        var dialog = new ContentDialog
        {
            Title = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
            Content = content, XamlRoot = Canvas.XamlRoot, RequestedTheme = Canvas.ActualTheme,
            PrimaryButtonText = accept ?? "", CloseButtonText = accept == null ? "关闭" : "取消",
            DefaultButton = ContentDialogButton.Close
        };
        Controls.HandCursor.Attach(dialog);
        using var registration = token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        return await dialog.ShowAsync() == ContentDialogResult.Primary && !_closed && !token.IsCancellationRequested;
    }
}
