using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

enum ToolKind
{
    Move = 0,
    Rect = 1,
    Arrow = 2,
    Pen = 3,
    Mosaic = 4,
    Text = 5
}

sealed class MosaicCache : IDisposable
{
    private readonly Bitmap source;
    private readonly Dictionary<int, Bitmap> downscaled = new Dictionary<int, Bitmap>();

    public MosaicCache(Bitmap src)
    {
        source = src;
    }

    public Bitmap GetSmall(int blockSize)
    {
        Bitmap bmp;
        if (downscaled.TryGetValue(blockSize, out bmp))
            return bmp;

        int sw = Math.Max(1, (int)Math.Ceiling(source.Width / (double)blockSize));
        int sh = Math.Max(1, (int)Math.Ceiling(source.Height / (double)blockSize));
        bmp = new Bitmap(sw, sh, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(source, new Rectangle(0, 0, sw, sh), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        }
        downscaled[blockSize] = bmp;
        return bmp;
    }

    public void Dispose()
    {
        foreach (Bitmap bmp in downscaled.Values)
            bmp.Dispose();
        downscaled.Clear();
    }
}

sealed class Stroke
{
    public static readonly Color[] Palette = new Color[]
    {
        Color.FromArgb(255, 76, 80),
        Color.FromArgb(255, 204, 36),
        Color.FromArgb(46, 204, 113),
        Color.FromArgb(14, 145, 255),
        Color.White,
        Color.FromArgb(24, 28, 34)
    };

    public static readonly float[] LineWidths = new float[] { 2f, 3.5f, 6f };
    public static readonly float[] MosaicWidths = new float[] { 14f, 24f, 38f };
    public static readonly int[] MosaicBlocks = new int[] { 8, 12, 16 };
    public static readonly float[] FontSizes = new float[] { 16f, 24f, 34f };

    public ToolKind Kind;
    public Color Color;
    public int SizeLevel; // 0, 1, 2
    public float Scale = 1f;
    public string Text;
    public List<Point> Pts = new List<Point>();

    public static Rectangle MakeBox(Point a, Point b)
    {
        return Rectangle.FromLTRB(
            Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
            Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    public static Point ConstrainPoint(ToolKind kind, Point a, Point b)
    {
        int dx = b.X - a.X;
        int dy = b.Y - a.Y;
        if (kind == ToolKind.Rect)
        {
            int side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            return new Point(a.X + (dx >= 0 ? side : -side), a.Y + (dy >= 0 ? side : -side));
        }
        if (kind == ToolKind.Arrow)
        {
            double angle = Math.Atan2(dy, dx);
            double snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            double len = Math.Sqrt((double)dx * dx + (double)dy * dy);
            return new Point(a.X + (int)Math.Round(Math.Cos(snapped) * len), a.Y + (int)Math.Round(Math.Sin(snapped) * len));
        }
        return b;
    }

    public void Offset(int dx, int dy)
    {
        for (int i = 0; i < Pts.Count; i++)
            Pts[i] = new Point(Pts[i].X + dx, Pts[i].Y + dy);
    }

    public void Paint(Graphics g, MosaicCache mosaic, Point sourceOffset)
    {
        if (Pts.Count == 0) return;
        int lvl = Math.Max(0, Math.Min(2, SizeLevel));
        float s = Math.Max(0.5f, Scale);

        if (Kind == ToolKind.Mosaic)
        {
            if (mosaic == null) return;
            int block = Math.Max(4, (int)Math.Round(MosaicBlocks[lvl] * s));
            float width = MosaicWidths[lvl] * s;
            Bitmap small = mosaic.GetSmall(block);

            GraphicsState st = g.Save();
            try
            {
                using (GraphicsPath path = new GraphicsPath())
                {
                    if (Pts.Count == 1)
                    {
                        float r = width / 2f;
                        path.AddEllipse(Pts[0].X - r, Pts[0].Y - r, width, width);
                    }
                    else
                    {
                        path.AddLines(Pts.ToArray());
                        using (Pen wp = new Pen(Color.Black, width))
                        {
                            wp.LineJoin = LineJoin.Round;
                            wp.StartCap = LineCap.Round;
                            wp.EndCap = LineCap.Round;
                            path.Widen(wp);
                        }
                    }
                    g.SetClip(path, CombineMode.Intersect);
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(small,
                        new Rectangle(-sourceOffset.X, -sourceOffset.Y, small.Width * block, small.Height * block),
                        new Rectangle(0, 0, small.Width, small.Height),
                        GraphicsUnit.Pixel);
                }
            }
            catch { }
            finally
            {
                g.Restore(st);
            }
            return;
        }

        if (Kind == ToolKind.Text)
        {
            if (string.IsNullOrEmpty(Text)) return;
            float fontSize = FontSizes[lvl] * s;
            GraphicsState st = g.Save();
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (Font f = new Font("Microsoft YaHei UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                Color shadowColor = (Color.R * 299 + Color.G * 587 + Color.B * 114) > 128000
                    ? Color.FromArgb(140, 0, 0, 0)
                    : Color.FromArgb(140, 255, 255, 255);
                using (Brush sb = new SolidBrush(shadowColor))
                using (Brush tb = new SolidBrush(Color))
                {
                    float off = Math.Max(1f, s);
                    g.DrawString(Text, f, sb, Pts[0].X + off, Pts[0].Y + off, sf);
                    g.DrawString(Text, f, tb, Pts[0].X, Pts[0].Y, sf);
                }
            }
            g.Restore(st);
            return;
        }

        Point a = Pts[0], b = Pts[Pts.Count - 1];
        float penWidth = LineWidths[lvl] * s;
        using (Pen p = new Pen(Color, penWidth))
        {
            p.LineJoin = LineJoin.Round;
            if (Kind == ToolKind.Rect)
            {
                Rectangle r = MakeBox(a, b);
                if (r.Width > 0 && r.Height > 0)
                    g.DrawRectangle(p, r);
            }
            else if (Kind == ToolKind.Arrow && a != b)
            {
                float capW = 3.6f + lvl * 0.5f;
                float capH = 4.6f + lvl * 0.6f;
                using (AdjustableArrowCap cap = new AdjustableArrowCap(capW, capH, true))
                {
                    p.StartCap = LineCap.Round;
                    p.CustomEndCap = cap;
                    g.DrawLine(p, a, b);
                }
            }
            else if (Kind == ToolKind.Pen)
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                if (Pts.Count > 1)
                    g.DrawLines(p, Pts.ToArray());
                else
                    using (Brush br = new SolidBrush(Color))
                        g.FillEllipse(br, a.X - penWidth / 2f, a.Y - penWidth / 2f, penWidth, penWidth);
            }
        }
    }
}
