using System.Text.Json.Nodes;

namespace Runvoke.WinUI.Core;

internal sealed class AiToolTimings(string path)
{
    private const int MaxQueries = 128;
    private const int MaxSamples = 12;
    private const int MinimumSamples = 3;
    private readonly object _gate = new();
    private Dictionary<string, double[]>? _samples;

    internal static string? QueryKey(string project, string workingDirectory, AgentAccess access, int? snapshotFileCount,
        string tool, string arguments)
    {
        if (tool is not ("glob" or "grep" or "list" or "read") &&
            !(tool == "terminal_powershell" && access == AgentAccess.Full)) return null;
        if (arguments.Length is 0 or > 16_384) return null;
        try
        {
            if (JsonNode.Parse(arguments) is not JsonObject input || input.Count == 0) return null;
            foreach (var field in new[] { "path", "filePath" })
            {
                if (input[field] is not JsonValue value || !value.TryGetValue<string>(out var valuePath) ||
                    string.IsNullOrWhiteSpace(valuePath)) continue;
                var absolute = Path.GetFullPath(valuePath, workingDirectory);
                var relative = Path.GetRelativePath(workingDirectory, absolute);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
                    return null;
                input[field] = relative;
            }
            var ordered = input.OrderBy(entry => entry.Key, StringComparer.Ordinal);
            var scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)).ToUpperInvariant();
            var identity = JsonSerializer.Serialize(new { version = AiOpenCode.Version, scope, access, snapshotFileCount, tool, arguments = ordered });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    internal TimeSpan? Remaining(string key, TimeSpan elapsed)
    {
        double[] samples;
        lock (_gate)
        {
            if (!Load().TryGetValue(key, out var stored)) return null;
            samples = stored;
        }
        var candidates = samples.Where(seconds => seconds > elapsed.TotalSeconds).Order().ToArray();
        if (candidates.Length < MinimumSamples || candidates.Length * 2 <= samples.Length) return null;
        var median = (candidates[(candidates.Length - 1) / 2] + candidates[candidates.Length / 2]) / 2;
        if (candidates[^1] - candidates[0] > Math.Max(2, median * 0.30)) return null;
        return TimeSpan.FromSeconds(median) - elapsed;
    }

    internal void Record(string key, TimeSpan duration)
    {
        if (duration.TotalSeconds is <= 0 or > 600) return;
        lock (_gate)
        {
            var samples = Load();
            samples.Remove(key, out var existing);
            if (samples.Count >= MaxQueries) samples.Remove(samples.Keys.First());
            samples[key] = [.. (existing ?? []).TakeLast(MaxSamples - 1), duration.TotalSeconds];
            try
            {
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    File.WriteAllText(temporary, JsonSerializer.Serialize(samples));
                    File.Move(temporary, path, overwrite: true);
                }
                finally { File.Delete(temporary); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private Dictionary<string, double[]> Load()
    {
        if (_samples != null) return _samples;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length <= 64 * 1024)
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, double[]>>(file);
                if (loaded != null)
                    return _samples = loaded.Where(entry => entry.Key.Length == 64 && entry.Key.All(Uri.IsHexDigit) &&
                        entry.Value is { Length: > 0 and <= MaxSamples } && entry.Value.All(seconds => seconds is > 0 and <= 600))
                        .TakeLast(MaxQueries).ToDictionary();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return _samples = [];
    }
}
