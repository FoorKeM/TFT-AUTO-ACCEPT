using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace TftAutoAccept;

/// <summary>Iconos de bandeja: tick verde activo, X roja desactivado. Se dibujan una sola vez.</summary>
internal sealed class StatusIcons : IDisposable
{
    private const float Canvas = 64;

    public StatusIcons(Size size)
    {
        Active = Create(size, active: true);
        Inactive = Create(size, active: false);
    }

    public Icon Active { get; }

    public Icon Inactive { get; }

    public Icon For(bool active) => active ? Active : Inactive;

    public static Bitmap Draw(Size size, bool active)
    {
        var bitmap = new Bitmap(size.Width, size.Height);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.ScaleTransform(size.Width / Canvas, size.Height / Canvas);
        using GraphicsPath box = RoundedBox(2, 2, 60, 24);
        using var background = new SolidBrush(Palette.Background);
        graphics.FillPath(background, box);
        using var pen = new Pen(active ? Palette.Green : Palette.Red, 8) { LineJoin = LineJoin.Round };
        pen.StartCap = pen.EndCap = LineCap.Round;
        if (active)
        {
            graphics.DrawLines(pen, new[] { new PointF(16, 33), new PointF(27, 44), new PointF(49, 20) });
        }
        else
        {
            graphics.DrawLine(pen, 19, 19, 45, 45);
            graphics.DrawLine(pen, 19, 45, 45, 19);
        }
        return bitmap;
    }

    private static GraphicsPath RoundedBox(float x, float y, float side, float diameter)
    {
        var path = new GraphicsPath();
        float far = side - diameter;
        path.AddArc(x, y, diameter, diameter, 180, 90);
        path.AddArc(x + far, y, diameter, diameter, 270, 90);
        path.AddArc(x + far, y + far, diameter, diameter, 0, 90);
        path.AddArc(x, y + far, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Icon Create(Size size, bool active)
    {
        using Bitmap bitmap = Draw(size, active);
        return Icon.FromHandle(bitmap.GetHicon());
    }

    public void Dispose()
    {
        // Icon.FromHandle no libera el identificador de Windows.
        foreach (Icon icon in new[] { Active, Inactive })
        {
            DestroyIcon(icon.Handle);
            icon.Dispose();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}

internal static class Palette
{
    public static readonly Color Background = ColorTranslator.FromHtml("#212121");
    public static readonly Color Green = ColorTranslator.FromHtml("#4caf50");
    public static readonly Color GreenPressed = ColorTranslator.FromHtml("#45a049");
    public static readonly Color Red = ColorTranslator.FromHtml("#ff4c4c");
    public static readonly Color RedPressed = ColorTranslator.FromHtml("#ff3333");
    public static readonly Color Hint = ColorTranslator.FromHtml("#aaaaaa");
    public static readonly Color Detail = ColorTranslator.FromHtml("#cccccc");

    public static Color For(Tone tone) => tone switch
    {
        Tone.Normal => Color.White,
        Tone.Good => Color.Lime,
        Tone.Sent => ColorTranslator.FromHtml("#ffd54f"),
        Tone.Warning => Color.Orange,
        Tone.Error => Color.Red,
        _ => Color.Gray,
    };
}
