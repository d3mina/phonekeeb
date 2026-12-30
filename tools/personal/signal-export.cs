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

string? inputArg = null;
string? outputDirArg = null;
string? chatsArg = null;
string? saveSelectionArg = null;
bool combineFlag = false;
bool quietNames = false;

for (int i = 0; i < args.Length; i++)
{
    if ((args[i] is "-o" or "--out") && i + 1 < args.Length)
    {
        outputDirArg = args[++i];
    }
    else if (args[i] == "--chats" && i + 1 < args.Length)
    {
        chatsArg = args[++i];
    }
    else if (args[i] == "--save-selection" && i + 1 < args.Length)
    {
        saveSelectionArg = args[++i];
    }
    else if (args[i] == "--combine")
    {
        combineFlag = true;
    }
    else if (args[i] == "--quiet-names")
    {
        quietNames = true;
    }
    else if (args[i] is "-h" or "--help" or "help")
    {
        PrintUsage();
        return 0;
    }
    else if (inputArg is null)
    {
        inputArg = args[i];
    }
}

if (string.IsNullOrWhiteSpace(inputArg))
{
    Console.Write("Path to Signal export folder or main.jsonl: ");
    inputArg = Console.ReadLine();
}

string? mainJsonlPath = ResolveMainJsonlPath(inputArg);
if (mainJsonlPath is null)
{
    Console.Error.WriteLine("Could not find main.jsonl at the specified path.");
    PrintUsage();
    return 1;
}

string exportRootDir = Path.GetDirectoryName(mainJsonlPath) ?? Directory.GetCurrentDirectory();
string outputDir = string.IsNullOrWhiteSpace(outputDirArg)
    ? Path.Combine(Directory.GetCurrentDirectory(), "exports")
    : Path.GetFullPath(outputDirArg.Trim().Trim('"'));

CheckMetadataVersion(exportRootDir);

Console.WriteLine($"Scanning {mainJsonlPath} ...");
ScanResult scan = ScanExport(mainJsonlPath);

Console.WriteLine(
    $"Done. Lines: {scan.TotalLines:N0} | Chats: {scan.Chats.Count:N0} | " +
    $"Your text messages: {scan.TotalOutgoingTextMessages:N0}" +
    (scan.SkippedLines > 0 ? $" | Malformed lines skipped: {scan.SkippedLines:N0}" : ""));

List<ChatSummary> activeChats = scan.BuildSummaries()
    .Where(c => c.MyTextMessages > 0)
    .OrderByDescending(c => c.MyTextMessages)
    .ThenByDescending(c => c.LastTimestampMs)
    .ToList();

if (activeChats.Count == 0)
{
    Console.WriteLine("No chats with outgoing text messages were found.");
    return 0;
}

if (!string.IsNullOrWhiteSpace(chatsArg))
{
    List<ChatSummary>? batchSelected = ParseBatchChatsSpec(chatsArg, activeChats);
    if (batchSelected is null || batchSelected.Count == 0)
    {
        Console.Error.WriteLine($"Invalid or empty --chats selection: '{chatsArg}'.");
        return 1;
    }

    Directory.CreateDirectory(outputDir);
    ExportSelectedChats(mainJsonlPath, scan.SelfRecipientId, batchSelected, outputDir, combineFlag, quietNames);
    SaveSelectionIfRequested(saveSelectionArg, chatsArg.Trim(), batchSelected, activeChats.Count);
    return 0;
}

Console.WriteLine($"Output directory: {outputDir}");

string? filter = null;
List<ChatSummary> visibleChats = activeChats;
PrintChatTable(visibleChats, filter);

while (true)
{
    Console.WriteLine();
    Console.Write("Select chat #(s) to export (Enter or '*' = all, e.g. 1,3,5, -2 to exclude, /search, or 'q'): ");
    string? input = Console.ReadLine()?.Trim();

    if (input is null ||
        input.Equals("q", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    if (input.Equals("all", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(filter))
    {
        filter = null;
        visibleChats = activeChats;
        PrintChatTable(visibleChats, filter);
        continue;
    }

    if (input.StartsWith('/'))
    {
        filter = input[1..].Trim();
        visibleChats = string.IsNullOrEmpty(filter)
            ? activeChats
            : activeChats
                .Where(c => c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            (c.Detail?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        PrintChatTable(visibleChats, filter);
        continue;
    }

    bool selectedAllVisible = string.IsNullOrEmpty(input) ||
                              input == "*" ||
                              input.Equals("all", StringComparison.OrdinalIgnoreCase);

    List<ChatSummary>? selected = selectedAllVisible
        ? visibleChats.ToList()
        : ParseSelection(input, visibleChats);

    if (selected is null || selected.Count == 0)
    {
        Console.WriteLine("Invalid selection. Press Enter or '*' for all, enter row numbers (1,3,5 or -2), /filter, or 'q'.");
        continue;
    }

    bool combine = combineFlag;
    if (!combine && selected.Count > 1 && string.IsNullOrWhiteSpace(saveSelectionArg))
    {
        Console.Write($"Export {selected.Count} chats as [S]eparate files or [C]ombined single file? (default: S): ");
        string? mode = Console.ReadLine()?.Trim();
        combine = mode is not null && mode.Equals("c", StringComparison.OrdinalIgnoreCase);
    }

    Directory.CreateDirectory(outputDir);
    ExportSelectedChats(mainJsonlPath, scan.SelfRecipientId, selected, outputDir, combine, quietNames);

    if (!string.IsNullOrWhiteSpace(saveSelectionArg))
    {
        string spec = (selectedAllVisible && string.IsNullOrEmpty(filter))
            ? "all"
            : string.Join(',', selected.Select(c => "id:" + c.ChatId));
        SaveSelectionIfRequested(saveSelectionArg, spec, selected, activeChats.Count);
        break;
    }
}

return 0;

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  dotnet signal-export.cs <path-to-export-folder-or-main.jsonl> [-o <output-dir>] [--chats all|1,3,5|-2] [--combine]");
}

static void SaveSelectionIfRequested(string? savePath, string rawSpec, List<ChatSummary> selected, int totalActive)
{
    if (string.IsNullOrWhiteSpace(savePath))
    {
        return;
    }

    string normalized = (rawSpec.Equals("all", StringComparison.OrdinalIgnoreCase) || rawSpec == "*" || selected.Count == totalActive)
        ? "all"
        : string.Join(',', selected.Select(c => "id:" + c.ChatId));
    string? dir = Path.GetDirectoryName(Path.GetFullPath(savePath));
    if (!string.IsNullOrEmpty(dir))
    {
        Directory.CreateDirectory(dir);
    }
    File.WriteAllText(savePath, normalized, Encoding.UTF8);
}

static List<ChatSummary>? ParseBatchChatsSpec(string spec, List<ChatSummary> activeChats)
{
    string trimmed = spec.Trim();
    if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed == "*")
    {
        return activeChats.ToList();
    }
    return ParseSelection(trimmed, activeChats);
}

static string? ResolveMainJsonlPath(string? rawInput)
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
        string candidate = Path.Combine(cleaned, "main.jsonl");
        if (File.Exists(candidate))
        {
            return Path.GetFullPath(candidate);
        }
    }

    return null;
}

static void CheckMetadataVersion(string exportRootDir)
{
    string metadataPath = Path.Combine(exportRootDir, "metadata.json");
    if (!File.Exists(metadataPath))
    {
        return;
    }

    try
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(metadataPath, Encoding.UTF8));
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            TryGetInt64(doc.RootElement, "version", out long version))
        {
            Console.WriteLine($"Detected Signal export metadata version: {version}");
            if (version != 1)
            {
                Console.WriteLine("Warning: This tool was built for version 1 exports; attempting best-effort parse.");
            }
        }
    }
    catch
    {
        // Ignore unreadable metadata.json and proceed with main.jsonl.
    }
}

static ScanResult ScanExport(string mainJsonlPath)
{
    var result = new ScanResult();

    foreach (string line in File.ReadLines(mainJsonlPath, Encoding.UTF8))
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            continue;
        }

        result.TotalLines++;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (root.TryGetProperty("recipient", out JsonElement recipientEl) &&
                recipientEl.ValueKind == JsonValueKind.Object)
            {
                RecipientInfo? info = ParseRecipient(recipientEl);
                if (info is not null)
                {
                    result.Recipients[info.Id] = info;
                    if (info.Kind == RecipientKind.Self)
                    {
                        result.SelfRecipientId = info.Id;
                    }
                }
                continue;
            }

            if (root.TryGetProperty("chat", out JsonElement chatEl) &&
                chatEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetIdString(chatEl, "id", out string chatId) &&
                    TryGetIdString(chatEl, "recipientId", out string recipientId))
                {
                    result.Chats[chatId] = recipientId;
                }
                continue;
            }

            if (root.TryGetProperty("chatItem", out JsonElement itemEl) &&
                itemEl.ValueKind == JsonValueKind.Object)
            {
                if (!TryGetIdString(itemEl, "chatId", out string chatId))
                {
                    continue;
                }

                if (!result.Stats.TryGetValue(chatId, out ChatStats? stats))
                {
                    stats = new ChatStats();
                    result.Stats[chatId] = stats;
                }

                stats.TotalItems++;

                if (TryExtractOutgoingTextMessage(itemEl, result.SelfRecipientId, out long tsMs, out _))
                {
                    stats.MyTextMessages++;
                    result.TotalOutgoingTextMessages++;
                    if (tsMs > 0)
                    {
                        if (stats.FirstTimestampMs == 0 || tsMs < stats.FirstTimestampMs)
                        {
                            stats.FirstTimestampMs = tsMs;
                        }
                        if (tsMs > stats.LastTimestampMs)
                        {
                            stats.LastTimestampMs = tsMs;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            result.SkippedLines++;
        }
    }

    return result;
}

static RecipientInfo? ParseRecipient(JsonElement el)
{
    if (!TryGetIdString(el, "id", out string id))
    {
        return null;
    }

    if (el.TryGetProperty("self", out _))
    {
        return new RecipientInfo(id, RecipientKind.Self, "Note to Self", null);
    }

    if (el.TryGetProperty("contact", out JsonElement contactEl) &&
        contactEl.ValueKind == JsonValueKind.Object)
    {
        string? phone = FormatPhone(contactEl);
        string? name = ResolveContactName(contactEl);
        string displayName = !string.IsNullOrWhiteSpace(name)
            ? name
            : !string.IsNullOrWhiteSpace(phone)
                ? phone
                : $"Contact #{id}";

        string? detail = !string.IsNullOrWhiteSpace(name) ? phone : null;
        return new RecipientInfo(id, RecipientKind.Contact, displayName, detail);
    }

    if (el.TryGetProperty("group", out JsonElement groupEl) &&
        groupEl.ValueKind == JsonValueKind.Object)
    {
        string? title = ResolveGroupTitle(groupEl);
        string displayName = !string.IsNullOrWhiteSpace(title) ? title : $"Group #{id}";
        return new RecipientInfo(id, RecipientKind.Group, displayName, null);
    }

    if (el.TryGetProperty("releaseNotes", out _))
    {
        return new RecipientInfo(id, RecipientKind.Other, "Signal Release Notes", null);
    }

    if (el.TryGetProperty("distributionList", out _))
    {
        return new RecipientInfo(id, RecipientKind.Other, $"Distribution List #{id}", null);
    }

    return new RecipientInfo(id, RecipientKind.Other, $"Recipient #{id}", null);
}

static string? ResolveContactName(JsonElement contactEl)
{
    // 1. Custom Signal nickname (object { given, family } or string)
    if (contactEl.TryGetProperty("nickname", out JsonElement nickEl))
    {
        if (nickEl.ValueKind == JsonValueKind.Object)
        {
            string? nick = JoinNames(GetStringOrNull(nickEl, "given"), GetStringOrNull(nickEl, "family"));
            if (!string.IsNullOrWhiteSpace(nick))
            {
                return nick;
            }
        }
        else if (nickEl.ValueKind == JsonValueKind.String)
        {
            string? nick = nickEl.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(nick))
            {
                return nick;
            }
        }
    }

    // 2. Device address-book contact name
    string? systemName = JoinNames(
        GetStringOrNull(contactEl, "systemGivenName"),
        GetStringOrNull(contactEl, "systemFamilyName"));
    if (!string.IsNullOrWhiteSpace(systemName))
    {
        return systemName;
    }

    string? systemNick = GetStringOrNull(contactEl, "systemNickname");
    if (!string.IsNullOrWhiteSpace(systemNick))
    {
        return systemNick;
    }

    // 3. Signal profile name
    string? profileName = JoinNames(
        GetStringOrNull(contactEl, "profileGivenName"),
        GetStringOrNull(contactEl, "profileFamilyName"));
    if (!string.IsNullOrWhiteSpace(profileName))
    {
        return profileName;
    }

    // 4. Signal username
    string? username = GetStringOrNull(contactEl, "username");
    if (!string.IsNullOrWhiteSpace(username))
    {
        return username;
    }

    return null;
}

static string? FormatPhone(JsonElement contactEl)
{
    if (!TryGetIdString(contactEl, "e164", out string rawPhone))
    {
        return null;
    }

    rawPhone = rawPhone.Trim();
    if (string.IsNullOrEmpty(rawPhone) || rawPhone == "0")
    {
        return null;
    }

    return rawPhone.StartsWith('+') ? rawPhone : "+" + rawPhone;
}

static string? ResolveGroupTitle(JsonElement groupEl)
{
    // Signal Backup.proto: group.snapshot.title.title (GroupAttributeBlob)
    if (groupEl.TryGetProperty("snapshot", out JsonElement snapshotEl) &&
        snapshotEl.ValueKind == JsonValueKind.Object &&
        snapshotEl.TryGetProperty("title", out JsonElement titleEl))
    {
        if (titleEl.ValueKind == JsonValueKind.Object)
        {
            string? inner = GetStringOrNull(titleEl, "title");
            if (!string.IsNullOrWhiteSpace(inner))
            {
                return inner;
            }
        }
        else if (titleEl.ValueKind == JsonValueKind.String)
        {
            string? direct = titleEl.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(direct))
            {
                return direct;
            }
        }
    }

    // Defensive fallback
    string? fallback = GetStringOrNull(groupEl, "title");
    return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
}

static bool TryExtractOutgoingTextMessage(
    JsonElement itemEl,
    string? selfRecipientId,
    out long timestampMs,
    out string text)
{
    timestampMs = 0;
    text = string.Empty;

    bool hasOutgoing = itemEl.TryGetProperty("outgoing", out _);
    bool hasIncoming = itemEl.TryGetProperty("incoming", out _);
    bool hasDirectionless = itemEl.TryGetProperty("directionless", out _);

    bool isMine = hasOutgoing;
    if (!isMine && !hasIncoming && !hasDirectionless && selfRecipientId is not null &&
        TryGetIdString(itemEl, "authorId", out string authorId))
    {
        isMine = authorId == selfRecipientId;
    }

    if (!isMine)
    {
        return false;
    }

    if (!itemEl.TryGetProperty("standardMessage", out JsonElement stdMsgEl) ||
        stdMsgEl.ValueKind != JsonValueKind.Object)
    {
        return false;
    }

    if (!stdMsgEl.TryGetProperty("text", out JsonElement textEl) ||
        textEl.ValueKind != JsonValueKind.Object)
    {
        return false;
    }

    string? body = GetStringOrNull(textEl, "body");
    if (string.IsNullOrWhiteSpace(body))
    {
        return false;
    }

    if (!TryGetInt64(itemEl, "dateSent", out timestampMs))
    {
        return false;
    }

    text = body;
    return true;
}

static void ExportSelectedChats(
    string mainJsonlPath,
    string? selfRecipientId,
    List<ChatSummary> selected,
    string outputDir,
    bool combine,
    bool quietNames = false)
{
    HashSet<string> selectedIds = selected.Select(c => c.ChatId).ToHashSet(StringComparer.Ordinal);
    Dictionary<string, List<ExportMessage>> perChat = selected.ToDictionary(
        c => c.ChatId,
        _ => new List<ExportMessage>(),
        StringComparer.Ordinal);

    foreach (string line in File.ReadLines(mainJsonlPath, Encoding.UTF8))
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            continue;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("chatItem", out JsonElement itemEl) ||
                itemEl.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!TryGetIdString(itemEl, "chatId", out string chatId) ||
                !selectedIds.Contains(chatId))
            {
                continue;
            }

            if (TryExtractOutgoingTextMessage(itemEl, selfRecipientId, out long tsMs, out string body))
            {
                perChat[chatId].Add(new ExportMessage(tsMs, ToUnixSeconds(tsMs), body));
            }
        }
        catch (JsonException)
        {
            // Skip malformed lines.
        }
    }

    if (combine)
    {
        List<ExportMessage> combined = perChat.Values
            .SelectMany(list => list)
            .OrderBy(m => m.TimestampMs)
            .ToList();

        string fileName = $"signal_combined_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl";
        string path = Path.Combine(outputDir, fileName);
        WriteJsonl(path, combined);
        Console.WriteLine($"Exported {combined.Count:N0} messages -> {path}");
        return;
    }

    int totalExported = 0;
    int filesWritten = 0;
    foreach (ChatSummary chat in selected)
    {
        List<ExportMessage> messages = perChat[chat.ChatId];
        if (messages.Count == 0)
        {
            continue;
        }
        messages.Sort((a, b) => a.TimestampMs.CompareTo(b.TimestampMs));

        string fileName = quietNames
            ? $"signal_chat{SanitizeFileName(chat.ChatId)}.jsonl"
            : $"signal_{SanitizeFileName(chat.DisplayName)}_chat{SanitizeFileName(chat.ChatId)}.jsonl";
        string path = Path.Combine(outputDir, fileName);
        WriteJsonl(path, messages);
        totalExported += messages.Count;
        filesWritten++;
        if (!quietNames)
        {
            Console.WriteLine($"Exported {messages.Count:N0} messages ({chat.DisplayName}) -> {path}");
        }
    }

    if (quietNames)
    {
        Console.WriteLine($"Exported {totalExported:N0} Signal messages across {filesWritten:N0} chat file(s).");
    }
}

static void WriteJsonl(string path, List<ExportMessage> messages)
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
        writer.WriteString("src", "signal");
        writer.WriteString("text", msg.Text);
        writer.WriteEndObject();
        writer.Flush();

        fs.Write(buffer.WrittenSpan);
        fs.WriteByte((byte)'\n');
    }
}

static void PrintChatTable(List<ChatSummary> chats, string? filter)
{
    Console.WriteLine();
    if (!string.IsNullOrEmpty(filter))
    {
        Console.WriteLine($"Filtered by \"{filter}\" ({chats.Count} match(es)):");
    }

    if (chats.Count == 0)
    {
        Console.WriteLine("  (no matching chats)");
        return;
    }

    Console.WriteLine($" {"#",3} | {"Type",-5} | {"My Msgs",7} | {"Last Date",-10} | Chat");
    Console.WriteLine($"-----+-------+---------+------------+------------------------------");

    for (int i = 0; i < chats.Count; i++)
    {
        ChatSummary c = chats[i];
        string kind = c.Kind switch
        {
            RecipientKind.Contact => "DM",
            RecipientKind.Group => "Group",
            RecipientKind.Self => "Self",
            _ => "Other"
        };
        string lastDate = c.LastTimestampMs > 0
            ? DateTimeOffset.FromUnixTimeSeconds(ToUnixSeconds(c.LastTimestampMs)).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "-";
        string label = string.IsNullOrWhiteSpace(c.Detail)
            ? c.DisplayName
            : $"{c.DisplayName} ({c.Detail})";

        Console.WriteLine($" {i + 1,3} | {kind,-5} | {c.MyTextMessages,7:N0} | {lastDate,-10} | {label}");
    }
}

static List<ChatSummary>? ParseSelection(string input, List<ChatSummary> visibleChats)
{
    string[] tokens = input.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (tokens.Length == 0)
    {
        return null;
    }

    // Exclusion mode when every token starts with '-' (for example "-2,-5"):
    // include all visible chats except the excluded indices or id:<chatId> tokens.
    if (tokens.All(static t => t.StartsWith('-') && t.Length > 1))
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in tokens)
        {
            string sub = raw[1..];
            if (sub.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                excluded.Add(sub[3..]);
            }
            else if (int.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
                     num >= 1 && num <= visibleChats.Count)
            {
                excluded.Add(visibleChats[num - 1].ChatId);
            }
            else
            {
                return null;
            }
        }
        return visibleChats.Where(c => !excluded.Contains(c.ChatId)).ToList();
    }

    var selected = new List<ChatSummary>();
    var seen = new HashSet<string>(StringComparer.Ordinal);

    foreach (string token in tokens)
    {
        if (token.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
        {
            string targetId = token[3..];
            ChatSummary? byId = visibleChats.FirstOrDefault(c => string.Equals(c.ChatId, targetId, StringComparison.Ordinal));
            if (byId is not null && seen.Add(byId.ChatId))
            {
                selected.Add(byId);
            }
            continue;
        }

        if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) ||
            num < 1 || num > visibleChats.Count)
        {
            return null;
        }

        ChatSummary chat = visibleChats[num - 1];
        if (seen.Add(chat.ChatId))
        {
            selected.Add(chat);
        }
    }

    return selected;
}

static long ToUnixSeconds(long rawTs) => rawTs > 9_999_999_999L ? rawTs / 1000L : rawTs;

static string? JoinNames(string? first, string? last)
{
    first = first?.Trim();
    last = last?.Trim();
    if (string.IsNullOrEmpty(first)) return string.IsNullOrEmpty(last) ? null : last;
    if (string.IsNullOrEmpty(last)) return first;
    return $"{first} {last}";
}

static string? GetStringOrNull(JsonElement obj, string prop)
{
    if (obj.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String)
    {
        return val.GetString();
    }
    return null;
}

static bool TryGetIdString(JsonElement obj, string prop, out string id)
{
    id = string.Empty;
    if (!obj.TryGetProperty(prop, out JsonElement val))
    {
        return false;
    }

    if (val.ValueKind == JsonValueKind.String)
    {
        string? s = val.GetString();
        if (!string.IsNullOrEmpty(s))
        {
            id = s;
            return true;
        }
    }
    else if (val.ValueKind == JsonValueKind.Number)
    {
        id = val.GetRawText();
        return !string.IsNullOrEmpty(id);
    }

    return false;
}

static bool TryGetInt64(JsonElement obj, string prop, out long value)
{
    value = 0;
    if (!obj.TryGetProperty(prop, out JsonElement val))
    {
        return false;
    }

    if (val.ValueKind == JsonValueKind.Number)
    {
        return val.TryGetInt64(out value);
    }

    if (val.ValueKind == JsonValueKind.String)
    {
        return long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    return false;
}

static string SanitizeFileName(string name)
{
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

    return string.IsNullOrEmpty(cleaned) ? "chat" : cleaned;
}

enum RecipientKind
{
    Other,
    Contact,
    Group,
    Self
}

sealed record RecipientInfo(string Id, RecipientKind Kind, string DisplayName, string? Detail);

sealed class ChatStats
{
    public int TotalItems { get; set; }
    public int MyTextMessages { get; set; }
    public long FirstTimestampMs { get; set; }
    public long LastTimestampMs { get; set; }
}

sealed record ChatSummary(
    string ChatId,
    RecipientKind Kind,
    string DisplayName,
    string? Detail,
    int MyTextMessages,
    int TotalItems,
    long FirstTimestampMs,
    long LastTimestampMs);

sealed record ExportMessage(long TimestampMs, long TimestampSec, string Text);

sealed class ScanResult
{
    public long TotalLines { get; set; }
    public long SkippedLines { get; set; }
    public long TotalOutgoingTextMessages { get; set; }
    public string? SelfRecipientId { get; set; }
    public Dictionary<string, RecipientInfo> Recipients { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Chats { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ChatStats> Stats { get; } = new(StringComparer.Ordinal);

    public List<ChatSummary> BuildSummaries()
    {
        var list = new List<ChatSummary>();
        foreach ((string chatId, ChatStats stats) in Stats)
        {
            RecipientInfo? recipient = null;
            if (Chats.TryGetValue(chatId, out string? recipientId))
            {
                Recipients.TryGetValue(recipientId, out recipient);
            }

            list.Add(new ChatSummary(
                ChatId: chatId,
                Kind: recipient?.Kind ?? RecipientKind.Other,
                DisplayName: recipient?.DisplayName ?? $"Chat #{chatId}",
                Detail: recipient?.Detail,
                MyTextMessages: stats.MyTextMessages,
                TotalItems: stats.TotalItems,
                FirstTimestampMs: stats.FirstTimestampMs,
                LastTimestampMs: stats.LastTimestampMs));
        }

        return list;
    }
}
