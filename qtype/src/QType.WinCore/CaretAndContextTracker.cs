using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using WinForms = System.Windows.Forms;

namespace QType.WinCore;

public sealed record CaretProbeResult(
    bool HasCaret,
    double CaretXpx,
    double CaretYpx,
    double CaretHeightPx,
    double FallbackCenterXpx,
    double FallbackBottomYpx,
    double MonitorLeftPx,
    double MonitorTopPx,
    double MonitorRightPx,
    double MonitorBottomPx,
    bool IsPassword,
    string? ContextBeforeCaret,
    IntPtr ForegroundHwnd,
    string ProcessName,
    bool FocusElementChanged = false);

// Dedicated background worker for UI Automation + Win32 caret probing.
// Never runs on the keyboard hook or UI thread so hung third-party apps
// cannot cause typing lag.
public sealed class CaretAndContextTracker : IDisposable
{
    private static readonly HashSet<string> SensitiveProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "KeePass",
        "KeePassXC",
        "1Password",
        "Bitwarden",
        "LastPass",
        "CredentialUIBroker",
        "LockApp",
        "LogonUI",
        "consent",
    };

    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private volatile bool _disposed;
    private volatile bool _wantContextSync;
    private volatile CaretProbeResult? _latest;
    private string _lastFocusRuntimeKey = "";

    public event Action<CaretProbeResult>? ProbeUpdated;

    public CaretProbeResult? Latest => _latest;

    public CaretAndContextTracker()
    {
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "PhonekeebCaretTracker",
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public void RequestProbe(bool includeContextSync = false)
    {
        if (_disposed) return;
        if (includeContextSync) _wantContextSync = true;
        _wake.Set();
    }

    // Best-effort read of up to maxChars before the focused caret for manual Ctrl+Shift+K
    // draft checks when TextSession's live buffer is empty (e.g. after clicking into existing text).
    public static string? TryReadFocusedDraftBeforeCaret(int maxChars = 600)
    {
        try
        {
            IntPtr fg = Win32Interop.GetForegroundWindow();
            string proc = Win32Interop.GetForegroundProcessName(fg);
            if (SensitiveProcesses.Contains(proc)) return null;

            var focused = AutomationElement.FocusedElement;
            if (focused is null) return null;
            if (focused.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) is bool pwd && pwd)
                return null;

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patObj) && patObj is TextPattern tp)
            {
                var ranges = tp.GetSelection();
                if (ranges is { Length: > 0 })
                {
                    var ctxRange = ranges[0].Clone();
                    ctxRange.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -maxChars);
                    string raw = ctxRange.GetText(maxChars + 32);
                    if (!string.IsNullOrEmpty(raw))
                        return raw.Replace("\r\n", "\n").Replace('\r', '\n');
                }
            }
        }
        catch
        {
            // UIA draft read is best-effort.
        }
        return null;
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            _wake.WaitOne(500);
            if (_disposed) break;

            // Coalesce rapid keystroke bursts by pausing 14ms before hitting COM/UIA.
            Thread.Sleep(14);
            if (_disposed) break;

            bool syncCtx = _wantContextSync;
            _wantContextSync = false;

            try
            {
                var result = ProbeNow(syncCtx, ref _lastFocusRuntimeKey);
                _latest = result;
                ProbeUpdated?.Invoke(result);
            }
            catch
            {
                // Ignore transient COM / UIA probe failures.
            }
        }
    }

    private static CaretProbeResult ProbeNow(bool includeContext, ref string lastFocusKey)
    {
        IntPtr fg = Win32Interop.GetForegroundWindow();
        string procName = Win32Interop.GetForegroundProcessName(fg);
        bool isPassword = SensitiveProcesses.Contains(procName);

        var monitor = GetActiveMonitorWorkArea(fg);
        double fallbackX = monitor.Left + monitor.Width / 2.0;
        double fallbackY = monitor.Bottom - 20.0;

        if (isPassword)
        {
            return new CaretProbeResult(
                false, 0, 0, 20, fallbackX, fallbackY,
                monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
                true, null, fg, procName);
        }

        // Tier 1: Classic Win32 GetGUIThreadInfo (sub-0.1ms, works in Win32/Notepad/dialogs).
        if (TryGetWin32Caret(fg, monitor, out double wX, out double wY, out double wH))
        {
            bool uiaPwd = false;
            string? uiaCtx = null;
            TryProbeUia(includeContext, monitor, ref lastFocusKey, out _, out _, out _, out _, out uiaPwd, out uiaCtx, out bool focusChanged1);
            return new CaretProbeResult(
                !uiaPwd, wX, wY, wH, fallbackX, fallbackY,
                monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
                uiaPwd, uiaCtx, fg, procName, focusChanged1);
        }

        // Tier 2: Windows UI Automation (Chrome, Edge, Discord, VS Code, Electron, Word, Win11 Notepad).
        if (TryProbeUia(includeContext, monitor, ref lastFocusKey, out bool hasCaret, out double uX, out double uY, out double uH, out bool isUiaPwd, out string? ctx, out bool focusChanged2))
        {
            return new CaretProbeResult(
                hasCaret && !isUiaPwd, uX, uY, uH, fallbackX, fallbackY,
                monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
                isUiaPwd, ctx, fg, procName, focusChanged2);
        }

        return new CaretProbeResult(
            false, 0, 0, 20, fallbackX, fallbackY,
            monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
            false, null, fg, procName);
    }

    private static Win32Interop.RECT GetActiveMonitorWorkArea(IntPtr fg)
    {
        try
        {
            WinForms.Screen screen = fg != IntPtr.Zero
                ? WinForms.Screen.FromHandle(fg)
                : WinForms.Screen.PrimaryScreen!;
            var wa = screen.WorkingArea;
            return new Win32Interop.RECT { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
        }
        catch
        {
            return new Win32Interop.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        }
    }

    private static bool TryGetWin32Caret(IntPtr fg, Win32Interop.RECT monitor, out double x, out double y, out double height)
    {
        x = y = 0;
        height = 20;
        if (fg == IntPtr.Zero) return false;

        try
        {
            uint threadId = Win32Interop.GetWindowThreadProcessId(fg, out _);
            if (threadId == 0) return false;

            var info = new Win32Interop.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32Interop.GUITHREADINFO>() };
            if (!Win32Interop.GetGUIThreadInfo(threadId, ref info) || info.hwndCaret == IntPtr.Zero)
                return false;

            int h = Math.Max(14, info.rcCaret.Height);
            if (info.rcCaret.Height <= 0 && info.rcCaret.Width <= 0)
                return false;

            var pt = new Win32Interop.POINT { X = info.rcCaret.Left, Y = info.rcCaret.Top };
            if (!Win32Interop.ClientToScreen(info.hwndCaret, ref pt))
                return false;

            if (!IsReasonablePoint(pt.X, pt.Y, monitor))
                return false;

            x = pt.X;
            y = pt.Y;
            height = Math.Clamp(h, 14, 64);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryProbeUia(
        bool includeContext,
        Win32Interop.RECT monitor,
        ref string lastFocusKey,
        out bool hasCaret,
        out double x,
        out double y,
        out double height,
        out bool isPassword,
        out string? contextBefore,
        out bool focusElementChanged)
    {
        hasCaret = false;
        x = y = 0;
        height = 20;
        isPassword = false;
        contextBefore = null;
        focusElementChanged = false;

        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null) return false;

            try
            {
                int[]? rid = focused.GetRuntimeId();
                if (rid is { Length: > 0 })
                {
                    string key = string.Join('.', rid);
                    if (lastFocusKey.Length > 0 && key != lastFocusKey)
                        focusElementChanged = true;
                    lastFocusKey = key;
                }
            }
            catch
            {
                // RuntimeId is optional across some providers.
            }

            if (focused.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) is bool pwd && pwd)
            {
                isPassword = true;
                return true;
            }

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patObj) && patObj is TextPattern tp)
            {
                var ranges = tp.GetSelection();
                if (ranges is { Length: > 0 })
                {
                    TextPatternRange sel = ranges[0];
                    Rect[] rects = sel.GetBoundingRectangles();
                    if (rects is { Length: > 0 } && IsValidRect(rects[0], monitor))
                    {
                        var r = rects[0];
                        x = r.Right;
                        y = r.Top;
                        height = Math.Clamp(r.Height > 4 ? r.Height : 20, 14, 64);
                        hasCaret = true;
                    }
                    else
                    {
                        // Chromium/Electron/Notepad often return an empty rect array for a
                        // collapsed caret range; expanding 1 character backward gives the exact
                        // right edge of the last typed letter.
                        try
                        {
                            var back = sel.Clone();
                            if (back.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1) != 0)
                            {
                                Rect[] prevRects = back.GetBoundingRectangles();
                                if (prevRects is { Length: > 0 } && IsValidRect(prevRects[^1], monitor))
                                {
                                    var r = prevRects[^1];
                                    x = r.Right;
                                    y = r.Top;
                                    height = Math.Clamp(r.Height > 4 ? r.Height : 20, 14, 64);
                                    hasCaret = true;
                                }
                            }
                        }
                        catch
                        {
                            // Fall through to control bounding rect.
                        }
                    }

                    if (includeContext)
                    {
                        try
                        {
                            // Only sync context when selection is collapsed (no highlighted selection).
                            string selected = sel.GetText(4);
                            if (string.IsNullOrEmpty(selected))
                            {
                                var ctxRange = sel.Clone();
                                ctxRange.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -120);
                                string rawCtx = ctxRange.GetText(140);
                                if (!string.IsNullOrEmpty(rawCtx))
                                    contextBefore = rawCtx.Replace("\r\n", "\n").Replace('\r', '\n');
                            }
                        }
                        catch
                        {
                            // Context read is best-effort.
                        }
                    }
                }
            }

            // Tier 3: Single-line input box bounding rect fallback (e.g., browser address bar / search inputs).
            if (!hasCaret)
            {
                var boxObj = focused.GetCurrentPropertyValue(AutomationElement.BoundingRectangleProperty, true);
                if (boxObj is Rect box && !box.IsEmpty && box.Height is >= 14 and <= 84 && box.Width >= 40 && IsValidRect(box, monitor))
                {
                    x = box.Left + Math.Min(box.Width * 0.25, 140);
                    y = box.Top;
                    height = box.Height;
                    hasCaret = true;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidRect(Rect r, Win32Interop.RECT monitor)
    {
        if (r.IsEmpty || double.IsNaN(r.Left) || double.IsNaN(r.Top) || double.IsInfinity(r.Left) || double.IsInfinity(r.Top))
            return false;
        if (r.Left == 0 && r.Top == 0 && r.Width == 0 && r.Height == 0)
            return false;
        return IsReasonablePoint(r.Left, r.Top, monitor);
    }

    private static bool IsReasonablePoint(double x, double y, Win32Interop.RECT monitor) =>
        x >= monitor.Left - 80 && x <= monitor.Right + 80 &&
        y >= monitor.Top - 80 && y <= monitor.Bottom + 80;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wake.Set();
        _wake.Dispose();
    }
}
