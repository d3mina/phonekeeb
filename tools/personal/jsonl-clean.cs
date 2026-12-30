#:property TargetFramework=net11.0
#:property PublishAot=true
#:property Nullable=enable
#:property ImplicitUsings=enable

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = Encoding.UTF8;

var targetArgs = new List<string>();
string? outputDirArg = null;
bool stripInlineCode = false;
bool keepEmpty = false;
bool recursive = false;
bool dryRun = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-h" or "--help" or "help":
            PrintUsage();
            return 0;
        case "-o" or "--out-dir":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {args[i]}.");
                PrintUsage();
                return 1;
            }
            outputDirArg = args[++i];
            break;
        case "-c" or "--strip-inline-code":
            stripInlineCode = true;
            break;
        case "--keep-empty":
            keepEmpty = true;
            break;
        case "-r" or "--recursive":
            recursive = true;
            break;
        case "-n" or "--dry-run":
            dryRun = true;
            break;
        default:
            targetArgs.Add(args[i]);
            break;
    }
}

if (targetArgs.Count == 0)
{
    Console.Write("Path to .jsonl file or folder: ");
    string? line = Console.ReadLine();
    if (!string.IsNullOrWhiteSpace(line))
    {
        targetArgs.Add(line);
    }
}

List<string> files = ResolveTargetFiles(targetArgs, recursive);
if (files.Count == 0)
{
    Console.Error.WriteLine("No .jsonl files found at the specified path(s).");
    PrintUsage();
    return 1;
}

string? resolvedOutDir = string.IsNullOrWhiteSpace(outputDirArg)
    ? null
    : Path.GetFullPath(outputDirArg.Trim().Trim('"'));
if (resolvedOutDir is not null && !dryRun)
{
    Directory.CreateDirectory(resolvedOutDir);
}

var options = new CleanOptions(
    StripInlineCode: stripInlineCode,
    KeepEmpty: keepEmpty,
    DryRun: dryRun,
    OutputDir: resolvedOutDir);

Console.WriteLine(
    $"Mode: {(dryRun ? "DRY RUN (no files modified)" : (resolvedOutDir is not null ? $"OUT-DIR ({resolvedOutDir})" : "IN-PLACE"))} | " +
    $"Files: {files.Count:N0} | " +
    $"Inline `code`: {(stripInlineCode ? "strip" : "keep")} | " +
    $"Empty rows: {(keepEmpty ? "keep" : "drop")}");
Console.WriteLine();

var totals = new CleanStats();
var samples = new List<(string File, string Before, string After)>();
const int maxDryRunSamples = 10;

foreach (string filePath in files)
{
    FileStats fs = ProcessFile(filePath, options, totals, samples, maxDryRunSamples);
    string name = Path.GetFileName(filePath);
    Console.WriteLine(
        $"  {name}: {fs.TotalLines:N0} lines | {fs.ModifiedLines:N0} cleaned | {fs.DroppedEmpty:N0} empty dropped" +
        (fs.MalformedLines > 0 ? $" | {fs.MalformedLines:N0} non-JSON preserved" : ""));
}

Console.WriteLine();
Console.WriteLine("Total removals by category:");
Console.WriteLine($"  Invisible Unicode : {totals.InvisibleUnicode:N0}");
Console.WriteLine($"  Fenced code blocks: {totals.FencedCode:N0}");
if (stripInlineCode)
{
    Console.WriteLine($"  Inline code       : {totals.InlineCode:N0}");
}
Console.WriteLine($"  Markdown links    : {totals.MarkdownLinks:N0}");
Console.WriteLine($"  URLs / domains    : {totals.Urls:N0}");
Console.WriteLine($"  Emails            : {totals.Emails:N0}");
Console.WriteLine($"  Secrets / hashes  : {totals.SecretsAndHashes:N0}");
Console.WriteLine($"  File paths        : {totals.FilePaths:N0}");
Console.WriteLine($"  Banking / IPv4    : {totals.BankingAndIp:N0}");
Console.WriteLine($"  Phone numbers     : {totals.Phones:N0}");

if (dryRun && samples.Count > 0)
{
    Console.WriteLine();
    Console.WriteLine($"Sample changes (first {samples.Count}):");
    foreach ((string file, string before, string after) in samples)
    {
        Console.WriteLine($"  [{file}]");
        Console.WriteLine($"    BEFORE: {TruncateSingleLine(before, 160)}");
        Console.WriteLine($"    AFTER : {(string.IsNullOrEmpty(after) ? "<DROPPED - EMPTY>" : TruncateSingleLine(after, 160))}");
    }
}

return 0;

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  jsonl-clean <file.jsonl | folder> [...] [options]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -o, --out-dir <dir>       Write cleaned .jsonl files to <dir> instead of modifying in place");
    Console.WriteLine("  -c, --strip-inline-code   Also remove inline `code` spans (kept by default)");
    Console.WriteLine("  --keep-empty              Keep rows whose text becomes empty (dropped by default)");
    Console.WriteLine("  -r, --recursive           Include *.jsonl files in subdirectories");
    Console.WriteLine("  -n, --dry-run             Preview counts and sample diffs without modifying files");
    Console.WriteLine("  -h, --help                Show this help");
}

static List<string> ResolveTargetFiles(List<string> rawTargets, bool recursive)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var files = new List<string>();
    SearchOption searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

    foreach (string raw in rawTargets)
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
            foreach (string path in Directory.EnumerateFiles(cleaned, "*.jsonl", searchOption)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string full = Path.GetFullPath(path);
                if (seen.Add(full))
                {
                    files.Add(full);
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

static FileStats ProcessFile(
    string filePath,
    CleanOptions options,
    CleanStats totals,
    List<(string File, string Before, string After)> samples,
    int maxSamples)
{
    var stats = new FileStats();
    string fileName = Path.GetFileName(filePath);
    string? tempPath = null;

    var writerOptions = new JsonWriterOptions
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    var buffer = new ArrayBufferWriter<byte>(512);
    FileStream? outStream = null;
    Utf8JsonWriter? writer = null;

    string destPath = options.OutputDir is not null
        ? Path.Combine(options.OutputDir, fileName)
        : filePath;

    try
    {
        if (!options.DryRun)
        {
            string dir = Path.GetDirectoryName(destPath) ?? Directory.GetCurrentDirectory();
            tempPath = Path.Combine(dir, $".{fileName}.{Guid.NewGuid():N}.tmp");
            outStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            writer = new Utf8JsonWriter(buffer, writerOptions);
        }

        foreach (string line in File.ReadLines(filePath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            stats.TotalLines++;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("text", out JsonElement textProp) ||
                    textProp.ValueKind != JsonValueKind.String)
                {
                    // Preserve lines without a string "text" property unchanged.
                    if (outStream is not null)
                    {
                        byte[] rawBytes = Encoding.UTF8.GetBytes(line);
                        outStream.Write(rawBytes);
                        outStream.WriteByte((byte)'\n');
                    }
                    continue;
                }

                string originalText = textProp.GetString() ?? string.Empty;
                string cleanedText = CleanMessageText(originalText, options, totals);

                bool changed = !string.Equals(originalText, cleanedText, StringComparison.Ordinal);
                if (changed)
                {
                    stats.ModifiedLines++;
                    if (options.DryRun && samples.Count < maxSamples)
                    {
                        samples.Add((fileName, originalText, cleanedText));
                    }
                }

                if (string.IsNullOrWhiteSpace(cleanedText) && !options.KeepEmpty)
                {
                    stats.DroppedEmpty++;
                    continue;
                }

                if (outStream is not null && writer is not null)
                {
                    buffer.Clear();
                    writer.Reset(buffer);
                    writer.WriteStartObject();

                    foreach (JsonProperty prop in root.EnumerateObject())
                    {
                        if (prop.NameEquals("text"))
                        {
                            writer.WriteString("text", cleanedText);
                        }
                        else
                        {
                            prop.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                    writer.Flush();

                    outStream.Write(buffer.WrittenSpan);
                    outStream.WriteByte((byte)'\n');
                }
            }
            catch (JsonException)
            {
                stats.MalformedLines++;
                if (outStream is not null)
                {
                    byte[] rawBytes = Encoding.UTF8.GetBytes(line);
                    outStream.Write(rawBytes);
                    outStream.WriteByte((byte)'\n');
                }
            }
        }

        writer?.Dispose();
        writer = null;
        outStream?.Dispose();
        outStream = null;

        if (tempPath is not null)
        {
            File.Move(tempPath, destPath, overwrite: true);
            tempPath = null;
        }
    }
    finally
    {
        writer?.Dispose();
        outStream?.Dispose();
        if (tempPath is not null && File.Exists(tempPath))
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Ignore cleanup failure on temp file.
            }
        }
    }

    return stats;
}

static string CleanMessageText(string input, CleanOptions options, CleanStats stats)
{
    if (string.IsNullOrEmpty(input))
    {
        return string.Empty;
    }

    // 1. Invisible Unicode first (preserves ZWJ & VS16 inside emoji sequences)
    string text = StripInvisibleUnicode(input, out int invisibleRemoved);
    stats.InvisibleUnicode += invisibleRemoved;

    // 2. Fenced code blocks ```...```
    text = Patterns.FencedCodeBlock().Replace(text, _ =>
    {
        stats.FencedCode++;
        return " ";
    });

    // 3. Optional inline `code`
    if (options.StripInlineCode)
    {
        text = Patterns.InlineCode().Replace(text, _ =>
        {
            stats.InlineCode++;
            return " ";
        });
    }

    // 4. Markdown links [label](url) -> keep label
    text = Patterns.MarkdownLink().Replace(text, m =>
    {
        stats.MarkdownLinks++;
        return m.Groups[1].Value;
    });

    // 5. Explicit URLs: https://, http://, ftp://, mailto:, www.
    text = Patterns.SchemeUrl().Replace(text, m =>
    {
        stats.Urls++;
        return ExtractTrailingPunctuation(m.Value);
    });

    text = Patterns.WwwUrl().Replace(text, m =>
    {
        stats.Urls++;
        return ExtractTrailingPunctuation(m.Value);
    });

    // 6. Emails (before bare domains so local-part@ is not left behind)
    text = Patterns.Email().Replace(text, _ =>
    {
        stats.Emails++;
        return " ";
    });

    // 7. Banking & network PII (before LongHexHash so hex-letter IBANs like DE89... match as IBAN)
    text = Patterns.Iban().Replace(text, m =>
    {
        if (LooksLikeIban(m.Value))
        {
            stats.BankingAndIp++;
            return " ";
        }
        return m.Value;
    });

    text = Patterns.CzechBankAccount().Replace(text, _ =>
    {
        stats.BankingAndIp++;
        return " ";
    });

    text = Patterns.Ipv4().Replace(text, _ =>
    {
        stats.BankingAndIp++;
        return " ";
    });

    // 8. Secrets & high-entropy strings: JWTs, known API keys, UUIDs, long hex hashes, high-entropy tokens
    text = Patterns.Jwt().Replace(text, _ =>
    {
        stats.SecretsAndHashes++;
        return " ";
    });

    text = Patterns.ApiKey().Replace(text, _ =>
    {
        stats.SecretsAndHashes++;
        return " ";
    });

    text = Patterns.Uuid().Replace(text, _ =>
    {
        stats.SecretsAndHashes++;
        return " ";
    });

    text = Patterns.LongHexHash().Replace(text, _ =>
    {
        stats.SecretsAndHashes++;
        return " ";
    });

    text = Patterns.HighEntropyCandidate().Replace(text, m =>
    {
        if (IsHighEntropySecret(m.Value))
        {
            stats.SecretsAndHashes++;
            return " ";
        }
        return m.Value;
    });

    // 9. File paths: quoted/unquoted Windows drive, UNC, and multi-segment Unix paths (keeps filenames like main.js)
    text = Patterns.QuotedWindowsOrUncPath().Replace(text, _ =>
    {
        stats.FilePaths++;
        return " ";
    });

    text = Patterns.WindowsPath().Replace(text, m =>
    {
        stats.FilePaths++;
        return ExtractTrailingPunctuation(m.Value);
    });

    text = Patterns.UncPath().Replace(text, m =>
    {
        stats.FilePaths++;
        return ExtractTrailingPunctuation(m.Value);
    });

    text = Patterns.AnchoredUnixPath().Replace(text, m =>
    {
        stats.FilePaths++;
        return ExtractTrailingPunctuation(m.Value);
    });

    text = Patterns.RelativeMultiSegmentUnixPath().Replace(text, m =>
    {
        if (LooksLikeRelativeFilePath(m.Value))
        {
            stats.FilePaths++;
            return ExtractTrailingPunctuation(m.Value);
        }
        return m.Value;
    });

    // 10. Common-TLD bare domains (excludes code extensions like .js, .cs, .py, .sh, .md, .json)
    text = Patterns.BareDomain().Replace(text, m =>
    {
        stats.Urls++;
        return ExtractTrailingPunctuation(m.Value);
    });

    text = Patterns.ShortTldDomainWithPath().Replace(text, m =>
    {
        stats.Urls++;
        return ExtractTrailingPunctuation(m.Value);
    });

    // 11. Phone numbers: international (+420 ...) and 9-digit grouped (777 123 456)
    text = Patterns.InternationalPhone().Replace(text, m =>
    {
        if (LooksLikeInternationalPhone(m.Value))
        {
            stats.Phones++;
            return " ";
        }
        return m.Value;
    });

    text = Patterns.Grouped9DigitPhone().Replace(text, _ =>
    {
        stats.Phones++;
        return " ";
    });

    // 12. Normalize leftover whitespace while preserving paragraph newlines
    text = Patterns.HorizontalSpaces().Replace(text, " ");
    text = Patterns.SpacesAroundNewline().Replace(text, "\n");
    text = Patterns.ExcessNewlines().Replace(text, "\n\n");
    return text.Trim();
}

static string StripInvisibleUnicode(string input, out int removedCount)
{
    removedCount = 0;

    // Fast path: check if any target invisible code point exists at all.
    bool hasCandidate = false;
    foreach (Rune r in input.EnumerateRunes())
    {
        if (IsAlwaysInvisible(r.Value) || r.Value == 0x200D)
        {
            hasCandidate = true;
            break;
        }
    }

    if (!hasCandidate)
    {
        return input;
    }

    var runes = new List<Rune>(input.Length);
    foreach (Rune r in input.EnumerateRunes())
    {
        runes.Add(r);
    }

    var sb = new StringBuilder(input.Length);
    Span<char> utf16 = stackalloc char[2];
    for (int i = 0; i < runes.Count; i++)
    {
        int cp = runes[i].Value;
        if (IsAlwaysInvisible(cp))
        {
            removedCount++;
            continue;
        }

        // Preserve ZWJ (U+200D) when joining emoji sequences (e.g. 👨‍👩‍👧‍👦, 🧑‍💻, 🏳️‍🌈).
        if (cp == 0x200D)
        {
            bool prevEmoji = i > 0 && IsEmojiCodePoint(runes[i - 1].Value);
            bool nextEmoji = i + 1 < runes.Count && IsEmojiCodePoint(runes[i + 1].Value);
            if (!prevEmoji && !nextEmoji)
            {
                removedCount++;
                continue;
            }
        }

        int written = runes[i].EncodeToUtf16(utf16);
        sb.Append(utf16[..written]);
    }

    return sb.ToString();
}

static bool IsAlwaysInvisible(int cp) => cp switch
{
    0x00AD => true, // Soft Hyphen
    0x034F => true, // Combining Grapheme Joiner
    0x180E => true, // Mongolian Vowel Separator
    0x200B => true, // Zero Width Space
    0x200C => true, // Zero Width Non-Joiner
    0x200E => true, // Left-to-Right Mark
    0x200F => true, // Right-to-Left Mark
    >= 0x202A and <= 0x202E => true, // BiDi embeddings/overrides
    0x2060 => true, // Word Joiner
    >= 0x2066 and <= 0x2069 => true, // BiDi isolates
    0xFEFF => true, // BOM / ZWNBSP
    _ => false
};

static bool IsEmojiCodePoint(int cp) =>
    cp == 0xFE0F ||
    cp == 0x20E3 ||
    cp == 0x200D ||
    (cp >= 0x1F000 && cp <= 0x1FAFF) ||
    (cp >= 0x2600 && cp <= 0x27BF) ||
    (cp >= 0x2300 && cp <= 0x23FF) ||
    cp is 0x2B50 or 0x2B55 or 0x203C or 0x2049;

static string ExtractTrailingPunctuation(string token)
{
    int end = token.Length;
    int openParens = 0;
    int closeParens = 0;

    foreach (char ch in token)
    {
        if (ch == '(') openParens++;
        else if (ch == ')') closeParens++;
    }

    while (end > 0)
    {
        char last = token[end - 1];
        if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '»' or '”' or '’' or '>' or ']')
        {
            end--;
        }
        else if (last == ')' && closeParens > openParens)
        {
            closeParens--;
            end--;
        }
        else
        {
            break;
        }
    }

    return end < token.Length ? token[end..] : " ";
}

static bool IsHighEntropySecret(string token)
{
    bool hasUpper = false;
    bool hasLower = false;
    bool hasDigit = false;

    Span<int> counts = stackalloc int[128];
    int total = 0;

    foreach (char ch in token)
    {
        if (ch >= 128)
        {
            return false;
        }

        if (ch is >= 'A' and <= 'Z') hasUpper = true;
        else if (ch is >= 'a' and <= 'z') hasLower = true;
        else if (ch is >= '0' and <= '9') hasDigit = true;

        counts[ch]++;
        total++;
    }

    if (!hasUpper || !hasLower || !hasDigit || total < 24)
    {
        return false;
    }

    double entropy = 0.0;
    for (int i = 0; i < 128; i++)
    {
        if (counts[i] == 0) continue;
        double p = (double)counts[i] / total;
        entropy -= p * Math.Log2(p);
    }

    return entropy >= 3.8;
}

static bool LooksLikeRelativeFilePath(string token)
{
    bool hasLetter = false;
    foreach (char ch in token)
    {
        if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
        {
            hasLetter = true;
            break;
        }
    }

    // Avoid numeric dates like 12/05/2026
    if (!hasLetter)
    {
        return false;
    }

    string[] parts = token.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length < 3)
    {
        return false;
    }

    // Avoid tiny abbreviations like a/b/c unless a filename dot is present
    bool hasLongSegmentOrDot = parts.Any(p => p.Length >= 3 || p.Contains('.'));
    return hasLongSegmentOrDot;
}

static bool LooksLikeIban(string raw)
{
    int total = 0;
    int digits = 0;

    foreach (char ch in raw)
    {
        if (ch is ' ' or '\t' or '-') continue;
        total++;
        if (ch is >= '0' and <= '9') digits++;
    }

    return total is >= 15 and <= 34 && digits >= 10;
}

static bool LooksLikeInternationalPhone(string raw)
{
    int digits = 0;
    foreach (char ch in raw)
    {
        if (ch is >= '0' and <= '9') digits++;
    }

    if (raw.StartsWith("00", StringComparison.Ordinal))
    {
        digits -= 2;
    }

    return digits is >= 9 and <= 15;
}

static string TruncateSingleLine(string text, int maxLen)
{
    string single = text.Replace("\r", "").Replace("\n", " ↵ ");
    return single.Length <= maxLen ? single : single[..(maxLen - 1)] + "…";
}

sealed record CleanOptions(bool StripInlineCode, bool KeepEmpty, bool DryRun, string? OutputDir = null);

sealed class FileStats
{
    public long TotalLines { get; set; }
    public long ModifiedLines { get; set; }
    public long DroppedEmpty { get; set; }
    public long MalformedLines { get; set; }
}

sealed class CleanStats
{
    public long InvisibleUnicode { get; set; }
    public long FencedCode { get; set; }
    public long InlineCode { get; set; }
    public long MarkdownLinks { get; set; }
    public long Urls { get; set; }
    public long Emails { get; set; }
    public long SecretsAndHashes { get; set; }
    public long FilePaths { get; set; }
    public long BankingAndIp { get; set; }
    public long Phones { get; set; }
}

static partial class Patterns
{
    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.CultureInvariant)]
    public static partial Regex FencedCodeBlock();

    [GeneratedRegex(@"(?<!`)`[^`\r\n]+`(?!`)", RegexOptions.CultureInvariant)]
    public static partial Regex InlineCode();

    [GeneratedRegex(@"\[([^\]\r\n]+)\]\(\s*(?:(?:https?|ftp)://|mailto:|www\.)(?:[^\s()]+|\([^\s()]*\))+(?:\s+""[^""\r\n]*"")?\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex MarkdownLink();

    [GeneratedRegex(@"\b(?:(?:https?|ftp)://|mailto:)[^\s<>""{}|\\^\[\]`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex SchemeUrl();

    [GeneratedRegex(@"(?<![\w@./\\-])www\.[^\s<>""{}|\\^\[\]`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex WwwUrl();

    [GeneratedRegex(@"(?<![\w.%+-])[a-zA-Z0-9._%+-]+@[a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)*\.[a-zA-Z]{2,}(?![\w.-])", RegexOptions.CultureInvariant)]
    public static partial Regex Email();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{8,}\b", RegexOptions.CultureInvariant)]
    public static partial Regex Jwt();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])(?:sk-(?:proj-|ant-|live-|test-|svcacct-)?[A-Za-z0-9_-]{16,}|(?:pk|rk)_(?:live|test)_[A-Za-z0-9]{16,}|(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{25,}|(?:AKIA|ASIA|ABIA|ACCA)[0-9A-Z]{16}|xox[baprs]-[0-9A-Za-z-]{10,}|glpat-[A-Za-z0-9_-]{20,}|hf_[A-Za-z0-9]{20,}|npm_[A-Za-z0-9]{20,}|pypi-[A-Za-z0-9_-]{20,}|SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}|(?:AC|SK)[0-9a-fA-F]{32})(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    public static partial Regex ApiKey();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant)]
    public static partial Regex Uuid();

    [GeneratedRegex(@"\b(?:0x)?[0-9a-fA-F]{16,}\b", RegexOptions.CultureInvariant)]
    public static partial Regex LongHexHash();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/=_-])[A-Za-z0-9+/=_-]{24,}(?![A-Za-z0-9+/=_-])", RegexOptions.CultureInvariant)]
    public static partial Regex HighEntropyCandidate();

    [GeneratedRegex(@"""(?:[A-Za-z]:(?:\\|/)|\\\\[A-Za-z0-9._-]+\\)[^""\r\n]+""", RegexOptions.CultureInvariant)]
    public static partial Regex QuotedWindowsOrUncPath();

    [GeneratedRegex(@"(?<![\w/\\])[A-Za-z]:(?:\\|/)[^\s<>""'|]+", RegexOptions.CultureInvariant)]
    public static partial Regex WindowsPath();

    [GeneratedRegex(@"(?<!\S)\\\\[A-Za-z0-9._-]+\\[^\s<>""'|]+", RegexOptions.CultureInvariant)]
    public static partial Regex UncPath();

    [GeneratedRegex(@"(?<![\w/\\])(?:/|~/|\.\.?/)[A-Za-z0-9._@~+-]+(?:/[A-Za-z0-9._@~+-]+)+/?", RegexOptions.CultureInvariant)]
    public static partial Regex AnchoredUnixPath();

    [GeneratedRegex(@"(?<![\w/\\])[A-Za-z0-9._-]+(?:/[A-Za-z0-9._-]+){2,}/?", RegexOptions.CultureInvariant)]
    public static partial Regex RelativeMultiSegmentUnixPath();

    // Lowercase TLD required to avoid missed-space sentences like "Ok.Cz" or "Ahoj.De"
    [GeneratedRegex(@"(?<![\w@./\\-])(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+(?:com|org|net|edu|gov|mil|cz|sk|eu|de|uk|pl|fr|nl|ch|es|fi|dk|hu|ro|ua|ca|au|nz|jp|io|ai|app|dev|tv|gg|info|biz|xyz|online|site|store|tech|cloud|pro|news|blog|page|link|ly|gl)(?:/[^\s<>""{}|\\^\[\]`]*)?(?![\w.-])", RegexOptions.CultureInvariant)]
    public static partial Regex BareDomain();

    // Short TLDs that overlap with common Czech/English words (to, co, se, no, me, it, us, be) only match with a /path (e.g. youtu.be/abc, t.co/xyz)
    [GeneratedRegex(@"(?<![\w@./\\-])(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+(?:co|me|it|es|se|no|us|be|to)/[^\s<>""{}|\\^\[\]`]+", RegexOptions.CultureInvariant)]
    public static partial Regex ShortTldDomainWithPath();

    [GeneratedRegex(@"\b[A-Za-z]{2}\d{2}(?:[ \t-]?[A-Za-z0-9]{4}){2,7}(?:[ \t-]?[A-Za-z0-9]{1,4})?\b", RegexOptions.CultureInvariant)]
    public static partial Regex Iban();

    [GeneratedRegex(@"(?<!\d)(?:\d{1,6}-\d{2,10}|\d{6,10})/\d{4}(?!\d)", RegexOptions.CultureInvariant)]
    public static partial Regex CzechBankAccount();

    [GeneratedRegex(@"(?<![\d.])(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}(?::\d{1,5})?(?![\d.])", RegexOptions.CultureInvariant)]
    public static partial Regex Ipv4();

    [GeneratedRegex(@"(?<!\w)(?:\+|00)[1-9]\d{0,2}(?:[ \t.-]?\(?\d{1,4}\)?){2,6}(?!\d)", RegexOptions.CultureInvariant)]
    public static partial Regex InternationalPhone();

    [GeneratedRegex(@"(?<!\d)\d{3}[ \t.-]\d{3}[ \t.-]\d{3}(?!\d)", RegexOptions.CultureInvariant)]
    public static partial Regex Grouped9DigitPhone();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    public static partial Regex HorizontalSpaces();

    [GeneratedRegex(@"[ \t]*\r?\n[ \t]*", RegexOptions.CultureInvariant)]
    public static partial Regex SpacesAroundNewline();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    public static partial Regex ExcessNewlines();
}
