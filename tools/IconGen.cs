using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Build-time helper to generate a crisp multi-resolution flashnote.ico without adding System.Drawing to runtime.
internal static class IconGen
{
    private static int Main(string[] args)
    {
        string outPath = args.Length > 0 ? args[0] : "flashnote.ico";
        int[] sizes = new int[] { 16, 24, 32, 48, 256 };
        byte[][] pngBlobs = new byte[sizes.Length][];

        for (int i = 0; i < sizes.Length; i++)
        {
            pngBlobs[i] = RenderPng(sizes[i]);
        }

        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            // ICONDIR header
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)sizes.Length);

            int dataOffset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                int sz = sizes[i];
                bw.Write((byte)(sz >= 256 ? 0 : sz));
                bw.Write((byte)(sz >= 256 ? 0 : sz));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write((uint)pngBlobs[i].Length);
                bw.Write((uint)dataOffset);
                dataOffset += pngBlobs[i].Length;
            }

            for (int i = 0; i < sizes.Length; i++)
            {
                bw.Write(pngBlobs[i]);
            }
        }
        return 0;
    }

    private static byte[] RenderPng(int size)
    {
        using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float pad = size * 0.06f;
            float w = size - pad * 2f;
            float r = size * 0.22f;

            using (var path = RoundedRect(pad, pad, w, w, r))
            using (var bgBrush = new LinearGradientBrush(
                new PointF(pad, pad),
                new PointF(pad + w, pad + w),
                Color.FromArgb(255, 34, 118, 255),
                Color.FromArgb(255, 18, 72, 195)))
            {
                g.FillPath(bgBrush, path);
            }

            // Lightning bolt symbolizing instant capture speed
            PointF[] bolt = new PointF[]
            {
                new PointF(size * 0.56f, size * 0.16f),
                new PointF(size * 0.28f, size * 0.54f),
                new PointF(size * 0.48f, size * 0.54f),
                new PointF(size * 0.42f, size * 0.84f),
                new PointF(size * 0.74f, size * 0.44f),
                new PointF(size * 0.52f, size * 0.44f)
            };
            using (var boltBrush = new SolidBrush(Color.FromArgb(255, 255, 232, 95)))
            {
                g.FillPolygon(boltBrush, bolt);
            }

            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = r * 2f;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
