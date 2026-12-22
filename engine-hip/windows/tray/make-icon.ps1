# Draws the Tokenkessel app icon (rounded violet→blue tile with a white kettle, tokens rising from it) and writes Tokenkessel.ico
# (16–48 px as 32-bit DIB frames, 256 px as PNG) plus a 256 px preview PNG. Only System.Drawing, nothing installed.
#   powershell -ExecutionPolicy Bypass -File engine-hip\windows\tray\make-icon.ps1
$ErrorActionPreference = 'Stop'
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class KettleIcon
{
    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Bitmap Draw(int s)
    {
        var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            float m = s <= 16 ? 0.5f : s * 0.05f;
            var tile = new RectangleF(m, m, s - 2 * m, s - 2 * m);
            using (var path = Round(tile, Math.Max(2.5f, s * 0.22f)))
            {
                using (var br = new LinearGradientBrush(new PointF(0, 0), new PointF(s, s),
                                                        Color.FromArgb(0x8a, 0x5c, 0xff), Color.FromArgb(0x1f, 0x7f, 0xf0)))
                    g.FillPath(br, path);
                if (s >= 32)
                {
                    // soft top highlight
                    var hl = new RectangleF(tile.Left, tile.Top, tile.Width, tile.Height * 0.55f);
                    using (var br = new LinearGradientBrush(hl, Color.FromArgb(60, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                    {
                        var old = g.Clip;
                        g.SetClip(path);
                        g.FillRectangle(br, hl);
                        g.Clip = old;
                    }
                }
            }
            // Kettle: bowl + rim, three tokens above it (same shape as the tray icon, MakeIcon in Tokenkessel.cs).
            using (var bowl = new GraphicsPath())
            using (var rim = new Pen(Color.White, Math.Max(1.6f, s * 0.095f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                bowl.AddBezier(s * 0.755f, s * 0.50f, s * 0.79f, s * 0.90f, s * 0.21f, s * 0.90f, s * 0.245f, s * 0.50f);
                bowl.CloseFigure();
                g.FillPath(Brushes.White, bowl);
                g.DrawLine(rim, s * 0.225f, s * 0.485f, s * 0.775f, s * 0.485f);
                float d = Math.Max(2f, s * 0.12f);
                foreach (var t in new[] { new PointF(0.33f, 0.31f), new PointF(0.50f, 0.215f), new PointF(0.67f, 0.31f) })
                    g.FillEllipse(Brushes.White, s * t.X - d / 2, s * t.Y - d / 2, d, d);
            }
        }
        return bmp;
    }

    static byte[] Dib(Bitmap b)
    {
        int s = b.Width;
        int maskStride = ((s + 31) / 32) * 4;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(s * s * 4 + maskStride * s); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = s - 1; y >= 0; y--)
                for (int x = 0; x < s; x++)
                {
                    var c = b.GetPixel(x, y);
                    w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A);
                }
            for (int y = s - 1; y >= 0; y--)
            {
                var row = new byte[maskStride];
                for (int x = 0; x < s; x++) if (b.GetPixel(x, y).A == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
                w.Write(row);
            }
            return ms.ToArray();
        }
    }

    public static void Write(string icoPath, string previewPath)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var data = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++)
            using (var b = Draw(sizes[i]))
            {
                if (sizes[i] >= 256)
                    using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); data[i] = ms.ToArray(); }
                else data[i] = Dib(b);
            }
        using (var fs = File.Create(icoPath))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int off = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(data[i].Length); w.Write(off);
                off += data[i].Length;
            }
            foreach (var d in data) w.Write(d);
        }
        using (var b = Draw(256)) b.Save(previewPath, ImageFormat.Png);
    }
}
'@
$ico = Join-Path $PSScriptRoot 'Tokenkessel.ico'
$png = Join-Path $PSScriptRoot 'Tokenkessel-icon-preview.png'
[KettleIcon]::Write($ico, $png)
Get-Item $ico, $png | Select-Object Name, Length
