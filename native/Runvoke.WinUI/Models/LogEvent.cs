namespace Runvoke.WinUI.Models;

public sealed class LogEvent : EventArgs
{
    public LogEvent(string runId, string projectId, string stream, string message, long timestamp, string mode)
    {
        RunId = runId; ProjectId = projectId; Stream = stream; Message = message; Timestamp = timestamp; Mode = mode;
    }
    public string RunId { get; }
    public string ProjectId { get; }
    public string Stream { get; }
    internal long RowId { get; private init; }
    internal LogEvent WithRow(long id, string mode) =>
        new(RunId, ProjectId, Stream, Message, Timestamp, mode) { RowId = id };
    public string Message { get; }
    public long Timestamp { get; }
    public string Mode { get; }
}

public sealed class LogLineView : INotifyPropertyChanged
{
    public LogLineView(LogEvent source, IReadOnlyList<LogLineSegment> segments)
    {
        Source = source;
        Segments = segments;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(LogEvent source, IReadOnlyList<LogLineSegment> segments)
    {
        Source = source;
        Segments = segments;
        PropertyChanged?.Invoke(this, new(nameof(Segments)));
        PropertyChanged?.Invoke(this, new(nameof(TimestampText)));
    }

    public LogEvent Source { get; private set; }
    public string Stream => Source.Stream;
    public string StreamLabel => Source.Stream.ToUpperInvariant();
    public bool IsError => Source.Stream == "stderr";
    public string TimestampText => DateTimeOffset.FromUnixTimeMilliseconds(Source.Timestamp).ToLocalTime().ToString("HH:mm:ss");
    public IReadOnlyList<LogLineSegment> Segments { get; private set; }
}

public sealed class LogLineSegment
{
    public string Text { get; init; } = string.Empty;
    public string? Url { get; init; }
    public bool IsLink => Url is not null;
}
