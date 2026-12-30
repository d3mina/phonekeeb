using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using QType.App.Modes;
using QType.Engine;
using QType.WinCore;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace QType.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        var app = new WpfApplication { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        try
        {
            _ = DiskDataProvider.ResolveDataDirectory();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                ex.Message,
                "qtype",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        using var instanceGuard = new PrototypeInstanceGuard();
        var settings = AppSettings.Load();
        var palette = ThemePalette.Create(settings.Theme, settings.Glass);

        IPrototypeWindow? activeWindow = null;
        var coordinator = new TypingCoordinator(
            app.Dispatcher,
            predictionLimit: ModeLimit(settings.Mode),
            supportVerticalNav: settings.Mode == OverlayMode.PopupList,
            defaultAutoFixOnSpace: settings.AutoFixOnSpace,
            defaultSmartAutoSpaceSnap: settings.SmartAutoSpaceSnap,
            isPointInsideOverlay: (x, y) => activeWindow?.ContainsPhysicalScreenPoint(x, y) == true);

        coordinator.SetExcludedProcesses(settings.ExcludedProcesses!);
        coordinator.SetQuickEmojis(settings.QuickEmojis!);
        TwemojiRenderer.Prewarm(settings.QuickEmojis!);

        var pillWindow = new CaretPillWindow(coordinator, palette);
        var dockWindow = new BottomDockWindow(coordinator, palette, settings.DockTopEdge, settings.DockGhostIdle);
        var whisperWindow = new QuietWhisperWindow(coordinator, palette, settings.WhisperCompletions);
        var popupListWindow = new PopupListWindow(coordinator, palette);
        var settingsWindow = new SettingsWindow(settings, coordinator, palette);

        IPrototypeWindow WindowFor(OverlayMode mode) => mode switch
        {
            OverlayMode.CaretPill => pillWindow,
            OverlayMode.BottomDock => dockWindow,
            OverlayMode.QuietWhisper => whisperWindow,
            OverlayMode.PopupList => popupListWindow,
            _ => pillWindow,
        };

        void HookVisibility(IPrototypeWindow w)
        {
            w.VisibilityChanged += vis =>
            {
                if (ReferenceEquals(w, activeWindow))
                    coordinator.SetOverlayVisible(vis);
            };
        }
        HookVisibility(pillWindow);
        HookVisibility(dockWindow);
        HookVisibility(whisperWindow);
        HookVisibility(popupListWindow);

        var tray = new UnifiedTrayController(settings, coordinator);

        void SyncAllSettingViews()
        {
            tray.SyncAll(settings);
            settingsWindow.SyncFromSettings();
        }

        void ApplyMode(OverlayMode nextMode, bool showToast)
        {
            bool changed = settings.Mode != nextMode;
            settings.Mode = nextMode;
            if (changed) settings.Save();

            if (activeWindow is not null)
            {
                if (activeWindow is BottomDockWindow oldDock) oldDock.DeactivateMode();
                else activeWindow.Dismiss();
            }

            activeWindow = WindowFor(nextMode);
            coordinator.ConfigureMode(ModeLimit(nextMode), nextMode == OverlayMode.PopupList);

            if (activeWindow is BottomDockWindow newDock)
                newDock.ActivateMode(coordinator.LatestCaret);

            SyncAllSettingViews();

            if (showToast)
            {
                var accent = ModeAccent(nextMode);
                OverlayWindowBase.ShowLaunchToast(
                    $"qtype · {ModeTitle(nextMode)}",
                    ModeHint(nextMode),
                    palette,
                    MediaColor.FromRgb(accent.R, accent.G, accent.B));
            }
        }

        void ApplyAppearance(ThemePreference themePref, GlassLevel glass)
        {
            settings.Theme = themePref;
            settings.Glass = glass;
            settings.Save();
            palette = ThemePalette.Create(themePref, glass);
            pillWindow.ApplyPalette(palette);
            dockWindow.ApplyPalette(palette);
            whisperWindow.ApplyPalette(palette);
            popupListWindow.ApplyPalette(palette);
            settingsWindow.ApplyPalette(palette);
            tray.SyncAll(settings);
        }

        void ApplySmartAutoSpace(bool enabled)
        {
            settings.SmartAutoSpaceSnap = enabled;
            settings.Save();
            coordinator.SetSmartAutoSpaceSnap(enabled);
            SyncAllSettingViews();
        }

        void ApplyAutoFix(bool enabled)
        {
            settings.AutoFixOnSpace = enabled;
            settings.Save();
            coordinator.SetAutoFixOnSpace(enabled);
            SyncAllSettingViews();
        }

        void ApplyDockTop(bool top)
        {
            settings.DockTopEdge = top;
            settings.Save();
            dockWindow.SetTopAnchor(top);
            SyncAllSettingViews();
        }

        void ApplyDockGhost(bool ghost)
        {
            settings.DockGhostIdle = ghost;
            settings.Save();
            dockWindow.SetGhostWhenIdle(ghost);
            SyncAllSettingViews();
        }

        void ApplyWhisperCompletions(bool enabled)
        {
            settings.WhisperCompletions = enabled;
            settings.Save();
            whisperWindow.SetWhisperCompletions(enabled);
            SyncAllSettingViews();
        }

        void ToggleProcessExclusion(string procName)
        {
            string norm = AppSettings.NormalizeProcessName(procName);
            if (string.IsNullOrEmpty(norm) ||
                norm.Equals("qtype", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("PhonekeebDesktop", StringComparison.OrdinalIgnoreCase))
                return;

            settings.EnsureInitialized();
            var list = settings.ExcludedProcesses!;
            int idx = list.FindIndex(x => x.Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list.RemoveAt(idx);
            else list.Add(norm);

            settings.Save();
            coordinator.SetExcludedProcesses(list);
            SyncAllSettingViews();
        }

        coordinator.SnapshotUpdated += snap => activeWindow?.UpdateSnapshot(snap);
        coordinator.CaretUpdated += probe => activeWindow?.UpdateCaret(probe);
        coordinator.SuggestionAccepted += (word, idx, wasAuto) => activeWindow?.OnSuggestionAccepted(word, idx, wasAuto);
        coordinator.AutoFixReverted += orig => activeWindow?.OnAutoFixReverted(orig);
        coordinator.SelectionChanged += idx => activeWindow?.OnSelectionChanged(idx);
        coordinator.DismissRequested += () => activeWindow?.Dismiss();
        coordinator.EngineStatusChanged += status =>
        {
            pillWindow.OnEngineStatusChanged(status);
            dockWindow.OnEngineStatusChanged(status);
            whisperWindow.OnEngineStatusChanged(status);
            popupListWindow.OnEngineStatusChanged(status);
        };
        coordinator.CycleModeRequested += () =>
        {
            var next = (OverlayMode)(((int)settings.Mode + 1) % 4);
            ApplyMode(next, showToast: true);
        };
        coordinator.OpenSettingsRequested += () => settingsWindow.ShowAndFocus();

        // Tray bindings
        tray.OpenSettingsRequested += () => settingsWindow.ShowAndFocus();
        tray.ModeSelected += mode => ApplyMode(mode, showToast: true);
        tray.AppearanceChanged += ApplyAppearance;
        tray.SmartAutoSpaceChanged += ApplySmartAutoSpace;
        tray.AutoFixChanged += ApplyAutoFix;
        tray.DockTopChanged += ApplyDockTop;
        tray.DockGhostChanged += ApplyDockGhost;
        tray.DockResetRequested += () => dockWindow.ResetPosition();
        tray.WhisperCompletionsChanged += ApplyWhisperCompletions;
        tray.ToggleLastAppExcludedRequested += () => ToggleProcessExclusion(coordinator.LastTargetProcess);

        // Settings window bindings
        settingsWindow.ModeRequested += mode => ApplyMode(mode, showToast: false);
        settingsWindow.AppearanceRequested += ApplyAppearance;
        settingsWindow.SmartAutoSpaceRequested += ApplySmartAutoSpace;
        settingsWindow.AutoFixRequested += ApplyAutoFix;
        settingsWindow.DockTopRequested += ApplyDockTop;
        settingsWindow.DockGhostRequested += ApplyDockGhost;
        settingsWindow.DockResetRequested += () => dockWindow.ResetPosition();
        settingsWindow.WhisperCompletionsRequested += ApplyWhisperCompletions;
        settingsWindow.ExcludedAppsChanged += () =>
        {
            coordinator.SetExcludedProcesses(settings.ExcludedProcesses!);
            tray.SyncAll(settings);
        };
        settingsWindow.QuickEmojisChanged += () =>
        {
            coordinator.SetQuickEmojis(settings.QuickEmojis!);
            TwemojiRenderer.Prewarm(settings.QuickEmojis!);
        };
        settingsWindow.OpenDataFolderRequested += OpenPersonalFolder;
        settingsWindow.ReloadPersonalRequested += () => coordinator.ReloadPersonalModels();

        void ShutdownAll()
        {
            app.Dispatcher.BeginInvoke(() =>
            {
                try { pillWindow.Dismiss(); } catch { }
                try { dockWindow.DeactivateMode(); } catch { }
                try { whisperWindow.Dismiss(); } catch { }
                try { popupListWindow.Dismiss(); } catch { }
                try { settingsWindow.AllowCloseAndShutdown(); } catch { }
                try { coordinator.Dispose(); } catch { }
                try { tray.Dispose(); } catch { }
                app.Shutdown();
            });
        }

        tray.QuitRequested += ShutdownAll;
        settingsWindow.QuitAppRequested += ShutdownAll;
        instanceGuard.ShutdownRequested += ShutdownAll;

        app.Exit += (_, _) =>
        {
            coordinator.Dispose();
            tray.Dispose();
        };

        app.Startup += (_, _) =>
        {
            ApplyMode(settings.Mode, showToast: false);
            coordinator.Start();
            var accent = ModeAccent(settings.Mode);
            OverlayWindowBase.ShowLaunchToast(
                $"qtype · {ModeTitle(settings.Mode)}",
                "Click tray icon or Ctrl+Shift+O for Settings · Ctrl+Shift+M switches style",
                palette,
                MediaColor.FromRgb(accent.R, accent.G, accent.B));
        };

        app.Run();
    }

    internal static void OpenPersonalFolder()
    {
        try
        {
            string dir = EngineRuntime.GetPersonalSearchDirs().First();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch
        {
            // Ignore explorer launch errors.
        }
    }

    internal static int ModeLimit(OverlayMode mode) => mode switch
    {
        OverlayMode.BottomDock => 8,
        OverlayMode.QuietWhisper => 4,
        _ => 5,
    };

    internal static string ModeTitle(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => "Caret Pill",
        OverlayMode.BottomDock => "Bottom Dock",
        OverlayMode.QuietWhisper => "Quiet Whisper",
        OverlayMode.PopupList => "Popup List",
        _ => "Caret Pill",
    };

    internal static string ModeBadge(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => "1",
        OverlayMode.BottomDock => "2",
        OverlayMode.QuietWhisper => "3",
        OverlayMode.PopupList => "4",
        _ => "1",
    };

    internal static DrawingColor ModeAccent(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => DrawingColor.FromArgb(124, 140, 255),
        OverlayMode.BottomDock => DrawingColor.FromArgb(90, 200, 250),
        OverlayMode.QuietWhisper => DrawingColor.FromArgb(245, 166, 35),
        OverlayMode.PopupList => DrawingColor.FromArgb(179, 136, 255),
        _ => DrawingColor.FromArgb(124, 140, 255),
    };

    internal static string ModeHint(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => "Horizontal 5-chip pill following your text cursor",
        OverlayMode.BottomDock => "Fixed 4x2 glass dock · Drag top bar to reposition",
        OverlayMode.QuietWhisper => "Invisible while clean · Whispers on typos, diacritics & long words",
        OverlayMode.PopupList => "Vertical caret list with diff highlight · Alt+↑↓ moves row",
        _ => "",
    };
}

internal sealed class UnifiedTrayController : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _statusItem;
    private readonly WinForms.ToolStripMenuItem _pauseItem;
    private readonly WinForms.ToolStripMenuItem _lastAppItem;
    private readonly WinForms.ToolStripMenuItem _smartSpaceItem;
    private readonly WinForms.ToolStripMenuItem _autoFixItem;
    private readonly WinForms.ToolStripMenuItem _dockTopItem;
    private readonly WinForms.ToolStripMenuItem _dockGhostItem;
    private readonly WinForms.ToolStripMenuItem _whisperCompItem;
    private readonly Dictionary<OverlayMode, WinForms.ToolStripMenuItem> _modeItems = [];
    private readonly Dictionary<ThemePreference, WinForms.ToolStripMenuItem> _themeItems = [];
    private readonly Dictionary<GlassLevel, WinForms.ToolStripMenuItem> _glassItems = [];
    private readonly Dictionary<OverlayMode, (Icon Icon, IntPtr Handle)> _modeIcons = [];
    private readonly Icon _pausedIcon;
    private readonly IntPtr _pausedHandle;

    private readonly TypingCoordinator _coordinator;
    private OverlayMode _activeMode;
    private bool _isPaused;
    private bool _syncing;
    private bool _disposed;

    public event Action? OpenSettingsRequested;
    public event Action<OverlayMode>? ModeSelected;
    public event Action<ThemePreference, GlassLevel>? AppearanceChanged;
    public event Action<bool>? SmartAutoSpaceChanged;
    public event Action<bool>? AutoFixChanged;
    public event Action<bool>? DockTopChanged;
    public event Action<bool>? DockGhostChanged;
    public event Action? DockResetRequested;
    public event Action<bool>? WhisperCompletionsChanged;
    public event Action? ToggleLastAppExcludedRequested;
    public event Action? QuitRequested;

    public UnifiedTrayController(AppSettings settings, TypingCoordinator coordinator)
    {
        _coordinator = coordinator;
        _activeMode = settings.Mode;
        foreach (OverlayMode m in Enum.GetValues<OverlayMode>())
            _modeIcons[m] = CreateBadgeIcon(Program.ModeBadge(m), Program.ModeAccent(m), paused: false);
        (_pausedIcon, _pausedHandle) = CreateBadgeIcon("||", DrawingColor.FromArgb(120, 126, 138), paused: true);

        _menu = new WinForms.ContextMenuStrip();
        var openSettingsItem = new WinForms.ToolStripMenuItem("qtype settings... (Ctrl+Shift+O)", null, (_, _) => OpenSettingsRequested?.Invoke())
        {
            Font = new Font("Segoe UI", 9f, System.Drawing.FontStyle.Bold),
        };
        _menu.Items.Add(openSettingsItem);
        _statusItem = new WinForms.ToolStripMenuItem($"Engine: {coordinator.EngineStatus}") { Enabled = false };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        var modeHeader = new WinForms.ToolStripMenuItem("Display Style (Ctrl+Shift+M)") { Enabled = false };
        _menu.Items.Add(modeHeader);
        AddModeItem(OverlayMode.CaretPill, "1 · Caret Pill (horizontal at cursor)");
        AddModeItem(OverlayMode.BottomDock, "2 · Bottom Dock (fixed 4x2 glass bar)");
        AddModeItem(OverlayMode.QuietWhisper, "3 · Quiet Whisper (invisible until needed)");
        AddModeItem(OverlayMode.PopupList, "4 · Popup List (vertical list at cursor)");

        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _pauseItem = new WinForms.ToolStripMenuItem("Pause globally (Ctrl+Shift+Space)", null, (_, _) => coordinator.TogglePaused());
        _menu.Items.Add(_pauseItem);

        _lastAppItem = new WinForms.ToolStripMenuItem("Pause in last active app", null, (_, _) => ToggleLastAppExcludedRequested?.Invoke())
        {
            Enabled = false,
        };
        _menu.Items.Add(_lastAppItem);

        _smartSpaceItem = new WinForms.ToolStripMenuItem("Snap punctuation over auto-space (, . ! ?)")
        {
            CheckOnClick = true,
            Checked = settings.SmartAutoSpaceSnap,
        };
        _smartSpaceItem.CheckedChanged += (_, _) =>
        {
            if (!_syncing) SmartAutoSpaceChanged?.Invoke(_smartSpaceItem.Checked);
        };
        _menu.Items.Add(_smartSpaceItem);

        _autoFixItem = new WinForms.ToolStripMenuItem("Auto-fix typos on Space (1-Backspace undo)")
        {
            CheckOnClick = true,
            Checked = settings.AutoFixOnSpace,
        };
        _autoFixItem.CheckedChanged += (_, _) =>
        {
            if (!_syncing) AutoFixChanged?.Invoke(_autoFixItem.Checked);
        };
        _menu.Items.Add(_autoFixItem);

        // Mode-specific options submenu
        var modeOptsMenu = new WinForms.ToolStripMenuItem("Mode options");
        _dockTopItem = new WinForms.ToolStripMenuItem("Bottom Dock: pin at top of screen")
        {
            CheckOnClick = true,
            Checked = settings.DockTopEdge,
        };
        _dockTopItem.CheckedChanged += (_, _) => { if (!_syncing) DockTopChanged?.Invoke(_dockTopItem.Checked); };

        _dockGhostItem = new WinForms.ToolStripMenuItem("Bottom Dock: ghost opacity when idle")
        {
            CheckOnClick = true,
            Checked = settings.DockGhostIdle,
        };
        _dockGhostItem.CheckedChanged += (_, _) => { if (!_syncing) DockGhostChanged?.Invoke(_dockGhostItem.Checked); };

        var dockReset = new WinForms.ToolStripMenuItem("Bottom Dock: reset position", null, (_, _) => DockResetRequested?.Invoke());

        _whisperCompItem = new WinForms.ToolStripMenuItem("Quiet Whisper: also whisper long completions")
        {
            CheckOnClick = true,
            Checked = settings.WhisperCompletions,
        };
        _whisperCompItem.CheckedChanged += (_, _) => { if (!_syncing) WhisperCompletionsChanged?.Invoke(_whisperCompItem.Checked); };

        modeOptsMenu.DropDownItems.AddRange([_dockTopItem, _dockGhostItem, dockReset, new WinForms.ToolStripSeparator(), _whisperCompItem]);
        _menu.Items.Add(modeOptsMenu);

        _menu.Items.Add(new WinForms.ToolStripSeparator());

        var themeMenu = new WinForms.ToolStripMenuItem("Theme");
        foreach (var (pref, label) in new[]
        {
            (ThemePreference.Auto, "Auto (Windows)"),
            (ThemePreference.Dark, "Dark"),
            (ThemePreference.Light, "Light"),
        })
        {
            var p = pref;
            var item = new WinForms.ToolStripMenuItem(label, null, (_, _) => AppearanceChanged?.Invoke(p, settings.Glass));
            _themeItems[p] = item;
            themeMenu.DropDownItems.Add(item);
        }
        _menu.Items.Add(themeMenu);

        var glassMenu = new WinForms.ToolStripMenuItem("Transparency");
        foreach (var (level, label) in new[]
        {
            (GlassLevel.Glass74, "74% Glass"),
            (GlassLevel.Frosted86, "86% Frosted"),
            (GlassLevel.Crisp94, "94% Crisp"),
            (GlassLevel.Solid100, "100% Solid"),
        })
        {
            var g = level;
            var item = new WinForms.ToolStripMenuItem(label, null, (_, _) => AppearanceChanged?.Invoke(settings.Theme, g));
            _glassItems[g] = item;
            glassMenu.DropDownItems.Add(item);
        }
        _menu.Items.Add(glassMenu);

        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Open data & personal folder", null, (_, _) => Program.OpenPersonalFolder()));
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Reload personal models", null, (_, _) => coordinator.ReloadPersonalModels()));
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Quit", null, (_, _) => QuitRequested?.Invoke()));

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _modeIcons[_activeMode].Icon,
            Text = $"qtype · {Program.ModeTitle(_activeMode)}",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        // Single left-click opens the Settings & Playground window cleanly.
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                OpenSettingsRequested?.Invoke();
        };

        coordinator.EngineStatusChanged += status => _statusItem.Text = $"Engine: {status}";
        coordinator.PauseChanged += paused =>
        {
            _isPaused = paused;
            _pauseItem.Text = paused
                ? "Resume typing helper (Ctrl+Shift+Space)"
                : "Pause globally (Ctrl+Shift+Space)";
            UpdateTrayIconAndTip();
        };
        coordinator.TargetAppStatusChanged += (proc, isExcluded) => RefreshLastAppItem(proc, isExcluded);

        SyncAll(settings);
    }

    private void AddModeItem(OverlayMode mode, string label)
    {
        var item = new WinForms.ToolStripMenuItem(label, null, (_, _) => ModeSelected?.Invoke(mode));
        _modeItems[mode] = item;
        _menu.Items.Add(item);
    }

    public void SyncAll(AppSettings settings)
    {
        _syncing = true;
        try
        {
            _activeMode = settings.Mode;
            foreach (var (m, item) in _modeItems) item.Checked = m == settings.Mode;
            foreach (var (t, item) in _themeItems) item.Checked = t == settings.Theme;
            foreach (var (g, item) in _glassItems) item.Checked = g == settings.Glass;
            _smartSpaceItem.Checked = settings.SmartAutoSpaceSnap;
            _autoFixItem.Checked = settings.AutoFixOnSpace;
            _dockTopItem.Checked = settings.DockTopEdge;
            _dockGhostItem.Checked = settings.DockGhostIdle;
            _whisperCompItem.Checked = settings.WhisperCompletions;
            RefreshLastAppItem(_coordinator.LastTargetProcess, _coordinator.IsProcessExcluded(_coordinator.LastTargetProcess));
            UpdateTrayIconAndTip();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void RefreshLastAppItem(string proc, bool isExcluded)
    {
        if (string.IsNullOrEmpty(proc))
        {
            _lastAppItem.Text = "Pause in active app (none detected yet)";
            _lastAppItem.Enabled = false;
            _lastAppItem.Checked = false;
            return;
        }

        _lastAppItem.Enabled = true;
        _lastAppItem.Checked = isExcluded;
        _lastAppItem.Text = isExcluded
            ? $"Paused in \"{proc}\" (click to re-enable)"
            : $"Pause in \"{proc}\"";
    }

    private void UpdateTrayIconAndTip()
    {
        _notifyIcon.Icon = _isPaused ? _pausedIcon : _modeIcons[_activeMode].Icon;
        string tip = $"qtype · {Program.ModeTitle(_activeMode)}" + (_isPaused ? " (Paused)" : " · Click for Settings");
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private static (Icon Icon, IntPtr Handle) CreateBadgeIcon(string label, DrawingColor accent, bool paused)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(DrawingColor.Transparent);

        using var bgPath = CreateRoundedRect(new Rectangle(2, 2, 28, 28), 8);
        using var bgBrush = new SolidBrush(paused ? DrawingColor.FromArgb(220, 44, 48, 56) : DrawingColor.FromArgb(245, 20, 22, 30));
        g.FillPath(bgBrush, bgPath);

        using var ringPen = new Pen(accent, 2.2f);
        g.DrawPath(ringPen, bgPath);

        using var font = new Font("Segoe UI", label.Length > 1 ? 10.5f : 13f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var txtBrush = new SolidBrush(paused ? DrawingColor.FromArgb(180, 190, 204) : DrawingColor.White);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(label, font, txtBrush, new RectangleF(2, 3, 28, 27), sf);

        IntPtr hIcon = bmp.GetHicon();
        Icon icon = (Icon)Icon.FromHandle(hIcon).Clone();
        return (icon, hIcon);
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        foreach (var (icon, handle) in _modeIcons.Values)
        {
            icon.Dispose();
            if (handle != IntPtr.Zero) Win32Interop.DestroyIcon(handle);
        }
        _pausedIcon.Dispose();
        if (_pausedHandle != IntPtr.Zero) Win32Interop.DestroyIcon(_pausedHandle);
    }
}
