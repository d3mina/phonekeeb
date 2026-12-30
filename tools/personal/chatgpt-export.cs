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
string sourceLabel = "gpt";
bool sortByTimestamp = true;
bool allBranches = false;
bool skipVoice = false;

for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    switch (arg)
    {
        case "-h" or "--help" or "help":
            PrintUsage();
            return 0;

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

        case "--all-branches":
            allBranches = true;
            break;

        case "--skip-voice":
            skipVoice = true;
            break;

        case "--unsorted":
            sortByTimestamp = false;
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
    List<string> localFiles = FindConversationFilesInDirectory(Directory.GetCurrentDirectory());
    if (localFiles.Count > 0)
    {
        inputArgs.AddRange(localFiles);
    }
    else
    {
        Console.Write("Path to ChatGPT export folder or conversations*.json: ");
        string? line = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(line))
        {
            inputArgs.Add(line);
        }
    }
}

List<string> inputPaths = ResolveInputPaths(inputArgs);
if (inputPaths.Count == 0)
{
    Console.Error.WriteLine("Could not find conversations.json or conversations-*.json at the specified path(s).");
    PrintUsage();
    return 1;
}

string outputPath = ResolveOutputPath(outputArg);
if (inputPaths.Any(p => string.Equals(p, outputPath, StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine("Refusing to overwrite an input conversations JSON file.");
    return 1;
}

var result = new ExtractResult();
var seenIds = new HashSet<string>(StringComparer.Ordinal);
var options = new ExtractOptions(AllBranches: allBranches, SkipVoice: skipVoice);

Console.WriteLine($"Found {inputPaths.Count:N0} input file(s).");

foreach (string inputPath in inputPaths)
{
    Console.WriteLine($"Reading {inputPath} ...");
    try
    {
        ExtractMessagesFromFile(inputPath, options, result, seenIds);
        result.FilesRead++;
    }
    catch (JsonException ex)
    {
        Console.Error.WriteLine($"Failed to parse JSON in {inputPath}: {ex.Message}");
        return 1;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"I/O error reading {inputPath}: {ex.Message}");
        return 1;
    }
}

if (sortByTimestamp)
{
    result.Messages.Sort(static (a, b) =>
    {
        int cmp = a.TimestampUtcTicks.CompareTo(b.TimestampUtcTicks);
        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
    });
}

string? outputDir = Path.GetDirectoryName(outputPath);
if (!string.IsNullOrEmpty(outputDir))
{
    Directory.CreateDirectory(outputDir);
}

try
{
    WriteJsonl(outputPath, result.Messages, sourceLabel);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"I/O error writing output file: {ex.Message}");
    return 1;
}

Console.WriteLine(
    $"Done. Files: {result.FilesRead:N0} | " +
    $"Conversations: {result.ConversationsTotal:N0} ({result.ConversationsWithUserText:N0} with your messages) | " +
    $"Total messages: {result.MessagesTotal:N0} | " +
    $"Extracted: {result.Messages.Count:N0}");

var skippedParts = new List<string>();
if (result.SkippedNonUser > 0)
{
    skippedParts.Add($"assistant/system/tool: {result.SkippedNonUser:N0}");
}
if (result.SkippedHidden > 0)
{
    skippedParts.Add($"hidden/custom instructions: {result.SkippedHidden:N0}");
}
if (result.SkippedEmptyUser > 0)
{
    skippedParts.Add($"empty/non-text user: {result.SkippedEmptyUser:N0}");
}
if (result.SkippedMissingTimestamp > 0)
{
    skippedParts.Add($"missing timestamp: {result.SkippedMissingTimestamp:N0}");
}
if (result.SkippedDuplicates > 0)
{
    skippedParts.Add($"duplicate id: {result.SkippedDuplicates:N0}");
}

if (skippedParts.Count > 0)
{
    Console.WriteLine($"Skipped: {string.Join(" | ", skippedParts)}");
}

if (result.Messages.Count > 0)
{
    long minTs = result.Messages.Min(static m => m.TimestampSec);
    long maxTs = result.Messages.Max(static m => m.TimestampSec);
    string fromDate = DateTimeOffset.FromUnixTimeSeconds(minTs).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    string toDate = DateTimeOffset.FromUnixTimeSeconds(maxTs).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    Console.WriteLine($"Date range: {fromDate} .. {toDate}");
}

Console.WriteLine($"Output: {outputPath}");
return 0;

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  chatgpt-export [<path-to-folder-or-conversations*.json> ...] [-o <output-file-or-dir>] [options]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -o, --out <path>   Output .jsonl file or directory (default: ./chatgpt_messages.jsonl)");
    Console.WriteLine("  --src <label>      Value for the \"src\" field (default: gpt)");
    Console.WriteLine("  --all-branches     Include user messages from edited/abandoned branches (default: active branch only)");
    Console.WriteLine("  --skip-voice       Skip voice-mode audio_transcription messages");
    Console.WriteLine("  --unsorted         Preserve original export order instead of sorting by timestamp");
    Console.WriteLine("  -h, --help         Show this help");
}

static List<string> ResolveInputPaths(List<string> rawInputs)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var files = new List<string>();

    foreach (string raw in rawInputs)
    {
        string cleaned = raw.Trim().Trim('"');
        if (string.IsNullOrEmpty(cleaned))
        {
            continue;
        }

        if (File.Exists(cleaned))
        {
            string full = Path.GetFullPath(cleaned);
            if (seen.Add(full))
            {
                files.Add(full);
            }
        }
        else if (Directory.Exists(cleaned))
        {
            foreach (string path in FindConversationFilesInDirectory(cleaned))
            {
                if (seen.Add(path))
                {
                    files.Add(path);
                }
            }
        }
        else if (cleaned.Contains('*') || cleaned.Contains('?'))
        {
            string? dirPart = Path.GetDirectoryName(cleaned);
            string dir = string.IsNullOrEmpty(dirPart) ? Directory.GetCurrentDirectory() : dirPart;
            string pattern = Path.GetFileName(cleaned);

            if (Directory.Exists(dir) && !string.IsNullOrEmpty(pattern))
            {
                int matched = 0;
                foreach (string path in SortConversationFiles(Directory.EnumerateFiles(dir, pattern)))
                {
                    matched++;
                    string full = Path.GetFullPath(path);
                    if (seen.Add(full))
                    {
                        files.Add(full);
                    }
                }

                if (matched == 0)
                {
                    Console.Error.WriteLine($"Warning: pattern matched no files, skipping: {cleaned}");
                }
            }
            else
            {
                Console.Error.WriteLine($"Warning: pattern matched no files, skipping: {cleaned}");
            }
        }
        else
        {
            Console.Error.WriteLine($"Warning: path not found, skipping: {cleaned}");
        }
    }

    return files;
}

static List<string> FindConversationFilesInDirectory(string dir)
{
    IEnumerable<string> matches = Directory.EnumerateFiles(dir, "conversations*.json", SearchOption.TopDirectoryOnly)
        .Where(static p => IsConversationExportFileName(Path.GetFileName(p)));

    return SortConversationFiles(matches)
        .Select(static p => Path.GetFullPath(p))
        .ToList();
}

static IEnumerable<string> SortConversationFiles(IEnumerable<string> paths)
{
    return paths
        .OrderBy(static p => GetConversationFileGroup(Path.GetFileName(p)))
        .ThenBy(static p => GetConversationFileIndex(Path.GetFileName(p)))
        .ThenBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);
}

static bool IsConversationExportFileName(string fileName)
{
    if (string.Equals(fileName, "conversations.json", StringComparison.OrdinalIgnoreCase))
    {
        return true;
    }

    return fileName.StartsWith("conversations-", StringComparison.OrdinalIgnoreCase) &&
           fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
}

static int GetConversationFileGroup(string fileName)
{
    if (string.Equals(fileName, "conversations.json", StringComparison.OrdinalIgnoreCase))
    {
        return 0;
    }

    return TryParseConversationShardIndex(fileName, out _) ? 1 : 2;
}

static int GetConversationFileIndex(string fileName)
{
    return TryParseConversationShardIndex(fileName, out int num) ? num : 0;
}

static bool TryParseConversationShardIndex(string fileName, out int num)
{
    num = 0;
    const string prefix = "conversations-";
    const string suffix = ".json";

    if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
        fileName.Length > prefix.Length + suffix.Length)
    {
        ReadOnlySpan<char> middle = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
        return int.TryParse(middle, NumberStyles.Integer, CultureInfo.InvariantCulture, out num);
    }

    return false;
}

static string ResolveOutputPath(string? rawOutput)
{
    const string defaultFileName = "chatgpt_messages.jsonl";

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

static void ExtractMessagesFromFile(
    string inputPath,
    ExtractOptions options,
    ExtractResult result,
    HashSet<string> seenIds)
{
    var docOptions = new JsonDocumentOptions { MaxDepth = 256 };

    using FileStream fs = File.OpenRead(inputPath);
    using JsonDocument doc = JsonDocument.Parse(fs, docOptions);
    JsonElement root = doc.RootElement;

    if (root.ValueKind == JsonValueKind.Array)
    {
        foreach (JsonElement conv in root.EnumerateArray())
        {
            ProcessConversation(conv, options, result, seenIds);
        }
    }
    else if (root.ValueKind == JsonValueKind.Object)
    {
        ProcessConversation(root, options, result, seenIds);
    }
    else
    {
        throw new JsonException($"Expected top-level JSON array or object, got {root.ValueKind}.");
    }
}

static void ProcessConversation(
    JsonElement conv,
    ExtractOptions options,
    ExtractResult result,
    HashSet<string> seenIds)
{
    if (conv.ValueKind != JsonValueKind.Object)
    {
        return;
    }

    result.ConversationsTotal++;

    if (!conv.TryGetProperty("mapping", out JsonElement mappingEl) ||
        mappingEl.ValueKind != JsonValueKind.Object)
    {
        return;
    }

    bool hasConvTimestamp = TryParseTimestamp(conv, "create_time", out long convTicks, out long convSec) ||
                            TryParseTimestamp(conv, "update_time", out convTicks, out convSec);

    // Index mapping nodes once in O(N) to avoid O(N^2) property scans on JsonDocument.
    var nodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    foreach (JsonProperty prop in mappingEl.EnumerateObject())
    {
        nodes[prop.Name] = prop.Value;
    }

    if (nodes.Count == 0)
    {
        return;
    }

    List<JsonElement> orderedNodes;
    string? currentNodeId = GetStringOrNull(conv, "current_node");
    if (!options.AllBranches && !string.IsNullOrEmpty(currentNodeId) && nodes.ContainsKey(currentNodeId))
    {
        orderedNodes = new List<JsonElement>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = currentNodeId;

        while (!string.IsNullOrEmpty(cursor) &&
               visited.Add(cursor) &&
               nodes.TryGetValue(cursor, out JsonElement node))
        {
            orderedNodes.Add(node);
            cursor = node.ValueKind == JsonValueKind.Object ? GetStringOrNull(node, "parent") : null;
        }

        orderedNodes.Reverse();
    }
    else
    {
        orderedNodes = new List<JsonElement>(nodes.Values);
    }

    bool hadUserTextInConv = false;

    foreach (JsonElement node in orderedNodes)
    {
        if (node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty("message", out JsonElement msg) ||
            msg.ValueKind != JsonValueKind.Object)
        {
            continue;
        }

        result.MessagesTotal++;

        string? role = null;
        if (msg.TryGetProperty("author", out JsonElement authorEl) &&
            authorEl.ValueKind == JsonValueKind.Object)
        {
            role = GetStringOrNull(authorEl, "role");
        }

        if (!string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
        {
            result.SkippedNonUser++;
            continue;
        }

        if (IsHiddenMessage(msg))
        {
            result.SkippedHidden++;
            continue;
        }

        string? msgId = GetStringOrNull(msg, "id");
        if (!string.IsNullOrEmpty(msgId) && !seenIds.Add(msgId))
        {
            result.SkippedDuplicates++;
            continue;
        }

        string? text = ExtractUserText(msg, options.SkipVoice);
        if (string.IsNullOrWhiteSpace(text))
        {
            result.SkippedEmptyUser++;
            continue;
        }

        long tsTicks;
        long tsSec;
        if (!TryParseTimestamp(msg, "create_time", out tsTicks, out tsSec) &&
            !TryParseTimestamp(msg, "update_time", out tsTicks, out tsSec))
        {
            if (!hasConvTimestamp)
            {
                result.SkippedMissingTimestamp++;
                continue;
            }
            tsTicks = convTicks;
            tsSec = convSec;
        }

        hadUserTextInConv = true;
        result.Messages.Add(new ExportMessage(
            TimestampUtcTicks: tsTicks,
            TimestampSec: tsSec,
            Order: result.Messages.Count,
            Text: text));
    }

    if (hadUserTextInConv)
    {
        result.ConversationsWithUserText++;
    }
}

static bool IsHiddenMessage(JsonElement msg)
{
    if (msg.TryGetProperty("metadata", out JsonElement meta) &&
        meta.ValueKind == JsonValueKind.Object)
    {
        if (GetBoolOrFalse(meta, "is_visually_hidden_from_conversation") ||
            GetBoolOrFalse(meta, "is_user_system_message") ||
            GetBoolOrFalse(meta, "rebase_developer_message") ||
            GetBoolOrFalse(meta, "rebase_system_message") ||
            GetBoolOrFalse(meta, "is_contextual_answers_system_message"))
        {
            return true;
        }
    }

    if (msg.TryGetProperty("content", out JsonElement content) &&
        content.ValueKind == JsonValueKind.Object)
    {
        string? contentType = GetStringOrNull(content, "content_type");
        if (string.Equals(contentType, "user_editable_context", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

static string? ExtractUserText(JsonElement msg, bool skipVoice)
{
    if (!msg.TryGetProperty("content", out JsonElement content) ||
        content.ValueKind != JsonValueKind.Object)
    {
        return null;
    }

    string? contentType = GetStringOrNull(content, "content_type");

    // Extract only from user-authored text, multimodal_text, and voice audio_transcription blocks.
    // Ignore user_editable_context, thoughts, code, execution_output, system_error, etc.
    bool isText = string.IsNullOrEmpty(contentType) ||
                  string.Equals(contentType, "text", StringComparison.OrdinalIgnoreCase);
    bool isMultimodal = string.Equals(contentType, "multimodal_text", StringComparison.OrdinalIgnoreCase);
    bool isAudioTranscript = string.Equals(contentType, "audio_transcription", StringComparison.OrdinalIgnoreCase);

    if (isAudioTranscript && skipVoice)
    {
        return null;
    }

    if (!isText && !isMultimodal && !isAudioTranscript)
    {
        return null;
    }

    if (content.TryGetProperty("parts", out JsonElement partsEl) &&
        partsEl.ValueKind == JsonValueKind.Array)
    {
        StringBuilder? sb = null;
        string? single = null;

        foreach (JsonElement part in partsEl.EnumerateArray())
        {
            string? partText = null;

            if (part.ValueKind == JsonValueKind.String)
            {
                partText = part.GetString();
            }
            else if (part.ValueKind == JsonValueKind.Object && !skipVoice)
            {
                string? partType = GetStringOrNull(part, "content_type");
                if (string.Equals(partType, "audio_transcription", StringComparison.OrdinalIgnoreCase))
                {
                    partText = GetStringOrNull(part, "text");
                }
            }

            if (string.IsNullOrWhiteSpace(partText))
            {
                continue;
            }

            if (single is null)
            {
                single = partText;
            }
            else
            {
                sb ??= new StringBuilder(single);
                sb.Append('\n').Append(partText);
            }
        }

        if (sb is not null)
        {
            string combined = sb.ToString();
            return string.IsNullOrWhiteSpace(combined) ? null : combined;
        }

        if (!string.IsNullOrWhiteSpace(single))
        {
            return single;
        }
    }

    // Fallback for exports or content types storing text directly in "text" instead of "parts".
    if (isText || isAudioTranscript)
    {
        string? directText = GetStringOrNull(content, "text");
        if (!string.IsNullOrWhiteSpace(directText))
        {
            return directText;
        }
    }

    return null;
}

static bool TryParseTimestamp(JsonElement obj, string prop, out long utcTicks, out long unixSec)
{
    utcTicks = 0;
    unixSec = 0;

    if (!obj.TryGetProperty(prop, out JsonElement val))
    {
        return false;
    }

    if (val.ValueKind == JsonValueKind.Number)
    {
        if (!val.TryGetDouble(out double raw) || !double.IsFinite(raw) || raw <= 0)
        {
            return false;
        }

        double seconds = raw > 9_999_999_999.0 ? raw / 1000.0 : raw;
        if (seconds > 253_402_300_799.0)
        {
            return false;
        }

        unixSec = (long)Math.Floor(seconds);
        long fracTicks = (long)Math.Round((seconds - unixSec) * TimeSpan.TicksPerSecond);
        utcTicks = DateTimeOffset.UnixEpoch.UtcTicks + (unixSec * TimeSpan.TicksPerSecond) + fracTicks;
        return true;
    }

    if (val.ValueKind == JsonValueKind.String)
    {
        string? raw = val.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset dto))
        {
            utcTicks = dto.UtcTicks;
            unixSec = dto.ToUnixTimeSeconds();
            return true;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) && parsed > 0)
        {
            double seconds = parsed > 9_999_999_999.0 ? parsed / 1000.0 : parsed;
            if (seconds <= 253_402_300_799.0)
            {
                unixSec = (long)Math.Floor(seconds);
                long fracTicks = (long)Math.Round((seconds - unixSec) * TimeSpan.TicksPerSecond);
                utcTicks = DateTimeOffset.UnixEpoch.UtcTicks + (unixSec * TimeSpan.TicksPerSecond) + fracTicks;
                return true;
            }
        }
    }

    return false;
}

static string? GetStringOrNull(JsonElement obj, string prop)
{
    if (obj.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String)
    {
        return val.GetString();
    }

    return null;
}

static bool GetBoolOrFalse(JsonElement obj, string prop)
{
    return obj.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.True;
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

sealed record ExtractOptions(bool AllBranches, bool SkipVoice);

sealed record ExportMessage(long TimestampUtcTicks, long TimestampSec, int Order, string Text);

sealed class ExtractResult
{
    public int FilesRead { get; set; }
    public int ConversationsTotal { get; set; }
    public int ConversationsWithUserText { get; set; }
    public int MessagesTotal { get; set; }
    public int SkippedNonUser { get; set; }
    public int SkippedHidden { get; set; }
    public int SkippedEmptyUser { get; set; }
    public int SkippedMissingTimestamp { get; set; }
    public int SkippedDuplicates { get; set; }
    public List<ExportMessage> Messages { get; } = [];
}
