// Renders the InkTether mark (a nib whose tail becomes a USB cable) into InkTether.ico + a preview PNG.
// Geometry is in a 0..100 box and mirrors android/src/main/res/drawable/ic_mark.xml.
// usage: MakeIcon.exe <out.ico> <preview.png>
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

static class MakeIcon
{
    static Color Hex(int v) { return Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255); }

    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Draw(Graphics g, float size)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(size / 100f, size / 100f);
        bool tiny = size <= 24; // thicker strokes so the mark survives 16 px
        using (var bg = Round(new RectangleF(2, 2, 96, 96), 22))
        using (var br = new LinearGradientBrush(new PointF(0, 0), new PointF(100, 100), Hex(0x4C7DFF), Hex(0x1E2F86)))
            g.FillPath(br, bg);

        using (var cable = new Pen(Color.White, tiny ? 8f : 5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawBezier(cable, 60.7f, 34.1f, 68f, 26f, 80f, 24f, 80f, 36f);
            g.DrawLine(cable, 80f, 36f, 80f, 60f);
        }
        using (var plug = Round(new RectangleF(74, 60, 12, 12), 2)) g.FillPath(Brushes.White, plug);
        using (var prong = new Pen(Color.White, tiny ? 3.5f : 2.5f))
        {
            g.DrawLine(prong, 77, 72, 77, 78);
            g.DrawLine(prong, 83, 72, 83, 78);
        }

        var state = g.Save();
        g.TranslateTransform(44, 54);
        g.RotateTransform(40);
        g.TranslateTransform(-44, -54);
        using (var nib = new GraphicsPath())
        {
            nib.AddLine(44, 86, 31, 62);
            nib.AddBezier(31, 62, 28, 52, 31, 42, 36, 37);
            nib.AddLine(36, 37, 52, 37);
            nib.AddBezier(52, 37, 57, 42, 60, 52, 57, 62);
            nib.CloseFigure();
            g.FillPath(Brushes.White, nib);
        }
        using (var collar = Round(new RectangleF(35, 28, 18, 8), 2)) g.FillPath(Brushes.White, collar);
        var cut = Hex(0x2F4BBE);
        using (var slit = new Pen(cut, tiny ? 3.5f : 2.4f)) g.DrawLine(slit, 44, 84, 44, 56);
        using (var hole = new SolidBrush(cut)) g.FillEllipse(hole, 40.5f, 50.5f, 7, 7);
        g.Restore(state);
    }

    static Bitmap Render(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) Draw(g, size);
        return bmp;
    }

    // Small sizes as classic 32-bit DIBs, large ones as PNG (both valid ICO frames since Vista).
    static byte[] Frame(int size)
    {
        using (var bmp = Render(size))
        using (var ms = new MemoryStream())
        {
            if (size >= 128) { bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }
            var w = new BinaryWriter(ms);
            w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = size - 1; y >= 0; y--)
                for (int x = 0; x < size; x++) w.Write(bmp.GetPixel(x, y).ToArgb());
            int maskRow = ((size + 31) / 32) * 4;
            w.Write(new byte[maskRow * size]);
            return ms.ToArray();
        }
    }

    static void Main(string[] args)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var frames = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++) frames[i] = Frame(sizes[i]);
        using (var w = new BinaryWriter(File.Create(args[0])))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(frames[i].Length); w.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var f in frames) w.Write(f);
        }
        using (var sheet = new Bitmap(256 + 16 + 64 + 16 + 32 + 16 + 16 + 16, 256))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Hex(0x1B2230));
            int x = 0;
            foreach (int s in new[] { 256, 64, 32, 16 })
            {
                using (var b = Render(s)) g.DrawImage(b, x, 0, s, s);
                x += s + 16;
            }
            sheet.Save(args[1], ImageFormat.Png);
        }
    }
}
