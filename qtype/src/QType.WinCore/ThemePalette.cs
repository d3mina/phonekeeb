using Microsoft.Win32;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.SolidColorBrush;

namespace QType.WinCore;

public enum ThemePreference
{
    Auto,
    Dark,
    Light,
}

public enum GlassLevel
{
    Glass74,
    Frosted86,
    Crisp94,
    Solid100,
}

// Verified Linear/Raycast Dark and Apple/Linear Light palettes with crisp neutral
// surface stepping and configurable frosted transparency (no colored-glass cast).
public sealed class ThemePalette
{
    public bool IsDark { get; }
    public byte SurfaceAlpha { get; }

    public MediaColor SurfaceColor { get; }
    public MediaColor ElevatedColor { get; }
    public MediaColor HoverColor { get; }
    public MediaColor BorderColor { get; }
    public MediaColor SpecularTopColor { get; }

    public MediaColor TextStrongColor { get; }
    public MediaColor TextColor { get; }
    public MediaColor TextMutedColor { get; }

    public MediaColor AccentColor { get; }
    public MediaColor AccentTintColor { get; }
    public MediaColor AccentBorderColor { get; }

    public MediaColor TypoColor { get; }
    public MediaColor TypoTintColor { get; }
    public MediaColor TypoBorderColor { get; }

    public MediaColor DiacriticColor { get; }
    public MediaColor DiacriticTintColor { get; }
    public MediaColor DiacriticBorderColor { get; }

    public MediaColor CompletionColor { get; }
    public MediaColor CompletionTintColor { get; }

    public MediaColor OkColor { get; }
    public MediaColor KeyBadgeBgColor { get; }
    public MediaColor KeyBadgeBorderColor { get; }
    public MediaColor DividerColor { get; }
    public MediaColor ShadowColor { get; }

    public MediaBrush SurfaceBrush => Freeze(SurfaceColor);
    public MediaBrush ElevatedBrush => Freeze(ElevatedColor);
    public MediaBrush HoverBrush => Freeze(HoverColor);
    public MediaBrush BorderBrush => Freeze(BorderColor);
    public MediaBrush SpecularTopBrush => Freeze(SpecularTopColor);
    public MediaBrush TextStrongBrush => Freeze(TextStrongColor);
    public MediaBrush TextBrush => Freeze(TextColor);
    public MediaBrush TextMutedBrush => Freeze(TextMutedColor);
    public MediaBrush AccentBrush => Freeze(AccentColor);
    public MediaBrush AccentTintBrush => Freeze(AccentTintColor);
    public MediaBrush AccentBorderBrush => Freeze(AccentBorderColor);
    public MediaBrush TypoBrush => Freeze(TypoColor);
    public MediaBrush TypoTintBrush => Freeze(TypoTintColor);
    public MediaBrush TypoBorderBrush => Freeze(TypoBorderColor);
    public MediaBrush DiacriticBrush => Freeze(DiacriticColor);
    public MediaBrush DiacriticTintBrush => Freeze(DiacriticTintColor);
    public MediaBrush DiacriticBorderBrush => Freeze(DiacriticBorderColor);
    public MediaBrush CompletionBrush => Freeze(CompletionColor);
    public MediaBrush CompletionTintBrush => Freeze(CompletionTintColor);
    public MediaBrush OkBrush => Freeze(OkColor);
    public MediaBrush KeyBadgeBgBrush => Freeze(KeyBadgeBgColor);
    public MediaBrush KeyBadgeBorderBrush => Freeze(KeyBadgeBorderColor);
    public MediaBrush DividerBrush => Freeze(DividerColor);

    private ThemePalette(bool isDark, GlassLevel glass)
    {
        IsDark = isDark;
        SurfaceAlpha = glass switch
        {
            GlassLevel.Glass74 => (byte)(isDark ? 190 : 200),
            GlassLevel.Frosted86 => (byte)(isDark ? 222 : 230),
            GlassLevel.Crisp94 => (byte)(isDark ? 242 : 244),
            _ => 255,
        };

        if (isDark)
        {
            // Linear / Raycast neutral charcoal surfaces with high-contrast silver/white ink.
            SurfaceColor = MediaColor.FromArgb(SurfaceAlpha, 0x12, 0x13, 0x18);
            ElevatedColor = MediaColor.FromArgb((byte)Math.Min(255, SurfaceAlpha + 10), 0x1B, 0x1D, 0x25);
            HoverColor = MediaColor.FromArgb(0xE8, 0x25, 0x28, 0x33);
            BorderColor = MediaColor.FromArgb(0x26, 0xFF, 0xFF, 0xFF);
            SpecularTopColor = MediaColor.FromArgb(0x16, 0xFF, 0xFF, 0xFF);

            TextStrongColor = MediaColor.FromRgb(0xF7, 0xF8, 0xFA);
            TextColor = MediaColor.FromRgb(0xDC, 0xE0, 0xE8);
            TextMutedColor = MediaColor.FromRgb(0x8E, 0x95, 0xA5);

            AccentColor = MediaColor.FromRgb(0x7C, 0x8C, 0xFF);
            AccentTintColor = MediaColor.FromArgb(0x3B, 0x5E, 0x6A, 0xD2);
            AccentBorderColor = MediaColor.FromArgb(0x75, 0x7C, 0x8C, 0xFF);

            TypoColor = MediaColor.FromRgb(0xFF, 0xB7, 0x4D);
            TypoTintColor = MediaColor.FromArgb(0x36, 0xF5, 0x9E, 0x0B);
            TypoBorderColor = MediaColor.FromArgb(0x7A, 0xFF, 0xB7, 0x4D);

            DiacriticColor = MediaColor.FromRgb(0x56, 0xCC, 0xF2);
            DiacriticTintColor = MediaColor.FromArgb(0x30, 0x38, 0xBD, 0xF8);
            DiacriticBorderColor = MediaColor.FromArgb(0x6E, 0x56, 0xCC, 0xF2);

            CompletionColor = MediaColor.FromRgb(0xB3, 0x9D, 0xFF);
            CompletionTintColor = MediaColor.FromArgb(0x2E, 0x8B, 0x5C, 0xF6);

            OkColor = MediaColor.FromRgb(0x4A, 0xDE, 0x80);
            KeyBadgeBgColor = MediaColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF);
            KeyBadgeBorderColor = MediaColor.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
            DividerColor = MediaColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF);
            ShadowColor = MediaColor.FromRgb(0x00, 0x00, 0x00);
        }
        else
        {
            // Apple / Linear frosted alabaster with deep neutral ink.
            SurfaceColor = MediaColor.FromArgb(SurfaceAlpha, 0xF8, 0xF9, 0xFC);
            ElevatedColor = MediaColor.FromArgb((byte)Math.Min(255, SurfaceAlpha + 8), 0xEF, 0xF1, 0xF6);
            HoverColor = MediaColor.FromArgb(0xF0, 0xE5, 0xE8, 0xF2);
            BorderColor = MediaColor.FromArgb(0x20, 0x10, 0x18, 0x28);
            SpecularTopColor = MediaColor.FromArgb(0x90, 0xFF, 0xFF, 0xFF);

            TextStrongColor = MediaColor.FromRgb(0x11, 0x13, 0x18);
            TextColor = MediaColor.FromRgb(0x24, 0x28, 0x32);
            TextMutedColor = MediaColor.FromRgb(0x64, 0x6A, 0x78);

            AccentColor = MediaColor.FromRgb(0x42, 0x52, 0xD1);
            AccentTintColor = MediaColor.FromArgb(0x22, 0x42, 0x52, 0xD1);
            AccentBorderColor = MediaColor.FromArgb(0x5A, 0x42, 0x52, 0xD1);

            TypoColor = MediaColor.FromRgb(0xB8, 0x5D, 0x00);
            TypoTintColor = MediaColor.FromArgb(0x24, 0xF5, 0x9E, 0x0B);
            TypoBorderColor = MediaColor.FromArgb(0x68, 0xD9, 0x77, 0x06);

            DiacriticColor = MediaColor.FromRgb(0x03, 0x69, 0xA1);
            DiacriticTintColor = MediaColor.FromArgb(0x20, 0x02, 0x84, 0xC7);
            DiacriticBorderColor = MediaColor.FromArgb(0x5C, 0x02, 0x84, 0xC7);

            CompletionColor = MediaColor.FromRgb(0x6D, 0x28, 0xD9);
            CompletionTintColor = MediaColor.FromArgb(0x1E, 0x7C, 0x3A, 0xED);

            OkColor = MediaColor.FromRgb(0x16, 0x80, 0x43);
            KeyBadgeBgColor = MediaColor.FromArgb(0x10, 0x10, 0x18, 0x28);
            KeyBadgeBorderColor = MediaColor.FromArgb(0x1E, 0x10, 0x18, 0x28);
            DividerColor = MediaColor.FromArgb(0x16, 0x10, 0x18, 0x28);
            ShadowColor = MediaColor.FromRgb(0x0F, 0x17, 0x2A);
        }
    }

    public static ThemePalette Create(ThemePreference pref, GlassLevel glass)
    {
        bool isDark = pref switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => DetectWindowsDarkMode(),
        };
        return new ThemePalette(isDark, glass);
    }

    public static bool DetectWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch
        {
            // Default to Dark when registry key is unavailable.
        }
        return true;
    }

    private static MediaBrush Freeze(MediaColor c)
    {
        var b = new MediaBrush(c);
        b.Freeze();
        return b;
    }
}
