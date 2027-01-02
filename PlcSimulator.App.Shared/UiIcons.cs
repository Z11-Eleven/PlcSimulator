using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace PlcSimulator.App.Shared;

/// <summary>工具栏单色矢量图标种类。</summary>
public enum UiIconKind
{
    Start,
    Stop,
    Open,
    Window,
    Workbench,
    Close,
    Generate,
    Protocol,
    Scenario,
    Help,
    Settings,
    Reset,
    Reload,
    Pause,
    Step,
    Timing,
    ZoomIn,
    ZoomOut,
    FitAll,
}

/// <summary>
/// 零依赖轻量 GDI+ 品牌图标与单色 16×16 工具栏矢量图标工厂。
/// 所有位图与品牌图标按需缓存复用，避免高频主题切换造成 GDI 句柄泄漏。
/// </summary>
public static class UiIcons
{
    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<(UiIconKind Kind, int Argb, int Size), Bitmap> IconCache = [];
    private static Icon? _appIcon;

    /// <summary>获取全局缓存的应用程序品牌图标（深蓝/青绿圆角方块 + 节点波形符号）。</summary>
    public static Icon AppIcon
    {
        get
        {
            lock (CacheLock)
            {
                return _appIcon ??= CreateAppIconInternal(32);
            }
        }
    }

    /// <summary>安全应用品牌图标到窗体（不抛异常）。</summary>
    public static void ApplyAppIcon(Form form)
    {
        ArgumentNullException.ThrowIfNull(form);
        try
        {
            form.Icon = AppIcon;
        }
        catch
        {
            // 无窗口句柄或受限环境忽略图标赋值。
        }
    }

    /// <summary>获取独立副本品牌图标（调用方负责 Dispose）。</summary>
    public static Icon CreateAppIcon(int size = 32) => CreateAppIconInternal(Math.Clamp(size, 16, 64));

    /// <summary>获取按主题色缓存的单色矢量工具栏图标（共享实例，调用方勿手动 Dispose）。</summary>
    public static Bitmap GetToolbarIcon(UiIconKind kind, Color color, int size = 16)
    {
        int clampedSize = Math.Clamp(size, 12, 32);
        var key = (kind, color.ToArgb(), clampedSize);
        lock (CacheLock)
        {
            if (IconCache.TryGetValue(key, out Bitmap? existing))
            {
                return existing;
            }

            Bitmap bitmap = RenderToolbarIcon(kind, color, clampedSize);
            IconCache[key] = bitmap;
            return bitmap;
        }
    }

    private static Icon CreateAppIconInternal(int size)
    {
        using var bmp = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var cardRect = new Rectangle(1, 1, size - 3, size - 3);
            int radius = Math.Max(4, size / 5);
            using GraphicsPath cardPath = UiTheme.CreateRoundedRect(cardRect, radius);
            using (var bg = new LinearGradientBrush(
                cardRect,
                Color.FromArgb(0x16, 0x3F, 0x73),
                Color.FromArgb(0x1B, 0x7D, 0x73),
                LinearGradientMode.ForwardDiagonal))
            {
                g.FillPath(bg, cardPath);
            }

            using (var border = new Pen(Color.FromArgb(140, 0x8E, 0xE6, 0xD8), Math.Max(1f, size / 24f)))
            {
                g.DrawPath(border, cardPath);
            }

            float s = size / 32f;
            PointF[] wave =
            [
                new(5.5f * s, 19.5f * s),
                new(10f * s, 19.5f * s),
                new(10f * s, 11.5f * s),
                new(16f * s, 11.5f * s),
                new(16f * s, 20.5f * s),
                new(22f * s, 20.5f * s),
                new(22f * s, 12.5f * s),
                new(26.5f * s, 12.5f * s),
            ];
            using var wavePen = new Pen(Color.FromArgb(0xEA, 0xF9, 0xF6), Math.Max(1.6f, 2.2f * s))
            {
                LineJoin = LineJoin.Round,
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawLines(wavePen, wave);

            using var dotBrush = new SolidBrush(Color.FromArgb(0x5E, 0xD4, 0xBE));
            float r = Math.Max(1.6f, 2.4f * s);
            g.FillEllipse(dotBrush, (10f * s) - r, (11.5f * s) - r, r * 2, r * 2);
            g.FillEllipse(dotBrush, (22f * s) - r, (20.5f * s) - r, r * 2, r * 2);
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    private static Bitmap RenderToolbarIcon(UiIconKind kind, Color color, int size)
    {
        var bmp = new Bitmap(size, size);
        using Graphics g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float s = size / 16f;
        float stroke = Math.Max(1.2f, 1.45f * s);
        using var pen = new Pen(color, stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var brush = new SolidBrush(color);

        switch (kind)
        {
            case UiIconKind.Start:
                g.FillPolygon(brush, [new PointF(4.2f * s, 2.8f * s), new PointF(13f * s, 8f * s), new PointF(4.2f * s, 13.2f * s)]);
                break;

            case UiIconKind.Stop:
                g.FillRectangle(brush, 3.8f * s, 3.8f * s, 8.4f * s, 8.4f * s);
                break;

            case UiIconKind.Pause:
                g.FillRectangle(brush, 3.6f * s, 3f * s, 3.2f * s, 10f * s);
                g.FillRectangle(brush, 9.2f * s, 3f * s, 3.2f * s, 10f * s);
                break;

            case UiIconKind.Step:
                g.FillPolygon(brush, [new PointF(3f * s, 3.5f * s), new PointF(9.5f * s, 8f * s), new PointF(3f * s, 12.5f * s)]);
                g.FillRectangle(brush, 11f * s, 3.5f * s, 2.2f * s, 9f * s);
                break;

            case UiIconKind.Open:
                g.DrawLines(pen,
                [
                    new PointF(2f * s, 5f * s),
                    new PointF(6.2f * s, 5f * s),
                    new PointF(7.8f * s, 6.8f * s),
                    new PointF(14f * s, 6.8f * s),
                    new PointF(14f * s, 12.8f * s),
                    new PointF(2f * s, 12.8f * s),
                    new PointF(2f * s, 5f * s),
                ]);
                break;

            case UiIconKind.Window:
                g.DrawRectangle(pen, 2.2f * s, 3f * s, 11.6f * s, 10f * s);
                g.DrawLine(pen, 2.2f * s, 6f * s, 13.8f * s, 6f * s);
                break;

            case UiIconKind.Workbench:
                g.DrawRectangle(pen, 1.8f * s, 2.5f * s, 12.4f * s, 11f * s);
                g.DrawLine(pen, 5.5f * s, 2.5f * s, 5.5f * s, 13.5f * s);
                g.DrawLine(pen, 5.5f * s, 9.5f * s, 14.2f * s, 9.5f * s);
                break;

            case UiIconKind.Close:
                g.DrawLine(pen, 3.8f * s, 3.8f * s, 12.2f * s, 12.2f * s);
                g.DrawLine(pen, 12.2f * s, 3.8f * s, 3.8f * s, 12.2f * s);
                break;

            case UiIconKind.Generate:
                g.DrawRectangle(pen, 2.5f * s, 2.5f * s, 11f * s, 11f * s);
                g.DrawLine(pen, 8f * s, 5.2f * s, 8f * s, 10.8f * s);
                g.DrawLine(pen, 5.2f * s, 8f * s, 10.8f * s, 8f * s);
                break;

            case UiIconKind.Protocol:
                g.DrawRectangle(pen, 2.2f * s, 3f * s, 11.6f * s, 4f * s);
                g.DrawRectangle(pen, 2.2f * s, 9f * s, 11.6f * s, 4f * s);
                g.DrawLine(pen, 6f * s, 3f * s, 6f * s, 7f * s);
                g.DrawLine(pen, 10f * s, 9f * s, 10f * s, 13f * s);
                break;

            case UiIconKind.Scenario:
                g.DrawLines(pen,
                [
                    new PointF(2.2f * s, 4f * s), new PointF(5.5f * s, 4f * s),
                    new PointF(5.5f * s, 8f * s), new PointF(9.5f * s, 8f * s),
                    new PointF(9.5f * s, 12f * s), new PointF(13.8f * s, 12f * s),
                ]);
                g.FillEllipse(brush, 1.5f * s, 2.8f * s, 2.6f * s, 2.6f * s);
                g.FillEllipse(brush, 6.2f * s, 6.7f * s, 2.6f * s, 2.6f * s);
                g.FillEllipse(brush, 12f * s, 10.7f * s, 2.6f * s, 2.6f * s);
                break;

            case UiIconKind.Help:
                g.DrawEllipse(pen, 2f * s, 2f * s, 12f * s, 12f * s);
                g.DrawArc(pen, 5.8f * s, 4.4f * s, 4.4f * s, 3.8f * s, 180, 220);
                g.DrawLine(pen, 8f * s, 8.2f * s, 8f * s, 9.6f * s);
                g.FillEllipse(brush, 7.2f * s, 10.9f * s, 1.7f * s, 1.7f * s);
                break;

            case UiIconKind.Settings:
                g.DrawEllipse(pen, 5f * s, 5f * s, 6f * s, 6f * s);
                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4;
                    float x1 = (8f + (float)Math.Cos(angle) * 4.2f) * s;
                    float y1 = (8f + (float)Math.Sin(angle) * 4.2f) * s;
                    float x2 = (8f + (float)Math.Cos(angle) * 6.2f) * s;
                    float y2 = (8f + (float)Math.Sin(angle) * 6.2f) * s;
                    g.DrawLine(pen, x1, y1, x2, y2);
                }
                break;

            case UiIconKind.Reset:
            case UiIconKind.Reload:
                g.DrawArc(pen, 2.5f * s, 2.5f * s, 11f * s, 11f * s, 210, 290);
                g.FillPolygon(brush, [new PointF(2.2f * s, 4.8f * s), new PointF(6.4f * s, 5.2f * s), new PointF(3.6f * s, 8.4f * s)]);
                break;

            case UiIconKind.Timing:
                g.DrawEllipse(pen, 2.2f * s, 2.2f * s, 11.6f * s, 11.6f * s);
                g.DrawLine(pen, 8f * s, 4.6f * s, 8f * s, 8f * s);
                g.DrawLine(pen, 8f * s, 8f * s, 10.8f * s, 9.6f * s);
                break;

            case UiIconKind.ZoomIn:
                using (var zoomPen = new Pen(color, Math.Max(1.8f, 2.1f * s))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                })
                {
                    g.DrawLine(zoomPen, 8f * s, 3.2f * s, 8f * s, 12.8f * s);
                    g.DrawLine(zoomPen, 3.2f * s, 8f * s, 12.8f * s, 8f * s);
                }
                break;

            case UiIconKind.ZoomOut:
                using (var zoomPen = new Pen(color, Math.Max(1.8f, 2.1f * s))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                })
                {
                    g.DrawLine(zoomPen, 3.2f * s, 8f * s, 12.8f * s, 8f * s);
                }
                break;

            case UiIconKind.FitAll:
                g.DrawLines(pen, [new PointF(2.2f * s, 5.6f * s), new PointF(2.2f * s, 2.2f * s), new PointF(5.6f * s, 2.2f * s)]);
                g.DrawLines(pen, [new PointF(10.4f * s, 2.2f * s), new PointF(13.8f * s, 2.2f * s), new PointF(13.8f * s, 5.6f * s)]);
                g.DrawLines(pen, [new PointF(13.8f * s, 10.4f * s), new PointF(13.8f * s, 13.8f * s), new PointF(10.4f * s, 13.8f * s)]);
                g.DrawLines(pen, [new PointF(5.6f * s, 13.8f * s), new PointF(2.2f * s, 13.8f * s), new PointF(2.2f * s, 10.4f * s)]);
                break;
        }

        return bmp;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);
}
