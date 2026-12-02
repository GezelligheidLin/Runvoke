using Runvoke.WinUI.Core;
using Runvoke.WinUI.Models;

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, got {actual}");
}

foreach (var (input, expected) in new[]
{
    ("abc\bX", "abX"), ("abcdef\rXY", "XYcdef"), ("abcdef\r\x1b[2KXY", "XY"),
    ("abcdef\x1b[3DXY\x1b[K", "abcXY"), ("abcdef\x1b[3G\x1b[1KX", "  Xdef"),
    ("a\x1b[2Cb", "a  b"), ("a\tb", "a       b"), ("abcdefghi\r\tX", "abcdefghX"),
    ("中文\bX", "中 X"), ("😀\bX", " X"), ("e\u0301\bX", "X"),
    ("x\aY", "xY"), ("x\x1b]0;ignored\x07Y", "xY"), ("x\x1bPignore\x1b\\Y", "xY"),
    ("\x1b[31m中文\x1b[0m\r\x1b[2K完成", "完成"), ("a\ud83d", "a�"),
})
{
    for (int split = 0; split <= input.Length; split++)
    {
        var parser = new TerminalLogParser();
        var updates = parser.Feed(input.AsSpan(0, split)).Concat(parser.Feed(input.AsSpan(split))).Concat(parser.Finish());
        Equal(expected, updates.Last().Message);
    }
}

var lines = new TerminalLogParser();
Equal("  spaces  ", lines.Feed("ordinary\r\n\n  spaces  \n")[2].Message);
Equal("progress", lines.Feed("split\r").Single().Mode);
Equal("finish", lines.Feed("\n").Single().Mode);
Equal(0, lines.Finish().Count);
Equal("10%", lines.Feed("10%\r").Single().Message);
Equal(0, lines.Feed("10%\r").Count);
Equal("", lines.Feed("\x1b[2K").Single().Message);
Equal("done", lines.Feed("done\n").Single().Message);
var previous = "";
for (int n = 0; n <= 100; n++)
{
    string frame = $" {n}% building modules {n}/100 modules 1 active";
    string erase = new string('\b', previous.Length) + string.Concat(Enumerable.Repeat(" \b", previous.Length));
    var updates = lines.Feed(erase + frame);
    if (n > 0) Equal(new TerminalLogUpdate(frame, "progress"), updates.Single());
    previous = frame;
}
Equal(new TerminalLogUpdate(previous, "finish"), lines.Feed("\n").Single());
lines.Feed(new string('x', 100_000));
Equal("ok", lines.Feed("\r\x1b[Kok\n").Single().Message);
lines.Feed("\x1b[" + new string('9', 100_000));
Equal("ok", lines.Feed("mOK\rok\n").Single().Message);
Equal(true, TerminalLogParser.LimitMessage(string.Concat(Enumerable.Repeat("😀", 4_001))).StartsWith(string.Concat(Enumerable.Repeat("😀", 4_000)) + "…"));

var history = new LogHistoryStore();
void Add(string text, string mode = "append", string stream = "stdout", string run = "r") =>
    history.Append(new LogEvent(run, "project", stream, text, 0, mode));
Add("A 10%", "progress");
long id = history.Read("r", 500).Single().RowId;
Add("error", stream: "stderr");
Add("A 100%", "finish");
Add("B 10%", "progress");
Add("B 100%", "finish");
Add("ordinary");
Add("other", run: "r2");
var snapshot = history.Read("r", 500);
Equal("A 100%|error|B 100%|ordinary", string.Join("|", snapshot.Select(row => row.Message)));
Equal(id, snapshot[0].RowId);
Equal("other", history.Read("r2", 500).Single().Message);
Add("webpack 10%", "progress");
Add("ordinary");
Add("next stage", "progress");
Equal("finish", history.Read("r", 3)[0].Mode);
var links = new LogLinkService();
Add("http://localhost:1");
Add("https://localhost:2");
Add("Local : http://localhost:3/path!");
long local = history.Read("r", 1)[0].RowId;
Add("copy of http://localhost:3/path");
Equal<long?>(local, links.FindLocalRow(history.Read("r", 500)));
Equal("http://localhost:3/path", links.Split("Local : http://localhost:3/path!")[1].Url);
for (int i = 0; i < 2_500; i++) Add(i.ToString());
Equal(2_000, history.Read("r", 2_000).Count);
Equal("2000", history.Read("r", 500)[0].Message);
history.Remove("r");
Equal(0, history.Read("r", 500).Count);
Equal(1, history.Read("r2", 500).Count);
Console.WriteLine("Terminal parsing, progress history, isolation, limits and localhost links passed.");
