using Microsoft.UI.Xaml.Controls;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI.Controls;

/// <summary>Preserves existing blocks when new text or a final snapshot arrives.</summary>
internal sealed class ChatStreamText
{
    private readonly List<ChatReplyBlock> _blocks = [];
    private int _version = -1;
    private bool _streaming;
    internal StackPanel Panel { get; } = new() { Spacing = 0 };

    internal void Update(AiReplyPart part, bool streaming, bool animate)
    {
        if (_version == part.Version && _streaming == streaming)
        {
            if (!animate && _blocks.Count != 0) _blocks[^1].Finish();
            return;
        }
        _version = part.Version;
        _streaming = streaming;
        var parts = AiReplyLayout.Parse(part.Text.ToString(), streaming);
        for (var i = 0; i < parts.Count; i++)
        {
            var item = parts[i];
            var replacing = i < _blocks.Count && !_blocks[i].Matches(item);
            if (replacing)
            {
                Panel.Children.RemoveAt(i);
                _blocks.RemoveAt(i);
            }
            if (replacing || i == _blocks.Count)
            {
                var compact = i > 0 && item.Style.Indent > 0 && parts[i - 1].Style.Indent > 0;
                var block = new ChatReplyBlock(item, i == 0 ? 0 : compact ? 3 : 10);
                Panel.Children.Insert(i, block);
                _blocks.Insert(i, block);
            }
            _blocks[i].Update(item, animate && !replacing && i == parts.Count - 1);
        }
        while (_blocks.Count > parts.Count)
        {
            Panel.Children.RemoveAt(_blocks.Count - 1);
            _blocks.RemoveAt(_blocks.Count - 1);
        }
    }
}
