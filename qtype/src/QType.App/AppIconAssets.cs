using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Media.Imaging;
using DrawingColor = System.Drawing.Color;

namespace QType.App;

internal static class AppIconAssets
{
    private const string MasterPngResource = "QType.App.Assets.qtype.png";
    private static BitmapSource? _cachedWpfIcon;

    internal static BitmapSource? LoadWpfIcon()
    {
        if (_cachedWpfIcon is not null)
            return _cachedWpfIcon;

        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(MasterPngResource);
            if (stream is null)
                return null;

            // BitmapCacheOption.OnLoad decodes immediately so the manifest stream can close
            // cleanly and the frozen BitmapFrame works across PublishSingleFile builds.
            var frame = BitmapFrame.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            frame.Freeze();
            _cachedWpfIcon = frame;
            return frame;
        }
        catch
        {
            return null;
        }
    }

    internal static Bitmap? LoadGdiMaster()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(MasterPngResource);
            if (stream is null)
                return null;

            using var temp = new Bitmap(stream);
            return new Bitmap(temp);
        }
        catch
        {
            return null;
        }
    }

    internal static (Icon Icon, IntPtr Handle) CreateTrayIcon(Bitmap? master, DrawingColor accent, bool paused)
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(DrawingColor.Transparent);

        if (master is not null)
        {
            // Slightly overscan (-1..33) so the 92%-framed master cutout fills the small tray slot.
            var dest = new Rectangle(-1, -1, 34, 34);
            if (paused)
            {
                // Desaturate (~20% saturation) and dim (~68% brightness) so global pause is obvious.
                const float sat = 0.20f;
                const float dim = 0.68f;
                float rw = (1f - sat) * 0.299f;
                float gw = (1f - sat) * 0.587f;
                float bw = (1f - sat) * 0.114f;
                var matrix = new ColorMatrix(
                [
                    [(rw + sat) * dim, rw * dim, rw * dim, 0f, 0f],
                    [gw * dim, (gw + sat) * dim, gw * dim, 0f, 0f],
                    [bw * dim, bw * dim, (bw + sat) * dim, 0f, 0f],
                    [0f, 0f, 0f, 0.92f, 0f],
                    [0f, 0f, 0f, 0f, 1f],
                ]);
                using var attrs = new ImageAttributes();
                attrs.SetColorMatrix(matrix);
                g.DrawImage(master, dest, 0, 0, master.Width, master.Height, GraphicsUnit.Pixel, attrs);
            }
            else
            {
                g.DrawImage(master, dest);
            }
        }
        else
        {
            using var fallbackBrush = new SolidBrush(DrawingColor.FromArgb(240, 20, 22, 30));
            g.FillEllipse(fallbackBrush, 2, 2, 28, 28);
        }

        // Corner indicator pip: dark halo ring keeps the active mode color (or pause glyph)
        // cleanly separated from the smoked-glass keycap on both dark and light taskbars.
        using var haloBrush = new SolidBrush(DrawingColor.FromArgb(245, 16, 18, 24));
        g.FillEllipse(haloBrush, 19f, 19f, 12.5f, 12.5f);

        if (paused)
        {
            using var pausedPipBrush = new SolidBrush(DrawingColor.FromArgb(255, 122, 130, 146));
            g.FillEllipse(pausedPipBrush, 20.5f, 20.5f, 9.5f, 9.5f);
            using var barBrush = new SolidBrush(DrawingColor.FromArgb(255, 20, 22, 30));
            g.FillRectangle(barBrush, 23.2f, 22.8f, 1.5f, 4.9f);
            g.FillRectangle(barBrush, 25.8f, 22.8f, 1.5f, 4.9f);
        }
        else
        {
            using var pipBrush = new SolidBrush(accent);
            g.FillEllipse(pipBrush, 20.8f, 20.8f, 8.9f, 8.9f);
        }

        IntPtr hIcon = bmp.GetHicon();
        Icon icon = (Icon)Icon.FromHandle(hIcon).Clone();
        return (icon, hIcon);
    }
}
