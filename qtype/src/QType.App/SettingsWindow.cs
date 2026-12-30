using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QType.WinCore;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfKey = System.Windows.Input.Key;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace QType.App;

internal sealed class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private bool _allowRealClose;

    private IntPtr _hwnd;
    private MediaBrush _canvasBg = MediaBrushes.Black;
    private MediaBrush _cardBg = MediaBrushes.Black;
    private MediaBrush _inputBg = MediaBrushes.Black;

    private readonly Grid _rootGrid;
    private readonly List<Border> _sectionCards = [];

    // Header controls
    private readonly TextBlock _titleText;
    private readonly TextBlock _engineSubText;
    private readonly Border _statusPill;
    private readonly Border _statusDot;
    private readonly TextBlock _statusText;
    private readonly Border _pauseBtn;
    private readonly TextBlock _pauseBtnText;

    // Mode cards
    private readonly Dictionary<OverlayMode, (Border Card, TextBlock Title, TextBlock Desc, Border Dot)> _modeCards = [];

    // Test playground box
    private readonly Border _playgroundWrap;
    private readonly WpfTextBox _playgroundBox;
    private readonly TextBlock _playgroundHint;
    private readonly Border _clearPlaygroundBtn;
    private readonly TextBlock _clearPlaygroundText;

    // Segmented controls
    private readonly Dictionary<ThemePreference, (Border Btn, TextBlock Label)> _themeBtns = [];
    private readonly Dictionary<GlassLevel, (Border Btn, TextBlock Label)> _glassBtns = [];
    private readonly List<TextBlock> _sectionHeaders = [];
    private readonly List<TextBlock> _mutedLabels = [];

    // Toggle rows
    private readonly List<ToggleRow> _toggleRows = [];
    private readonly ToggleRow _smartSpaceToggle;
    private readonly ToggleRow _autoFixToggle;
    private readonly ToggleRow _dockTopToggle;
    private readonly ToggleRow _dockGhostToggle;
    private readonly ToggleRow _whisperCompToggle;
    private readonly Border _resetDockBtn;
    private readonly TextBlock _resetDockText;

    // Quick emojis controls
    private readonly Border _emojiInputWrap;
    private readonly WpfTextBox _emojiInputBox;
    private readonly Border _saveEmojisBtn;
    private readonly TextBlock _saveEmojisText;
    private readonly Border _resetEmojisBtn;
    private readonly TextBlock _resetEmojisText;
    private readonly WrapPanel _emojiPreviewPanel;

    // Excluded apps controls
    private readonly Border _lastAppBar;
    private readonly TextBlock _lastAppLabel;
    private readonly Border _toggleLastAppBtn;
    private readonly TextBlock _toggleLastAppBtnText;
    private readonly Border _addAppWrap;
    private readonly WpfTextBox _addAppBox;
    private readonly Border _addAppBtn;
    private readonly TextBlock _addAppBtnText;
    private readonly Border _resetExcludesBtn;
    private readonly TextBlock _resetExcludesText;
    private readonly WrapPanel _excludedChipsPanel;

    // Footer
    private readonly TextBlock _shortcutsHint;
    private readonly Border _openDataBtn;
    private readonly TextBlock _openDataText;
    private readonly Border _reloadBtn;
    private readonly TextBlock _reloadText;
    private readonly Border _quitBtn;
    private readonly TextBlock _quitText;

    public event Action<OverlayMode>? ModeRequested;
    public event Action<ThemePreference, GlassLevel>? AppearanceRequested;
    public event Action<bool>? SmartAutoSpaceRequested;
    public event Action<bool>? AutoFixRequested;
    public event Action<bool>? DockTopRequested;
    public event Action<bool>? DockGhostRequested;
    public event Action? DockResetRequested;
    public event Action<bool>? WhisperCompletionsRequested;
    public event Action? ExcludedAppsChanged;
    public event Action? QuickEmojisChanged;
    public event Action? OpenDataFolderRequested;
    public event Action? ReloadPersonalRequested;
    public event Action? QuitAppRequested;

    public SettingsWindow(AppSettings settings, TypingCoordinator coordinator, ThemePalette palette)
    {
        _settings = settings;
        _coordinator = coordinator;
        _palette = palette;

        Title = "qtype settings";
        Width = 660;
        Height = 700;
        MinWidth = 560;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI, Arial");

        var appIcon = AppIconAssets.LoadWpfIcon();
        if (appIcon is not null)
            Icon = appIcon;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyDarkTitleBar(_hwnd, _palette.IsDark);
        };

        Closing += (_, e) =>
        {
            if (!_allowRealClose)
            {
                e.Cancel = true;
                Hide();
            }
        };

        _rootGrid = new Grid();
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------------- 1. Header Bar ----------------
        var headerBorder = MakeSectionCard(new Thickness(18, 16, 18, 8), new Thickness(16, 13, 16, 13));
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var brandRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (appIcon is not null)
        {
            var brandImage = new System.Windows.Controls.Image
            {
                Source = appIcon,
                Width = 38,
                Height = 38,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(brandImage, BitmapScalingMode.HighQuality);
            brandRow.Children.Add(brandImage);
        }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _titleText = new TextBlock
        {
            Text = "qtype",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
        };
        _engineSubText = new TextBlock
        {
            Text = $"Engine: {coordinator.EngineStatus}",
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
        };
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_engineSubText);
        brandRow.Children.Add(titleStack);

        var headerRight = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _statusPill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var statusRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
        _statusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        _statusText = new TextBlock
        {
            Text = "Active",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusRow.Children.Add(_statusDot);
        statusRow.Children.Add(_statusText);
        _statusPill.Child = statusRow;

        _pauseBtn = MakeActionPill("Pause", out _pauseBtnText, () => _coordinator.TogglePaused());

        headerRight.Children.Add(_statusPill);
        headerRight.Children.Add(_pauseBtn);
        Grid.SetColumn(brandRow, 0);
        Grid.SetColumn(headerRight, 1);
        headerGrid.Children.Add(brandRow);
        headerGrid.Children.Add(headerRight);
        headerBorder.Child = headerGrid;
        Grid.SetRow(headerBorder, 0);
        _rootGrid.Children.Add(headerBorder);

        // ---------------- 2. Scrollable Body ----------------
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(18, 4, 18, 8),
        };
        var body = new StackPanel();

        // -- Section A: Display Style + Test Playground --
        var modeSection = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 14, 16, 14));
        var modeStack = new StackPanel();
        modeStack.Children.Add(MakeSectionHeader("Display Style", "Switch anytime here, from the tray icon, or with Ctrl+Shift+M"));

        var modeGrid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 2,
            Rows = 2,
            Margin = new Thickness(-4, 8, -4, 10),
        };
        modeGrid.Children.Add(MakeModeCard(OverlayMode.CaretPill, "1 · Caret Pill", "Horizontal 5-chip capsule under your text cursor"));
        modeGrid.Children.Add(MakeModeCard(OverlayMode.BottomDock, "2 · Bottom Dock", "Fixed 4x2 bar at screen edge (drag top bar to move)"));
        modeGrid.Children.Add(MakeModeCard(OverlayMode.QuietWhisper, "3 · Quiet Whisper", "Invisible until a typo, diacritic, or long word appears"));
        modeGrid.Children.Add(MakeModeCard(OverlayMode.PopupList, "4 · Popup List", "Vertical cursor list (stacks bottom-up near screen bottom)"));
        modeStack.Children.Add(modeGrid);

        // Built-in Live Test Playground
        var pgHeaderGrid = new Grid { Margin = new Thickness(0, 2, 0, 5) };
        pgHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pgHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pgLabel = MakeMutedLabel("Test box: click below and type (try \"dobry den\", \"recieve\", or Tab + comma + Tab)");
        _clearPlaygroundBtn = MakeActionPill("Clear", out _clearPlaygroundText, () =>
        {
            _playgroundBox!.Clear();
            _playgroundBox.Focus();
        });
        Grid.SetColumn(pgLabel, 0);
        Grid.SetColumn(_clearPlaygroundBtn, 1);
        pgHeaderGrid.Children.Add(pgLabel);
        pgHeaderGrid.Children.Add(_clearPlaygroundBtn);
        modeStack.Children.Add(pgHeaderGrid);

        _playgroundWrap = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
        };
        var pgInner = new Grid();
        _playgroundHint = new TextBlock
        {
            Text = "Type English or Czech here to preview suggestions live...",
            FontSize = 13.5,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 1, 0, 0),
        };
        _playgroundBox = new WpfTextBox
        {
            Height = 56,
            AcceptsReturn = true,
            AcceptsTab = false,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 13.5,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        SpellCheck.SetIsEnabled(_playgroundBox, false);
        _playgroundBox.TextChanged += (_, _) =>
        {
            _playgroundHint.Visibility = string.IsNullOrEmpty(_playgroundBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        };
        pgInner.Children.Add(_playgroundHint);
        pgInner.Children.Add(_playgroundBox);
        _playgroundWrap.Child = pgInner;
        modeStack.Children.Add(_playgroundWrap);

        modeSection.Child = modeStack;
        body.Children.Add(modeSection);

        // -- Section B: Appearance & Typing Behavior --
        var behaviorSection = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 14, 16, 14));
        var behaviorStack = new StackPanel();
        behaviorStack.Children.Add(MakeSectionHeader("Appearance & Typing", "Adjust partial transparency, theme, and auto-space behavior"));

        // Theme + Transparency row
        var segRow = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });

        var themeGroup = new StackPanel();
        themeGroup.Children.Add(MakeMutedLabel("Theme"));
        var themeBar = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 4, 0, 0) };
        themeBar.Children.Add(MakeThemeButton(ThemePreference.Auto, "Auto"));
        themeBar.Children.Add(MakeThemeButton(ThemePreference.Dark, "Dark"));
        themeBar.Children.Add(MakeThemeButton(ThemePreference.Light, "Light"));
        themeGroup.Children.Add(themeBar);

        var glassGroup = new StackPanel();
        glassGroup.Children.Add(MakeMutedLabel("Overlay Transparency"));
        var glassBar = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(0, 4, 0, 0) };
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Glass74, "74%"));
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Frosted86, "86%"));
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Crisp94, "94%"));
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Solid100, "100%"));
        glassGroup.Children.Add(glassBar);

        Grid.SetColumn(themeGroup, 0);
        Grid.SetColumn(glassGroup, 2);
        segRow.Children.Add(themeGroup);
        segRow.Children.Add(glassGroup);
        behaviorStack.Children.Add(segRow);

        _smartSpaceToggle = MakeToggleRow(
            "Snap punctuation over auto-space (, . ; ! ? ) ])",
            settings.SmartAutoSpaceSnap,
            v => SmartAutoSpaceRequested?.Invoke(v));
        _autoFixToggle = MakeToggleRow(
            "Auto-fix high-confidence typos & diacritics on Space (1-Backspace undo)",
            settings.AutoFixOnSpace,
            v => AutoFixRequested?.Invoke(v));
        _dockTopToggle = MakeToggleRow(
            "Bottom Dock: pin at top of screen instead of bottom",
            settings.DockTopEdge,
            v => DockTopRequested?.Invoke(v));
        _dockGhostToggle = MakeToggleRow(
            "Bottom Dock: stay softly visible at ghost opacity when idle",
            settings.DockGhostIdle,
            v => DockGhostRequested?.Invoke(v));
        _whisperCompToggle = MakeToggleRow(
            "Quiet Whisper: also whisper long-word completions",
            settings.WhisperCompletions,
            v => WhisperCompletionsRequested?.Invoke(v));

        behaviorStack.Children.Add(_smartSpaceToggle.Root);
        behaviorStack.Children.Add(_autoFixToggle.Root);
        behaviorStack.Children.Add(_dockTopToggle.Root);

        var dockGhostRow = new Grid();
        dockGhostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dockGhostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _resetDockBtn = MakeActionPill("Reset dock position", out _resetDockText, () => DockResetRequested?.Invoke());
        _resetDockBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_dockGhostToggle.Root, 0);
        Grid.SetColumn(_resetDockBtn, 1);
        dockGhostRow.Children.Add(_dockGhostToggle.Root);
        dockGhostRow.Children.Add(_resetDockBtn);
        behaviorStack.Children.Add(dockGhostRow);

        behaviorStack.Children.Add(_whisperCompToggle.Root);

        behaviorSection.Child = behaviorStack;
        body.Children.Add(behaviorSection);

        // -- Section C: Per-App Ignore List --
        var excludeSection = MakeSectionCard(new Thickness(0, 0, 0, 4), new Thickness(16, 14, 16, 14));
        var excludeStack = new StackPanel();
        excludeStack.Children.Add(MakeSectionHeader(
            "Paused Apps (Terminals & IDEs)",
            "qtype stays out of the way in these apps so Tab belongs to your IDE or shell. Click × to re-enable."));

        _lastAppBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 9, 0, 8),
        };
        var lastAppGrid = new Grid();
        lastAppGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lastAppGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _lastAppLabel = new TextBlock
        {
            Text = "Last active app: none yet",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _toggleLastAppBtn = MakeActionPill("Ignore app", out _toggleLastAppBtnText, ToggleLastActiveAppExclusion);
        _toggleLastAppBtn.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_lastAppLabel, 0);
        Grid.SetColumn(_toggleLastAppBtn, 1);
        lastAppGrid.Children.Add(_lastAppLabel);
        lastAppGrid.Children.Add(_toggleLastAppBtn);
        _lastAppBar.Child = lastAppGrid;
        excludeStack.Children.Add(_lastAppBar);

        var addRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _addAppWrap = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 6, 0),
        };
        _addAppBox = new WpfTextBox
        {
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _addAppBox.KeyDown += (_, e) =>
        {
            if (e.Key == WpfKey.Enter)
            {
                e.Handled = true;
                AddExcludedAppFromInput();
            }
        };
        _addAppWrap.Child = _addAppBox;

        _addAppBtn = MakeActionPill("Add process", out _addAppBtnText, AddExcludedAppFromInput);
        _addAppBtn.Margin = new Thickness(0, 0, 6, 0);
        _resetExcludesBtn = MakeActionPill("Reset defaults", out _resetExcludesText, ResetDefaultExcludes);

        Grid.SetColumn(_addAppWrap, 0);
        Grid.SetColumn(_addAppBtn, 1);
        Grid.SetColumn(_resetExcludesBtn, 2);
        addRow.Children.Add(_addAppWrap);
        addRow.Children.Add(_addAppBtn);
        addRow.Children.Add(_resetExcludesBtn);
        excludeStack.Children.Add(addRow);

        _excludedChipsPanel = new WrapPanel();
        excludeStack.Children.Add(_excludedChipsPanel);

        excludeSection.Child = excludeStack;
        body.Children.Add(excludeSection);

        // Quick emojis section (Alt+M)
        var emojiSection = MakeSectionCard(new Thickness(18, 6, 18, 12), new Thickness(16, 13, 16, 14));
        var emojiStack = new StackPanel();
        emojiStack.Children.Add(MakeSectionHeader(
            "Quick Emojis (Alt+M)",
            "Press Alt+M anywhere to show these emojis. Keep holding Alt and tap 1..8 repeatedly for multiples, or use Tab / click."));

        var emojiRow = new Grid();
        emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _emojiInputWrap = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 8, 0),
        };
        _emojiInputBox = new WpfTextBox
        {
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 15,
            FontFamily = new MediaFontFamily("Segoe UI Emoji, Segoe UI Variable Text, Segoe UI"),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _emojiInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == WpfKey.Enter)
            {
                e.Handled = true;
                SaveQuickEmojisFromInput();
            }
        };
        _emojiInputWrap.Child = _emojiInputBox;

        _saveEmojisBtn = MakeActionPill("Save", out _saveEmojisText, SaveQuickEmojisFromInput);
        _saveEmojisBtn.Margin = new Thickness(0, 0, 6, 0);
        _resetEmojisBtn = MakeActionPill("Reset defaults", out _resetEmojisText, ResetDefaultQuickEmojis);

        Grid.SetColumn(_emojiInputWrap, 0);
        Grid.SetColumn(_saveEmojisBtn, 1);
        Grid.SetColumn(_resetEmojisBtn, 2);
        emojiRow.Children.Add(_emojiInputWrap);
        emojiRow.Children.Add(_saveEmojisBtn);
        emojiRow.Children.Add(_resetEmojisBtn);
        emojiStack.Children.Add(emojiRow);

        _emojiPreviewPanel = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        emojiStack.Children.Add(_emojiPreviewPanel);

        emojiSection.Child = emojiStack;
        body.Children.Add(emojiSection);

        scroll.Content = body;
        Grid.SetRow(scroll, 1);
        _rootGrid.Children.Add(scroll);

        // ---------------- 3. Footer Bar ----------------
        var footerBorder = MakeSectionCard(new Thickness(18, 4, 18, 14), new Thickness(14, 10, 14, 10));
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _shortcutsHint = new TextBlock
        {
            Text = "Tab accept · Alt+2..8 pick · Alt+M emojis · Esc close · Ctrl+Shift+M mode · Ctrl+Shift+Space pause",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 10, 0),
        };

        var footerBtns = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _openDataBtn = MakeActionPill("Data folder", out _openDataText, () => OpenDataFolderRequested?.Invoke());
        _openDataBtn.Margin = new Thickness(0, 0, 6, 0);
        _reloadBtn = MakeActionPill("Reload models", out _reloadText, () => ReloadPersonalRequested?.Invoke());
        _reloadBtn.Margin = new Thickness(0, 0, 6, 0);
        _quitBtn = MakeActionPill("Quit qtype", out _quitText, () => QuitAppRequested?.Invoke());

        footerBtns.Children.Add(_openDataBtn);
        footerBtns.Children.Add(_reloadBtn);
        footerBtns.Children.Add(_quitBtn);

        Grid.SetColumn(_shortcutsHint, 0);
        Grid.SetColumn(footerBtns, 1);
        footerGrid.Children.Add(_shortcutsHint);
        footerGrid.Children.Add(footerBtns);
        footerBorder.Child = footerGrid;
        Grid.SetRow(footerBorder, 2);
        _rootGrid.Children.Add(footerBorder);

        Content = _rootGrid;

        _coordinator.EngineStatusChanged += status => _engineSubText.Text = $"Engine: {status}";
        _coordinator.PauseChanged += _ => RefreshStatusBanner();
        _coordinator.TargetAppStatusChanged += (_, _) => RefreshLastAppBar();

        ApplyPalette(palette);
        SyncFromSettings();
    }

    public void ShowAndFocus()
    {
        SyncFromSettings();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    public void AllowCloseAndShutdown()
    {
        _allowRealClose = true;
        Close();
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        Win32Interop.ApplyDarkTitleBar(_hwnd, palette.IsDark);

        _canvasBg = Freeze(palette.IsDark
            ? MediaColor.FromRgb(0x0D, 0x0E, 0x12)
            : MediaColor.FromRgb(0xED, 0xEE, 0xF3));
        _cardBg = Freeze(palette.IsDark
            ? MediaColor.FromRgb(0x15, 0x17, 0x1E)
            : MediaColor.FromRgb(0xFA, 0xFB, 0xFD));
        _inputBg = Freeze(palette.IsDark
            ? MediaColor.FromRgb(0x0F, 0x11, 0x17)
            : MediaColor.FromRgb(0xF1, 0xF3, 0xF8));

        Background = _canvasBg;
        _rootGrid.Background = _canvasBg;

        foreach (var card in _sectionCards)
        {
            card.Background = _cardBg;
            card.BorderBrush = palette.BorderBrush;
        }

        _titleText.Foreground = palette.TextStrongBrush;
        _engineSubText.Foreground = palette.TextMutedBrush;
        _shortcutsHint.Foreground = palette.TextMutedBrush;

        foreach (var h in _sectionHeaders) h.Foreground = palette.TextStrongBrush;
        foreach (var m in _mutedLabels) m.Foreground = palette.TextMutedBrush;

        _playgroundWrap.Background = _inputBg;
        _playgroundWrap.BorderBrush = palette.BorderBrush;
        _playgroundBox.Foreground = palette.TextStrongBrush;
        _playgroundBox.CaretBrush = palette.AccentBrush;
        _playgroundHint.Foreground = palette.TextMutedBrush;

        _lastAppBar.Background = _inputBg;
        _lastAppLabel.Foreground = palette.TextBrush;

        _addAppWrap.Background = _inputBg;
        _addAppWrap.BorderBrush = palette.BorderBrush;
        _addAppBox.Foreground = palette.TextStrongBrush;
        _addAppBox.CaretBrush = palette.AccentBrush;

        _emojiInputWrap.Background = _inputBg;
        _emojiInputWrap.BorderBrush = palette.BorderBrush;
        _emojiInputBox.Foreground = palette.TextStrongBrush;
        _emojiInputBox.CaretBrush = palette.AccentBrush;

        foreach (var tr in _toggleRows) tr.ApplyPalette(palette);

        StyleActionPill(_pauseBtn, _pauseBtnText);
        StyleActionPill(_clearPlaygroundBtn, _clearPlaygroundText);
        StyleActionPill(_resetDockBtn, _resetDockText);
        StyleActionPill(_toggleLastAppBtn, _toggleLastAppBtnText);
        StyleActionPill(_addAppBtn, _addAppBtnText);
        StyleActionPill(_resetExcludesBtn, _resetExcludesText);
        StyleActionPill(_saveEmojisBtn, _saveEmojisText);
        StyleActionPill(_resetEmojisBtn, _resetEmojisText);
        StyleActionPill(_openDataBtn, _openDataText);
        StyleActionPill(_reloadBtn, _reloadText);
        StyleActionPill(_quitBtn, _quitText, danger: true);

        SyncFromSettings();
    }

    public void SyncFromSettings()
    {
        RefreshStatusBanner();
        RefreshModeCards();
        RefreshSegmentedButtons();
        _smartSpaceToggle.SetValue(_settings.SmartAutoSpaceSnap, notify: false);
        _autoFixToggle.SetValue(_settings.AutoFixOnSpace, notify: false);
        _dockTopToggle.SetValue(_settings.DockTopEdge, notify: false);
        _dockGhostToggle.SetValue(_settings.DockGhostIdle, notify: false);
        _whisperCompToggle.SetValue(_settings.WhisperCompletions, notify: false);
        RefreshLastAppBar();
        RebuildExcludedChips();
        _settings.EnsureInitialized();
        if (!_emojiInputBox.IsKeyboardFocused)
            _emojiInputBox.Text = string.Join(" ", _settings.QuickEmojis!);
        RebuildEmojiPreview();
    }

    private void RebuildEmojiPreview()
    {
        _emojiPreviewPanel.Children.Clear();
        _settings.EnsureInitialized();
        var list = _settings.QuickEmojis!;
        for (int i = 0; i < list.Count; i++)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = _inputBg,
                BorderBrush = _palette.BorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3, 7, 3),
                Margin = new Thickness(0, 0, 6, 4),
            };
            var row = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(new TextBlock
            {
                Text = i == 0 ? "Tab" : $"Alt+{i + 1}",
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                Foreground = _palette.TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0),
            });
            row.Children.Add(TwemojiRenderer.CreateVisual(list[i], sizeDip: 18, _palette.TextStrongBrush));
            chip.Child = row;
            _emojiPreviewPanel.Children.Add(chip);
        }
    }

    private void SaveQuickEmojisFromInput()
    {
        _settings.QuickEmojis = AppSettings.ParseQuickEmojis(_emojiInputBox.Text);
        _settings.Save();
        _emojiInputBox.Text = string.Join(" ", _settings.QuickEmojis);
        RebuildEmojiPreview();
        QuickEmojisChanged?.Invoke();
    }

    private void ResetDefaultQuickEmojis()
    {
        _settings.QuickEmojis = [.. AppSettings.DefaultQuickEmojis];
        _settings.Save();
        _emojiInputBox.Text = string.Join(" ", _settings.QuickEmojis);
        RebuildEmojiPreview();
        QuickEmojisChanged?.Invoke();
    }

    private void RefreshStatusBanner()
    {
        if (_coordinator.IsPaused)
        {
            _statusPill.Background = _palette.KeyBadgeBgBrush;
            _statusDot.Background = _palette.TextMutedBrush;
            _statusText.Foreground = _palette.TextMutedBrush;
            _statusText.Text = "Paused globally";
            _pauseBtnText.Text = "Resume";
        }
        else
        {
            _statusPill.Background = Freeze(MediaColor.FromArgb(0x24, _palette.OkColor.R, _palette.OkColor.G, _palette.OkColor.B));
            _statusDot.Background = _palette.OkBrush;
            _statusText.Foreground = _palette.OkBrush;
            _statusText.Text = "Active";
            _pauseBtnText.Text = "Pause";
        }
    }

    private void RefreshModeCards()
    {
        foreach (var (mode, entry) in _modeCards)
        {
            bool active = mode == _settings.Mode;
            var dc = Program.ModeAccent(mode);
            var mc = MediaColor.FromRgb(dc.R, dc.G, dc.B);

            entry.Card.Background = active
                ? Freeze(MediaColor.FromArgb(_palette.IsDark ? (byte)0x26 : (byte)0x18, mc.R, mc.G, mc.B))
                : _inputBg;
            entry.Card.BorderBrush = active
                ? Freeze(MediaColor.FromArgb(0xAA, mc.R, mc.G, mc.B))
                : _palette.BorderBrush;
            entry.Title.Foreground = active ? _palette.TextStrongBrush : _palette.TextBrush;
            entry.Desc.Foreground = _palette.TextMutedBrush;
            entry.Dot.Background = active ? Freeze(mc) : _palette.TextMutedBrush;
            entry.Dot.Opacity = active ? 1.0 : 0.4;
        }
    }

    private void RefreshSegmentedButtons()
    {
        foreach (var (pref, entry) in _themeBtns)
        {
            bool active = pref == _settings.Theme;
            entry.Btn.Background = active ? _palette.AccentTintBrush : _inputBg;
            entry.Btn.BorderBrush = active ? _palette.AccentBorderBrush : _palette.BorderBrush;
            entry.Label.Foreground = active ? _palette.TextStrongBrush : _palette.TextMutedBrush;
            entry.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        foreach (var (glass, entry) in _glassBtns)
        {
            bool active = glass == _settings.Glass;
            entry.Btn.Background = active ? _palette.AccentTintBrush : _inputBg;
            entry.Btn.BorderBrush = active ? _palette.AccentBorderBrush : _palette.BorderBrush;
            entry.Label.Foreground = active ? _palette.TextStrongBrush : _palette.TextMutedBrush;
            entry.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshLastAppBar()
    {
        string proc = _coordinator.LastTargetProcess;
        if (string.IsNullOrEmpty(proc))
        {
            _lastAppLabel.Text = "Last active app: switch to another window and type to detect it";
            _toggleLastAppBtn.Visibility = Visibility.Collapsed;
            return;
        }

        bool excluded = _coordinator.IsProcessExcluded(proc);
        _lastAppLabel.Text = excluded
            ? $"Last active app: {proc} (currently paused)"
            : $"Last active app: {proc} (active)";
        _toggleLastAppBtnText.Text = excluded ? $"Re-enable in {proc}" : $"Pause in {proc}";
        _toggleLastAppBtn.Visibility = Visibility.Visible;
    }

    private void ToggleLastActiveAppExclusion()
    {
        string proc = AppSettings.NormalizeProcessName(_coordinator.LastTargetProcess);
        if (string.IsNullOrEmpty(proc)) return;

        _settings.EnsureInitialized();
        var list = _settings.ExcludedProcesses!;
        int existing = list.FindIndex(x => x.Equals(proc, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) list.RemoveAt(existing);
        else list.Add(proc);

        _settings.Save();
        ExcludedAppsChanged?.Invoke();
        RefreshLastAppBar();
        RebuildExcludedChips();
    }

    private void AddExcludedAppFromInput()
    {
        string norm = AppSettings.NormalizeProcessName(_addAppBox.Text);
        _addAppBox.Clear();
        if (string.IsNullOrEmpty(norm) ||
            norm.Equals("qtype", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("PhonekeebDesktop", StringComparison.OrdinalIgnoreCase))
            return;

        _settings.EnsureInitialized();
        var list = _settings.ExcludedProcesses!;
        if (!list.Any(x => x.Equals(norm, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(norm);
            _settings.Save();
            ExcludedAppsChanged?.Invoke();
            RefreshLastAppBar();
            RebuildExcludedChips();
        }
    }

    private void ResetDefaultExcludes()
    {
        _settings.ExcludedProcesses = [.. AppSettings.DefaultExcludedProcesses];
        _settings.Save();
        ExcludedAppsChanged?.Invoke();
        RefreshLastAppBar();
        RebuildExcludedChips();
    }

    private void RebuildExcludedChips()
    {
        _excludedChipsPanel.Children.Clear();
        _settings.EnsureInitialized();

        foreach (string appName in _settings.ExcludedProcesses!)
        {
            string captured = appName;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(999),
                Background = _inputBg,
                BorderBrush = _palette.BorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = WpfCursors.Hand,
                ToolTip = $"Click to re-enable qtype in {captured}",
            };

            var row = new StackPanel { Orientation = WpfOrientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = captured,
                FontSize = 11.5,
                Foreground = _palette.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = " ×",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _palette.TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            chip.Child = row;

            chip.MouseEnter += (_, _) => chip.Background = _palette.HoverBrush;
            chip.MouseLeave += (_, _) => chip.Background = _inputBg;
            chip.MouseLeftButtonUp += (_, _) =>
            {
                _settings.ExcludedProcesses!.RemoveAll(x => x.Equals(captured, StringComparison.OrdinalIgnoreCase));
                _settings.Save();
                ExcludedAppsChanged?.Invoke();
                RefreshLastAppBar();
                RebuildExcludedChips();
            };

            _excludedChipsPanel.Children.Add(chip);
        }
    }

    private Border MakeSectionCard(Thickness margin, Thickness padding)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Margin = margin,
            Padding = padding,
        };
        _sectionCards.Add(card);
        return card;
    }

    private StackPanel MakeSectionHeader(string title, string subtitle)
    {
        var sp = new StackPanel();
        var h = new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
        };
        var sub = new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            Margin = new Thickness(0, 1, 0, 0),
        };
        _sectionHeaders.Add(h);
        _mutedLabels.Add(sub);
        sp.Children.Add(h);
        sp.Children.Add(sub);
        return sp;
    }

    private TextBlock MakeMutedLabel(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _mutedLabels.Add(tb);
        return tb;
    }

    private Border MakeModeCard(OverlayMode mode, string title, string desc)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(4),
            Cursor = WpfCursors.Hand,
        };

        var stack = new StackPanel();
        var topRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        var t = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        topRow.Children.Add(dot);
        topRow.Children.Add(t);

        var d = new TextBlock
        {
            Text = desc,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(15, 2, 0, 0),
        };

        stack.Children.Add(topRow);
        stack.Children.Add(d);
        card.Child = stack;

        card.MouseLeftButtonUp += (_, _) =>
        {
            ModeRequested?.Invoke(mode);
            RefreshModeCards();
        };

        _modeCards[mode] = (card, t, d, dot);
        return card;
    }

    private Border MakeThemeButton(ThemePreference pref, string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var btn = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = WpfCursors.Hand,
            Child = label,
        };
        btn.MouseLeftButtonUp += (_, _) =>
        {
            AppearanceRequested?.Invoke(pref, _settings.Glass);
            RefreshSegmentedButtons();
        };
        _themeBtns[pref] = (btn, label);
        return btn;
    }

    private Border MakeGlassButton(GlassLevel glass, string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var btn = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = WpfCursors.Hand,
            Child = label,
        };
        btn.MouseLeftButtonUp += (_, _) =>
        {
            AppearanceRequested?.Invoke(_settings.Theme, glass);
            RefreshSegmentedButtons();
        };
        _glassBtns[glass] = (btn, label);
        return btn;
    }

    private ToggleRow MakeToggleRow(string label, bool initial, Action<bool> onChanged)
    {
        var row = new ToggleRow(label, initial, onChanged);
        _toggleRows.Add(row);
        return row;
    }

    private Border MakeActionPill(string text, out TextBlock label, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label = tb;
        var border = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            Cursor = WpfCursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb,
        };
        border.MouseEnter += (_, _) => border.Background = _palette.HoverBrush;
        border.MouseLeave += (_, _) => border.Background = _inputBg;
        border.MouseLeftButtonUp += (_, _) => onClick();
        return border;
    }

    private void StyleActionPill(Border btn, TextBlock txt, bool danger = false)
    {
        btn.Background = _inputBg;
        btn.BorderBrush = _palette.BorderBrush;
        txt.Foreground = danger ? _palette.TypoBrush : _palette.TextBrush;
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private sealed class ToggleRow
    {
        private bool _value;
        private ThemePalette? _palette;
        private readonly Action<bool> _onChanged;
        private readonly Border _switchTrack;
        private readonly Border _switchThumb;
        private readonly TextBlock _label;

        public Grid Root { get; }

        public ToggleRow(string text, bool initial, Action<bool> onChanged)
        {
            _value = initial;
            _onChanged = onChanged;

            Root = new Grid
            {
                Margin = new Thickness(0, 4, 0, 4),
                Cursor = WpfCursors.Hand,
                Background = MediaBrushes.Transparent,
            };
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _switchTrack = new Border
            {
                Width = 34,
                Height = 19,
                CornerRadius = new CornerRadius(9.5),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _switchThumb = new Border
            {
                Width = 13,
                Height = 13,
                CornerRadius = new CornerRadius(6.5),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _switchTrack.Child = _switchThumb;

            _label = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };

            Grid.SetColumn(_switchTrack, 0);
            Grid.SetColumn(_label, 1);
            Root.Children.Add(_switchTrack);
            Root.Children.Add(_label);

            Root.MouseLeftButtonUp += (_, _) => SetValue(!_value, notify: true);
        }

        public void SetValue(bool next, bool notify)
        {
            _value = next;
            UpdateVisual();
            if (notify) _onChanged(_value);
        }

        public void ApplyPalette(ThemePalette palette)
        {
            _palette = palette;
            _label.Foreground = palette.TextBrush;
            UpdateVisual();
        }

        private void UpdateVisual()
        {
            if (_palette is null) return;
            _switchThumb.HorizontalAlignment = _value ? WpfHorizontalAlignment.Right : WpfHorizontalAlignment.Left;
            _switchTrack.Background = _value ? _palette.AccentTintBrush : _palette.KeyBadgeBgBrush;
            _switchTrack.BorderBrush = _value ? _palette.AccentBorderBrush : _palette.BorderBrush;
            _switchThumb.Background = _value ? _palette.AccentBrush : _palette.TextMutedBrush;
        }
    }
}
