using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Runvoke.WinUI.Core;
using Microsoft.UI.Xaml.Automation;
using Runvoke.WinUI.Controls;
using Microsoft.UI.Input;
using Windows.System;
using Windows.UI.Core;

namespace Runvoke.WinUI;

public sealed partial class CompanionWindow
{
    private readonly MainWindow _owner;
    private readonly AiCatalog _catalog;
    private readonly AiTransport _api = new();
    private readonly Dictionary<ChatTurn, ChatTurnView> _rows = [];
    private AiConversation? _shown;
    private bool _closed;
    private Guid _service;
    private string? _model;
    private bool _keepModelFlyout;
    private readonly Windows.UI.ViewManagement.UISettings _systemUi = new();
    private bool _following = true;
    private long _scrollFrame;
    private double _previousOffset;
    private bool ReduceChatMotion => _owner.ReduceWindowMotion || !_systemUi.AnimationsEnabled;

    private AiConversation Session
    {
        get
        {
            if (_agentFolder != null)
            {
                var key = (_service, _agentFolder.ToUpperInvariant());
                if (!_owner.AgentConversations.TryGetValue(key, out var agent)) _owner.AgentConversations[key] = agent = new();
                return agent;
            }
            if (!_owner.Conversations.TryGetValue(_service, out var session)) _owner.Conversations[_service] = session = new();
            return session;
        }
    }
    private AiService? Profile => _catalog.Services.FirstOrDefault(p => p.Id == _service);
    private void InitializeChat()
    {
        InitializeTranscript();
        _service = _owner.ChatServiceId != Guid.Empty ? _owner.ChatServiceId : _catalog.SelectedService ?? Guid.Empty;
        _model = _catalog.SelectedService == _service ? _catalog.SelectedModel : null;
        _catalog.Changed += RefreshMenu;
        Picker.Loaded += (_, _) => UpdateModelLabel();
        ModelFlyout.Closed += (_, _) => UpdateModelLabel();
        RefreshMenu();
    }

    private void InitializeTranscript()
    {
        Transcript.ViewChanged += (_, _) =>
        {
            var offset = Transcript.VerticalOffset;
            var remaining = Transcript.ScrollableHeight - offset;
            if (remaining <= 1) _following = true;
            else if (offset < _previousOffset - 0.5) PauseFollow();
            _previousOffset = offset;
        };
        Transcript.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(Transcript).Properties.MouseWheelDelta > 0) PauseFollow();
        }), true);
        ReadingColumn.SizeChanged += (_, e) =>
        {
            if (_following && e.NewSize.Height > e.PreviousSize.Height && (_shown?.Busy == true || _scrollFrame != 0))
                FollowReply();
        };
    }
    private void CloseChat()
    {
        _closed = true; _catalog.Changed -= RefreshMenu;
        DisposeSuggestion();
        PauseFollow();
        foreach (var chat in _owner.Conversations.Values) chat.Stop();
        foreach (var chat in _owner.AgentConversations.Values) chat.Stop();
    }
    private void RefreshMenu()
    {
        if (_keepModelFlyout) return;
        if (_access != AgentAccess.Review && (_approvedBaseUrl != Profile?.BaseUrl || Profile?.Models.Contains(_model ?? "") != true))
            SetAccess(AgentAccess.Review);
        ModelFlyout.Hide();
        var options = (from p in _catalog.Services from m in p.Models select (p,m)).Take(2).ToList();
        if (_service == Guid.Empty && options.Count == 1) { Choose(options[0].p, options[0].m); return; }
        if (Profile?.Models.Contains(_model ?? string.Empty) != true) _model = null;
        Render();
    }
    private void OpenModels(object sender, object args)
    {
        ModelMenu.Populate(_catalog, _service, _model, Choose, () =>
        {
            ModelFlyout.Hide();
            _owner.OpenAiSettings();
        });
    }

    private bool Choose(AiService p, string model, string? effort = null)
    {
        _keepModelFlyout = true;
        try
        {
            if (effort != null)
            {
                _catalog.SelectThinking(p.Id, model, effort);
                UpdateModelLabel();
                return true;
            }
            _catalog.Select(p.Id, model);
        }
        catch { ModelLabel.Text = "无法保存模型选择"; return false; }
        finally { _keepModelFlyout = false; }
        if (_agentFolder == null && _service == Guid.Empty && Session.Draft.Length > 0 && !_owner.Conversations.ContainsKey(p.Id))
        {
            _owner.Conversations[p.Id] = Session; _owner.Conversations.Remove(Guid.Empty);
        }
        if (_service != p.Id || _model != model) SetAccess(AgentAccess.Review);
        _service = _owner.ChatServiceId = p.Id; _model = model; Render();
        return true;
    }

    private void ConfigureServices(object sender, RoutedEventArgs args) => _owner.OpenAiSettings();
    private async void Composer_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Tab && !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down))
        {
            if (TryAcceptSuggestion()) args.Handled = true;
            return;
        }
        if (args.Key != VirtualKey.Enter || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
        args.Handled = true;
        if (!Session.Busy) await Send(false);
    }
    private void DraftChanged(object sender, TextChangedEventArgs args)
    {
        if (_shown != null) { _shown.Draft = Composer.Text; UpdateButton(); }
        if (Composer.Text.Length == 0)
        {
            Session.EditingTurn = null;
            if (_suggestion == null) ScheduleSuggestion();
        }
    }
    private void CanvasChanged(object sender, SizeChangedEventArgs args)
    {
        if (Composer == null || ReadingColumn == null || ComposerColumn == null) return;
        var gutter = Math.Clamp(args.NewSize.Width * 0.055, 8, 36);
        // Keep wrapping independent of the height animation and scrollbar visibility.
        ReadingColumn.Width = Math.Min(args.NewSize.Width, ReadingColumn.MaxWidth);
        ReadingColumn.Padding = new Thickness(gutter, 16, gutter, 12);
        ComposerColumn.Padding = new Thickness(gutter, 4, gutter, 8);
        Composer.MaxHeight = Math.Clamp(args.NewSize.Height * 0.24, 34, 108);
    }
    private void NewChat(object sender, RoutedEventArgs args)
    {
        SetAccess(AgentAccess.Review);
        Session.Stop();
        if (_agentFolder != null) _owner.AgentConversations.Remove((_service, _agentFolder.ToUpperInvariant()));
        else _owner.Conversations[_service] = new();
        Render();
    }
    private async void SendOrStop(object sender, RoutedEventArgs args)
    {
        if (Session.Busy) Session.Stop(); else await Send(false);
    }
    private async Task Send(bool retry)
    {
        ClearSuggestion();
        if (Profile is not { } p || _model == null) return;
        var chat = Session;
        if (!retry && chat.EditingTurn is { } edited && chat.Turns.Contains(edited))
        {
            var index = chat.Turns.IndexOf(edited);
            var removed = chat.Turns.Count - index;
            var message = removed > 1
                ? $"将删除这条消息及其后的 {removed - 1} 轮对话并重新生成，不会恢复已写入的文件。"
                : "将删除这条消息并重新生成，不会恢复已写入的文件。";
            if (!await Confirm("重新发送这条消息？", message, "删除并重新发送")) return;
            chat.Turns.RemoveRange(index, removed);
            DropTurnViews(chat);
            chat.EditingTurn = null;
        }
        var thinking = _catalog.ThinkingFor(p, _model);
        await chat.SendAsync(p, _model, _catalog, _api, retry,
            () => { if (!_closed && ReferenceEquals(chat, _shown)) RenderStream(chat); },
            thinking.Enabled ? thinking : null,
            thinking.Enabled ? thinking.SelectedValue : null,
            _agentFolder == null ? null : new AgentRequest(_agentFolder, _access, ReviewChange, ApproveTool));
    }
    private void EditQuestion(ChatTurn turn)
    {
        if (_closed || Session.Busy) return;
        Session.EditingTurn = turn;
        ClearSuggestion();
        Composer.Text = turn.Question;
        Composer.SelectionStart = Composer.Text.Length;
        Composer.Focus(FocusState.Programmatic);
    }

    private void DropTurnViews(AiConversation chat)
    {
        if (!ReferenceEquals(chat, _shown)) return;
        foreach (var turn in _rows.Keys.Where(turn => !chat.Turns.Contains(turn)).ToList())
        {
            Messages.Children.Remove(_rows[turn]);
            _rows.Remove(turn);
        }
    }

    private void UpdateModelLabel()
    {
        string label;
        string tooltip;
        if (_model is { } selectedModel && Profile is { } selectedProfile)
        {
            var thinking = _catalog.ThinkingFor(selectedProfile, selectedModel);
            var level = thinking.Enabled
                ? thinking.Options.FirstOrDefault(option => option.Value == thinking.SelectedValue) ?? thinking.Options.FirstOrDefault()
                : null;
            var modelLabel = $"{selectedModel}({selectedProfile.Name})";
            label = modelLabel + (level is null ? string.Empty : $" · {level.Label}");
            tooltip = $"{selectedProfile.Name} · {selectedProfile.Label} · {selectedModel}" +
                (level is null ? string.Empty : $"\n思考强度：{level.Label}") + $"\n{selectedProfile.BaseUrl}";
            ModelLabel.Text = modelLabel;
            ThinkingLabel.Text = level is null ? string.Empty : $"· {level.Label}";
            ThinkingLabel.Visibility = level is null ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            label = _service == Guid.Empty ? "选择模型" : "重新选择模型";
            tooltip = label;
            ModelLabel.Text = label;
            ThinkingLabel.Text = string.Empty;
            ThinkingLabel.Visibility = Visibility.Collapsed;
        }
        ToolTipService.SetToolTip(Picker, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Picker, "选择模型，" + label);
    }

    private void UpdateButton()
    {
        AgentFolder.IsEnabled = AccessButton.IsEnabled = ExitAgentButton.IsEnabled = !Session.Busy;
        Actions.IsEnabled = Picker.IsEnabled = !Session.Busy;
        SendGlyph.Glyph = Session.Busy ? "" : "";
        var label = Session.Busy ? "停止回复" : "发送消息";
        AutomationProperties.SetName(SendButton, label);
        ToolTipService.SetToolTip(SendButton, label);
        SendButton.IsEnabled = Session.Busy || (_model != null && !string.IsNullOrWhiteSpace(Composer.Text));
    }
    private void Render()
    {
        var session = Session;
        var switching = !ReferenceEquals(_shown, session);
        if (switching)
        {
            PauseFollow();
            _following = true;
            Messages.Children.Clear();
            _rows.Clear();
            _shown = session;
        }
        if (Composer.Text != session.Draft) Composer.Text = session.Draft;
        ModelLabel.Text = _model is { } selectedModel && Profile is { } selectedProfile
            ? $"{selectedModel}({selectedProfile.Name})"
            : _service == Guid.Empty ? "选择模型" : "重新选择模型";
        ToolTipService.SetToolTip(Picker, Profile == null ? ModelLabel.Text : $"{Profile.Name} · {Profile.Label} · {_model}\n{Profile.BaseUrl}");
        SetupButton.Visibility = _catalog.Services.Count == 0 || (_service != Guid.Empty && Profile == null) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var turn in session.Turns)
        {
            var last = ReferenceEquals(turn, session.Turns[^1]);
            if (!_rows.TryGetValue(turn, out var view))
            {
                view = new ChatTurnView(turn, () => Send(true), () => ReduceChatMotion, EditQuestion);
                _rows.Add(turn, view);
                Messages.Children.Add(view);
            }
            else if (!last && turn.Complete) continue;
            view.Update(last && session.Busy, last && !turn.Complete && !session.Busy && _model != null, session.Busy, switching);
        }
        UpdateButton();
        ScheduleSuggestion();
        if (switching) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && _following && ReferenceEquals(session, _shown))
                Transcript.ChangeView(null, Transcript.ScrollableHeight, null, true);
        });
    }

    private void RenderStream(AiConversation chat)
    {
        var turn = chat.Turns[^1];
        if (!_rows.TryGetValue(turn, out var view))
        {
            _following = true;
            Render();
        }
        else
        {
            view.Update(chat.Busy, !chat.Busy && !turn.Complete && _model != null, chat.Busy);
            if (!chat.Busy || turn.Parts.Count == 0) UpdateButton();
            // Refresh every turn so older edit actions return to enabled once generation ends.
            if (!chat.Busy) Render();
        }
        if (!chat.Busy || turn.Parts.Count == 0)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (ReferenceEquals(chat, _shown)) FollowReply();
            });
    }

    private void PauseFollow()
    {
        _following = false;
        StopScrolling();
    }

    private void StopScrolling()
    {
        if (_scrollFrame == 0) return;
        CompositionTarget.Rendering -= ScrollFrame;
        _scrollFrame = 0;
    }

    private void FollowReply()
    {
        if (_closed || !_following || _scrollFrame != 0) return;
        _scrollFrame = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += ScrollFrame;
    }

    private void ScrollFrame(object? sender, object args)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_scrollFrame, now).TotalSeconds;
        _scrollFrame = now;
        var remaining = Transcript.ScrollableHeight - Transcript.VerticalOffset;
        if (remaining <= 1 || ReduceChatMotion)
        {
            StopScrolling();
            if (remaining > 0) Transcript.ChangeView(null, Transcript.ScrollableHeight, null, true);
            return;
        }
        // Follow a moving destination with one frame clock instead of restarting a scroll per token.
        var step = Math.Max(1, remaining * (1 - Math.Exp(-elapsed * 18)));
        Transcript.ChangeView(null, Transcript.VerticalOffset + Math.Min(remaining, step), null, true);
    }
}
