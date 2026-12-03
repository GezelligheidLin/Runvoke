using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Runvoke.Setup;

internal sealed record AppxIdentity(string FullName, string Family, bool DevelopmentMode);

internal static class WindowsIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Tauri's fixed legacy NSIS key, deliberately not Runvoke.Native or Software\Runvoke\Native.
    private const string TauriKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Runvoke";
    private const string TauriPublisher = "Runvoke contributors"; // src-tauri/Cargo.toml authors, Tauri's default publisher.

    internal static void WaitForParent(int? pid)
    {
        if (pid == null) return;
        if (pid == Environment.ProcessId) throw new SetupFailure("waitpid.self");
        Process process;
        try { process = Process.GetProcessById(pid.Value); }
        catch (ArgumentException) { return; }
        using (process)
        {
            if (!process.WaitForExit(60_000)) throw new SetupFailure("waitpid.timeout-no-process-killed");
        }
    }

    internal static void EnsureStopped(string target, bool allowNsisUninstaller = false)
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { continue; }
                if (name.Equals("Runvoke.WinUI", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("runvoke", StringComparison.OrdinalIgnoreCase))
                    throw new SetupFailure("application.active-no-process-killed");
                // QueryFullProcessImageName works across bitness without loading process modules.
                using var handle = OpenProcess(0x1000, false, process.Id);
                if (handle.IsInvalid) continue; // Protected/system processes cannot belong to this user's install.
                var buffer = new StringBuilder(32768);
                var size = buffer.Capacity;
                if (QueryFullProcessImageName(handle, 0, buffer, ref size) && SafePaths.IsWithin(buffer.ToString(), target))
                {
                    if (allowNsisUninstaller && SafePaths.Comparer.Equals(buffer.ToString(), Path.Combine(target, "uninstall.exe")))
                        continue;
                    throw new SetupFailure("target.process-active-no-process-killed");
                }
            }
        }
    }

    internal static AppxIdentity? FindAppx()
    {
        var output = PowerShell("$p=@(Get-AppxPackage -Name Runvoke -ErrorAction Stop | Where-Object { $_.Name -ceq 'Runvoke' }); " +
            "if($p.Count -gt 1){throw 'Ambiguous package'}; if($p.Count -eq 1){ " +
            "@{full=$p[0].PackageFullName;family=$p[0].PackageFamilyName;development=[bool]$p[0].IsDevelopmentMode}|ConvertTo-Json -Compress }");
        if (string.IsNullOrWhiteSpace(output)) return null;
        using var json = JsonDocument.Parse(output);
        var full = json.RootElement.GetProperty("full").GetString()!;
        var family = json.RootElement.GetProperty("family").GetString()!;
        // Package identities are metadata, never shell fragments or directory paths.
        if (!ValidIdentity(full) || !ValidIdentity(family) || !full.StartsWith("Runvoke_", StringComparison.Ordinal) ||
            !family.StartsWith("Runvoke_", StringComparison.Ordinal)) throw new SetupFailure("appx.invalid-identity");
        return new AppxIdentity(full, family, json.RootElement.GetProperty("development").GetBoolean());
    }

    private static bool ValidIdentity(string value) => value.Length is > 0 and < 256 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    internal static void RemoveAppx(AppxIdentity identity) => _ = PowerShell(AppxRemovalScript(identity), identity);

    internal static string AppxRemovalScript(AppxIdentity identity) =>
        "$p=@(Get-AppxPackage -Name Runvoke -ErrorAction Stop | Where-Object { $_.Name -ceq 'Runvoke' }); " +
        "if($p.Count -ne 1 -or $p[0].PackageFullName -cne $env:RUNVOKE_SETUP_PACKAGE -or " +
        "$p[0].PackageFamilyName -cne $env:RUNVOKE_SETUP_FAMILY -or " +
        "[bool]$p[0].IsDevelopmentMode -ne " + (identity.DevelopmentMode ? "$true" : "$false") + "){throw 'Package changed'}; " +
        "Remove-AppxPackage -Package $p[0].PackageFullName " +
        (identity.DevelopmentMode ? "-PreserveApplicationData " : "") + "-ErrorAction Stop; " +
        "if(@(Get-AppxPackage -Name Runvoke -ErrorAction Stop | Where-Object { $_.Name -ceq 'Runvoke' }).Count -ne 0){throw 'Package remains'}";

    private static string PowerShell(string script, AppxIdentity? identity = null)
    {
        var start = NewProcess(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes("$ErrorActionPreference='Stop'; " +
                         "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); " + script)) })
            start.ArgumentList.Add(argument);
        if (identity != null)
        {
            start.Environment["RUNVOKE_SETUP_PACKAGE"] = identity.FullName;
            start.Environment["RUNVOKE_SETUP_FAMILY"] = identity.Family;
        }
        return Run(start, "appx.command-failed");
    }

    private static ProcessStartInfo NewProcess(string file) => new(file)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        WorkingDirectory = Environment.SystemDirectory,
    };

    private static string Run(ProcessStartInfo start, string failure)
    {
        using var process = Process.Start(start) ?? throw new SetupFailure(failure);
        var stdout = ReadBounded(process.StandardOutput, true);
        var stderr = ReadBounded(process.StandardError, true);
        // Never terminate a timed-out external uninstall; report failure and retain backups.
        if (!process.WaitForExit(300_000)) throw new SetupFailure("external.timeout-no-process-killed.backup-retained");
        // A child process may inherit the pipe handles after its parent exits. Bound drain time too.
        Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        if (process.ExitCode != 0)
        {
            var diagnostics = string.Join(" ", System.Text.RegularExpressions.Regex.Matches(stderr.Result,
                @"(?i)\b0x[0-9a-f]{8}\b|\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b")
                .Select(match => match.Value).Distinct().Take(12));
            SetupLog.Write($"{failure} exit={process.ExitCode} codes={diagnostics}");
            throw new SetupFailure(failure);
        }
        return stdout.Result;
    }

    private static async Task<string> ReadBounded(StreamReader reader, bool retain)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        var tooLarge = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            if (!retain) continue;
            if (text.Length + count <= 1024 * 1024) text.Append(buffer, 0, count);
            else tooLarge = true;
        }
        if (tooLarge) throw new SetupFailure("external.output-too-large");
        return text.ToString();
    }

    internal static string? FindTauriUninstaller(string newTarget)
    {
        var candidates = new HashSet<string>(SafePaths.Comparer);
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(TauriKey, false);
            if (key == null) continue;
            var candidate = ValidateTauriEntry(key.GetValue("DisplayName") as string, key.GetValue("Publisher") as string,
                key.GetValue("InstallLocation") as string, key.GetValue("UninstallString") as string, newTarget);
            candidates.Add(candidate);
        }
        if (candidates.Count > 1) throw new SetupFailure("tauri.ambiguous-installations");
        return candidates.SingleOrDefault();
    }

    internal static string ValidateTauriEntry(string? displayName, string? publisher, string? location,
        string? uninstallString, string newTarget)
    {
        if (displayName != "Runvoke" || publisher != TauriPublisher || string.IsNullOrWhiteSpace(location) ||
            string.IsNullOrWhiteSpace(uninstallString)) throw new SetupFailure("tauri.unverified-registration");
        var directory = SafePaths.Absolute(location);
        if (!SafePaths.Comparer.Equals(Path.GetFileName(directory), "Runvoke") ||
            SafePaths.IsWithin(directory, newTarget) || SafePaths.IsWithin(newTarget, directory) ||
            File.Exists(SafePaths.Under(directory, SafePaths.ManifestName)))
            throw new SetupFailure("tauri.unverified-location");
        var executable = SafePaths.Under(directory, "uninstall.exe");
        // Accept exactly a file path, optionally with the one recognized /S flag. Never execute a registry command line.
        var command = uninstallString.Trim();
        var allowed = new[] { executable, "\"" + executable + "\"", executable + " /S", "\"" + executable + "\" /S" };
        if (!allowed.Contains(command, SafePaths.Comparer) || !File.Exists(executable))
            throw new SetupFailure("tauri.unverified-uninstall-command");
        var app = SafePaths.Under(directory, "runvoke.exe");
        if (!File.Exists(app)) throw new SetupFailure("tauri.application-missing");
        var info = FileVersionInfo.GetVersionInfo(app);
        if (!string.Equals(info.ProductName, "Runvoke", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(info.CompanyName, TauriPublisher, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("tauri.unverified-application-metadata");
        return executable;
    }

    internal static void RemoveTauri(string uninstaller)
    {
        SafePaths.NoReparse(uninstaller);
        var start = NewProcess(uninstaller);
        start.ArgumentList.Add("/S");
        _ = Run(start, "tauri.uninstall-failed.backup-retained");
    }

    internal static void SetAutostart(string target)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        key.SetValue("Runvoke", "\"" + SafePaths.Under(target, "Runvoke.WinUI.exe") + "\"", RegistryValueKind.String);
    }

    internal static void RemoveAutostart(string target)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (key?.GetValue("Runvoke", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
            AutostartPointsInto(value, target)) key.DeleteValue("Runvoke", false);
    }

    internal static bool AutostartPointsInto(string value, string target)
    {
        var text = value.Trim();
        string executable;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return false;
            executable = text[1..end];
        }
        else
        {
            // Do not guess Windows' ambiguous interpretation of unquoted paths containing spaces.
            var end = text.IndexOfAny([' ', '\t']);
            executable = end < 0 ? text : text[..end];
        }
        try
        {
            var path = SafePaths.Absolute(executable);
            return !SafePaths.Comparer.Equals(path, target) && SafePaths.IsWithin(path, target) &&
                Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, int flags, StringBuilder path, ref int size);
}

// Opening every existing ancestor without FILE_SHARE_DELETE keeps validated junction-free paths
// from being renamed/replaced during writes. The target itself must be released for directory rename.
internal sealed class DirectoryLease : IDisposable
{
    private readonly List<SafeFileHandle> _handles = [];
    internal DirectoryLease(IEnumerable<string> paths)
    {
        try
        {
            var unique = new HashSet<string>(SafePaths.Comparer);
            foreach (var path in paths)
            {
                var ancestors = new Stack<string>();
                for (string? ancestor = Path.GetFullPath(path); ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
                    ancestors.Push(ancestor);
                // Pin root first, then descend: never traverse a replaceable ancestor.
                foreach (var current in ancestors)
                {
                if (!unique.Add(current)) continue;
                var attributes = SafePaths.Attributes(current);
                if (!attributes.HasValue) continue;
                SafePaths.NoReparse(current);
                if ((attributes.Value & FileAttributes.Directory) == 0) throw new SetupFailure("path.directory-required");
                var handle = CreateFile(current, 0, 1 | 2, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
                _handles.Add(handle);
                if (!GetFileInformationByHandle(handle, out var information) ||
                    (information.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                    throw new SetupFailure("path.directory-replaced");
                }
            }
        }
        catch { Dispose(); throw; }
    }
    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
        _handles.Clear();
    }
    internal static void EnsureUnaliasedDrive(string root)
    {
        using var handle = CreateFile(root, 0, 1 | 2 | 4, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new SetupFailure("path.drive-inaccessible");
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity) throw new SetupFailure("path.drive-unresolved");
        var resolved = path.ToString();
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        if (!SafePaths.Comparer.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(resolved)))
            throw new SetupFailure("path.aliased-drive-not-supported");
    }
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    internal static SafeFileHandle OpenRead(string path)
    {
        var handle = CreateFile(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        return handle;
    }
    internal static SafeFileHandle OpenLog(string path)
    {
        var handle = CreateFile(path, 0x40000000, 1, IntPtr.Zero, 4, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        return handle;
    }
    internal static void ValidateFile(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SetupFailure("path.reparse-or-hardlinked-file");
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
