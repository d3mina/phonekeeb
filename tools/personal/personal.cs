#:property TargetFramework=net11.0
#:property Nullable=enable
#:property ImplicitUsings=enable

// Unified self-contained personalization pipeline runner (`tools/personal/personal.cs`).
//
// Drop your raw exports from Signal, Discord, Claude, or ChatGPT (or pre-exported
// .jsonl files) into ./input/ and run:
//   dotnet personal.cs
//
// Stages:
//   1. Extract only your own messages from Signal, Discord, Claude, and ChatGPT
//      exports in ./input/ without modifying ./input/, and scrub URLs, emails,
//      phone numbers, IBANs, secrets, file paths, and code blocks into
//      ./work/normalized/.
//   2. Generate emoji and context-trigger statistics from your pre-typos chat
//      messages into ./output/emoji-report.html (and ./work/emoji-summary.json).
//   3. Analyze typos and restore Czech diacritics while loading remembered word
//      decisions from ./work/decisions.tsv so only NEW recurring unknown words
//      are queued into ./work/review-words.tsv (for review-cards.html or
//      review-table.html).
//   4. Apply KEEP / DROP / REPLACE decisions and persist them in ./work/decisions.tsv.
//   5. Build ./output/personal-model.json, ./output/lm-en.personal.bin, and
//      ./output/lm-cs.personal.bin.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

return PersonalPipelineApp.Run(args);

internal enum InputSourceKind
{
    Ignore = 0,
    SignalMainJsonl,
    DiscordJson,
    ClaudeJson,
    ChatGptJson,
    UnifiedJsonl,
}

internal sealed class PipelineConfig
{
    public string? DiscordAuthor { get; set; }
    public string? SignalChats { get; set; }
}

internal sealed class PendingReviewState
{
    public string Sha256 { get; set; } = "";
    public int NewCount { get; set; }
    public long CreatedUnixSec { get; set; }
}

internal sealed class PipelineOptions
{
    public string Command = "run"; // "run" | "accept" | "emojis" | "import-decisions" | "status" | "help"
    public string? ImportDecisionsSource;

    public string? InputDir;
    public string? WorkDir;
    public string? OutputDir;
    public string? DataDir;
    public string? DecisionsPath;

    public string? DiscordAuthor;
    public string? SignalChats;
    public bool Reconfigure;
    public bool ForceIngest;
    public bool AcceptDefaults;
    public bool NonInteractiveYes;

    // Emoji statistics options
    public bool NoEmojis;
    public bool IncludeAiEmojis;
    public bool OpenEmojiReport;
    public string? EmojiMinHits;

    // Optional pass-through tuning flags for personal-typos.cs and personal-build.cs
    public string? AiWeight;
    public string? CsShare;
    public string? CsBoost;
    public string? HalfLifeDays;
    public string? TargetTokens;
    public string? MaxEvalTokens;
    public string? MaxNeuralTokens;
    public string? Steps;
    public bool KeepHoldout;
}

internal static class PersonalPipelineApp
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Run(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        string rootDir = GetScriptDirectory();
        PipelineOptions opts;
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

        if (opts.Command == "help")
        {
            PrintUsage(Console.Out);
            return 0;
        }

        string inputDir = Path.GetFullPath(opts.InputDir ?? Path.Combine(rootDir, "input"));
        string workDir = Path.GetFullPath(opts.WorkDir ?? Path.Combine(rootDir, "work"));
        string outputDir = Path.GetFullPath(opts.OutputDir ?? Path.Combine(rootDir, "output"));
        string decisionsPath = Path.GetFullPath(opts.DecisionsPath ?? Path.Combine(workDir, "decisions.tsv"));
        string reviewPath = Path.Combine(workDir, "review-words.tsv");
        string preloadJsPath = Path.Combine(workDir, "review-words.data.js");
        string pendingPath = Path.Combine(workDir, "pending-review.json");
        string configPath = Path.Combine(workDir, "config.json");
        string manifestPath = Path.Combine(workDir, "ingest-manifest.json");
        string normalizedDir = Path.Combine(workDir, "normalized");

        if (opts.Command == "import-decisions")
        {
            return RunImportDecisions(opts.ImportDecisionsSource!, decisionsPath);
        }

        if (opts.Command == "status")
        {
            return RunStatus(inputDir, workDir, outputDir, decisionsPath, reviewPath);
        }

        string dataDir;
        try
        {
            dataDir = ResolveDataDir(opts.DataDir, rootDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }

        string dotnetBin = ResolveDotnetHost();

        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(outputDir);

        // Step 0: Harvest any reviewed review-words.tsv (saved either at ./review-words.tsv
        // next to review-cards.html or at ./work/review-words.tsv) into ./work/decisions.tsv
        // before running analyze so user decisions are never overwritten.
        if (opts.Command != "emojis")
        {
            bool forceAcceptPending = opts.Command == "accept" || opts.AcceptDefaults;
            HarvestCompletedReviewIfReady(rootDir, reviewPath, pendingPath, decisionsPath, forceAcceptPending);
        }

        // Step 1: Discover and classify raw exports in ./input/.
        var classified = ScanInputDirectory(inputDir);
        int totalSources = classified.SignalFiles.Count
            + classified.DiscordFiles.Count
            + classified.ClaudeFiles.Count
            + classified.ChatGptFiles.Count
            + classified.UnifiedJsonlFiles.Count;

        if (totalSources == 0)
        {
            Console.WriteLine($"No export files found in: {inputDir}");
            Console.WriteLine();
            Console.WriteLine("Drop one or more of your exports into ./input/ (subfolders or flat files both work):");
            Console.WriteLine("  - Signal  : exported backup folder (metadata.json + main.jsonl)");
            Console.WriteLine("  - Discord : DiscordChatExporter .json file(s)");
            Console.WriteLine("  - Claude  : takeout conversations.json (or unzipped folder)");
            Console.WriteLine("  - ChatGPT : takeout conversations.json / conversations-NNN.json (or unzipped folder)");
            Console.WriteLine("  - JSONL   : pre-exported {\"ts\":...,\"src\":...,\"text\":...} .jsonl file(s)");
            Console.WriteLine();
            Console.WriteLine("Then run:  dotnet personal.cs");
            return opts.InputDir is not null ? 2 : 0;
        }

        PipelineConfig config = LoadConfig(configPath);
        if (!string.IsNullOrWhiteSpace(opts.DiscordAuthor))
        {
            config.DiscordAuthor = opts.DiscordAuthor.Trim();
            SaveConfig(configPath, config);
        }
        if (!string.IsNullOrWhiteSpace(opts.SignalChats))
        {
            config.SignalChats = opts.SignalChats.Trim();
            SaveConfig(configPath, config);
        }

        string currentFingerprint = ComputeIngestFingerprint(inputDir, classified, config);
        List<string> normalizedFiles = GetNormalizedJsonlFiles(normalizedDir);
        bool canReuseNormalized = !opts.ForceIngest
            && !opts.Reconfigure
            && normalizedFiles.Count > 0
            && File.Exists(manifestPath)
            && string.Equals(File.ReadAllText(manifestPath, Encoding.UTF8).Trim(), currentFingerprint, StringComparison.Ordinal);

        if (canReuseNormalized)
        {
            Console.WriteLine($"=== [1/5] Ingest: reusing {normalizedFiles.Count} normalized file(s) ({totalSources} source export(s) unchanged) ===");
        }
        else
        {
            Console.WriteLine($"=== [1/5] Ingest & PII scrub ({totalSources} export file(s) in input/) ===");
            int ingestRc = RunIngestAndClean(
                dotnetBin,
                rootDir,
                inputDir,
                workDir,
                normalizedDir,
                configPath,
                config,
                classified,
                opts);
            if (ingestRc != 0)
            {
                return ingestRc;
            }

            normalizedFiles = GetNormalizedJsonlFiles(normalizedDir);
            if (normalizedFiles.Count == 0)
            {
                Console.Error.WriteLine("Error: 0 non-empty messages remained after extraction and PII cleanup.");
                return 2;
            }

            currentFingerprint = ComputeIngestFingerprint(inputDir, classified, config);
            File.WriteAllText(manifestPath, currentFingerprint + "\n", Utf8NoBom);
        }

        // Step 2: Generate emoji & context-trigger statistics from pre-typos chat messages
        // (emojis are stripped by personal-typos in Steps 3-4, so we run this directly on
        // work/normalized/ right after PII scrubbing).
        string emojiHtmlPath = Path.Combine(outputDir, "emoji-report.html");
        string emojiSummaryPath = Path.Combine(workDir, "emoji-summary.json");
        bool runEmojisOnly = opts.Command == "emojis";
        bool hasEmojiCandidateFiles = opts.IncludeAiEmojis || normalizedFiles.Any(static f => !LooksLikeAiNormalizedFile(Path.GetFileName(f)));

        if (runEmojisOnly || !opts.NoEmojis)
        {
            Console.WriteLine();
            if (!hasEmojiCandidateFiles)
            {
                Console.WriteLine("=== [2/5] Emoji statistics: skipped (no Signal/Discord chat files; pass --include-ai to inspect AI prompts) ===");
                if (runEmojisOnly) return 0;
            }
            else if (!runEmojisOnly && canReuseNormalized && !opts.OpenEmojiReport && File.Exists(emojiHtmlPath))
            {
                Console.WriteLine($"=== [2/5] Emoji statistics: reusing {emojiHtmlPath} (inputs unchanged) ===");
            }
            else
            {
                Console.WriteLine("=== [2/5] Emoji & context statistics (Signal / Discord) ===");
                var emojiArgs = new List<string>
                {
                    Path.Combine(rootDir, "personal-emojis.cs"),
                    "--out", emojiHtmlPath,
                    "--summary-json", emojiSummaryPath,
                };
                if (!runEmojisOnly) emojiArgs.Add("--quiet-summary");
                if (opts.IncludeAiEmojis) emojiArgs.Add("--include-ai");
                if (opts.OpenEmojiReport) emojiArgs.Add("--open");
                AddOptionIfSet(emojiArgs, "--min-hits", opts.EmojiMinHits);
                emojiArgs.AddRange(normalizedFiles);

                int emojiRc = RunChildDotnet(dotnetBin, emojiArgs, rootDir);
                if (emojiRc != 0)
                {
                    return emojiRc;
                }
            }

            if (runEmojisOnly)
            {
                return 0;
            }
        }

        // Step 3: Run incremental typo analysis against persistent work/decisions.tsv.
        Console.WriteLine();
        Console.WriteLine("=== [3/5] Analyze typos & restore Czech diacritics ===");
        var analyzeArgs = new List<string>
        {
            Path.Combine(rootDir, "personal-typos.cs"),
            "analyze",
            "--data", dataDir,
            "--decisions", decisionsPath,
            "--out-dir", workDir,
        };
        if (!string.IsNullOrWhiteSpace(opts.AiWeight))
        {
            analyzeArgs.Add("--ai-weight");
            analyzeArgs.Add(opts.AiWeight);
        }
        analyzeArgs.AddRange(normalizedFiles);

        int analyzeRc = RunChildDotnet(dotnetBin, analyzeArgs, rootDir);
        if (analyzeRc != 0)
        {
            return analyzeRc;
        }

        int newReviewCount = CountTsvDataRows(reviewPath);
        int rememberedCount = CountTsvDataRows(decisionsPath);

        if (newReviewCount > 0)
        {
            if (opts.AcceptDefaults || opts.Command == "accept")
            {
                int accepted = MergeTsvIntoDecisions(reviewPath, decisionsPath);
                DeleteIfExists(pendingPath);
                rememberedCount = CountTsvDataRows(decisionsPath);
                Console.WriteLine($"Auto-accepted {accepted} new word decision(s) into {decisionsPath} (total remembered: {rememberedCount}).");
            }
            else
            {
                SavePendingReviewState(pendingPath, reviewPath, newReviewCount);
                Console.WriteLine();
                Console.WriteLine($"=== Action required: review {newReviewCount} NEW word(s) ({rememberedCount} already remembered) ===");
                Console.WriteLine($"  1. Open {Path.Combine(rootDir, "review-cards.html")} (rapid keyboard cards)");
                Console.WriteLine($"     or   {Path.Combine(rootDir, "review-table.html")} (spreadsheet table)");
                Console.WriteLine($"     (or edit {reviewPath} in any text editor).");
                Console.WriteLine("  2. Choose KEEP, DROP, or REPLACE:<word> (Ctrl+S to save review-words.tsv).");
                Console.WriteLine("  3. Run `dotnet personal.cs` again to build your models");
                Console.WriteLine("     (or run `dotnet personal.cs accept` to accept the suggested defaults as-is).");
                return 0;
            }
        }
        else
        {
            DeleteIfExists(pendingPath);
            Console.WriteLine($"No new unknown words to review ({rememberedCount} previous decision(s) remembered).");
        }

        // Step 4: Apply cumulative decisions to produce cleaned-messages.jsonl + approved-words.json.
        Console.WriteLine();
        Console.WriteLine("=== [4/5] Apply vocabulary & typo decisions ===");
        string cleanedMessagesPath = Path.Combine(workDir, "cleaned-messages.jsonl");
        string approvedWordsPath = Path.Combine(workDir, "approved-words.json");

        var applyArgs = new List<string>
        {
            Path.Combine(rootDir, "personal-typos.cs"),
            "apply",
            "--data", dataDir,
            "--decisions", decisionsPath,
            "--review", reviewPath,
            "--out", cleanedMessagesPath,
            "--approved-out", approvedWordsPath,
        };
        if (!string.IsNullOrWhiteSpace(opts.AiWeight))
        {
            applyArgs.Add("--ai-weight");
            applyArgs.Add(opts.AiWeight);
        }
        applyArgs.AddRange(normalizedFiles);

        int applyRc = RunChildDotnet(dotnetBin, applyArgs, rootDir);
        if (applyRc != 0)
        {
            return applyRc;
        }

        // Clear the active review queue now that every reviewed row is persisted in decisions.tsv.
        int finalRemembered = CountTsvDataRows(decisionsPath);
        WriteEmptyReviewQueue(reviewPath, preloadJsPath, finalRemembered);
        DeleteIfExists(pendingPath);

        // Step 5: Build personal-model.json + lm-en.personal.bin + lm-cs.personal.bin into ./output/.
        Console.WriteLine();
        Console.WriteLine("=== [5/5] Build personal-model.json and StripedLM neural .bin files ===");
        string reportJsonPath = Path.Combine(workDir, "report.json");
        var buildArgs = new List<string>
        {
            Path.Combine(rootDir, "personal-build.cs"),
            "--messages", cleanedMessagesPath,
            "--approved", approvedWordsPath,
            "--data-dir", dataDir,
            "--out-dir", outputDir,
            "--report-json", reportJsonPath,
            "--no-readme",
        };
        AddOptionIfSet(buildArgs, "--cs-share", opts.CsShare);
        AddOptionIfSet(buildArgs, "--cs-boost", opts.CsBoost);
        AddOptionIfSet(buildArgs, "--half-life-days", opts.HalfLifeDays);
        AddOptionIfSet(buildArgs, "--target-tokens", opts.TargetTokens);
        AddOptionIfSet(buildArgs, "--max-eval-tokens", opts.MaxEvalTokens);
        AddOptionIfSet(buildArgs, "--max-neural-tokens", opts.MaxNeuralTokens);
        AddOptionIfSet(buildArgs, "--steps", opts.Steps);
        if (opts.KeepHoldout) buildArgs.Add("--keep-holdout");

        int buildRc = RunChildDotnet(dotnetBin, buildArgs, rootDir);
        if (buildRc != 0)
        {
            return buildRc;
        }

        Console.WriteLine();
        Console.WriteLine("=== Pipeline complete ===");
        Console.WriteLine($"Remembered word decisions : {decisionsPath} ({finalRemembered} words)");
        Console.WriteLine($"Final outputs ready in    : {outputDir}");
        Console.WriteLine($"  - {Path.Combine(outputDir, "personal-model.json")}");
        Console.WriteLine($"  - {Path.Combine(outputDir, "lm-en.personal.bin")}");
        Console.WriteLine($"  - {Path.Combine(outputDir, "lm-cs.personal.bin")}");
        if (File.Exists(emojiHtmlPath))
        {
            Console.WriteLine($"  - {emojiHtmlPath}");
        }
        return 0;
    }

    private static bool LooksLikeAiNormalizedFile(string fileName) =>
        fileName.StartsWith("claude", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("chatgpt", StringComparison.OrdinalIgnoreCase) ||
        fileName.StartsWith("gpt", StringComparison.OrdinalIgnoreCase);

    private static void AddOptionIfSet(List<string> list, string flag, string? val)
    {
        if (!string.IsNullOrWhiteSpace(val))
        {
            list.Add(flag);
            list.Add(val);
        }
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Unified Phonekeeb & QType Personalization Pipeline (.NET 11)");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  dotnet personal.cs                         Run full pipeline (input/ -> work/ -> output/)");
        writer.WriteLine("  dotnet personal.cs accept                  Accept pending review-words.tsv defaults and finish build");
        writer.WriteLine("  dotnet personal.cs emojis [--open]         Generate (or refresh) output/emoji-report.html only");
        writer.WriteLine("  dotnet personal.cs import-decisions <tsv>  Import an existing review-words.tsv into work/decisions.tsv");
        writer.WriteLine("  dotnet personal.cs status                  Show input exports, remembered decisions, and output status");
        writer.WriteLine("  dotnet personal.cs help                    Show this help");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --input <dir>              Input exports directory (default: ./input)");
        writer.WriteLine("  --work <dir>               Intermediate work & persistent decisions dir (default: ./work)");
        writer.WriteLine("  --output <dir>             Final model & report output directory (default: ./output)");
        writer.WriteLine("  --decisions <tsv>          Persistent KEEP/DROP/REPLACE file (default: ./work/decisions.tsv)");
        writer.WriteLine("  --discord-author <id|name> Discord username, nickname, or user ID (saved for future runs)");
        writer.WriteLine("  --signal-chats <spec>      Signal chats: 'all', '1,3,5', or '-2' (saved for future runs)");
        writer.WriteLine("  --reconfigure              Re-prompt for Discord author and Signal chat selection");
        writer.WriteLine("  --accept-defaults          Auto-accept suggested KEEP/DROP defaults without pausing");
        writer.WriteLine("  --no-emojis                Skip emoji statistics generation during full run");
        writer.WriteLine("  --include-ai               Include Claude/ChatGPT messages in emoji statistics");
        writer.WriteLine("  --min-hits <n>             Minimum trigger hits for emoji report (default: 3)");
        writer.WriteLine("  --open                     Open output/emoji-report.html in default browser when generated");
        writer.WriteLine("  --force                    Re-extract input/ even when unchanged");
        writer.WriteLine("  -y, --yes                  Non-interactive mode (auto-select all outgoing Signal & DM self)");
        writer.WriteLine("  --ai-weight <0..1>         AI prompt weight vs human chat 1.0 (default: 0.5)");
        writer.WriteLine("  --cs-share <0..1>          Target Czech share in PersonalModel (default: 0.40)");
        writer.WriteLine("  --half-life-days <days>    Recency half-life in days (default: 540)");
        writer.WriteLine("  --target-tokens <count>    PersonalModel token budget < 50000 (default: 35000)");
        writer.WriteLine("  --max-eval-tokens <count>  Max held-out eval tokens per language (default: 5000)");
        writer.WriteLine("  --max-neural-tokens <n>    Max neural training positions per language (default: 200000)");
        writer.WriteLine("  --steps <count>            StripedLM head fine-tuning steps (default: 16)");
    }

    private static PipelineOptions ParseArgs(string[] args)
    {
        var opts = new PipelineOptions();
        int i = 0;

        if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            string sub = args[0].ToLowerInvariant();
            switch (sub)
            {
                case "run":
                    opts.Command = "run";
                    i = 1;
                    break;
                case "accept" or "continue":
                    opts.Command = "accept";
                    i = 1;
                    break;
                case "emojis" or "emoji":
                    opts.Command = "emojis";
                    i = 1;
                    break;
                case "import-decisions":
                    opts.Command = "import-decisions";
                    if (args.Length < 2 || args[1].StartsWith('-'))
                        throw new ArgumentException("'import-decisions' requires a path to an existing .tsv file.");
                    opts.ImportDecisionsSource = args[1];
                    i = 2;
                    break;
                case "status":
                    opts.Command = "status";
                    i = 1;
                    break;
                case "help":
                    opts.Command = "help";
                    return opts;
                default:
                    throw new ArgumentException($"Unknown subcommand '{args[0]}'. Run 'dotnet personal.cs help'.");
            }
        }

        for (; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help")
            {
                opts.Command = "help";
                return opts;
            }

            string NextVal()
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value after '{a}'.");
                return args[++i];
            }

            switch (a)
            {
                case "--input":
                    opts.InputDir = NextVal();
                    break;
                case "--work":
                    opts.WorkDir = NextVal();
                    break;
                case "--output" or "--out-dir":
                    opts.OutputDir = NextVal();
                    break;
                case "--data" or "--data-dir":
                    opts.DataDir = NextVal();
                    break;
                case "--decisions":
                    opts.DecisionsPath = NextVal();
                    break;
                case "--discord-author":
                    opts.DiscordAuthor = NextVal();
                    break;
                case "--signal-chats":
                    opts.SignalChats = NextVal();
                    break;
                case "--reconfigure":
                    opts.Reconfigure = true;
                    break;
                case "--force":
                    opts.ForceIngest = true;
                    break;
                case "--accept-defaults" or "--skip-review":
                    opts.AcceptDefaults = true;
                    break;
                case "--no-emojis":
                    opts.NoEmojis = true;
                    break;
                case "--include-ai":
                    opts.IncludeAiEmojis = true;
                    break;
                case "--open":
                    opts.OpenEmojiReport = true;
                    break;
                case "--min-hits":
                    opts.EmojiMinHits = NextVal();
                    break;
                case "-y" or "--yes":
                    opts.NonInteractiveYes = true;
                    break;
                case "--ai-weight":
                    opts.AiWeight = NextVal();
                    break;
                case "--cs-share":
                    opts.CsShare = NextVal();
                    break;
                case "--cs-boost":
                    opts.CsBoost = NextVal();
                    break;
                case "--half-life-days":
                    opts.HalfLifeDays = NextVal();
                    break;
                case "--target-tokens":
                    opts.TargetTokens = NextVal();
                    break;
                case "--max-eval-tokens":
                    opts.MaxEvalTokens = NextVal();
                    break;
                case "--max-neural-tokens":
                    opts.MaxNeuralTokens = NextVal();
                    break;
                case "--steps":
                    opts.Steps = NextVal();
                    break;
                case "--keep-holdout":
                    opts.KeepHoldout = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{a}'.");
            }
        }

        return opts;
    }

    private static int RunImportDecisions(string sourceTsv, string decisionsPath)
    {
        string fullSrc = Path.GetFullPath(sourceTsv);
        if (!File.Exists(fullSrc))
        {
            Console.Error.WriteLine($"Error: TSV file not found: '{fullSrc}'.");
            return 2;
        }

        int imported = MergeTsvIntoDecisions(fullSrc, decisionsPath);
        int total = CountTsvDataRows(decisionsPath);
        Console.WriteLine($"Imported {imported} word decision(s) into {decisionsPath} (total remembered: {total}).");
        return 0;
    }

    private static int RunStatus(
        string inputDir,
        string workDir,
        string outputDir,
        string decisionsPath,
        string reviewPath)
    {
        var classified = ScanInputDirectory(inputDir);
        Console.WriteLine("=== Personalization Pipeline Status ===");
        Console.WriteLine($"Input folder  ({inputDir}):");
        Console.WriteLine($"  Signal backups      : {classified.SignalFiles.Count}");
        Console.WriteLine($"  Discord JSON files  : {classified.DiscordFiles.Count}");
        Console.WriteLine($"  Claude JSON files   : {classified.ClaudeFiles.Count}");
        Console.WriteLine($"  ChatGPT JSON files  : {classified.ChatGptFiles.Count}");
        Console.WriteLine($"  Pre-exported JSONL  : {classified.UnifiedJsonlFiles.Count}");
        Console.WriteLine($"Work folder   ({workDir}):");
        Console.WriteLine($"  Remembered decisions: {CountTsvDataRows(decisionsPath)} ({decisionsPath})");
        Console.WriteLine($"  Pending new review  : {CountTsvDataRows(reviewPath)} ({reviewPath})");
        Console.WriteLine($"Output folder ({outputDir}):");
        foreach (string name in new[] { "personal-model.json", "lm-en.personal.bin", "lm-cs.personal.bin", "emoji-report.html" })
        {
            string p = Path.Combine(outputDir, name);
            if (File.Exists(p))
            {
                double kib = new FileInfo(p).Length / 1024.0;
                Console.WriteLine($"  [ready]   {name} ({kib:F1} KiB)");
            }
            else
            {
                Console.WriteLine($"  [missing] {name}");
            }
        }
        return 0;
    }

    private static int RunIngestAndClean(
        string dotnetBin,
        string rootDir,
        string inputDir,
        string workDir,
        string normalizedDir,
        string configPath,
        PipelineConfig config,
        ClassifiedInputs classified,
        PipelineOptions opts)
    {
        string rawStageDir = Path.Combine(workDir, "raw-stage");
        RecreateEmptyDirectory(rawStageDir);
        RecreateEmptyDirectory(normalizedDir);

        try
        {
            // 1. Signal raw exports
            for (int idx = 0; idx < classified.SignalFiles.Count; idx++)
            {
                string sigPath = classified.SignalFiles[idx];
                string sigSubOut = Path.Combine(rawStageDir, $"sig_{idx}");
                Directory.CreateDirectory(sigSubOut);
                string selSaveFile = Path.Combine(workDir, ".signal-selection.tmp");
                DeleteIfExists(selSaveFile);

                var sigArgs = new List<string>
                {
                    Path.Combine(rootDir, "signal-export.cs"),
                    sigPath,
                    "-o", sigSubOut,
                    "--quiet-names",
                    "--save-selection", selSaveFile,
                };

                string? effectiveSignalChats = opts.Reconfigure ? null : config.SignalChats;
                if (!string.IsNullOrWhiteSpace(effectiveSignalChats))
                {
                    sigArgs.Add("--chats");
                    sigArgs.Add(effectiveSignalChats);
                }
                else if (opts.NonInteractiveYes || Console.IsInputRedirected)
                {
                    sigArgs.Add("--chats");
                    sigArgs.Add("all");
                }

                int rc = RunChildDotnet(dotnetBin, sigArgs, rootDir);
                if (rc != 0) return rc;

                if (File.Exists(selSaveFile))
                {
                    string saved = File.ReadAllText(selSaveFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(saved))
                    {
                        config.SignalChats = saved;
                        SaveConfig(configPath, config);
                    }
                    DeleteIfExists(selSaveFile);
                }

                foreach (string f in Directory.EnumerateFiles(sigSubOut, "*.jsonl"))
                {
                    string dest = Path.Combine(rawStageDir, $"signal_{idx}_{Path.GetFileName(f)}");
                    File.Move(f, dest, overwrite: true);
                }
                Directory.Delete(sigSubOut, recursive: true);
            }

            // 2. DiscordChatExporter JSON files
            if (classified.DiscordFiles.Count > 0)
            {
                string authorSaveFile = Path.Combine(workDir, ".discord-author.tmp");
                DeleteIfExists(authorSaveFile);

                var discArgs = new List<string>
                {
                    Path.Combine(rootDir, "discord-export.cs"),
                    "-o", rawStageDir,
                    "--no-samples",
                    "--quiet-names",
                    "--save-author", authorSaveFile,
                };

                string? effectiveAuthor = opts.Reconfigure ? null : config.DiscordAuthor;
                if (!string.IsNullOrWhiteSpace(effectiveAuthor))
                {
                    discArgs.Add("--author");
                    discArgs.Add(effectiveAuthor);
                }
                else if (opts.NonInteractiveYes || Console.IsInputRedirected)
                {
                    discArgs.Add("--auto-self");
                }

                discArgs.AddRange(classified.DiscordFiles);

                int rc = RunChildDotnet(dotnetBin, discArgs, rootDir);
                if (rc != 0) return rc;

                if (File.Exists(authorSaveFile))
                {
                    string saved = File.ReadAllText(authorSaveFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(saved))
                    {
                        config.DiscordAuthor = saved;
                        SaveConfig(configPath, config);
                    }
                    DeleteIfExists(authorSaveFile);
                }
            }

            // 3. Claude conversations JSON files
            if (classified.ClaudeFiles.Count > 0)
            {
                var claudeArgs = new List<string>
                {
                    Path.Combine(rootDir, "claude-export.cs"),
                    "-o", Path.Combine(rawStageDir, "claude_messages.jsonl"),
                };
                claudeArgs.AddRange(classified.ClaudeFiles);
                int rc = RunChildDotnet(dotnetBin, claudeArgs, rootDir);
                if (rc != 0) return rc;
            }

            // 4. ChatGPT conversations JSON files
            if (classified.ChatGptFiles.Count > 0)
            {
                var gptArgs = new List<string>
                {
                    Path.Combine(rootDir, "chatgpt-export.cs"),
                    "-o", Path.Combine(rawStageDir, "chatgpt_messages.jsonl"),
                };
                gptArgs.AddRange(classified.ChatGptFiles);
                int rc = RunChildDotnet(dotnetBin, gptArgs, rootDir);
                if (rc != 0) return rc;
            }

            // 5. Pre-exported unified .jsonl files (copied into raw-stage without mutating input/)
            for (int idx = 0; idx < classified.UnifiedJsonlFiles.Count; idx++)
            {
                string srcFile = classified.UnifiedJsonlFiles[idx];
                string rel = Path.GetRelativePath(inputDir, srcFile);
                string hint = InferSourcePrefixFromRelativePath(rel);
                string safeStem = SanitizeStem(Path.GetFileNameWithoutExtension(srcFile));
                string destName = $"{hint}_{idx:D3}_{safeStem}.jsonl";
                File.Copy(srcFile, Path.Combine(rawStageDir, destName), overwrite: true);
            }

            List<string> rawJsonls = Directory.EnumerateFiles(rawStageDir, "*.jsonl", SearchOption.TopDirectoryOnly)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (rawJsonls.Count == 0)
            {
                return 0;
            }

            // 6. Scrub PII, URLs, emails, phone numbers, IBANs, secrets, paths, and fenced code blocks.
            var cleanArgs = new List<string>
            {
                Path.Combine(rootDir, "jsonl-clean.cs"),
                rawStageDir,
                "-o", normalizedDir,
            };
            return RunChildDotnet(dotnetBin, cleanArgs, rootDir);
        }
        finally
        {
            if (Directory.Exists(rawStageDir))
            {
                try { Directory.Delete(rawStageDir, recursive: true); } catch { }
            }
        }
    }

    private static void HarvestCompletedReviewIfReady(
        string rootDir,
        string workReviewPath,
        string pendingPath,
        string decisionsPath,
        bool forceAccept)
    {
        // 1. Browser Save-As often saves review-words.tsv right next to review-cards.html
        //    at the root of tools/personal/. Pick it up automatically if present.
        string rootReviewPath = Path.Combine(rootDir, "review-words.tsv");
        if (File.Exists(rootReviewPath))
        {
            int count = CountTsvDataRows(rootReviewPath);
            if (count > 0)
            {
                int merged = MergeTsvIntoDecisions(rootReviewPath, decisionsPath);
                Console.WriteLine($"Imported {merged} reviewed word decision(s) from ./review-words.tsv -> {decisionsPath}");
            }
            DeleteIfExists(rootReviewPath);
            DeleteIfExists(pendingPath);
            return;
        }

        // 2. Check ./work/review-words.tsv.
        if (!File.Exists(workReviewPath))
        {
            return;
        }

        int workRows = CountTsvDataRows(workReviewPath);
        if (workRows == 0)
        {
            DeleteIfExists(pendingPath);
            return;
        }

        bool hasReviewedHeader = HasReviewedStatusHeader(workReviewPath);
        PendingReviewState? pending = LoadPendingReviewState(pendingPath);
        bool modifiedSincePrompt = pending is null || !string.Equals(pending.Sha256, ComputeFileSha256(workReviewPath), StringComparison.OrdinalIgnoreCase);

        if (forceAccept || hasReviewedHeader || modifiedSincePrompt)
        {
            int merged = MergeTsvIntoDecisions(workReviewPath, decisionsPath);
            DeleteIfExists(pendingPath);
            Console.WriteLine($"Saved {merged} reviewed word decision(s) into {decisionsPath} (total remembered: {CountTsvDataRows(decisionsPath)}).");
        }
    }

    private static bool HasReviewedStatusHeader(string tsvPath)
    {
        foreach (string line in File.ReadLines(tsvPath, Encoding.UTF8))
        {
            string t = line.Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (!t.StartsWith('#')) break;
            if (t.StartsWith("# status: reviewed", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int CountTsvDataRows(string tsvPath)
    {
        if (!File.Exists(tsvPath)) return 0;
        int count = 0;
        foreach (string line in File.ReadLines(tsvPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string t = line.Trim();
            if (t.StartsWith('#')) continue;
            string[] cols = line.Split('\t');
            if (cols.Length < 2) continue;
            if (cols[0].Trim().Equals("action", StringComparison.OrdinalIgnoreCase) &&
                cols[1].Trim().Equals("word", StringComparison.OrdinalIgnoreCase))
                continue;
            if (cols[1].Trim().Length > 0) count++;
        }
        return count;
    }

    private static int MergeTsvIntoDecisions(string incomingTsvPath, string decisionsPath)
    {
        var orderedKeys = new List<string>();
        var rowsByKey = new Dictionary<string, string>(StringComparer.Ordinal);

        void LoadIntoMap(string path, out int loadedCount)
        {
            loadedCount = 0;
            if (!File.Exists(path)) return;
            foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(rawLine)) continue;
                string t = rawLine.Trim();
                if (t.StartsWith('#')) continue;
                string[] cols = rawLine.Split('\t');
                if (cols.Length < 2) continue;
                string act = cols[0].Trim();
                string wordRaw = cols[1].Trim();
                if (act.Equals("action", StringComparison.OrdinalIgnoreCase) &&
                    wordRaw.Equals("word", StringComparison.OrdinalIgnoreCase))
                    continue;
                string key = wordRaw.Normalize(NormalizationForm.FormC).ToLowerInvariant();
                if (key.Length == 0) continue;

                // Normalize REPLACE:<target> and MAP:<target> consistently while validating action syntax.
                string normAction;
                if (act.Equals("KEEP", StringComparison.OrdinalIgnoreCase))
                {
                    normAction = "KEEP";
                }
                else if (act.Equals("DROP", StringComparison.OrdinalIgnoreCase))
                {
                    normAction = "DROP";
                }
                else if (act.StartsWith("MAP:", StringComparison.OrdinalIgnoreCase) ||
                         act.StartsWith("REPLACE:", StringComparison.OrdinalIgnoreCase))
                {
                    string target = act[(act.IndexOf(':') + 1)..].Trim();
                    normAction = target.Length == 0 ? "DROP" : "MAP:" + target;
                }
                else
                {
                    continue;
                }

                string[] normalizedCols = new string[7];
                normalizedCols[0] = normAction;
                normalizedCols[1] = wordRaw.Normalize(NormalizationForm.FormC);
                for (int c = 2; c < 7; c++)
                {
                    normalizedCols[c] = c < cols.Length ? cols[c].Trim() : "";
                }

                if (!rowsByKey.ContainsKey(key))
                {
                    orderedKeys.Add(key);
                }
                rowsByKey[key] = string.Join('\t', normalizedCols);
                loadedCount++;
            }
        }

        LoadIntoMap(decisionsPath, out _);
        LoadIntoMap(incomingTsvPath, out int incomingLoaded);

        string? dir = Path.GetDirectoryName(decisionsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var sw = new StreamWriter(decisionsPath, append: false, Utf8NoBom);
        sw.NewLine = "\n";
        sw.WriteLine("# Persistent personal vocabulary and typo decisions (remembered across runs).");
        sw.WriteLine("# Words listed here are applied automatically and will not be asked again.");
        sw.WriteLine("# Actions: KEEP | DROP | REPLACE:<target> (or MAP:<target>).");
        sw.WriteLine("action\tword\tcount\tdays\tsources\thint\tsample");
        foreach (string key in orderedKeys)
        {
            sw.WriteLine(rowsByKey[key]);
        }

        return incomingLoaded;
    }

    private static void WriteEmptyReviewQueue(string reviewPath, string preloadJsPath, int rememberedCount)
    {
        string content =
            "# All recurring unknown words in your current exports are already covered by work/decisions.tsv.\n" +
            "# Future runs with new chat exports will list only newly discovered words here.\n" +
            "action\tword\tcount\tdays\tsources\thint\tsample\n";
        File.WriteAllText(reviewPath, content, Utf8NoBom);

        using var fs = new FileStream(preloadJsPath, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write("window.__REVIEW_TSV__ = "u8);
        using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStringValue(content);
        }
        fs.Write(";\nwindow.__REVIEW_META__ = "u8);
        using (var meta = new Utf8JsonWriter(fs))
        {
            meta.WriteStartObject();
            meta.WriteNumber("newCount", 0);
            meta.WriteNumber("rememberedCount", rememberedCount);
            meta.WriteEndObject();
        }
        fs.Write(";\n"u8);
    }

    private static void SavePendingReviewState(string pendingPath, string reviewPath, int newCount)
    {
        string sha = ComputeFileSha256(reviewPath);
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var fs = new FileStream(pendingPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("sha256", sha);
            writer.WriteNumber("newCount", newCount);
            writer.WriteNumber("createdUnixSec", ts);
            writer.WriteEndObject();
        }
        fs.Write("\n"u8);
    }

    private static PendingReviewState? LoadPendingReviewState(string pendingPath)
    {
        if (!File.Exists(pendingPath)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(pendingPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string sha = root.TryGetProperty("sha256", out JsonElement s) && s.ValueKind == JsonValueKind.String
                ? (s.GetString() ?? "")
                : "";
            int cnt = root.TryGetProperty("newCount", out JsonElement c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out int ci)
                ? ci
                : 0;
            long ts = root.TryGetProperty("createdUnixSec", out JsonElement t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out long ti)
                ? ti
                : 0;
            return string.IsNullOrEmpty(sha) ? null : new PendingReviewState { Sha256 = sha, NewCount = cnt, CreatedUnixSec = ts };
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    private static PipelineConfig LoadConfig(string configPath)
    {
        var cfg = new PipelineConfig();
        if (!File.Exists(configPath)) return cfg;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return cfg;
            if (root.TryGetProperty("discordAuthor", out JsonElement da) && da.ValueKind == JsonValueKind.String)
                cfg.DiscordAuthor = da.GetString();
            if (root.TryGetProperty("signalChats", out JsonElement sc) && sc.ValueKind == JsonValueKind.String)
                cfg.SignalChats = sc.GetString();
            return cfg;
        }
        catch
        {
            return cfg;
        }
    }

    private static void SaveConfig(string configPath, PipelineConfig config)
    {
        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        using var fs = new FileStream(configPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(config.DiscordAuthor))
                writer.WriteString("discordAuthor", config.DiscordAuthor);
            if (!string.IsNullOrWhiteSpace(config.SignalChats))
                writer.WriteString("signalChats", config.SignalChats);
            writer.WriteEndObject();
        }
        fs.Write("\n"u8);
    }

    private sealed class ClassifiedInputs
    {
        public readonly List<string> SignalFiles = [];
        public readonly List<string> DiscordFiles = [];
        public readonly List<string> ClaudeFiles = [];
        public readonly List<string> ChatGptFiles = [];
        public readonly List<string> UnifiedJsonlFiles = [];
    }

    private static ClassifiedInputs ScanInputDirectory(string inputDir)
    {
        var result = new ClassifiedInputs();
        if (!Directory.Exists(inputDir)) return result;

        // Track directories that contain a Signal main.jsonl so their sibling files/
        // media attachment folder is skipped without stat'ing thousands of images.
        var signalAttachmentDirs = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var pendingDirs = new Stack<string>();
        pendingDirs.Push(Path.GetFullPath(inputDir));

        var candidateFiles = new List<string>();

        while (pendingDirs.Count > 0)
        {
            string dir = pendingDirs.Pop();
            if (signalAttachmentDirs.Contains(dir))
                continue;

            string mainCandidate = Path.Combine(dir, "main.jsonl");
            if (File.Exists(mainCandidate))
            {
                signalAttachmentDirs.Add(Path.Combine(dir, "files"));
            }

            foreach (string subDir in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(subDir);
                if (name.StartsWith('.')) continue;
                if (signalAttachmentDirs.Contains(Path.GetFullPath(subDir))) continue;
                pendingDirs.Push(Path.GetFullPath(subDir));
            }

            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith('.')) continue;
                string ext = Path.GetExtension(name);
                if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidateFiles.Add(Path.GetFullPath(file));
            }
        }

        candidateFiles.Sort(StringComparer.OrdinalIgnoreCase);

        foreach (string path in candidateFiles)
        {
            InputSourceKind kind = SniffInputFileKind(path);
            switch (kind)
            {
                case InputSourceKind.SignalMainJsonl:
                    result.SignalFiles.Add(path);
                    break;
                case InputSourceKind.DiscordJson:
                    result.DiscordFiles.Add(path);
                    break;
                case InputSourceKind.ClaudeJson:
                    result.ClaudeFiles.Add(path);
                    break;
                case InputSourceKind.ChatGptJson:
                    result.ChatGptFiles.Add(path);
                    break;
                case InputSourceKind.UnifiedJsonl:
                    result.UnifiedJsonlFiles.Add(path);
                    break;
            }
        }

        return result;
    }

    private static InputSourceKind SniffInputFileKind(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            int checkedLines = 0;
            foreach (string line in File.ReadLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                checkedLines++;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("recipient", out _) ||
                            root.TryGetProperty("chat", out _) ||
                            root.TryGetProperty("chatItem", out _))
                        {
                            return InputSourceKind.SignalMainJsonl;
                        }
                        if (root.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                        {
                            return InputSourceKind.UnifiedJsonl;
                        }
                    }
                }
                catch (JsonException)
                {
                    // Check a few lines before giving up.
                }
                if (checkedLines >= 12) break;
            }
            return InputSourceKind.Ignore;
        }

        // .json file: inspect top-level structure using streaming Utf8JsonReader over a prefix buffer
        // first, falling back to JsonDocument only when needed, so multi-hundred-MB exports sniff fast.
        try
        {
            using FileStream fs = File.OpenRead(path);
            if (fs.Length == 0) return InputSourceKind.Ignore;

            // Streaming scan over chunks using JsonDocument on small files or Utf8JsonReader state machine.
            return SniffJsonStream(fs);
        }
        catch
        {
            return InputSourceKind.Ignore;
        }
    }

    private static InputSourceKind SniffJsonStream(Stream stream)
    {
        byte[] buf = new byte[Math.Min(1024 * 1024, (int)Math.Min(stream.Length, 1024 * 1024))];
        int read = 0;
        while (read < buf.Length)
        {
            int n = stream.Read(buf, read, buf.Length - read);
            if (n <= 0) break;
            read += n;
        }

        bool isFinal = read == stream.Length;
        var reader = new Utf8JsonReader(buf.AsSpan(0, read), isFinalBlock: isFinal, state: default);

        bool topIsArray = false;
        bool topIsObject = false;
        bool sawMessagesArray = false;
        bool sawDiscordChannelOrGuild = false;

        try
        {
            if (!reader.Read()) return InputSourceKind.Ignore;
            if (reader.TokenType == JsonTokenType.StartObject)
            {
                topIsObject = true;
            }
            else if (reader.TokenType == JsonTokenType.StartArray)
            {
                topIsArray = true;
            }
            else
            {
                return InputSourceKind.Ignore;
            }

            while (reader.Read())
            {
                if (topIsObject && reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("chat_messages"u8))
                        return InputSourceKind.ClaudeJson;
                    if (reader.ValueTextEquals("mapping"u8))
                        return InputSourceKind.ChatGptJson;
                    if (reader.ValueTextEquals("messages"u8))
                        sawMessagesArray = true;
                    if (reader.ValueTextEquals("channel"u8) ||
                        reader.ValueTextEquals("guild"u8) ||
                        reader.ValueTextEquals("exportedAt"u8))
                        sawDiscordChannelOrGuild = true;

                    if (sawMessagesArray && sawDiscordChannelOrGuild)
                        return InputSourceKind.DiscordJson;
                }
                else if (topIsArray && reader.CurrentDepth == 2 && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("chat_messages"u8))
                        return InputSourceKind.ClaudeJson;
                    if (reader.ValueTextEquals("mapping"u8))
                        return InputSourceKind.ChatGptJson;
                }
            }
        }
        catch (JsonException)
        {
            // Expected when 1 MiB prefix cuts mid-token on a large JSON file after we already scanned early keys.
        }

        if (sawMessagesArray && sawDiscordChannelOrGuild)
            return InputSourceKind.DiscordJson;

        // Fallback full parse if a Discord file put a >1 MiB "messages" array before "channel"/"guild".
        if (topIsObject || topIsArray)
        {
            stream.Position = 0;
            using JsonDocument doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 256 });
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("chat_messages", out JsonElement cm) && cm.ValueKind == JsonValueKind.Array)
                    return InputSourceKind.ClaudeJson;
                if (root.TryGetProperty("mapping", out JsonElement mp) && mp.ValueKind == JsonValueKind.Object)
                    return InputSourceKind.ChatGptJson;
                if (root.TryGetProperty("messages", out JsonElement msgs) && msgs.ValueKind == JsonValueKind.Array &&
                    (root.TryGetProperty("channel", out _) || root.TryGetProperty("guild", out _)))
                    return InputSourceKind.DiscordJson;
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                int inspected = 0;
                foreach (JsonElement el in root.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    if (el.TryGetProperty("chat_messages", out JsonElement cm) && cm.ValueKind == JsonValueKind.Array)
                        return InputSourceKind.ClaudeJson;
                    if (el.TryGetProperty("mapping", out JsonElement mp) && mp.ValueKind == JsonValueKind.Object)
                        return InputSourceKind.ChatGptJson;
                    if (++inspected >= 10) break;
                }
            }
        }

        return InputSourceKind.Ignore;
    }

    private static string ComputeIngestFingerprint(string inputDir, ClassifiedInputs classified, PipelineConfig config)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"discordAuthor={config.DiscordAuthor ?? ""}");
        sb.AppendLine($"signalChats={config.SignalChats ?? ""}");

        void AppendList(string tag, List<string> files)
        {
            foreach (string f in files)
            {
                var fi = new FileInfo(f);
                string rel = Path.GetRelativePath(inputDir, f).Replace('\\', '/');
                sb.AppendLine($"{tag}:{rel}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
            }
        }

        AppendList("signal", classified.SignalFiles);
        AppendList("discord", classified.DiscordFiles);
        AppendList("claude", classified.ClaudeFiles);
        AppendList("gpt", classified.ChatGptFiles);
        AppendList("jsonl", classified.UnifiedJsonlFiles);

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash);
    }

    private static List<string> GetNormalizedJsonlFiles(string normalizedDir)
    {
        if (!Directory.Exists(normalizedDir)) return [];
        return Directory.EnumerateFiles(normalizedDir, "*.jsonl", SearchOption.TopDirectoryOnly)
            .Where(static f => new FileInfo(f).Length > 0)
            .OrderBy(static f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string InferSourcePrefixFromRelativePath(string relPath)
    {
        string lower = relPath.Replace('\\', '/').ToLowerInvariant();
        if (lower.Contains("signal", StringComparison.Ordinal)) return "signal";
        if (lower.Contains("discord", StringComparison.Ordinal)) return "discord";
        if (lower.Contains("claude", StringComparison.Ordinal) || lower.Contains("anthropic", StringComparison.Ordinal)) return "claude";
        if (lower.Contains("chatgpt", StringComparison.Ordinal) || lower.Contains("openai", StringComparison.Ordinal) || lower.Contains("gpt", StringComparison.Ordinal)) return "gpt";
        return "custom";
    }

    private static string SanitizeStem(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.Length > 0 ? sb.ToString() : "messages";
    }

    private static string ResolveDataDir(string? explicitDir, string rootDir)
    {
        string[] required =
        [
            "words-en.js",
            "words-cs.js",
            "words-ext-en.js",
            "words-ext-cs.js",
            "bigrams-en.js",
            "bigrams-cs.js",
            "trigrams-en.js",
            "trigrams-cs.js",
            "lm-en.bin",
            "lm-cs.bin",
        ];

        bool HasAll(string dir) =>
            Directory.Exists(dir) && required.All(f => File.Exists(Path.Combine(dir, f)));

        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            string full = Path.GetFullPath(explicitDir);
            if (HasAll(full)) return full;
            throw new DirectoryNotFoundException($"Data directory '{full}' is missing required language files.");
        }

        string bundled = Path.Combine(rootDir, "data");
        if (HasAll(bundled)) return bundled;

        string? cur = rootDir;
        for (int depth = 0; depth < 5 && cur is not null; depth++)
        {
            string repoData = Path.Combine(cur, "engine", "data");
            if (HasAll(repoData)) return repoData;
            cur = Directory.GetParent(cur)?.FullName;
        }

        throw new DirectoryNotFoundException(
            $"Bundled ./data/ directory not found in '{rootDir}'. Keep ./data/ inside this folder or pass --data <dir>.");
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

    private static string ResolveDotnetHost()
    {
        foreach (string envVar in new[] { "DOTNET_BIN", "DOTNET_HOST_PATH" })
        {
            string? val = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(val) && File.Exists(val))
                return val;
        }

        // RuntimeEnvironment.GetRuntimeDirectory() points to:
        //   <dotnet-root>/shared/Microsoft.NETCore.App/<version>/
        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        DirectoryInfo? dir = new(RuntimeEnvironment.GetRuntimeDirectory());
        for (int up = 0; up < 4 && dir is not null; up++)
        {
            string candidate = Path.Combine(dir.FullName, exeName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return exeName;
    }

    private static int RunChildDotnet(string dotnetBin, List<string> arguments, string workingDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = dotnetBin,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            Console.Error.WriteLine("Error: failed to launch dotnet child process.");
            return 2;
        }
        proc.WaitForExit();
        return proc.ExitCode;
    }

    private static void RecreateEmptyDirectory(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
        Directory.CreateDirectory(dir);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }
}
