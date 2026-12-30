namespace QType.WinCore;

// Central, JSON-persisted keyboard shortcut and snooze configuration.
// Compiles human-readable chord strings ("Alt+Q", "Alt+Space", "Ctrl+Shift+O")
// down to allocation-free integer masks for O(1) matching inside WH_KEYBOARD_LL.
public sealed class ShortcutConfig
{
    public string ResetContext { get; set; } = "Alt+Q";
    public string SummonOverlay { get; set; } = "Alt+Space";
    public string ToggleGlobalPause { get; set; } = "Ctrl+Shift+Space";
    public string CycleDisplayMode { get; set; } = "Ctrl+Shift+M";
    public string OpenSettings { get; set; } = "Ctrl+Shift+O";
    public string ScanDraft { get; set; } = "Ctrl+Shift+K";
    public string QuickEmojis { get; set; } = "Alt+M";
    public string LookbackFix { get; set; } = "Alt+Backspace";
    public string LearnWord { get; set; } = "Alt+L";

    public bool DoubleEscSnoozeEnabled { get; set; } = true;
    public int DoubleEscWindowMs { get; set; } = 380;
    public int SnoozeDurationMinutes { get; set; } = 30;

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(ResetContext)) ResetContext = "Alt+Q";
        if (string.IsNullOrWhiteSpace(SummonOverlay)) SummonOverlay = "Alt+Space";
        if (string.IsNullOrWhiteSpace(ToggleGlobalPause)) ToggleGlobalPause = "Ctrl+Shift+Space";
        if (string.IsNullOrWhiteSpace(CycleDisplayMode)) CycleDisplayMode = "Ctrl+Shift+M";
        if (string.IsNullOrWhiteSpace(OpenSettings)) OpenSettings = "Ctrl+Shift+O";
        if (string.IsNullOrWhiteSpace(ScanDraft)) ScanDraft = "Ctrl+Shift+K";
        if (string.IsNullOrWhiteSpace(QuickEmojis)) QuickEmojis = "Alt+M";
        if (string.IsNullOrWhiteSpace(LookbackFix)) LookbackFix = "Alt+Backspace";
        if (string.IsNullOrWhiteSpace(LearnWord)) LearnWord = "Alt+L";

        DoubleEscWindowMs = Math.Clamp(DoubleEscWindowMs, 180, 900);
        SnoozeDurationMinutes = Math.Clamp(SnoozeDurationMinutes, 1, 480);
    }

    public CompiledShortcuts Compile()
    {
        Normalize();
        return new CompiledShortcuts(
            ResetContext: CompiledChord.Parse(ResetContext),
            SummonOverlay: CompiledChord.Parse(SummonOverlay),
            ToggleGlobalPause: CompiledChord.Parse(ToggleGlobalPause),
            CycleDisplayMode: CompiledChord.Parse(CycleDisplayMode),
            OpenSettings: CompiledChord.Parse(OpenSettings),
            ScanDraft: CompiledChord.Parse(ScanDraft),
            QuickEmojis: CompiledChord.Parse(QuickEmojis),
            LookbackFix: CompiledChord.Parse(LookbackFix),
            LearnWord: CompiledChord.Parse(LearnWord),
            DoubleEscSnoozeEnabled: DoubleEscSnoozeEnabled,
            DoubleEscWindowMs: DoubleEscWindowMs,
            SnoozeDurationMinutes: SnoozeDurationMinutes);
    }
}

public readonly record struct CompiledChord(uint Vk, bool Ctrl, bool Alt, bool Shift, bool Valid)
{
    // Strict modifier equality ensures Alt-only chords (like Alt+Q) NEVER fire on
    // Czech AltGr combinations (which Windows delivers as Ctrl+Alt+Q for '\').
    public bool Matches(uint vk, bool ctrl, bool alt, bool shift, bool win) =>
        Valid && !win && vk == Vk && ctrl == Ctrl && alt == Alt && shift == Shift;

    public static CompiledChord Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return default;

        bool ctrl = false;
        bool alt = false;
        bool shift = false;
        uint vk = 0;

        string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
            }
            else
            {
                vk = ParseKeyName(part);
            }
        }

        return vk != 0 ? new CompiledChord(vk, ctrl, alt, shift, Valid: true) : default;
    }

    private static uint ParseKeyName(string token)
    {
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
                return c;
            if (c == '`')
                return 0xC0; // VK_OEM_3
        }

        return token.ToUpperInvariant() switch
        {
            "SPACE" or "SPACEBAR" => Win32Interop.VK_SPACE,
            "BACKSPACE" or "BKSP" or "BACK" => Win32Interop.VK_BACK,
            "TAB" => Win32Interop.VK_TAB,
            "ENTER" or "RETURN" => Win32Interop.VK_RETURN,
            "ESC" or "ESCAPE" => Win32Interop.VK_ESCAPE,
            "DEL" or "DELETE" => Win32Interop.VK_DELETE,
            "UP" => Win32Interop.VK_UP,
            "DOWN" => Win32Interop.VK_DOWN,
            "LEFT" => Win32Interop.VK_LEFT,
            "RIGHT" => Win32Interop.VK_RIGHT,
            "HOME" => Win32Interop.VK_HOME,
            "END" => Win32Interop.VK_END,
            "TILDE" or "GRAVE" or "OEM3" => 0xC0,
            _ => 0,
        };
    }
}

public sealed record CompiledShortcuts(
    CompiledChord ResetContext,
    CompiledChord SummonOverlay,
    CompiledChord ToggleGlobalPause,
    CompiledChord CycleDisplayMode,
    CompiledChord OpenSettings,
    CompiledChord ScanDraft,
    CompiledChord QuickEmojis,
    CompiledChord LookbackFix,
    CompiledChord LearnWord,
    bool DoubleEscSnoozeEnabled,
    int DoubleEscWindowMs,
    int SnoozeDurationMinutes);
