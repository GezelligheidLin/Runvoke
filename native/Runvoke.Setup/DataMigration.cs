using System.Text.Json;

namespace Runvoke.Setup;

internal sealed class DataMigration
{
    internal string BackupDirectory { get; }
    private readonly string _destination;
    private readonly List<(string Source, string Destination)> _copies = [];
    internal bool AutostartEnabled { get; private set; }

    // All locations are explicit so tests never access the real user's data.
    internal DataMigration(string profile, string destination, IEnumerable<(string Label, string Path)> sources,
        Action<string>? backupCreated = null)
    {
        _destination = SafePaths.Absolute(destination);
        SafePaths.NoReparse(profile);
        BackupDirectory = Path.Combine(profile, "Runvoke-backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        SafePaths.CreateDirectory(BackupDirectory);
        backupCreated?.Invoke(BackupDirectory);
        var snapshots = new List<(string Label, string Path)>();
        // Snapshot all sources first. A conflict must leave all available backups intact.
        foreach (var (label, path) in sources)
        {
            var from = SafePaths.Absolute(path);
            if (!Directory.Exists(from)) continue;
            var snapshot = SafePaths.Under(BackupDirectory, SafePaths.Relative(label));
            SafePaths.CreateDirectory(snapshot);
            foreach (var relative in SafePaths.Files(from))
                SafePaths.Copy(SafePaths.Under(from, relative), SafePaths.Under(snapshot, relative));
            snapshots.Add((label, snapshot));
        }
        foreach (var snapshot in snapshots)
            foreach (var name in new[] { "projects.json", "settings.json" })
            {
                var config = SafePaths.Under(snapshot.Path, name);
                if (File.Exists(config)) ValidateJson(config);
            }

        var selected = new Dictionary<string, string>(SafePaths.Comparer);
        var destinationConfigs = new HashSet<string>(SafePaths.Comparer);
        var sourceConfigs = new HashSet<string>(SafePaths.Comparer);
        foreach (var name in new[] { "projects.json", "settings.json" })
        {
            var target = SafePaths.Under(_destination, name);
            if (File.Exists(target))
            {
                ValidateJson(target);
                selected[name] = target;
                destinationConfigs.Add(name);
            }
        }
        // Existing destination must agree with every source. When destination is absent,
        // choose the first source (MSIX preferred), retaining other versions only in backup.
        // Identical means identical bytes, including JSON formatting.
        foreach (var snapshot in snapshots)
        {
            foreach (var name in new[] { "projects.json", "settings.json" })
            {
                var candidate = SafePaths.Under(snapshot.Path, name);
                if (!File.Exists(candidate)) continue;
                if (destinationConfigs.Contains(name))
                {
                    if (!SafePaths.Same(candidate, selected[name])) throw new SetupFailure("migration.configuration-conflict.backup-retained");
                }
                else if (sourceConfigs.Add(name))
                {
                    selected[name] = candidate;
                    _copies.Add((candidate, SafePaths.Under(_destination, name)));
                }
            }
            var logs = SafePaths.Under(snapshot.Path, "logs");
            foreach (var relative in SafePaths.Files(logs))
            {
                var candidate = SafePaths.Under(logs, relative);
                var target = SafePaths.Under(_destination, Path.Combine("logs", relative));
                // Conflicting log files stay in their source-specific backup.
                if (File.Exists(target) || _copies.Any(c => SafePaths.Comparer.Equals(c.Destination, target))) continue;
                _copies.Add((candidate, target));
            }
        }
        if (selected.TryGetValue("settings.json", out var settings))
        {
            using var input = SafePaths.ReadFile(settings);
            using var json = JsonDocument.Parse(input);
            AutostartEnabled = json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("autostartEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
        }
    }

    private static void ValidateJson(string path)
    {
        using var stream = SafePaths.ReadFile(path);
        using var json = JsonDocument.Parse(stream);
        if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new SetupFailure("migration.invalid-configuration");
    }

    internal void Apply()
    {
        // Preflight all planned writes before the first one. FileMode.CreateNew prevents overwrite races.
        foreach (var copy in _copies)
        {
            SafePaths.NoReparse(copy.Destination);
            if (SafePaths.Attributes(copy.Destination).HasValue)
                throw new SetupFailure("migration.destination-changed.backup-retained");
        }
        foreach (var copy in _copies) SafePaths.Copy(copy.Source, copy.Destination);
    }
}
