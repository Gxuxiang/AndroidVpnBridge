using System.Drawing.Drawing2D;
using System.Globalization;

namespace AndroidVpnBridge;

internal sealed class TrafficChart : Control
{
    internal static readonly Color UploadColor = Color.FromArgb(182, 98, 27);
    internal static readonly Color DownloadColor = Color.FromArgb(0, 117, 145);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly Queue<(DateTimeOffset Time, double Upload, double Download)> samples = new();

    internal TrafficChart()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.White;
        ForeColor = Color.FromArgb(77, 98, 117);
        MinimumSize = new Size(250, 125);
        AccessibleName = "最近十分钟上传下载速度曲线";
    }

    internal void Add(double upload, double download)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        samples.Enqueue((now, upload, download));
        while (samples.TryPeek(out var sample) && sample.Time < now - Window)
            samples.Dequeue();
        Invalidate();
    }

    internal void Reset()
    {
        samples.Clear();
        Invalidate();
    }

    internal static string SizeText(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        int unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }

        return bytes.ToString(unit == 0 ? "0" : "0.#", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var plot = new RectangleF(78, 10, Width - 98, Height - 36);
        if (plot.Width < 20 || plot.Height < 30) return;

        using var grid = new Pen(Color.FromArgb(226, 234, 241));
        double peak = Math.Max(1024, samples.Select(sample => Math.Max(sample.Upload, sample.Download))
            .DefaultIfEmpty().Max());
        double tick = peak / 3;
        for (int index = 0; index <= 3; index++)
        {
            float y = plot.Bottom - index * plot.Height / 3;
            e.Graphics.DrawLine(grid, plot.Left, y, plot.Right, y);
            TextRenderer.DrawText(e.Graphics, SizeText(index * tick) + "/s", Font,
                new Rectangle(3, (int)y - 8, 70, 16), ForeColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var now = DateTimeOffset.Now;
        var start = now - Window;
        TextRenderer.DrawText(e.Graphics, start.ToString("HH:mm"), Font,
            new Point((int)plot.Left, (int)plot.Bottom + 5), ForeColor);
        TextRenderer.DrawText(e.Graphics, now.ToString("HH:mm"), Font,
            new Rectangle((int)plot.Right - 60, (int)plot.Bottom + 5, 60, 18), ForeColor, TextFormatFlags.Right);

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        DrawSeries(e.Graphics, UploadColor, plot, start, peak, upload: true);
        DrawSeries(e.Graphics, DownloadColor, plot, start, peak, upload: false);
    }

    private void DrawSeries(Graphics graphics, Color color, RectangleF plot, DateTimeOffset start, double peak, bool upload)
    {
        using var pen = new Pen(color, 2f);
        PointF? previous = null;
        DateTimeOffset previousTime = default;
        foreach (var sample in samples)
        {
            if (sample.Time < start) continue;
            float x = plot.Left + plot.Width * (float)Math.Min(1, (sample.Time - start) / Window);
            float y = plot.Bottom - plot.Height * (float)((upload ? sample.Upload : sample.Download) / peak);
            var point = new PointF(x, y);
            if (previous is PointF last && sample.Time - previousTime <= TimeSpan.FromSeconds(4))
                graphics.DrawLine(pen, last, point);
            previous = point;
            previousTime = sample.Time;
        }
    }
}
