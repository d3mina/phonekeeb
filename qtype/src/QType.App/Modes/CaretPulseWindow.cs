using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using QType.WinCore;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace QType.App.Modes;

// Prototype 4 pure click-through peripheral visual cue.
// Flashes a subtle warm amber underline/halo right under the just-committed unknown word
// for ~440 ms without stealing focus, intercepting clicks, or taking over Tab/Esc.
internal sealed class CaretPulseWindow : Window
{
    private IntPtr _hwnd;
    private ThemePalette _palette;
    private readonly Border _pulseBar;
    private readonly ScaleTransform _scaleTransform;
    private readonly DispatcherTimer _hideTimer;

    public CaretPulseWindow(ThemePalette palette)
    {
        _palette = palette;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = MediaBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 86;
        Height = 32;
        Opacity = 0;

        _scaleTransform = new ScaleTransform(0.75, 0.85);
        _pulseBar = new Border
        {
            Width = 54,
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = _scaleTransform,
        };

        Content = new Grid { Children = { _pulseBar } };

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(460) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Opacity = 0;
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyNoActivateOverlayStyles(_hwnd);
            Win32Interop.SetClickThrough(_hwnd, true);
        };

        ApplyPalette(palette);
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        MediaColor c = palette.TypoColor;
        _pulseBar.Background = new SolidColorBrush(c);
        _pulseBar.Effect = new DropShadowEffect
        {
            Color = c,
            BlurRadius = 14,
            ShadowDepth = 0,
            Opacity = 0.85,
        };
    }

    public void TriggerPulse(CaretProbeResult? probe)
    {
        if (!IsVisible) Show();
        if (_hwnd != IntPtr.Zero)
            Win32Interop.SetClickThrough(_hwnd, true);

        PositionAtWordBeforeCaret(probe);

        _hideTimer.Stop();

        var opacityAnim = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(440)),
        };
        opacityAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55))));
        opacityAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(440)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });

        var scaleAnim = new DoubleAnimation(0.65, 1.18, new Duration(TimeSpan.FromMilliseconds(420)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
        _scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);

        _hideTimer.Start();
    }

    private void PositionAtWordBeforeCaret(CaretProbeResult? probe)
    {
        if (probe is { HasCaret: true })
        {
            var (scaleX, scaleY) = Win32Interop.GetDpiScaleForPhysicalPoint((int)probe.CaretXpx, (int)probe.CaretYpx);
            double caretX = probe.CaretXpx / scaleX;
            double caretY = probe.CaretYpx / scaleY;
            double caretH = Math.Max(16, probe.CaretHeightPx / scaleY);

            // Sit slightly left of the current caret, right beneath the word just spaced past.
            Left = caretX - 58;
            Top = caretY + caretH - 12;
        }
        else
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - Width) / 2.0;
            Top = wa.Bottom - Height - 28;
        }
    }
}
