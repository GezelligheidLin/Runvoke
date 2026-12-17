using Runvoke.WinUI.Core;
using Markdig.Extensions.Tables;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using System.Globalization;
using Windows.UI;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatTextBlock : UserControl
{
    private const double FadeSeconds = 0.26;
    private readonly List<(Run Run, string Value, AiTextStyle Style, Uri? Link)> _runs = [];
    private List<AiSpan> _spans = [];
    private readonly List<(int Start, double Time, SolidColorBrush Brush)> _fades = [];
    private string _source = "";
    private int _length;
    private int _lastElementStart = -1;
    private bool _playing;
    private static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    internal ChatTextBlock(AiBlockStyle style, AiCell? cell = null)
    {
        InitializeComponent();
        if (cell != null)
        {
            Frame.Style = (Style)Resources[cell.Header ? "HeaderBackground" : "CellBackground"];
            Frame.Padding = new Thickness(10, 5, 10, 5);
            ContentText.MaxWidth = 280;
            ContentText.TextAlignment = cell.Alignment switch
            {
                TableColumnAlign.Right => TextAlignment.Right,
                TableColumnAlign.Center => TextAlignment.Center,
                _ => TextAlignment.Left
            };
            if (cell.Header) ContentText.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        }
        else if (style.Heading > 0)
        {
            ContentText.FontSize = style.Heading switch { 1 => 21, 2 => 18, 3 => 16, 4 => 15, _ => 14 };
            ContentText.LineHeight = ContentText.FontSize + 9;
            ContentText.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        }
        else if (style.CodeLanguage != null)
        {
            ContentText.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            ContentText.FontSize = 13;
            ContentText.LineHeight = 21;
            ContentText.TextWrapping = TextWrapping.NoWrap;
        }
        Loaded += (_, _) => { if (_fades.Count > 0) StartFrames(); };
        Unloaded += (_, _) => Finish();
    }

    internal void Update(List<AiSpan> spans, bool animate)
    {
        if (_spans.SequenceEqual(spans))
        {
            if (!animate) Finish();
            return;
        }
        var text = spans.Count == 1 ? spans[0].Text : string.Concat(spans.Select(s => s.Text));
        var append = text.StartsWith(_source, StringComparison.Ordinal);
        var previousLength = _length;
        _source = text;
        _spans = spans;
        _length = text.Length;
        if (!animate || !append)
        {
            _lastElementStart = -1;
            ClearFades();
        }
        else if (_length > previousLength) ScheduleFade(previousLength);
        ApplyRuns();
        if (_fades.Count > 0 && IsLoaded) StartFrames();
    }

    private void ScheduleFade(int previousLength)
    {
        var now = Now;
        _fades.RemoveAll(fade => now - fade.Time >= FadeSeconds);
        // Bound both the delay and the number of transient runs for large response snapshots.
        var size = _length - previousLength;
        var stride = (size + 23) / 24;
        var delay = Math.Min(0.042, 0.16 / Math.Max(1, size - 1));
        var start = _fades.Count == 0 ? now : Math.Max(now, _fades[^1].Time);
        var position = 0;
        var next = previousLength;
        foreach (var (value, _, _) in _spans)
        {
            // A combining mark or a joiner can extend the preceding packet's last glyph.
            if (_lastElementStart >= position && previousLength < position + value.Length)
            {
                var end = _lastElementStart + StringInfo.GetNextTextElementLength(value.AsSpan(_lastElementStart - position));
                next = Math.Max(next, end);
            }
            while (next < position + value.Length)
            {
                var time = Math.Min(now + 0.18, start + (next - previousLength) * delay);
                _fades.Add((next, time, new SolidColorBrush(Microsoft.UI.Colors.Transparent)));
                var target = next + stride;
                do
                {
                    _lastElementStart = next;
                    next += StringInfo.GetNextTextElementLength(value.AsSpan(next - position));
                } while (next < target && next < position + value.Length);
            }
            position += value.Length;
        }
        if (_fades.Count > 48) _fades.RemoveRange(0, _fades.Count - 48);
    }

    // Reuse the stable prefix. Only newly arrived text needs its own foreground brush.
    private void ApplyRuns()
    {
        var index = 0;
        var position = 0;
        var fade = 0;
        Brush? brush = null;
        foreach (var (value, style, link) in _spans)
        {
            var offset = 0;
            while (offset < value.Length)
            {
                if (fade < _fades.Count && _fades[fade].Start == position)
                    brush = _fades[fade++].Brush;
                var count = value.Length - offset;
                if (fade < _fades.Count) count = Math.Min(count, _fades[fade].Start - position);
                Add(value.Substring(offset, count), style, link);
                offset += count;
                position += count;
            }
        }
        while (_runs.Count > index)
        {
            ContentText.Inlines.RemoveAt(_runs.Count - 1);
            _runs.RemoveAt(_runs.Count - 1);
        }

        void Add(string value, AiTextStyle style, Uri? link)
        {
            if (value.Length == 0) return;
            if (index == _runs.Count || _runs[index].Style != style || _runs[index].Link != link)
            {
                var run = new Run();
                if (style.HasFlag(AiTextStyle.Bold)) run.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
                if (style.HasFlag(AiTextStyle.Italic)) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                if (style.HasFlag(AiTextStyle.Strike)) run.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
                if (style.HasFlag(AiTextStyle.Code)) run.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                if (index < _runs.Count)
                {
                    ContentText.Inlines.RemoveAt(index);
                    _runs.RemoveAt(index);
                }
                if (link != null)
                {
                    var anchor = new Hyperlink { NavigateUri = link };
                    anchor.Inlines.Add(run);
                    ContentText.Inlines.Insert(index, anchor);
                }
                else ContentText.Inlines.Insert(index, run);
                _runs.Insert(index, (run, "", style, link));
            }
            var current = _runs[index].Run;
            if (_runs[index].Value != value) current.Text = value;
            if (brush != null) current.Foreground = brush;
            else current.ClearValue(TextElement.ForegroundProperty);
            _runs[index++] = (current, value, style, link);
        }
    }

    private void StartFrames()
    {
        if (_playing) return;
        _playing = true;
        CompositionTarget.Rendering += RenderFrame;
    }

    private void ClearFades()
    {
        if (_playing) CompositionTarget.Rendering -= RenderFrame;
        _playing = false;
        _fades.Clear();
    }

    internal void Finish()
    {
        if (_fades.Count == 0) return;
        ClearFades();
        ApplyRuns();
    }

    private void RenderFrame(object? sender, object args)
    {
        var now = Now;
        if (!IsLoaded || _fades.Count == 0 || now - _fades[^1].Time >= FadeSeconds ||
            ContentText.Foreground is not SolidColorBrush ink)
        {
            Finish();
            return;
        }
        var color = ink.Color;
        foreach (var (_, time, brush) in _fades)
        {
            var t = Math.Clamp((now - time) / FadeSeconds, 0, 1);
            var alpha = (byte)Math.Round(color.A * t * t * (3 - 2 * t));
            brush.Color = Color.FromArgb(alpha, color.R, color.G, color.B);
        }
    }
}
