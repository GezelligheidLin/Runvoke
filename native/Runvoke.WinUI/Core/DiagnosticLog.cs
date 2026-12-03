using System.Reflection;

namespace Runvoke.WinUI.Core;

internal static class DiagnosticLog
{
    internal const long MaxFileBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly string Session = Guid.NewGuid().ToString("N");
    private static readonly string Version = typeof(DiagnosticLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    private static string[] _secrets = [];
    private static bool _initialized;
    private static bool _fatal;
    private static FileStream? _sessionFile;
    private static string? _sessionPath;
    public static string DirectoryPath { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Runvoke", "logs");
    public static string FilePath => Path.Combine(DirectoryPath, "native-errors.log");

    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                if (Regex.IsMatch(entry.Key.ToString() ?? "", "(?i)token|secret|password|credential|api_?key|private_?key"))
                    RegisterSecrets([entry.Value?.ToString() ?? ""]);
            AppDomain.CurrentDomain.UnhandledException += (_, args) => Fatal("AppDomain.UnhandledException", args.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, args) => Error("TaskScheduler.UnobservedTaskException", args.Exception);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => EndSession();
            Write("info", "Process.Start", $"OS={Environment.OSVersion}; architecture={RuntimeInformation.ProcessArchitecture}; runtime={Environment.Version}");
        }
    }

    public static void BeginSession()
    {
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(DirectoryPath, "session.json");
                if (File.Exists(path))
                    Write("warning", "PreviousSession.UncleanExit", File.ReadAllText(path));
                _sessionFile = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                _sessionPath = path;
                var content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { session = Session, version = Version, pid = Environment.ProcessId, started = DateTimeOffset.Now }));
                _sessionFile.Write(content);
                _sessionFile.Flush(true);
            }
            Info("Session.Start");
            _ = ObserveAsync(Task.Run(CollectWindowsReports), "WindowsErrorReporting.Collect");
        }
        catch (Exception error) { Error("Session.Marker", error); }
    }

    private static void EndSession()
    {
        lock (Gate)
        {
            if (_sessionFile is null) return;
            Info(_fatal ? "Session.FatalExit" : "Session.Exit");
            _sessionFile.Dispose();
            _sessionFile = null;
            if (!_fatal)
            {
                try { File.Delete(_sessionPath!); }
                catch (Exception error) { Error("Session.Cleanup", error); }
            }
        }
    }

    public static void RegisterSecrets(IEnumerable<string> values)
    {
        lock (Gate)
            _secrets = _secrets.Concat(values.Where(value => !string.IsNullOrEmpty(value)))
                .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
    }

    public static string Redact(string value)
    {
        foreach (var secret in Volatile.Read(ref _secrets)) value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        value = Regex.Replace(value, @"(?i)\bBearer\s+[^\s""'<>]+", "Bearer [REDACTED]");
        value = Regex.Replace(value, @"(?i)(\b(?:token|access_token|api[_-]?key|secret|password|authorization)\b[""']?\s*[:=]\s*[""']?)[^\s""',;&}]+", "$1[REDACTED]");
        value = Regex.Replace(value, @"(https?://)[^/\s:@]+:[^/\s@]+@", "$1[REDACTED]@");
        return value;
    }

    public static void Info(string source, string message = "") => Write("info", source, message);
    public static void Error(string source, Exception error) => Write("error", source, error.ToString(), error.HResult);
    public static void Fatal(string source, Exception? error)
    {
        _fatal = true;
        Write("fatal", source, error?.ToString() ?? "Non-Exception failure", error?.HResult);
    }

    public static async Task ObserveAsync(Task task, string source)
    {
        try { await task; }
        catch (Exception error) { Error(source, error); }
    }

    private static void Write(string level, string source, string message, int? hresult = null)
    {
        try
        {
            var safeMessage = Redact(message);
            if (safeMessage.Length > 32768) safeMessage = safeMessage[..32768] + " [truncated]";
            var line = JsonSerializer.Serialize(new
            {
                time = DateTimeOffset.Now, level, source = Redact(source), session = Session,
                pid = Environment.ProcessId, thread = Environment.CurrentManagedThreadId, version = Version,
                hresult = hresult is { } code ? $"0x{code:X8}" : null, message = safeMessage,
            }) + Environment.NewLine;
            lock (Gate)
            {
                try { Append(line); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    DirectoryPath = Path.Combine(Path.GetTempPath(), "Runvoke", "logs");
                    Append(line);
                }
            }
        }
        catch (Exception error)
        {
            // Reporting must not replace the failure being diagnosed.
            Debug.WriteLine($"Runvoke diagnostics unavailable: {error.GetType().Name}");
        }
    }

    private static void Append(string line)
    {
        Directory.CreateDirectory(DirectoryPath);
        if (File.Exists(FilePath) && new FileInfo(FilePath).Length + Encoding.UTF8.GetByteCount(line) > MaxFileBytes)
        {
            for (var index = 3; index >= 1; index--)
            {
                var previous = index == 1 ? FilePath : FilePath + "." + (index - 1);
                if (File.Exists(previous)) File.Move(previous, FilePath + "." + index, true);
            }
        }
        using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var bytes = Encoding.UTF8.GetBytes(line);
        stream.Write(bytes);
        stream.Flush(true);
    }

    private static void CollectWindowsReports()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "WER"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "WER"),
        };
        foreach (var root in roots)
        foreach (var category in new[] { "ReportArchive", "ReportQueue" })
        {
            try
            {
                var directory = Path.Combine(root, category);
                if (!Directory.Exists(directory)) continue;
                foreach (var report in new DirectoryInfo(directory).EnumerateDirectories("*Runvoke*")
                    .OrderByDescending(item => item.LastWriteTimeUtc).Take(5))
                {
                    var path = Path.Combine(report.FullName, "Report.wer");
                    if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) continue;
                    var fields = File.ReadLines(path).Where(line => Regex.IsMatch(line, @"^(EventType|AppName|ReportIdentifier|Sig\[\d+\]\.(Name|Value))="));
                    Info("WindowsErrorReporting.Report", string.Join(Environment.NewLine, fields));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Error("WindowsErrorReporting.Read", error);
            }
        }
    }

    public static void OpenDirectory()
    {
        Directory.CreateDirectory(DirectoryPath);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe", UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { DirectoryPath },
        });
    }
}
