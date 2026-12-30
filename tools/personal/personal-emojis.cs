#:property TargetFramework=net11.0
#:property Nullable=enable
#:property ImplicitUsings=enable

// Personal Emoji & Context Inspector for Signal and Discord exports.
// Self-contained single-file .NET 11 app (zero NuGet packages, zero external binaries).
//
// Drop next to your signal*.jsonl / discord*.jsonl exports (or inside tools/personal/) and run:
//   dotnet personal-emojis.cs
// Or pass explicit files / folders (supports exported .jsonl, raw Signal main.jsonl,
// and raw DiscordChatExporter .json files):
//   dotnet tools/personal/personal-emojis.cs <files-or-folders...> [-o emoji-report.html]

using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

return EmojiInspectorApp.Run(args);

internal enum GapKind
{
    Space = 0,
    Glued = 1,
    EndPunct = 2,   // . ! ? … between word and emoji ("díky! 🙏")
    ClausePunct = 3 // , ; : - between word and emoji
}

internal enum PlacementKind
{
    Standalone = 0,    // message has emojis only, zero words ("👍", "😂😂")
    EndSpace = 1,      // at end of message/line after word + space ("díky moc 🙏")
    EndGlued = 2,      // at end of message/line glued to word ("haha😂")
    AfterPunct = 3,    // right after . ! ? … ("Díky! 🙏", "Fakt? 😅")
    MidSentence = 4,   // words both before and after ("bylo to 🔥 fakt")
    Opener = 5         // before the first word of a message ("👀 koukni na to")
}

internal enum StreamItemKind
{
    Word,
    Emoji,
    EndPunct,
    OtherPunct
}

internal readonly record struct StreamItem(
    StreamItemKind Kind,
    string Surface,
    string Key,
    bool GluedToPrev);

internal sealed class CliOptions
{
    public readonly List<string> Targets = [];
    public string? OutputHtmlPath;
    public string? SummaryJsonPath;
    public string? DiscordAuthor;
    public bool IncludeAi;
    public bool Recursive;
    public bool ShowSnippetsInConsole;
    public bool QuietSummary;
    public bool OpenBrowser;
    public int TopEmojisConsole = 25;
    public int TopTriggersConsole = 30;
    public int MinTriggerHits = 3;
}

internal sealed record InputChatMessage(
    string Src,
    long TimestampSec,
    bool HasTimestamp,
    string Text);

internal static class EmojiInspectorApp
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Run(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        string scriptDir = GetScriptDirectory();
        CliOptions opts;
        try
        {
            opts = ParseArgs(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            PrintUsage(Console.Error);
            return 2;
        }

        if (opts is null)
        {
            return 0;
        }

        bool autoDiscovered = false;
        List<string> inputFiles = ResolveInputFiles(opts, scriptDir, out autoDiscovered);

        if (inputFiles.Count == 0 && !Console.IsInputRedirected)
        {
            Console.Write("Path to Signal/Discord .jsonl (or export folder / .json): ");
            string? line = Console.ReadLine();
            if (!string.IsNullOrWhiteSpace(line))
            {
                foreach (string part in SplitInteractivePaths(line))
                {
                    opts.Targets.Add(part);
                }
                inputFiles = ResolveInputFiles(opts, scriptDir, out autoDiscovered);
            }
        }

        if (inputFiles.Count == 0)
        {
            Console.Error.WriteLine("No Signal or Discord input files found.");
            Console.Error.WriteLine("Tip: pass your signal*.jsonl / discord*.jsonl files (from signal-export and discord-export),");
            Console.Error.WriteLine("or drop personal-emojis.cs directly into the folder containing those .jsonl files.");
            PrintUsage(Console.Error);
            return 1;
        }

        var sw = Stopwatch.StartNew();
        var loadSummary = MessageLoader.LoadAll(inputFiles, opts);

        if (loadSummary.Messages.Count == 0)
        {
            Console.Error.WriteLine("0 chat messages were loaded from the selected files.");
            if (loadSummary.SkippedPostTyposFiles > 0)
            {
                Console.Error.WriteLine(
                    "Note: cleaned-messages.jsonl files from personal-typos already have emojis stripped. " +
                    "Point this tool at your pre-typos signal*.jsonl and discord*.jsonl files instead.");
            }
            if (loadSummary.SkippedAiMessages > 0 && !opts.IncludeAi)
            {
                Console.Error.WriteLine(
                    $"Note: {loadSummary.SkippedAiMessages:N0} AI-prompt messages (claude/gpt) were skipped. " +
                    "Pass --include-ai if you also want to inspect those.");
            }
            return 1;
        }

        var report = CorpusAnalyzer.Analyze(loadSummary.Messages, opts.MinTriggerHits);
        sw.Stop();

        string outHtml = ResolveOutputHtmlPath(opts.OutputHtmlPath, inputFiles, autoDiscovered, scriptDir);
        string? outDir = Path.GetDirectoryName(outHtml);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        string html = HtmlReportBuilder.Build(report, loadSummary, sw.Elapsed.TotalSeconds);
        File.WriteAllText(outHtml, html, Utf8NoBom);

        if (!string.IsNullOrWhiteSpace(opts.SummaryJsonPath))
        {
            string jsonPath = Path.GetFullPath(opts.SummaryJsonPath);
            string? jDir = Path.GetDirectoryName(jsonPath);
            if (!string.IsNullOrEmpty(jDir)) Directory.CreateDirectory(jDir);
            File.WriteAllBytes(jsonPath, SummaryExporter.BuildSafeJson(report, loadSummary));
        }

        ConsoleReporter.Print(report, loadSummary, opts, outHtml, sw.Elapsed.TotalSeconds);

        if (opts.OpenBrowser)
        {
            TryOpenInBrowser(outHtml);
        }

        return 0;
    }

    private static string GetScriptDirectory()
    {
        if (AppContext.GetData("EntryPointFileDirectoryPath") is string entryDir &&
            !string.IsNullOrWhiteSpace(entryDir) &&
            Directory.Exists(entryDir))
        {
            return Path.GetFullPath(entryDir);
        }
        return Directory.GetCurrentDirectory();
    }

    private static CliOptions ParseArgs(string[] args)
    {
        var opts = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-h" or "--help" or "help":
                    PrintUsage(Console.Out);
                    Environment.Exit(0);
                    break;
                case "-o" or "--out":
                    opts.OutputHtmlPath = NextVal(args, ref i, a);
                    break;
                case "--summary-json":
                    opts.SummaryJsonPath = NextVal(args, ref i, a);
                    break;
                case "-a" or "--author":
                    opts.DiscordAuthor = NextVal(args, ref i, a);
                    break;
                case "--include-ai":
                    opts.IncludeAi = true;
                    break;
                case "-r" or "--recursive":
                    opts.Recursive = true;
                    break;
                case "--snippets":
                    opts.ShowSnippetsInConsole = true;
                    break;
                case "--quiet-summary":
                    opts.QuietSummary = true;
                    break;
                case "--open":
                    opts.OpenBrowser = true;
                    break;
                case "--top":
                    opts.TopEmojisConsole = ParsePositiveInt(a, NextVal(args, ref i, a), 1, 500);
                    opts.TopTriggersConsole = Math.Max(opts.TopEmojisConsole, 30);
                    break;
                case "--min-hits":
                    opts.MinTriggerHits = ParsePositiveInt(a, NextVal(args, ref i, a), 1, 1000);
                    break;
                default:
                    if (a.StartsWith('-'))
                        throw new ArgumentException($"Unknown option '{a}'.");
                    opts.Targets.Add(a);
                    break;
            }
        }
        return opts;
    }

    private static string NextVal(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length)
            throw new ArgumentException($"Missing value after '{flag}'.");
        return args[++i];
    }

    private static int ParsePositiveInt(string flag, string raw, int min, int max)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < min || n > max)
            throw new ArgumentException($"Expected integer in [{min}, {max}] for '{flag}'.");
        return n;
    }

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("Usage:");
        w.WriteLine("  dotnet personal-emojis.cs [<file-or-folder> ...] [options]");
        w.WriteLine("  dotnet personal-emojis.cs help");
        w.WriteLine();
        w.WriteLine("Supported inputs:");
        w.WriteLine("  - Exported/cleaned .jsonl files from signal-export, discord-export, and jsonl-clean");
        w.WriteLine("  - Raw Signal backup main.jsonl (or backup folder containing main.jsonl)");
        w.WriteLine("  - Raw DiscordChatExporter .json files");
        w.WriteLine("  (With no paths, auto-discovers *.jsonl in the current folder or next to personal-emojis.cs.)");
        w.WriteLine();
        w.WriteLine("Options:");
        w.WriteLine("  --out <path.html>         Output interactive HTML report (default: ./emoji-report.html)");
        w.WriteLine("  --summary-json <path>     Also write aggregate snippet-free JSON summary");
        w.WriteLine("  --author <name|id>        Your Discord username/nickname/ID (only needed for raw Discord .json)");
        w.WriteLine("  --min-hits <n>            Minimum trigger occurrences for Context -> Emoji table (default: 3)");
        w.WriteLine("  --top <n>                 Rows to show in terminal tables (default: 25)");
        w.WriteLine("  --snippets                Also print sample message snippets to terminal stdout");
        w.WriteLine("  --quiet-summary           Print aggregate numeric counts only (no trigger words on stdout)");
        w.WriteLine("  --include-ai              Include claude/chatgpt messages (skipped by default)");
        w.WriteLine("  --recursive               Scan subdirectories when a folder is given");
        w.WriteLine("  --open                    Open emoji-report.html in your default browser when done");
        w.WriteLine("  help                      Show this help (note: --help invokes dotnet's own help)");
    }

    private static IEnumerable<string> SplitInteractivePaths(string raw)
    {
        var results = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && (c == ';' || c == ','))
            {
                string item = sb.ToString().Trim();
                if (item.Length > 0) results.Add(item);
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        string tail = sb.ToString().Trim();
        if (tail.Length > 0) results.Add(tail);
        return results;
    }

    private static List<string> ResolveInputFiles(CliOptions opts, string scriptDir, out bool autoDiscovered)
    {
        autoDiscovered = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        SearchOption searchOpt = opts.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

        void AddCandidate(string path, bool explicitFile)
        {
            string full = Path.GetFullPath(path);
            if (!explicitFile && IsGeneratedArtifactJsonl(Path.GetFileName(full)))
                return;
            if (seen.Add(full))
                files.Add(full);
        }

        if (opts.Targets.Count > 0)
        {
            foreach (string raw in opts.Targets)
            {
                string cleaned = raw.Trim().Trim('"');
                if (string.IsNullOrEmpty(cleaned)) continue;

                if (File.Exists(cleaned))
                {
                    AddCandidate(cleaned, explicitFile: true);
                }
                else if (Directory.Exists(cleaned))
                {
                    string signalMain = Path.Combine(cleaned, "main.jsonl");
                    if (File.Exists(signalMain) && File.Exists(Path.Combine(cleaned, "metadata.json")))
                    {
                        AddCandidate(signalMain, explicitFile: true);
                        continue;
                    }

                    foreach (string p in Directory.EnumerateFiles(cleaned, "*.jsonl", searchOpt)
                                 .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        AddCandidate(p, explicitFile: false);
                    }

                    if (files.Count == 0)
                    {
                        foreach (string p in Directory.EnumerateFiles(cleaned, "*.json", searchOpt)
                                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                        {
                            if (Path.GetFileName(p).Equals("metadata.json", StringComparison.OrdinalIgnoreCase) ||
                                Path.GetFileName(p).Equals("approved-words.json", StringComparison.OrdinalIgnoreCase) ||
                                Path.GetFileName(p).Equals("personal-model.json", StringComparison.OrdinalIgnoreCase) ||
                                Path.GetFileName(p).Equals("package.json", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            AddCandidate(p, explicitFile: false);
                        }
                    }
                }
                else
                {
                    Console.Error.WriteLine($"Warning: path not found, skipping: {cleaned}");
                }
            }
            return files;
        }

        // Auto-discover *.jsonl in current working directory, script directory, or
        // unified pipeline work/normalized/ directory.
        string cwd = Directory.GetCurrentDirectory();
        foreach (string dir in new[]
        {
            cwd,
            scriptDir,
            Path.Combine(scriptDir, "work", "normalized"),
            Path.Combine(cwd, "work", "normalized"),
        })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string p in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly)
                         .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(p);
                if (IsGeneratedArtifactJsonl(name)) continue;
                if (!opts.IncludeAi && LooksLikeAiFilename(name)) continue;
                AddCandidate(p, explicitFile: false);
            }
            if (files.Count > 0)
            {
                autoDiscovered = true;
                break;
            }
        }

        return files;
    }

    private static bool IsGeneratedArtifactJsonl(string fileName) =>
        fileName.StartsWith("cleaned-", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("cleaned-messages.jsonl", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeAiFilename(string fileName) =>
        fileName.StartsWith("claude", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("chatgpt", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("gpt", StringComparison.OrdinalIgnoreCase);

    private static string ResolveOutputHtmlPath(string? rawOut, List<string> inputFiles, bool autoDiscovered, string scriptDir)
    {
        if (!string.IsNullOrWhiteSpace(rawOut))
        {
            string cleaned = rawOut.Trim().Trim('"');
            if (Directory.Exists(cleaned) ||
                cleaned.EndsWith(Path.DirectorySeparatorChar) ||
                cleaned.EndsWith(Path.AltDirectorySeparatorChar))
            {
                return Path.Combine(Path.GetFullPath(cleaned), "emoji-report.html");
            }
            return Path.GetFullPath(cleaned);
        }

        if (autoDiscovered && inputFiles.Count > 0)
        {
            string? dir = Path.GetDirectoryName(inputFiles[0]);
            if (!string.IsNullOrEmpty(dir))
            {
                // When auto-discovered from tools/personal/work/normalized/, write
                // directly into sibling ./output/emoji-report.html.
                if (Path.GetFileName(dir).Equals("normalized", StringComparison.OrdinalIgnoreCase))
                {
                    string? parent = Directory.GetParent(dir)?.FullName;
                    if (parent is not null && Path.GetFileName(parent).Equals("work", StringComparison.OrdinalIgnoreCase))
                    {
                        string? root = Directory.GetParent(parent)?.FullName;
                        if (!string.IsNullOrEmpty(root))
                            return Path.Combine(root, "output", "emoji-report.html");
                    }
                }
                return Path.Combine(dir, "emoji-report.html");
            }
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "emoji-report.html");
    }

    private static void TryOpenInBrowser(string htmlPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", htmlPath);
            }
            else if (OperatingSystem.IsLinux())
            {
                Process.Start("xdg-open", htmlPath);
            }
        }
        catch
        {
            // Ignore browser launch errors in headless environments.
        }
    }
}

// ============================================================================
// Multi-Format Loader (Standard .jsonl, Raw Signal main.jsonl, Discord .json)
// ============================================================================

internal sealed class LoadSummary
{
    public readonly List<InputChatMessage> Messages = [];
    public readonly List<string> LoadedFiles = [];
    public int SkippedAiMessages;
    public int SkippedEmptyMessages;
    public int SkippedMalformedLines;
    public int SkippedPostTyposFiles;
}

internal static class MessageLoader
{
    public static LoadSummary LoadAll(List<string> files, CliOptions opts)
    {
        var summary = new LoadSummary();

        foreach (string path in files)
        {
            string ext = Path.GetExtension(path);
            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                LoadDiscordJson(path, opts, summary);
            }
            else
            {
                LoadJsonl(path, opts, summary);
            }
        }

        // Sort chronologically when timestamps exist so recency and sample ordering are stable.
        summary.Messages.Sort(static (a, b) =>
        {
            if (a.HasTimestamp && b.HasTimestamp)
                return a.TimestampSec.CompareTo(b.TimestampSec);
            if (a.HasTimestamp != b.HasTimestamp)
                return a.HasTimestamp ? -1 : 1;
            return 0;
        });

        return summary;
    }

    private static void LoadJsonl(string path, CliOptions opts, LoadSummary summary)
    {
        string fileName = Path.GetFileName(path);
        string inferredSrc = InferSourceFromFileName(fileName);

        // Peek first non-empty JSON line to detect raw Signal main.jsonl or post-typos cleaned-messages.jsonl.
        string? firstLine = null;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                firstLine = line;
                break;
            }
        }

        if (firstLine is null) return;

        try
        {
            using var peekDoc = JsonDocument.Parse(firstLine);
            JsonElement root = peekDoc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("segments", out _) && !root.TryGetProperty("text", out _))
                {
                    Console.Error.WriteLine(
                        $"Skipping {fileName}: post-typos cleaned-messages.jsonl already has emojis stripped.");
                    summary.SkippedPostTyposFiles++;
                    return;
                }

                if (root.TryGetProperty("recipient", out _) ||
                    root.TryGetProperty("chat", out _) ||
                    root.TryGetProperty("chatItem", out _) ||
                    root.TryGetProperty("backupInfo", out _))
                {
                    LoadRawSignalMainJsonl(path, summary);
                    return;
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to line-by-line reader which counts malformed lines.
        }

        int loadedFromFile = 0;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                if (!root.TryGetProperty("text", out JsonElement textEl) || textEl.ValueKind != JsonValueKind.String)
                    continue;

                string text = textEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(text))
                {
                    summary.SkippedEmptyMessages++;
                    continue;
                }

                string src = inferredSrc;
                if (root.TryGetProperty("src", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String)
                {
                    string? rawSrc = srcEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(rawSrc))
                        src = NormalizeSourceLabel(rawSrc);
                }

                if (!opts.IncludeAi && IsAiSource(src))
                {
                    summary.SkippedAiMessages++;
                    continue;
                }

                bool hasTs = TryReadUnixSeconds(root, "ts", out long tsSec);
                summary.Messages.Add(new InputChatMessage(src, tsSec, hasTs, text));
                loadedFromFile++;
            }
            catch (JsonException)
            {
                summary.SkippedMalformedLines++;
            }
        }

        if (loadedFromFile > 0)
            summary.LoadedFiles.Add(fileName);
    }

    private static void LoadRawSignalMainJsonl(string path, LoadSummary summary)
    {
        string? selfRecipientId = null;
        int loaded = 0;

        // Pass 1: discover self recipient id (if present before or after chat items).
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"self\"", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("recipient", out JsonElement rec) &&
                    rec.ValueKind == JsonValueKind.Object &&
                    rec.TryGetProperty("self", out _))
                {
                    selfRecipientId = ReadIdAsString(rec, "id");
                    if (selfRecipientId is not null) break;
                }
            }
            catch (JsonException)
            {
            }
        }

        // Pass 2: extract outgoing text messages.
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"chatItem\"", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("chatItem", out JsonElement item) ||
                    item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                bool hasOutgoing = item.TryGetProperty("outgoing", out _);
                bool hasIncoming = item.TryGetProperty("incoming", out _);
                bool hasDirectionless = item.TryGetProperty("directionless", out _);
                bool isMine = hasOutgoing ||
                              (!hasIncoming && !hasDirectionless && selfRecipientId is not null &&
                               ReadIdAsString(item, "authorId") == selfRecipientId);
                if (!isMine) continue;

                if (!item.TryGetProperty("standardMessage", out JsonElement std) || std.ValueKind != JsonValueKind.Object)
                    continue;
                if (!std.TryGetProperty("text", out JsonElement txt) || txt.ValueKind != JsonValueKind.Object)
                    continue;
                if (!txt.TryGetProperty("body", out JsonElement bodyEl) || bodyEl.ValueKind != JsonValueKind.String)
                    continue;

                string body = bodyEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(body))
                {
                    summary.SkippedEmptyMessages++;
                    continue;
                }

                bool hasTs = TryReadUnixSeconds(item, "dateSent", out long tsSec);
                summary.Messages.Add(new InputChatMessage("signal", tsSec, hasTs, body));
                loaded++;
            }
            catch (JsonException)
            {
                summary.SkippedMalformedLines++;
            }
        }

        if (loaded > 0)
            summary.LoadedFiles.Add(Path.GetFileName(path));
    }

    private static void LoadDiscordJson(string path, CliOptions opts, LoadSummary summary)
    {
        string fileName = Path.GetFileName(path);
        using FileStream fs = File.OpenRead(path);
        using JsonDocument doc = JsonDocument.Parse(fs, new JsonDocumentOptions { MaxDepth = 256 });
        JsonElement root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("messages", out JsonElement messagesEl) ||
            messagesEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        string? channelType = null;
        string? channelName = null;
        if (root.TryGetProperty("channel", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.Object)
        {
            channelType = GetStr(chEl, "type");
            channelName = GetStr(chEl, "name");
        }

        var authors = new Dictionary<string, (string Id, string Name, string Nick, bool IsBot, int Count)>(StringComparer.Ordinal);
        foreach (JsonElement msg in messagesEl.EnumerateArray())
        {
            if (msg.ValueKind != JsonValueKind.Object || !IsDiscordUserMessageType(msg)) continue;
            if (!msg.TryGetProperty("author", out JsonElement aEl) || aEl.ValueKind != JsonValueKind.Object) continue;
            string id = GetStr(aEl, "id") ?? "";
            string name = GetStr(aEl, "name") ?? "";
            string nick = GetStr(aEl, "nickname") ?? "";
            bool isBot = aEl.TryGetProperty("isBot", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.True;
            string key = !string.IsNullOrEmpty(id) ? "id:" + id : "name:" + name.ToLowerInvariant();
            if (string.IsNullOrEmpty(key)) continue;
            string? content = GetStr(msg, "content");
            if (string.IsNullOrWhiteSpace(content)) continue;

            if (authors.TryGetValue(key, out var prev))
                authors[key] = (id, !string.IsNullOrEmpty(name) ? name : prev.Name, !string.IsNullOrEmpty(nick) ? nick : prev.Nick, prev.IsBot || isBot, prev.Count + 1);
            else
                authors[key] = (id, name, nick, isBot, 1);
        }

        if (authors.Count == 0) return;

        string? targetKey = null;
        if (!string.IsNullOrWhiteSpace(opts.DiscordAuthor))
        {
            string q = opts.DiscordAuthor.Trim().TrimStart('@');
            foreach (var (k, a) in authors)
            {
                if (string.Equals(a.Id, q, StringComparison.Ordinal) ||
                    string.Equals(a.Name, q, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.Nick, q, StringComparison.OrdinalIgnoreCase))
                {
                    targetKey = k;
                    break;
                }
            }
        }

        if (targetKey is null &&
            string.Equals(channelType, "DirectTextChat", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(channelName))
        {
            var humans = authors.Where(kv => !kv.Value.IsBot).ToList();
            if (humans.Count == 2)
            {
                bool firstMatchesPartner = MatchesName(humans[0].Value, channelName);
                bool secondMatchesPartner = MatchesName(humans[1].Value, channelName);
                if (firstMatchesPartner && !secondMatchesPartner) targetKey = humans[1].Key;
                else if (secondMatchesPartner && !firstMatchesPartner) targetKey = humans[0].Key;
            }
            else if (humans.Count == 1 && !MatchesName(humans[0].Value, channelName))
            {
                targetKey = humans[0].Key;
            }
        }

        if (targetKey is null)
        {
            var ordered = authors.OrderByDescending(kv => kv.Value.Count).ToList();
            if (ordered.Count == 1 && !ordered[0].Value.IsBot)
            {
                targetKey = ordered[0].Key;
            }
            else if (!Console.IsInputRedirected)
            {
                Console.WriteLine($"Authors in {fileName}:");
                for (int i = 0; i < ordered.Count; i++)
                {
                    var a = ordered[i].Value;
                    Console.WriteLine($"  {i + 1,2}. {a.Name} ({a.Nick}) - {a.Count:N0} msgs");
                }
                Console.Write($"Which author is YOU in {fileName}? (1-{ordered.Count}, or Enter for 1): ");
                string? ans = Console.ReadLine()?.Trim();
                int idx = 1;
                if (!string.IsNullOrEmpty(ans) && !int.TryParse(ans, out idx)) idx = 1;
                idx = Math.Clamp(idx, 1, ordered.Count);
                targetKey = ordered[idx - 1].Key;
            }
            else
            {
                Console.Error.WriteLine($"Skipping {fileName}: pass --author <name|id> for raw multi-author Discord JSON.");
                return;
            }
        }

        int loaded = 0;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement msg in messagesEl.EnumerateArray())
        {
            if (msg.ValueKind != JsonValueKind.Object || !IsDiscordUserMessageType(msg)) continue;
            if (!msg.TryGetProperty("author", out JsonElement aEl) || aEl.ValueKind != JsonValueKind.Object) continue;
            string id = GetStr(aEl, "id") ?? "";
            string name = GetStr(aEl, "name") ?? "";
            string key = !string.IsNullOrEmpty(id) ? "id:" + id : "name:" + name.ToLowerInvariant();
            if (!string.Equals(key, targetKey, StringComparison.Ordinal)) continue;

            string? msgId = GetStr(msg, "id");
            if (!string.IsNullOrEmpty(msgId) && !seenIds.Add(msgId)) continue;

            string? content = GetStr(msg, "content");
            if (string.IsNullOrWhiteSpace(content)) continue;

            bool hasTs = TryReadUnixSeconds(msg, "timestamp", out long tsSec);
            summary.Messages.Add(new InputChatMessage("discord", tsSec, hasTs, content));
            loaded++;
        }

        if (loaded > 0)
            summary.LoadedFiles.Add(fileName);
    }

    private static bool MatchesName((string Id, string Name, string Nick, bool IsBot, int Count) a, string target) =>
        string.Equals(a.Name.Trim(), target.Trim(), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(a.Nick.Trim(), target.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsDiscordUserMessageType(JsonElement msg)
    {
        if (!msg.TryGetProperty("type", out JsonElement t)) return true;
        if (t.ValueKind == JsonValueKind.String)
        {
            string? s = t.GetString();
            return string.Equals(s, "Default", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "Reply", StringComparison.OrdinalIgnoreCase) ||
                   s is "0" or "19";
        }
        return t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int n) && n is 0 or 19;
    }

    private static string? GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? ReadIdAsString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement v)) return null;
        if (v.ValueKind == JsonValueKind.String) return v.GetString();
        if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        return null;
    }

    private static bool TryReadUnixSeconds(JsonElement obj, string prop, out long tsSec)
    {
        tsSec = 0;
        if (!obj.TryGetProperty(prop, out JsonElement val)) return false;

        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d) && double.IsFinite(d) && d > 0)
        {
            tsSec = NormalizeEpochSeconds(d);
            return tsSec > 0;
        }

        if (val.ValueKind == JsonValueKind.String)
        {
            string? raw = val.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw)) return false;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && num > 0)
            {
                tsSec = NormalizeEpochSeconds(num);
                return tsSec > 0;
            }
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto))
            {
                tsSec = dto.ToUnixTimeSeconds();
                return tsSec > 0;
            }
        }
        return false;
    }

    private static long NormalizeEpochSeconds(double raw)
    {
        // Microseconds -> seconds, milliseconds -> seconds, seconds unchanged.
        if (raw > 1e14) return (long)(raw / 1_000_000.0);
        if (raw > 1e11) return (long)(raw / 1_000.0);
        return (long)raw;
    }

    private static string InferSourceFromFileName(string fileName)
    {
        string low = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        if (low.Contains("signal")) return "signal";
        if (low.Contains("discord")) return "discord";
        if (low.Contains("claude")) return "claude";
        if (low.Contains("chatgpt") || low.StartsWith("gpt")) return "gpt";
        return low;
    }

    private static string NormalizeSourceLabel(string raw)
    {
        string low = raw.Trim().ToLowerInvariant();
        if (low.StartsWith("signal")) return "signal";
        if (low.StartsWith("discord")) return "discord";
        if (low.StartsWith("claude")) return "claude";
        if (low is "chatgpt" or "openai" || low.StartsWith("gpt")) return "gpt";
        return low;
    }

    private static bool IsAiSource(string src) =>
        src is "claude" or "gpt" or "chatgpt" or "openai";
}

// ============================================================================
// Unicode Emoji Grapheme Classifier, Canonicalizer, and Chat Tokenizer
// ============================================================================

internal static partial class ChatEmojiTokenizer
{
    // Single-codepoint emojis whose canonical form in phonekeeb's emoji-data.js
    // includes U+FE0F (VS16). Adding U+FE0F when missing merges bare "❤" (U+2764)
    // and "❤️" (U+2764 U+FE0F) or "☺" and "☺️" into one row.
    private static readonly HashSet<int> Vs16CanonicalBases =
    [
        0x00A9, 0x00AE, 0x203C, 0x2049, 0x2122, 0x2139, 0x2328, 0x23CF, 0x23ED, 0x23EE,
        0x23EF, 0x23F1, 0x23F2, 0x23F8, 0x23F9, 0x23FA, 0x25AA, 0x25AB, 0x25B6, 0x25C0,
        0x25FB, 0x25FC, 0x2600, 0x2601, 0x2602, 0x2603, 0x2604, 0x260E, 0x2611, 0x2614,
        0x2618, 0x261D, 0x2620, 0x2622, 0x2623, 0x2626, 0x262A, 0x262E, 0x262F, 0x2638,
        0x2639, 0x263A, 0x2640, 0x2642, 0x265F, 0x2660, 0x2663, 0x2665, 0x2666, 0x2668,
        0x267B, 0x267E, 0x2692, 0x2694, 0x2695, 0x2696, 0x2697, 0x2699, 0x269B, 0x269C,
        0x26A0, 0x26A7, 0x26B0, 0x26B1, 0x26C8, 0x26CF, 0x26D1, 0x26D3, 0x26E9, 0x26F0,
        0x26F1, 0x26F4, 0x26F7, 0x26F8, 0x26F9, 0x2702, 0x2708, 0x2709, 0x270C, 0x270D,
        0x270F, 0x2712, 0x2714, 0x2716, 0x271D, 0x2721, 0x2733, 0x2734, 0x2744, 0x2747,
        0x2763, 0x2764, 0x27A1, 0x2934, 0x2935, 0x2B05, 0x2B06, 0x2B07, 0x3030, 0x303D,
        0x3297, 0x3299, 0x1F170, 0x1F171, 0x1F17E, 0x1F17F, 0x1F202, 0x1F237, 0x1F321,
        0x1F324, 0x1F325, 0x1F326, 0x1F327, 0x1F328, 0x1F329, 0x1F32A, 0x1F32B, 0x1F32C,
        0x1F336, 0x1F37D, 0x1F396, 0x1F397, 0x1F399, 0x1F39A, 0x1F39B, 0x1F39E, 0x1F39F,
        0x1F3CB, 0x1F3CC, 0x1F3CD, 0x1F3CE, 0x1F3D4, 0x1F3D5, 0x1F3D6, 0x1F3D7, 0x1F3D8,
        0x1F3D9, 0x1F3DA, 0x1F3DB, 0x1F3DC, 0x1F3DD, 0x1F3DE, 0x1F3DF, 0x1F3F3, 0x1F3F5,
        0x1F3F7, 0x1F43F, 0x1F441, 0x1F4FD, 0x1F549, 0x1F54A, 0x1F56F, 0x1F570, 0x1F573,
        0x1F574, 0x1F575, 0x1F576, 0x1F577, 0x1F578, 0x1F579, 0x1F587, 0x1F58A, 0x1F58B,
        0x1F58C, 0x1F58D, 0x1F590, 0x1F5A5, 0x1F5A8, 0x1F5B1, 0x1F5B2, 0x1F5BC, 0x1F5C2,
        0x1F5C3, 0x1F5C4, 0x1F5D1, 0x1F5D2, 0x1F5D3, 0x1F5DC, 0x1F5DD, 0x1F5DE, 0x1F5E1,
        0x1F5E3, 0x1F5E8, 0x1F5EF, 0x1F5F3, 0x1F5FA, 0x1F6CB, 0x1F6CD, 0x1F6CE, 0x1F6CF,
        0x1F6E0, 0x1F6E1, 0x1F6E2, 0x1F6E3, 0x1F6E4, 0x1F6E5, 0x1F6E9, 0x1F6F0, 0x1F6F3
    ];

    // Symbols like (c), (R), TM, or arrows are plain typography unless explicitly
    // given emoji presentation via U+FE0F.
    private static readonly HashSet<int> RequiresVs16ForEmoji =
    [
        0x00A9, 0x00AE, 0x2122, 0x2139, 0x2194, 0x2195, 0x2196, 0x2197, 0x2198, 0x2199,
        0x21A9, 0x21AA, 0x25AA, 0x25AB, 0x25B6, 0x25C0, 0x2660, 0x2663, 0x2665, 0x2666,
        0x27A1, 0x2934, 0x2935, 0x2B05, 0x2B06, 0x2B07
    ];

    private static readonly HashSet<string> ValidSingleLetterWords = new(StringComparer.Ordinal)
    {
        "a", "i", "o", "u", "s", "z", "v", "k"
    };

    private static readonly HashSet<string> KnownAsciiEmoticons = new(StringComparer.Ordinal)
    {
        ":)", ":-)", ":D", ":-D", ";)", ";-)", ":(", ":-(", ":/", ":-/",
        ":P", ":-P", ":p", ":-p", ":O", ":-O", ":o", "<3", ":'(", ":*",
        ":-*", "^^", "^_^", ">:)", "-_-", "o_O", "O_o"
    };

    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.CultureInvariant)]
    private static partial Regex FencedCodeRe();

    [GeneratedRegex(@"(?<!`)`[^`\r\n]+`(?!`)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCodeRe();

    [GeneratedRegex(@"\[([^\]\r\n]+)\]\(\s*(?:https?|ftp|mailto):[^\s)]+\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRe();

    [GeneratedRegex(@"\b(?:https?://|ftp://|mailto:|www\.)[^\s<>""`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRe();

    [GeneratedRegex(@"(?<![\w.%+-])[a-zA-Z0-9._%+-]+@[a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)*\.[a-zA-Z]{2,}(?![\w.-])", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRe();

    [GeneratedRegex(@"<a?:([a-zA-Z0-9_]{2,32}):\d+>", RegexOptions.CultureInvariant)]
    private static partial Regex RawDiscordTagRe();

    [GeneratedRegex(@"(?<![\w:/]):([a-zA-Z0-9_]{2,32}):(?![\w/])", RegexOptions.CultureInvariant)]
    private static partial Regex ShortcodeDiscordRe();

    public static string MatchKey(string word)
    {
        bool nonAscii = false;
        for (int i = 0; i < word.Length; i++)
        {
            if (word[i] > 0x7F) { nonAscii = true; break; }
        }

        string s;
        if (nonAscii)
        {
            string nfd = word.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(nfd.Length);
            foreach (char ch in nfd)
            {
                if (ch is >= '\u0300' and <= '\u036F') continue;
                if (ch is '\'' or '\u2019' or '-') continue;
                sb.Append(char.ToLowerInvariant(ch));
            }
            s = sb.ToString();
        }
        else
        {
            var sb = new StringBuilder(word.Length);
            foreach (char ch in word)
            {
                if (ch is '\'' or '-') continue;
                sb.Append(char.ToLowerInvariant(ch));
            }
            s = sb.ToString();
        }
        return s;
    }

    public static bool TryCanonicalizeEmojiCluster(string grapheme, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrEmpty(grapheme)) return false;

        Span<int> runes = stackalloc int[24];
        int count = 0;
        bool hasVs15Text = false;
        bool hasVs16Emoji = false;
        bool hasKeycap = false;
        bool hasZwj = false;
        bool hasSkinTone = false;

        foreach (Rune r in grapheme.EnumerateRunes())
        {
            int cp = r.Value;
            if (cp == 0xFE0E) hasVs15Text = true;
            else if (cp == 0xFE0F) hasVs16Emoji = true;
            else if (cp == 0x20E3) hasKeycap = true;
            else if (cp == 0x200D) hasZwj = true;
            else if (cp is >= 0x1F3FB and <= 0x1F3FF) hasSkinTone = true;

            if (count < runes.Length)
                runes[count++] = cp;
        }

        if (count == 0 || hasVs15Text) return false;

        // Keycap emoji sequences: [0-9#*] + optional FE0F + U+20E3.
        if (hasKeycap)
        {
            int first = runes[0];
            if (first is (>= '0' and <= '9') or '#' or '*')
            {
                canonical = $"{(char)first}\uFE0F\u20E3";
                return true;
            }
            return false;
        }

        // Regional indicator flag pairs (two code points in 1F1E6..1F1FF).
        if (IsRegionalIndicator(runes[0]))
        {
            if (count == 2 && IsRegionalIndicator(runes[1]))
            {
                canonical = grapheme;
                return true;
            }
            return false;
        }

        int baseCp = runes[0];
        if (RequiresVs16ForEmoji.Contains(baseCp) && !hasVs16Emoji && !hasZwj)
        {
            return false;
        }

        if (!IsEmojiBaseCodePoint(baseCp))
        {
            return false;
        }

        // Multi-codepoint ZWJ, skin-tone, or tag flag sequences keep their full normalized form.
        if (hasZwj || hasSkinTone || count > 2 || (count == 2 && runes[1] != 0xFE0F))
        {
            canonical = grapheme.Normalize(NormalizationForm.FormC);
            return true;
        }

        // Single base rune (with or without U+FE0F): canonicalize VS16 presence so
        // bare "❤" and "❤️" merge, and stray "😂️" collapses to "😂".
        string baseStr = new Rune(baseCp).ToString();
        canonical = Vs16CanonicalBases.Contains(baseCp) ? baseStr + "\uFE0F" : baseStr;
        return true;
    }

    private static bool IsRegionalIndicator(int cp) =>
        cp is >= 0x1F1E6 and <= 0x1F1FF;

    private static bool IsEmojiBaseCodePoint(int cp) =>
        (cp >= 0x1F300 && cp <= 0x1FAFF) ||
        (cp >= 0x1F600 && cp <= 0x1F64F) ||
        (cp >= 0x2600 && cp <= 0x27BF) ||
        (cp >= 0x231A && cp <= 0x231B) ||
        cp == 0x2328 || cp == 0x23CF ||
        (cp >= 0x23E9 && cp <= 0x23FA) ||
        cp is 0x00A9 or 0x00AE or 0x203C or 0x2049 or 0x2122 or 0x2139 ||
        (cp >= 0x2194 && cp <= 0x2199) ||
        cp is 0x21A9 or 0x21AA or 0x24C2 ||
        cp is 0x25AA or 0x25AB or 0x25B6 or 0x25C0 ||
        (cp >= 0x25FB && cp <= 0x25FE) ||
        cp is 0x2934 or 0x2935 ||
        (cp >= 0x2B05 && cp <= 0x2B07) ||
        cp is 0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 ||
        cp is 0x3030 or 0x303D or 0x3297 or 0x3299 ||
        cp is 0x1F004 or 0x1F0CF ||
        cp is 0x1F170 or 0x1F171 or 0x1F17E or 0x1F17F or 0x1F18E ||
        (cp >= 0x1F191 && cp <= 0x1F19A) ||
        cp is 0x1F201 or 0x1F202 or 0x1F21A or 0x1F22F ||
        (cp >= 0x1F232 && cp <= 0x1F23A) ||
        cp is 0x1F250 or 0x1F251;

    public static string ScrubNoiseAndCollectExtras(
        string rawText,
        Action<string> onDiscordShortcode,
        Action<string, string?> onAsciiEmoticon)
    {
        if (string.IsNullOrEmpty(rawText)) return "";

        string text = FencedCodeRe().Replace(rawText, " \n ");
        text = InlineCodeRe().Replace(text, " ");
        text = MarkdownLinkRe().Replace(text, m => m.Groups[1].Value);
        text = UrlRe().Replace(text, " ");
        text = EmailRe().Replace(text, " ");

        // Extract explicit Discord <a?:name:id> tags before general punctuation splitting.
        text = RawDiscordTagRe().Replace(text, m =>
        {
            string name = m.Groups[1].Value;
            if (HasAnyLetter(name))
                onDiscordShortcode(":" + name + ":");
            return " ";
        });

        // Extract DiscordChatExporter :shortcode: custom emotes (requiring at least one letter
        // so clock times like 12:30:00 never match).
        text = ShortcodeDiscordRe().Replace(text, m =>
        {
            string name = m.Groups[1].Value;
            if (HasAnyLetter(name))
                onDiscordShortcode(":" + name + ":");
            return " ";
        });

        // Detect whitespace-bounded classic ASCII emoticons such as :), :D, ;), <3
        // along with the word immediately preceding them.
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? prevWord = null;
        foreach (string tok in tokens)
        {
            if (KnownAsciiEmoticons.Contains(tok))
            {
                onAsciiEmoticon(tok, prevWord);
            }
            else
            {
                string? cleanedWord = TryExtractSimpleWord(tok);
                if (cleanedWord is not null)
                    prevWord = cleanedWord;
            }
        }

        return text;
    }

    private static bool HasAnyLetter(string s)
    {
        foreach (char c in s)
        {
            if (char.IsLetter(c)) return true;
        }
        return false;
    }

    private static string? TryExtractSimpleWord(string raw)
    {
        int a = 0;
        while (a < raw.Length && !char.IsLetter(raw[a])) a++;
        int b = raw.Length;
        while (b > a && !char.IsLetter(raw[b - 1])) b--;
        if (b <= a) return null;
        string sub = raw[a..b].ToLowerInvariant();
        if (sub.Length > 24) return null;
        foreach (char c in sub)
        {
            if (!char.IsLetter(c) && c is not ('\'' or '\u2019' or '-'))
                return null;
        }
        if (sub.Length == 1 && !ValidSingleLetterWords.Contains(sub))
            return null;
        return sub;
    }

    // Parse one line/paragraph into an ordered stream of words, Unicode emojis,
    // and punctuation, splitting glued word+emoji boundaries ("haha😂" -> "haha" + "😂")
    // without losing either token.
    public static List<StreamItem> TokenizeParagraph(string line)
    {
        var items = new List<StreamItem>(16);
        if (string.IsNullOrWhiteSpace(line)) return items;

        var wordBuf = new StringBuilder(24);
        bool wordGluedToPrev = false;
        bool prevEndedWithoutSpace = false;

        void FlushWordBuffer()
        {
            if (wordBuf.Length == 0) return;

            // Trim leading/trailing apostrophes or hyphens left on word edges.
            int start = 0;
            while (start < wordBuf.Length && wordBuf[start] is '\'' or '\u2019' or '-') start++;
            int end = wordBuf.Length;
            while (end > start && wordBuf[end - 1] is '\'' or '\u2019' or '-') end--;

            if (end > start)
            {
                string rawWord = wordBuf.ToString(start, end - start);
                EmitWordOrSplitHyphen(rawWord, wordGluedToPrev, items);
                prevEndedWithoutSpace = true;
            }
            wordBuf.Clear();
            wordGluedToPrev = false;
        }

        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(line);
        while (enumerator.MoveNext())
        {
            string grapheme = enumerator.GetTextElement();
            if (string.IsNullOrEmpty(grapheme)) continue;

            // 1. Whitespace separates glued adjacency.
            if (IsAllWhitespace(grapheme))
            {
                FlushWordBuffer();
                prevEndedWithoutSpace = false;
                continue;
            }

            // 2. Unicode emoji grapheme cluster (including ZWJ, skin tones, flags, keycaps, VS16).
            if (TryCanonicalizeEmojiCluster(grapheme, out string canonicalEmoji))
            {
                bool glued = wordBuf.Length > 0 || prevEndedWithoutSpace;
                FlushWordBuffer();
                items.Add(new StreamItem(StreamItemKind.Emoji, canonicalEmoji, canonicalEmoji, glued));
                prevEndedWithoutSpace = true;
                continue;
            }

            // 3. Word characters (Latin/Unicode letters + internal apostrophes/hyphens).
            if (grapheme.Length == 1)
            {
                char ch = grapheme[0];
                if (IsAllowedWordLetter(ch))
                {
                    if (wordBuf.Length == 0)
                        wordGluedToPrev = prevEndedWithoutSpace;
                    wordBuf.Append(ch);
                    continue;
                }

                if (wordBuf.Length > 0 && ch is '\'' or '\u2019' or '-')
                {
                    wordBuf.Append(ch == '\u2019' ? '\'' : ch);
                    continue;
                }
            }
            else
            {
                // Precomposed or decomposed accented letter grapheme cluster.
                string normC = grapheme.Normalize(NormalizationForm.FormC);
                if (AllAllowedLetters(normC))
                {
                    if (wordBuf.Length == 0)
                        wordGluedToPrev = prevEndedWithoutSpace;
                    wordBuf.Append(normC);
                    continue;
                }
            }

            // 4. Non-word character (punctuation, digits, symbols).
            FlushWordBuffer();

            if (IsEndSentencePunct(grapheme))
            {
                if (items.Count == 0 || items[^1].Kind != StreamItemKind.EndPunct)
                    items.Add(new StreamItem(StreamItemKind.EndPunct, grapheme, ".", prevEndedWithoutSpace));
                prevEndedWithoutSpace = false;
            }
            else if (IsClausePunct(grapheme))
            {
                if (items.Count == 0 || items[^1].Kind != StreamItemKind.OtherPunct)
                    items.Add(new StreamItem(StreamItemKind.OtherPunct, grapheme, ",", prevEndedWithoutSpace));
                prevEndedWithoutSpace = false;
            }
            else
            {
                // Digits or technical symbols break immediate word adjacency cleanly.
                if (ContainsDigit(grapheme) && (items.Count == 0 || items[^1].Kind != StreamItemKind.OtherPunct))
                    items.Add(new StreamItem(StreamItemKind.OtherPunct, "#", "#", false));
                prevEndedWithoutSpace = false;
            }
        }

        FlushWordBuffer();
        return items;
    }

    private static void EmitWordOrSplitHyphen(string rawWord, bool gluedToPrev, List<StreamItem> items)
    {
        string lower = rawWord.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        if (lower.Length > 24) return;

        // Keep Czech "-li" clitics ("je-li", "chcete-li") as single words; split other hyphens.
        if (lower.Contains('-') && !(lower.EndsWith("-li", StringComparison.Ordinal) && lower.IndexOf('-') == lower.Length - 3 && lower.Length >= 5))
        {
            string[] parts = lower.Split('-', StringSplitOptions.RemoveEmptyEntries);
            bool first = true;
            foreach (string p in parts)
            {
                EmitSingleCleanWord(p, first && gluedToPrev, items);
                first = false;
            }
            return;
        }

        EmitSingleCleanWord(lower, gluedToPrev, items);
    }

    private static void EmitSingleCleanWord(string lower, bool gluedToPrev, List<StreamItem> items)
    {
        string trimmed = lower.Trim('\'', '-');
        if (trimmed.Length == 0 || trimmed.Length > 24) return;
        if (trimmed.Length == 1 && !ValidSingleLetterWords.Contains(trimmed)) return;

        string key = MatchKey(trimmed);
        if (key.Length == 0) return;

        items.Add(new StreamItem(StreamItemKind.Word, trimmed, key, gluedToPrev));
    }

    private static bool IsAllWhitespace(string s)
    {
        foreach (char c in s)
        {
            if (!char.IsWhiteSpace(c)) return false;
        }
        return true;
    }

    private static bool IsAllowedWordLetter(char c) =>
        char.IsLetter(c) && (c <= '\u024F' || c is >= '\u1E00' and <= '\u1EFF');

    private static bool AllAllowedLetters(string s)
    {
        if (s.Length == 0) return false;
        foreach (char c in s)
        {
            if (!IsAllowedWordLetter(c)) return false;
        }
        return true;
    }

    private static bool IsEndSentencePunct(string g) =>
        g.Length == 1 && g[0] is '.' or '!' or '?' or '\u2026';

    private static bool IsClausePunct(string g) =>
        g.Length == 1 && g[0] is ',' or ';' or ':' or '-' or '\u2013' or '\u2014' or ')' or '(' or '"' or '\u201C' or '\u201D' or '\u201E';

    private static bool ContainsDigit(string g)
    {
        foreach (char c in g)
        {
            if (char.IsDigit(c)) return true;
        }
        return false;
    }
}

// ============================================================================
// Context Aggregation & Statistical Trigger Analyzer
// ============================================================================

internal sealed class ContextGapCounter
{
    public int Hits;
    public int SpaceHits;
    public int GluedHits;
    public int EndPunctHits;
    public int ClausePunctHits;
    public readonly Dictionary<string, int> BySource = new(StringComparer.Ordinal);
    public readonly List<SnippetSample> Samples = [];

    public void Add(GapKind gap, string src, SnippetSample sample)
    {
        Hits++;
        switch (gap)
        {
            case GapKind.Space: SpaceHits++; break;
            case GapKind.Glued: GluedHits++; break;
            case GapKind.EndPunct: EndPunctHits++; break;
            case GapKind.ClausePunct: ClausePunctHits++; break;
        }
        BySource[src] = BySource.GetValueOrDefault(src) + 1;
        SampleKeeper.TryKeepDiverse(Samples, sample, maxSamples: 8);
    }
}

internal sealed record SnippetSample(
    string Src,
    string Date,
    string Left,
    string EmojiBurst,
    string Right);

internal static class SampleKeeper
{
    public static void TryKeepDiverse(List<SnippetSample> list, SnippetSample candidate, int maxSamples)
    {
        // Deduplicate near-identical left+right context strings so examples show variety.
        foreach (var existing in list)
        {
            if (string.Equals(existing.Left, candidate.Left, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Right, candidate.Right, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        if (list.Count < maxSamples)
        {
            list.Add(candidate);
            return;
        }

        // Prefer samples that actually have surrounding words over bare standalone lines
        // once a couple of standalone lines are already stored.
        bool candHasWords = candidate.Left.Length > 0 || candidate.Right.Length > 0;
        if (!candHasWords) return;

        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Left.Length == 0 && list[i].Right.Length == 0 && i > 0)
            {
                list[i] = candidate;
                return;
            }
        }
    }
}

internal sealed class SurfaceSpellings
{
    public int Total;
    public readonly Dictionary<string, int> Forms = new(StringComparer.Ordinal);

    public void Observe(string surface)
    {
        Total++;
        Forms[surface] = Forms.GetValueOrDefault(surface) + 1;
    }

    // Prefer a diacritic spelling ("díky") whenever it represents at least 20%
    // of occurrences for that matchKey so mixed desktop/phone typing reads naturally.
    public string BestDisplayForm()
    {
        string bestAny = "";
        int bestAnyCount = -1;
        string bestAccented = "";
        int bestAccentedCount = -1;
        int totalAccented = 0;

        foreach (var (form, c) in Forms)
        {
            if (c > bestAnyCount)
            {
                bestAny = form;
                bestAnyCount = c;
            }
            if (HasNonAscii(form))
            {
                totalAccented += c;
                if (c > bestAccentedCount)
                {
                    bestAccented = form;
                    bestAccentedCount = c;
                }
            }
        }

        if (bestAccented.Length > 0 && totalAccented * 5 >= Total)
            return bestAccented;

        return bestAny;
    }

    private static bool HasNonAscii(string s)
    {
        foreach (char c in s)
        {
            if (c > 0x7F) return true;
        }
        return false;
    }
}

internal sealed class EmojiAccumulator
{
    public required string Emoji { get; init; }
    public int GlyphCount;
    public int BurstCount;
    public int RepeatedBursts; // bursts of length >= 2 ("😂😂")
    public int MaxRunLength;
    public int MessageCount;
    public readonly HashSet<int> UtcDays = [];
    public long FirstTsSec;
    public long LastTsSec;

    public readonly int[] Placements = new int[6]; // indexed by PlacementKind
    public readonly Dictionary<string, int> BySource = new(StringComparer.Ordinal);
    public readonly Dictionary<string, ContextGapCounter> Prev1 = new(StringComparer.Ordinal);
    public readonly Dictionary<string, ContextGapCounter> Prev2 = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Next1 = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> PairedBeforeThis = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> PairedAfterThis = new(StringComparer.Ordinal);
    public readonly List<SnippetSample> Samples = [];
}

internal sealed class ScopeStats
{
    public required string ScopeId { get; init; } // "all", "signal", "discord", ...
    public required string Label { get; init; }
    public int TotalMessages;
    public int MessagesWithEmoji;
    public int StandaloneEmojiMessages;
    public int TotalWords;
    public int TotalEmojiGlyphs;
    public int TotalEmojiBursts;
    public int RepeatedEmojiBursts;
    public long MinTsSec;
    public long MaxTsSec;

    public readonly int[] Placements = new int[6];
    public readonly Dictionary<string, SurfaceSpellings> WordTotals = new(StringComparer.Ordinal);
    public readonly Dictionary<string, SurfaceSpellings> BigramTotals = new(StringComparer.Ordinal);
    public readonly Dictionary<string, EmojiAccumulator> Emojis = new(StringComparer.Ordinal);
    public readonly Dictionary<(string Left, string Right), int> Combos = [];
    public readonly Dictionary<string, int> MsgStartEmojis = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> DiscordShortcodes = new(StringComparer.Ordinal);
    public readonly Dictionary<string, (int Count, Dictionary<string, int> PrevWords)> AsciiEmoticons = new(StringComparer.Ordinal);

    public EmojiAccumulator GetOrCreateEmoji(string emoji)
    {
        if (!Emojis.TryGetValue(emoji, out var acc))
        {
            acc = new EmojiAccumulator { Emoji = emoji };
            Emojis[emoji] = acc;
        }
        return acc;
    }
}

internal sealed class CorpusReport
{
    public required ScopeStats All { get; init; }
    public required List<ScopeStats> Scopes { get; init; } // All first, then per-source ordered by msg count
    public required int MinTriggerHits { get; init; }
}

internal static class CorpusAnalyzer
{
    public static CorpusReport Analyze(List<InputChatMessage> messages, int minTriggerHits)
    {
        var allScope = new ScopeStats { ScopeId = "all", Label = "All Sources" };
        var bySource = new Dictionary<string, ScopeStats>(StringComparer.Ordinal);

        ScopeStats GetSourceScope(string src)
        {
            if (!bySource.TryGetValue(src, out var s))
            {
                string label = src.Length > 0
                    ? char.ToUpperInvariant(src[0]) + src[1..]
                    : "Other";
                s = new ScopeStats { ScopeId = src, Label = label };
                bySource[src] = s;
            }
            return s;
        }

        var targets = new ScopeStats[2];

        foreach (InputChatMessage msg in messages)
        {
            ScopeStats srcScope = GetSourceScope(msg.Src);
            targets[0] = allScope;
            targets[1] = srcScope;

            string dateLabel = msg.HasTimestamp && msg.TimestampSec > 0
                ? DateTimeOffset.FromUnixTimeSeconds(msg.TimestampSec).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : "";
            int? utcDay = msg.HasTimestamp && msg.TimestampSec > 0
                ? (int)(msg.TimestampSec / 86400L)
                : null;

            string cleaned = ChatEmojiTokenizer.ScrubNoiseAndCollectExtras(
                msg.Text,
                shortcode =>
                {
                    allScope.DiscordShortcodes[shortcode] = allScope.DiscordShortcodes.GetValueOrDefault(shortcode) + 1;
                    srcScope.DiscordShortcodes[shortcode] = srcScope.DiscordShortcodes.GetValueOrDefault(shortcode) + 1;
                },
                (emoticon, prevWord) =>
                {
                    RecordEmoticon(allScope, emoticon, prevWord);
                    RecordEmoticon(srcScope, emoticon, prevWord);
                });

            // Tokenize paragraph by paragraph so newlines break word bigrams just like live typing.
            string[] rawLines = cleaned.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var paragraphs = new List<List<StreamItem>>(rawLines.Length);
            int msgWordCount = 0;
            int msgEmojiGlyphs = 0;
            var distinctEmojisInMsg = new HashSet<string>(StringComparer.Ordinal);

            foreach (string rawLine in rawLines)
            {
                List<StreamItem> pItems = ChatEmojiTokenizer.TokenizeParagraph(rawLine);
                if (pItems.Count == 0) continue;
                paragraphs.Add(pItems);

                foreach (var it in pItems)
                {
                    if (it.Kind == StreamItemKind.Word) msgWordCount++;
                    else if (it.Kind == StreamItemKind.Emoji)
                    {
                        msgEmojiGlyphs++;
                        distinctEmojisInMsg.Add(it.Surface);
                    }
                }
            }

            foreach (ScopeStats scope in targets)
            {
                scope.TotalMessages++;
                scope.TotalWords += msgWordCount;
                if (msg.HasTimestamp && msg.TimestampSec > 0)
                {
                    if (scope.MinTsSec == 0 || msg.TimestampSec < scope.MinTsSec) scope.MinTsSec = msg.TimestampSec;
                    if (msg.TimestampSec > scope.MaxTsSec) scope.MaxTsSec = msg.TimestampSec;
                }
                if (msgEmojiGlyphs > 0)
                {
                    scope.MessagesWithEmoji++;
                    if (msgWordCount == 0) scope.StandaloneEmojiMessages++;
                }
                foreach (string em in distinctEmojisInMsg)
                {
                    scope.GetOrCreateEmoji(em).MessageCount++;
                }
            }

            // Walk each paragraph to accumulate word/phrase denominators and emoji contexts.
            for (int pIdx = 0; pIdx < paragraphs.Count; pIdx++)
            {
                List<StreamItem> items = paragraphs[pIdx];
                bool isFirstParagraph = pIdx == 0;

                // 1. Accumulate word and 2-word phrase denominators across ALL messages (with or without emojis)
                // so P(emoji | context) measures true trigger probability rather than raw co-occurrence alone.
                string? runPrevKey = null;
                string? runPrevSurf = null;
                for (int i = 0; i < items.Count; i++)
                {
                    StreamItem it = items[i];
                    if (it.Kind == StreamItemKind.Word)
                    {
                        foreach (ScopeStats scope in targets)
                        {
                            ObserveSpelling(scope.WordTotals, it.Key, it.Surface);
                            if (runPrevKey is not null && runPrevSurf is not null)
                            {
                                ObserveSpelling(scope.BigramTotals, $"{runPrevKey} {it.Key}", $"{runPrevSurf} {it.Surface}");
                            }
                        }
                        runPrevKey = it.Key;
                        runPrevSurf = it.Surface;
                    }
                    else
                    {
                        // Any punctuation or emoji breaks contiguous 2-word bigram denominators.
                        runPrevKey = null;
                        runPrevSurf = null;
                    }
                }

                // 2. Collapse consecutive identical emojis ("😂😂😂") into one burst of length 3,
                // while keeping distinct adjacent emojis ("🙏❤️") as separate bursts + combo pair.
                int idx = 0;
                string? prevBurstEmojiInCluster = null;
                while (idx < items.Count)
                {
                    if (items[idx].Kind != StreamItemKind.Emoji)
                    {
                        if (items[idx].Kind == StreamItemKind.Word)
                            prevBurstEmojiInCluster = null;
                        idx++;
                        continue;
                    }

                    string emoji = items[idx].Surface;
                    bool gluedStart = items[idx].GluedToPrev;
                    int burstStart = idx;
                    int runLen = 1;
                    idx++;
                    while (idx < items.Count && items[idx].Kind == StreamItemKind.Emoji && items[idx].Surface == emoji)
                    {
                        runLen++;
                        idx++;
                    }
                    int burstEnd = idx; // exclusive

                    // Inspect left context of this emoji burst.
                    AnalyzeLeftContext(
                        items,
                        burstStart,
                        gluedStart,
                        out string? prev1Key,
                        out string? prev2Key,
                        out GapKind gapKind,
                        out bool hadPrecedingEmojiInSameTail);

                    // Inspect right context (any word after this burst in the paragraph).
                    string? nextWordKey = FindNextWordAfter(items, burstEnd, out bool anyWordsAfterInParagraph);
                    bool anyWordsAfterInMessage = anyWordsAfterInParagraph || HasWordsInLaterParagraphs(paragraphs, pIdx + 1);
                    bool anyWordsBeforeInMessage = msgWordCount > 0 && (HasWordsBefore(items, burstStart) || HasWordsInEarlierParagraphs(paragraphs, pIdx));

                    PlacementKind placement = ClassifyPlacement(
                        msgWordCount,
                        anyWordsBeforeInMessage,
                        anyWordsAfterInMessage,
                        gapKind,
                        gluedStart);

                    SnippetSample snippet = BuildSnippet(msg.Src, dateLabel, items, burstStart, burstEnd);

                    foreach (ScopeStats scope in targets)
                    {
                        scope.TotalEmojiGlyphs += runLen;
                        scope.TotalEmojiBursts++;
                        if (runLen >= 2) scope.RepeatedEmojiBursts++;
                        scope.Placements[(int)placement]++;

                        EmojiAccumulator acc = scope.GetOrCreateEmoji(emoji);
                        acc.GlyphCount += runLen;
                        acc.BurstCount++;
                        if (runLen >= 2) acc.RepeatedBursts++;
                        if (runLen > acc.MaxRunLength) acc.MaxRunLength = runLen;
                        if (utcDay is int d) acc.UtcDays.Add(d);
                        if (msg.HasTimestamp && msg.TimestampSec > 0)
                        {
                            if (acc.FirstTsSec == 0 || msg.TimestampSec < acc.FirstTsSec) acc.FirstTsSec = msg.TimestampSec;
                            if (msg.TimestampSec > acc.LastTsSec) acc.LastTsSec = msg.TimestampSec;
                        }
                        acc.Placements[(int)placement]++;
                        acc.BySource[msg.Src] = acc.BySource.GetValueOrDefault(msg.Src) + 1;
                        SampleKeeper.TryKeepDiverse(acc.Samples, snippet, maxSamples: 12);

                        // Record message-start / standalone opener counts.
                        if (isFirstParagraph && burstStart == 0)
                        {
                            scope.MsgStartEmojis[emoji] = scope.MsgStartEmojis.GetValueOrDefault(emoji) + 1;
                        }

                        // Record word/phrase trigger only on the FIRST emoji of an emoji cluster
                        // ("dobrou noc 😴❤️" attributes "dobrou noc -> 😴" and combo "😴 -> ❤️").
                        if (!hadPrecedingEmojiInSameTail && prev1Key is not null)
                        {
                            GetOrCreateGapCounter(acc.Prev1, prev1Key).Add(gapKind, msg.Src, snippet);
                            if (prev2Key is not null)
                            {
                                GetOrCreateGapCounter(acc.Prev2, $"{prev2Key} {prev1Key}").Add(gapKind, msg.Src, snippet);
                            }
                        }

                        if (nextWordKey is not null)
                        {
                            acc.Next1[nextWordKey] = acc.Next1.GetValueOrDefault(nextWordKey) + 1;
                        }

                        if (prevBurstEmojiInCluster is not null && prevBurstEmojiInCluster != emoji)
                        {
                            var pair = (prevBurstEmojiInCluster, emoji);
                            scope.Combos[pair] = scope.Combos.GetValueOrDefault(pair) + 1;
                            acc.PairedBeforeThis[prevBurstEmojiInCluster] = acc.PairedBeforeThis.GetValueOrDefault(prevBurstEmojiInCluster) + 1;
                            EmojiAccumulator prevAcc = scope.GetOrCreateEmoji(prevBurstEmojiInCluster);
                            prevAcc.PairedAfterThis[emoji] = prevAcc.PairedAfterThis.GetValueOrDefault(emoji) + 1;
                        }
                    }

                    prevBurstEmojiInCluster = emoji;
                }
            }
        }

        var orderedScopes = new List<ScopeStats> { allScope };
        foreach (var s in bySource.Values.OrderByDescending(x => x.TotalMessages).ThenBy(x => x.ScopeId, StringComparer.Ordinal))
        {
            orderedScopes.Add(s);
        }

        return new CorpusReport
        {
            All = allScope,
            Scopes = orderedScopes,
            MinTriggerHits = minTriggerHits,
        };
    }

    private static void RecordEmoticon(ScopeStats scope, string emoticon, string? prevWord)
    {
        if (!scope.AsciiEmoticons.TryGetValue(emoticon, out var entry))
        {
            entry = (0, new Dictionary<string, int>(StringComparer.Ordinal));
        }
        if (!string.IsNullOrEmpty(prevWord))
        {
            string key = ChatEmojiTokenizer.MatchKey(prevWord);
            if (key.Length > 0)
                entry.PrevWords[key] = entry.PrevWords.GetValueOrDefault(key) + 1;
        }
        scope.AsciiEmoticons[emoticon] = (entry.Count + 1, entry.PrevWords);
    }

    private static void ObserveSpelling(Dictionary<string, SurfaceSpellings> dict, string key, string surface)
    {
        if (!dict.TryGetValue(key, out var sp))
        {
            sp = new SurfaceSpellings();
            dict[key] = sp;
        }
        sp.Observe(surface);
    }

    private static ContextGapCounter GetOrCreateGapCounter(Dictionary<string, ContextGapCounter> map, string key)
    {
        if (!map.TryGetValue(key, out var c))
        {
            c = new ContextGapCounter();
            map[key] = c;
        }
        return c;
    }

    private static void AnalyzeLeftContext(
        List<StreamItem> items,
        int burstStart,
        bool gluedStart,
        out string? prev1Key,
        out string? prev2Key,
        out GapKind gapKind,
        out bool hadPrecedingEmojiInSameTail)
    {
        prev1Key = null;
        prev2Key = null;
        gapKind = gluedStart ? GapKind.Glued : GapKind.Space;
        hadPrecedingEmojiInSameTail = false;

        int i = burstStart - 1;
        bool sawEndPunct = false;
        bool sawClausePunct = false;

        // Walk across at most one trailing punctuation group before the emoji ("Díky! 🙏").
        while (i >= 0 && items[i].Kind != StreamItemKind.Word)
        {
            if (items[i].Kind == StreamItemKind.Emoji)
            {
                hadPrecedingEmojiInSameTail = true;
                i--;
                continue;
            }
            if (items[i].Kind == StreamItemKind.EndPunct) sawEndPunct = true;
            else if (items[i].Kind == StreamItemKind.OtherPunct)
            {
                if (items[i].Surface == "#") return; // stripped digit/number placeholder breaks word trigger
                sawClausePunct = true;
            }
            i--;
        }

        if (i < 0 || items[i].Kind != StreamItemKind.Word)
            return;

        prev1Key = items[i].Key;
        if (sawEndPunct) gapKind = GapKind.EndPunct;
        else if (sawClausePunct) gapKind = GapKind.ClausePunct;
        else gapKind = gluedStart ? GapKind.Glued : GapKind.Space;

        // Only attach a 2-word phrase ("dobrou noc") when word1 and word2 were directly adjacent words.
        if (i - 1 >= 0 && items[i - 1].Kind == StreamItemKind.Word)
        {
            prev2Key = items[i - 1].Key;
        }
    }

    private static string? FindNextWordAfter(List<StreamItem> items, int burstEnd, out bool anyWordsAfter)
    {
        anyWordsAfter = false;
        string? immediateNext = null;
        bool blockedImmediate = false;

        for (int i = burstEnd; i < items.Count; i++)
        {
            var it = items[i];
            if (it.Kind == StreamItemKind.Word)
            {
                anyWordsAfter = true;
                if (!blockedImmediate && immediateNext is null)
                    immediateNext = it.Key;
                break;
            }
            if (it.Kind == StreamItemKind.EndPunct || (it.Kind == StreamItemKind.OtherPunct && it.Surface == "#"))
            {
                blockedImmediate = true;
            }
        }
        return immediateNext;
    }

    private static bool HasWordsBefore(List<StreamItem> items, int endExclusive)
    {
        for (int i = 0; i < endExclusive; i++)
        {
            if (items[i].Kind == StreamItemKind.Word) return true;
        }
        return false;
    }

    private static bool HasWordsInEarlierParagraphs(List<List<StreamItem>> paragraphs, int pIdx)
    {
        for (int p = 0; p < pIdx; p++)
        {
            foreach (var it in paragraphs[p])
            {
                if (it.Kind == StreamItemKind.Word) return true;
            }
        }
        return false;
    }

    private static bool HasWordsInLaterParagraphs(List<List<StreamItem>> paragraphs, int startParagraph)
    {
        for (int p = startParagraph; p < paragraphs.Count; p++)
        {
            foreach (var it in paragraphs[p])
            {
                if (it.Kind == StreamItemKind.Word) return true;
            }
        }
        return false;
    }

    private static PlacementKind ClassifyPlacement(
        int msgWordCount,
        bool anyWordsBefore,
        bool anyWordsAfter,
        GapKind gapKind,
        bool gluedStart)
    {
        if (msgWordCount == 0) return PlacementKind.Standalone;
        if (!anyWordsBefore && anyWordsAfter) return PlacementKind.Opener;
        if (gapKind == GapKind.EndPunct) return PlacementKind.AfterPunct;
        if (anyWordsBefore && anyWordsAfter) return PlacementKind.MidSentence;
        return gluedStart ? PlacementKind.EndGlued : PlacementKind.EndSpace;
    }

    private static SnippetSample BuildSnippet(
        string src,
        string date,
        List<StreamItem> items,
        int burstStart,
        int burstEnd)
    {
        // Keep up to 6 items to the left and 5 items to the right for compact, readable context.
        int leftStart = Math.Max(0, burstStart - 6);
        int rightEnd = Math.Min(items.Count, burstEnd + 5);

        string left = RenderSpan(items, leftStart, burstStart);
        if (leftStart > 0 && left.Length > 0) left = "... " + left;

        var burstSb = new StringBuilder();
        for (int i = burstStart; i < burstEnd; i++) burstSb.Append(items[i].Surface);

        string right = RenderSpan(items, burstEnd, rightEnd);
        if (rightEnd < items.Count && right.Length > 0) right += " ...";

        return new SnippetSample(src, date, left, burstSb.ToString(), right);
    }

    private static string RenderSpan(List<StreamItem> items, int from, int to)
    {
        if (from >= to) return "";
        var sb = new StringBuilder();
        for (int i = from; i < to; i++)
        {
            var it = items[i];
            if (it.Surface == "#") continue;
            bool attachLeft = it.GluedToPrev || it.Kind is StreamItemKind.EndPunct or StreamItemKind.OtherPunct;
            if (sb.Length > 0 && !attachLeft)
                sb.Append(' ');
            sb.Append(it.Surface);
        }
        return sb.ToString();
    }
}

// ============================================================================
// Predictive Trigger Extractor (1-Word, 2-Word Phrases, and Message Start)
// ============================================================================

internal sealed record TriggerRuleRow(
    string Kind,            // "1w" | "2w" | "start"
    string ContextKey,
    string ContextDisplay,
    string Emoji,
    int Hits,
    int ContextTotal,
    double TriggerProb,     // Hits / ContextTotal
    double Score,           // Hits * Math.Sqrt(TriggerProb) balances volume and precision
    int SpaceHits,
    int GluedHits,
    int EndPunctHits,
    int ClausePunctHits,
    Dictionary<string, int> BySource,
    List<SnippetSample> Samples);

internal static class TriggerExtractor
{
    public static List<TriggerRuleRow> BuildRules(ScopeStats scope, int minHits)
    {
        var rows = new List<TriggerRuleRow>();

        // 1. Standalone / message-opener (<start> -> emoji)
        if (scope.TotalMessages > 0)
        {
            foreach (var (emoji, hits) in scope.MsgStartEmojis)
            {
                if (hits < minHits) continue;
                double prob = (double)hits / scope.TotalMessages;
                EmojiAccumulator? acc = scope.Emojis.GetValueOrDefault(emoji);
                rows.Add(new TriggerRuleRow(
                    Kind: "start",
                    ContextKey: "<start>",
                    ContextDisplay: "<start of msg>",
                    Emoji: emoji,
                    Hits: hits,
                    ContextTotal: scope.TotalMessages,
                    TriggerProb: prob,
                    Score: hits * Math.Sqrt(prob),
                    SpaceHits: hits,
                    GluedHits: 0,
                    EndPunctHits: 0,
                    ClausePunctHits: 0,
                    BySource: acc is not null ? new Dictionary<string, int>(acc.BySource, StringComparer.Ordinal) : [],
                    Samples: acc is not null
                        ? acc.Samples.Where(s => s.Left.Length == 0).Take(5).ToList()
                        : []));
            }
        }

        // 2. 1-word and 2-word triggers across all emojis
        foreach (EmojiAccumulator acc in scope.Emojis.Values)
        {
            foreach (var (wKey, gap) in acc.Prev1)
            {
                if (gap.Hits < minHits) continue;
                int denom = scope.WordTotals.TryGetValue(wKey, out var sp) ? Math.Max(sp.Total, gap.Hits) : gap.Hits;
                string display = sp is not null ? sp.BestDisplayForm() : wKey;
                double prob = (double)gap.Hits / denom;
                rows.Add(new TriggerRuleRow(
                    Kind: "1w",
                    ContextKey: wKey,
                    ContextDisplay: display,
                    Emoji: acc.Emoji,
                    Hits: gap.Hits,
                    ContextTotal: denom,
                    TriggerProb: prob,
                    Score: gap.Hits * Math.Sqrt(prob),
                    SpaceHits: gap.SpaceHits,
                    GluedHits: gap.GluedHits,
                    EndPunctHits: gap.EndPunctHits,
                    ClausePunctHits: gap.ClausePunctHits,
                    BySource: gap.BySource,
                    Samples: gap.Samples));
            }

            foreach (var (biKey, gap) in acc.Prev2)
            {
                if (gap.Hits < minHits) continue;
                int denom = scope.BigramTotals.TryGetValue(biKey, out var sp) ? Math.Max(sp.Total, gap.Hits) : gap.Hits;
                string display = sp is not null ? sp.BestDisplayForm() : ResolveBigramDisplay(scope, biKey);
                double prob = (double)gap.Hits / denom;
                rows.Add(new TriggerRuleRow(
                    Kind: "2w",
                    ContextKey: biKey,
                    ContextDisplay: display,
                    Emoji: acc.Emoji,
                    Hits: gap.Hits,
                    ContextTotal: denom,
                    TriggerProb: prob,
                    Score: gap.Hits * Math.Sqrt(prob) * 1.15, // slight specificity bonus for 2-word phrases
                    SpaceHits: gap.SpaceHits,
                    GluedHits: gap.GluedHits,
                    EndPunctHits: gap.EndPunctHits,
                    ClausePunctHits: gap.ClausePunctHits,
                    BySource: gap.BySource,
                    Samples: gap.Samples));
            }
        }

        rows.Sort(static (a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            if (c != 0) return c;
            c = b.Hits.CompareTo(a.Hits);
            return c != 0 ? c : string.CompareOrdinal(a.ContextKey, b.ContextKey);
        });

        return rows;
    }

    public static string ResolveWordDisplay(ScopeStats scope, string key) =>
        scope.WordTotals.TryGetValue(key, out var sp) ? sp.BestDisplayForm() : key;

    public static string ResolveBigramDisplay(ScopeStats scope, string biKey)
    {
        if (scope.BigramTotals.TryGetValue(biKey, out var sp))
            return sp.BestDisplayForm();
        int cut = biKey.IndexOf(' ');
        if (cut <= 0) return ResolveWordDisplay(scope, biKey);
        return $"{ResolveWordDisplay(scope, biKey[..cut])} {ResolveWordDisplay(scope, biKey[(cut + 1)..])}";
    }
}

// ============================================================================
// Terminal Summary Reporter & Snippet-Free JSON/Markdown Exporter
// ============================================================================

internal static class ConsoleReporter
{
    private static readonly string[] PlacementLabels =
    [
        "Standalone (emoji-only msg)",
        "End of msg (word + space)  ",
        "End of msg (glued word😂)  ",
        "After sentence punct (.!?) ",
        "Mid-sentence (between words)",
        "Message opener (before text)"
    ];

    public static void Print(
        CorpusReport report,
        LoadSummary load,
        CliOptions opts,
        string htmlPath,
        double elapsedSec)
    {
        ScopeStats all = report.All;
        double emojiMsgPct = all.TotalMessages > 0 ? 100.0 * all.MessagesWithEmoji / all.TotalMessages : 0.0;
        double repeatPct = all.TotalEmojiBursts > 0 ? 100.0 * all.RepeatedEmojiBursts / all.TotalEmojiBursts : 0.0;

        Console.WriteLine("=== Personal Emoji & Context Report ===");
        Console.WriteLine($"Files loaded        : {load.LoadedFiles.Count} ({string.Join(", ", load.LoadedFiles)})");
        Console.WriteLine($"Messages analyzed   : {all.TotalMessages:N0} ({ FormatSourceBreakdown(report.Scopes) })");
        if (all.MinTsSec > 0 && all.MaxTsSec > 0)
        {
            string d0 = DateTimeOffset.FromUnixTimeSeconds(all.MinTsSec).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string d1 = DateTimeOffset.FromUnixTimeSeconds(all.MaxTsSec).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Console.WriteLine($"Date range          : {d0} .. {d1}");
        }
        Console.WriteLine($"Messages w/ emojis  : {all.MessagesWithEmoji:N0} ({emojiMsgPct:F1}% of messages, {all.StandaloneEmojiMessages:N0} standalone emoji-only)");
        Console.WriteLine($"Unicode emojis      : {all.TotalEmojiGlyphs:N0} total glyphs | {all.TotalEmojiBursts:N0} bursts ({repeatPct:F1}% repeated like 😂😂) | {all.Emojis.Count:N0} distinct");

        if (all.DiscordShortcodes.Count > 0)
        {
            int scTotal = all.DiscordShortcodes.Values.Sum();
            if (opts.QuietSummary)
            {
                Console.WriteLine($"Discord :shortcodes:: {scTotal:N0} total across {all.DiscordShortcodes.Count:N0} custom emotes");
            }
            else
            {
                var topSc = all.DiscordShortcodes.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key} ({kv.Value})");
                Console.WriteLine($"Discord :shortcodes:: {scTotal:N0} total across {all.DiscordShortcodes.Count:N0} custom emotes ({string.Join(", ", topSc)})");
            }
        }
        if (all.AsciiEmoticons.Count > 0)
        {
            int emTotal = all.AsciiEmoticons.Values.Sum(v => v.Count);
            if (opts.QuietSummary)
            {
                Console.WriteLine($"ASCII emoticons     : {emTotal:N0} total across {all.AsciiEmoticons.Count:N0} forms");
            }
            else
            {
                var topEm = all.AsciiEmoticons.OrderByDescending(kv => kv.Value.Count).Take(6).Select(kv => $"{kv.Key} ({kv.Value.Count})");
                Console.WriteLine($"ASCII emoticons     : {emTotal:N0} total ({string.Join(", ", topEm)})");
            }
        }

        if (all.TotalEmojiBursts == 0)
        {
            Console.WriteLine();
            Console.WriteLine("No Unicode emojis were found in the loaded messages.");
            Console.WriteLine($"HTML report written : {htmlPath}");
            return;
        }

        Console.WriteLine();
        Console.WriteLine("--- Where Your Emojis Appear (by burst) ---");
        for (int p = 0; p < PlacementLabels.Length; p++)
        {
            int c = all.Placements[p];
            double pct = 100.0 * c / all.TotalEmojiBursts;
            Console.WriteLine($"  {PlacementLabels[p]} : {c,7:N0} ({pct,5:F1}%)");
        }

        if (opts.QuietSummary)
        {
            Console.WriteLine($"Interactive HTML explorer ({elapsedSec:F2}s): {htmlPath}");
            return;
        }

        Console.WriteLine();
        var topEmojis = all.Emojis.Values
            .OrderByDescending(e => e.BurstCount)
            .ThenByDescending(e => e.GlyphCount)
            .Take(opts.TopEmojisConsole)
            .ToList();

        Console.WriteLine($"--- Top {topEmojis.Count} Emojis & Their Strongest Preceding Contexts ---");
        Console.WriteLine("   # | Emoji | Bursts | Glyphs | Sources             | Top Preceding Words / Phrases (count, P(emoji|ctx))");
        Console.WriteLine("-----+-------+--------+--------+---------------------+------------------------------------------------------------");
        for (int i = 0; i < topEmojis.Count; i++)
        {
            EmojiAccumulator e = topEmojis[i];
            string srcSummary = FormatCountsCompact(e.BySource);
            string ctxSummary = FormatTopContextsForEmoji(all, e, maxItems: 4);
            Console.WriteLine($" {i + 1,3} | {e.Emoji,-4}  | {e.BurstCount,6:N0} | {e.GlyphCount,6:N0} | {srcSummary,-19} | {ctxSummary}");
            if (opts.ShowSnippetsInConsole && e.Samples.Count > 0)
            {
                foreach (var s in e.Samples.Take(2))
                {
                    Console.WriteLine($"       e.g. [{s.Src}] {s.Left} [{s.EmojiBurst}] {s.Right}".TrimEnd());
                }
            }
        }

        var rules = TriggerExtractor.BuildRules(all, opts.MinTriggerHits)
            .Where(r => r.Kind != "start")
            .Take(opts.TopTriggersConsole)
            .ToList();

        if (rules.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"--- Top {rules.Count} Predictive Word/Phrase -> Emoji Triggers (min hits >= {opts.MinTriggerHits}) ---");
            Console.WriteLine("   # | Type | Context                  | Emoji |  Hits / Total | P(emoji|ctx) | Gap (space / glued / .!?)");
            Console.WriteLine("-----+------+--------------------------+-------+---------------+--------------+--------------------------");
            for (int i = 0; i < rules.Count; i++)
            {
                var r = rules[i];
                string kindTag = r.Kind == "2w" ? "2-wd" : "1-wd";
                string ctxCol = r.ContextDisplay.Length <= 24 ? r.ContextDisplay : r.ContextDisplay[..23] + "…";
                string gapStr = $"{r.SpaceHits} sp / {r.GluedHits} gl / {r.EndPunctHits} .!?";
                Console.WriteLine(
                    $" {i + 1,3} | {kindTag,4} | {ctxCol,-24} | {r.Emoji,-4}  | {r.Hits,5:N0} / {r.ContextTotal,-5:N0} | {100.0 * r.TriggerProb,11:F1}% | {gapStr}");
            }
        }

        if (all.Combos.Count > 0)
        {
            var topCombos = all.Combos.OrderByDescending(kv => kv.Value).Take(10).ToList();
            Console.WriteLine();
            Console.WriteLine("--- Top Multi-Emoji Combos ---");
            Console.WriteLine("  " + string.Join("  |  ", topCombos.Select(kv => $"{kv.Key.Left}{kv.Key.Right} ({kv.Value:N0}x)")));
        }

        Console.WriteLine();
        Console.WriteLine($"Interactive HTML explorer ({elapsedSec:F2}s): {htmlPath}");
    }

    private static string FormatSourceBreakdown(List<ScopeStats> scopes)
    {
        var parts = scopes.Skip(1).Select(s => $"{s.ScopeId}: {s.TotalMessages:N0}");
        return string.Join(", ", parts);
    }

    private static string FormatCountsCompact(Dictionary<string, int> bySource)
    {
        var parts = bySource
            .OrderByDescending(kv => kv.Value)
            .Take(2)
            .Select(kv => $"{ ShortSrc(kv.Key) }:{kv.Value}");
        return string.Join(" ", parts);
    }

    private static string ShortSrc(string src) => src switch
    {
        "signal" => "sig",
        "discord" => "dsc",
        _ => src.Length <= 4 ? src : src[..4]
    };

    private static string FormatTopContextsForEmoji(ScopeStats scope, EmojiAccumulator e, int maxItems)
    {
        var candidates = new List<(string Label, int Hits, double Score)>();

        foreach (var (wKey, gap) in e.Prev1)
        {
            if (gap.Hits < 2) continue;
            int denom = scope.WordTotals.TryGetValue(wKey, out var sp) ? Math.Max(sp.Total, gap.Hits) : gap.Hits;
            double prob = (double)gap.Hits / denom;
            string disp = sp is not null ? sp.BestDisplayForm() : wKey;
            candidates.Add(($"{disp} ({gap.Hits}x, {100.0 * prob:F0}%)", gap.Hits, gap.Hits * Math.Sqrt(prob)));
        }

        foreach (var (biKey, gap) in e.Prev2)
        {
            if (gap.Hits < 2) continue;
            int denom = scope.BigramTotals.TryGetValue(biKey, out var sp) ? Math.Max(sp.Total, gap.Hits) : gap.Hits;
            double prob = (double)gap.Hits / denom;
            string disp = sp is not null ? sp.BestDisplayForm() : TriggerExtractor.ResolveBigramDisplay(scope, biKey);
            candidates.Add(($"\"{disp}\" ({gap.Hits}x, {100.0 * prob:F0}%)", gap.Hits, gap.Hits * Math.Sqrt(prob) * 1.15));
        }

        foreach (var (pe, pc) in e.PairedBeforeThis)
        {
            if (pc < 2) continue;
            candidates.Add(($"after {pe} ({pc}x)", pc, pc * 0.85));
        }

        if (candidates.Count == 0)
        {
            int standalone = e.Placements[(int)PlacementKind.Standalone];
            if (standalone > 0)
                return $"<standalone> ({standalone}x)";
            return "(varied / <2x each)";
        }

        return string.Join(", ", candidates
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Hits)
            .Take(maxItems)
            .Select(c => c.Label));
    }
}

internal static class SummaryExporter
{
    public static byte[] BuildSafeJson(CorpusReport report, LoadSummary load)
    {
        var buffer = new ArrayBufferWriter<byte>(16384);
        using var w = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        ScopeStats all = report.All;
        w.WriteStartObject();
        w.WriteNumber("totalMessages", all.TotalMessages);
        w.WriteNumber("messagesWithEmoji", all.MessagesWithEmoji);
        w.WriteNumber("standaloneEmojiMessages", all.StandaloneEmojiMessages);
        w.WriteNumber("totalEmojiGlyphs", all.TotalEmojiGlyphs);
        w.WriteNumber("totalEmojiBursts", all.TotalEmojiBursts);
        w.WriteNumber("distinctEmojis", all.Emojis.Count);

        w.WritePropertyName("placements");
        w.WriteStartObject();
        w.WriteNumber("standalone", all.Placements[(int)PlacementKind.Standalone]);
        w.WriteNumber("endSpace", all.Placements[(int)PlacementKind.EndSpace]);
        w.WriteNumber("endGlued", all.Placements[(int)PlacementKind.EndGlued]);
        w.WriteNumber("afterPunct", all.Placements[(int)PlacementKind.AfterPunct]);
        w.WriteNumber("midSentence", all.Placements[(int)PlacementKind.MidSentence]);
        w.WriteNumber("opener", all.Placements[(int)PlacementKind.Opener]);
        w.WriteEndObject();

        w.WritePropertyName("topEmojis");
        w.WriteStartArray();
        foreach (var e in all.Emojis.Values.OrderByDescending(x => x.BurstCount).Take(50))
        {
            w.WriteStartObject();
            w.WriteString("emoji", e.Emoji);
            w.WriteNumber("bursts", e.BurstCount);
            w.WriteNumber("glyphs", e.GlyphCount);
            w.WriteNumber("messages", e.MessageCount);
            w.WriteNumber("days", e.UtcDays.Count);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("topTriggers");
        w.WriteStartArray();
        foreach (var r in TriggerExtractor.BuildRules(all, report.MinTriggerHits).Take(100))
        {
            w.WriteStartObject();
            w.WriteString("kind", r.Kind);
            w.WriteString("context", r.ContextDisplay);
            w.WriteString("emoji", r.Emoji);
            w.WriteNumber("hits", r.Hits);
            w.WriteNumber("contextTotal", r.ContextTotal);
            w.WriteNumber("triggerProb", Math.Round(r.TriggerProb, 4));
            w.WriteNumber("spaceHits", r.SpaceHits);
            w.WriteNumber("gluedHits", r.GluedHits);
            w.WriteNumber("endPunctHits", r.EndPunctHits);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteEndObject();
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }
}

// ============================================================================
// Self-Contained Interactive Single-File HTML Report Builder
// ============================================================================

internal static class HtmlReportBuilder
{
    public static string Build(CorpusReport report, LoadSummary load, double elapsedSec)
    {
        string payloadJson = SerializePayloadJson(report, load, elapsedSec);
        // Guard against accidental </script> termination inside message snippets.
        payloadJson = payloadJson.Replace("</", "<\\/");

        return $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>Personal Emoji &amp; Context Inspector</title>
  <style>
    :root {
      color-scheme: dark;
      --bg: #0d1117;
      --panel: #161b22;
      --panel-2: #1c222b;
      --panel-3: #222a35;
      --border: #2d3440;
      --fg: #e6edf3;
      --muted: #8b949e;
      --accent: #58a6ff;
      --accent-bg: rgba(56, 139, 253, 0.16);
      --green: #3fb950;
      --green-bg: rgba(46, 160, 67, 0.16);
      --amber: #e3b341;
      --amber-bg: rgba(210, 153, 34, 0.16);
      --purple: #d2a8ff;
      --purple-bg: rgba(163, 113, 247, 0.16);
      --pink: #ff9bce;
      --row-hover: #1f2631;
      --row-active: #243246;
      --mono: ui-monospace, SFMono-Regular, Menlo, Consolas, "Liberation Mono", monospace;
      --sans: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Helvetica, Arial, sans-serif;
    }
    * { box-sizing: border-box; }
    html, body {
      margin: 0;
      padding: 0;
      background: var(--bg);
      color: var(--fg);
      font: 13px/1.4 var(--sans);
      height: 100%;
    }
    body {
      display: flex;
      flex-direction: column;
      min-height: 100vh;
    }
    .topbar {
      position: sticky;
      top: 0;
      z-index: 30;
      background: var(--panel);
      border-bottom: 1px solid var(--border);
      padding: 8px 14px;
      display: flex;
      flex-wrap: wrap;
      gap: 10px;
      align-items: center;
    }
    .brand {
      font-weight: 700;
      font-size: 14px;
      margin-right: 4px;
    }
    .pill-group {
      display: inline-flex;
      background: var(--bg);
      border: 1px solid var(--border);
      border-radius: 6px;
      overflow: hidden;
    }
    .pill-btn {
      background: transparent;
      color: var(--muted);
      border: 0;
      border-right: 1px solid var(--border);
      padding: 5px 10px;
      font: 600 12px/1.2 var(--sans);
      cursor: pointer;
    }
    .pill-btn:last-child { border-right: 0; }
    .pill-btn:hover { color: var(--fg); background: var(--panel-2); }
    .pill-btn.active {
      background: var(--accent-bg);
      color: var(--accent);
    }
    .btn {
      background: var(--panel-2);
      color: var(--fg);
      border: 1px solid var(--border);
      border-radius: 6px;
      padding: 5px 10px;
      font: 600 12px/1.2 var(--sans);
      cursor: pointer;
    }
    .btn:hover { border-color: var(--accent); }
    .spacer { flex: 1; }
    .search-input {
      background: var(--bg);
      color: var(--fg);
      border: 1px solid var(--border);
      border-radius: 6px;
      padding: 5px 10px;
      font: 12.5px/1.2 var(--sans);
      min-width: 210px;
    }
    .search-input:focus {
      outline: none;
      border-color: var(--accent);
    }
    .summary-strip {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(175px, 1fr));
      gap: 10px;
      padding: 12px 14px 8px;
    }
    .kpi-card {
      background: var(--panel);
      border: 1px solid var(--border);
      border-radius: 8px;
      padding: 9px 12px;
    }
    .kpi-label {
      color: var(--muted);
      font-size: 11.5px;
      text-transform: uppercase;
      letter-spacing: 0.03em;
    }
    .kpi-val {
      font-size: 19px;
      font-weight: 700;
      margin-top: 2px;
      font-variant-numeric: tabular-nums;
    }
    .kpi-sub {
      color: var(--muted);
      font-size: 11.5px;
      margin-top: 2px;
    }
    .placement-bar-wrap {
      padding: 0 14px 10px;
    }
    .placement-card {
      background: var(--panel);
      border: 1px solid var(--border);
      border-radius: 8px;
      padding: 10px 12px;
    }
    .stacked-bar {
      display: flex;
      height: 10px;
      border-radius: 5px;
      overflow: hidden;
      background: var(--bg);
      margin: 7px 0 8px;
    }
    .stacked-seg { height: 100%; }
    .legend-row {
      display: flex;
      flex-wrap: wrap;
      gap: 12px;
      font-size: 12px;
      color: var(--muted);
    }
    .legend-dot {
      display: inline-block;
      width: 9px;
      height: 9px;
      border-radius: 2px;
      margin-right: 5px;
      vertical-align: middle;
    }
    .workspace {
      flex: 1;
      padding: 0 14px 16px;
      display: flex;
      flex-direction: column;
    }
    .split-pane {
      display: grid;
      grid-template-columns: minmax(370px, 46%) 1fr;
      gap: 12px;
      align-items: start;
    }
    @media (max-width: 960px) {
      .split-pane { grid-template-columns: 1fr; }
    }
    .card {
      background: var(--panel);
      border: 1px solid var(--border);
      border-radius: 8px;
      overflow: hidden;
    }
    .card-header {
      padding: 9px 12px;
      background: var(--panel-2);
      border-bottom: 1px solid var(--border);
      display: flex;
      flex-wrap: wrap;
      gap: 8px;
      align-items: center;
      justify-content: space-between;
      font-weight: 600;
    }
    .scroll-table {
      max-height: calc(100vh - 260px);
      overflow-y: auto;
    }
    table {
      width: 100%;
      border-collapse: collapse;
      font-variant-numeric: tabular-nums;
    }
    th {
      position: sticky;
      top: 0;
      z-index: 5;
      background: var(--panel-2);
      color: var(--muted);
      text-align: left;
      font-weight: 600;
      font-size: 11.5px;
      padding: 6px 9px;
      border-bottom: 1px solid var(--border);
      white-space: nowrap;
    }
    th.num, td.num { text-align: right; }
    td {
      padding: 6px 9px;
      border-bottom: 1px solid rgba(45, 52, 64, 0.55);
      vertical-align: middle;
    }
    tr.clickable { cursor: pointer; }
    tr.clickable:hover { background: var(--row-hover); }
    tr.clickable.selected { background: var(--row-active); }
    .emoji-glyph {
      font-size: 20px;
      line-height: 1.1;
    }
    .emoji-hero {
      font-size: 38px;
      line-height: 1;
    }
    .tag {
      display: inline-block;
      padding: 1px 6px;
      border-radius: 4px;
      font-size: 11px;
      font-weight: 600;
      background: var(--panel-3);
      color: var(--muted);
      margin-right: 4px;
    }
    .tag-sig { background: var(--accent-bg); color: var(--accent); }
    .tag-dsc { background: var(--purple-bg); color: var(--purple); }
    .tag-prob { background: var(--green-bg); color: var(--green); }
    .tag-glued { background: var(--amber-bg); color: var(--amber); }
    .detail-body {
      padding: 12px;
      max-height: calc(100vh - 260px);
      overflow-y: auto;
    }
    .detail-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(250px, 1fr));
      gap: 12px;
      margin-top: 12px;
    }
    .subcard {
      background: var(--bg);
      border: 1px solid var(--border);
      border-radius: 6px;
      padding: 9px 10px;
    }
    .subcard h4 {
      margin: 0 0 7px;
      font-size: 12px;
      color: var(--muted);
      text-transform: uppercase;
      letter-spacing: 0.03em;
    }
    .ctx-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      padding: 3px 0;
      border-bottom: 1px solid rgba(45, 52, 64, 0.4);
      font-size: 12.5px;
    }
    .ctx-row:last-child { border-bottom: 0; }
    .ctx-word {
      font-family: var(--mono);
      color: var(--fg);
      font-weight: 600;
    }
    .snippet-list {
      display: flex;
      flex-direction: column;
      gap: 6px;
      margin-top: 6px;
    }
    .snippet {
      background: var(--panel-2);
      border: 1px solid var(--border);
      border-radius: 6px;
      padding: 6px 9px;
      font-size: 12.5px;
    }
    .snippet-meta {
      color: var(--muted);
      font-size: 11px;
      margin-right: 6px;
      font-family: var(--mono);
    }
    .snippet-em {
      background: rgba(88, 166, 255, 0.18);
      border-radius: 4px;
      padding: 0 4px;
      font-size: 15px;
    }
    .prob-bar-wrap {
      display: inline-flex;
      align-items: center;
      gap: 6px;
    }
    .prob-bar {
      width: 56px;
      height: 6px;
      background: var(--bg);
      border-radius: 3px;
      overflow: hidden;
      display: inline-block;
    }
    .prob-fill {
      height: 100%;
      background: var(--green);
    }
    .hidden { display: none !important; }
    .muted { color: var(--muted); }
    .mono { font-family: var(--mono); }
    .extras-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(300px, 1fr));
      gap: 12px;
    }
    .toast {
      position: fixed;
      bottom: 16px;
      right: 16px;
      background: #238636;
      color: #fff;
      padding: 8px 14px;
      border-radius: 6px;
      font-weight: 600;
      z-index: 100;
      box-shadow: 0 4px 16px rgba(0, 0, 0, 0.45);
    }
  </style>
</head>
<body>
  <div class="topbar">
    <span class="brand">Emoji &amp; Context Inspector</span>
    <div class="pill-group" id="scopeTabs"></div>
    <div class="pill-group" id="viewTabs">
      <button class="pill-btn active" data-view="emojis">By Emoji</button>
      <button class="pill-btn" data-view="triggers">Context -&gt; Emoji Triggers</button>
      <button class="pill-btn" data-view="combos">Combos &amp; Emoticons</button>
    </div>
    <input type="search" id="searchInput" class="search-input" placeholder="Filter emoji or trigger word (/ to focus)...">
    <div class="spacer"></div>
    <button class="btn" id="copySafeMdBtn" title="Copy aggregate counts and trigger probabilities without raw chat snippets">Copy Summary Markdown (No Snippets)</button>
  </div>

  <div class="summary-strip" id="kpiStrip"></div>
  <div class="placement-bar-wrap" id="placementStrip"></div>

  <div class="workspace">
    <div id="viewEmojis" class="split-pane">
      <div class="card">
        <div class="card-header">
          <span id="emojiListTitle">Emojis</span>
          <span class="muted" style="font-weight:400;font-size:12px;">Click row to inspect contexts</span>
        </div>
        <div class="scroll-table">
          <table>
            <thead>
              <tr>
                <th>#</th>
                <th>Emoji</th>
                <th class="num">Bursts</th>
                <th class="num">Glyphs</th>
                <th>Sources</th>
                <th>Top Preceding Contexts</th>
              </tr>
            </thead>
            <tbody id="emojiTableBody"></tbody>
          </table>
        </div>
      </div>
      <div class="card">
        <div class="card-header">
          <span id="detailHeaderTitle">Emoji Context Detail</span>
          <span id="detailHeaderMeta" class="muted" style="font-weight:400;font-size:12px;"></span>
        </div>
        <div class="detail-body" id="emojiDetailBody"></div>
      </div>
    </div>

    <div id="viewTriggers" class="card hidden">
      <div class="card-header">
        <div style="display:flex;gap:10px;align-items:center;flex-wrap:wrap;">
          <span>Predictive Context -&gt; Emoji Rules</span>
          <div class="pill-group" id="trigKindGroup">
            <button class="pill-btn active" data-kind="all">All</button>
            <button class="pill-btn" data-kind="1w">1-Word</button>
            <button class="pill-btn" data-kind="2w">2-Word Phrases</button>
            <button class="pill-btn" data-kind="start">Msg Start</button>
          </div>
          <div class="pill-group" id="trigMinGroup">
            <button class="pill-btn active" data-min="3">&gt;= 3 hits</button>
            <button class="pill-btn" data-min="5">&gt;= 5 hits</button>
            <button class="pill-btn" data-min="10">&gt;= 10 hits</button>
          </div>
          <div class="pill-group" id="trigSortGroup">
            <button class="pill-btn active" data-sort="score">Sort: Predictive Score</button>
            <button class="pill-btn" data-sort="prob">Sort: P(emoji | ctx)</button>
            <button class="pill-btn" data-sort="hits">Sort: Raw Hits</button>
          </div>
        </div>
        <span id="trigCountLabel" class="muted" style="font-weight:400;font-size:12px;"></span>
      </div>
      <div class="scroll-table">
        <table>
          <thead>
            <tr>
              <th>#</th>
              <th>Type</th>
              <th>Preceding Context</th>
              <th>Emoji</th>
              <th class="num">Hits / Total</th>
              <th class="num">P(emoji | ctx)</th>
              <th>Spacing / Punct</th>
              <th>Sources</th>
              <th>Sample Usage</th>
            </tr>
          </thead>
          <tbody id="triggerTableBody"></tbody>
        </table>
      </div>
    </div>

    <div id="viewCombos" class="extras-grid hidden" id="extrasGrid"></div>
  </div>

  <div id="toast" class="toast hidden"></div>

  <script id="reportData" type="application/json">{{payloadJson}}</script>
  <script>
    const DATA = JSON.parse(document.getElementById('reportData').textContent);
    const PLACEMENT_META = [
      { key: 'standalone', label: 'Standalone msg', color: '#58a6ff' },
      { key: 'endSpace',   label: 'End (word + space)', color: '#3fb950' },
      { key: 'endGlued',   label: 'End (glued word+emoji)', color: '#e3b341' },
      { key: 'afterPunct', label: 'After .!?', color: '#d2a8ff' },
      { key: 'midSentence',label: 'Mid-sentence', color: '#ff9bce' },
      { key: 'opener',     label: 'Msg opener', color: '#79c0ff' },
    ];

    let activeScopeId = DATA.scopes[0]?.id || 'all';
    let activeView = 'emojis';
    let selectedEmoji = null;
    let searchQuery = '';
    let trigKind = 'all';
    let trigMinHits = DATA.minTriggerHits || 3;
    let trigSort = 'score';

    function esc(s) {
      return String(s ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;');
    }

    function fmtInt(n) {
      return Number(n || 0).toLocaleString('en-US');
    }

    function fmtPct(p, digits = 1) {
      return (Number(p || 0) * 100).toFixed(digits) + '%';
    }

    function getScope() {
      return DATA.scopes.find((s) => s.id === activeScopeId) || DATA.scopes[0];
    }

    function srcTagHtml(bySrc) {
      if (!bySrc) return '';
      return Object.entries(bySrc)
        .sort((a, b) => b[1] - a[1])
        .map(([k, v]) => {
          const cls = k === 'signal' ? 'tag tag-sig' : (k === 'discord' ? 'tag tag-dsc' : 'tag');
          const short = k === 'signal' ? 'sig' : (k === 'discord' ? 'dsc' : k);
          return `<span class="${cls}">${esc(short)} ${fmtInt(v)}</span>`;
        })
        .join('');
    }

    function renderScopeTabs() {
      const wrap = document.getElementById('scopeTabs');
      wrap.innerHTML = DATA.scopes.map((s) =>
        `<button class="pill-btn ${s.id === activeScopeId ? 'active' : ''}" data-scope="${esc(s.id)}">${esc(s.label)} (${fmtInt(s.totalMessages)})</button>`
      ).join('');
      wrap.querySelectorAll('button').forEach((btn) => {
        btn.addEventListener('click', () => {
          activeScopeId = btn.dataset.scope;
          renderAll();
        });
      });
    }

    function renderSummaryStrip(scope) {
      const msgPct = scope.totalMessages ? scope.messagesWithEmoji / scope.totalMessages : 0;
      const repPct = scope.totalBursts ? scope.repeatedBursts / scope.totalBursts : 0;
      const glued = scope.placements[2] || 0;
      const afterPunct = scope.placements[3] || 0;
      const dateStr = scope.dateRange || 'No timestamps';

      document.getElementById('kpiStrip').innerHTML = `
        <div class="kpi-card">
          <div class="kpi-label">Messages Analyzed</div>
          <div class="kpi-val">${fmtInt(scope.totalMessages)}</div>
          <div class="kpi-sub">${esc(dateStr)} &middot; ${fmtInt(scope.totalWords)} words</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Messages With Emojis</div>
          <div class="kpi-val">${fmtInt(scope.messagesWithEmoji)} <span class="muted" style="font-size:14px;">(${fmtPct(msgPct)})</span></div>
          <div class="kpi-sub">${fmtInt(scope.standaloneMessages)} standalone emoji-only</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Total Emoji Usage</div>
          <div class="kpi-val">${fmtInt(scope.totalBursts)} <span class="muted" style="font-size:14px;">bursts</span></div>
          <div class="kpi-sub">${fmtInt(scope.totalGlyphs)} glyphs (${fmtPct(repPct)} repeated runs)</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Distinct Unicode Emojis</div>
          <div class="kpi-val">${fmtInt(scope.distinctEmojis)}</div>
          <div class="kpi-sub">Glued: ${fmtInt(glued)} &middot; After .!?: ${fmtInt(afterPunct)}</div>
        </div>
      `;

      const totalB = Math.max(1, scope.totalBursts);
      const segs = PLACEMENT_META.map((m, i) => {
        const val = scope.placements[i] || 0;
        const w = (100 * val / totalB).toFixed(2);
        return `<div class="stacked-seg" style="width:${w}%;background:${m.color};" title="${esc(m.label)}: ${fmtInt(val)} (${(100 * val / totalB).toFixed(1)}%)"></div>`;
      }).join('');

      const legend = PLACEMENT_META.map((m, i) => {
        const val = scope.placements[i] || 0;
        const pct = scope.totalBursts ? (100 * val / scope.totalBursts).toFixed(1) : '0.0';
        return `<span><span class="legend-dot" style="background:${m.color}"></span>${esc(m.label)}: <b>${fmtInt(val)}</b> (${pct}%)</span>`;
      }).join('');

      document.getElementById('placementStrip').innerHTML = `
        <div class="placement-card">
          <div style="font-weight:600;font-size:12px;">Where Emojis Sit Inside Messages (${esc(scope.label)})</div>
          <div class="stacked-bar">${segs}</div>
          <div class="legend-row">${legend}</div>
        </div>
      `;
    }

    function renderEmojisView(scope) {
      const q = searchQuery.trim().toLowerCase();
      const filtered = scope.emojis.filter((e) => {
        if (!q) return true;
        if (e.emoji.includes(q)) return true;
        return e.prev1.some((p) => p.ctx.toLowerCase().includes(q)) ||
               e.prev2.some((p) => p.ctx.toLowerCase().includes(q));
      });

      document.getElementById('emojiListTitle').textContent =
        `Emojis (${fmtInt(filtered.length)} of ${fmtInt(scope.emojis.length)})`;

      if (!filtered.some((e) => e.emoji === selectedEmoji)) {
        selectedEmoji = filtered[0]?.emoji || null;
      }

      const tbody = document.getElementById('emojiTableBody');
      tbody.innerHTML = filtered.map((e, idx) => {
      const topTriggers = [...e.prev1.slice(0, 2), ...e.prev2.slice(0, 2)]
          .sort((a, b) => b.score - a.score)
          .slice(0, 3)
          .map((c) => `<span class="mono">${esc(c.ctx)}</span> <span class="muted">(${c.hits}x, ${fmtPct(c.prob, 0)})</span>`);
      if (topTriggers.length < 3 && e.pairedBefore && e.pairedBefore.length) {
        for (const p of e.pairedBefore.slice(0, 3 - topTriggers.length)) {
          topTriggers.push(`<span class="muted">after</span> ${esc(p.emoji)} <span class="muted">(${fmtInt(p.hits)}x)</span>`);
        }
      }
      const topPreview = topTriggers.join(' &middot; ')
        || (e.placements[0] > 0 ? `<span class="muted">&lt;standalone&gt; (${fmtInt(e.placements[0])}x)</span>` : '<span class="muted">-</span>');

        return `
          <tr class="clickable ${e.emoji === selectedEmoji ? 'selected' : ''}" data-emoji="${esc(e.emoji)}">
            <td class="muted">${idx + 1}</td>
            <td class="emoji-glyph">${esc(e.emoji)}</td>
            <td class="num"><b>${fmtInt(e.bursts)}</b></td>
            <td class="num muted">${fmtInt(e.glyphs)}</td>
            <td>${srcTagHtml(e.bySrc)}</td>
            <td>${topPreview}</td>
          </tr>
        `;
      }).join('');

      tbody.querySelectorAll('tr.clickable').forEach((tr) => {
        tr.addEventListener('click', () => {
          selectedEmoji = tr.dataset.emoji;
          renderEmojisView(scope);
        });
      });

      renderEmojiDetail(scope, filtered.find((e) => e.emoji === selectedEmoji) || null);
    }

    function renderEmojiDetail(scope, e) {
      const body = document.getElementById('emojiDetailBody');
      const title = document.getElementById('detailHeaderTitle');
      const meta = document.getElementById('detailHeaderMeta');

      if (!e) {
        title.textContent = 'Emoji Context Detail';
        meta.textContent = '';
        body.innerHTML = '<div class="muted">No matching emojis in this view.</div>';
        return;
      }

      title.textContent = `Context Profile: ${e.emoji}`;
      meta.textContent = `${fmtInt(e.bursts)} bursts · ${fmtInt(e.messages)} msgs · ${fmtInt(e.days)} days ${e.dateRange ? '· ' + e.dateRange : ''}`;

      const plRows = PLACEMENT_META.map((m, i) => {
        const c = e.placements[i] || 0;
        if (!c) return '';
        const pct = e.bursts ? (100 * c / e.bursts).toFixed(1) : '0.0';
        return `<div class="ctx-row"><span><span class="legend-dot" style="background:${m.color}"></span>${esc(m.label)}</span><span><b>${fmtInt(c)}</b> <span class="muted">(${pct}%)</span></span></div>`;
      }).join('');

      const renderCtxList = (arr, emptyMsg) => {
        if (!arr || !arr.length) return `<div class="muted" style="font-size:12px;">${emptyMsg}</div>`;
        return arr.map((c) => {
          const gluedNote = c.glued ? `<span class="tag tag-glued" title="Glued without space">${c.glued} glued</span>` : '';
          const punctNote = c.punct ? `<span class="tag" title="After .!?">${c.punct} .!?</span>` : '';
          return `
            <div class="ctx-row">
              <span><span class="ctx-word">${esc(c.ctx)}</span> ${gluedNote}${punctNote}</span>
              <span>
                <b>${fmtInt(c.hits)}</b><span class="muted">/${fmtInt(c.total)}</span>
                <span class="tag tag-prob" title="P(${esc(e.emoji)} | ${esc(c.ctx)})">${fmtPct(c.prob, 1)}</span>
              </span>
            </div>
          `;
        }).join('');
      };

      const nextList = e.next1 && e.next1.length
        ? e.next1.map((n) => `<div class="ctx-row"><span class="ctx-word">${esc(n.word)}</span><b>${fmtInt(n.hits)}x</b></div>`).join('')
        : '<div class="muted" style="font-size:12px;">Rarely followed by words (mostly end-of-message).</div>';

      const pairBeforeList = e.pairedBefore && e.pairedBefore.length
        ? e.pairedBefore.map((p) => `<span class="tag" style="font-size:14px;padding:3px 8px;margin-bottom:4px;">${esc(p.emoji)}${esc(e.emoji)} <b>${fmtInt(p.hits)}x</b></span>`).join(' ')
        : '';

      const pairList = e.paired && e.paired.length
        ? e.paired.map((p) => `<span class="tag" style="font-size:14px;padding:3px 8px;margin-bottom:4px;">${esc(e.emoji)}${esc(p.emoji)} <b>${fmtInt(p.hits)}x</b></span>`).join(' ')
        : (!pairBeforeList ? '<span class="muted" style="font-size:12px;">No frequent companion emojis.</span>' : '');

      const snippetsHtml = e.samples && e.samples.length
        ? e.samples.map((s) => `
            <div class="snippet">
              <span class="snippet-meta">[${esc(s.src)}${s.date ? ' ' + esc(s.date) : ''}]</span>
              ${esc(s.left)} <span class="snippet-em">${esc(s.em)}</span> ${esc(s.right)}
            </div>
          `).join('')
        : '<div class="muted">No snippets recorded.</div>';

      const repPct = e.bursts ? (100 * e.repeatedBursts / e.bursts).toFixed(1) : '0.0';

      body.innerHTML = `
        <div style="display:flex;align-items:center;gap:14px;flex-wrap:wrap;">
          <div class="emoji-hero">${esc(e.emoji)}</div>
          <div>
            <div>${srcTagHtml(e.bySrc)} <span class="tag">Repeated (2+): ${repPct}% (max ${e.maxRun}x)</span></div>
            <div class="muted" style="margin-top:4px;font-size:12px;">
              Percentages in green show <b>P(${esc(e.emoji)} | word/phrase)</b>: how often typing that word or phrase led to ${esc(e.emoji)}.
            </div>
          </div>
        </div>

        <div class="detail-grid">
          <div class="subcard">
            <h4>1-Word Before ${esc(e.emoji)} (word -&gt; ${esc(e.emoji)})</h4>
            ${renderCtxList(e.prev1, 'No recurring preceding words.')}
          </div>
          <div class="subcard">
            <h4>2-Word Phrase Before ${esc(e.emoji)}</h4>
            ${renderCtxList(e.prev2, 'No recurring 2-word phrases.')}
          </div>
          <div class="subcard">
            <h4>Placement Breakdown</h4>
            ${plRows}
          </div>
          <div class="subcard">
            <h4>Words After ${esc(e.emoji)} &amp; Paired Emojis</h4>
            ${nextList}
            <h4 style="margin-top:10px;">Emoji Combos With ${esc(e.emoji)}</h4>
            <div>${pairBeforeList} ${pairList}</div>
          </div>
        </div>

        <div class="subcard" style="margin-top:12px;">
          <h4>Sample Contexts (${fmtInt(e.samples.length)})</h4>
          <div class="snippet-list">${snippetsHtml}</div>
        </div>
      `;
    }

    function renderTriggersView(scope) {
      const q = searchQuery.trim().toLowerCase();
      let rows = scope.triggers.filter((r) => {
        if (r.hits < trigMinHits) return false;
        if (trigKind !== 'all' && r.kind !== trigKind) return false;
        if (q && !r.ctx.toLowerCase().includes(q) && !r.emoji.includes(q)) return false;
        return true;
      });

      rows = [...rows].sort((a, b) => {
        if (trigSort === 'prob') return (b.prob - a.prob) || (b.hits - a.hits);
        if (trigSort === 'hits') return (b.hits - a.hits) || (b.prob - a.prob);
        return (b.score - a.score) || (b.hits - a.hits);
      });

      document.getElementById('trigCountLabel').textContent = `${fmtInt(rows.length)} rules shown`;

      const tbody = document.getElementById('triggerTableBody');
      tbody.innerHTML = rows.slice(0, 400).map((r, i) => {
        const kindBadge = r.kind === '2w' ? '2-word' : (r.kind === 'start' ? 'opener' : '1-word');
        const barW = Math.min(100, Math.round(r.prob * 100));
        const gapParts = [];
        if (r.space) gapParts.push(`${r.space} sp`);
        if (r.glued) gapParts.push(`<span class="tag tag-glued">${r.glued} glued</span>`);
        if (r.punct) gapParts.push(`${r.punct} .!?`);
        if (r.clause) gapParts.push(`${r.clause} ,;:`);
        const s = r.sample;
        const sampleHtml = s
          ? `<span class="snippet-meta">[${esc(s.src)}]</span>${esc(s.left)} <span class="snippet-em">${esc(s.em)}</span> ${esc(s.right)}`
          : '<span class="muted">-</span>';

        return `
          <tr class="clickable" data-emoji="${esc(r.emoji)}">
            <td class="muted">${i + 1}</td>
            <td><span class="tag">${kindBadge}</span></td>
            <td class="mono"><b>${esc(r.ctx)}</b></td>
            <td class="emoji-glyph">${esc(r.emoji)}</td>
            <td class="num"><b>${fmtInt(r.hits)}</b> <span class="muted">/ ${fmtInt(r.total)}</span></td>
            <td class="num">
              <span class="prob-bar-wrap">
                <span class="prob-bar"><span class="prob-fill" style="width:${barW}%"></span></span>
                <b>${fmtPct(r.prob, 1)}</b>
              </span>
            </td>
            <td>${gapParts.join(' &middot; ')}</td>
            <td>${srcTagHtml(r.bySrc)}</td>
            <td style="max-width:340px;">${sampleHtml}</td>
          </tr>
        `;
      }).join('');

      tbody.querySelectorAll('tr.clickable').forEach((tr) => {
        tr.addEventListener('click', () => {
          selectedEmoji = tr.dataset.emoji;
          setActiveView('emojis');
        });
      });
    }

    function renderCombosView(scope) {
      const wrap = document.getElementById('viewCombos');
      const combosHtml = scope.combos.length
        ? scope.combos.map((c, i) => `
            <div class="ctx-row">
              <span><span class="muted">${i + 1}.</span> <span style="font-size:18px;">${esc(c.pair)}</span></span>
              <b>${fmtInt(c.hits)}x</b>
            </div>
          `).join('')
        : '<div class="muted">No multi-emoji combos found.</div>';

      const scHtml = scope.shortcodes.length
        ? scope.shortcodes.map((c) => `
            <div class="ctx-row">
              <span class="mono">${esc(c.code)}</span>
              <b>${fmtInt(c.hits)}x</b>
            </div>
          `).join('')
        : '<div class="muted">No Discord :custom_shortcodes: detected.</div>';

      const asciiHtml = scope.emoticons.length
        ? scope.emoticons.map((e) => `
            <div class="ctx-row">
              <span><span class="mono"><b>${esc(e.emoticon)}</b></span> <span class="muted" style="font-size:11.5px;">${esc(e.topPrev)}</span></span>
              <b>${fmtInt(e.hits)}x</b>
            </div>
          `).join('')
        : '<div class="muted">No classic ASCII emoticons detected.</div>';

      wrap.innerHTML = `
        <div class="card">
          <div class="card-header">Multi-Emoji Combos (${fmtInt(scope.combos.length)})</div>
          <div class="detail-body">${combosHtml}</div>
        </div>
        <div class="card">
          <div class="card-header">Classic ASCII Emoticons (${fmtInt(scope.emoticons.length)})</div>
          <div class="detail-body">${asciiHtml}</div>
        </div>
        <div class="card">
          <div class="card-header">Discord Custom :shortcodes: (${fmtInt(scope.shortcodes.length)})</div>
          <div class="detail-body">${scHtml}</div>
        </div>
      `;
    }

    function setActiveView(view) {
      activeView = view;
      document.querySelectorAll('#viewTabs button').forEach((b) => {
        b.classList.toggle('active', b.dataset.view === view);
      });
      document.getElementById('viewEmojis').classList.toggle('hidden', view !== 'emojis');
      document.getElementById('viewTriggers').classList.toggle('hidden', view !== 'triggers');
      document.getElementById('viewCombos').classList.toggle('hidden', view !== 'combos');
      renderAll();
    }

    function renderAll() {
      renderScopeTabs();
      const scope = getScope();
      renderSummaryStrip(scope);
      if (activeView === 'emojis') renderEmojisView(scope);
      else if (activeView === 'triggers') renderTriggersView(scope);
      else renderCombosView(scope);
    }

    function buildSafeMarkdown(scope) {
      const lines = [];
      const msgPct = scope.totalMessages ? (100 * scope.messagesWithEmoji / scope.totalMessages).toFixed(1) : '0.0';
      lines.push(`### Emoji Usage Summary (${scope.label})`);
      lines.push(`- Messages: ${fmtInt(scope.totalMessages)} (${fmtInt(scope.messagesWithEmoji)} with emoji = ${msgPct}%, ${fmtInt(scope.standaloneMessages)} standalone)`);
      lines.push(`- Emojis: ${fmtInt(scope.totalBursts)} bursts / ${fmtInt(scope.totalGlyphs)} glyphs across ${fmtInt(scope.distinctEmojis)} distinct emojis`);
      const totalB = Math.max(1, scope.totalBursts);
      const plParts = PLACEMENT_META.map((m, i) => `${m.label}: ${fmtInt(scope.placements[i] || 0)} (${(100 * (scope.placements[i] || 0) / totalB).toFixed(1)}%)`);
      lines.push(`- Placement: ${plParts.join(', ')}`);
      lines.push('');
      lines.push('| # | Emoji | Bursts | Glyphs | Top Trigger Contexts |');
      lines.push('|---:|:---:|---:|---:|:---|');
      scope.emojis.slice(0, 20).forEach((e, i) => {
        const ctxs = [...e.prev1.slice(0, 2), ...e.prev2.slice(0, 2)]
          .sort((a, b) => b.score - a.score)
          .slice(0, 3)
          .map((c) => `${c.ctx} (${c.hits}/${c.total} = ${fmtPct(c.prob, 0)})`)
          .join(', ') || (e.placements[0] ? `<standalone> (${e.placements[0]}x)` : '-');
        lines.push(`| ${i + 1} | ${e.emoji} | ${e.bursts} | ${e.glyphs} | ${ctxs} |`);
      });
      lines.push('');
      lines.push('| # | Type | Context | Emoji | Hits / Total | P(emoji \\| ctx) | Gap |');
      lines.push('|---:|:---:|:---|:---:|---:|---:|:---|');
      scope.triggers.filter((r) => r.kind !== 'start' && r.hits >= trigMinHits).slice(0, 25).forEach((r, i) => {
        lines.push(`| ${i + 1} | ${r.kind} | ${r.ctx} | ${r.emoji} | ${r.hits}/${r.total} | ${fmtPct(r.prob, 1)} | ${r.space} sp / ${r.glued} gl / ${r.punct} .!? |`);
      });
      return lines.join('\n');
    }

    function showToast(msg) {
      const el = document.getElementById('toast');
      el.textContent = msg;
      el.classList.remove('hidden');
      clearTimeout(showToast._t);
      showToast._t = setTimeout(() => el.classList.add('hidden'), 2400);
    }

    document.querySelectorAll('#viewTabs button').forEach((btn) => {
      btn.addEventListener('click', () => setActiveView(btn.dataset.view));
    });

    document.getElementById('searchInput').addEventListener('input', (ev) => {
      searchQuery = ev.target.value;
      renderAll();
    });

    document.addEventListener('keydown', (ev) => {
      if (ev.key === '/' && document.activeElement !== document.getElementById('searchInput')) {
        ev.preventDefault();
        document.getElementById('searchInput').focus();
      }
    });

    document.querySelectorAll('#trigKindGroup button').forEach((btn) => {
      btn.addEventListener('click', () => {
        trigKind = btn.dataset.kind;
        document.querySelectorAll('#trigKindGroup button').forEach((b) => b.classList.toggle('active', b === btn));
        renderTriggersView(getScope());
      });
    });

    document.querySelectorAll('#trigMinGroup button').forEach((btn) => {
      btn.addEventListener('click', () => {
        trigMinHits = Number(btn.dataset.min) || 3;
        document.querySelectorAll('#trigMinGroup button').forEach((b) => b.classList.toggle('active', b === btn));
        renderTriggersView(getScope());
      });
    });

    document.querySelectorAll('#trigSortGroup button').forEach((btn) => {
      btn.addEventListener('click', () => {
        trigSort = btn.dataset.sort;
        document.querySelectorAll('#trigSortGroup button').forEach((b) => b.classList.toggle('active', b === btn));
        renderTriggersView(getScope());
      });
    });

    document.getElementById('copySafeMdBtn').addEventListener('click', async () => {
      const md = buildSafeMarkdown(getScope());
      try {
        await navigator.clipboard.writeText(md);
        showToast('Copied snippet-free Markdown summary to clipboard');
      } catch {
        const ta = document.createElement('textarea');
        ta.value = md;
        document.body.appendChild(ta);
        ta.select();
        document.execCommand('copy');
        ta.remove();
        showToast('Copied snippet-free Markdown summary to clipboard');
      }
    });

    renderAll();
  </script>
</body>
</html>
""";
    }

    private static string SerializePayloadJson(CorpusReport report, LoadSummary load, double elapsedSec)
    {
        var buffer = new ArrayBufferWriter<byte>(65536);
        using var w = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        w.WriteStartObject();
        w.WriteNumber("minTriggerHits", report.MinTriggerHits);
        w.WriteNumber("elapsedSec", Math.Round(elapsedSec, 3));
        w.WritePropertyName("files");
        w.WriteStartArray();
        foreach (string f in load.LoadedFiles) w.WriteStringValue(f);
        w.WriteEndArray();

        w.WritePropertyName("scopes");
        w.WriteStartArray();
        foreach (ScopeStats scope in report.Scopes)
        {
            WriteScopeJson(w, scope, Math.Min(2, report.MinTriggerHits));
        }
        w.WriteEndArray();

        w.WriteEndObject();
        w.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteScopeJson(Utf8JsonWriter w, ScopeStats scope, int minExportHits)
    {
        w.WriteStartObject();
        w.WriteString("id", scope.ScopeId);
        w.WriteString("label", scope.Label);
        w.WriteNumber("totalMessages", scope.TotalMessages);
        w.WriteNumber("messagesWithEmoji", scope.MessagesWithEmoji);
        w.WriteNumber("standaloneMessages", scope.StandaloneEmojiMessages);
        w.WriteNumber("totalWords", scope.TotalWords);
        w.WriteNumber("totalGlyphs", scope.TotalEmojiGlyphs);
        w.WriteNumber("totalBursts", scope.TotalEmojiBursts);
        w.WriteNumber("repeatedBursts", scope.RepeatedEmojiBursts);
        w.WriteNumber("distinctEmojis", scope.Emojis.Count);
        w.WriteString("dateRange", FormatDateRange(scope.MinTsSec, scope.MaxTsSec));

        w.WritePropertyName("placements");
        w.WriteStartArray();
        for (int i = 0; i < scope.Placements.Length; i++)
            w.WriteNumberValue(scope.Placements[i]);
        w.WriteEndArray();

        w.WritePropertyName("emojis");
        w.WriteStartArray();
        foreach (EmojiAccumulator e in scope.Emojis.Values
                     .OrderByDescending(x => x.BurstCount)
                     .ThenByDescending(x => x.GlyphCount)
                     .Take(200))
        {
            w.WriteStartObject();
            w.WriteString("emoji", e.Emoji);
            w.WriteNumber("bursts", e.BurstCount);
            w.WriteNumber("glyphs", e.GlyphCount);
            w.WriteNumber("repeatedBursts", e.RepeatedBursts);
            w.WriteNumber("maxRun", e.MaxRunLength);
            w.WriteNumber("messages", e.MessageCount);
            w.WriteNumber("days", e.UtcDays.Count);
            w.WriteString("dateRange", FormatDateRange(e.FirstTsSec, e.LastTsSec));

            w.WritePropertyName("placements");
            w.WriteStartArray();
            for (int i = 0; i < e.Placements.Length; i++)
                w.WriteNumberValue(e.Placements[i]);
            w.WriteEndArray();

            WriteSourceMap(w, "bySrc", e.BySource);
            WriteEmojiContextArray(w, "prev1", scope, e.Prev1, isBigram: false);
            WriteEmojiContextArray(w, "prev2", scope, e.Prev2, isBigram: true);

            w.WritePropertyName("next1");
            w.WriteStartArray();
            foreach (var (nw, nc) in e.Next1.OrderByDescending(kv => kv.Value).Take(12))
            {
                if (nc < 2 && e.BurstCount >= 10) continue;
                w.WriteStartObject();
                w.WriteString("word", TriggerExtractor.ResolveWordDisplay(scope, nw));
                w.WriteNumber("hits", nc);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WritePropertyName("pairedBefore");
            w.WriteStartArray();
            foreach (var (pe, pc) in e.PairedBeforeThis.OrderByDescending(kv => kv.Value).Take(10))
            {
                if (pc < 2 && e.BurstCount >= 10) continue;
                w.WriteStartObject();
                w.WriteString("emoji", pe);
                w.WriteNumber("hits", pc);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WritePropertyName("paired");
            w.WriteStartArray();
            foreach (var (pe, pc) in e.PairedAfterThis.OrderByDescending(kv => kv.Value).Take(10))
            {
                if (pc < 2 && e.BurstCount >= 10) continue;
                w.WriteStartObject();
                w.WriteString("emoji", pe);
                w.WriteNumber("hits", pc);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WritePropertyName("samples");
            w.WriteStartArray();
            foreach (var s in e.Samples)
            {
                WriteSnippetJson(w, s);
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("triggers");
        w.WriteStartArray();
        foreach (TriggerRuleRow r in TriggerExtractor.BuildRules(scope, minExportHits).Take(600))
        {
            w.WriteStartObject();
            w.WriteString("kind", r.Kind);
            w.WriteString("ctx", r.ContextDisplay);
            w.WriteString("emoji", r.Emoji);
            w.WriteNumber("hits", r.Hits);
            w.WriteNumber("total", r.ContextTotal);
            w.WriteNumber("prob", Math.Round(r.TriggerProb, 4));
            w.WriteNumber("score", Math.Round(r.Score, 3));
            w.WriteNumber("space", r.SpaceHits);
            w.WriteNumber("glued", r.GluedHits);
            w.WriteNumber("punct", r.EndPunctHits);
            w.WriteNumber("clause", r.ClausePunctHits);
            WriteSourceMap(w, "bySrc", r.BySource);
            if (r.Samples.Count > 0)
            {
                w.WritePropertyName("sample");
                WriteSnippetJson(w, r.Samples[0]);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("combos");
        w.WriteStartArray();
        foreach (var (pair, c) in scope.Combos.OrderByDescending(kv => kv.Value).Take(60))
        {
            if (c < 2 && scope.Combos.Count > 15) continue;
            w.WriteStartObject();
            w.WriteString("pair", pair.Left + pair.Right);
            w.WriteNumber("hits", c);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("shortcodes");
        w.WriteStartArray();
        foreach (var (code, c) in scope.DiscordShortcodes.OrderByDescending(kv => kv.Value).Take(60))
        {
            w.WriteStartObject();
            w.WriteString("code", code);
            w.WriteNumber("hits", c);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("emoticons");
        w.WriteStartArray();
        foreach (var (em, data) in scope.AsciiEmoticons.OrderByDescending(kv => kv.Value.Count).Take(40))
        {
            string topPrev = string.Join(", ", data.PrevWords
                .OrderByDescending(kv => kv.Value)
                .Take(3)
                .Select(kv => $"{TriggerExtractor.ResolveWordDisplay(scope, kv.Key)} ({kv.Value})"));

            w.WriteStartObject();
            w.WriteString("emoticon", em);
            w.WriteNumber("hits", data.Count);
            w.WriteString("topPrev", topPrev.Length > 0 ? "after: " + topPrev : "");
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteEndObject();
    }

    private static void WriteEmojiContextArray(
        Utf8JsonWriter w,
        string propName,
        ScopeStats scope,
        Dictionary<string, ContextGapCounter> map,
        bool isBigram)
    {
        var items = new List<(string Display, int Hits, int Denom, double Prob, double Score, ContextGapCounter Gap)>();
        foreach (var (key, gap) in map)
        {
            int denom;
            string disp;
            if (isBigram)
            {
                denom = scope.BigramTotals.TryGetValue(key, out var sp) ? Math.Max(sp.Total, gap.Hits) : gap.Hits;
                disp = sp is not null ? sp.BestDisplayForm() : TriggerExtractor.ResolveBigramDisplay(scope, key);
            }
            else
            {
                denom = scope.WordTotals.TryGetValue(key, out var sp) ? Math.Max(sp.Total, gap.Hits) : gap.Hits;
                disp = sp is not null ? sp.BestDisplayForm() : key;
            }
            double prob = (double)gap.Hits / denom;
            items.Add((disp, gap.Hits, denom, prob, gap.Hits * Math.Sqrt(prob), gap));
        }

        w.WritePropertyName(propName);
        w.WriteStartArray();
        foreach (var it in items
                     .OrderByDescending(x => x.Score)
                     .ThenByDescending(x => x.Hits)
                     .Take(18))
        {
            if (it.Hits < 2 && items.Count > 8) continue;
            w.WriteStartObject();
            w.WriteString("ctx", it.Display);
            w.WriteNumber("hits", it.Hits);
            w.WriteNumber("total", it.Denom);
            w.WriteNumber("prob", Math.Round(it.Prob, 4));
            w.WriteNumber("score", Math.Round(it.Score, 3));
            w.WriteNumber("space", it.Gap.SpaceHits);
            w.WriteNumber("glued", it.Gap.GluedHits);
            w.WriteNumber("punct", it.Gap.EndPunctHits);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteSourceMap(Utf8JsonWriter w, string prop, Dictionary<string, int> bySource)
    {
        w.WritePropertyName(prop);
        w.WriteStartObject();
        foreach (var (k, v) in bySource.OrderByDescending(kv => kv.Value))
        {
            w.WriteNumber(k, v);
        }
        w.WriteEndObject();
    }

    private static void WriteSnippetJson(Utf8JsonWriter w, SnippetSample s)
    {
        w.WriteStartObject();
        w.WriteString("src", s.Src);
        w.WriteString("date", s.Date);
        w.WriteString("left", s.Left);
        w.WriteString("em", s.EmojiBurst);
        w.WriteString("right", s.Right);
        w.WriteEndObject();
    }

    private static string FormatDateRange(long minTs, long maxTs)
    {
        if (minTs <= 0 || maxTs <= 0) return "";
        string a = DateTimeOffset.FromUnixTimeSeconds(minTs).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string b = DateTimeOffset.FromUnixTimeSeconds(maxTs).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return a == b ? a : $"{a} .. {b}";
    }
}
