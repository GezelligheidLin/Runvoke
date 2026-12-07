using System.Text.Json;
using Runvoke.Setup;

internal static class InstallerTests
{
    private static int _passed;
    private static string _root = "";
    private static int Main()
    {
        _root = Path.Combine(Path.GetTempPath(), "Runvoke-InstallerTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        try
        {
            Test("CLI contract and rejection", Cli);
            Test("signed MSIX removal omits development-only preservation", AppxRemoval);
            Test("relative paths, aliases and traversal", RelativePaths);
            Test("protected targets and empty new directory", Targets);
            Test("manifest malformed/duplicate/collision/missing/unlisted", Manifests);
            Test("fresh install, upgrade, unknown files and uninstall", Upgrade);
            Test("nonempty unmarked target refused", Unmarked);
            Test("unknown payload collision refused", UnknownCollision);
            Test("rollback after each rename boundary", Rollback);
            Test("staging failure preserves old installation", StageFailure);
            Test("external cleanup failure preserves published application", PreserveAfterCleanup);
            Test("concurrent unknown file edit refused", ChangedTarget);
            Test("migration backup, MSIX priority, logs and autostart", MigrationPriority);
            Test("configuration conflict retains all backups", MigrationConflict);
            Test("invalid JSON fails before destination writes", InvalidJson);
            Test("migration never overwrites late destination", MigrationRace);
            Test("autostart value matching is installation scoped", Autostart);
            Test("Tauri registration refuses unrelated entries", TauriValidation);
            Test("junction traversal refused", Junction);
            Test("hardlinked source refused", Hardlink);
            Test("uninstall validates whole manifest before deletion", InvalidUninstall);
            Test("identical configuration and log conflict preserved", IdenticalMigration);
            Console.WriteLine($"PASS: {_passed} isolated test groups. No Appx, registry, user configuration or real install operations invoked.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { SafePaths.DeleteOwnedTree(_root); }
    }

    private static void Test(string name, Action action)
    {
        action();
        _passed++;
        Console.WriteLine("PASS " + name);
    }
    private static void Assert(bool condition, string message = "assertion failed")
    {
        if (!condition) throw new Exception(message);
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (SetupFailure) { return; }
        catch (JsonException) { return; }
        throw new Exception("Expected rejection");
    }
    private static string Dir(string name)
    {
        var path = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static void Put(string directory, string path, string content)
    {
        var full = Path.Combine(directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
    private static void Manifest(string path, params string[] files) =>
        File.WriteAllText(Path.Combine(path, SafePaths.ManifestName), JsonSerializer.Serialize(files));
    private static string Payload(string version = "new")
    {
        var source = Dir("payload");
        var files = new[] { "Runvoke.WinUI.exe", "Microsoft.UI.Xaml.dll", "coreclr.dll", "Runvoke.Setup.exe", "sub/asset.dat" };
        foreach (var file in files) Put(source, file, version);
        Manifest(source, files);
        return source;
    }
    private static void AppxRemoval()
    {
        var signed = WindowsIntegration.AppxRemovalScript(new AppxIdentity("Runvoke_test", "Runvoke_test", false));
        var development = WindowsIntegration.AppxRemovalScript(new AppxIdentity("Runvoke_test", "Runvoke_test", true));
        Assert(!signed.Contains("-PreserveApplicationData"));
        Assert(development.Contains("-PreserveApplicationData"));
        Assert(signed.Contains("-ErrorAction Stop"));
        Assert(signed.Contains("Package remains"));
    }

    private static void Cli()
    {
        var value = SetupOptions.Parse(["install", "--source", "payload", "--target", "target", "--waitpid", "123", "--migrate-tauri"]);
        Assert(value.Install && value.Source == "payload" && value.WaitPid == 123 && value.MigrateTauri);
        Assert(!SetupOptions.Parse(["uninstall", "--target", "target"]).Install);
        foreach (var args in new[] {
            Array.Empty<string>(), new[] { "install" }, new[] { "uninstall", "--target", "x", "--source", "y" },
            new[] { "install", "--source", "x", "--target", "y", "--waitpid", "0" },
            new[] { "uninstall", "--target", "x", "--target", "y" },
            new[] { "install", "--source", "x", "--target", "y", "--migrate-tauri", "--migrate-tauri" },
            new[] { "install", "--source", "x", "--target", "y", "--waitpid", "-1" },
            new[] { "uninstall", "--target" }, new[] { "uninstall", "--target", "x", "--migrate-tauri" }
        }) Reject(() => SetupOptions.Parse(args));
    }
    private static void RelativePaths()
    {
        foreach (var value in new[] { "", "../x", "a/../x", "a//b", "./x", "a/", "/x", @"C:\x", @"\\host\x", "C:x", "a:b", "a. /x", "a./b", "CON.txt", "COM1", "x/aux", "a\u0001", "a?b" })
            Reject(() => SafePaths.Relative(value));
        Assert(SafePaths.Relative("a/b.dll") == Path.Combine("a", "b.dll"));
        Reject(() => SafePaths.Absolute(@"C:relative"));
        Reject(() => SafePaths.Absolute(@"\\server\share\folder"));
        Reject(() => SafePaths.Absolute(@"\\?\C:\folder"));
        Assert(!SafePaths.IsWithin(Path.Combine(_root, "ab"), Path.Combine(_root, "a")));
    }
    private static void Targets()
    {
        var profile = Dir("profile");
        var local = Path.Combine(profile, "AppData", "Local");
        var windows = Dir("Windows");
        var programs = Dir("ProgramFiles");
        string Check(string path) => SafePaths.Target(path, profile, local, windows, [programs]);
        foreach (var path in new[] { Path.GetPathRoot(_root)!, profile, windows, Path.Combine(windows, "System32"), programs,
                     local, Path.Combine(local, "Runvoke"), Path.Combine(local, "Runvoke", "logs") })
            Reject(() => Check(path));
        var empty = Dir("empty");
        Assert(Check(empty) == empty);
        Assert(Check(Path.Combine(programs, "Runvoke")) == Path.Combine(programs, "Runvoke"));
        Assert(Check(Path.Combine(_root, "new", "app")) == Path.Combine(_root, "new", "app"));
    }
    private static void Manifests()
    {
        foreach (var files in new[] {
            new[] { "../outside" }, new[] { "a", "A" }, new[] { "a/b", @"a\b" },
            new[] { "install-files.json" }, new[] { "a", "a/b" }, new[] { "missing" }
        })
        {
            var path = Dir("bad-manifest");
            Manifest(path, files);
            Reject(() => InstallManifest.Read(path, files[0] == "missing"));
        }
        var malformed = Dir("malformed");
        foreach (var json in new[] { "{}", "[1]", "[null]", "[" })
        {
            Put(malformed, SafePaths.ManifestName, json);
            Reject(() => InstallManifest.Read(malformed, false));
        }
        var source = Payload();
        File.Delete(Path.Combine(source, "coreclr.dll"));
        Reject(() => InstallManifest.Read(source, true));
        source = Payload();
        Put(source, "extra", "injected");
        Reject(() => InstallManifest.Read(source, true));
    }
    private static void Upgrade()
    {
        var target = Dir("target");
        using (var fresh = new InstallTransaction(Payload("old"), target)) { fresh.Publish(); fresh.Complete(); }
        Put(target, "user/notes.txt", "keep");
        Directory.CreateDirectory(Path.Combine(target, "empty-user"));
        using (var upgrade = new InstallTransaction(Payload(), target))
        {
            Assert(File.ReadAllText(Path.Combine(target, "coreclr.dll")) == "old");
            upgrade.Publish();
            var previous = upgrade.Previous;
            Assert(previous != null && Directory.Exists(previous));
            Assert(File.ReadAllText(Path.Combine(target, "coreclr.dll")) == "new");
            Assert(File.ReadAllText(Path.Combine(target, "user/notes.txt")) == "keep");
            Assert(!File.Exists(Path.Combine(previous!, "user/notes.txt")));
            Assert(File.Exists(Path.Combine(previous!, "coreclr.dll")));
            upgrade.Complete();
            Assert(!Directory.Exists(previous!));
        }
        Assert(File.ReadAllText(Path.Combine(target, "user/notes.txt")) == "keep");
        Assert(Directory.Exists(Path.Combine(target, "empty-user")));
        var helper = Path.Combine(target, "Runvoke.Setup.exe");
        FileUninstaller.Run(target, helper);
        Assert(File.Exists(helper) && File.Exists(Path.Combine(target, SafePaths.ManifestName)));
        Assert(File.Exists(Path.Combine(target, "user/notes.txt")));
        Assert(!File.Exists(Path.Combine(target, "coreclr.dll")));
        Assert(!Directory.Exists(Path.Combine(target, "sub")));
        FileUninstaller.Run(target, helper); // Missing owned files are idempotent.
    }
    private static void Unmarked()
    {
        var target = Dir("unmarked"); Put(target, "notes", "keep");
        Reject(() => { using var tx = new InstallTransaction(Payload(), target); });
        Assert(File.ReadAllText(Path.Combine(target, "notes")) == "keep");
    }
    private static void UnknownCollision()
    {
        var target = Dir("collision"); Manifest(target, "old.exe"); Put(target, "old.exe", "old");
        Put(target, "coreclr.dll", "user");
        Reject(() => { using var tx = new InstallTransaction(Payload(), target); });
        Assert(File.ReadAllText(Path.Combine(target, "coreclr.dll")) == "user");
    }
    private static void Rollback()
    {
        {
            var target = Dir("rollback"); Manifest(target, "old.exe"); Put(target, "old.exe", "old");
            var before = Directory.GetDirectories(_root, ".runvoke-stage-*").Length;
            Reject(() =>
            {
                using var tx = new InstallTransaction(Payload(), target, name => { if (name == "published") throw new SetupFailure("injected"); });
                tx.Publish();
            });
            Assert(File.ReadAllText(Path.Combine(target, "old.exe")) == "old");
            Assert(!File.Exists(Path.Combine(target, "coreclr.dll")));
            Assert(InstallManifest.Read(target, false).SequenceEqual(new[] { "old.exe" }));
            Assert(Directory.GetDirectories(_root, ".runvoke-stage-*").Length == before);
        }
        {
            var fresh = Path.Combine(_root, "fresh-rollback-" + Guid.NewGuid().ToString("N"));
            Reject(() =>
            {
                using var tx = new InstallTransaction(Payload(), fresh, name => { if (name == "old-renamed") throw new SetupFailure("injected"); });
                tx.Publish();
            });
            Assert(!Directory.Exists(fresh));
        }
        var newTarget = Path.Combine(_root, "not-yet-present");
        using (var tx = new InstallTransaction(Payload(), newTarget)) tx.Publish();
        Assert(!Directory.Exists(newTarget));
    }
    private static void PreserveAfterCleanup()
    {
        var target = Dir("external-cleanup");
        Manifest(target, "old.exe");
        Put(target, "old.exe", "old");
        string? previous;
        using (var transaction = new InstallTransaction(Payload(), target))
        {
            transaction.Publish();
            transaction.PreservePublished();
            previous = transaction.Previous;
        }
        Assert(File.Exists(Path.Combine(target, "Runvoke.WinUI.exe")));
        Assert(previous != null && File.Exists(Path.Combine(previous, "old.exe")));
    }

    private static void StageFailure()
    {
        var target = Dir("stage-fail"); Manifest(target, "old.exe"); Put(target, "old.exe", "old");
        Reject(() => { using var tx = new InstallTransaction(Payload(), target, _ => throw new SetupFailure("injected")); });
        Assert(File.ReadAllText(Path.Combine(target, "old.exe")) == "old");
    }
    private static void ChangedTarget()
    {
        var target = Dir("changed"); Manifest(target, "old.exe"); Put(target, "old.exe", "old"); Put(target, "user", "a");
        using var tx = new InstallTransaction(Payload(), target);
        Put(target, "user", "b");
        Reject(tx.Publish);
        Assert(File.ReadAllText(Path.Combine(target, "user")) == "b");
    }
    private static void MigrationPriority()
    {
        var profile = Dir("migration-profile");
        var destination = Path.Combine(profile, "data");
        var msix = Dir("msix"); var tauri = Dir("tauri");
        Put(msix, "projects.json", "{\"version\":1}"); Put(tauri, "projects.json", "{\"version\":2}");
        Put(msix, "settings.json", "{\"autostartEnabled\":true}");
        Put(msix, "logs/output.log", "msix"); Put(tauri, "logs/output.log", "tauri");
        var migration = new DataMigration(profile, destination, [("msix", msix), ("tauri", tauri)]);
        Assert(!File.Exists(Path.Combine(destination, "projects.json")));
        migration.Apply();
        Assert(migration.AutostartEnabled);
        Assert(File.ReadAllText(Path.Combine(destination, "projects.json")) == "{\"version\":1}");
        Assert(File.ReadAllText(Path.Combine(destination, "logs/output.log")) == "msix");
        Assert(File.ReadAllText(Path.Combine(migration.BackupDirectory, "tauri/logs/output.log")) == "tauri");
    }
    private static void MigrationConflict()
    {
        var profile = Dir("conflict-profile"); var destination = Dir("data"); var msix = Dir("msix"); var tauri = Dir("tauri");
        Put(destination, "projects.json", "{\"v\":1}"); Put(msix, "projects.json", "{\"v\":2}"); Put(tauri, "projects.json", "{\"v\":3}");
        Reject(() => _ = new DataMigration(profile, destination, [("msix", msix), ("native", destination), ("tauri", tauri)]));
        Assert(File.ReadAllText(Path.Combine(destination, "projects.json")) == "{\"v\":1}");
        var backup = Directory.GetDirectories(profile).Single();
        Assert(File.Exists(Path.Combine(backup, "msix/projects.json")) && File.Exists(Path.Combine(backup, "native/projects.json")) &&
               File.Exists(Path.Combine(backup, "tauri/projects.json")));
    }
    private static void InvalidJson()
    {
        var profile = Dir("invalid-profile"); var source = Dir("invalid-source"); var destination = Path.Combine(profile, "target");
        Put(source, "projects.json", "{secret-invalid");
        Reject(() => _ = new DataMigration(profile, destination, [("msix", source)]));
        Assert(!Directory.Exists(destination));
        Assert(Directory.GetFiles(profile, "projects.json", SearchOption.AllDirectories).Length == 1);
    }
    private static void MigrationRace()
    {
        var profile = Dir("race-profile"); var source = Dir("race-source"); var destination = Dir("race-dest");
        Put(source, "projects.json", "{}");
        var migration = new DataMigration(profile, destination, [("msix", source)]);
        Put(destination, "projects.json", "{\"keep\":true}");
        Reject(migration.Apply);
        Assert(File.ReadAllText(Path.Combine(destination, "projects.json")) == "{\"keep\":true}");
    }
    private static void Autostart()
    {
        var target = Dir("start path");
        Assert(WindowsIntegration.AutostartPointsInto("\"" + Path.Combine(target, "Runvoke.WinUI.exe") + "\" --background", target));
        Assert(!WindowsIntegration.AutostartPointsInto("\"" + target + "-other/app.exe\"", target));
        Assert(!WindowsIntegration.AutostartPointsInto("explorer.exe shell:AppsFolder\\Runvoke", target));
        Assert(!WindowsIntegration.AutostartPointsInto("\"" + Path.Combine(target, "x.cmd") + "\"", target));
    }
    private static void TauriValidation()
    {
        var target = Dir("native");
        Reject(() => WindowsIntegration.ValidateTauriEntry("Other", "Runvoke contributors", _root, "uninstall.exe", target));
        Reject(() => WindowsIntegration.ValidateTauriEntry("Runvoke", "Unknown", _root, "uninstall.exe", target));
        Reject(() => WindowsIntegration.ValidateTauriEntry("Runvoke", "Runvoke contributors", target, "cmd /c something", target));
    }
    private static void Junction()
    {
        var outside = Dir("outside"); Put(outside, "keep", "safe");
        var source = Payload(); var link = Path.Combine(source, "junction");
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J"); start.ArgumentList.Add(link); start.ArgumentList.Add(outside);
        using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit();
        Assert(process.ExitCode == 0, "isolated junction creation failed");
        try
        {
            Reject(() => InstallManifest.Read(source, true));
            Reject(() => SafePaths.Under(source, "junction/keep"));
            var target = Dir("junction-target"); Manifest(target, "junction/keep");
            Directory.Move(link, Path.Combine(target, "junction"));
            link = Path.Combine(target, "junction");
            Reject(() => FileUninstaller.Run(target, null));
            Assert(File.ReadAllText(Path.Combine(outside, "keep")) == "safe");
        }
        finally { Directory.Delete(link); }
    }
    private static void InvalidUninstall()
    {
        var target = Dir("unsafe-uninstall");
        Put(target, "owned.exe", "keep-on-failure");
        Manifest(target, "owned.exe", "../outside");
        Reject(() => FileUninstaller.Run(target, null));
        Assert(File.ReadAllText(Path.Combine(target, "owned.exe")) == "keep-on-failure");
    }
    private static void IdenticalMigration()
    {
        var profile = Dir("identical-profile"); var source = Dir("identical-source"); var target = Dir("identical-target");
        Put(source, "projects.json", "{}"); Put(target, "projects.json", "{}");
        Put(source, "logs/output.log", "source"); Put(target, "logs/output.log", "target");
        var migration = new DataMigration(profile, target, [("msix", source), ("native", target)]);
        migration.Apply();
        Assert(File.ReadAllText(Path.Combine(target, "logs/output.log")) == "target");
        Assert(File.ReadAllText(Path.Combine(migration.BackupDirectory, "msix/logs/output.log")) == "source");
    }
    private static void Hardlink()
    {
        var outside = Dir("hardlink-outside"); Put(outside, "keep", "safe");
        var source = Payload(); var link = Path.Combine(source, "linked");
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "/d", "/c", "mklink", "/H", link, Path.Combine(outside, "keep") }) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit();
        Assert(process.ExitCode == 0, "isolated hardlink creation failed");
        Reject(() => SafePaths.Copy(link, Path.Combine(source, "copy")));
        Assert(!File.Exists(Path.Combine(source, "copy")));
        File.Delete(link);
    }
}
