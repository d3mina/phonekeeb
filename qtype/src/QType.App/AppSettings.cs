using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using QType.WinCore;

namespace QType.App;

public enum OverlayMode
{
    CaretPill = 0,
    BottomDock = 1,
    QuietWhisper = 2,
    PopupList = 3,
}

public sealed class AppSettings
{
    public OverlayMode Mode { get; set; } = OverlayMode.CaretPill;
    public ThemePreference Theme { get; set; } = ThemePreference.Auto;
    public GlassLevel Glass { get; set; } = GlassLevel.Frosted86;
    public bool SmartAutoSpaceSnap { get; set; } = true;
    public bool AutoFixOnSpace { get; set; } = false;
    public bool DockTopEdge { get; set; } = false;
    public bool DockGhostIdle { get; set; } = true;
    public bool WhisperCompletions { get; set; } = true;

    // 4 Typo & Spellcheck desktop prototypes
    public bool ProtoLookbackWhisper { get; set; } = true;
    public bool ProtoTwoTierAutoFix { get; set; } = false;
    public bool ProtoDraftReview { get; set; } = true;
    public bool ProtoDraftIdleScan { get; set; } = false;
    public bool ProtoChatSendGuard { get; set; } = true;
    public bool ProtoSendGuardEverywhere { get; set; } = false;
    public bool ProtoCaretPulse { get; set; } = true;
    public bool ProtoAudioTick { get; set; } = false;

    // Null before first initialization so upgrading an older settings.json still seeds defaults once;
    // an empty list [] stays empty if the user explicitly removes all excluded apps.
    public List<string>? ExcludedProcesses { get; set; }

    // Null before first initialization so older settings.json files inherit the default quick emojis.
    public List<string>? QuickEmojis { get; set; }

    // Central configurable keyboard shortcuts and snooze timing persisted in settings.json.
    public ShortcutConfig? Shortcuts { get; set; }

    public static IReadOnlyList<string> DefaultQuickEmojis { get; } =
    [
        "😁",
        "🤣",
        "🥹",
        "❤️",
        "😭",
        "😋",
        "🫠",
        "😅",
    ];

    public static IReadOnlyList<string> DefaultExcludedProcesses { get; } =
    [
        "WindowsTerminal",
        "powershell",
        "pwsh",
        "cmd",
        "mintty",
        "alacritty",
        "wezterm-gui",
        "putty",
        "Code",
        "cursor",
        "windsurf",
        "devenv",
        "rider64",
        "idea64",
        "pycharm64",
        "webstorm64",
        "clion64",
        "goland64",
        "sublime_text",
        "nvim-qt",
    ];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string SettingsPath
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = !string.IsNullOrEmpty(appData)
                ? Path.Combine(appData, "qtype")
                : AppContext.BaseDirectory;
            return Path.Combine(dir, "settings.json");
        }
    }

    private static string LegacySettingsPath
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return !string.IsNullOrEmpty(appData)
                ? Path.Combine(appData, "PhonekeebDesktop", "settings.json")
                : "";
        }
    }

    public static string NormalizeProcessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed.Trim();
    }

    public void EnsureInitialized()
    {
        if (ExcludedProcesses is null)
        {
            ExcludedProcesses = [.. DefaultExcludedProcesses];
        }
        else
        {
            var cleaned = new List<string>(ExcludedProcesses.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string item in ExcludedProcesses)
            {
                string norm = NormalizeProcessName(item);
                if (norm.Length > 0 && seen.Add(norm))
                    cleaned.Add(norm);
            }
            ExcludedProcesses = cleaned;
        }

        if (QuickEmojis is null)
        {
            QuickEmojis = [.. DefaultQuickEmojis];
        }
        else
        {
            var cleaned = new List<string>(9);
            foreach (string item in QuickEmojis)
            {
                string trimmed = item.Trim();
                if (trimmed.Length > 0 && cleaned.Count < 9)
                    cleaned.Add(trimmed);
            }
            QuickEmojis = cleaned.Count > 0 ? cleaned : [.. DefaultQuickEmojis];
        }

        Shortcuts ??= new ShortcutConfig();
        Shortcuts.Normalize();
    }

    public static List<string> ParseQuickEmojis(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [.. DefaultQuickEmojis];
        var list = new List<string>(9);
        foreach (string token in raw.Split([' ', '\t', ',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = token.Trim();
            if (trimmed.Length > 0 && list.Count < 9)
                list.Add(trimmed);
        }
        return list.Count > 0 ? list : [.. DefaultQuickEmojis];
    }

    public static AppSettings Load()
    {
        AppSettings settings;
        try
        {
            string path = SettingsPath;
            string readPath = File.Exists(path) ? path : LegacySettingsPath;
            if (!string.IsNullOrEmpty(readPath) && File.Exists(readPath))
            {
                string json = File.ReadAllText(readPath);
                if (json.Contains("\"VerticalLens\"", StringComparison.Ordinal))
                    json = json.Replace("\"VerticalLens\"", "\"PopupList\"", StringComparison.Ordinal);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();
                if (!File.Exists(path))
                {
                    settings.EnsureInitialized();
                    settings.Save();
                }
            }
            else
            {
                settings = new AppSettings();
            }
        }
        catch
        {
            settings = new AppSettings();
        }

        settings.EnsureInitialized();
        return settings;
    }

    public void Save()
    {
        try
        {
            EnsureInitialized();
            string path = SettingsPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch
        {
            // Ignore transient disk write errors.
        }
    }
}
