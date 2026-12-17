namespace Runvoke.WinUI.Core;

internal enum AgentAccess { Review, Assisted, Full }
internal sealed record AgentChange(string Path, string? Before, string After);
internal sealed record AgentRequest(string Directory, AgentAccess Access,
    Func<AgentChange, CancellationToken, Task<bool>> Review,
    Func<string, CancellationToken, Task<bool>>? ApproveTool = null)
{
    // Only small changes to prose qualify for unattended publishing.
    internal bool CanPublish(AgentChange change)
    {
        if (Access != AgentAccess.Assisted || AiWorkspace.IsDriveRoot(Directory)) return false;
        var extension = Path.GetExtension(change.Path).ToLowerInvariant();
        return extension is ".txt" or ".md" or ".rst" &&
            !Path.GetFileName(change.Path).Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(change.Path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) &&
            change.After.Length is > 0 and <= 8192 &&
            (change.Before == null || change.After.StartsWith(change.Before, StringComparison.Ordinal));
    }
}

/// <summary>The agent sees a temporary text-only project. Only reviewed bytes can be published.</summary>
internal sealed class AiWorkspace : IDisposable
{
    private const int FileLimit = 1024 * 1024;
    private const int FileCountLimit = 12_000;
    private const long ByteLimit = 96 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, byte[]> _original = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _source;
    private readonly string _prefix;
    internal string Home { get; }
    internal string Work => Path.Combine(Home, "project");

    internal AiWorkspace(string source)
    {
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        _prefix = Path.EndsInDirectorySeparator(_source) ? _source : _source + Path.DirectorySeparatorChar;
        if (!Path.IsPathFullyQualified(source) || _source.StartsWith(@"\\") ||
            !Directory.Exists(_source) ||
            !PlainPath(_source) || _source.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase))
            throw new AiException("请选择本机项目文件夹，不支持用户主目录、网络路径或链接。");
        Home = Directory.CreateTempSubdirectory("RunvokeAgent-").FullName;
    }

    private static bool PlainPath(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    private static bool Excluded(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.StartsWith('.') || lower is "node_modules" or "bin" or "obj" or "target" or "dist" or
            "build" or "vendor" or "coverage" or "venv" or "__pycache__" or "id_rsa" or "id_ed25519" or
            "auth.json" or "opencode.json" or "opencode.jsonc" or "nuget.config" ||
            lower.Contains("credential") || lower.Contains("secret") || lower.Contains(".env") ||
            Path.GetExtension(lower) is ".pem" or ".key" or ".pfx" or ".p12" or ".kdbx" or ".log" or ".crt" or ".cer";
    }

    internal bool IsPartial { get; private set; }
    internal int LoadedCount => _original.Count;
    internal static bool IsDriveRoot(string path) => Path.GetPathRoot(path)?.Equals(
        Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase) == true;

    private const FileAttributes Skipped = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline;
    private static readonly EnumerationOptions ScanOptions = new() { IgnoreInaccessible = true, AttributesToSkip = Skipped };

    private bool Allowed(string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains(':')) return false;
        var path = _source;
        foreach (var part in relative.Split('\\', '/'))
        {
            if (part.Length == 0 || Excluded(part) || part.EndsWith(' ') || part.EndsWith('.')) return false;
            if (IsDriveRoot(path) && part.ToLowerInvariant() is "windows" or "users" or "program files" or
                "program files (x86)" or "programdata" or "recovery" or "system volume information" or "$recycle.bin") return false;
            path = Path.Combine(path, part);
            if (path.Equals(Home, StringComparison.OrdinalIgnoreCase)) return false;
            try { if ((File.GetAttributes(path) & Skipped) != 0) return false; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        return true;
    }

    // Only the user's message may prioritize paths; never interpret model output as a request to expand scope.
    private IEnumerable<string> RequestedPaths(string message)
    {
        foreach (Match match in Regex.Matches(message, """["\x60“]([^"\x60”\r\n]+)["\x60”]|[^\s,，。；;："'<>|?*\x60]+"""))
        {
            var value = match.Groups[1].Success ? match.Groups[1].Value : match.Value;
            if (value.Length is 0 or > 1024 || value.Contains('\0')) continue;
            var hint = value.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(hint) && !hint.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (hint.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase)) hint = hint[_prefix.Length..];
            while (hint.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) hint = hint[2..];
            hint = Path.TrimEndingDirectorySeparator(hint);
            if (hint.IndexOfAny(['"', '<', '>', '|', '*', '?']) >= 0 || !Allowed(hint)) continue;
            yield return Path.Combine(_source, hint);
        }
    }

    internal void Snapshot(CancellationToken token, string message = "")
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Work);
        var drive = IsDriveRoot(_source);
        var pending = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var priority = new Queue<string>();
        long total = 0;
        var scanned = 0;
        foreach (var path in RequestedPaths(message).Take(64))
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(path)) priority.Enqueue(path);
            else if (File.Exists(path)) CopyFile(new FileInfo(path));
        }
        pending.Enqueue(_source);
        while (priority.Count > 0 || pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var queue = priority.Count > 0 ? priority : pending;
            var parent = queue.Dequeue();
            if (!seen.Add(parent)) continue;
            if (parent != _source && !PlainPath(parent)) { IsPartial = true; continue; }
            foreach (var entry in Entries(parent))
            {
                token.ThrowIfCancellationRequested();
                if (++scanned > 100_000 || _original.Count >= FileCountLimit || total >= ByteLimit)
                {
                    IsPartial = true;
                    return;
                }
                if (Excluded(entry.Name) || entry.FullName.Equals(Home, StringComparison.OrdinalIgnoreCase)) continue;
                if (drive && parent == _source && !Allowed(entry.Name)) continue;
                if (entry is DirectoryInfo dir)
                {
                    if (drive && parent == _source && !seen.Contains(dir.FullName))
                    {
                        Directory.CreateDirectory(Path.Combine(Work, dir.Name));
                        IsPartial = true;
                    }
                    else queue.Enqueue(dir.FullName);
                }
                else if (entry is FileInfo file) CopyFile(file);
            }
        }

        void CopyFile(FileInfo file)
        {
            var relative = Path.GetRelativePath(_source, file.FullName);
            if (_original.ContainsKey(relative)) return;
            byte[]? bytes;
            try { bytes = ReadText(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { IsPartial = true; return; }
            if (bytes == null) return;
            if (total + bytes.Length > ByteLimit) { IsPartial = true; return; }
            var target = Path.Combine(Work, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
            _original.Add(relative, bytes);
            total += bytes.Length;
        }
    }

    private IEnumerable<FileSystemInfo> Entries(string parent)
    {
        IEnumerator<FileSystemInfo> iterator;
        try { iterator = new DirectoryInfo(parent).EnumerateFileSystemInfos("*", ScanOptions).GetEnumerator(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { IsPartial = true; yield break; }
        using var entries = iterator;
        while (true)
        {
            bool more;
            try { more = entries.MoveNext(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { IsPartial = true; yield break; }
            if (!more) yield break;
            yield return entries.Current;
        }
    }

    private static byte[]? ReadText(FileInfo file)
    {
        if (file.Length > FileLimit || (file.Attributes & Skipped) != 0) return null;
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > FileLimit) return null;
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        if (data.Contains((byte)0)) return null;
        try { Utf8.GetCharCount(data); }
        catch (DecoderFallbackException) { return null; }
        return data;
    }

    internal List<AgentChange> Changes(CancellationToken token)
    {
        var changes = new List<AgentChange>();
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = Skipped, IgnoreInaccessible = false };
        foreach (var file in new DirectoryInfo(Work).EnumerateFiles("*", options))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetRelativePath(Work, file.FullName);
            if (path.Split(Path.DirectorySeparatorChar).Any(Excluded)) continue;
            var data = ReadText(file) ?? throw new AiException("副本含有过大或非 UTF-8 的文件，未写入项目。");
            observed.Add(path);
            _original.TryGetValue(path, out var old);
            if (old != null && old.AsSpan().SequenceEqual(data)) continue;
            changes.Add(new(path, old == null ? null : Utf8.GetString(old), Utf8.GetString(data)));
        }
        if (_original.Keys.Any(path => !observed.Contains(path)))
            throw new AiException("副本中有文件被删除、移走或变为不支持的格式，未应用本轮修改。");
        return changes;
    }

    internal void Publish(AgentChange change)
    {
        var target = Path.GetFullPath(Path.Combine(_source, change.Path));
        var parent = Path.GetDirectoryName(target)!;
        if (!target.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase) || !Allowed(change.Path) || !PlainPath(parent))
            throw new AiException("无法写入该项目路径。");
        var exists = _original.TryGetValue(change.Path, out var before);
        if (!exists && (File.Exists(target) || Directory.Exists(target)))
            throw new AiException("同名路径已存在，未覆盖副本之外的文件。");
        Directory.CreateDirectory(parent);
        var temp = Path.Combine(parent, $".runvoke-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(Utf8.GetBytes(change.After));
            if (exists && (!File.Exists(target) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint) ||
                new FileInfo(target).Length != before!.Length || !File.ReadAllBytes(target).AsSpan().SequenceEqual(before)))
                throw new AiException("原文件已变化，已跳过写入，请重新发起修改。");
            File.Move(temp, target, overwrite: exists);
        }
        finally { File.Delete(temp); }
    }

    public void Dispose()
    {
        try { Directory.Delete(Home, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
