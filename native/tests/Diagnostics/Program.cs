using System.Reflection;
using Runvoke.WinUI.Core;

var directory = Environment.GetEnvironmentVariable("RUNVOKE_DIAGNOSTIC_TEST_DIRECTORY")
    ?? Path.Combine(Path.GetTempPath(), "Runvoke-DiagnosticTests-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("RUNVOKE_DIAGNOSTIC_TEST_DIRECTORY", directory);
typeof(DiagnosticLog).GetProperty(nameof(DiagnosticLog.DirectoryPath))!.SetValue(null, directory);
DiagnosticLog.Initialize();
if (OperatingSystem.IsWindows()) SetErrorMode(0x0002);
var mode = args.FirstOrDefault();
if (mode is "clean" or "fatal" or "abort" or "unobserved" or "fallback")
{
    DiagnosticLog.BeginSession();
    DiagnosticLog.Info("Test.Session", mode);
    if (mode == "fallback")
    {
        var blockedPath = Path.Combine(directory, "blocked-directory");
        File.WriteAllText(blockedPath, "block");
        typeof(DiagnosticLog).GetProperty(nameof(DiagnosticLog.DirectoryPath))!.SetValue(null, blockedPath);
        DiagnosticLog.Info("Test.Fallback");
        Assert(DiagnosticLog.DirectoryPath != blockedPath, "Write failure switches directory");
    }
    if (mode == "fatal")
        throw new InvalidOperationException("fatal-fixture", new ArgumentException("inner-fixture"));
    if (mode == "abort") Environment.FailFast("diagnostics-test-abort");
    if (mode == "unobserved")
    {
        CreateUnobservedTask();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(20);
        }
    }
    return;
}

var secret = "fixture-sensitive-value-1234";
DiagnosticLog.RegisterSecrets([secret, "abc"]);
var redacted = DiagnosticLog.Redact($"{secret} Bearer test-auth-value password=test-password-value https://user:pass@example.invalid/path abc");
Assert(!redacted.Contains(secret) && !redacted.Contains("test-auth-value") && !redacted.Contains("test-password-value") && !redacted.Contains("user:pass") && !redacted.Contains("abc"), "Secret redaction");
var expected = new InvalidOperationException($"masked={secret}", new ArgumentException("inner-fixture"));
DiagnosticLog.Error("Test.Exception", expected);
await DiagnosticLog.ObserveAsync(Task.FromException(new IOException("observed-fixture")), "Test.Observed");
Parallel.For(0, 150, index => DiagnosticLog.Info("Test.Concurrent", index.ToString()));
var entries = ReadEntries();
Assert(entries.Count(entry => entry.GetProperty("source").GetString() == "Test.Concurrent") == 150, "Concurrent records");
var exception = entries.Last(entry => entry.GetProperty("source").GetString() == "Test.Exception");
Assert(exception.GetProperty("hresult").GetString() == "0x80131509", "HRESULT");
Assert(exception.GetProperty("message").GetString()!.Contains("inner-fixture"), "Inner exception");
Assert(!File.ReadAllText(DiagnosticLog.FilePath).Contains(secret), "No secret on disk");

for (var index = 0; index < 300; index++) DiagnosticLog.Info("Test.Rotation", new string('x', 30000));
var files = Directory.GetFiles(DiagnosticLog.DirectoryPath, "native-errors.log*");
Assert(files.Length == 4, "Bounded rotation count");
Assert(files.All(file => new FileInfo(file).Length <= DiagnosticLog.MaxFileBytes), "Bounded rotation size");
Assert(ReadEntries().Any(), "Valid JSON after rotation");

RunChild("clean", 0);
Assert(!File.Exists(Path.Combine(DiagnosticLog.DirectoryPath, "session.json")), "Clean exit clears marker");
RunChild("fatal", null);
Assert(File.Exists(Path.Combine(DiagnosticLog.DirectoryPath, "session.json")), "Fatal exit preserves marker");
RunChild("clean", 0);
Assert(ReadEntries().Any(entry => entry.GetProperty("source").GetString() == "PreviousSession.UncleanExit"), "Restart detects fatal exit");
Assert(ReadEntries().Any(entry => entry.GetProperty("source").GetString() == "AppDomain.UnhandledException"), "Fatal handler writes stack");
RunChild("abort", null);
Assert(File.Exists(Path.Combine(DiagnosticLog.DirectoryPath, "session.json")), "Fail-fast preserves marker");
RunChild("clean", 0);
RunChild("fallback", 0);
Assert(!File.Exists(Path.Combine(directory, "session.json")), "Fallback removes original session marker");
RunChild("unobserved", 0);
Assert(ReadEntries().Any(entry => entry.GetProperty("source").GetString() == "TaskScheduler.UnobservedTaskException"), "Unobserved task logged");
Console.WriteLine("PASS: redaction, HRESULT, inner exception, observed tasks, concurrency, rotation, clean/fatal/fail-fast exit, restart marker, unobserved tasks");

static IEnumerable<JsonElement> ReadEntries() => File.ReadLines(DiagnosticLog.FilePath)
    .Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
static void Assert(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
}
static void RunChild(string childMode, int? expectedCode)
{
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
        ArgumentList = { Assembly.GetExecutingAssembly().Location, childMode },
    };
    using var process = Process.Start(start)!;
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEndAsync();
    if (!process.WaitForExit(30000)) throw new Exception("Child timed out: " + childMode);
    Task.WaitAll(error, output);
    Assert(expectedCode is { } code ? process.ExitCode == code : process.ExitCode != 0, "Child exit " + childMode);
}
[DllImport("kernel32.dll")]
static extern uint SetErrorMode(uint mode);

[MethodImpl(MethodImplOptions.NoInlining)]
static void CreateUnobservedTask()
{
    var task = Task.Run(() => throw new InvalidOperationException("unobserved-fixture"));
    ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
}
