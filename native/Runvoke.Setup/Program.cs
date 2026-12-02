using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

internal static class Program
{
    private static readonly string[] PayloadFiles =
    {
        "Runvoke.msix",
        "WindowsAppRuntime.msix",
        "Runvoke-Signing.cer",
        "install.ps1",
    };

    [STAThread]
    private static int Main()
    {
        var directory = Path.Combine(Path.GetTempPath(), "RunvokeSetup", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            foreach (var name in PayloadFiles) Extract(name, directory);

            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = false,
                WorkingDirectory = directory,
            };
            foreach (var argument in new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(directory, "install.ps1"),
                "-Msix", Path.Combine(directory, "Runvoke.msix"),
                "-RuntimeMsix", Path.Combine(directory, "WindowsAppRuntime.msix"),
                "-Certificate", Path.Combine(directory, "Runvoke-Signing.cer"),
            })
            {
                start.ArgumentList.Add(argument);
            }
            if (HasResource("migrate.flag")) start.ArgumentList.Add("-RemoveTauri");

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("无法启动安装脚本。");
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                ShowError("安装失败，请查看日志：\n" + Path.Combine(Path.GetTempPath(), "Runvoke", "setup.log"));
                return 1;
            }
            return 0;
        }
        catch (Exception error)
        {
            ShowError("安装程序出错：\n" + error.Message);
            return 1;
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    private static void Extract(string name, string directory)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(value => value.EndsWith("." + name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"缺少安装资源 {name}。");
        using var source = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"无法读取安装资源 {name}。");
        using var target = File.Create(Path.Combine(directory, name));
        source.CopyTo(target);
    }

    private static bool HasResource(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Any(value => value.EndsWith("." + name, StringComparison.OrdinalIgnoreCase));

    private static void ShowError(string message) =>
        MessageBox(IntPtr.Zero, message, "Runvoke 安装", 0x00000010);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
