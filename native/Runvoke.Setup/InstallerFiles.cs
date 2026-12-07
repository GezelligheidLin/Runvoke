using System.Security.Cryptography;
using System.Text.Json;

namespace Runvoke.Setup;

internal sealed class SetupFailure(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

internal static class SafePaths
{
    internal static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    internal const string ManifestName = "install-files.json";

    internal static string Absolute(string path)
    {
        // Only DOS drive paths: no UNC, device namespaces, drive-relative paths or ADS.
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            (path[2] != '\\' && path[2] != '/') || path[2..].Contains(':'))
            throw new SetupFailure("path.absolute-local-required");
        foreach (var component in path[3..].Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            ValidateComponent(component);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new SetupFailure("path.local-drive-required");
        NoReparse(full);
        DirectoryLease.EnsureUnaliasedDrive(Path.GetPathRoot(full)!);
        return full;
    }

    internal static string Relative(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value) || value.Contains(':'))
            throw new SetupFailure("manifest.relative-path-required");
        var components = value.Replace('\\', '/').Split('/');
        foreach (var part in components) ValidateComponent(part);
        return string.Join(Path.DirectorySeparatorChar, components);
    }

    private static void ValidateComponent(string part)
    {
        if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
            part.Any(c => c < 32 || "<>:\"|?*~".Contains(c)))
            throw new SetupFailure("path.invalid-component");
        var stem = part.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(stem, Comparer) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                                  stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³')))
            throw new SetupFailure("path.reserved-component");
    }

    internal static bool IsWithin(string path, string root) =>
        Comparer.Equals(path, root) || path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static string Under(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, Relative(relative)));
        if (!IsWithin(full, root) || Comparer.Equals(full, root)) throw new SetupFailure("path.outside-root");
        NoReparse(full);
        return full;
    }

    internal static void NoReparse(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            var attributes = Attributes(current);
            if (attributes.HasValue && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                throw new SetupFailure("path.reparse-point");
        }
    }

    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static string Target(string path, string profile, string localData, string windows,
        IEnumerable<string> programFiles)
    {
        var target = Absolute(path);
        if (Comparer.Equals(target, Path.GetPathRoot(target)) || Comparer.Equals(target, Absolute(profile)) ||
            IsWithin(target, Absolute(windows)))
            throw new SetupFailure("target.protected-directory");
        foreach (var root in programFiles.Where(p => !string.IsNullOrEmpty(p)))
            if (Comparer.Equals(target, Absolute(root))) throw new SetupFailure("target.protected-directory");
        var data = Absolute(Path.Combine(localData, "Runvoke"));
        if (IsWithin(data, target) || IsWithin(target, data)) throw new SetupFailure("target.application-data");
        if (File.Exists(target)) throw new SetupFailure("target.not-directory");
        return target;
    }

    internal static void CreateDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var leases = new List<DirectoryLease>();
        try
        {
            leases.Add(new DirectoryLease([root]));
            var current = root;
            foreach (var component in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
            {
                if (component == ".") continue;
                ValidateComponent(component);
                current = Path.Combine(current, component);
                NoReparse(current);
                Directory.CreateDirectory(current); // One component only; all ancestors remain pinned.
                leases.Add(new DirectoryLease([current]));
            }
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    internal static List<string> Files(string directory)
    {
        NoReparse(directory);
        var result = new List<string>();
        void Visit(string current)
        {
            NoReparse(current);
            foreach (var item in Directory.EnumerateFileSystemEntries(current))
            {
                NoReparse(item);
                if ((File.GetAttributes(item) & FileAttributes.Directory) != 0) Visit(item);
                else result.Add(Path.GetRelativePath(directory, item));
            }
        }
        if (Directory.Exists(directory)) Visit(directory);
        return result;
    }

    internal static void Copy(string from, string to)
    {
        NoReparse(from);
        NoReparse(to);
        CreateDirectory(Path.GetDirectoryName(to)!);
        using var lease = new DirectoryLease([Path.GetDirectoryName(from)!, Path.GetDirectoryName(to)!]);
        using (var input = ReadFile(from))
        using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            input.CopyTo(output);
        if (!Same(from, to)) throw new SetupFailure("files.copy-verification-failed");
    }

    internal static bool Same(string left, string right)
    {
        NoReparse(left);
        NoReparse(right);
        using var lease = new DirectoryLease([Path.GetDirectoryName(left)!, Path.GetDirectoryName(right)!]);
        using var a = ReadFile(left);
        using var b = ReadFile(right);
        return a.Length == b.Length && SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b));
    }

    internal static FileStream ReadFile(string path)
    {
        NoReparse(path);
        var stream = new FileStream(DirectoryLease.OpenRead(path), FileAccess.Read);
        try
        {
            DirectoryLease.ValidateFile(stream.SafeFileHandle);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    // Never use recursive Directory.Delete: check every entry, including in our own staging tree.
    internal static void DeleteOwnedTree(string directory)
    {
        NoReparse(directory);
        if (!Directory.Exists(directory)) return;
        foreach (var item in Directory.EnumerateFileSystemEntries(directory))
        {
            NoReparse(item);
            if (Directory.Exists(item)) DeleteOwnedTree(item);
            else File.Delete(item);
        }
        Directory.Delete(directory, false);
    }
}

internal static class InstallManifest
{
    internal static List<string> Read(string directory, bool payload)
    {
        var marker = SafePaths.Under(directory, SafePaths.ManifestName);
        if (!File.Exists(marker) || new FileInfo(marker).Length > 16 * 1024 * 1024)
            throw new SetupFailure("manifest.missing-or-too-large");
        using var lease = new DirectoryLease([directory]);
        using var input = SafePaths.ReadFile(marker);
        using var document = JsonDocument.Parse(input);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new SetupFailure("manifest.array-required");
        var paths = new List<string>();
        var unique = new HashSet<string>(SafePaths.Comparer);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new SetupFailure("manifest.string-required");
            var relative = SafePaths.Relative(item.GetString()!);
            if (SafePaths.Comparer.Equals(relative, SafePaths.ManifestName) || !unique.Add(relative))
                throw new SetupFailure("manifest.duplicate-or-self");
            var file = SafePaths.Under(directory, relative);
            if (Directory.Exists(file) || (payload && !File.Exists(file)))
                throw new SetupFailure("manifest.file-missing-or-directory");
            paths.Add(relative);
        }
        foreach (var path in paths)
        {
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (unique.Contains(parent)) throw new SetupFailure("manifest.file-directory-collision");
        }
        if (payload)
        {
            foreach (var name in new[] { "Runvoke.WinUI.exe", "Microsoft.UI.Xaml.dll", "coreclr.dll", "Runvoke.Setup.exe" })
                if (!unique.Contains(name)) throw new SetupFailure("payload.required-file-missing");
            // CI promises that every published file is listed. Reject incomplete or injected payloads.
            foreach (var path in SafePaths.Files(directory))
                if (!SafePaths.Comparer.Equals(path, SafePaths.ManifestName) && !unique.Contains(path))
                    throw new SetupFailure("payload.unlisted-file");
        }
        return paths;
    }

    internal static void Write(string directory, IEnumerable<string> paths)
    {
        using var stream = new FileStream(SafePaths.Under(directory, SafePaths.ManifestName), FileMode.CreateNew);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartArray();
        foreach (var path in paths) writer.WriteStringValue(path.Replace('\\', '/'));
        writer.WriteEndArray();
    }
}

internal sealed class InstallTransaction : IDisposable
{
    internal string Target { get; }
    internal string Stage { get; }
    internal string? Previous { get; private set; }
    private bool _published;
    private bool _finished;
    private bool _inPlace;
    private bool _restored;
    private bool _existed;
    private readonly List<string> _newFiles;
    private readonly List<string> _oldFiles;
    private readonly HashSet<string> _oldSnapshot;
    private readonly Dictionary<string, byte[]> _unknownDigests = new(SafePaths.Comparer);
    private readonly List<string> _replaced = [];
    private readonly List<string> _created = [];
    private readonly Action<string>? _checkpoint;

    internal InstallTransaction(string source, string target, Action<string>? checkpoint = null)
    {
        Target = target;
        _checkpoint = checkpoint;
        SafePaths.NoReparse(source);
        SafePaths.NoReparse(target);
        if (SafePaths.IsWithin(source, target) || SafePaths.IsWithin(target, source))
            throw new SetupFailure("target.source-overlap");
        _newFiles = InstallManifest.Read(source, true);
        _existed = Directory.Exists(target);
        _oldFiles = [];
        if (_existed && Directory.EnumerateFileSystemEntries(target).Any())
            _oldFiles = InstallManifest.Read(target, false);
        _oldSnapshot = new HashSet<string>(SafePaths.Files(target), SafePaths.Comparer);
        // An existing installation rewrites files in place: the install directory may be the
        // working directory of other programs (editors, terminals), which forbids renaming it.
        _inPlace = _existed && _oldSnapshot.Count > 0;
        var parent = Path.GetDirectoryName(target) ?? throw new SetupFailure("target.parent-required");
        SafePaths.NoReparse(parent);
        SafePaths.CreateDirectory(parent);
        Stage = Path.Combine(parent, ".runvoke-stage-" + Guid.NewGuid().ToString("N"));
        SafePaths.CreateDirectory(Stage);
        try
        {
            var oldOwned = new HashSet<string>(_oldFiles, SafePaths.Comparer) { SafePaths.ManifestName };
            var newOwned = new HashSet<string>(_newFiles, SafePaths.Comparer);
            foreach (var relative in _oldSnapshot.Where(p => !oldOwned.Contains(p)))
            {
                if (newOwned.Contains(relative)) throw new SetupFailure("target.unknown-file-conflict");
                if (_inPlace)
                {
                    using var input = SafePaths.ReadFile(SafePaths.Under(target, relative));
                    _unknownDigests[relative] = SHA256.HashData(input);
                }
                else
                    SafePaths.Copy(SafePaths.Under(target, relative), SafePaths.Under(Stage, relative));
            }
            if (!_inPlace)
                // Preserve empty user directories too; never follow junctions.
                CopyEmptyDirectories(target, Stage);
            foreach (var relative in _newFiles)
                SafePaths.Copy(SafePaths.Under(source, relative), SafePaths.Under(Stage, relative));
            InstallManifest.Write(Stage, _newFiles);
            _ = InstallManifest.Read(Stage, false);
            foreach (var relative in _newFiles)
                if (!SafePaths.Same(SafePaths.Under(source, relative), SafePaths.Under(Stage, relative)))
                    throw new SetupFailure("payload.stage-changed");
            if (_inPlace) BackupOwnedFiles();
            _checkpoint?.Invoke("staged");
        }
        catch
        {
            SafePaths.DeleteOwnedTree(Stage);
            if (Previous != null && Directory.Exists(Previous)) SafePaths.DeleteOwnedTree(Previous);
            Previous = null;
            throw;
        }
    }

    private void BackupOwnedFiles()
    {
        Previous = Path.Combine(Path.GetDirectoryName(Target)!, ".runvoke-previous-" + Guid.NewGuid().ToString("N"));
        SafePaths.CreateDirectory(Previous);
        foreach (var relative in _oldFiles.Append(SafePaths.ManifestName))
        {
            var source = SafePaths.Under(Target, relative);
            if (File.Exists(source)) SafePaths.Copy(source, SafePaths.Under(Previous, relative));
        }
    }

    private static void CopyEmptyDirectories(string source, string destination)
    {
        if (!Directory.Exists(source)) return;
        SafePaths.NoReparse(source);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            SafePaths.NoReparse(directory);
            var next = SafePaths.Under(destination, Path.GetFileName(directory));
            SafePaths.CreateDirectory(next);
            CopyEmptyDirectories(directory, next);
        }
    }

    internal void Publish()
    {
        SafePaths.NoReparse(Target);
        SafePaths.NoReparse(Stage);
        if (_existed && _oldSnapshot.Count == 0)
        {
            Directory.Delete(Target, false);
            _existed = false;
        }
        if (_existed)
        {
            if (!_oldSnapshot.SetEquals(SafePaths.Files(Target))) throw new SetupFailure("target.changed-during-install");
            foreach (var (relative, digest) in _unknownDigests)
            {
                var path = SafePaths.Under(Target, relative);
                if (!File.Exists(path)) throw new SetupFailure("target.changed-during-install");
                using var input = SafePaths.ReadFile(path);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(input), digest))
                    throw new SetupFailure("target.changed-during-install");
            }
        }
        else if (SafePaths.Attributes(Target).HasValue) throw new SetupFailure("target.appeared-during-install");
        try
        {
            if (_inPlace) PublishInPlace();
            else
            {
                _checkpoint?.Invoke("old-renamed");
                Directory.Move(Stage, Target);
            }
            _published = true;
            _checkpoint?.Invoke("published");
        }
        catch
        {
            Rollback();
            throw;
        }
    }

    private void PublishInPlace()
    {
        foreach (var relative in _newFiles)
        {
            var destination = SafePaths.Under(Target, relative);
            SafePaths.CreateDirectory(Path.GetDirectoryName(destination)!);
            var existed = File.Exists(destination);
            ReplaceWithRetry(SafePaths.Under(Stage, relative), destination);
            (existed ? _replaced : _created).Add(relative);
        }
        // The manifest changes last so an interrupted update is detected and repaired next run.
        ReplaceWithRetry(SafePaths.Under(Stage, SafePaths.ManifestName), SafePaths.Under(Target, SafePaths.ManifestName));
        _replaced.Add(SafePaths.ManifestName);
    }

    private static void ReplaceWithRetry(string source, string destination)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".runvoke-tmp-" + Guid.NewGuid().ToString("N"));
        SafePaths.Copy(source, temporary);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, destination, true);
                return;
            }
            catch (IOException) when (attempt < 40)
            {
                // Antivirus scans and editors briefly open files; retry instead of failing the install.
                Thread.Sleep(250);
            }
            catch
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    internal void PreservePublished()
    {
        if (!_published) throw new SetupFailure("transaction.not-published");
        _finished = true;
    }

    internal void Complete()
    {
        // Once external uninstall steps have succeeded, never roll back to a partially cleaned tree.
        _finished = true;
        if (_inPlace)
        {
            var removed = false;
            foreach (var relative in _oldFiles.Where(path => !_newFiles.Contains(path, SafePaths.Comparer)))
            {
                if (TryDelete(SafePaths.Under(Target, relative))) removed = true;
            }
            if (removed) _checkpoint?.Invoke("obsolete-files-retained");
            SafePaths.DeleteOwnedTree(Stage);
            if (Previous != null && Directory.Exists(Previous)) SafePaths.DeleteOwnedTree(Previous);
            Previous = null;
            return;
        }
        if (Previous != null)
        {
            // Only remove old owned files. Unknowns remain in the backup as an extra safety copy.
            foreach (var relative in _oldFiles.Append(SafePaths.ManifestName))
            {
                var path = SafePaths.Under(Previous, relative);
                if (File.Exists(path)) File.Delete(path);
            }
            RemoveEmptyDirectories(Previous);
        }
    }

    private static bool TryDelete(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return false;
            }
            catch (IOException) when (attempt < 20) { Thread.Sleep(250); }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
    }

    internal static void RemoveEmptyDirectories(string directory)
    {
        SafePaths.NoReparse(directory);
        foreach (var child in Directory.EnumerateDirectories(directory)) RemoveEmptyDirectories(child);
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false);
    }

    private void Rollback()
    {
        if (_inPlace)
        {
            if (!_restored && (_replaced.Count > 0 || _created.Count > 0))
            {
                _restored = true;
                foreach (var relative in _created)
                {
                    try { File.Delete(SafePaths.Under(Target, relative)); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                foreach (var relative in _replaced)
                {
                    var backup = SafePaths.Under(Previous!, relative);
                    if (File.Exists(backup)) ReplaceWithRetry(backup, SafePaths.Under(Target, relative));
                }
            }
            return;
        }
        if (_published)
        {
            // Move the new installation back to our staging path before restoring the old one.
            SafePaths.NoReparse(Target);
            SafePaths.NoReparse(Stage);
            Directory.Move(Target, Stage);
            _published = false;
        }
        if (Previous != null && Directory.Exists(Previous))
        {
            SafePaths.NoReparse(Previous);
            SafePaths.NoReparse(Target);
            Directory.Move(Previous, Target);
            Previous = null;
        }
    }

    public void Dispose()
    {
        if (!_finished) Rollback();
        if (Directory.Exists(Stage)) SafePaths.DeleteOwnedTree(Stage);
    }
}

internal static class FileUninstaller
{
    internal static void Run(string target, string? runningHelper, Action? beforeDelete = null)
    {
        var files = InstallManifest.Read(target, false);
        // Validate the entire tree first, including unrelated junctions, before deleting anything.
        _ = SafePaths.Files(target);
        var paths = files.Select(p => SafePaths.Under(target, p)).ToList();
        beforeDelete?.Invoke();
        foreach (var path in paths)
        {
            if (runningHelper != null && SafePaths.Comparer.Equals(path, runningHelper)) continue;
            SafePaths.NoReparse(path);
            if (File.Exists(path)) File.Delete(path);
        }
        var directories = new HashSet<string>(SafePaths.Comparer);
        foreach (var path in paths)
            for (var parent = Path.GetDirectoryName(path); parent != null && !SafePaths.Comparer.Equals(parent, target);
                 parent = Path.GetDirectoryName(parent))
                directories.Add(parent);
        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            SafePaths.NoReparse(directory);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory, false);
        }
        // NSIS owns marker, uninstaller, shortcuts and registry. Never recursively delete target.
    }
}
