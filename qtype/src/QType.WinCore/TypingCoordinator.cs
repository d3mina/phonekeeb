using System.Runtime.InteropServices;
using System.Windows.Threading;
using QType.Engine;

namespace QType.WinCore;

public sealed class TypingCoordinator : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly EngineRuntime _engine;
    private readonly TextSession _session = new();
    private readonly CaretAndContextTracker _caretTracker = new();

    private readonly Win32Interop.LowLevelHookProc _kbdProc;
    private readonly Win32Interop.LowLevelHookProc _mouseProc;
    private IntPtr _kbdHook;
    private IntPtr _mouseHook;

    private readonly Func<int, int, bool>? _isPointInsideOverlay;

    private static readonly HashSet<string> ShellAndSelfProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "qtype",
        "PhonekeebDesktop",
        "explorer",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "ShellHost",
    };

    private readonly HashSet<string> _excludedProcesses = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _excludeLock = new();
    private readonly HashSet<uint> _swallowedVks = [];
    private readonly object _swallowLock = new();

    // Fast volatile flags read inside WH_KEYBOARD_LL without locking or COM calls.
    private volatile int _predictionLimit;
    private volatile bool _supportVerticalNav;
    private volatile bool _invertVerticalNav;
    private volatile bool _paused;
    private volatile bool _autoFixOnSpace;
    private volatile bool _smartAutoSpaceSnap;
    private volatile bool _autoSpacePending;
    private volatile bool _overlayVisible;
    private volatile bool _isPassword;
    private volatile bool _isExcludedApp;
    private volatile int _currentSuggestionCount;
    private volatile bool _hasActionableTop;
    private volatile bool _spaceAutoFixPending;
    private volatile bool _undoAutoFixPending;
    private volatile bool _emojiMode;
    private volatile bool _physicalLeftAltDown;
    private volatile bool _emojiInsertedWhileAltHeld;

    public bool IsEmojiMode => _emojiMode;

    private List<string> _quickEmojis = ["😁", "🤣", "🥹", "❤️", "😭", "😋", "🫠", "😅"];
    private SuggestionSnapshot _currentSnapshot;
    private ScoredSuggestion _pendingSpaceFix;
    private IntPtr _lastForegroundHwnd;
    private string _currentForegroundProcess = "";
    private string _lastTargetProcess = "";
    private int _selectedIndex;
    private long _predictGeneration;
    private bool _disposed;

    public bool IsPaused => _paused;
    public bool IsCurrentAppExcluded => _isExcludedApp;
    public string CurrentForegroundProcess => _currentForegroundProcess;
    public string LastTargetProcess => _lastTargetProcess;
    public bool AutoFixOnSpace => _autoFixOnSpace;
    public bool SmartAutoSpaceSnap => _smartAutoSpaceSnap;
    public int SelectedIndex => _selectedIndex;
    public SuggestionSnapshot CurrentSnapshot => _currentSnapshot;
    public CaretProbeResult? LatestCaret => _caretTracker.Latest;
    public string EngineStatus => _engine.Status;

    public event Action<SuggestionSnapshot>? SnapshotUpdated;
    public event Action<CaretProbeResult>? CaretUpdated;
    public event Action<string, int, bool>? SuggestionAccepted; // (word, index, wasAutoFix)
    public event Action<string>? AutoFixReverted;
    public event Action? DismissRequested;
    public event Action<int>? SelectionChanged;
    public event Action<bool>? PauseChanged;
    public event Action? CycleModeRequested;
    public event Action? OpenSettingsRequested;
    public event Action<string, bool>? TargetAppStatusChanged; // (lastTargetProcess, isCurrentlyExcluded)
    public event Action<string>? EngineStatusChanged;

    public TypingCoordinator(
        Dispatcher dispatcher,
        int predictionLimit = 5,
        bool supportVerticalNav = false,
        bool defaultAutoFixOnSpace = false,
        bool defaultSmartAutoSpaceSnap = true,
        Func<int, int, bool>? isPointInsideOverlay = null)
    {
        _dispatcher = dispatcher;
        _predictionLimit = predictionLimit;
        _supportVerticalNav = supportVerticalNav;
        _autoFixOnSpace = defaultAutoFixOnSpace;
        _smartAutoSpaceSnap = defaultSmartAutoSpaceSnap;
        _isPointInsideOverlay = isPointInsideOverlay;

        _engine = new EngineRuntime(DiskDataProvider.ReadAsset, loadFullSynchronously: false);
        _currentSnapshot = SuggestionSnapshot.Empty(_engine.Status);

        _engine.StatusChanged += status =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                EngineStatusChanged?.Invoke(status);
                SchedulePrediction();
            });
        };

        _caretTracker.ProbeUpdated += probe =>
        {
            _dispatcher.BeginInvoke(() => OnCaretProbeUpdated(probe));
        };

        _kbdProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public void Start()
    {
        _engine.StartBackgroundFullLoad();

        IntPtr hMod = Win32Interop.GetModuleHandle(null);
        _kbdHook = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        _mouseHook = Win32Interop.SetWindowsHookEx(Win32Interop.WH_MOUSE_LL, _mouseProc, hMod, 0);
        _caretTracker.RequestProbe(includeContextSync: true);
    }

    public void ConfigureMode(int predictionLimit, bool supportVerticalNav)
    {
        _predictionLimit = Math.Clamp(predictionLimit, 1, 12);
        _supportVerticalNav = supportVerticalNav;
        _invertVerticalNav = false;
        _selectedIndex = 0;
        SchedulePrediction();
    }

    public void SetVerticalNavInverted(bool inverted) => _invertVerticalNav = inverted;

    public void SetOverlayVisible(bool visible)
    {
        _overlayVisible = visible;
        if (!visible)
        {
            _emojiMode = false;
            _emojiInsertedWhileAltHeld = false;
        }
    }

    public void SetQuickEmojis(IEnumerable<string> emojis)
    {
        var list = new List<string>();
        foreach (string raw in emojis)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length > 0 && list.Count < 9)
                list.Add(trimmed);
        }
        if (list.Count == 0)
            list.AddRange(["😁", "🤣", "🥹", "❤️", "😭", "😋", "🫠", "😅"]);
        _quickEmojis = list;

        if (_emojiMode)
            ShowEmojiBar();
    }

    public void ToggleEmojiMode()
    {
        if (_paused || _isPassword || _isExcludedApp) return;

        Win32Interop.MaskAltMenuActivation();

        if (_emojiMode)
        {
            _emojiMode = false;
            _selectedIndex = 0;
            ClearVolatileFlags();
            DismissRequested?.Invoke();
            SchedulePrediction();
            return;
        }

        ShowEmojiBar();
    }

    private void ShowEmojiBar()
    {
        _emojiMode = true;
        _emojiInsertedWhileAltHeld = false;
        _selectedIndex = 0;
        _spaceAutoFixPending = false;
        _undoAutoFixPending = false;
        _currentSnapshot = SuggestionSnapshot.ForEmojis(_quickEmojis, _engine.Status);
        _currentSuggestionCount = _currentSnapshot.Items.Count;
        _hasActionableTop = _currentSnapshot.Items.Count > 0;
        _overlayVisible = _hasActionableTop;
        SnapshotUpdated?.Invoke(_currentSnapshot);
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (paused)
        {
            _session.Clear();
            ClearVolatileFlags();
            DismissRequested?.Invoke();
        }
        PauseChanged?.Invoke(paused);
    }

    public void TogglePaused() => SetPaused(!_paused);

    public void SetAutoFixOnSpace(bool enabled)
    {
        _autoFixOnSpace = enabled;
        UpdateVolatileFlags();
    }

    public void SetSmartAutoSpaceSnap(bool enabled)
    {
        _smartAutoSpaceSnap = enabled;
        if (!enabled) _autoSpacePending = false;
    }

    public void SetExcludedProcesses(IEnumerable<string> processes)
    {
        lock (_excludeLock)
        {
            _excludedProcesses.Clear();
            foreach (string raw in processes)
            {
                string norm = NormalizeProc(raw);
                if (norm.Length > 0 &&
                    !norm.Equals("qtype", StringComparison.OrdinalIgnoreCase) &&
                    !norm.Equals("PhonekeebDesktop", StringComparison.OrdinalIgnoreCase))
                {
                    _excludedProcesses.Add(norm);
                }
            }
        }
        RefreshForegroundExclusion(_currentForegroundProcess);
    }

    public bool IsProcessExcluded(string? processName)
    {
        string norm = NormalizeProc(processName);
        if (norm.Length == 0) return false;
        lock (_excludeLock)
        {
            return _excludedProcesses.Contains(norm);
        }
    }

    private static string NormalizeProc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.Trim();
    }

    private void RefreshForegroundExclusion(string procName)
    {
        string norm = NormalizeProc(procName);
        _currentForegroundProcess = norm;

        if (norm.Length > 0 && !ShellAndSelfProcesses.Contains(norm))
            _lastTargetProcess = norm;

        bool excluded = IsProcessExcluded(norm);
        bool wasExcluded = _isExcludedApp;
        _isExcludedApp = excluded;

        if (excluded && !wasExcluded)
        {
            _session.Clear();
            ClearVolatileFlags();
            DismissRequested?.Invoke();
        }

        TargetAppStatusChanged?.Invoke(_lastTargetProcess, IsProcessExcluded(_lastTargetProcess));
    }

    public void ReloadPersonalModels() => _engine.ReloadPersonalOverlays();

    public void SelectIndex(int index)
    {
        if (_currentSnapshot.Items.Count == 0) return;
        int clamped = Math.Clamp(index, 0, _currentSnapshot.Items.Count - 1);
        if (clamped != _selectedIndex)
        {
            _selectedIndex = clamped;
            SelectionChanged?.Invoke(_selectedIndex);
        }
    }

    public void AcceptSuggestion(int index, bool releaseAltFirst = false)
    {
        var items = _currentSnapshot.Items;
        if (index < 0 || index >= items.Count) return;

        var chosen = items[index];
        if (_currentSnapshot.TopKind == SuggestionKind.Emoji)
        {
            string emoji = chosen.Word;
            bool keepOpenForAltRepeat = releaseAltFirst && _physicalLeftAltDown;
            _autoSpacePending = false;
            _session.ApplyReplacementToBuffer(0, emoji);
            _session.ClearAutoFix();

            if (keepOpenForAltRepeat)
            {
                _emojiInsertedWhileAltHeld = true;
                Win32Interop.SendTextReplacement(0, emoji, releaseAltFirst: true, restoreAltAfter: true);
                SuggestionAccepted?.Invoke(emoji, index, false);
                _caretTracker.RequestProbe(includeContextSync: false);
                return;
            }

            _emojiMode = false;
            _emojiInsertedWhileAltHeld = false;
            _selectedIndex = 0;
            ClearVolatileFlags();

            Win32Interop.SendTextReplacement(0, emoji, releaseAltFirst);
            SuggestionAccepted?.Invoke(emoji, index, false);
            DismissRequested?.Invoke();
            _caretTracker.RequestProbe(includeContextSync: false);
            return;
        }

        var parsed = _session.ParseCurrent();
        string word = chosen.Word;
        bool needLeadingSpace = parsed.Prefix.Length == 0 && TextSession.NeedsLeadingSpaceBeforeNextWord(parsed.TextBefore);
        string toInsert = (needLeadingSpace ? " " : "") + word + " ";
        int backspaces = parsed.Prefix.Length;

        _session.ApplyReplacementToBuffer(backspaces, toInsert);
        _session.ClearAutoFix();
        _selectedIndex = 0;
        // Arm auto-space snap-back so typing punctuation right after accepting
        // replaces the inserted space instead of producing "word ,", and hitting
        // Space out of habit does not produce a double space.
        _autoSpacePending = _smartAutoSpaceSnap;

        Win32Interop.SendTextReplacement(backspaces, toInsert, releaseAltFirst);
        SuggestionAccepted?.Invoke(word, index, false);

        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        var info = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);

        // Ignore our own SendInput injections and any other synthetic input.
        if ((info.flags & Win32Interop.LLKHF_INJECTED) != 0 ||
            (info.flags & Win32Interop.LLKHF_LOWER_IL_INJECTED) != 0 ||
            info.dwExtraInfo == Win32Interop.InjectedTag)
        {
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        int msg = wParam.ToInt32();
        bool isKeyDown = msg is Win32Interop.WM_KEYDOWN or Win32Interop.WM_SYSKEYDOWN;
        bool isKeyUp = msg is Win32Interop.WM_KEYUP or Win32Interop.WM_SYSKEYUP;
        uint vk = info.vkCode;

        if (isKeyUp)
        {
            if (vk is Win32Interop.VK_LMENU or Win32Interop.VK_MENU)
            {
                _physicalLeftAltDown = false;
                if (_emojiMode && _emojiInsertedWhileAltHeld)
                {
                    _emojiMode = false;
                    _emojiInsertedWhileAltHeld = false;
                    _overlayVisible = false;
                    _dispatcher.BeginInvoke(() =>
                    {
                        ClearVolatileFlags();
                        DismissRequested?.Invoke();
                    });
                }
            }

            lock (_swallowLock)
            {
                if (_swallowedVks.Remove(vk))
                    return (IntPtr)1;
            }
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        if (!isKeyDown)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        if (vk is Win32Interop.VK_LMENU or Win32Interop.VK_MENU)
            _physicalLeftAltDown = true;

        // Modifier-only presses (e.g. Shift before '?' or '!') must NOT clear _autoSpacePending.
        if (IsModifierVk(vk))
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        bool ctrl = Win32Interop.IsKeyDown(Win32Interop.VK_CONTROL) ||
                    Win32Interop.IsKeyDown(Win32Interop.VK_LCONTROL) ||
                    Win32Interop.IsKeyDown(Win32Interop.VK_RCONTROL);
        bool shift = Win32Interop.IsKeyDown(Win32Interop.VK_SHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_LSHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_RSHIFT);
        bool alt = _physicalLeftAltDown ||
                   (info.flags & Win32Interop.LLKHF_ALTDOWN) != 0 ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_MENU) ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_LMENU);
        bool win = Win32Interop.IsKeyDown(Win32Interop.VK_LWIN) ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_RWIN);

        // Global Pause/Resume toggle: Ctrl+Shift+Space.
        if (vk == Win32Interop.VK_SPACE && ctrl && shift && !alt && !win)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(TogglePaused);
            return (IntPtr)1;
        }

        // Global Mode Cycle shortcut: Ctrl+Shift+M.
        if (vk == (uint)'M' && ctrl && shift && !alt && !win)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => CycleModeRequested?.Invoke());
            return (IntPtr)1;
        }

        // Global Open Settings shortcut: Ctrl+Shift+O.
        if (vk == (uint)'O' && ctrl && shift && !alt && !win)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => OpenSettingsRequested?.Invoke());
            return (IntPtr)1;
        }

        if (_paused || _isPassword || _isExcludedApp || win)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        // Quick emojis toggle: Alt+M (strictly excluding Ctrl so Czech AltGr stays untouched).
        if (vk == (uint)'M' && alt && !ctrl && !shift)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(ToggleEmojiMode);
            return (IntPtr)1;
        }

        // Intercept Tab when an actionable suggestion is visible.
        if (vk == Win32Interop.VK_TAB && !ctrl && !alt && !shift && _overlayVisible && _hasActionableTop)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => AcceptSuggestion(_selectedIndex, releaseAltFirst: false));
            return (IntPtr)1;
        }

        // Intercept Alt+1..9 (strictly excluding Ctrl so Czech AltGr stays untouched).
        if (alt && !ctrl && !shift && _overlayVisible && vk is >= 0x31 and <= 0x39)
        {
            int idx = (int)(vk - 0x31);
            if (idx < _currentSuggestionCount)
            {
                SwallowKey(vk);
                _dispatcher.BeginInvoke(() => AcceptSuggestion(idx, releaseAltFirst: true));
                return (IntPtr)1;
            }
        }

        // Optional vertical navigation via Alt+Up / Alt+Down (matches visual row direction
        // when the vertical list flips bottom-to-top above the caret).
        if (_supportVerticalNav && alt && !ctrl && !shift && _overlayVisible && _currentSuggestionCount > 1)
        {
            if (vk is Win32Interop.VK_DOWN or Win32Interop.VK_UP)
            {
                int delta = vk == Win32Interop.VK_DOWN ? 1 : -1;
                if (_invertVerticalNav) delta = -delta;
                SwallowKey(vk);
                _dispatcher.BeginInvoke(() =>
                {
                    int count = Math.Max(1, _currentSnapshot.Items.Count);
                    int next = (_selectedIndex + delta + count) % count;
                    SelectIndex(next);
                });
                return (IntPtr)1;
            }
        }

        // Escape dismisses the visible suggestion popup cleanly without closing target dialogs.
        if (vk == Win32Interop.VK_ESCAPE && !ctrl && !alt && !shift && _overlayVisible)
        {
            SwallowKey(vk);
            _emojiMode = false;
            _overlayVisible = false;
            _autoSpacePending = false;
            _dispatcher.BeginInvoke(() => DismissRequested?.Invoke());
            return (IntPtr)1;
        }

        // Option 1: Smart auto-space handling right after accepting a suggestion.
        if (_autoSpacePending)
        {
            _autoSpacePending = false;

            // Swallow duplicate Space typed out of desktop muscle memory right after Tab.
            if (vk == Win32Interop.VK_SPACE && !ctrl && !alt && !shift)
            {
                SwallowKey(vk);
                return (IntPtr)1;
            }

            // Snap closing/clause punctuation (, . ; ! ? ) ] }) back over the inserted auto-space.
            if (!ctrl && !alt)
            {
                var (punctText, punctDead) = Win32Interop.TranslateKeyNonDestructive(vk, info.scanCode);
                if (!punctDead && punctText.Length == 1 && TextSession.IsAutoSpaceSnapPunctuation(punctText[0]))
                {
                    char punct = punctText[0];
                    // Re-arm synchronously inside the hook so a rapid "," + "Space" or "..." burst
                    // sees the pending trailing space before the dispatched SendInput runs.
                    _autoSpacePending = TextSession.AutoSpaceSnapKeepsTrailingSpace(punct) && _smartAutoSpaceSnap;
                    SwallowKey(vk);
                    _dispatcher.BeginInvoke(() => PerformAutoSpacePunctuationSnap(punct));
                    return (IntPtr)1;
                }
            }
        }

        // Optional confidence-gated Space auto-fix (with 1-Backspace instant undo).
        if (vk == Win32Interop.VK_SPACE && !ctrl && !alt && !shift && _autoFixOnSpace && _spaceAutoFixPending)
        {
            SwallowKey(vk);
            _spaceAutoFixPending = false;
            _dispatcher.BeginInvoke(PerformSpaceAutoFix);
            return (IntPtr)1;
        }

        // Instant 1-Backspace undo right after an automatic Space fix.
        if (vk == Win32Interop.VK_BACK && !ctrl && !alt && !shift && _undoAutoFixPending)
        {
            SwallowKey(vk);
            _undoAutoFixPending = false;
            _dispatcher.BeginInvoke(PerformAutoFixUndo);
            return (IntPtr)1;
        }

        // Normal keystroke: translate non-destructively (wFlags=4) and queue off-hook immediately.
        string translated = "";
        bool isDeadKey = false;
        if (!ctrl && !alt)
        {
            (translated, isDeadKey) = Win32Interop.TranslateKeyNonDestructive(vk, info.scanCode);
        }

        uint scan = info.scanCode;
        _dispatcher.BeginInvoke(() => ProcessObservedKey(vk, scan, ctrl, alt, translated, isDeadKey));
        return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
    }

    private static bool IsModifierVk(uint vk) => vk is
        Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT or
        Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL or
        Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU or
        Win32Interop.VK_CAPITAL or Win32Interop.VK_LWIN or Win32Interop.VK_RWIN;

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_paused)
        {
            int msg = wParam.ToInt32();
            if (msg is Win32Interop.WM_LBUTTONDOWN or Win32Interop.WM_RBUTTONDOWN or Win32Interop.WM_MBUTTONDOWN)
            {
                var ms = Marshal.PtrToStructure<Win32Interop.MSLLHOOKSTRUCT>(lParam);
                int x = ms.pt.X;
                int y = ms.pt.Y;
                _dispatcher.BeginInvoke(() => OnGlobalMouseClick(x, y));
            }
        }
        return Win32Interop.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void SwallowKey(uint vk)
    {
        lock (_swallowLock)
        {
            _swallowedVks.Add(vk);
        }
    }

    private void OnGlobalMouseClick(int screenPxX, int screenPxY)
    {
        if (_isPointInsideOverlay?.Invoke(screenPxX, screenPxY) == true)
            return;

        _session.Clear();
        _selectedIndex = 0;
        ClearVolatileFlags();
        DismissRequested?.Invoke();
        _caretTracker.RequestProbe(includeContextSync: true);
    }

    private void PerformAutoSpacePunctuationSnap(char punct)
    {
        bool keepSpace = TextSession.AutoSpaceSnapKeepsTrailingSpace(punct);
        string replacement = keepSpace ? $"{punct} " : punct.ToString();
        _session.ApplyReplacementToBuffer(deleteChars: 1, insertedText: replacement);
        _selectedIndex = 0;
        // Keep _autoSpacePending armed when a trailing space remains so a reflexive Space
        // tap is swallowed and chained punctuation ("...", "?!") continues snapping cleanly.
        _autoSpacePending = keepSpace && _smartAutoSpaceSnap;

        Win32Interop.SendTextReplacement(backspaces: 1, text: replacement, releaseAltFirst: false);
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    private void ProcessObservedKey(uint vk, uint scan, bool ctrl, bool alt, string translated, bool isDeadKey)
    {
        if (_paused) return;

        IntPtr fg = Win32Interop.GetForegroundWindow();
        if (fg != _lastForegroundHwnd)
        {
            _lastForegroundHwnd = fg;
            string fgProc = Win32Interop.GetForegroundProcessName(fg);
            RefreshForegroundExclusion(fgProc);
            _session.Clear();
            _engine.ResetNeuralCaches();
            _selectedIndex = 0;
            _autoSpacePending = false;
            _caretTracker.RequestProbe(includeContextSync: true);
        }

        if (_isExcludedApp) return;

        if (ctrl && !alt)
        {
            if (vk == Win32Interop.VK_BACK)
            {
                _session.OnDeletePreviousWord();
                _selectedIndex = 0;
                SchedulePrediction();
                _caretTracker.RequestProbe(includeContextSync: false);
            }
            else if (vk is (uint)'A' or (uint)'V' or (uint)'X' or (uint)'Z' or (uint)'Y')
            {
                _session.Clear();
                _selectedIndex = 0;
                ClearVolatileFlags();
                DismissRequested?.Invoke();
                _caretTracker.RequestProbe(includeContextSync: true);
            }
            return;
        }

        if (alt) return;

        if (_emojiMode)
            _emojiMode = false;

        switch (vk)
        {
            case Win32Interop.VK_BACK:
                _session.OnBackspace();
                _selectedIndex = 0;
                SchedulePrediction();
                _caretTracker.RequestProbe(includeContextSync: false);
                return;

            case Win32Interop.VK_RETURN:
                _session.AppendChar('\n');
                _selectedIndex = 0;
                ClearVolatileFlags();
                DismissRequested?.Invoke();
                _caretTracker.RequestProbe(includeContextSync: false);
                return;

            case Win32Interop.VK_LEFT:
            case Win32Interop.VK_RIGHT:
            case Win32Interop.VK_UP:
            case Win32Interop.VK_DOWN:
            case Win32Interop.VK_HOME:
            case Win32Interop.VK_END:
            case Win32Interop.VK_PRIOR:
            case Win32Interop.VK_NEXT:
            case Win32Interop.VK_DELETE:
                _session.Clear();
                _selectedIndex = 0;
                ClearVolatileFlags();
                DismissRequested?.Invoke();
                _caretTracker.RequestProbe(includeContextSync: true);
                return;

            case Win32Interop.VK_TAB:
                _session.AppendChar('\t');
                _selectedIndex = 0;
                DismissRequested?.Invoke();
                return;
        }

        if (isDeadKey)
        {
            if (translated.Length > 0)
                _session.OnDeadKey(translated[0]);
            return;
        }

        if (!string.IsNullOrEmpty(translated))
        {
            char first = translated[0];
            if (first < 0x20) return;

            _session.AppendTypedText(translated);
            _selectedIndex = 0;
            SchedulePrediction();
            _caretTracker.RequestProbe(includeContextSync: false);
        }
    }

    private void PerformSpaceAutoFix()
    {
        var parsed = _session.ParseCurrent();
        string original = parsed.Prefix;
        string replacement = _pendingSpaceFix.Word;

        if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(replacement) ||
            string.Equals(original, replacement, StringComparison.OrdinalIgnoreCase))
        {
            Win32Interop.SendTextReplacement(0, " ", releaseAltFirst: false);
            _session.AppendChar(' ');
            SchedulePrediction();
            return;
        }

        string inserted = replacement + " ";
        _session.ApplyReplacementToBuffer(original.Length, inserted);
        _session.RecordAutoFix(original, replacement, ' ');
        _undoAutoFixPending = true;
        _selectedIndex = 0;

        Win32Interop.SendTextReplacement(original.Length, inserted, releaseAltFirst: false);
        SuggestionAccepted?.Invoke(replacement, 0, true);
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    private void PerformAutoFixUndo()
    {
        var rec = _session.LastAutoFix;
        _session.ClearAutoFix();
        _undoAutoFixPending = false;
        if (rec is null) return;

        int backspaces = rec.ReplacedWord.Length + 1;
        string restore = rec.OriginalWord + rec.SeparatorChar;
        _session.ApplyReplacementToBuffer(backspaces, restore);

        Win32Interop.SendTextReplacement(backspaces, restore, releaseAltFirst: false);
        AutoFixReverted?.Invoke(rec.OriginalWord);
        SchedulePrediction();
    }

    private void OnCaretProbeUpdated(CaretProbeResult probe)
    {
        if (!string.IsNullOrEmpty(probe.ProcessName))
            RefreshForegroundExclusion(probe.ProcessName);

        _isPassword = probe.IsPassword;
        if (probe.IsPassword || _isExcludedApp)
        {
            _session.Clear();
            ClearVolatileFlags();
            DismissRequested?.Invoke();
            return;
        }

        if (_session.BufferText.Length == 0 && !string.IsNullOrEmpty(probe.ContextBeforeCaret))
        {
            _session.SetBufferFromExternalContext(probe.ContextBeforeCaret);
            SchedulePrediction();
        }

        CaretUpdated?.Invoke(probe);
    }

    private void SchedulePrediction()
    {
        if (_paused || _isPassword || _isExcludedApp || _emojiMode) return;
        var parsed = _session.ParseCurrent();
        int limit = _predictionLimit;
        long gen = Interlocked.Increment(ref _predictGeneration);

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _predictGeneration) != gen) return;
            var snap = _engine.PredictForParsed(parsed, limit);
            if (Volatile.Read(ref _predictGeneration) != gen) return;

            ScoredSuggestion fixCandidate = default;
            bool canAutoFix = _autoFixOnSpace && _engine.TryAutoFixOnSpace(snap, out fixCandidate);
            if (canAutoFix) _pendingSpaceFix = fixCandidate;

            _dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref _predictGeneration) != gen || _paused || _isPassword || _isExcludedApp || _emojiMode) return;
                _currentSnapshot = snap;
                if (_selectedIndex >= snap.Items.Count) _selectedIndex = 0;
                _spaceAutoFixPending = canAutoFix;
                UpdateVolatileFlags();
                SnapshotUpdated?.Invoke(snap);
            });
        });
    }

    private void UpdateVolatileFlags()
    {
        var snap = _currentSnapshot;
        _currentSuggestionCount = snap.Items.Count;
        _hasActionableTop = snap.Items.Count > 0 && !snap.IsTechnical &&
            (snap.TopKind == SuggestionKind.Emoji ||
             (!string.IsNullOrEmpty(snap.Prefix)
                 ? !string.Equals(snap.Items[0].Word, snap.Prefix, StringComparison.Ordinal)
                 : snap.HasPreviousWord));
        _undoAutoFixPending = _session.CanUndoAutoFix(TimeSpan.FromSeconds(4.5));
        if (!_autoFixOnSpace) _spaceAutoFixPending = false;
    }

    private void ClearVolatileFlags()
    {
        _emojiMode = false;
        _emojiInsertedWhileAltHeld = false;
        _currentSuggestionCount = 0;
        _hasActionableTop = false;
        _spaceAutoFixPending = false;
        _undoAutoFixPending = false;
        _autoSpacePending = false;
        _overlayVisible = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_kbdHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_kbdHook);
            _kbdHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _caretTracker.Dispose();
    }
}
