using Runvoke.WinUI.Models;

namespace Runvoke.WinUI.Core;

internal sealed class LogHistoryStore
{
    public const int DisplayLimit = 2_000;
    private readonly ConcurrentDictionary<string, RunHistory> _entries = [];
    private long _lastId;

    private sealed class RunHistory
    {
        public readonly LinkedList<LogEvent> Rows = new();
        public readonly Dictionary<string, LinkedListNode<LogEvent>> Progress = [];
    }

    public void Append(LogEvent entry)
    {
        var history = _entries.GetOrAdd(entry.RunId, _ => new RunHistory());
        lock (history)
        {
            history.Progress.Remove(entry.Stream, out var active);
            LinkedListNode<LogEvent> row;
            if (active is not null && entry.Mode != "append")
            {
                row = active;
                row.Value = entry.WithRow(active.Value.RowId, entry.Mode);
            }
            else
            {
                if (active is not null)
                    active.Value = active.Value.WithRow(active.Value.RowId, "finish");
                row = history.Rows.AddLast(entry.WithRow(Interlocked.Increment(ref _lastId), entry.Mode));
            }
            if (entry.Mode == "progress") history.Progress[entry.Stream] = row;

            if (history.Rows.Count > DisplayLimit)
            {
                var first = history.Rows.First!.Value;
                if (first.Mode == "progress") history.Progress.Remove(first.Stream);
                history.Rows.RemoveFirst();
            }
        }
    }

    public IReadOnlyList<LogEvent> Read(string runId, int limit)
    {
        if (!_entries.TryGetValue(runId, out var history)) return [];
        lock (history)
        {
            var rows = new LogEvent[Math.Min(history.Rows.Count, Math.Clamp(limit, 1, DisplayLimit))];
            var node = history.Rows.Last;
            for (var i = rows.Length - 1; i >= 0; i--)
            {
                rows[i] = node!.Value;
                node = node.Previous;
            }
            return rows;
        }
    }

    public void Remove(string runId) => _entries.TryRemove(runId, out _);
}
