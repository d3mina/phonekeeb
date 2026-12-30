#:property TargetFramework=net11.0
#:property PublishAot=true
#:property Nullable=enable
#:property ImplicitUsings=enable

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = Encoding.UTF8;

var inputArgs = new List<string>();
string? outputArg = null;
string? authorArg = null;
string? saveAuthorArg = null;
string sourceLabel = "discord";
bool sortByTimestamp = true;
bool autoSelf = false;
bool noSamples = false;
bool quietNames = false;
bool allFilesInDirs = false;

for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    switch (arg)
    {
        case "-h" or "--help" or "help":
            PrintUsage();
            return 0;

        case "-a" or "--author":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {arg}.");
                PrintUsage();
                return 1;
            }
            string rawAuthor = args[++i].Trim();
            if (string.IsNullOrEmpty(rawAuthor))
            {
                Console.Error.WriteLine($"{arg} value cannot be empty.");
                return 1;
            }
            authorArg = rawAuthor;
            break;

        case "--save-author":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {arg}.");
                return 1;
            }
            saveAuthorArg = args[++i];
            break;

        case "-o" or "--out":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {arg}.");
                PrintUsage();
                return 1;
            }
            outputArg = args[++i];
            break;

        case "--src":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {arg}.");
                PrintUsage();
                return 1;
            }
            string rawSrc = args[++i].Trim();
            if (string.IsNullOrEmpty(rawSrc))
            {
                Console.Error.WriteLine("--src value cannot be empty.");
                return 1;
            }
            sourceLabel = rawSrc;
            break;

        case "--unsorted":
            sortByTimestamp = false;
            break;

        case "--auto-self":
            autoSelf = true;
            break;

        case "--no-samples":
            noSamples = true;
            break;

        case "--quiet-names":
            quietNames = true;
            break;

        case "--all-files":
            allFilesInDirs = true;
            break;

        default:
            if (arg.StartsWith('-'))
            {
                Console.Error.WriteLine($"Unknown option: {arg}");
                PrintUsage();
                return 1;
            }

            inputArgs.Add(arg);
            break;
    }
}

if (inputArgs.Count == 0)
{
    string[] localJsonFiles = Directory.GetFiles(Directory.GetCurrentDirectory(), "*.json");
    if (localJsonFiles.Length == 1)
    {
        inputArgs.Add(localJsonFiles[0]);
    }
    else if (allFilesInDirs && localJsonFiles.Length > 1)
    {
        inputArgs.AddRange(localJsonFiles);
    }
    else
    {
        Console.Write("Path to DiscordChatExporter .json file or folder: ");
        string? line = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(line))
        {
            inputArgs.Add(line);
        }
    }
}

List<string> inputPaths = ResolveInputPaths(inputArgs, allFilesInDirs || inputArgs.Count > 1);
if (inputPaths.Count == 0)
{
    Console.Error.WriteLine("Could not find a DiscordChatExporter .json file at the specified path(s).");
    PrintUsage();
    return 1;
}

// Pass 1: Scan authors and channel metadata across all selected Discord exports so
// multi-channel exports prompt for your author ID at most once.
var aggregatedAuthors = new Dictionary<string, AuthorSummary>(StringComparer.Ordinal);
var validExportPaths = new List<(string Path, ExportMetadata Meta)>();
long totalMessagesAcrossFiles = 0;

foreach (string path in inputPaths)
{
    if (!quietNames)
    {
        Console.WriteLine($"Scanning {path} ...");
    }

    JsonDocument doc;
    try
    {
        using FileStream fs = File.OpenRead(path);
        doc = JsonDocument.Parse(fs, new JsonDocumentOptions { MaxDepth = 256 });
    }
    catch (JsonException ex)
    {
        Console.Error.WriteLine($"Failed to parse JSON ({path}): {ex.Message}");
        return 1;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"I/O error reading ({path}): {ex.Message}");
        return 1;
    }

    using (doc)
    {
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("messages", out JsonElement messagesEl) ||
            messagesEl.ValueKind != JsonValueKind.Array)
        {
            if (inputPaths.Count == 1)
            {
                Console.Error.WriteLine("Input JSON does not look like a DiscordChatExporter export (missing top-level \"messages\" array).");
                return 1;
            }
            continue;
        }

        ExportMetadata meta = ReadMetadata(root);
        ScanSummary scan = ScanAuthors(messagesEl);
        if (!quietNames && inputPaths.Count == 1)
        {
            PrintMetadataHeader(meta, scan.TotalMessages);
        }

        totalMessagesAcrossFiles += scan.TotalMessages;
        validExportPaths.Add((path, meta));

        AuthorSummary? fileSelf = TryDetectSelfAuthor(scan.Authors, meta, out _);
        foreach (AuthorSummary fileAuthor in scan.Authors)
        {
            if (!aggregatedAuthors.TryGetValue(fileAuthor.Key, out AuthorSummary? agg))
            {
                agg = new AuthorSummary(
                    key: fileAuthor.Key,
                    id: fileAuthor.Id,
                    name: fileAuthor.Name,
                    discriminator: fileAuthor.Discriminator,
                    nickname: fileAuthor.Nickname,
                    isBot: fileAuthor.IsBot);
                aggregatedAuthors[fileAuthor.Key] = agg;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(fileAuthor.Name)) agg.Name = fileAuthor.Name;
                if (!string.IsNullOrWhiteSpace(fileAuthor.Nickname)) agg.Nickname = fileAuthor.Nickname;
                if (!string.IsNullOrWhiteSpace(fileAuthor.Discriminator) && fileAuthor.Discriminator != "0000")
                    agg.Discriminator = fileAuthor.Discriminator;
                if (fileAuthor.IsBot) agg.IsBot = true;
            }

            agg.TotalMessages += fileAuthor.TotalMessages;
            agg.TextMessages += fileAuthor.TextMessages;
            agg.ChannelCount++;
            if (!string.IsNullOrWhiteSpace(fileAuthor.SampleText))
            {
                agg.SampleText ??= fileAuthor.SampleText;
            }
            if (fileSelf is not null && fileSelf.Key == fileAuthor.Key)
            {
                agg.DmSelfVotes++;
            }
            if (string.Equals(meta.ChannelType, "DirectTextChat", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(meta.ChannelName) &&
                MatchesChannelName(fileAuthor, meta.ChannelName))
            {
                agg.DmPartnerVotes++;
            }
        }
    }
}

if (validExportPaths.Count == 0 || aggregatedAuthors.Count == 0)
{
    Console.WriteLine("No Discord messages with authors were found.");
    return 0;
}

List<AuthorSummary> orderedAuthors = aggregatedAuthors.Values
    .OrderByDescending(static a => a.DmSelfVotes)
    .ThenByDescending(static a => a.TextMessages)
    .ThenByDescending(static a => a.TotalMessages)
    .ThenBy(static a => a.Name, StringComparer.OrdinalIgnoreCase)
    .ToList();

AuthorSummary? detectedGlobalSelf = TryPickGlobalSelf(orderedAuthors, validExportPaths.Count, out string? detectionNote);

AuthorSummary? selectedAuthor;
if (authorArg is not null)
{
    selectedAuthor = ResolveAuthorFromArg(orderedAuthors, authorArg, out string? errorMessage);
    if (selectedAuthor is null)
    {
        Console.Error.WriteLine(errorMessage);
        PrintAuthorTable(orderedAuthors, detectedGlobalSelf, noSamples);
        return 1;
    }
}
else if (autoSelf && detectedGlobalSelf is not null)
{
    selectedAuthor = detectedGlobalSelf;
    Console.WriteLine($"Auto-detected Discord self-author across {validExportPaths.Count:N0} file(s) ({selectedAuthor.TextMessages:N0} text messages).");
}
else if (Console.IsInputRedirected)
{
    if (detectedGlobalSelf is not null)
    {
        selectedAuthor = detectedGlobalSelf;
    }
    else
    {
        Console.Error.WriteLine("Cannot prompt for Discord author when stdin is redirected. Pass --author <username|id>.");
        return 1;
    }
}
else
{
    PrintAuthorTable(orderedAuthors, detectedGlobalSelf, noSamples);
    if (!string.IsNullOrEmpty(detectionNote) && !quietNames)
    {
        Console.WriteLine();
        Console.WriteLine(detectionNote);
    }

    selectedAuthor = PromptForAuthor(orderedAuthors, detectedGlobalSelf);
    if (selectedAuthor is null)
    {
        Console.WriteLine("Cancelled.");
        return 0;
    }
}

if (!string.IsNullOrWhiteSpace(saveAuthorArg))
{
    string? saveDir = Path.GetDirectoryName(Path.GetFullPath(saveAuthorArg));
    if (!string.IsNullOrEmpty(saveDir))
    {
        Directory.CreateDirectory(saveDir);
    }
    File.WriteAllText(saveAuthorArg, selectedAuthor.Key, Encoding.UTF8);
}

if (selectedAuthor.TextMessages == 0)
{
    Console.WriteLine("Selected Discord author has 0 exportable text messages.");
    return 0;
}

// Pass 2: Extract messages for selectedAuthor from each valid Discord export.
bool singleCombinedOutputFile =
    !string.IsNullOrWhiteSpace(outputArg) &&
    outputArg.Trim().Trim('"').EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
    !Directory.Exists(outputArg.Trim().Trim('"'));

bool multiFileDirectoryMode = !singleCombinedOutputFile &&
    (validExportPaths.Count > 1 ||
     (!string.IsNullOrWhiteSpace(outputArg) &&
      (Directory.Exists(outputArg.Trim().Trim('"')) ||
       outputArg.Trim().Trim('"').EndsWith(Path.DirectorySeparatorChar) ||
       outputArg.Trim().Trim('"').EndsWith(Path.AltDirectorySeparatorChar))));

var combinedResult = new ExtractResult();
var globalSeenIds = new HashSet<string>(StringComparer.Ordinal);
int filesWritten = 0;

for (int idx = 0; idx < validExportPaths.Count; idx++)
{
    var (filePath, meta) = validExportPaths[idx];
    using FileStream fs = File.OpenRead(filePath);
    using JsonDocument doc = JsonDocument.Parse(fs, new JsonDocumentOptions { MaxDepth = 256 });
    JsonElement messagesEl = doc.RootElement.GetProperty("messages");

    ExtractResult fileResult = ExtractMessagesForAuthor(messagesEl, selectedAuthor.Key, globalSeenIds);
    combinedResult.AddStatsFrom(fileResult);

    if (multiFileDirectoryMode)
    {
        if (fileResult.Messages.Count == 0)
        {
            continue;
        }
        if (sortByTimestamp)
        {
            fileResult.Messages.Sort(static (a, b) =>
            {
                int cmp = a.TimestampUtcTicks.CompareTo(b.TimestampUtcTicks);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });
        }

        string outDir = string.IsNullOrWhiteSpace(outputArg)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(outputArg.Trim().Trim('"'));
        Directory.CreateDirectory(outDir);

        string chSuffix = !string.IsNullOrWhiteSpace(meta.ChannelId)
            ? SanitizeFileName(meta.ChannelId)
            : (idx + 1).ToString(CultureInfo.InvariantCulture);
        string fileName = quietNames || string.IsNullOrWhiteSpace(SanitizeFileName(meta.ChannelName))
            ? $"discord_ch{chSuffix}.jsonl"
            : $"discord_{SanitizeFileName(meta.ChannelName)}_{chSuffix}.jsonl";
        string outPath = Path.Combine(outDir, fileName);
        if (string.Equals(filePath, outPath, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Refusing to overwrite input JSON file.");
            return 1;
        }
        WriteJsonl(outPath, fileResult.Messages, sourceLabel);
        filesWritten++;
    }
    else
    {
        combinedResult.Messages.AddRange(fileResult.Messages);
    }
}

if (!multiFileDirectoryMode)
{
    if (sortByTimestamp)
    {
        combinedResult.Messages.Sort(static (a, b) =>
        {
            int cmp = a.TimestampUtcTicks.CompareTo(b.TimestampUtcTicks);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
    }

    string outputPath = ResolveOutputPath(outputArg, validExportPaths[0].Meta);
    if (validExportPaths.Any(v => string.Equals(v.Path, outputPath, StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("Refusing to overwrite an input JSON file.");
        return 1;
    }
    string? outputDir = Path.GetDirectoryName(outputPath);
    if (!string.IsNullOrEmpty(outputDir))
    {
        Directory.CreateDirectory(outputDir);
    }
    WriteJsonl(outputPath, combinedResult.Messages, sourceLabel);
    filesWritten = 1;
    if (!quietNames)
    {
        Console.WriteLine($"Output: {outputPath}");
    }
}

int totalExtracted = multiFileDirectoryMode ? combinedResult.ExtractedCount : combinedResult.Messages.Count;
Console.WriteLine(
    $"Discord export done. Files scanned: {validExportPaths.Count:N0} | " +
    $"Total messages: {combinedResult.MessagesTotal:N0} | " +
    $"Extracted (yours): {totalExtracted:N0} across {filesWritten:N0} output file(s).");

return 0;

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  dotnet discord-export.cs [<export.json-or-folder> ...] [-o <output-file-or-dir>] [options]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -a, --author <name|id>  Your Discord username, nickname, or user ID (skip prompt)");
    Console.WriteLine("  -o, --out <path>        Output .jsonl file or directory");
    Console.WriteLine("  --all-files             Export all *.json files in target directory without file picker");
    Console.WriteLine("  --auto-self             Auto-select unambiguously detected DM self-author");
    Console.WriteLine("  --save-author <path>    Save selected author key to <path>");
    Console.WriteLine("  --no-samples            Omit raw message samples from interactive author table");
    Console.WriteLine("  --src <label>           Value for the \"src\" field (default: discord)");
    Console.WriteLine("  --unsorted              Preserve original export order instead of sorting by timestamp");
    Console.WriteLine("  -h, --help              Show this help");
}

static List<string> ResolveInputPaths(List<string> rawInputs, bool takeAllInDirs)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var result = new List<string>();

    foreach (string raw in rawInputs)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            continue;
        }
        string cleaned = raw.Trim().Trim('"');
        if (File.Exists(cleaned))
        {
            string full = Path.GetFullPath(cleaned);
            if (seen.Add(full)) result.Add(full);
            continue;
        }

        if (Directory.Exists(cleaned))
        {
            string[] jsonFiles = Directory.GetFiles(cleaned, "*.json", SearchOption.AllDirectories)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (jsonFiles.Length == 1 || takeAllInDirs)
            {
                foreach (string f in jsonFiles)
                {
                    string full = Path.GetFullPath(f);
                    if (seen.Add(full)) result.Add(full);
                }
            }
            else if (jsonFiles.Length > 1)
            {
                Console.WriteLine($"Found {jsonFiles.Length} .json files in {cleaned}:");
                for (int i = 0; i < jsonFiles.Length; i++)
                {
                    Console.WriteLine($"  {i + 1,2}. {Path.GetFileName(jsonFiles[i])}");
                }

                while (true)
                {
                    Console.Write("Select file # (Enter or '*' = all, or 'q' to quit): ");
                    string? choice = Console.ReadLine()?.Trim();
                    if (choice is not null &&
                        (choice.Equals("q", StringComparison.OrdinalIgnoreCase) ||
                         choice.Equals("quit", StringComparison.OrdinalIgnoreCase)))
                    {
                        break;
                    }
                    if (string.IsNullOrEmpty(choice) || choice == "*" || choice.Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (string f in jsonFiles)
                        {
                            string full = Path.GetFullPath(f);
                            if (seen.Add(full)) result.Add(full);
                        }
                        break;
                    }
                    if (int.TryParse(choice, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
                        num >= 1 && num <= jsonFiles.Length)
                    {
                        string full = Path.GetFullPath(jsonFiles[num - 1]);
                        if (seen.Add(full)) result.Add(full);
                        break;
                    }
                    Console.WriteLine($"Press Enter for all, enter a number 1..{jsonFiles.Length}, or 'q'.");
                }
            }
        }
    }

    return result;
}

static string ResolveOutputPath(string? rawOutput, ExportMetadata meta)
{
    string safeChannel = SanitizeFileName(meta.ChannelName);
    string defaultFileName = string.IsNullOrEmpty(safeChannel)
        ? "discord_messages.jsonl"
        : $"discord_{safeChannel}.jsonl";

    if (string.IsNullOrWhiteSpace(rawOutput))
    {
        return Path.Combine(Directory.GetCurrentDirectory(), defaultFileName);
    }

    string cleaned = rawOutput.Trim().Trim('"');
    bool looksLikeDirectory =
        Directory.Exists(cleaned) ||
        cleaned.EndsWith(Path.DirectorySeparatorChar) ||
        cleaned.EndsWith(Path.AltDirectorySeparatorChar);

    if (looksLikeDirectory)
    {
        return Path.Combine(Path.GetFullPath(cleaned), defaultFileName);
    }

    return Path.GetFullPath(cleaned);
}

static ExportMetadata ReadMetadata(JsonElement root)
{
    string? guildId = null;
    string? guildName = null;
    if (root.TryGetProperty("guild", out JsonElement guildEl) && guildEl.ValueKind == JsonValueKind.Object)
    {
        guildId = GetStringOrNull(guildEl, "id");
        guildName = GetStringOrNull(guildEl, "name");
    }

    string? channelId = null;
    string? channelType = null;
    string? channelName = null;
    if (root.TryGetProperty("channel", out JsonElement channelEl) && channelEl.ValueKind == JsonValueKind.Object)
    {
        channelId = GetStringOrNull(channelEl, "id");
        channelType = GetStringOrNull(channelEl, "type");
        channelName = GetStringOrNull(channelEl, "name");
    }

    string? exportedAt = GetStringOrNull(root, "exportedAt");
    return new ExportMetadata(guildId, guildName, channelId, channelType, channelName, exportedAt);
}

static void PrintMetadataHeader(ExportMetadata meta, int totalMessages)
{
    var parts = new List<string>();
    if (!string.IsNullOrWhiteSpace(meta.ChannelName))
    {
        string typeSuffix = string.IsNullOrWhiteSpace(meta.ChannelType) ? "" : $" ({meta.ChannelType})";
        parts.Add($"Channel: {meta.ChannelName}{typeSuffix}");
    }
    else if (!string.IsNullOrWhiteSpace(meta.ChannelType))
    {
        parts.Add($"Channel type: {meta.ChannelType}");
    }

    if (!string.IsNullOrWhiteSpace(meta.GuildName))
    {
        parts.Add($"Guild: {meta.GuildName}");
    }

    parts.Add($"Messages: {totalMessages:N0}");
    Console.WriteLine(string.Join(" | ", parts));
}

static ScanSummary ScanAuthors(JsonElement messagesEl)
{
    var byKey = new Dictionary<string, AuthorSummary>(StringComparer.Ordinal);
    int totalMessages = 0;

    foreach (JsonElement msg in messagesEl.EnumerateArray())
    {
        if (msg.ValueKind != JsonValueKind.Object)
        {
            continue;
        }

        totalMessages++;

        if (!msg.TryGetProperty("author", out JsonElement authorEl) ||
            authorEl.ValueKind != JsonValueKind.Object)
        {
            continue;
        }

        string? id = GetStringOrNull(authorEl, "id");
        string? name = GetStringOrNull(authorEl, "name");
        string? discriminator = GetStringOrNull(authorEl, "discriminator");
        string? nickname = GetStringOrNull(authorEl, "nickname");
        bool isBot = authorEl.TryGetProperty("isBot", out JsonElement botEl) &&
                     botEl.ValueKind == JsonValueKind.True;

        string key = GetAuthorKey(id, name);
        if (string.IsNullOrEmpty(key))
        {
            continue;
        }

        if (!byKey.TryGetValue(key, out AuthorSummary? summary))
        {
            summary = new AuthorSummary(
                key: key,
                id: id ?? "",
                name: name ?? "",
                discriminator: discriminator ?? "0000",
                nickname: nickname ?? "",
                isBot: isBot);
            byKey[key] = summary;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(name)) summary.Name = name;
            if (!string.IsNullOrWhiteSpace(nickname)) summary.Nickname = nickname;
            if (!string.IsNullOrWhiteSpace(discriminator)) summary.Discriminator = discriminator;
            if (isBot) summary.IsBot = true;
        }

        summary.TotalMessages++;

        if (IsUserTextMessageType(msg))
        {
            string? content = GetStringOrNull(msg, "content");
            if (!string.IsNullOrWhiteSpace(content) && TryParseTimestamp(msg, "timestamp", out _))
            {
                summary.TextMessages++;
                summary.SampleText = content;
            }
        }
    }

    return new ScanSummary(totalMessages, byKey.Values.ToList());
}

static AuthorSummary? TryPickGlobalSelf(List<AuthorSummary> orderedAuthors, int fileCount, out string? note)
{
    note = null;
    List<AuthorSummary> candidates = orderedAuthors
        .Where(static a => !a.IsBot && a.DmSelfVotes > 0 && a.TextMessages > 0)
        .ToList();
    if (candidates.Count == 0)
    {
        return null;
    }

    if (candidates.Count == 1 || candidates[0].DmSelfVotes > candidates[1].DmSelfVotes)
    {
        note = $"Auto-detected {FormatAuthorLabel(candidates[0])} as [likely you] across {candidates[0].DmSelfVotes} DM export(s).";
        return candidates[0];
    }

    return null;
}

static AuthorSummary? TryDetectSelfAuthor(
    List<AuthorSummary> authors,
    ExportMetadata meta,
    out string? note)
{
    note = null;

    // DiscordChatExporter does not store an explicit "isMe" / self user ID in its JSON schema.
    // However, for a 1-on-1 DM (channel.type == "DirectTextChat"), Discord populates
    // channel.name from channel.recipients, which contains only the OTHER party's display name.
    bool isDirectDm = string.Equals(meta.ChannelType, "DirectTextChat", StringComparison.OrdinalIgnoreCase);
    if (!isDirectDm || string.IsNullOrWhiteSpace(meta.ChannelName))
    {
        return null;
    }

    List<AuthorSummary> humanAuthors = authors.Where(static a => !a.IsBot).ToList();

    if (humanAuthors.Count == 2)
    {
        bool firstIsPartner = MatchesChannelName(humanAuthors[0], meta.ChannelName);
        bool secondIsPartner = MatchesChannelName(humanAuthors[1], meta.ChannelName);

        if (firstIsPartner && !secondIsPartner && humanAuthors[1].TextMessages > 0)
        {
            note = $"Auto-detected: DM channel is named \"{meta.ChannelName}\", so {FormatAuthorLabel(humanAuthors[1])} is likely you.";
            return humanAuthors[1];
        }

        if (secondIsPartner && !firstIsPartner && humanAuthors[0].TextMessages > 0)
        {
            note = $"Auto-detected: DM channel is named \"{meta.ChannelName}\", so {FormatAuthorLabel(humanAuthors[0])} is likely you.";
            return humanAuthors[0];
        }
    }
    else if (humanAuthors.Count == 1)
    {
        AuthorSummary sole = humanAuthors[0];
        if (!MatchesChannelName(sole, meta.ChannelName) && sole.TextMessages > 0)
        {
            note = $"Note: only {FormatAuthorLabel(sole)} appears in messages (DM channel is named \"{meta.ChannelName}\").";
            return sole;
        }
    }

    return null;
}

static bool MatchesChannelName(AuthorSummary author, string channelName)
{
    string target = channelName.Trim();
    return string.Equals(author.Nickname.Trim(), target, StringComparison.OrdinalIgnoreCase)
        || string.Equals(author.Name.Trim(), target, StringComparison.OrdinalIgnoreCase)
        || string.Equals(author.FullName.Trim(), target, StringComparison.OrdinalIgnoreCase);
}

static AuthorSummary? ResolveAuthorFromArg(
    List<AuthorSummary> authors,
    string query,
    out string? errorMessage)
{
    errorMessage = null;
    string q = query.Trim();

    // 0. Exact internal key match (id:... or name:...)
    AuthorSummary? keyMatch = authors.FirstOrDefault(a => string.Equals(a.Key, q, StringComparison.OrdinalIgnoreCase));
    if (keyMatch is not null)
    {
        return keyMatch;
    }

    string qNoAt = q.TrimStart('@');

    // 1. Exact ID match
    List<AuthorSummary> idMatches = authors
        .Where(a => string.Equals(a.Id, q, StringComparison.Ordinal))
        .ToList();
    if (idMatches.Count == 1)
    {
        return idMatches[0];
    }

    // 2. Exact username or username#discriminator match
    List<AuthorSummary> nameMatches = authors
        .Where(a => string.Equals(a.FullName, qNoAt, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.Name, qNoAt, StringComparison.OrdinalIgnoreCase))
        .ToList();
    if (nameMatches.Count == 1)
    {
        return nameMatches[0];
    }
    if (nameMatches.Count > 1)
    {
        errorMessage = $"Ambiguous --author \"{query}\" (matches multiple users). Specify the numeric user ID instead.";
        return null;
    }

    // 3. Exact nickname match
    List<AuthorSummary> nickMatches = authors
        .Where(a => string.Equals(a.Nickname, q, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.Nickname, qNoAt, StringComparison.OrdinalIgnoreCase))
        .ToList();
    if (nickMatches.Count == 1)
    {
        return nickMatches[0];
    }
    if (nickMatches.Count > 1)
    {
        errorMessage = $"Ambiguous --author \"{query}\" (matches multiple nicknames). Specify username or user ID instead.";
        return null;
    }

    errorMessage = $"No author matched \"{query}\". Available authors:";
    return null;
}

static void PrintAuthorTable(
    List<AuthorSummary> authors,
    AuthorSummary? detectedSelf,
    bool noSamples)
{
    Console.WriteLine();
    Console.WriteLine("Authors found in Discord export(s):");
    if (noSamples)
    {
        Console.WriteLine($" {"#",2} | {"Username",-24} | {"Nickname",-20} | {"Channels",8} | {"Text Msgs",9} | Role");
        Console.WriteLine("----+--------------------------+----------------------+----------+-----------+------------------");
    }
    else
    {
        Console.WriteLine($" {"#",2} | {"Username",-22} | {"Nickname",-20} | {"Text Msgs",9} | Sample");
        Console.WriteLine("----+------------------------+----------------------+-----------+----------------------------------------");
    }

    for (int i = 0; i < authors.Count; i++)
    {
        AuthorSummary a = authors[i];
        string tag = "";
        if (detectedSelf is not null && ReferenceEquals(a, detectedSelf))
        {
            tag = "[likely you]";
        }
        else if (a.DmPartnerVotes > 0 && a.DmSelfVotes == 0)
        {
            tag = "[DM partner]";
        }

        if (noSamples)
        {
            string userCol = TruncateCell(a.FullName + (a.IsBot ? " [BOT]" : ""), 24);
            string nickCol = TruncateCell(a.Nickname, 20);
            Console.WriteLine($" {i + 1,2} | {userCol,-24} | {nickCol,-20} | {a.ChannelCount,8:N0} | {a.TextMessages,9:N0} | {tag}");
        }
        else
        {
            string userCol = TruncateCell(a.FullName + (a.IsBot ? " [BOT]" : ""), 22);
            string nickCol = TruncateCell(a.Nickname, 20);
            string sample = string.IsNullOrWhiteSpace(a.SampleText)
                ? "(no text messages)"
                : TruncateSingleLine(a.SampleText, 44);
            string suffix = string.IsNullOrEmpty(tag) ? "" : " " + tag;
            Console.WriteLine($" {i + 1,2} | {userCol,-22} | {nickCol,-20} | {a.TextMessages,9:N0} | {sample}{suffix}");
        }
    }
}

static AuthorSummary? PromptForAuthor(List<AuthorSummary> authors, AuthorSummary? detectedSelf)
{
    int defaultIndex = detectedSelf is not null ? authors.IndexOf(detectedSelf) : -1;

    while (true)
    {
        Console.WriteLine();
        if (defaultIndex >= 0)
        {
            Console.Write($"Which author is YOU? [Enter = {defaultIndex + 1} ({FormatAuthorLabel(authors[defaultIndex])}), or enter # / 'q']: ");
        }
        else
        {
            Console.Write($"Which author is YOU? Enter # (1-{authors.Count}) or 'q' to cancel: ");
        }

        string? input = Console.ReadLine();
        if (input is null)
        {
            return null;
        }

        input = input.Trim();
        if (string.IsNullOrEmpty(input))
        {
            if (defaultIndex >= 0)
            {
                return authors[defaultIndex];
            }
            continue;
        }

        if (input.Equals("q", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
            input.Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
            num >= 1 && num <= authors.Count)
        {
            return authors[num - 1];
        }

        AuthorSummary? directMatch = ResolveAuthorFromArg(authors, input, out _);
        if (directMatch is not null)
        {
            return directMatch;
        }

        Console.WriteLine($"Invalid selection. Enter a number from 1 to {authors.Count}, a username, or 'q'.");
    }
}

static ExtractResult ExtractMessagesForAuthor(
    JsonElement messagesEl,
    string targetAuthorKey,
    HashSet<string> seenIds)
{
    var result = new ExtractResult();

    foreach (JsonElement msg in messagesEl.EnumerateArray())
    {
        if (msg.ValueKind != JsonValueKind.Object)
        {
            continue;
        }

        result.MessagesTotal++;

        string? authorKey = null;
        if (msg.TryGetProperty("author", out JsonElement authorEl) &&
            authorEl.ValueKind == JsonValueKind.Object)
        {
            authorKey = GetAuthorKey(
                GetStringOrNull(authorEl, "id"),
                GetStringOrNull(authorEl, "name"));
        }

        if (!string.Equals(authorKey, targetAuthorKey, StringComparison.Ordinal))
        {
            result.SkippedOtherAuthors++;
            continue;
        }

        // DiscordChatExporter writes synthetic fallback text into "content" for system
        // notifications (e.g., "Started a call that lasted 12 minutes.", "Pinned a message.").
        // Keep only actual user-authored message types ("Default" and "Reply").
        if (!IsUserTextMessageType(msg))
        {
            result.SkippedSystem++;
            continue;
        }

        string? msgId = GetStringOrNull(msg, "id");
        if (!string.IsNullOrEmpty(msgId) && !seenIds.Add(msgId))
        {
            result.SkippedDuplicates++;
            continue;
        }

        string? content = GetStringOrNull(msg, "content");
        if (string.IsNullOrWhiteSpace(content))
        {
            result.SkippedEmptyMine++;
            continue;
        }

        if (!TryParseTimestamp(msg, "timestamp", out DateTimeOffset timestamp))
        {
            result.SkippedMissingTimestamp++;
            continue;
        }

        result.Messages.Add(new ExportMessage(
            TimestampUtcTicks: timestamp.UtcTicks,
            TimestampSec: timestamp.ToUnixTimeSeconds(),
            Order: result.Messages.Count,
            Text: content));
        result.ExtractedCount++;
    }

    return result;
}

static bool IsUserTextMessageType(JsonElement msg)
{
    if (!msg.TryGetProperty("type", out JsonElement typeEl))
    {
        return true;
    }

    if (typeEl.ValueKind == JsonValueKind.String)
    {
        string? raw = typeEl.GetString();
        return string.Equals(raw, "Default", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "Reply", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "0", StringComparison.Ordinal)
            || string.Equals(raw, "19", StringComparison.Ordinal);
    }

    if (typeEl.ValueKind == JsonValueKind.Number && typeEl.TryGetInt32(out int num))
    {
        return num is 0 or 19;
    }

    return false;
}

static bool TryParseTimestamp(JsonElement obj, string prop, out DateTimeOffset timestamp)
{
    timestamp = default;
    if (!obj.TryGetProperty(prop, out JsonElement val))
    {
        return false;
    }

    if (val.ValueKind == JsonValueKind.String)
    {
        string? raw = val.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long unixVal))
    {
        long seconds = unixVal > 9_999_999_999L ? unixVal / 1000L : unixVal;
        timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    return false;
}

static string GetAuthorKey(string? id, string? name)
{
    if (!string.IsNullOrWhiteSpace(id))
    {
        return "id:" + id.Trim();
    }
    if (!string.IsNullOrWhiteSpace(name))
    {
        return "name:" + name.Trim().ToLowerInvariant();
    }
    return string.Empty;
}

static string FormatAuthorLabel(AuthorSummary author)
{
    string primary = !string.IsNullOrWhiteSpace(author.FullName) ? author.FullName : author.Id;
    if (!string.IsNullOrWhiteSpace(author.Nickname) &&
        !string.Equals(author.Nickname, author.Name, StringComparison.OrdinalIgnoreCase))
    {
        return $"{primary} ({author.Nickname})";
    }
    return primary;
}

static string? GetStringOrNull(JsonElement obj, string prop)
{
    if (obj.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String)
    {
        return val.GetString();
    }

    return null;
}

static string SanitizeFileName(string? name)
{
    if (string.IsNullOrWhiteSpace(name))
    {
        return string.Empty;
    }

    var sb = new StringBuilder(name.Length);
    foreach (char ch in name.Trim())
    {
        if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
        {
            sb.Append(char.ToLowerInvariant(ch));
        }
        else if (char.IsWhiteSpace(ch))
        {
            if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }
    }

    string cleaned = sb.ToString().Trim('-', '.');
    if (cleaned.Length > 48)
    {
        cleaned = cleaned[..48].TrimEnd('-');
    }

    return cleaned;
}

static string TruncateCell(string text, int maxLen)
{
    string cleaned = text.Replace("\r", "").Replace("\n", " ").Trim();
    return cleaned.Length <= maxLen ? cleaned : cleaned[..(maxLen - 1)] + "...";
}

static string TruncateSingleLine(string text, int maxLen)
{
    string single = text.Replace("\r", "").Replace("\n", " / ").Trim();
    return single.Length <= maxLen ? single : single[..(maxLen - 1)] + "...";
}

static void WriteJsonl(string path, List<ExportMessage> messages, string sourceLabel)
{
    var writerOptions = new JsonWriterOptions
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    var buffer = new ArrayBufferWriter<byte>(512);
    using FileStream fs = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
    using Utf8JsonWriter writer = new(buffer, writerOptions);

    foreach (ExportMessage msg in messages)
    {
        buffer.Clear();
        writer.Reset(buffer);

        writer.WriteStartObject();
        writer.WriteNumber("ts", msg.TimestampSec);
        writer.WriteString("src", sourceLabel);
        writer.WriteString("text", msg.Text);
        writer.WriteEndObject();
        writer.Flush();

        fs.Write(buffer.WrittenSpan);
        fs.WriteByte((byte)'\n');
    }
}

sealed record ExportMetadata(
    string? GuildId,
    string? GuildName,
    string? ChannelId,
    string? ChannelType,
    string? ChannelName,
    string? ExportedAt);

sealed class AuthorSummary(
    string key,
    string id,
    string name,
    string discriminator,
    string nickname,
    bool isBot)
{
    public string Key { get; } = key;
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public string Discriminator { get; set; } = discriminator;
    public string Nickname { get; set; } = nickname;
    public bool IsBot { get; set; } = isBot;
    public int TotalMessages { get; set; }
    public int TextMessages { get; set; }
    public int ChannelCount { get; set; }
    public int DmSelfVotes { get; set; }
    public int DmPartnerVotes { get; set; }
    public string? SampleText { get; set; }

    public string FullName =>
        !string.IsNullOrWhiteSpace(Discriminator) && Discriminator != "0000"
            ? $"{Name}#{Discriminator}"
            : Name;
}

sealed record ScanSummary(int TotalMessages, List<AuthorSummary> Authors);

sealed record ExportMessage(long TimestampUtcTicks, long TimestampSec, int Order, string Text);

sealed class ExtractResult
{
    public int MessagesTotal { get; set; }
    public int ExtractedCount { get; set; }
    public int SkippedOtherAuthors { get; set; }
    public int SkippedSystem { get; set; }
    public int SkippedEmptyMine { get; set; }
    public int SkippedMissingTimestamp { get; set; }
    public int SkippedDuplicates { get; set; }
    public List<ExportMessage> Messages { get; } = [];

    public void AddStatsFrom(ExtractResult other)
    {
        MessagesTotal += other.MessagesTotal;
        ExtractedCount += other.ExtractedCount;
        SkippedOtherAuthors += other.SkippedOtherAuthors;
        SkippedSystem += other.SkippedSystem;
        SkippedEmptyMine += other.SkippedEmptyMine;
        SkippedMissingTimestamp += other.SkippedMissingTimestamp;
        SkippedDuplicates += other.SkippedDuplicates;
    }
}
