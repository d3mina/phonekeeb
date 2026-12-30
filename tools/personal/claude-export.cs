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
string sourceLabel = "claude";
bool sortByTimestamp = true;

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
    string defaultCandidate = Path.Combine(Directory.GetCurrentDirectory(), "conversations.json");
    if (File.Exists(defaultCandidate))
    {
        inputArgs.Add(defaultCandidate);
    }
    else
    {
        Console.Write("Path to Claude export folder or conversations.json: ");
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
    Console.Error.WriteLine("Could not find conversations.json at the specified path(s).");
    PrintUsage();
    return 1;
}

string outputPath = ResolveOutputPath(outputArg);
if (inputPaths.Any(p => string.Equals(p, outputPath, StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine("Refusing to overwrite an input conversations.json file.");
    return 1;
}

var result = new ExtractResult();
var seenUuids = new HashSet<string>(StringComparer.Ordinal);
foreach (string inputPath in inputPaths)
{
    Console.WriteLine($"Reading {inputPath} ...");
    try
    {
        ExtractMessagesInto(inputPath, result, seenUuids);
    }
    catch (JsonException ex)
    {
        Console.Error.WriteLine($"Failed to parse JSON in {inputPath}: {ex.Message}");
        return 1;
    }
    catch (IOException ex)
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
catch (IOException ex)
{
    Console.Error.WriteLine($"I/O error writing output file: {ex.Message}");
    return 1;
}

Console.WriteLine(
    $"Done. Conversations: {result.ConversationsTotal:N0} ({result.ConversationsWithHumanText:N0} with your messages) | " +
    $"Total messages: {result.MessagesTotal:N0} | " +
    $"Extracted: {result.Messages.Count:N0}");

var skippedParts = new List<string>();
if (result.SkippedNonHuman > 0)
{
    skippedParts.Add($"assistant/other: {result.SkippedNonHuman:N0}");
}
if (result.SkippedEmptyHuman > 0)
{
    skippedParts.Add($"empty/non-text human: {result.SkippedEmptyHuman:N0}");
}
if (result.SkippedMissingTimestamp > 0)
{
    skippedParts.Add($"missing timestamp: {result.SkippedMissingTimestamp:N0}");
}
if (result.SkippedDuplicates > 0)
{
    skippedParts.Add($"duplicate uuid: {result.SkippedDuplicates:N0}");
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
    Console.WriteLine("  claude-export [<path-to-conversations.json-or-folder>] [-o <output-file-or-dir>] [options]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -o, --out <path>   Output .jsonl file or directory (default: ./claude_messages.jsonl)");
    Console.WriteLine("  --src <label>      Value for the \"src\" field (default: claude)");
    Console.WriteLine("  --unsorted         Preserve original export order instead of sorting by timestamp");
    Console.WriteLine("  -h, --help         Show this help");
}

static List<string> ResolveInputPaths(List<string> rawInputs)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var files = new List<string>();
    foreach (string raw in rawInputs)
    {
        string? resolved = ResolveInputPath(raw);
        if (resolved is not null && seen.Add(resolved))
        {
            files.Add(resolved);
        }
    }
    return files;
}

static string? ResolveInputPath(string? rawInput)
{
    if (string.IsNullOrWhiteSpace(rawInput))
    {
        return null;
    }

    string cleaned = rawInput.Trim().Trim('"');
    if (File.Exists(cleaned))
    {
        return Path.GetFullPath(cleaned);
    }

    if (Directory.Exists(cleaned))
    {
        string candidate = Path.Combine(cleaned, "conversations.json");
        if (File.Exists(candidate))
        {
            return Path.GetFullPath(candidate);
        }
    }

    return null;
}

static string ResolveOutputPath(string? rawOutput)
{
    const string defaultFileName = "claude_messages.jsonl";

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

static void ExtractMessagesInto(string inputPath, ExtractResult result, HashSet<string> seenUuids)
{
    var docOptions = new JsonDocumentOptions { MaxDepth = 256 };

    using FileStream fs = File.OpenRead(inputPath);
    using JsonDocument doc = JsonDocument.Parse(fs, docOptions);
    JsonElement root = doc.RootElement;

    if (root.ValueKind == JsonValueKind.Array)
    {
        foreach (JsonElement conv in root.EnumerateArray())
        {
            ProcessConversation(conv, result, seenUuids);
        }
    }
    else if (root.ValueKind == JsonValueKind.Object)
    {
        ProcessConversation(root, result, seenUuids);
    }
    else
    {
        throw new JsonException($"Expected top-level JSON array or object, got {root.ValueKind}.");
    }
}

static void ProcessConversation(JsonElement conv, ExtractResult result, HashSet<string> seenUuids)
{
    if (conv.ValueKind != JsonValueKind.Object)
    {
        return;
    }

    result.ConversationsTotal++;

    if (!conv.TryGetProperty("chat_messages", out JsonElement messagesEl) ||
        messagesEl.ValueKind != JsonValueKind.Array)
    {
        return;
    }

    bool hasConvTimestamp = TryParseTimestamp(conv, "created_at", out DateTimeOffset convCreatedAt) ||
                            TryParseTimestamp(conv, "updated_at", out convCreatedAt);

    bool hadHumanTextInConv = false;

    foreach (JsonElement msg in messagesEl.EnumerateArray())
    {
        if (msg.ValueKind != JsonValueKind.Object)
        {
            continue;
        }

        result.MessagesTotal++;

        string? sender = GetStringOrNull(msg, "sender");
        if (!string.Equals(sender, "human", StringComparison.OrdinalIgnoreCase))
        {
            result.SkippedNonHuman++;
            continue;
        }

        string? uuid = GetStringOrNull(msg, "uuid");
        if (!string.IsNullOrEmpty(uuid) && !seenUuids.Add(uuid))
        {
            result.SkippedDuplicates++;
            continue;
        }

        string? text = ExtractHumanText(msg);
        if (string.IsNullOrWhiteSpace(text))
        {
            result.SkippedEmptyHuman++;
            continue;
        }

        DateTimeOffset timestamp;
        if (!TryParseTimestamp(msg, "created_at", out timestamp) &&
            !TryParseTimestamp(msg, "updated_at", out timestamp))
        {
            if (!hasConvTimestamp)
            {
                result.SkippedMissingTimestamp++;
                continue;
            }
            timestamp = convCreatedAt;
        }

        hadHumanTextInConv = true;
        result.Messages.Add(new ExportMessage(
            TimestampUtcTicks: timestamp.UtcTicks,
            TimestampSec: timestamp.ToUnixTimeSeconds(),
            Order: result.Messages.Count,
            Text: text));
    }

    if (hadHumanTextInConv)
    {
        result.ConversationsWithHumanText++;
    }
}

static string? ExtractHumanText(JsonElement msg)
{
    // Prefer structured content blocks with type == "text" so we exclude
    // injected_prompt_block, image, document, tool_result, etc.
    if (msg.TryGetProperty("content", out JsonElement contentEl) &&
        contentEl.ValueKind == JsonValueKind.Array)
    {
        StringBuilder? sb = null;
        string? single = null;

        foreach (JsonElement block in contentEl.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? blockType = GetStringOrNull(block, "type");
            if (!string.Equals(blockType, "text", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? blockText = GetStringOrNull(block, "text");
            if (string.IsNullOrEmpty(blockText))
            {
                continue;
            }

            if (single is null)
            {
                single = blockText;
            }
            else
            {
                sb ??= new StringBuilder(single);
                sb.Append('\n').Append(blockText);
            }
        }

        if (sb is not null)
        {
            return sb.ToString();
        }

        if (!string.IsNullOrWhiteSpace(single))
        {
            return single;
        }
    }

    // Fallback for exports where only the top-level "text" property is populated.
    string? topText = GetStringOrNull(msg, "text");
    return string.IsNullOrWhiteSpace(topText) ? null : topText;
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

static string? GetStringOrNull(JsonElement obj, string prop)
{
    if (obj.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String)
    {
        return val.GetString();
    }

    return null;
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

sealed record ExportMessage(long TimestampUtcTicks, long TimestampSec, int Order, string Text);

sealed class ExtractResult
{
    public int ConversationsTotal { get; set; }
    public int ConversationsWithHumanText { get; set; }
    public int MessagesTotal { get; set; }
    public int SkippedNonHuman { get; set; }
    public int SkippedEmptyHuman { get; set; }
    public int SkippedMissingTimestamp { get; set; }
    public int SkippedDuplicates { get; set; }
    public List<ExportMessage> Messages { get; } = [];
}
