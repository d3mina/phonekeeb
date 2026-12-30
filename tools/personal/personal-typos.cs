#:property TargetFramework=net11.0
#:property Nullable=enable
#:property ImplicitUsings=enable

// Personal corpus typo filter and Czech diacritic restorer (Phase 1.5).
// Self-contained single-file .NET 11 app with zero NuGet packages and zero external binaries.
//
// Standalone folder workflow (after copying this folder anywhere and placing *.jsonl next to it):
//   dotnet personal-typos.cs analyze
//   # edit personal-work/review-words.tsv
//   dotnet personal-typos.cs apply
//
// Incremental persistent-decisions workflow (used by personal.cs so previously
// reviewed words are never asked again):
//   dotnet tools/personal/personal-typos.cs analyze --decisions ./work/decisions.tsv --out-dir ./work <files.jsonl...>
//   dotnet tools/personal/personal-typos.cs apply --decisions ./work/decisions.tsv --review ./work/review-words.tsv \
//       --out ./work/cleaned-messages.jsonl <files.jsonl...>

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

return PersonalTyposApp.Run(args);

internal enum EditKind
{
    None = 0,
    Swap,
    Qwerty,
    Del,
    Ins,
    Sub,
}

internal enum ReviewDecisionKind
{
    Keep,
    Drop,
    Map,
}

internal sealed record ReviewDecision(ReviewDecisionKind Kind, string[] MapTargets, string? PreferredCase = null);

internal sealed record ReviewRecord(
    ReviewDecision Decision,
    string DisplayWord,
    int Count,
    int Days,
    string Sources,
    string Hint,
    string Sample);

internal sealed class RawMessage
{
    public required string Src { get; init; }
    public required bool IsAiSource { get; init; }
    public required double TsSeconds { get; init; }
    public required bool HasTimestamp { get; init; }
    public required bool TimestampWasFloat { get; init; }
    public required string Text { get; set; }
}

internal readonly record struct RawSpanToken(string Lower, bool HadCsDiacritics, bool BrokeBeforePlaceholder);

internal sealed class SegmentedMessage
{
    public required RawMessage Source { get; init; }
    public required List<List<RawSpanToken>> Segments { get; init; }
    public required bool EndedBeforePlaceholder { get; init; }
}

internal sealed class OovAccumulator
{
    public required string Word { get; init; }
    public int Count;
    public int ChatCount;
    public int AiCount;
    public readonly HashSet<int> UtcDays = [];
    public readonly Dictionary<string, int> Sources = new(StringComparer.Ordinal);
    public string Sample = "";
    public int SampleWordCount;

    public void AddOccurrence(string src, bool isAi, int? utcDay, string snippet, int snippetWords)
    {
        Count++;
        if (isAi) AiCount++;
        else ChatCount++;
        if (utcDay is int d) UtcDays.Add(d);
        Sources[src] = Sources.GetValueOrDefault(src) + 1;

        // Prefer a 4-to-6-word snippet over a shorter 1-to-3-word snippet so
        // the reviewer gets real context when scanning review-words.tsv.
        if (Sample.Length == 0 || (SampleWordCount < 4 && snippetWords > SampleWordCount))
        {
            Sample = snippet;
            SampleWordCount = snippetWords;
        }
    }
}

internal sealed class CliOptions
{
    public string Command = "";
    public string? RepoPath;
    public string? DataPath;
    public string OutDir = "";
    public bool ExplicitOutDir;
    public string? OutFile;
    public string? ReviewFile;
    public string? DecisionsFile;
    public string? ApprovedOutFile;
    public int MinCount = 5;
    public int MinDays = 3;
    public int JokeCount = 15;
    public double AutoDropRatio = 20.0;
    public double DropHintRatio = 15.0;
    public double CorrectionWindowSec = 45.0;
    public double AiWeight = 0.5;
    public bool AutoDiscoveredInputs;
    public readonly List<string> InputFiles = [];
}

internal static class PersonalTyposApp
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(Console.Out);
            return 0;
        }

        string scriptDir = GetScriptDirectory();

        CliOptions opts;
        try
        {
            opts = ParseArgs(args, scriptDir);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            PrintUsage(Console.Error);
            return 2;
        }

        string dataDir;
        try
        {
            dataDir = ResolveDataDir(opts.DataPath, opts.RepoPath, scriptDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }

        var lexicon = PhonekeebLexicon.LoadFromDataDir(dataDir);
        var loadStats = new CorpusLoadStats();
        var rawMessages = CorpusReader.LoadAndApplySelfCorrections(
            opts.InputFiles,
            lexicon,
            opts.CorrectionWindowSec,
            loadStats);

        var segmented = new List<SegmentedMessage>(rawMessages.Count);
        foreach (var msg in rawMessages)
        {
            segmented.Add(HygieneTokenizer.TokenizeMessage(msg, lexicon, loadStats));
        }

        // Identify ultra-deep ASCII Czech extension tail entries (rank > 222k,
        // count < 50, absent from English) that the user actually types inside
        // English contexts (such as "smol" or "oder"). Those occurrences belong
        // to the OOV review pipeline rather than silent Czech dictionary hits.
        var englishContextTailOov = DetectEnglishContextCsTailLeaks(segmented, lexicon);

        if (opts.Command == "analyze")
        {
            return RunAnalyze(opts, lexicon, segmented, englishContextTailOov, loadStats);
        }
        return RunApply(opts, lexicon, segmented, englishContextTailOov, loadStats);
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

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage (inside a copied standalone folder with *.jsonl next to personal-typos.cs):");
        writer.WriteLine("  dotnet personal-typos.cs analyze");
        writer.WriteLine("  dotnet personal-typos.cs apply");
        writer.WriteLine();
        writer.WriteLine("Full options:");
        writer.WriteLine("  dotnet personal-typos.cs analyze [--data <dir> | --repo <path>] [--out-dir <dir>]");
        writer.WriteLine("      [--decisions <decisions.tsv>] [--min-count 5] [--min-days 3] [--joke-count 15]");
        writer.WriteLine("      [--correction-window 45] [--ai-weight 0.5] [files.jsonl...]");
        writer.WriteLine();
        writer.WriteLine("  dotnet personal-typos.cs apply [--data <dir> | --repo <path>]");
        writer.WriteLine("      [--decisions <decisions.tsv>] [--review <review-words.tsv>] [--out <cleaned-messages.jsonl>]");
        writer.WriteLine("      [--approved-out <approved-words.json>] [--correction-window 45]");
        writer.WriteLine("      [--ai-weight 0.5] [files.jsonl...]");
    }

    private static CliOptions ParseArgs(string[] args, string scriptDir)
    {
        var opts = new CliOptions { Command = args[0].ToLowerInvariant() };
        if (opts.Command is not ("analyze" or "apply"))
        {
            throw new ArgumentException($"Unknown subcommand '{args[0]}'. Expected 'analyze' or 'apply'.");
        }

        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help")
            {
                PrintUsage(Console.Out);
                Environment.Exit(0);
            }
            if (a.StartsWith('-'))
            {
                string NextVal()
                {
                    if (i + 1 >= args.Length)
                        throw new ArgumentException($"Missing value after '{a}'.");
                    return args[++i];
                }

                switch (a)
                {
                    case "--repo":
                        opts.RepoPath = NextVal();
                        break;
                    case "--data":
                        opts.DataPath = NextVal();
                        break;
                    case "--out-dir":
                        opts.OutDir = NextVal();
                        opts.ExplicitOutDir = true;
                        break;
                    case "--out":
                        opts.OutFile = NextVal();
                        break;
                    case "--review":
                        opts.ReviewFile = NextVal();
                        break;
                    case "--decisions":
                        opts.DecisionsFile = NextVal();
                        break;
                    case "--approved-out":
                        opts.ApprovedOutFile = NextVal();
                        break;
                    case "--min-count":
                        opts.MinCount = ParsePositiveInt(a, NextVal());
                        break;
                    case "--min-days":
                        opts.MinDays = ParsePositiveInt(a, NextVal());
                        break;
                    case "--joke-count":
                        opts.JokeCount = ParsePositiveInt(a, NextVal());
                        break;
                    case "--auto-drop-ratio":
                        opts.AutoDropRatio = ParsePositiveDouble(a, NextVal());
                        break;
                    case "--drop-hint-ratio":
                        opts.DropHintRatio = ParsePositiveDouble(a, NextVal());
                        break;
                    case "--correction-window":
                        opts.CorrectionWindowSec = ParseNonNegativeDouble(a, NextVal());
                        break;
                    case "--ai-weight":
                        opts.AiWeight = ParseNonNegativeDouble(a, NextVal());
                        break;
                    default:
                        throw new ArgumentException($"Unknown option '{a}'.");
                }
            }
            else
            {
                opts.InputFiles.Add(a);
            }
        }

        // When no input .jsonl paths are passed explicitly, auto-discover all
        // source *.jsonl files sitting next to personal-typos.cs (falling back
        // to the current working directory if none sit next to the script).
        if (opts.InputFiles.Count == 0)
        {
            opts.AutoDiscoveredInputs = true;
            if (!opts.ExplicitOutDir)
                opts.OutDir = Path.Combine(scriptDir, "personal-work");

            string? resolvedOutFull = opts.OutFile is not null
                ? Path.GetFullPath(opts.OutFile)
                : (opts.Command == "apply" ? Path.GetFullPath(Path.Combine(opts.OutDir, "cleaned-messages.jsonl")) : null);

            var discovered = DiscoverInputJsonlFiles(scriptDir, resolvedOutFull);
            string cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
            if (discovered.Count == 0 && !PathsEqual(scriptDir, cwd))
            {
                discovered = DiscoverInputJsonlFiles(cwd, resolvedOutFull);
                if (discovered.Count > 0 && !opts.ExplicitOutDir)
                    opts.OutDir = Path.Combine(cwd, "personal-work");
            }
            if (discovered.Count == 0)
            {
                string workNorm = Path.Combine(scriptDir, "work", "normalized");
                discovered = DiscoverInputJsonlFiles(workNorm, resolvedOutFull);
                if (discovered.Count > 0)
                {
                    if (!opts.ExplicitOutDir)
                        opts.OutDir = Path.Combine(scriptDir, "work");
                    opts.DecisionsFile ??= Path.Combine(scriptDir, "work", "decisions.tsv");
                }
            }

            if (discovered.Count == 0)
            {
                throw new ArgumentException(
                    $"No input .jsonl files found next to personal-typos.cs ('{scriptDir}'). Place your *.jsonl files there or pass <files.jsonl...> paths.");
            }
            opts.InputFiles.AddRange(discovered);
        }
        else
        {
            if (!opts.ExplicitOutDir)
                opts.OutDir = "./personal-work";

            foreach (string f in opts.InputFiles)
            {
                if (!File.Exists(f))
                    throw new ArgumentException($"Input file not found: '{f}'.");
            }
        }

        if (opts.Command == "apply")
        {
            bool hasExistingDecisions = !string.IsNullOrWhiteSpace(opts.DecisionsFile) && File.Exists(opts.DecisionsFile);

            if (opts.ReviewFile is null)
            {
                string candidateInOutDir = Path.Combine(opts.OutDir, "review-words.tsv");
                string candidateNextToScript = Path.Combine(scriptDir, "review-words.tsv");
                string candidateNextToScriptWork = Path.Combine(scriptDir, "personal-work", "review-words.tsv");
                if (File.Exists(candidateInOutDir))
                    opts.ReviewFile = candidateInOutDir;
                else if (File.Exists(candidateNextToScriptWork))
                    opts.ReviewFile = candidateNextToScriptWork;
                else if (File.Exists(candidateNextToScript))
                    opts.ReviewFile = candidateNextToScript;
                else if (!hasExistingDecisions)
                    opts.ReviewFile = candidateInOutDir;
            }

            if (opts.ReviewFile is not null && !File.Exists(opts.ReviewFile) && !hasExistingDecisions)
                throw new ArgumentException($"Review TSV file not found: '{opts.ReviewFile}'. Run 'analyze' first.");

            opts.OutFile ??= Path.Combine(opts.OutDir, "cleaned-messages.jsonl");
        }

        return opts;
    }

    private static List<string> DiscoverInputJsonlFiles(string dir, string? excludedOutFullPath)
    {
        if (!Directory.Exists(dir)) return [];
        var result = new List<string>();
        foreach (string file in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            string full = Path.GetFullPath(file);
            if (excludedOutFullPath is not null && PathsEqual(full, excludedOutFullPath))
                continue;

            string fileName = Path.GetFileName(full);
            if (IsGeneratedCleanedFileName(fileName))
                continue;

            result.Add(full);
        }
        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return result;
    }

    private static bool IsGeneratedCleanedFileName(string fileName)
    {
        return fileName.Equals("cleaned-messages.jsonl", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("cleaned-", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith("-cleaned.jsonl", StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string a, string b)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            cmp);
    }

    private static int ParsePositiveInt(string flag, string raw)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < 1)
            throw new ArgumentException($"Option '{flag}' requires an integer >= 1, got '{raw}'.");
        return v;
    }

    private static double ParsePositiveDouble(string flag, string raw)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v) || v <= 0)
            throw new ArgumentException($"Option '{flag}' requires a number > 0, got '{raw}'.");
        return v;
    }

    private static double ParseNonNegativeDouble(string flag, string raw)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v) || v < 0)
            throw new ArgumentException($"Option '{flag}' requires a number >= 0, got '{raw}'.");
        return v;
    }

    private static string ResolveDataDir(string? explicitData, string? explicitRepo, string scriptDir)
    {
        static bool HasLexiconFiles(string dir) =>
            File.Exists(Path.Combine(dir, "words-en.js")) &&
            File.Exists(Path.Combine(dir, "words-ext-en.js")) &&
            File.Exists(Path.Combine(dir, "words-cs.js")) &&
            File.Exists(Path.Combine(dir, "words-ext-cs.js")) &&
            File.Exists(Path.Combine(dir, "bigrams-en.js")) &&
            File.Exists(Path.Combine(dir, "bigrams-cs.js"));

        if (!string.IsNullOrWhiteSpace(explicitData))
        {
            string full = Path.GetFullPath(explicitData);
            if (HasLexiconFiles(full)) return full;
            string subData = Path.Combine(full, "data");
            if (HasLexiconFiles(subData)) return subData;
            string subEngine = Path.Combine(full, "engine", "data");
            if (HasLexiconFiles(subEngine)) return subEngine;
            throw new DirectoryNotFoundException($"Directory '{full}' does not contain words-{{en,cs}}.js and bigrams-{{en,cs}}.js.");
        }

        if (!string.IsNullOrWhiteSpace(explicitRepo))
        {
            string full = Path.GetFullPath(explicitRepo);
            string engineData = Path.Combine(full, "engine", "data");
            if (HasLexiconFiles(engineData)) return engineData;
            string subData = Path.Combine(full, "data");
            if (HasLexiconFiles(subData)) return subData;
            if (HasLexiconFiles(full)) return full;
            throw new DirectoryNotFoundException($"Directory '{full}' does not contain engine/data/words-{{en,cs}}.js.");
        }

        // 1. Check bundled ./data/ or flat files sitting directly next to personal-typos.cs.
        string bundledData = Path.Combine(scriptDir, "data");
        if (HasLexiconFiles(bundledData)) return bundledData;
        if (HasLexiconFiles(scriptDir)) return scriptDir;

        // 2. Fall back to walking parent directories for engine/data/ inside phonekeeb.
        var probes = new List<string?>
        {
            scriptDir,
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory,
        };

        foreach (string? start in probes)
        {
            if (string.IsNullOrEmpty(start)) continue;
            DirectoryInfo? cur = new(Path.GetFullPath(start));
            while (cur is not null)
            {
                string engineData = Path.Combine(cur.FullName, "engine", "data");
                if (HasLexiconFiles(engineData))
                    return engineData;
                string localData = Path.Combine(cur.FullName, "data");
                if (HasLexiconFiles(localData))
                    return localData;
                cur = cur.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not find bundled ./data/ next to personal-typos.cs or engine/data/ in parent directories. Pass --data <dir> or --repo <path>.");
    }

    private static HashSet<string> DetectEnglishContextCsTailLeaks(
        List<SegmentedMessage> messages,
        PhonekeebLexicon lexicon)
    {
        var counts = new Dictionary<string, (int EnHits, int CsHits)>(StringComparer.Ordinal);
        foreach (var msg in messages)
        {
            var flat = FlattenMessageTokens(msg);
            if (flat.Count == 0) continue;
            double[] csPost = lexicon.ComputeTokenCsPosteriors(flat);
            for (int i = 0; i < flat.Count; i++)
            {
                string w = flat[i];
                if (!lexicon.IsDeepAsciiCsTailOnly(w)) continue;

                // Evaluate surrounding tokens without w itself so w's tiny CS
                // probability does not bias its own context language check.
                double neighborCsSum = 0;
                int neighborCount = 0;
                for (int j = Math.Max(0, i - 4); j <= Math.Min(flat.Count - 1, i + 4); j++)
                {
                    if (j == i) continue;
                    neighborCsSum += csPost[j];
                    neighborCount++;
                }
                if (neighborCount == 0) continue;
                double meanNeighborCs = neighborCsSum / neighborCount;
                var cur = counts.GetValueOrDefault(w);
                if (meanNeighborCs <= 0.40) cur.EnHits++;
                else if (meanNeighborCs >= 0.60) cur.CsHits++;
                counts[w] = cur;
            }
        }

        var leaks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (word, (enHits, csHits)) in counts)
        {
            if (enHits > 0 && enHits >= csHits)
                leaks.Add(word);
        }
        return leaks;
    }

    private static List<string> FlattenMessageTokens(SegmentedMessage msg)
    {
        int total = 0;
        foreach (var seg in msg.Segments) total += seg.Count;
        var list = new List<string>(total);
        foreach (var seg in msg.Segments)
        {
            foreach (var tok in seg) list.Add(tok.Lower);
        }
        return list;
    }

    private static int RunAnalyze(
        CliOptions opts,
        PhonekeebLexicon lexicon,
        List<SegmentedMessage> messages,
        HashSet<string> englishContextTailOov,
        CorpusLoadStats loadStats)
    {
        Dictionary<string, ReviewRecord> remembered = (!string.IsNullOrWhiteSpace(opts.DecisionsFile) && File.Exists(opts.DecisionsFile))
            ? ParseReviewRecords(opts.DecisionsFile)
            : new Dictionary<string, ReviewRecord>(StringComparer.Ordinal);

        var userKnownCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var oovByWord = new Dictionary<string, OovAccumulator>(StringComparer.Ordinal);

        long totalWordTokens = 0;
        long knownEnCsTokens = 0;
        long strippedCsMappedTokens = 0;
        long strippedEnAposTokens = 0;
        long oovTokenOccurrences = 0;

        foreach (var msg in messages)
        {
            var flat = FlattenMessageTokens(msg);
            if (flat.Count == 0) continue;

            double[] csPost = lexicon.ComputeTokenCsPosteriors(flat);
            bool unaccentedCsMsg = IsUnaccentedCzechMessage(msg, flat, csPost, lexicon);
            int? utcDay = msg.Source.HasTimestamp
                ? (int)Math.Floor(msg.Source.TsSeconds / 86400.0)
                : null;

            int flatIdx = 0;
            for (int sIdx = 0; sIdx < msg.Segments.Count; sIdx++)
            {
                var seg = msg.Segments[sIdx];
                bool nextIsPlaceholder = (sIdx + 1 < msg.Segments.Count)
                    ? msg.Segments[sIdx + 1][0].BrokeBeforePlaceholder
                    : msg.EndedBeforePlaceholder;

                // Disambiguate Czech variants on the segment so stripped tokens
                // credit their true accented target (for example "dobře" vs "dobré").
                string[] restoredSeg = lexicon.RestoreSegment(
                    seg,
                    csPost.AsSpan(flatIdx, seg.Count),
                    unaccentedCsMsg,
                    nextIsPlaceholder,
                    englishContextTailOov,
                    customKeepWords: null);

                for (int i = 0; i < seg.Count; i++)
                {
                    string raw = seg[i].Lower;
                    double pCs = csPost[flatIdx + i];
                    totalWordTokens++;

                    if (!englishContextTailOov.Contains(raw))
                    {
                        if (lexicon.IsUnambiguousStrippedCzech(raw, pCs))
                        {
                            strippedCsMappedTokens++;
                            string target = restoredSeg[i];
                            userKnownCounts[target] = userKnownCounts.GetValueOrDefault(target) + 1;
                            continue;
                        }

                        if (lexicon.TryRestoreUnambiguousEnContraction(raw, pCs, out string enContraction))
                        {
                            strippedEnAposTokens++;
                            knownEnCsTokens++;
                            userKnownCounts[enContraction] = userKnownCounts.GetValueOrDefault(enContraction) + 1;
                            continue;
                        }

                        if (lexicon.IsKnownWord(raw))
                        {
                            knownEnCsTokens++;
                            string target = restoredSeg[i];
                            userKnownCounts[target] = userKnownCounts.GetValueOrDefault(target) + 1;
                            continue;
                        }
                    }

                    oovTokenOccurrences++;
                    if (!oovByWord.TryGetValue(raw, out var acc))
                    {
                        acc = new OovAccumulator { Word = raw };
                        oovByWord[raw] = acc;
                    }
                    var (snippet, snippetLen) = BuildSanitizedSnippet(flat, flatIdx + i);
                    acc.AddOccurrence(msg.Source.Src, msg.Source.IsAiSource, utcDay, snippet, snippetLen);
                }

                flatIdx += seg.Count;
            }
        }

        // Credit already-decided KEEP words and MAP/REPLACE targets into known
        // user frequency counts so neighbor-dominance ratios on new typos account
        // for personal vocabulary you already approved in earlier runs.
        foreach (var (remWord, remRec) in remembered)
        {
            if (!oovByWord.TryGetValue(remWord, out var remAcc)) continue;
            if (remRec.Decision.Kind == ReviewDecisionKind.Keep)
            {
                userKnownCounts[remWord] = userKnownCounts.GetValueOrDefault(remWord) + remAcc.Count;
            }
            else if (remRec.Decision.Kind == ReviewDecisionKind.Map)
            {
                foreach (string tgt in remRec.Decision.MapTargets)
                {
                    string lowTgt = tgt.ToLowerInvariant();
                    userKnownCounts[lowTgt] = userKnownCounts.GetValueOrDefault(lowTgt) + remAcc.Count;
                }
            }
        }

        var matcher = TypoMatcher.Build(lexicon, userKnownCounts);

        long autoDroppedLowFreqTypes = 0;
        long autoDroppedLowFreqTokens = 0;
        long autoDroppedDominatedTypes = 0;
        long autoDroppedDominatedTokens = 0;
        long rememberedMatchedTypes = 0;
        long rememberedMatchedTokens = 0;

        var keepRows = new List<(OovAccumulator Acc, double WeightedScore, string Hint)>();
        var dropRows = new List<(OovAccumulator Acc, string Hint)>();

        foreach (var acc in oovByWord.Values)
        {
            // Never re-ask about words already present in persistent decisions.tsv.
            if (remembered.ContainsKey(acc.Word))
            {
                rememberedMatchedTypes++;
                rememberedMatchedTokens += acc.Count;
                continue;
            }

            int days = acc.UtcDays.Count;
            bool meetsRecurrence = acc.Count >= opts.MinCount && days >= opts.MinDays;
            if (!meetsRecurrence)
            {
                autoDroppedLowFreqTypes++;
                autoDroppedLowFreqTokens += acc.Count;
                continue;
            }

            var match = matcher.FindBestNeighbor(acc.Word);
            double dominanceRatio = match.Target is not null && acc.Count > 0
                ? (double)match.TargetUserCount / acc.Count
                : 0.0;

            // Low-count slips (< --joke-count, default 15) dominated >= 20x by a
            // frequently typed known word are dropped automatically. High-count
            // (>= 15) 1-edit neighbors stay in review-words.tsv in case they are
            // intentional inside jokes.
            if (acc.Count < opts.JokeCount && match.Target is not null && dominanceRatio >= opts.AutoDropRatio)
            {
                autoDroppedDominatedTypes++;
                autoDroppedDominatedTokens += acc.Count;
                continue;
            }

            if (match.Target is not null && dominanceRatio >= opts.DropHintRatio)
            {
                string editTag = TypoMatcher.FormatEditKind(match.Kind);
                string hint = $"LIKELY_TYPO:{match.Target}({match.TargetUserCount}x,{editTag})";
                dropRows.Add((acc, hint));
            }
            else
            {
                string hint = BuildKeepHint(acc, match);
                double weighted = acc.ChatCount + opts.AiWeight * acc.AiCount;
                keepRows.Add((acc, weighted, hint));
            }
        }

        keepRows.Sort((a, b) =>
        {
            int cmp = b.WeightedScore.CompareTo(a.WeightedScore);
            if (cmp != 0) return cmp;
            cmp = b.Acc.Count.CompareTo(a.Acc.Count);
            if (cmp != 0) return cmp;
            cmp = b.Acc.UtcDays.Count.CompareTo(a.Acc.UtcDays.Count);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Acc.Word, b.Acc.Word);
        });

        dropRows.Sort((a, b) =>
        {
            int cmp = b.Acc.Count.CompareTo(a.Acc.Count);
            if (cmp != 0) return cmp;
            cmp = b.Acc.UtcDays.Count.CompareTo(a.Acc.UtcDays.Count);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Acc.Word, b.Acc.Word);
        });

        string reviewPath = opts.OutFile ?? Path.Combine(opts.OutDir, "review-words.tsv");
        string? reviewDir = Path.GetDirectoryName(Path.GetFullPath(reviewPath));
        if (!string.IsNullOrEmpty(reviewDir))
            Directory.CreateDirectory(reviewDir);

        WriteReviewTsv(reviewPath, keepRows, dropRows);
        string preloadJsPath = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(reviewPath)) ?? Directory.GetCurrentDirectory(),
            "review-words.data.js");
        WriteReviewPreloadJs(preloadJsPath, reviewPath, keepRows.Count + dropRows.Count, remembered.Count);

        // Print strictly aggregate numeric statistics to stdout (never user text,
        // sample snippets, or OOV words).
        long coveredTokens = knownEnCsTokens + strippedCsMappedTokens;
        double knownPct = totalWordTokens > 0 ? 100.0 * knownEnCsTokens / totalWordTokens : 0.0;
        double strippedPct = totalWordTokens > 0 ? 100.0 * strippedCsMappedTokens / totalWordTokens : 0.0;
        double totalCovPct = totalWordTokens > 0 ? 100.0 * coveredTokens / totalWordTokens : 0.0;
        long autoDroppedTypes = autoDroppedLowFreqTypes + autoDroppedDominatedTypes;
        long autoDroppedTokens = autoDroppedLowFreqTokens + autoDroppedDominatedTokens;

        string modeNote = opts.AutoDiscoveredInputs ? " (auto-discovered next to script)" : "";
        Console.WriteLine("=== personal-typos analyze summary ===");
        Console.WriteLine($"Input files: {opts.InputFiles.Count}{modeNote}");
        Console.WriteLine($"JSONL lines read: {loadStats.LinesRead} (skipped empty/invalid: {loadStats.LinesSkipped})");
        Console.WriteLine($"Self-corrections (*word / word*) applied: {loadStats.CorrectionsApplied}");
        Console.WriteLine($"Kept messages: {messages.Count} (chat: {loadStats.ChatMessages}, ai: {loadStats.AiMessages})");
        foreach (var (src, cnt) in loadStats.MessagesBySource.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            string tag = CorpusReader.IsAiSource(src) ? $"ai, weight={opts.AiWeight.ToString("0.##", CultureInfo.InvariantCulture)}" : "chat, weight=1";
            Console.WriteLine($"  source {src}: {cnt} messages ({tag})");
        }
        Console.WriteLine($"Inline/fenced code spans stripped: {loadStats.CodeSpansStripped}");
        Console.WriteLine($"Technical/code tokens stripped: {loadStats.TechTokensStripped}");
        Console.WriteLine($"Total word tokens: {totalWordTokens}");
        Console.WriteLine($"Known EN/CS tokens: {knownEnCsTokens} ({knownPct.ToString("0.00", CultureInfo.InvariantCulture)}%, includes {strippedEnAposTokens} restored EN contractions)");
        Console.WriteLine($"Unambiguous stripped-CS tokens mapped: {strippedCsMappedTokens} ({strippedPct.ToString("0.00", CultureInfo.InvariantCulture)}%)");
        Console.WriteLine($"Combined known + stripped-CS coverage: {coveredTokens} ({totalCovPct.ToString("0.00", CultureInfo.InvariantCulture)}%)");
        Console.WriteLine($"OOV tokens: {oovTokenOccurrences} across {oovByWord.Count} distinct words");
        if (remembered.Count > 0)
        {
            Console.WriteLine($"Remembered decisions loaded: {remembered.Count} (matched in corpus: {rememberedMatchedTypes} types / {rememberedMatchedTokens} tokens)");
        }
        Console.WriteLine($"Auto-dropped rare/dominated OOV words: {autoDroppedTypes} types / {autoDroppedTokens} tokens (below min-count/days: {autoDroppedLowFreqTypes}, >= {opts.AutoDropRatio.ToString("0.#", CultureInfo.InvariantCulture)}x dominated slips: {autoDroppedDominatedTypes})");
        Console.WriteLine($"Review candidates written: {keepRows.Count + dropRows.Count} rows (KEEP: {keepRows.Count}, DROP: {dropRows.Count})");
        Console.WriteLine($"Review file: {reviewPath}");
        Console.WriteLine($"HTML viewer preload: {preloadJsPath}");

        return 0;
    }

    private static string BuildKeepHint(OovAccumulator acc, NeighborMatch match)
    {
        bool aiOnly = acc.ChatCount == 0 && acc.AiCount > 0;
        if (TypoMatcher.IsChatAbbreviation(acc.Word))
        {
            return aiOnly ? "CHAT_ABBREV,AI_ONLY" : "CHAT_ABBREV";
        }
        if (match.Target is not null)
        {
            string editTag = TypoMatcher.FormatEditKind(match.Kind);
            string baseHint = $"NEAR:{match.Target}({match.TargetUserCount}x,{editTag})";
            return aiOnly ? $"{baseHint},AI_ONLY" : baseHint;
        }
        if (HasRepeatedLetterRun(acc.Word))
        {
            return aiOnly ? "EXPRESSIVE_REPEAT,AI_ONLY" : "EXPRESSIVE_REPEAT";
        }
        return aiOnly ? "CUSTOM_AI_ONLY" : "SLANG_OR_CUSTOM";
    }

    private static bool HasRepeatedLetterRun(string word)
    {
        if (word.Length < 3) return false;
        for (int i = 2; i < word.Length; i++)
        {
            if (word[i] == word[i - 1] && word[i - 1] == word[i - 2])
                return true;
        }
        return word.Length >= 4 && word[^1] == word[^2] && "aeiouyáéíóúůý".Contains(word[^1]);
    }

    private static (string Snippet, int WordCount) BuildSanitizedSnippet(List<string> flatTokens, int index)
    {
        // Build a 4-to-6-word window around index from already-sanitized word tokens.
        int start = Math.Max(0, index - 2);
        int end = Math.Min(flatTokens.Count, start + 5);
        if (end - start < 4 && start > 0)
            start = Math.Max(0, end - 5);

        int count = end - start;
        if (count <= 0) return ("", 0);

        var sb = new StringBuilder(count * 8);
        for (int i = start; i < end; i++)
        {
            if (i > start) sb.Append(' ');
            sb.Append(flatTokens[i]);
        }
        return (sb.ToString(), count);
    }

    private static void WriteReviewTsv(
        string path,
        List<(OovAccumulator Acc, double WeightedScore, string Hint)> keepRows,
        List<(OovAccumulator Acc, string Hint)> dropRows)
    {
        using var sw = new StreamWriter(path, append: false, Utf8NoBom);
        sw.NewLine = "\n";
        sw.WriteLine("# Personal vocabulary and typo review table (generated by personal-typos.cs).");
        sw.WriteLine("# Edit the first column (action) and save before running the 'apply' subcommand:");
        sw.WriteLine("#   KEEP            : enroll this word as legitimate personal vocabulary (pinned in PersonalModel).");
        sw.WriteLine("#   DROP            : discard this typo and insert a segment break so adjacent words form zero false bigrams.");
        sw.WriteLine("#                     (Deleting a line has the same effect as DROP.)");
        sw.WriteLine("#   REPLACE:<word>  : replace occurrences of this word with <word> (MAP:<word> is also accepted).");
        sw.WriteLine("action\tword\tcount\tdays\tsources\thint\tsample");

        if (keepRows.Count > 0)
        {
            sw.WriteLine("# --- KEEP candidates (slang, chat abbreviations, nicknames, custom terms, jokes) ---");
            foreach (var (acc, _, hint) in keepRows)
            {
                WriteReviewRow(sw, "KEEP", acc, hint);
            }
        }

        if (dropRows.Count > 0)
        {
            sw.WriteLine("# --- DROP candidates (likely typos with >= 15x dominant 1-edit or QWERTY neighbor) ---");
            foreach (var (acc, hint) in dropRows)
            {
                WriteReviewRow(sw, "DROP", acc, hint);
            }
        }
    }

    private static void WriteReviewRow(StreamWriter sw, string action, OovAccumulator acc, string hint)
    {
        string sources = string.Join(
            ',',
            acc.Sources
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}:{kv.Value}"));
        string safeSample = acc.Sample.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        sw.Write(action);
        sw.Write('\t');
        sw.Write(acc.Word);
        sw.Write('\t');
        sw.Write(acc.Count.ToString(CultureInfo.InvariantCulture));
        sw.Write('\t');
        sw.Write(acc.UtcDays.Count.ToString(CultureInfo.InvariantCulture));
        sw.Write('\t');
        sw.Write(sources);
        sw.Write('\t');
        sw.Write(hint);
        sw.Write('\t');
        sw.WriteLine(safeSample);
    }

    // Emit a plain classic-script JS wrapper next to review-words.tsv so
    // review-table.html and review-cards.html can preload the table directly over
    // file:// URLs without hitting browser fetch() CORS restrictions.
    // Keep `window.__REVIEW_TSV__ = "` on line 1 so existing prefix assertions hold.
    private static void WriteReviewPreloadJs(string jsPath, string tsvPath, int newCount, int rememberedCount)
    {
        string rawTsv = File.ReadAllText(tsvPath, Encoding.UTF8);
        using var fs = new FileStream(jsPath, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write("window.__REVIEW_TSV__ = "u8);
        using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStringValue(rawTsv);
        }
        fs.Write(";\nwindow.__REVIEW_META__ = "u8);
        using (var metaWriter = new Utf8JsonWriter(fs))
        {
            metaWriter.WriteStartObject();
            metaWriter.WriteNumber("newCount", newCount);
            metaWriter.WriteNumber("rememberedCount", rememberedCount);
            metaWriter.WriteEndObject();
        }
        fs.Write(";\n"u8);
    }

    private static bool IsUnaccentedCzechMessage(
        SegmentedMessage msg,
        List<string> flat,
        double[] csPost,
        PhonekeebLexicon lexicon)
    {
        int accentedCs = 0;
        int strippedCs = 0;
        for (int s = 0; s < msg.Segments.Count; s++)
        {
            foreach (var tok in msg.Segments[s])
            {
                if (tok.HadCsDiacritics) accentedCs++;
            }
        }
        for (int i = 0; i < flat.Count; i++)
        {
            if (lexicon.IsUnambiguousStrippedCzech(flat[i], csPost[i]))
                strippedCs++;
        }
        return accentedCs == 0 || strippedCs >= 2 * accentedCs;
    }

    private static int RunApply(
        CliOptions opts,
        PhonekeebLexicon lexicon,
        List<SegmentedMessage> messages,
        HashSet<string> englishContextTailOov,
        CorpusLoadStats loadStats)
    {
        var mergedRecords = new Dictionary<string, ReviewRecord>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(opts.DecisionsFile) && File.Exists(opts.DecisionsFile))
        {
            foreach (var (k, rec) in ParseReviewRecords(opts.DecisionsFile))
                mergedRecords[k] = rec;
        }
        if (!string.IsNullOrWhiteSpace(opts.ReviewFile) && File.Exists(opts.ReviewFile))
        {
            foreach (var (k, rec) in ParseReviewRecords(opts.ReviewFile))
                mergedRecords[k] = rec;
        }

        var decisions = new Dictionary<string, ReviewDecision>(mergedRecords.Count, StringComparer.Ordinal);
        var keepCasedByLower = new Dictionary<string, string>(StringComparer.Ordinal);
        var customKeepWords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (word, rec) in mergedRecords)
        {
            var dec = rec.Decision;
            decisions[word] = dec;
            if (dec.Kind == ReviewDecisionKind.Keep)
            {
                string pinnedWord = dec.PreferredCase ?? word;
                keepCasedByLower[word] = pinnedWord;
                customKeepWords.Add(pinnedWord);
                customKeepWords.Add(word);
            }
            else if (dec.Kind == ReviewDecisionKind.Map)
            {
                foreach (string tgt in dec.MapTargets)
                {
                    string lowTgt = tgt.ToLowerInvariant();
                    if (!lexicon.IsKnownWord(lowTgt) && HygieneTokenizer.IsValidPersonalWord(tgt))
                        customKeepWords.Add(tgt);
                }
            }
        }

        string outPath = Path.GetFullPath(opts.OutFile!);
        string? outDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string approvedPath = opts.ApprovedOutFile is not null
            ? Path.GetFullPath(opts.ApprovedOutFile)
            : Path.Combine(outDir ?? Directory.GetCurrentDirectory(), "approved-words.json");
        string? approvedDir = Path.GetDirectoryName(approvedPath);
        if (!string.IsNullOrEmpty(approvedDir))
            Directory.CreateDirectory(approvedDir);

        var approvedStats = new Dictionary<string, OovAccumulator>(StringComparer.Ordinal);
        foreach (var (word, rec) in mergedRecords)
        {
            if (rec.Decision.Kind == ReviewDecisionKind.Keep)
            {
                string pinnedWord = keepCasedByLower[word];
                approvedStats[pinnedWord] = new OovAccumulator { Word = pinnedWord };
            }
            else if (rec.Decision.Kind == ReviewDecisionKind.Map)
            {
                foreach (string tgt in rec.Decision.MapTargets)
                {
                    string lowTgt = tgt.ToLowerInvariant();
                    if (!lexicon.IsKnownWord(lowTgt) && HygieneTokenizer.IsValidPersonalWord(tgt) && !approvedStats.ContainsKey(tgt))
                        approvedStats[tgt] = new OovAccumulator { Word = tgt };
                }
            }
        }

        var decidedCorpusStats = new Dictionary<string, OovAccumulator>(mergedRecords.Count, StringComparer.Ordinal);

        long messagesEmitted = 0;
        long emptyMessagesSkipped = 0;
        long segmentsEmitted = 0;
        long tokensEmitted = 0;
        long mapReplacements = 0;
        long typosDropped = 0;
        long diacriticsRestored = 0;
        var langCounts = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["en"] = 0,
            ["cs"] = 0,
            ["mixed"] = 0,
        };

        using (var outStream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            var jsonOpts = new JsonWriterOptions
            {
                Indented = false,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };

            foreach (var msg in messages)
            {
                var flatBefore = FlattenMessageTokens(msg);
                if (flatBefore.Count == 0)
                {
                    emptyMessagesSkipped++;
                    continue;
                }

                double[] csPostBefore = lexicon.ComputeTokenCsPosteriors(flatBefore);
                bool unaccentedCsMsg = IsUnaccentedCzechMessage(msg, flatBefore, csPostBefore, lexicon);
                int? utcDay = msg.Source.HasTimestamp
                    ? (int)Math.Floor(msg.Source.TsSeconds / 86400.0)
                    : null;

                // Step 1: Apply KEEP, DROP / unapproved-OOV removal (inserting
                // segment breaks on every dropped word), and MAP:<target> overrides.
                var filteredSegments = new List<(List<RawSpanToken> Tokens, bool NextIsPlaceholder)>();
                int flatCursor = 0;

                for (int sIdx = 0; sIdx < msg.Segments.Count; sIdx++)
                {
                    var rawSeg = msg.Segments[sIdx];
                    bool segEndPlaceholder = (sIdx + 1 < msg.Segments.Count)
                        ? msg.Segments[sIdx + 1][0].BrokeBeforePlaceholder
                        : msg.EndedBeforePlaceholder;

                    var curSubSeg = new List<RawSpanToken>(rawSeg.Count);

                    for (int i = 0; i < rawSeg.Count; i++)
                    {
                        var tok = rawSeg[i];
                        string w = tok.Lower;
                        double pCs = csPostBefore[flatCursor + i];

                        if (decisions.TryGetValue(w, out var dec))
                        {
                            if (!string.IsNullOrWhiteSpace(opts.DecisionsFile))
                            {
                                if (!decidedCorpusStats.TryGetValue(w, out var decAcc))
                                {
                                    decAcc = new OovAccumulator { Word = w };
                                    decidedCorpusStats[w] = decAcc;
                                }
                                var (snip, snipLen) = BuildSanitizedSnippet(flatBefore, flatCursor + i);
                                decAcc.AddOccurrence(msg.Source.Src, msg.Source.IsAiSource, utcDay, snip, snipLen);
                            }

                            if (dec.Kind == ReviewDecisionKind.Drop)
                            {
                                typosDropped++;
                                if (curSubSeg.Count > 0)
                                {
                                    filteredSegments.Add((curSubSeg, false));
                                    curSubSeg = [];
                                }
                                continue;
                            }

                            if (dec.Kind == ReviewDecisionKind.Map)
                            {
                                mapReplacements++;
                                foreach (string tgt in dec.MapTargets)
                                {
                                    bool tgtHasCs = PhonekeebLexicon.ContainsCzechDiacritics(tgt);
                                    curSubSeg.Add(new RawSpanToken(tgt, tgtHasCs, false));
                                    if (approvedStats.TryGetValue(tgt, out var mapAcc))
                                        mapAcc.AddOccurrence(msg.Source.Src, msg.Source.IsAiSource, utcDay, "", 0);
                                }
                                continue;
                            }

                            // ReviewDecisionKind.Keep
                            curSubSeg.Add(tok);
                            string keepKey = keepCasedByLower.GetValueOrDefault(w, w);
                            if (approvedStats.TryGetValue(keepKey, out var keepAcc))
                                keepAcc.AddOccurrence(msg.Source.Src, msg.Source.IsAiSource, utcDay, "", 0);
                            continue;
                        }

                        // Not listed in review-words.tsv (either known/stripped word,
                        // deleted review row, or auto-dropped rare slip).
                        bool isKnownOrStripped = !englishContextTailOov.Contains(w) && (
                            lexicon.IsUnambiguousStrippedCzech(w, pCs) ||
                            lexicon.TryRestoreUnambiguousEnContraction(w, pCs, out _) ||
                            lexicon.IsKnownWord(w));

                        if (!isKnownOrStripped)
                        {
                            typosDropped++;
                            if (curSubSeg.Count > 0)
                            {
                                filteredSegments.Add((curSubSeg, false));
                                curSubSeg = [];
                            }
                            continue;
                        }

                        curSubSeg.Add(tok);
                    }

                    if (curSubSeg.Count > 0)
                    {
                        filteredSegments.Add((curSubSeg, segEndPlaceholder));
                    }

                    flatCursor += rawSeg.Count;
                }

                if (filteredSegments.Count == 0)
                {
                    emptyMessagesSkipped++;
                    continue;
                }

                // Step 2: Recompute token language posteriors on the surviving tokens
                // and run segment-level Czech diacritic and EN contraction restoration.
                var survivingFlat = new List<string>();
                foreach (var (segTokens, _) in filteredSegments)
                {
                    foreach (var t in segTokens) survivingFlat.Add(t.Lower.ToLowerInvariant());
                }
                double[] csPost = lexicon.ComputeTokenCsPosteriors(survivingFlat);

                var finalSegments = new List<string[]>(filteredSegments.Count);
                int postOffset = 0;
                foreach (var (segTokens, nextIsPlaceholder) in filteredSegments)
                {
                    var spanPost = csPost.AsSpan(postOffset, segTokens.Count);
                    string[] restored = lexicon.RestoreSegment(
                        segTokens,
                        spanPost,
                        unaccentedCsMsg,
                        nextIsPlaceholder,
                        englishContextTailOov,
                        customKeepWords);

                    for (int i = 0; i < restored.Length; i++)
                    {
                        string before = segTokens[i].Lower;
                        if (restored[i] == before &&
                            !customKeepWords.Contains(before) &&
                            lexicon.TryRestoreUnambiguousEnContraction(before, spanPost[i], out string enFixed))
                        {
                            restored[i] = enFixed;
                        }
                        if (!string.Equals(restored[i], before, StringComparison.Ordinal) &&
                            PhonekeebLexicon.ContainsCzechDiacritics(restored[i]))
                        {
                            diacriticsRestored++;
                        }
                    }

                    finalSegments.Add(restored);
                    segmentsEmitted++;
                    tokensEmitted += restored.Length;
                    postOffset += segTokens.Count;
                }

                string lang = lexicon.ClassifyMessageLanguage(finalSegments, csPost, customKeepWords);
                langCounts[lang] = langCounts.GetValueOrDefault(lang) + 1;

                using (var writer = new Utf8JsonWriter(outStream, jsonOpts))
                {
                    writer.WriteStartObject();
                    if (msg.Source.HasTimestamp)
                    {
                        if (!msg.Source.TimestampWasFloat &&
                            msg.Source.TsSeconds == Math.Truncate(msg.Source.TsSeconds) &&
                            msg.Source.TsSeconds is >= long.MinValue and <= long.MaxValue)
                        {
                            writer.WriteNumber("ts", (long)msg.Source.TsSeconds);
                        }
                        else
                        {
                            writer.WriteNumber("ts", msg.Source.TsSeconds);
                        }
                    }
                    else
                    {
                        writer.WriteNull("ts");
                    }

                    writer.WriteString("src", msg.Source.Src);
                    writer.WriteString("kind", msg.Source.IsAiSource ? "ai" : "chat");
                    writer.WriteNumber("weight", msg.Source.IsAiSource ? opts.AiWeight : 1.0);
                    writer.WriteString("lang", lang);

                    writer.WritePropertyName("segments");
                    writer.WriteStartArray();
                    foreach (string[] seg in finalSegments)
                    {
                        writer.WriteStartArray();
                        foreach (string tok in seg) writer.WriteStringValue(tok);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                outStream.WriteByte((byte)'\n');
                messagesEmitted++;
            }
        }

        WriteApprovedWordsJson(approvedPath, approvedStats.Values, opts.AiWeight);

        if (!string.IsNullOrWhiteSpace(opts.DecisionsFile))
        {
            string fullDecisionsPath = Path.GetFullPath(opts.DecisionsFile);
            string? decDir = Path.GetDirectoryName(fullDecisionsPath);
            if (!string.IsNullOrEmpty(decDir))
                Directory.CreateDirectory(decDir);
            WriteDecisionsTsv(fullDecisionsPath, mergedRecords, decidedCorpusStats);
        }

        string modeNote = opts.AutoDiscoveredInputs ? " (auto-discovered next to script)" : "";
        int enrolledWords = approvedStats.Values.Count(a => a.Count > 0 && HygieneTokenizer.IsValidPersonalWord(a.Word));
        Console.WriteLine("=== personal-typos apply summary ===");
        Console.WriteLine($"Input files: {opts.InputFiles.Count}{modeNote}");
        Console.WriteLine($"Review decisions loaded: {decisions.Count}");
        if (!string.IsNullOrWhiteSpace(opts.DecisionsFile))
        {
            Console.WriteLine($"Persistent decisions saved: {Path.GetFullPath(opts.DecisionsFile)} ({mergedRecords.Count} words)");
        }
        Console.WriteLine($"Self-corrections (*word / word*) applied: {loadStats.CorrectionsApplied}");
        Console.WriteLine($"MAP:<target> replacements applied: {mapReplacements}");
        Console.WriteLine($"OOV/DROP typos removed (with segment breaks): {typosDropped}");
        Console.WriteLine($"Stripped-Czech tokens restored with diacritics: {diacriticsRestored}");
        Console.WriteLine($"Cleaned messages emitted: {messagesEmitted} (empty skipped: {emptyMessagesSkipped})");
        Console.WriteLine($"  lang en: {langCounts["en"]}, cs: {langCounts["cs"]}, mixed: {langCounts["mixed"]}");
        Console.WriteLine($"Contiguous segments emitted: {segmentsEmitted} ({tokensEmitted} tokens)");
        Console.WriteLine($"Approved custom words emitted: {enrolledWords}");
        Console.WriteLine($"Cleaned corpus: {outPath}");
        Console.WriteLine($"Approved words: {approvedPath}");

        return 0;
    }

    private static Dictionary<string, ReviewRecord> ParseReviewRecords(string path)
    {
        var map = new Dictionary<string, ReviewRecord>(StringComparer.Ordinal);
        int lineNo = 0;
        foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith('#')) continue;

            string[] cols = rawLine.Split('\t');
            if (cols.Length < 2) continue;
            string actionRaw = cols[0].Trim();
            string rawWord = cols[1].Trim().Normalize(NormalizationForm.FormC);
            string word = rawWord.ToLowerInvariant();
            if (actionRaw.Equals("action", StringComparison.OrdinalIgnoreCase) && word == "word")
                continue;
            if (word.Length == 0) continue;

            int count = cols.Length > 2 && int.TryParse(cols[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) ? c : 0;
            int days = cols.Length > 3 && int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) ? d : 0;
            string sources = cols.Length > 4 ? cols[4].Trim() : "";
            string hint = cols.Length > 5 ? cols[5].Trim() : "";
            string sample = cols.Length > 6 ? cols[6].Trim() : "";

            ReviewDecision dec;
            if (actionRaw.Equals("KEEP", StringComparison.OrdinalIgnoreCase))
            {
                string? prefCase = !string.Equals(rawWord, word, StringComparison.Ordinal) && HygieneTokenizer.IsValidPersonalWord(rawWord)
                    ? rawWord
                    : null;
                dec = new ReviewDecision(ReviewDecisionKind.Keep, [], prefCase);
            }
            else if (actionRaw.Equals("DROP", StringComparison.OrdinalIgnoreCase))
            {
                dec = new ReviewDecision(ReviewDecisionKind.Drop, []);
            }
            else if (actionRaw.StartsWith("MAP:", StringComparison.OrdinalIgnoreCase) ||
                     actionRaw.StartsWith("REPLACE:", StringComparison.OrdinalIgnoreCase))
            {
                int colonIdx = actionRaw.IndexOf(':');
                string targetPart = actionRaw[(colonIdx + 1)..].Trim().Normalize(NormalizationForm.FormC).Replace('\u2019', '\'');
                string[] targets = targetPart
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                dec = targets.Length == 0
                    ? new ReviewDecision(ReviewDecisionKind.Drop, [])
                    : new ReviewDecision(ReviewDecisionKind.Map, targets);
            }
            else
            {
                throw new FormatException(
                    $"Invalid action '{actionRaw}' on line {lineNo} of '{path}'. Expected KEEP, DROP, REPLACE:<target>, or MAP:<target>.");
            }

            string displayWord = dec.PreferredCase ?? word;
            map[word] = new ReviewRecord(dec, displayWord, count, days, sources, hint, sample);
        }
        return map;
    }

    private static void WriteDecisionsTsv(
        string path,
        Dictionary<string, ReviewRecord> records,
        Dictionary<string, OovAccumulator> seenStats)
    {
        var rows = new List<(string Key, ReviewRecord Rec, int EffectiveCount)>(records.Count);
        foreach (var (key, rec) in records)
        {
            int cnt = seenStats.TryGetValue(key, out var acc) ? acc.Count : rec.Count;
            rows.Add((key, rec, cnt));
        }

        rows.Sort((a, b) =>
        {
            bool aDrop = a.Rec.Decision.Kind == ReviewDecisionKind.Drop;
            bool bDrop = b.Rec.Decision.Kind == ReviewDecisionKind.Drop;
            if (aDrop != bDrop) return aDrop ? 1 : -1;
            int cmp = b.EffectiveCount.CompareTo(a.EffectiveCount);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Key, b.Key);
        });

        using var sw = new StreamWriter(path, append: false, Utf8NoBom);
        sw.NewLine = "\n";
        sw.WriteLine("# Persistent personal vocabulary and typo decisions (remembered across runs).");
        sw.WriteLine("# Words listed here are applied automatically and will not be asked again.");
        sw.WriteLine("# Actions: KEEP | DROP | REPLACE:<target> (or MAP:<target>).");
        sw.WriteLine("action\tword\tcount\tdays\tsources\thint\tsample");

        bool wroteKeepHeader = false;
        bool wroteDropHeader = false;

        foreach (var (key, rec, _) in rows)
        {
            var dec = rec.Decision;
            if (dec.Kind == ReviewDecisionKind.Drop)
            {
                if (!wroteDropHeader)
                {
                    sw.WriteLine("# --- DROP decisions ---");
                    wroteDropHeader = true;
                }
            }
            else if (!wroteKeepHeader)
            {
                sw.WriteLine("# --- KEEP and REPLACE/MAP decisions ---");
                wroteKeepHeader = true;
            }

            string actionStr = dec.Kind switch
            {
                ReviewDecisionKind.Keep => "KEEP",
                ReviewDecisionKind.Drop => "DROP",
                ReviewDecisionKind.Map => "MAP:" + string.Join(' ', dec.MapTargets),
                _ => "DROP",
            };

            if (seenStats.TryGetValue(key, out var acc) && acc.Count > 0)
            {
                string sources = string.Join(
                    ',',
                    acc.Sources
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => $"{kv.Key}:{kv.Value}"));
                string sample = !string.IsNullOrEmpty(acc.Sample) ? acc.Sample : rec.Sample;
                string safeSample = sample.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                sw.WriteLine($"{actionStr}\t{rec.DisplayWord}\t{acc.Count.ToString(CultureInfo.InvariantCulture)}\t{acc.UtcDays.Count.ToString(CultureInfo.InvariantCulture)}\t{sources}\t{rec.Hint}\t{safeSample}");
            }
            else
            {
                string safeSample = rec.Sample.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                sw.WriteLine($"{actionStr}\t{rec.DisplayWord}\t{rec.Count.ToString(CultureInfo.InvariantCulture)}\t{rec.Days.ToString(CultureInfo.InvariantCulture)}\t{rec.Sources}\t{rec.Hint}\t{safeSample}");
            }
        }
    }

    private static void WriteApprovedWordsJson(
        string path,
        IEnumerable<OovAccumulator> entries,
        double aiWeight)
    {
        var valid = entries
            .Where(e => e.Count > 0 && HygieneTokenizer.IsValidPersonalWord(e.Word))
            .OrderByDescending(e => e.ChatCount + aiWeight * e.AiCount)
            .ThenByDescending(e => e.Count)
            .ThenBy(e => e.Word, StringComparer.Ordinal)
            .ToList();

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(fs, new JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        writer.WriteStartObject();
        writer.WriteNumber("version", 1);

        writer.WritePropertyName("words");
        writer.WriteStartArray();
        foreach (var item in valid)
        {
            writer.WriteStartObject();
            writer.WriteString("word", item.Word);
            writer.WriteNumber("count", item.Count);
            double weighted = Math.Round(item.ChatCount + aiWeight * item.AiCount, 2);
            writer.WriteNumber("weightedCount", weighted);
            writer.WriteNumber("days", item.UtcDays.Count);
            writer.WritePropertyName("sources");
            writer.WriteStartObject();
            foreach (var (src, cnt) in item.Sources.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(src, cnt);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WritePropertyName("counts");
        writer.WriteStartObject();
        foreach (var item in valid)
        {
            writer.WriteNumber(item.Word, item.Count);
        }
        writer.WriteEndObject();

        writer.WriteEndObject();
        fs.WriteByte((byte)'\n');
    }
}

internal sealed class CorpusLoadStats
{
    public long LinesRead;
    public long LinesSkipped;
    public long CorrectionsApplied;
    public long ChatMessages;
    public long AiMessages;
    public long CodeSpansStripped;
    public long TechTokensStripped;
    public readonly Dictionary<string, long> MessagesBySource = new(StringComparer.Ordinal);
}

internal static class CorpusReader
{
    public static bool IsAiSource(string src) =>
        src is "claude" or "chatgpt" or "gpt" or "openai" or "anthropic" or "gemini" ||
        src.StartsWith("gpt-", StringComparison.Ordinal) ||
        src.StartsWith("claude-", StringComparison.Ordinal);

    public static string InferSourceFromPath(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
        if (stem.Contains("signal", StringComparison.Ordinal)) return "signal";
        if (stem.Contains("discord", StringComparison.Ordinal)) return "discord";
        if (stem.Contains("claude", StringComparison.Ordinal) || stem.Contains("anthropic", StringComparison.Ordinal)) return "claude";
        if (stem.Contains("chatgpt", StringComparison.Ordinal) || stem.Contains("openai", StringComparison.Ordinal)) return "chatgpt";
        if (stem.Equals("gpt", StringComparison.Ordinal) || stem.StartsWith("gpt-", StringComparison.Ordinal) || stem.StartsWith("gpt_", StringComparison.Ordinal)) return "gpt";

        var sb = new StringBuilder(stem.Length);
        foreach (char c in stem)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-') sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "unknown";
    }

    public static List<RawMessage> LoadAndApplySelfCorrections(
        List<string> inputFiles,
        PhonekeebLexicon lexicon,
        double correctionWindowSec,
        CorpusLoadStats stats)
    {
        var kept = new List<RawMessage>(4096);
        var lastIdxBySrc = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string file in inputFiles)
        {
            // Reset per-source correction lookback at each file boundary so a
            // leading *word in one chat file never mutates the final message of
            // a separate chat file from the same platform.
            lastIdxBySrc.Clear();
            string fallbackSrc = InferSourceFromPath(file);
            foreach (string line in File.ReadLines(file, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                stats.LinesRead++;

                if (!TryParseJsonlMessage(line, fallbackSrc, out RawMessage? msg) || msg is null)
                {
                    stats.LinesSkipped++;
                    continue;
                }

                if (correctionWindowSec > 0 &&
                    lastIdxBySrc.TryGetValue(msg.Src, out int prevIdx) &&
                    TryApplyStarCorrection(kept[prevIdx], msg, lexicon, correctionWindowSec))
                {
                    stats.CorrectionsApplied++;
                    continue;
                }

                int idx = kept.Count;
                kept.Add(msg);
                lastIdxBySrc[msg.Src] = idx;
                if (msg.IsAiSource) stats.AiMessages++;
                else stats.ChatMessages++;
                stats.MessagesBySource[msg.Src] = stats.MessagesBySource.GetValueOrDefault(msg.Src) + 1;
            }
        }

        return kept;
    }

    private static bool TryParseJsonlMessage(string line, string fallbackSrc, out RawMessage? message)
    {
        message = null;
        byte[] utf8 = Encoding.UTF8.GetBytes(line);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { AllowTrailingCommas = true });

        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            string? src = null;
            string? text = null;
            double tsSeconds = double.NaN;
            bool hasTs = false;
            bool tsFloat = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) continue;

                if (reader.ValueTextEquals("text"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                        text = reader.GetString();
                    else
                        reader.Skip();
                }
                else if (reader.ValueTextEquals("src"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                        src = reader.GetString();
                    else
                        reader.Skip();
                }
                else if (reader.ValueTextEquals("ts"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number)
                    {
                        ReadOnlySpan<byte> rawNum = reader.ValueSpan;
                        bool hadDecimal = rawNum.IndexOf((byte)'.') >= 0 || rawNum.IndexOf((byte)'e') >= 0 || rawNum.IndexOf((byte)'E') >= 0;
                        if (reader.TryGetDouble(out double numVal) && double.IsFinite(numVal))
                        {
                            (tsSeconds, tsFloat) = NormalizeUnixTimestamp(numVal, hadDecimal);
                            hasTs = true;
                        }
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        string? tsStr = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(tsStr) && TryParseTimestampString(tsStr, out tsSeconds, out tsFloat))
                            hasTs = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (string.IsNullOrWhiteSpace(text))
                return false;

            string normSrc = string.IsNullOrWhiteSpace(src)
                ? fallbackSrc
                : src.Trim().ToLowerInvariant();

            message = new RawMessage
            {
                Src = normSrc,
                IsAiSource = IsAiSource(normSrc),
                TsSeconds = tsSeconds,
                HasTimestamp = hasTs,
                TimestampWasFloat = tsFloat,
                Text = text,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (double Seconds, bool IsFloat) NormalizeUnixTimestamp(double raw, bool hadDecimal)
    {
        double abs = Math.Abs(raw);
        // Unix seconds in 1970..2286 stay below 1e10; Unix milliseconds since
        // 1970-04-27 exceed 1e10 (modern 2000..2100 timestamps sit around 1e12).
        if (abs >= 1e16)
        {
            double sec = raw / 1_000_000_000.0;
            return (sec, sec != Math.Truncate(sec));
        }
        if (abs >= 1e13)
        {
            double sec = raw / 1_000_000.0;
            return (sec, sec != Math.Truncate(sec));
        }
        if (abs >= 1e10)
        {
            double sec = raw / 1_000.0;
            return (sec, sec != Math.Truncate(sec));
        }
        return (raw, hadDecimal && raw != Math.Truncate(raw));
    }

    private static bool TryParseTimestampString(string raw, out double seconds, out bool isFloat)
    {
        seconds = double.NaN;
        isFloat = false;
        string s = raw.Trim();
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && double.IsFinite(num))
        {
            bool hadDec = s.Contains('.') || s.Contains('e') || s.Contains('E');
            (seconds, isFloat) = NormalizeUnixTimestamp(num, hadDec);
            return true;
        }
        if (DateTimeOffset.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset dto))
        {
            long ms = dto.ToUnixTimeMilliseconds();
            isFloat = (ms % 1000) != 0;
            seconds = isFloat ? ms / 1000.0 : ms / 1000;
            return true;
        }
        return false;
    }

    private static bool TryApplyStarCorrection(
        RawMessage prevMsg,
        RawMessage corrMsg,
        PhonekeebLexicon lexicon,
        double windowSec)
    {
        if (!prevMsg.HasTimestamp || !corrMsg.HasTimestamp)
            return false;

        double dt = corrMsg.TsSeconds - prevMsg.TsSeconds;
        if (dt < 0 || dt > windowSec)
            return false;

        string trimmed = corrMsg.Text.Trim();
        if (trimmed.Length is < 2 or > 52)
            return false;
        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Contains('`'))
            return false;

        // Require '*' exclusively on one side so Markdown *italics* and **bold**
        // are never mistaken for chat self-corrections.
        bool leadStar = trimmed.StartsWith('*');
        bool trailStar = trimmed.EndsWith('*');
        if (leadStar == trailStar)
            return false;

        string body = (leadStar ? trimmed[1..] : trimmed[..^1]).Trim();
        if (body.EndsWith('.') || body.EndsWith('!'))
            body = body[..^1].Trim();
        if (body.Length == 0 || body.Contains('*'))
            return false;

        body = body.Normalize(NormalizationForm.FormC).Replace('\u2019', '\'');
        string[] corrParts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (corrParts.Length is < 1 or > 2)
            return false;

        var corrLower = new string[corrParts.Length];
        for (int i = 0; i < corrParts.Length; i++)
        {
            if (!HygieneTokenizer.IsCleanCorrectionWord(corrParts[i]))
                return false;
            corrLower[i] = corrParts[i].ToLowerInvariant();
        }

        var prevSpans = ExtractEditableWordSpans(prevMsg.Text);
        if (prevSpans.Count == 0)
            return false;

        if (corrLower.Length == 1)
        {
            string target = corrLower[0];
            int bestIdx = -1;
            int bestScore = int.MaxValue;

            for (int i = 0; i < prevSpans.Count; i++)
            {
                string cand = prevSpans[i].Lower;
                if (string.Equals(cand, target, StringComparison.Ordinal))
                    continue;

                int dist = EffectiveCorrectionDistance(cand, target);
                if (!IsValidCorrectionDistance(cand, target, dist))
                    continue;

                bool candIsKnown = lexicon.IsKnownWord(cand);
                // Prefer repairing OOV tokens over valid dictionary words, then
                // smaller edit distance, then the most recent token on the right.
                int rankScore = (candIsKnown ? 100 : 0) + dist * 10;
                if (rankScore < bestScore || (rankScore == bestScore && i > bestIdx))
                {
                    bestScore = rankScore;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0) return false;
            var span = prevSpans[bestIdx];
            string replacement = TransferInitialCase(corrParts[0], prevMsg.Text.AsSpan(span.Start, span.Length));
            prevMsg.Text = string.Concat(
                prevMsg.Text.AsSpan(0, span.Start),
                replacement,
                prevMsg.Text.AsSpan(span.Start + span.Length));
            return true;
        }
        else
        {
            // Two-word correction ("*good morning", "do domu*"): check either a
            // missing-space fused token ("goodmorning") or an adjacent 2-word
            // span ("in teh morning" -> "*the morning").
            string fusedTarget = corrLower[0] + corrLower[1];
            string joinedReplacement = $"{corrParts[0]} {corrParts[1]}";

            for (int i = prevSpans.Count - 1; i >= 0; i--)
            {
                string cand = prevSpans[i].Lower;
                int dist = string.Equals(cand, fusedTarget, StringComparison.Ordinal)
                    ? 1
                    : EffectiveCorrectionDistance(cand, fusedTarget);
                if (dist is >= 1 and <= 2 && Math.Min(cand.Length, fusedTarget.Length) >= 4)
                {
                    var span = prevSpans[i];
                    prevMsg.Text = string.Concat(
                        prevMsg.Text.AsSpan(0, span.Start),
                        joinedReplacement,
                        prevMsg.Text.AsSpan(span.Start + span.Length));
                    return true;
                }
            }

            int bestPairIdx = -1;
            int bestPairDist = int.MaxValue;
            for (int i = 0; i + 1 < prevSpans.Count; i++)
            {
                var s1 = prevSpans[i];
                var s2 = prevSpans[i + 1];
                if (!IsSpaceOnlyBetween(prevMsg.Text, s1.Start + s1.Length, s2.Start))
                    continue;
                if (s1.Lower == corrLower[0] && s2.Lower == corrLower[1])
                    continue;

                int d1 = s1.Lower == corrLower[0] ? 0 : EffectiveCorrectionDistance(s1.Lower, corrLower[0]);
                int d2 = s2.Lower == corrLower[1] ? 0 : EffectiveCorrectionDistance(s2.Lower, corrLower[1]);
                if (d1 > 2 || d2 > 2) continue;
                int totalDist = d1 + d2;
                if (totalDist is < 1 or > 2) continue;
                if (totalDist == 2 && Math.Min(s1.Lower.Length + s2.Lower.Length, fusedTarget.Length) < 5)
                    continue;

                if (totalDist <= bestPairDist)
                {
                    bestPairDist = totalDist;
                    bestPairIdx = i;
                }
            }

            if (bestPairIdx >= 0)
            {
                var s1 = prevSpans[bestPairIdx];
                var s2 = prevSpans[bestPairIdx + 1];
                prevMsg.Text = string.Concat(
                    prevMsg.Text.AsSpan(0, s1.Start),
                    joinedReplacement,
                    prevMsg.Text.AsSpan(s2.Start + s2.Length));
                return true;
            }

            return false;
        }
    }

    private static bool IsSpaceOnlyBetween(string text, int start, int end)
    {
        if (end <= start) return false;
        for (int i = start; i < end; i++)
        {
            if (text[i] != ' ') return false;
        }
        return true;
    }

    private static string TransferInitialCase(string replacement, ReadOnlySpan<char> original)
    {
        if (replacement != replacement.ToLowerInvariant())
            return replacement;
        if (original.Length > 0 && char.IsUpper(original[0]) && (original.Length == 1 || !char.IsUpper(original[1])))
        {
            var runes = replacement.EnumerateRunes().ToArray();
            if (runes.Length > 0)
            {
                string first = Rune.ToUpperInvariant(runes[0]).ToString();
                return string.Concat(first, replacement.AsSpan(runes[0].Utf16SequenceLength));
            }
        }
        return replacement;
    }

    private static int EffectiveCorrectionDistance(string a, string b)
    {
        int surface = TypoMatcher.DamerauLevenshteinBounded(a, b, 2);
        string ka = PhonekeebLexicon.MatchKey(a);
        string kb = PhonekeebLexicon.MatchKey(b);
        int folded = TypoMatcher.DamerauLevenshteinBounded(ka, kb, 2);
        // When folded keys are equal ("dont" -> "*don't", "uz" -> "*už") and
        // surface strings differ, count it as a 1-edit restoration match.
        if (folded == 0) folded = 1;
        return Math.Min(surface, folded);
    }

    private static bool IsValidCorrectionDistance(string a, string b, int dist)
    {
        if (dist == 1) return Math.Max(a.Length, b.Length) >= 2;
        if (dist == 2) return Math.Min(a.Length, b.Length) >= 4;
        return false;
    }

    private readonly record struct EditableSpan(int Start, int Length, string Lower);

    private static List<EditableSpan> ExtractEditableWordSpans(string text)
    {
        var spans = new List<EditableSpan>();
        int i = 0;
        int n = text.Length;
        while (i < n)
        {
            // Skip fenced and inline backtick code spans so *corrections never
            // mutate code identifiers.
            if (text[i] == '`')
            {
                if (i + 2 < n && text[i + 1] == '`' && text[i + 2] == '`')
                {
                    int closeFence = text.IndexOf("```", i + 3, StringComparison.Ordinal);
                    i = closeFence >= 0 ? closeFence + 3 : n;
                    continue;
                }
                int closeTick = text.IndexOf('`', i + 1);
                i = closeTick >= 0 ? closeTick + 1 : i + 1;
                continue;
            }

            if (char.IsLetter(text[i]))
            {
                int start = i;
                i++;
                while (i < n)
                {
                    char c = text[i];
                    if (char.IsLetter(c))
                    {
                        i++;
                    }
                    else if (c is '\'' or '\u2019' or '-' && i + 1 < n && char.IsLetter(text[i + 1]))
                    {
                        i += 2;
                    }
                    else
                    {
                        break;
                    }
                }
                int len = i - start;
                if (len <= 24)
                {
                    string norm = text.Substring(start, len)
                        .Normalize(NormalizationForm.FormC)
                        .Replace('\u2019', '\'')
                        .ToLowerInvariant();
                    spans.Add(new EditableSpan(start, len, norm));
                }
                continue;
            }

            i++;
        }
        return spans;
    }
}

internal static class HygieneTokenizer
{
    private static readonly SearchValues<char> EdgePunct = SearchValues.Create(
        ".,!?;:\"()«»„“”…‘’'*");

    private static readonly SearchValues<char> ClauseBreakPunct = SearchValues.Create(
        ".!?…;:()[]{}«»„“”\"");

    private static readonly SearchValues<char> CodeOperatorChars = SearchValues.Create(
        "_{}[]<>|#@&^~%+=$\\");

    private static readonly HashSet<string> ValidOneLetterWords = new(StringComparer.Ordinal)
    {
        "a", "i", "o", "u", "s", "z", "v", "k",
    };

    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".cs", ".py", ".json", ".jsonl",
        ".tsv", ".csv", ".md", ".html", ".css", ".sh", ".yml", ".yaml", ".toml", ".xml",
        ".sql", ".bin", ".pt", ".gz", ".zip", ".tar", ".exe", ".dll", ".swift", ".kt",
        ".cpp", ".hpp", ".h", ".c", ".rs", ".go", ".java", ".txt", ".log",
    };

    public static bool IsValidPersonalWord(string word)
    {
        if (string.IsNullOrEmpty(word) || word.Length > 24) return false;
        bool hasLetter = false;
        foreach (char c in word)
        {
            if (char.IsLetter(c))
            {
                if (!IsAllowedLatinLetter(c)) return false;
                hasLetter = true;
            }
            else if (c is not ('\'' or '-'))
            {
                return false;
            }
        }
        return hasLetter && word[0] is not ('\'' or '-') && word[^1] is not ('\'' or '-');
    }

    public static bool IsCleanCorrectionWord(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 24) return false;
        if (IsCamelOrMixedCodeCase(token)) return false;
        return IsValidPersonalWord(token.Normalize(NormalizationForm.FormC).Replace('\u2019', '\''));
    }

    public static SegmentedMessage TokenizeMessage(
        RawMessage msg,
        PhonekeebLexicon lexicon,
        CorpusLoadStats stats)
    {
        string text = msg.Text;
        if (text.Contains('\u2019')) text = text.Replace('\u2019', '\'');
        text = text.Normalize(NormalizationForm.FormC);

        var segments = new List<List<RawSpanToken>>();
        var cur = new List<RawSpanToken>();
        bool pendingPlaceholderBreak = false;

        void BreakClause(bool isPlaceholder)
        {
            if (cur.Count > 0)
            {
                segments.Add(cur);
                cur = [];
            }
            if (isPlaceholder) pendingPlaceholderBreak = true;
        }

        void EmitToken(string lower, bool hadCsDiac)
        {
            cur.Add(new RawSpanToken(lower, hadCsDiac, pendingPlaceholderBreak));
            pendingPlaceholderBreak = false;
        }

        int i = 0;
        int n = text.Length;
        while (i < n)
        {
            char ch = text[i];

            // Fenced code blocks (``` ... ```) and inline code spans (` ... `).
            if (ch == '`')
            {
                stats.CodeSpansStripped++;
                if (i + 2 < n && text[i + 1] == '`' && text[i + 2] == '`')
                {
                    int closeFence = text.IndexOf("```", i + 3, StringComparison.Ordinal);
                    i = closeFence >= 0 ? closeFence + 3 : n;
                }
                else
                {
                    int closeTick = text.IndexOf('`', i + 1);
                    i = closeTick >= 0 ? closeTick + 1 : i + 1;
                }
                BreakClause(isPlaceholder: true);
                continue;
            }

            if (ch is '\n' or '\r')
            {
                BreakClause(isPlaceholder: false);
                i++;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            // Read up to the next whitespace, newline, or backtick.
            int start = i;
            while (i < n && !char.IsWhiteSpace(text[i]) && text[i] != '`')
                i++;
            ReadOnlySpan<char> raw = text.AsSpan(start, i - start);

            ProcessWhitespaceChunk(raw, lexicon, stats, BreakClause, EmitToken);
        }

        bool endedBeforePlaceholder = pendingPlaceholderBreak;
        if (cur.Count > 0)
            segments.Add(cur);

        return new SegmentedMessage
        {
            Source = msg,
            Segments = segments,
            EndedBeforePlaceholder = endedBeforePlaceholder,
        };
    }

    private static void ProcessWhitespaceChunk(
        ReadOnlySpan<char> raw,
        PhonekeebLexicon lexicon,
        CorpusLoadStats stats,
        Action<bool> breakClause,
        Action<string, bool> emitToken)
    {
        if (raw.IsEmpty) return;

        // Standalone dash punctuation ("-", "--") breaks clauses cleanly without
        // counting as a technical CLI flag.
        if (AllDashes(raw))
        {
            breakClause(false);
            return;
        }

        // CLI flags (--out-dir, --dry-run, -v, -O2).
        if (raw[0] == '-' && raw.Length >= 2 && (raw[1] == '-' || char.IsAsciiLetterOrDigit(raw[1])))
        {
            stats.TechTokensStripped++;
            breakClause(true);
            return;
        }

        // URLs, emails, handles, hashtags, and code/shell operators.
        if (LooksLikeUrlPathOrCodeChunk(raw))
        {
            stats.TechTokensStripped++;
            breakClause(true);
            return;
        }

        // Strip leading and trailing punctuation while noting clause breaks.
        int lead = 0;
        bool brokeBefore = false;
        while (lead < raw.Length && EdgePunct.Contains(raw[lead]))
        {
            if (ClauseBreakPunct.Contains(raw[lead])) brokeBefore = true;
            lead++;
        }

        int trail = raw.Length;
        bool brokeAfter = false;
        while (trail > lead && (EdgePunct.Contains(raw[trail - 1]) || raw[trail - 1] is '-' or '\u2013' or '\u2014'))
        {
            if (ClauseBreakPunct.Contains(raw[trail - 1]) || raw[trail - 1] is '-' or '\u2013' or '\u2014')
                brokeAfter = true;
            trail--;
        }

        if (brokeBefore) breakClause(false);

        ReadOnlySpan<char> core = raw[lead..trail];
        if (core.IsEmpty)
        {
            // Pure punctuation or emoji chunk (such as "😂" or "..."): treat as
            // a clause boundary so words across an emoji never stitch a bigram.
            breakClause(false);
            return;
        }

        // Any digit, internal punctuation, or code case inside core marks a
        // technical/number token -> strip and insert a placeholder span break.
        if (ContainsDigit(core) || LooksLikeFileExtensionToken(core) || IsCamelOrMixedCodeCase(core) || IsLongHexLiteral(core, lexicon))
        {
            stats.TechTokensStripped++;
            breakClause(true);
            return;
        }

        // Handle slash-joined pairs ("ano/ne", "and/or") vs file paths.
        if (core.Contains('/'))
        {
            string[] slashParts = core.ToString().Split('/');
            if (slashParts.Length == 2 &&
                TryCleanSimpleWord(slashParts[0], out string w1, out bool d1) &&
                TryCleanSimpleWord(slashParts[1], out string w2, out bool d2) &&
                lexicon.IsKnownOrStrippedWord(w1) &&
                lexicon.IsKnownOrStrippedWord(w2))
            {
                emitToken(w1, d1);
                breakClause(false);
                emitToken(w2, d2);
                if (brokeAfter) breakClause(false);
                return;
            }

            stats.TechTokensStripped++;
            breakClause(true);
            return;
        }

        // Hyphenated tokens: keep Czech "-li" clitics ("je-li", "pujde-li") as
        // single tokens; split 2-part known compounds ("well-known") with a
        // break between halves; drop kebab-case technical identifiers.
        int firstHyphen = core.IndexOf('-');
        if (firstHyphen >= 0)
        {
            string coreStr = core.ToString();
            string lowerCore = coreStr.ToLowerInvariant();
            if (lowerCore.EndsWith("-li", StringComparison.Ordinal) &&
                lowerCore.Length is >= 5 and <= 24 &&
                lowerCore.IndexOf('-') == lowerCore.Length - 3 &&
                TryCleanSimpleWord(core[..^3], out _, out _))
            {
                emitToken(lowerCore, PhonekeebLexicon.ContainsCzechDiacritics(lowerCore));
                if (brokeAfter) breakClause(false);
                return;
            }

            string[] hyParts = coreStr.Split('-');
            if (hyParts.Length == 2 &&
                TryCleanSimpleWord(hyParts[0], out string hw1, out bool hd1) &&
                TryCleanSimpleWord(hyParts[1], out string hw2, out bool hd2) &&
                lexicon.IsKnownOrStrippedWord(hw1) &&
                lexicon.IsKnownOrStrippedWord(hw2))
            {
                emitToken(hw1, hd1);
                breakClause(false);
                emitToken(hw2, hd2);
                if (brokeAfter) breakClause(false);
                return;
            }

            stats.TechTokensStripped++;
            breakClause(true);
            return;
        }

        if (!TryCleanSimpleWord(core, out string wordLower, out bool hadCsDiac))
        {
            // Emoji or non-Latin symbol token: break the segment cleanly.
            if (ContainsAnyLetterOrDigit(core)) stats.TechTokensStripped++;
            breakClause(false);
            return;
        }

        emitToken(wordLower, hadCsDiac);
        if (brokeAfter) breakClause(false);
    }

    private static bool TryCleanSimpleWord(ReadOnlySpan<char> span, out string lower, out bool hadCsDiac)
    {
        lower = "";
        hadCsDiac = false;
        if (span.IsEmpty || span.Length > 24) return false;
        if (span[0] == '\'' || span[^1] == '\'') return false;

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '\'')
            {
                if (i + 1 < span.Length && span[i + 1] == '\'') return false;
                continue;
            }
            if (!char.IsLetter(c) || !IsAllowedLatinLetter(c))
                return false;
        }

        lower = span.ToString().ToLowerInvariant();
        if (lower.Length == 1 && !ValidOneLetterWords.Contains(lower))
            return false;

        hadCsDiac = PhonekeebLexicon.ContainsCzechDiacritics(lower);
        return true;
    }

    private static bool IsAllowedLatinLetter(char c) =>
        c <= '\u024F' || c is >= '\u1E00' and <= '\u1EFF';

    private static bool AllDashes(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (c is not ('-' or '\u2013' or '\u2014')) return false;
        }
        return true;
    }

    private static bool LooksLikeUrlPathOrCodeChunk(ReadOnlySpan<char> raw)
    {
        if (raw.IndexOfAny(CodeOperatorChars) >= 0) return true;
        if (raw.Contains("://", StringComparison.Ordinal) ||
            raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("./", StringComparison.Ordinal) ||
            raw.StartsWith("../", StringComparison.Ordinal) ||
            raw.StartsWith('/') ||
            raw.StartsWith('~'))
        {
            return true;
        }

        // Function call syntax such as "parseTextContext()" or "fn(a)".
        int openParen = raw.IndexOf('(');
        if (openParen > 0 && char.IsLetterOrDigit(raw[openParen - 1]))
            return true;

        // Dotted identifiers or domains ("System.Text.Json", "review-words.tsv", "github.com/foo").
        int dot = raw.IndexOf('.');
        if (dot > 0 && dot + 1 < raw.Length && char.IsLetterOrDigit(raw[dot - 1]) && char.IsLetterOrDigit(raw[dot + 1]))
            return true;

        int colon = raw.IndexOf(':');
        if (colon > 0 && colon + 1 < raw.Length && char.IsLetterOrDigit(raw[colon - 1]) && char.IsLetterOrDigit(raw[colon + 1]))
            return true;

        return false;
    }

    private static bool LooksLikeFileExtensionToken(ReadOnlySpan<char> core)
    {
        int dot = core.LastIndexOf('.');
        if (dot <= 0) return false;
        return FileExtensions.Contains(core[dot..].ToString());
    }

    private static bool ContainsDigit(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (char.IsDigit(c)) return true;
        }
        return false;
    }

    private static bool ContainsAnyLetterOrDigit(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    // Detect camelCase ("myVar", "parseTextContext", "StripedLM") and acronym-
    // prefixed PascalCase ("JSONParser"). Standard TitleCase ("Hello", "Petr")
    // and ALLCAPS emphasis ("AHOJ", "JJ", "OK") are allowed normal chat forms.
    public static bool IsCamelOrMixedCodeCase(ReadOnlySpan<char> s)
    {
        bool seenLower = false;
        bool seenLowerAfterUpper = false;
        int upperCount = 0;
        int letterCount = 0;

        foreach (char c in s)
        {
            if (!char.IsLetter(c)) continue;
            letterCount++;
            if (char.IsUpper(c))
            {
                if (seenLower) return true; // lowercase followed by uppercase: camelCase / PascalCase
                upperCount++;
            }
            else if (char.IsLower(c))
            {
                seenLower = true;
                if (upperCount > 0) seenLowerAfterUpper = true;
            }
        }

        // Acronym prefix + lowercase tail such as "JSONParser" or "HTMLElement".
        if (upperCount >= 3 && seenLowerAfterUpper && letterCount >= 5)
            return true;

        return false;
    }

    private static bool IsLongHexLiteral(ReadOnlySpan<char> s, PhonekeebLexicon lexicon)
    {
        if (s.Length < 7) return false;
        foreach (char c in s)
        {
            bool isHex = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
            if (!isHex) return false;
        }
        string low = s.ToString().ToLowerInvariant();
        return !lexicon.IsKnownWord(low);
    }
}

internal sealed class BigramEntry
{
    public required Dictionary<string, double> Probs { get; init; }
    public required double Gamma { get; init; }
    public required double QMin { get; init; }
}

internal sealed class PhonekeebLexicon
{
    private const double QuantK = 8.0;
    private const double CtxMiss = 0.15;
    private const double GammaScale = 0.5;
    private const double OovProb = 1e-7;
    private const double LangSwitchP = 0.05;
    private const double CognateMargin = 1.2;
    private const double LangClamp = 2.5;

    private static readonly (string Colloq, string[] Standard)[] CsColloqRules =
    [
        ("ejch", ["ých"]),
        ("ejma", ["ýma", "ými"]),
        ("ejm", ["ým"]),
        ("ej", ["ý", "é"]),
        ("ýho", ["ého"]),
        ("ýmu", ["ému"]),
        ("ýma", ["ými"]),
        ("ama", ["ami"]),
        ("ema", ["emi"]),
        ("áma", ["ámi"]),
        ("ima", ["imi"]),
        ("ujou", ["ují"]),
        ("uju", ["uji"]),
        ("ju", ["ji"]),
        ("aj", ["ají"]),
    ];

    private static readonly (string StrippedColloq, string AccentedColloq, string[] StandardAccented)[] StrippedCsColloqRules =
    [
        ("ejch", "ejch", ["ých"]),
        ("ejma", "ejma", ["ýma", "ými"]),
        ("ejm", "ejm", ["ým"]),
        ("ej", "ej", ["ý", "é"]),
        ("yho", "ýho", ["ého"]),
        ("ymu", "ýmu", ["ému"]),
        ("yma", "ýma", ["ými"]),
        ("ama", "ama", ["ami"]),
        ("ema", "ema", ["emi"]),
        ("ama", "áma", ["ámi"]),
        ("ima", "ima", ["imi"]),
        ("ujou", "ujou", ["ují"]),
        ("uju", "uju", ["uji"]),
        ("ju", "ju", ["ji"]),
        ("aj", "aj", ["ají"]),
    ];

    private static readonly HashSet<string> CsSpokenAllow = new(StringComparer.Ordinal)
    {
        "kámo", "abysme", "bysme", "sme", "seš", "jseš", "bejt",
        "vem", "vemte", "támhle", "tý", "svý", "mý", "tvý", "týhle",
        "jdem", "budem", "můžem", "nemůžem", "půjdem",
        "tos", "sis", "ses", "airsoftové",
    };

    private static readonly string[] EnClitics = ["'s", "'ll", "'d", "'re", "'ve", "'m"];
    private static readonly HashSet<string> EnCliticBlock = new(StringComparer.Ordinal)
    {
        "it", "its", "this", "that", "us", "his", "her", "hers",
        "our", "ours", "your", "yours", "their", "theirs", "my",
        "mine", "these", "those", "s",
    };

    public readonly List<(string Word, long Count)> EnOrdered = [];
    public readonly List<(string Word, long Count)> CsOrdered = [];
    public readonly Dictionary<string, long> EnWords = new(StringComparer.Ordinal);
    public readonly Dictionary<string, long> CsWords = new(StringComparer.Ordinal);
    public readonly HashSet<string> CsCoreSet = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> EnUniByWord = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> CsUniByWord = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> EnUniByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> CsUniByKey = new(StringComparer.Ordinal);

    // Stripped ASCII form ("uz", "ze", "dobre", "kaficko") -> Czech variants sorted by count desc.
    public readonly Dictionary<string, List<(string Word, long Count, double Prob)>> CsByStrippedAscii = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> UnambiguousEnContractions = new(StringComparer.Ordinal);
    public readonly Dictionary<string, BigramEntry> EnBigrams = new(StringComparer.Ordinal);
    public readonly Dictionary<string, BigramEntry> CsBigrams = new(StringComparer.Ordinal);

    public double EnCoreSum { get; private set; }
    public double CsCoreSum { get; private set; }

    public static PhonekeebLexicon LoadFromDataDir(string dataDir)
    {
        var lex = new PhonekeebLexicon();

        var enCore = ReadWordPairsJs(Path.Combine(dataDir, "words-en.js"));
        var enExt = ReadWordPairsJs(Path.Combine(dataDir, "words-ext-en.js"));
        var csCore = ReadWordPairsJs(Path.Combine(dataDir, "words-cs.js"));
        var csExt = ReadWordPairsJs(Path.Combine(dataDir, "words-ext-cs.js"));

        lex.EnCoreSum = enCore.Sum(x => (double)x.Count);
        lex.CsCoreSum = csCore.Sum(x => (double)x.Count);

        foreach (var (w, c) in enCore)
            lex.AddEnWord(w, c);
        foreach (var (w, c) in enExt)
            lex.AddEnWord(w, c);

        foreach (var (w, c) in csCore)
        {
            lex.CsCoreSet.Add(w);
            lex.AddCsWord(w, c);
        }
        foreach (var (w, c) in csExt)
            lex.AddCsWord(w, c);

        foreach (var list in lex.CsByStrippedAscii.Values)
            list.Sort((a, b) => b.Count.CompareTo(a.Count));

        // Precompute unambiguous apostrophe-less English contractions ("dont" -> "don't",
        // "im" -> "i'm", "didnt" -> "didn't", "thats" -> "that's") where the bare
        // ASCII token does not exist in either English or Czech.
        foreach (var (w, _) in enCore)
        {
            if (!w.Contains('\'')) continue;
            string bare = w.Replace("'", "", StringComparison.Ordinal);
            if (bare.Length < 2) continue;
            if (lex.EnWords.ContainsKey(bare) || lex.CsWords.ContainsKey(bare) || lex.CsByStrippedAscii.ContainsKey(bare))
                continue;
            lex.UnambiguousEnContractions.TryAdd(bare, w);
        }

        ReadBigramsJs(Path.Combine(dataDir, "bigrams-en.js"), lex.EnUniByWord, lex.EnBigrams);
        ReadBigramsJs(Path.Combine(dataDir, "bigrams-cs.js"), lex.CsUniByWord, lex.CsBigrams);

        return lex;
    }

    private void AddEnWord(string rawWord, long count)
    {
        string w = rawWord.ToLowerInvariant();
        if (!EnWords.TryAdd(w, count)) return;
        EnOrdered.Add((w, count));
        double p = count / EnCoreSum;
        EnUniByWord[w] = p;
        string key = MatchKey(w);
        if (!EnUniByKey.TryGetValue(key, out double cur) || p > cur)
            EnUniByKey[key] = p;
    }

    private void AddCsWord(string rawWord, long count)
    {
        string w = rawWord.ToLowerInvariant();
        if (!CsWords.TryAdd(w, count)) return;
        CsOrdered.Add((w, count));
        double p = count / CsCoreSum;
        CsUniByWord[w] = p;
        string key = MatchKey(w);
        if (!CsUniByKey.TryGetValue(key, out double cur) || p > cur)
            CsUniByKey[key] = p;

        string stripped = StripDiacritics(w);
        if (IsAsciiLettersOrHyphen(stripped))
        {
            if (!CsByStrippedAscii.TryGetValue(stripped, out var list))
            {
                list = [];
                CsByStrippedAscii[stripped] = list;
            }
            list.Add((w, count, p));
        }
    }

    private static bool IsAsciiLettersOrHyphen(string s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiLetterLower(c) && c != '-') return false;
        }
        return s.Length > 0;
    }

    public static bool ContainsCzechDiacritics(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if ("áčďéěíňóřšťúůýžÁČĎÉĚÍŇÓŘŠŤÚŮÝŽ".Contains(c))
                return true;
        }
        return false;
    }

    public static string StripDiacritics(string word)
    {
        bool nonAscii = false;
        foreach (char c in word)
        {
            if (c > 0x7F) { nonAscii = true; break; }
        }
        if (!nonAscii) return word;

        string nfd = word.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);
        foreach (char c in nfd)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static string MatchKey(string word)
    {
        string s = StripDiacritics(word).ToLowerInvariant();
        if (!s.Contains('\'') && !s.Contains('\u2019') && !s.Contains('-'))
            return s;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is not ('\'' or '\u2019' or '-')) sb.Append(c);
        }
        return sb.ToString();
    }

    public bool IsDeepAsciiCsTailOnly(string lowWord)
    {
        if (EnWords.ContainsKey(lowWord) || HasEnCliticBase(lowWord)) return false;
        if (CsCoreSet.Contains(lowWord) || ContainsCzechDiacritics(lowWord)) return false;
        return CsWords.TryGetValue(lowWord, out long csCount) && csCount < 50;
    }

    public bool IsKnownWord(string lowWord) =>
        IsKnownEnWord(lowWord) || IsKnownCsWord(lowWord);

    public bool IsKnownOrStrippedWord(string lowWord) =>
        IsKnownWord(lowWord) ||
        UnambiguousEnContractions.ContainsKey(lowWord) ||
        TryGetStrippedCsVariants(lowWord, out _, out _);

    public bool IsKnownEnWord(string lowWord) =>
        EnWords.ContainsKey(lowWord) || HasEnCliticBase(lowWord);

    public bool IsKnownCsWord(string lowWord)
    {
        if (CsWords.ContainsKey(lowWord) || CsSpokenAllow.Contains(lowWord))
            return true;
        if (lowWord.EndsWith("-li", StringComparison.Ordinal) && lowWord.Length >= 5)
        {
            string stem = lowWord[..^3];
            if (CsWords.ContainsKey(stem) || CsSpokenAllow.Contains(stem))
                return true;
        }
        return MatchesCsColloq(lowWord);
    }

    private bool HasEnCliticBase(string lowWord)
    {
        foreach (string clitic in EnClitics)
        {
            if (lowWord.EndsWith(clitic, StringComparison.Ordinal) && lowWord.Length > clitic.Length)
            {
                string stem = lowWord[..^clitic.Length];
                if (!EnCliticBlock.Contains(stem) && EnWords.ContainsKey(stem))
                    return true;
            }
        }
        return false;
    }

    private bool MatchesCsColloq(string lowWord)
    {
        foreach (var (suf, repls) in CsColloqRules)
        {
            if (lowWord.Length > suf.Length && lowWord.EndsWith(suf, StringComparison.Ordinal))
            {
                string stem = lowWord[..^suf.Length];
                foreach (string r in repls)
                {
                    if (CsWords.ContainsKey(stem + r))
                        return true;
                }
            }
        }
        return false;
    }

    public bool TryRestoreUnambiguousEnContraction(string lowWord, double pCs, out string restored)
    {
        if (pCs <= 0.55 && UnambiguousEnContractions.TryGetValue(lowWord, out string? hit))
        {
            restored = hit;
            return true;
        }
        restored = lowWord;
        return false;
    }

    // Distinguish (a) unambiguous stripped Czech ("uz" -> "už", "neni" -> "není",
    // "kaficko" -> "kafíčko", plus ultra-rare non-bigram homographs such as
    // "novy" 557 vs "nový" 286978) from (b) genuine ambiguous ASCII Czech
    // homographs ("ze"/"že", "dal"/"dál", "rad"/"rád", "domu"/"domů", "ji"/"jí",
    // "mam"/"mám", "mel"/"měl").
    public bool IsUnambiguousStrippedCzech(string lowWord, double pCs)
    {
        if (ContainsCzechDiacritics(lowWord) || lowWord.Contains('\''))
            return false;

        if (!TryGetStrippedCsVariants(lowWord, out var variants, out long plainCsCount))
            return false;

        bool hasAccented = false;
        long bestAccCount = 0;
        foreach (var v in variants)
        {
            if (v.Word != lowWord)
            {
                hasAccented = true;
                if (v.Count > bestAccCount) bestAccCount = v.Count;
            }
        }
        if (!hasAccented) return false;

        // If the ASCII form is also a real English word ("me", "ted", "plan",
        // "tim", "more"), require settled Czech context before mapping it.
        bool isEn = IsKnownEnWord(lowWord);
        if (isEn && pCs < 0.65) return false;
        if (!isEn && pCs < 0.45) return false;

        if (plainCsCount == 0) return true;
        return plainCsCount < 3000 && !CsBigrams.ContainsKey(lowWord) && bestAccCount >= 250 * plainCsCount;
    }

    public bool TryGetStrippedCsVariants(
        string lowAscii,
        out List<(string Word, long Count, double Prob)> variants,
        out long plainCsCount)
    {
        plainCsCount = CsWords.GetValueOrDefault(lowAscii);
        if (CsByStrippedAscii.TryGetValue(lowAscii, out var direct) && direct.Any(v => v.Word != lowAscii))
        {
            variants = direct;
            return true;
        }

        // Hyphenated "-li" clitics typed without diacritics ("pujde-li" -> "půjde-li").
        if (lowAscii.EndsWith("-li", StringComparison.Ordinal) && lowAscii.Length >= 5)
        {
            string stem = lowAscii[..^3];
            if (CsByStrippedAscii.TryGetValue(stem, out var stemVars) && stemVars.Any(v => v.Word != stem))
            {
                variants = stemVars
                    .Select(v => ($"{v.Word}-li", v.Count, v.Prob))
                    .ToList();
                plainCsCount = CsWords.ContainsKey(stem) ? CsWords[stem] : 0;
                return true;
            }
        }

        // Colloquial Obecna cestina suffixes typed without diacritics ("zelenyho" -> "zelenýho").
        foreach (var (strippedSuf, accentedSuf, stdAccentedList) in StrippedCsColloqRules)
        {
            if (lowAscii.Length > strippedSuf.Length && lowAscii.EndsWith(strippedSuf, StringComparison.Ordinal))
            {
                string asciiStem = lowAscii[..^strippedSuf.Length];
                foreach (string stdAcc in stdAccentedList)
                {
                    string stdStripped = StripDiacritics(stdAcc);
                    string queryKey = asciiStem + stdStripped;
                    if (CsByStrippedAscii.TryGetValue(queryKey, out var hits))
                    {
                        foreach (var h in hits)
                        {
                            if (h.Word.EndsWith(stdAcc, StringComparison.Ordinal) && h.Word.Length > stdAcc.Length)
                            {
                                string accStem = h.Word[..^stdAcc.Length];
                                string colloqWord = accStem + accentedSuf;
                                if (colloqWord != lowAscii)
                                {
                                    variants = [(colloqWord, h.Count, h.Prob)];
                                    plainCsCount = IsKnownCsWord(lowAscii) ? h.Count : 0;
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
        }

        variants = [];
        return false;
    }

    // Bidirectional (forward-backward) sticky 2-state HMM language posterior
    // over a message's tokens, giving smooth local P(cs | token_i) estimates
    // across code-switched EN+CS sentences and unaccented Czech lines.
    public double[] ComputeTokenCsPosteriors(IReadOnlyList<string> tokens)
    {
        int n = tokens.Count;
        if (n == 0) return [];

        var emitEn = new double[n];
        var emitCs = new double[n];

        for (int i = 0; i < n; i++)
        {
            string low = tokens[i];
            string key = MatchKey(low);
            bool hasCsDiac = ContainsCzechDiacritics(low);
            bool hasEnApos = low.Contains('\'');

            double pEn = EnUniByKey.GetValueOrDefault(key, OovProb);
            double pCs = CsUniByKey.GetValueOrDefault(key, OovProb);

            if (pCs <= OovProb && TryGetStrippedCsVariants(low, out var strippedVars, out _) && strippedVars.Count > 0)
                pCs = Math.Max(pCs, strippedVars[0].Prob);
            if (pCs <= OovProb && IsKnownCsWord(low))
                pCs = 5e-6;
            if (pEn <= OovProb && (HasEnCliticBase(low) || UnambiguousEnContractions.ContainsKey(low)))
                pEn = 1e-4;

            if (hasCsDiac)
            {
                pCs = Math.Max(pCs, 1e-3);
                pEn = OovProb;
            }
            else if (hasEnApos)
            {
                pEn = Math.Max(pEn, 1e-3);
                pCs = OovProb;
            }

            double logEn = Math.Log(pEn);
            double logCs = Math.Log(pCs);
            bool sharedCognate = !hasCsDiac && !hasEnApos && pEn >= 4e-5 && pCs >= 4e-5 &&
                                 Math.Abs(logEn - logCs) <= CognateMargin;

            if (sharedCognate)
            {
                emitEn[i] = 1.0;
                emitCs[i] = 1.0;
            }
            else
            {
                double mean = 0.5 * (logEn + logCs);
                emitEn[i] = Math.Exp(Math.Clamp(logEn - mean, -LangClamp, LangClamp));
                emitCs[i] = Math.Exp(Math.Clamp(logCs - mean, -LangClamp, LangClamp));
            }
        }

        double stay = 1.0 - LangSwitchP;
        double sw = LangSwitchP;

        var fwdEn = new double[n];
        var fwdCs = new double[n];
        double s0 = 0.5 * emitEn[0] + 0.5 * emitCs[0];
        fwdEn[0] = (0.5 * emitEn[0]) / s0;
        fwdCs[0] = (0.5 * emitCs[0]) / s0;

        for (int i = 1; i < n; i++)
        {
            double predEn = stay * fwdEn[i - 1] + sw * fwdCs[i - 1];
            double predCs = sw * fwdEn[i - 1] + stay * fwdCs[i - 1];
            double uEn = predEn * emitEn[i];
            double uCs = predCs * emitCs[i];
            double sum = uEn + uCs;
            fwdEn[i] = sum > 0 ? uEn / sum : 0.5;
            fwdCs[i] = sum > 0 ? uCs / sum : 0.5;
        }

        var bwdEn = new double[n];
        var bwdCs = new double[n];
        bwdEn[n - 1] = 1.0;
        bwdCs[n - 1] = 1.0;

        for (int i = n - 2; i >= 0; i--)
        {
            double nextEn = emitEn[i + 1] * bwdEn[i + 1];
            double nextCs = emitCs[i + 1] * bwdCs[i + 1];
            double uEn = stay * nextEn + sw * nextCs;
            double uCs = sw * nextEn + stay * nextCs;
            double sum = uEn + uCs;
            bwdEn[i] = sum > 0 ? uEn / sum : 0.5;
            bwdCs[i] = sum > 0 ? uCs / sum : 0.5;
        }

        var postCs = new double[n];
        for (int i = 0; i < n; i++)
        {
            double pEn = fwdEn[i] * bwdEn[i];
            double pCs = fwdCs[i] * bwdCs[i];
            double sum = pEn + pCs;
            postCs[i] = sum > 0 ? pCs / sum : 0.5;
        }
        return postCs;
    }

    // Segment-level Viterbi diacritic restoration using left and right Czech
    // bigrams. Tokens that already carry diacritics, custom KEEP words, English
    // tokens, and ambiguous homographs inside already-accented Czech messages
    // stay pinned to their exact surface strings.
    public string[] RestoreSegment(
        IReadOnlyList<RawSpanToken> segment,
        ReadOnlySpan<double> csPost,
        bool unaccentedCsMsg,
        bool segmentEndsBeforePlaceholder,
        HashSet<string> englishContextTailOov,
        HashSet<string>? customKeepWords)
    {
        int m = segment.Count;
        if (m == 0) return [];

        var candidateLists = new List<(string Word, double Prob)>[m];

        for (int i = 0; i < m; i++)
        {
            var tok = segment[i];
            string w = tok.Lower;
            string low = w.ToLowerInvariant();
            double pCs = csPost[i];

            // Never overwrite explicit user-typed diacritics, custom KEEP/MAP
            // vocabulary, or English-context words.
            if (tok.HadCsDiacritics ||
                w != low ||
                (customKeepWords is not null && customKeepWords.Contains(w)) ||
                englishContextTailOov.Contains(low))
            {
                candidateLists[i] = [(w, CsUniByWord.GetValueOrDefault(low, OovProb))];
                continue;
            }

            if (IsUnambiguousStrippedCzech(low, pCs) &&
                TryGetStrippedCsVariants(low, out var strippedVars, out _))
            {
                // Keep only accented variants for an unambiguous stripped-CS key
                // (for example "dobre" -> ["dobře", "dobré"], "uz" -> ["už"]).
                var accOnly = new List<(string Word, double Prob)>(4);
                foreach (var v in strippedVars)
                {
                    if (v.Word != low)
                    {
                        accOnly.Add((v.Word, Math.Max(v.Prob, OovProb)));
                        if (accOnly.Count == 4) break;
                    }
                }
                candidateLists[i] = accOnly.Count > 0
                    ? accOnly
                    : [(w, CsUniByWord.GetValueOrDefault(low, OovProb))];
                continue;
            }

            // Ambiguous ASCII Czech homographs ("ze"/"že", "dal"/"dál", "rad"/"rád",
            // "domu"/"domů", "ji"/"jí", "mam"/"mám", "mel"/"měl"): disambiguate only
            // when the message is unaccented Czech and not English.
            bool followedByPlaceholder = (i == m - 1 && segmentEndsBeforePlaceholder);
            if (unaccentedCsMsg &&
                pCs >= 0.60 &&
                !(low == "ze" && followedByPlaceholder) &&
                !(IsKnownEnWord(low) && pCs < 0.72) &&
                CsByStrippedAscii.TryGetValue(low, out var homoVars) &&
                homoVars.Count > 1 &&
                homoVars.Any(v => v.Word != low))
            {
                var cands = new List<(string Word, double Prob)>(4);
                foreach (var v in homoVars)
                {
                    cands.Add((v.Word, Math.Max(v.Prob, OovProb)));
                    if (cands.Count == 4) break;
                }
                candidateLists[i] = cands;
                continue;
            }

            candidateLists[i] = [(w, CsUniByWord.GetValueOrDefault(low, OovProb))];
        }

        if (m == 1)
        {
            return [candidateLists[0][0].Word];
        }

        var dpScores = new double[m][];
        var dpBack = new int[m][];

        dpScores[0] = new double[candidateLists[0].Count];
        dpBack[0] = new int[candidateLists[0].Count];
        for (int c = 0; c < candidateLists[0].Count; c++)
        {
            dpScores[0][c] = Math.Log(Math.Max(candidateLists[0][c].Prob, 1e-12));
            dpBack[0][c] = -1;
        }

        for (int i = 1; i < m; i++)
        {
            var curCands = candidateLists[i];
            var prevCands = candidateLists[i - 1];
            dpScores[i] = new double[curCands.Count];
            dpBack[i] = new int[curCands.Count];

            for (int c = 0; c < curCands.Count; c++)
            {
                string curWord = curCands[c].Word;
                double curUni = curCands[c].Prob;
                double bestLogP = double.NegativeInfinity;
                int bestPrev = 0;

                for (int p = 0; p < prevCands.Count; p++)
                {
                    double trans = GetCsBigramProb(prevCands[p].Word, curWord, curUni);
                    double score = dpScores[i - 1][p] + Math.Log(Math.Max(trans, 1e-15));
                    if (score > bestLogP)
                    {
                        bestLogP = score;
                        bestPrev = p;
                    }
                }

                dpScores[i][c] = bestLogP;
                dpBack[i][c] = bestPrev;
            }
        }

        int bestLast = 0;
        for (int c = 1; c < dpScores[m - 1].Length; c++)
        {
            if (dpScores[m - 1][c] > dpScores[m - 1][bestLast])
                bestLast = c;
        }

        var result = new string[m];
        int curChoice = bestLast;
        for (int i = m - 1; i >= 0; i--)
        {
            result[i] = candidateLists[i][curChoice].Word;
            curChoice = dpBack[i][curChoice];
        }
        return result;
    }

    private double GetCsBigramProb(string prevWord, string word, double wordUni)
    {
        double u = Math.Max(wordUni, OovProb);
        if (!CsBigrams.TryGetValue(prevWord, out var entry))
            return CtxMiss * u;

        if (entry.Probs.TryGetValue(word, out double direct))
            return direct;

        double bo = entry.Gamma * u;
        if (entry.QMin > 0 && bo > 0)
            return (entry.QMin * bo) / (entry.QMin + bo);
        return bo;
    }

    public string ClassifyMessageLanguage(
        List<string[]> segments,
        double[] csPost,
        HashSet<string> customKeepWords)
    {
        int strongEn = 0;
        int strongCs = 0;
        int hmmEn = 0;
        int hmmCs = 0;
        double csSum = 0;
        int idx = 0;

        foreach (string[] seg in segments)
        {
            foreach (string rawTok in seg)
            {
                string tok = rawTok.ToLowerInvariant();
                double pCs = idx < csPost.Length ? csPost[idx] : 0.5;
                csSum += pCs;
                idx++;

                if (customKeepWords.Contains(rawTok) || customKeepWords.Contains(tok))
                {
                    if (ContainsCzechDiacritics(tok)) strongCs++;
                    continue;
                }

                if (ContainsCzechDiacritics(tok))
                {
                    strongCs++;
                    hmmCs++;
                    continue;
                }
                if (tok.Contains('\''))
                {
                    strongEn++;
                    hmmEn++;
                    continue;
                }

                if (pCs >= 0.65) hmmCs++;
                else if (pCs <= 0.35) hmmEn++;

                long enC = EnWords.GetValueOrDefault(tok);
                long csC = CsWords.GetValueOrDefault(tok);
                double pKeyEn = EnUniByKey.GetValueOrDefault(MatchKey(tok), 0);
                double pKeyCs = CsUniByKey.GetValueOrDefault(MatchKey(tok), 0);

                if (enC >= 5000 && csC == 0 && pKeyCs == 0)
                    strongEn++;
                else if (csC >= 5000 && enC == 0 && pKeyEn == 0)
                    strongCs++;
                else if (pKeyEn >= 25 * Math.Max(pKeyCs, OovProb) && enC >= 10000)
                    strongEn++;
                else if (pKeyCs >= 25 * Math.Max(pKeyEn, OovProb) && csC >= 10000)
                    strongCs++;
            }
        }

        if ((strongEn >= 1 && strongCs >= 1) || (hmmEn >= 2 && hmmCs >= 2))
            return "mixed";
        if (strongCs > strongEn) return "cs";
        if (strongEn > strongCs) return "en";

        double meanCs = idx > 0 ? csSum / idx : 0.5;
        return meanCs >= 0.5 ? "cs" : "en";
    }

    private static List<(string Word, long Count)> ReadWordPairsJs(string path)
    {
        byte[] fileBytes = File.ReadAllBytes(path);
        ReadOnlySpan<byte> payload = ExtractJsJsonPayload(fileBytes, path);

        var list = new List<(string, long)>(4096);
        var reader = new Utf8JsonReader(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"Expected JSON array in '{path}'.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) break;
            if (reader.TokenType != JsonTokenType.StartArray) continue;

            reader.Read();
            string word = reader.GetString() ?? "";
            reader.Read();
            long count = reader.GetInt64();
            reader.Read(); // EndArray
            if (word.Length > 0)
                list.Add((word, count));
        }

        return list;
    }

    private static void ReadBigramsJs(
        string path,
        Dictionary<string, double> uniByWord,
        Dictionary<string, BigramEntry> target)
    {
        byte[] fileBytes = File.ReadAllBytes(path);
        ReadOnlySpan<byte> payload = ExtractJsJsonPayload(fileBytes, path);

        var reader = new Utf8JsonReader(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"Expected JSON object in '{path}'.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            string head = (reader.GetString() ?? "").ToLowerInvariant();
            reader.Read();
            string packed = reader.GetString() ?? "";
            if (head.Length > 0 && packed.Length > 0)
                target[head] = DecodePackedBigram(packed, uniByWord);
        }
    }

    private static BigramEntry DecodePackedBigram(string packed, Dictionary<string, double> uniByWord)
    {
        string[] parts = packed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string header = parts[0];
        int cut0 = header.IndexOf('|');
        int cut1 = cut0 < 0 ? -1 : header.IndexOf('|', cut0 + 1);
        ReadOnlySpan<char> headCode = cut0 < 0 ? header.AsSpan() : header.AsSpan(0, cut0);
        double total = Math.Exp(double.Parse(headCode, CultureInfo.InvariantCulture) / QuantK);

        var probs = new Dictionary<string, double>(parts.Length, StringComparer.Ordinal);
        double seenLower = 0;
        double lastP = 1.0;

        for (int i = 1; i < parts.Length; i++)
        {
            string item = parts[i];
            int bar = item.LastIndexOf('|');
            if (bar <= 0) continue;
            string succ = item[..bar];
            double c = Math.Exp(double.Parse(item.AsSpan(bar + 1), CultureInfo.InvariantCulture) / QuantK);
            lastP = Math.Min(1.0, c / total);
            probs[succ] = lastP;
            seenLower += uniByWord.GetValueOrDefault(succ);
        }

        double gamma = CtxMiss;
        if (cut0 >= 0)
        {
            ReadOnlySpan<char> gSpan = cut1 < 0
                ? header.AsSpan(cut0 + 1)
                : header.AsSpan(cut0 + 1, cut1 - cut0 - 1);
            double rawGamma = Math.Min(1.0, Math.Exp(double.Parse(gSpan, CultureInfo.InvariantCulture) / QuantK));
            double unseenMass = Math.Max(0.05, 1.0 - seenLower);
            gamma = GammaScale * (rawGamma / unseenMass);
        }

        double qMin = cut1 >= 0
            ? Math.Min(1.0, Math.Exp(double.Parse(header.AsSpan(cut1 + 1), CultureInfo.InvariantCulture) / QuantK) / total)
            : lastP;

        return new BigramEntry
        {
            Probs = probs,
            Gamma = gamma,
            QMin = qMin,
        };
    }

    private static ReadOnlySpan<byte> ExtractJsJsonPayload(byte[] rawBytes, string path)
    {
        ReadOnlySpan<byte> markerStart = "JSON.parse(`"u8;
        ReadOnlySpan<byte> markerEnd = "`)"u8;

        ReadOnlySpan<byte> span = rawBytes;
        int start = span.IndexOf(markerStart);
        if (start < 0)
            throw new InvalidDataException($"Missing JSON.parse(`...`) wrapper in '{path}'.");
        start += markerStart.Length;

        int end = span.LastIndexOf(markerEnd);
        if (end < start)
            throw new InvalidDataException($"Unterminated JSON.parse(`...`) wrapper in '{path}'.");

        ReadOnlySpan<byte> slice = span[start..end];
        if (slice.IndexOf((byte)'\\') < 0)
            return slice;

        // Unescape JS template-literal escapes produced by tools/build-wordlists.py:
        // '\\' -> '\', '\`' -> '`', '\${' -> '${'.
        string text = Encoding.UTF8.GetString(slice)
            .Replace("\\${", "${", StringComparison.Ordinal)
            .Replace("\\`", "`", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text);
    }
}

internal readonly record struct NeighborMatch(string? Target, int TargetUserCount, EditKind Kind);

internal sealed class TypoMatcher
{
    private const int ExtIndexCapPerLang = 60_000;
    private const int DeleteBucketCap = 32;

    // Exact QWERTY key coordinates from qwerty-map.js (QWERTY_KEYS).
    private static readonly (char Key, double X, double Y)[] QwertyCoords =
    [
        ('q', 0.00, 0), ('w', 1.00, 0), ('e', 2.00, 0), ('r', 3.00, 0), ('t', 4.00, 0),
        ('y', 5.00, 0), ('u', 6.00, 0), ('i', 7.00, 0), ('o', 8.00, 0), ('p', 9.00, 0),
        ('a', 0.25, 1), ('s', 1.25, 1), ('d', 2.25, 1), ('f', 3.25, 1), ('g', 4.25, 1),
        ('h', 5.25, 1), ('j', 6.25, 1), ('k', 7.25, 1), ('l', 8.25, 1),
        ('z', 0.75, 2), ('x', 1.75, 2), ('c', 2.75, 2), ('v', 3.75, 2), ('b', 4.75, 2),
        ('n', 5.75, 2), ('m', 6.75, 2),
    ];

    private static readonly bool[,] QwertyNeighbors = BuildQwertyNeighborMatrix();

    private static readonly HashSet<string> CommonChatAbbreviations = new(StringComparer.Ordinal)
    {
        "jj", "nn", "jn", "nz", "njn", "mm", "hm", "hmm", "hmmm", "mhm",
        "xd", "gg", "wp", "pls", "plz", "thx", "tnx", "tysm", "btw", "nvm",
        "imo", "imho", "afaik", "fyi", "afk", "brb", "ngl", "smh", "irl",
        "tldr", "ikr", "ofc", "omw", "bcs", "cuz", "tho", "rn", "fr", "jk",
        "lmao", "rofl", "stfu", "gtg", "idk", "tbh", "omg", "wtf", "cc",
    };

    private sealed record IndexedWord(string Word, string Key, int UserCount, long StaticCount);

    private readonly List<IndexedWord> _words = [];
    private readonly Dictionary<string, List<int>> _byExactKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _byDelete1Key = new(StringComparer.Ordinal);

    private static bool[,] BuildQwertyNeighborMatrix()
    {
        var mat = new bool[26, 26];
        foreach (var a in QwertyCoords)
        {
            foreach (var b in QwertyCoords)
            {
                if (a.Key == b.Key) continue;
                double dx = a.X - b.X;
                double dy = a.Y - b.Y;
                // All adjacent keys on QWERTY_KEYS sit within Euclidean distance <= 1.25;
                // non-adjacent keys start at >= 1.60.
                if (dx * dx + dy * dy <= 1.8225)
                {
                    mat[a.Key - 'a', b.Key - 'a'] = true;
                }
            }
        }
        return mat;
    }

    public static bool IsQwertyNeighbor(char a, char b) =>
        char.IsAsciiLetterLower(a) && char.IsAsciiLetterLower(b) && QwertyNeighbors[a - 'a', b - 'a'];

    public static bool IsChatAbbreviation(string word) =>
        word.Length <= 2 || CommonChatAbbreviations.Contains(word);

    public static string FormatEditKind(EditKind kind) => kind switch
    {
        EditKind.Swap => "swap",
        EditKind.Qwerty => "qwerty",
        EditKind.Del => "del",
        EditKind.Ins => "ins",
        EditKind.Sub => "sub",
        _ => "edit",
    };

    public static TypoMatcher Build(PhonekeebLexicon lexicon, Dictionary<string, int> userKnownCounts)
    {
        var matcher = new TypoMatcher();
        var added = new HashSet<string>(StringComparer.Ordinal);

        void TryIndexWord(string word, int userCount, long staticCount)
        {
            if (!added.Add(word)) return;
            string key = PhonekeebLexicon.MatchKey(word);
            if (key.Length is < 2 or > 24) return;
            matcher.AddIndexedWord(new IndexedWord(word, key, userCount, staticCount));
        }

        // Index every known word observed in the user's own corpus first (sorted
        // by user count descending so delete buckets retain the user's top words).
        foreach (var (word, uCount) in userKnownCounts.OrderByDescending(kv => kv.Value))
        {
            long staticC = Math.Max(
                lexicon.EnWords.GetValueOrDefault(word),
                lexicon.CsWords.GetValueOrDefault(word));
            TryIndexWord(word, uCount, staticC);
        }

        // Add core + top extension entries so untyped dictionary neighbors are
        // still visible for NEAR:<target>(0x,...) informational hints.
        int enLim = Math.Min(ExtIndexCapPerLang, lexicon.EnOrdered.Count);
        for (int i = 0; i < enLim; i++)
        {
            var (w, c) = lexicon.EnOrdered[i];
            TryIndexWord(w, userKnownCounts.GetValueOrDefault(w), c);
        }

        int csLim = Math.Min(ExtIndexCapPerLang, lexicon.CsOrdered.Count);
        for (int i = 0; i < csLim; i++)
        {
            var (w, c) = lexicon.CsOrdered[i];
            TryIndexWord(w, userKnownCounts.GetValueOrDefault(w), c);
        }

        return matcher;
    }

    private void AddIndexedWord(IndexedWord entry)
    {
        int idx = _words.Count;
        _words.Add(entry);

        if (!_byExactKey.TryGetValue(entry.Key, out var exactList))
        {
            exactList = [];
            _byExactKey[entry.Key] = exactList;
        }
        if (exactList.Count < DeleteBucketCap)
            exactList.Add(idx);

        string k = entry.Key;
        if (k.Length < 3) return;
        for (int i = 0; i < k.Length; i++)
        {
            if (i > 0 && k[i] == k[i - 1]) continue;
            string del = string.Concat(k.AsSpan(0, i), k.AsSpan(i + 1));
            if (!_byDelete1Key.TryGetValue(del, out var delList))
            {
                delList = [];
                _byDelete1Key[del] = delList;
            }
            if (delList.Count < DeleteBucketCap)
                delList.Add(idx);
        }
    }

    public NeighborMatch FindBestNeighbor(string oovWord)
    {
        // Two-letter tokens ("jj", "nn", "xd") and established chat abbreviations
        // ("njn", "pls", "btw", "imho") are never treated as 1-edit word typos.
        if (oovWord.Length < 3 || IsChatAbbreviation(oovWord))
            return new NeighborMatch(null, 0, EditKind.None);

        string q = PhonekeebLexicon.MatchKey(oovWord);
        if (q.Length < 3)
            return new NeighborMatch(null, 0, EditKind.None);

        int bestIdx = -1;
        EditKind bestKind = EditKind.None;
        double bestRankScore = -1.0;

        void Consider(int idx, EditKind kind)
        {
            var cand = _words[idx];
            if (string.Equals(cand.Word, oovWord, StringComparison.Ordinal))
                return;

            double channelMult = kind switch
            {
                EditKind.Swap => 1.30,
                EditKind.Qwerty => 1.30,
                EditKind.Del => 1.12,
                EditKind.Ins => 1.12,
                _ => 1.00,
            };
            double score = (cand.UserCount * 1_000_000.0 + Math.Min(cand.StaticCount, 999_999L)) * channelMult;
            if (score > bestRankScore)
            {
                bestRankScore = score;
                bestIdx = idx;
                bestKind = kind;
            }
        }

        // 1. Missing-character slip in oovWord (|cand| == |q| + 1, e.g. "awkard" -> "awkward").
        if (_byDelete1Key.TryGetValue(q, out var delHits))
        {
            foreach (int idx in delHits)
            {
                if (_words[idx].Key.Length == q.Length + 1)
                    Consider(idx, EditKind.Del);
            }
        }

        // 2. Adjacent 2-character transposition (|cand| == |q|, e.g. "teh" -> "the").
        Span<char> swapBuf = stackalloc char[q.Length];
        q.AsSpan().CopyTo(swapBuf);
        for (int i = 0; i + 1 < q.Length; i++)
        {
            if (swapBuf[i] == swapBuf[i + 1]) continue;
            (swapBuf[i], swapBuf[i + 1]) = (swapBuf[i + 1], swapBuf[i]);
            string swapped = new(swapBuf);
            if (_byExactKey.TryGetValue(swapped, out var swapHits))
            {
                foreach (int idx in swapHits)
                    Consider(idx, EditKind.Swap);
            }
            (swapBuf[i], swapBuf[i + 1]) = (swapBuf[i + 1], swapBuf[i]);
        }

        // 3. Extra-character insertion ("kafickoo" -> "kafíčko") and 1-char
        //    substitution ("thw" -> "the" [qwerty], "definately" -> "definitely" [sub]).
        for (int i = 0; i < q.Length; i++)
        {
            string qDel = string.Concat(q.AsSpan(0, i), q.AsSpan(i + 1));

            if (qDel.Length >= 2 && _byExactKey.TryGetValue(qDel, out var insHits))
            {
                foreach (int idx in insHits)
                    Consider(idx, EditKind.Ins);
            }

            if (_byDelete1Key.TryGetValue(qDel, out var subHits))
            {
                foreach (int idx in subHits)
                {
                    string ck = _words[idx].Key;
                    if (ck.Length != q.Length || ck == q) continue;
                    if (TryGetSingleSubstitution(q, ck, out char ca, out char cb))
                    {
                        Consider(idx, IsQwertyNeighbor(ca, cb) ? EditKind.Qwerty : EditKind.Sub);
                    }
                }
            }
        }

        if (bestIdx < 0)
            return new NeighborMatch(null, 0, EditKind.None);

        var winner = _words[bestIdx];
        return new NeighborMatch(winner.Word, winner.UserCount, bestKind);
    }

    private static bool TryGetSingleSubstitution(string a, string b, out char ca, out char cb)
    {
        ca = '\0';
        cb = '\0';
        if (a.Length != b.Length) return false;
        int diffs = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                if (++diffs > 1) return false;
                ca = a[i];
                cb = b[i];
            }
        }
        return diffs == 1;
    }

    // Exact Damerau-Levenshtein (optimal string alignment with adjacent swaps)
    // bounded at maxDist for fast *correction token matching.
    public static int DamerauLevenshteinBounded(string a, string b, int maxDist)
    {
        if (a == b) return 0;
        int n = a.Length;
        int m = b.Length;
        if (Math.Abs(n - m) > maxDist) return maxDist + 1;
        if (n == 0) return m <= maxDist ? m : maxDist + 1;
        if (m == 0) return n <= maxDist ? n : maxDist + 1;

        Span<int> prev2 = stackalloc int[m + 1];
        Span<int> prev1 = stackalloc int[m + 1];
        Span<int> curr = stackalloc int[m + 1];

        for (int j = 0; j <= m; j++) prev1[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            int rowMin = curr[0];
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int val = Math.Min(
                    Math.Min(prev1[j] + 1, curr[j - 1] + 1),
                    prev1[j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    val = Math.Min(val, prev2[j - 2] + 1);
                }

                curr[j] = val;
                if (val < rowMin) rowMin = val;
            }

            if (rowMin > maxDist) return maxDist + 1;
            prev1.CopyTo(prev2);
            curr.CopyTo(prev1);
        }

        return prev1[m];
    }
}
