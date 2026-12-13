using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

internal sealed class StatusIcon : IDisposable
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    public Icon Tray { get; }
    public BitmapSource Window { get; }

    public StatusIcon(bool running)
    {
        var color = running ? Color.FromArgb(22, 163, 74) : Color.FromArgb(110, 118, 129);
        // WPF may center a small source in a larger taskbar slot at high DPI.
        // Supply a large window image and keep the tray's small icon independent.
        var large = Draw(color, 256);
        try
        {
            Window = Imaging.CreateBitmapSourceFromHIcon(large, System.Windows.Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            Window.Freeze();
        }
        finally { DestroyIcon(large); }

        var small = Draw(color, 32);
        try { using (var icon = Icon.FromHandle(small)) Tray = (Icon)icon.Clone(); }
        finally { DestroyIcon(small); }
    }

    static IntPtr Draw(Color color, int size)
    {
        using (var bitmap = new Bitmap(size, size))
        using (var g = Graphics.FromImage(bitmap))
        using (var background = new SolidBrush(color))
        using (var pen = new Pen(Color.White, 2.4f))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 32f, size / 32f);
            g.FillEllipse(background, 0.25f, 0.25f, 31.5f, 31.5f);
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.DrawArc(pen, 3, 9, 26, 26, 225, 90);
            g.DrawArc(pen, 8, 14, 16, 16, 225, 90);
            g.FillEllipse(Brushes.White, 14, 20, 4, 4);
            return bitmap.GetHicon();
        }
    }

    public void Dispose() { Tray.Dispose(); }
}
