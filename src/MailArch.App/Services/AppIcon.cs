using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace MailArch.App.Services;

/// <summary>The app icon (a blue tile with an envelope) for the tray and windows. Loaded from the
/// bundled .ico; drawn at runtime if that ever fails.</summary>
public static class AppIcon
{
    private static readonly Uri IcoUri = new("pack://application:,,,/Assets/MailArch.ico");
    private static Icon? _icon;
    private static BitmapSource? _window;

    public static Icon Tray => _icon ??= Load() ?? Create(32);

    public static BitmapSource WindowIcon => _window ??= LoadWindow();

    private static Icon? Load()
    {
        try
        {
            using var s = System.Windows.Application.GetResourceStream(IcoUri)?.Stream;
            // The tray wants the small-icon size for the current DPI.
            return s == null ? null : new Icon(s, System.Windows.Forms.SystemInformation.SmallIconSize);
        }
        catch { return null; }
    }

    private static BitmapSource LoadWindow()
    {
        try { return BitmapFrame.Create(IcoUri); }
        catch
        {
            return Imaging.CreateBitmapSourceFromHIcon(Tray.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
    }

    private static Icon Create(int size)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var r = size / 5f;
            using var tile = new GraphicsPath();
            tile.AddArc(1, 1, r, r, 180, 90);
            tile.AddArc(size - 1 - r, 1, r, r, 270, 90);
            tile.AddArc(size - 1 - r, size - 1 - r, r, r, 0, 90);
            tile.AddArc(1, size - 1 - r, r, r, 90, 90);
            tile.CloseFigure();
            using (var fill = new LinearGradientBrush(new PointF(0, 0), new PointF(0, size), Color.FromArgb(0x1a, 0x7f, 0xd4), Color.FromArgb(0x00, 0x5a, 0xa8)))
                g.FillPath(fill, tile);
            var m = size * 0.2f;
            var top = size * 0.3f;
            var w = size - 2 * m;
            var h = size * 0.42f;
            using var pen = new Pen(Color.White, Math.Max(1.5f, size / 14f)) { LineJoin = LineJoin.Round };
            g.DrawRectangle(pen, m, top, w, h);
            g.DrawLines(pen, [new PointF(m, top), new PointF(size / 2f, top + h * 0.6f), new PointF(m + w, top)]);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
