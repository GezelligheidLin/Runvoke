using System.Globalization;
using System.Text;
using Runvoke.Setup;

internal sealed record SetupOptions(bool Install, string? Source, string Target, int? WaitPid, bool MigrateTauri)
{
    internal static SetupOptions Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("install" or "uninstall")) throw new SetupFailure("cli.usage");
        var install = args[0] == "install";
        string? source = null, target = null;
        int? wait = null;
        var migrate = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option)) throw new SetupFailure("cli.duplicate-option");
            if (option == "--migrate-tauri" && install) { migrate = true; continue; }
            if (option != "--target" && !(install && option is "--source" or "--waitpid")) throw new SetupFailure("cli.unknown-option");
            if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i])) throw new SetupFailure("cli.missing-value");
            switch (option)
            {
                case "--source": source = args[i]; break;
                case "--target": target = args[i]; break;
                case "--waitpid":
                    if (!int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                        throw new SetupFailure("cli.invalid-pid");
                    wait = pid;
                    break;
            }
        }
        if (target == null || (install && source == null)) throw new SetupFailure("cli.required-option-missing");
        return new SetupOptions(install, source, target, wait, migrate);
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new SetupFailure("platform.windows-required");
            var options = SetupOptions.Parse(args);
            WindowsIntegration.WaitForParent(options.WaitPid);
            using var operation = new Mutex(false, @"Local\Runvoke.Setup.Operation", out var soleInstaller);
            if (!soleInstaller) throw new SetupFailure("setup.another-operation-active");
            // Presence is sufficient: do not acquire/release or interfere with a running app's mutex.
            using var appGuard = new Mutex(false, @"Local\Runvoke.SingleInstance", out var noExistingApp);
            if (!noExistingApp) throw new SetupFailure("application.single-instance-active-no-process-killed");
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var target = SafePaths.Target(options.Target, profile, local,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                 Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 Environment.GetEnvironmentVariable("ProgramW6432") ?? ""]);
            WindowsIntegration.EnsureStopped(target, allowNsisUninstaller: !options.Install);
            SetupLog.Write(options.Install ? "install.begin" : "uninstall.begin");
            if (options.Install) Install(options, target, profile, local);
            else
            {
                using var lease = new DirectoryLease([target, Path.GetDirectoryName(target)!]);
                FileUninstaller.Run(target, Environment.ProcessPath, () => WindowsIntegration.EnsureStopped(target, allowNsisUninstaller: true));
                WindowsIntegration.RemoveAutostart(target);
            }
            SetupLog.Write("operation.success");
            Console.WriteLine("Runvoke setup completed.");
            return 0;
        }
        catch (Exception error)
        {
            // Never log exception messages, command output, CLI values or JSON content: any may contain secrets.
            var code = error is SetupFailure known ? known.Code : "operation.failed";
            try { SetupLog.Write(code, error); }
            catch { /* No fallback to an uncontrolled or potentially redirected path. */ }
            Console.WriteLine("Runvoke setup failed. See %LOCALAPPDATA%/Runvoke/logs/setup.log");
            return code.StartsWith("application.", StringComparison.Ordinal) ? 10 :
                code.StartsWith("appx.", StringComparison.Ordinal) ? 20 :
                code.StartsWith("migration.", StringComparison.Ordinal) ? 30 : 1;
        }
    }

    private static void Install(SetupOptions options, string target, string profile, string local)
    {
        var source = SafePaths.Absolute(options.Source!);
        var data = SafePaths.Absolute(Path.Combine(local, "Runvoke"));
        var appx = WindowsIntegration.FindAppx();
        var tauri = options.MigrateTauri ? WindowsIntegration.FindTauriUninstaller(target) : null;
        var sources = new List<(string Label, string Path)>();
        if (appx != null)
            sources.Add(("msix", Path.Combine(local, "Packages", appx.Family, "LocalCache", "Local", "Runvoke")));
        sources.Add(("native", data));
        if (options.MigrateTauri || (!File.Exists(Path.Combine(target, SafePaths.ManifestName)) &&
            !File.Exists(Path.Combine(data, "projects.json"))))
            sources.Add(("tauri", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "dev.loopdeck.launcher")));
        // Validate all data locations, source files and destination before backing up or running uninstallers.
        foreach (var item in sources) SafePaths.Absolute(item.Path);
        var leasedDirectories = DirectoryPaths(source).Append(Path.GetDirectoryName(target)!).Append(profile);
        // Do not hold package data handles during Remove-AppxPackage. Payload and target ancestors
        // stay pinned; target descendants are pinned only while staging, not across directory rename.
        using var sourceLease = new DirectoryLease(leasedDirectories);
        InstallTransaction transaction;
        using (var targetLease = new DirectoryLease(DirectoryPaths(target)))
            transaction = new InstallTransaction(source, target, stage => SetupLog.Write("install." + stage));
        using (transaction)
        {
            DataMigration migration;
            using (var dataLease = new DirectoryLease(sources.SelectMany(item => DirectoryPaths(item.Path)).Append(data)))
            {
                migration = new DataMigration(profile, data, sources, backup =>
                    SetupLog.Write("migration.backup-created " + Path.GetFileName(backup)));
                WindowsIntegration.EnsureStopped(target);
                migration.Apply();
            }
            transaction.Publish();
            WindowsIntegration.EnsureStopped(target);
            // Revalidate Tauri registration just before execution; never run source/registry command strings.
            if (tauri != null && !SafePaths.Comparer.Equals(tauri, WindowsIntegration.FindTauriUninstaller(target)))
                throw new SetupFailure("tauri.registration-changed.backup-retained");
            if (appx != null || tauri != null) transaction.PreservePublished();
            if (appx != null) WindowsIntegration.RemoveAppx(appx);
            if (tauri != null) WindowsIntegration.RemoveTauri(tauri);
            if (migration.AutostartEnabled) WindowsIntegration.SetAutostart(target);
            transaction.Complete();
            if (transaction.Previous != null && Directory.Exists(transaction.Previous))
                SetupLog.Write("install.previous-unknown-files-retained " + Path.GetFileName(transaction.Previous));
        }
    }

    private static IEnumerable<string> DirectoryPaths(string path)
    {
        SafePaths.NoReparse(path);
        if (!Directory.Exists(path)) return [path];
        var directories = new List<string> { path };
        void Visit(string directory)
        {
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                SafePaths.NoReparse(child);
                directories.Add(child);
                Visit(child);
            }
        }
        Visit(path);
        return directories;
    }
}

internal static class SetupLog
{
    internal static void Write(string code, Exception? error = null)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Runvoke", "logs");
        SafePaths.NoReparse(directory);
        SafePaths.CreateDirectory(directory);
        using var lease = new DirectoryLease([directory]);
        var path = SafePaths.Under(directory, "setup.log");
        using var stream = new FileStream(DirectoryLease.OpenLog(path), FileAccess.Write);
        DirectoryLease.ValidateFile(stream.SafeFileHandle);
        stream.Seek(0, SeekOrigin.End);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.WriteLine($"{DateTime.UtcNow:O} {code}" + (error == null ? "" :
            $" type={error.GetType().Name} hresult=0x{error.HResult:X8}"));
    }
}
