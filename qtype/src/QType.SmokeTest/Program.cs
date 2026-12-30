using System.Diagnostics;
using System.Text;
using QType.Engine;

Console.OutputEncoding = Encoding.UTF8;

string dataDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../engine/data"));
if (!Directory.Exists(dataDir))
    dataDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "../engine/data"));
if (!Directory.Exists(dataDir))
    dataDir = "/d/PROJECTS/gemini/phonekeeb/engine/data";

byte[] ReadData(string name) => File.ReadAllBytes(Path.Combine(dataDir, name));

var swCore = Stopwatch.StartNew();
var runtime = new EngineRuntime(ReadData, loadFullSynchronously: false);
swCore.Stop();
Console.WriteLine($"Core boot: {swCore.ElapsedMilliseconds} ms ({runtime.Status})");

var swFull = Stopwatch.StartNew();
var fullRuntime = new EngineRuntime(ReadData, loadFullSynchronously: true);
swFull.Stop();
Console.WriteLine($"Full boot: {swFull.ElapsedMilliseconds} ms ({fullRuntime.Status})");

var cases = new (string Input, string ExpectedTopContains, SuggestionKind ExpectedKind)[]
{
    ("I think teh", "the", SuggestionKind.Typo),
    ("This is recieve", "receive", SuggestionKind.Typo),
    ("dobry", "dobrý", SuggestionKind.Diacritic),
    ("Ahoj jak se mas", "máš", SuggestionKind.Diacritic),
    ("jakse", "jak se", SuggestionKind.Typo),
    ("thecat", "the cat", SuggestionKind.Typo),
    ("Please send the inform", "information", SuggestionKind.Completion),
    ("I dont", "don't", SuggestionKind.Diacritic),
    ("Co se ", "", SuggestionKind.NextWord),
    ("https://github.com/urza/phonek", "", SuggestionKind.Completion),
};

int failures = 0;
foreach (var (input, expected, expectedKind) in cases)
{
    var session = new TextSession();
    session.SetBufferFromExternalContext(input);
    var snap = fullRuntime.Predict(session, 6);
    string top = snap.Top?.Word ?? "(none)";
    bool autoFix = fullRuntime.TryAutoFixOnSpace(snap, out var fixWord);

    Console.WriteLine(
        $"[{snap.LatencyMs,5:F2} ms] \"{input}\" -> top=\"{top}\" kind={snap.TopKind} tech={snap.IsTechnical} " +
        $"EN={snap.EnPercent}%/CS={snap.CsPercent}% autofix={(autoFix ? fixWord.Word : "-")} | " +
        string.Join(", ", snap.Items.Take(4).Select(x => $"{x.Word}({x.Prob * 100:F0}%)")));

    if (expected.Length > 0 && !snap.Items.Take(3).Any(x => x.Word.Equals(expected, StringComparison.OrdinalIgnoreCase)))
    {
        Console.WriteLine($"  FAIL: expected '{expected}' in top 3");
        failures++;
    }
    if (input.StartsWith("https://") && !snap.IsTechnical)
    {
        Console.WriteLine("  FAIL: expected URL token to be flagged technical");
        failures++;
    }
    if (!input.StartsWith("https://") && expectedKind != snap.TopKind && expectedKind != SuggestionKind.Completion)
    {
        Console.WriteLine($"  NOTE: top kind was {snap.TopKind} (expected {expectedKind})");
    }
}

// Verify Czech dead-key combiner
var deadSession = new TextSession();
deadSession.AppendTypedText("dobr");
deadSession.OnDeadKey('\u00B4');
deadSession.AppendChar('y');
if (deadSession.BufferText != "dobrý")
{
    Console.WriteLine($"FAIL: dead key expected 'dobrý', got '{deadSession.BufferText}'");
    failures++;
}
else
{
    Console.WriteLine($"Dead-key combine check: OK ('{deadSession.BufferText}')");
}

// Verify Option 1 auto-space punctuation snap-back + chained Tab spacing
var snapSession = new TextSession();
snapSession.SetBufferFromExternalContext("first");
snapSession.ApplyReplacementToBuffer(5, "first ");
if (!TextSession.IsAutoSpaceSnapPunctuation(',') || !TextSession.AutoSpaceSnapKeepsTrailingSpace(',') ||
    !TextSession.IsAutoSpaceSnapPunctuation(')') || TextSession.AutoSpaceSnapKeepsTrailingSpace(')') ||
    TextSession.IsAutoSpaceSnapPunctuation(':'))
{
    Console.WriteLine("FAIL: auto-space snap punctuation predicate mismatch");
    failures++;
}
snapSession.ApplyReplacementToBuffer(1, ", ");
snapSession.ApplyReplacementToBuffer(0, "second ");
if (snapSession.BufferText != "first, second ")
{
    Console.WriteLine($"FAIL: expected 'first, second ' after Tab + comma + Tab, got '{snapSession.BufferText}'");
    failures++;
}
if (!TextSession.NeedsLeadingSpaceBeforeNextWord("hello,") || !TextSession.NeedsLeadingSpaceBeforeNextWord("(word)") ||
    TextSession.NeedsLeadingSpaceBeforeNextWord("hello, "))
{
    Console.WriteLine("FAIL: NeedsLeadingSpaceBeforeNextWord mismatch");
    failures++;
}
else
{
    Console.WriteLine($"Auto-space snap-back + chained Tab check: OK ('{snapSession.BufferText}')");
}

return failures == 0 ? 0 : 1;
