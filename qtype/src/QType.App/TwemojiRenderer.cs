using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaBrush = System.Windows.Media.Brush;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfImage = System.Windows.Controls.Image;

namespace QType.App;

// Renders full-color Twemoji 72x72 PNG bitmaps in WPF overlays (avoiding Windows'
// monochrome TextBlock glyph rendering and Segoe UI Emoji styling).
// The 8 default quick emojis are embedded directly in the assembly for instant offline
// rendering; any custom emojis configured in Settings are fetched once from the pinned
// jdecked/twemoji CDN release (matching urza/yap) and cached under %LocalAppData%\qtype\twemoji.
internal static class TwemojiRenderer
{
    private const string TwemojiPngBase = "https://cdn.jsdelivr.net/gh/jdecked/twemoji@17.0.3/assets/72x72";
    private const string ResourcePrefix = "QType.App.Assets.Twemoji.";

    private static readonly Assembly AppAssembly = typeof(TwemojiRenderer).Assembly;
    private static readonly ConcurrentDictionary<string, BitmapSource?> MemoryCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<BitmapSource?>> InFlight = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(6),
    };

    private static string CacheDir
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string baseDir = !string.IsNullOrEmpty(appData)
                ? Path.Combine(appData, "qtype")
                : AppContext.BaseDirectory;
            return Path.Combine(baseDir, "twemoji");
        }
    }

    // Matches Twemoji / urza/yap naming: lowercase hex codepoints joined by '-',
    // dropping U+FE0F unless the sequence contains a ZWJ (U+200D).
    public static string ToTwemojiKey(string emoji)
    {
        if (string.IsNullOrWhiteSpace(emoji)) return "";

        bool hasZwj = false;
        foreach (Rune r in emoji.EnumerateRunes())
        {
            if (r.Value == 0x200D)
            {
                hasZwj = true;
                break;
            }
        }

        var parts = new List<string>(4);
        foreach (Rune r in emoji.EnumerateRunes())
        {
            if (!hasZwj && r.Value == 0xFE0F) continue;
            parts.Add(r.Value.ToString("x"));
        }
        return string.Join('-', parts);
    }

    public static void Prewarm(IEnumerable<string> emojis)
    {
        foreach (string emoji in emojis)
        {
            string key = ToTwemojiKey(emoji);
            if (key.Length == 0) continue;
            if (TryGetImmediate(key) is null)
                _ = FetchAndCacheAsync(key);
        }
    }

    public static UIElement CreateVisual(string emoji, double sizeDip, MediaBrush fallbackForeground)
    {
        string key = ToTwemojiKey(emoji);
        if (key.Length > 0 && TryGetImmediate(key) is { } bmp)
            return BuildImage(bmp, sizeDip);

        var host = new Grid
        {
            Width = sizeDip,
            Height = sizeDip,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        };
        host.Children.Add(new TextBlock
        {
            Text = emoji,
            FontSize = Math.Max(12, sizeDip * 0.82),
            FontFamily = new MediaFontFamily("Segoe UI Emoji, Segoe UI Variable Text, Segoe UI"),
            Foreground = fallbackForeground,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
        });

        if (key.Length > 0)
        {
            var dispatcher = host.Dispatcher;
            _ = FetchAndCacheAsync(key).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result is { } loaded)
                {
                    dispatcher.BeginInvoke(() =>
                    {
                        host.Children.Clear();
                        host.Children.Add(BuildImage(loaded, sizeDip));
                    });
                }
            }, TaskScheduler.Default);
        }

        return host;
    }

    private static WpfImage BuildImage(BitmapSource source, double sizeDip)
    {
        var img = new WpfImage
        {
            Source = source,
            Width = sizeDip,
            Height = sizeDip,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            SnapsToDevicePixels = true,
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    private static BitmapSource? TryGetImmediate(string key)
    {
        if (MemoryCache.TryGetValue(key, out var cached))
            return cached;

        // 1. Embedded Twemoji PNG (instant, offline).
        using (Stream? res = AppAssembly.GetManifestResourceStream($"{ResourcePrefix}{key}.png"))
        {
            if (res is not null)
            {
                var bmp = DecodeFrozen(res);
                if (bmp is not null)
                {
                    MemoryCache[key] = bmp;
                    return bmp;
                }
            }
        }

        // 2. Local disk cache (%LocalAppData%\qtype\twemoji\{key}.png).
        try
        {
            string diskPath = Path.Combine(CacheDir, $"{key}.png");
            if (File.Exists(diskPath))
            {
                using var fs = File.OpenRead(diskPath);
                var bmp = DecodeFrozen(fs);
                if (bmp is not null)
                {
                    MemoryCache[key] = bmp;
                    return bmp;
                }
            }
        }
        catch
        {
            // Ignore transient disk cache read errors.
        }

        return null;
    }

    private static Task<BitmapSource?> FetchAndCacheAsync(string key)
    {
        return InFlight.GetOrAdd(key, static async k =>
        {
            try
            {
                string url = $"{TwemojiPngBase}/{k}.png";
                byte[] bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                if (bytes.Length < 16 || bytes[0] != 0x89 || bytes[1] != 0x50)
                    return null;

                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = DecodeFrozen(ms);
                if (bmp is null) return null;

                MemoryCache[k] = bmp;

                try
                {
                    string dir = CacheDir;
                    Directory.CreateDirectory(dir);
                    await File.WriteAllBytesAsync(Path.Combine(dir, $"{k}.png"), bytes).ConfigureAwait(false);
                }
                catch
                {
                    // Cache write is best-effort.
                }

                return bmp;
            }
            catch
            {
                return null;
            }
            finally
            {
                InFlight.TryRemove(k, out _);
            }
        });
    }

    private static BitmapSource? DecodeFrozen(Stream stream)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
