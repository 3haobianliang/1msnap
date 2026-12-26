using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

sealed class ScrollShot : IDisposable
{
    private const int SampleCols = 96;
    private const int StrideBytes = SampleCols * 3; // R, G, B per sampled column
    private const int MaxUndoFrames = 6;
    private const int MaxHeightPx = 30000;
    private const long MaxPixels = 48000000L;

    private sealed class Segment : IDisposable
    {
        public Bitmap Slice;
        public int Dy;
        public int PrevLength;
        public int PrevTail;
        public int PrevExpected;
        public byte[] PrevSig;
        public Bitmap PrevFrame; // retained for recent N steps to support undo

        public void Dispose()
        {
            if (Slice != null) { Slice.Dispose(); Slice = null; }
            if (PrevFrame != null) { PrevFrame.Dispose(); PrevFrame = null; }
        }
    }

    private readonly object sync = new object();
    private readonly List<Segment> segments = new List<Segment>();
    private readonly Rectangle area;

    private Bitmap prev;
    private byte[] lastSig;
    private int length;
    private int tail;
    private int expected;

    // Debounce / stability tracking for smooth scrolling + bridge buffer for fast scrolling
    private byte[] candidateSig;
    private int stableTicks;
    private int missCount;
    private Bitmap pendingFrame;
    private byte[] pendingSig;
    private int pendingDy;

    public int Height { get { lock (sync) return length + area.Height; } }
    public int SegmentCount { get { lock (sync) return segments.Count; } }
    public bool CanUndo { get { lock (sync) return segments.Count > 0 && segments[segments.Count - 1].PrevFrame != null; } }

    public ScrollShot(Rectangle r)
    {
        area = r;
    }

    public static byte[] ExtractSignature(Bitmap b)
    {
        byte[] sig = new byte[b.Height * StrideBytes];
        byte[] line = new byte[b.Width * 4];
        int[] xs = new int[SampleCols];
        for (int x = 0; x < SampleCols; x++)
            xs[x] = 4 * ((int)((x + 0.5) * b.Width / SampleCols));

        BitmapData d = b.LockBits(new Rectangle(Point.Empty, b.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < b.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(d.Scan0, d.Stride * y), line, 0, line.Length);
                int rowOff = y * StrideBytes;
                for (int x = 0; x < SampleCols; x++)
                {
                    int j = xs[x];
                    sig[rowOff + x * 3] = line[j];         // B
                    sig[rowOff + x * 3 + 1] = line[j + 1]; // G
                    sig[rowOff + x * 3 + 2] = line[j + 2]; // R
                }
            }
        }
        finally
        {
            b.UnlockBits(d);
        }
        return sig;
    }

    private static int CountDiffPoints(byte[] a, byte[] b, int limit)
    {
        int diffs = 0;
        for (int i = 0; i < a.Length && diffs < limit; i += 3)
        {
            int dr = Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            if (dr >= 36) diffs++;
        }
        return diffs;
    }

    private static void FindActiveBand(byte[] a, byte[] b, int h, out int activeTop, out int activeBot)
    {
        activeTop = 0;
        activeBot = h - 1;
        for (int y = 0; y < h; y++)
        {
            int off = y * StrideBytes;
            int diffs = 0;
            for (int x = 0; x < SampleCols && diffs < 2; x += 2)
            {
                int i = off + x * 3;
                if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) >= 36)
                    diffs++;
            }
            if (diffs >= 2) { activeTop = y; break; }
        }
        for (int y = h - 1; y >= activeTop; y--)
        {
            int off = y * StrideBytes;
            int diffs = 0;
            for (int x = 0; x < SampleCols && diffs < 2; x += 2)
            {
                int i = off + x * 3;
                if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) >= 36)
                    diffs++;
            }
            if (diffs >= 2) { activeBot = y; break; }
        }
    }

    private static void EvaluateShift(byte[] a, byte[] b, int activeTop, int activeBot, int d, int stepY, int stepX, out int good, out int bad, out int activeRows, out int matchedRows)
    {
        int yStart = activeTop;
        int yEnd = activeBot - d;
        good = 0;
        bad = 0;
        activeRows = 0;
        matchedRows = 0;
        if (yEnd - yStart < 12) return;

        int colStepBytes = stepX * 3;
        for (int y = yStart; y <= yEnd; y += stepY)
        {
            int i = y * StrideBytes;
            int j = (y + d) * StrideBytes;
            int rowGood = 0, rowBad = 0;
            for (int x = 0; x < SampleCols; x += stepX, i += colStepBytes, j += colStepBytes)
            {
                int change = Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
                int err = Math.Abs(a[j] - b[i]) + Math.Abs(a[j + 1] - b[i + 1]) + Math.Abs(a[j + 2] - b[i + 2]);
                if (change < 36 && err < 36) continue;
                if (err < 24 && change >= 36) rowGood++;
                else if (err >= 36) rowBad++;
            }
            good += rowGood;
            bad += rowBad;
            if (rowGood + rowBad >= 2)
            {
                activeRows++;
                if (rowGood > rowBad * 2) matchedRows++;
            }
        }
    }

    public static int Match(byte[] a, byte[] b, int expectedDy)
    {
        int h = a.Length / StrideBytes;
        int activeTop, activeBot;
        FindActiveBand(a, b, h, out activeTop, out activeBot);
        int activeH = activeBot - activeTop + 1;
        if (activeH < 24) return -1;

        int maxD = Math.Min((h * 4) / 5, activeH - 16);
        if (maxD < 1) return -1;

        // Stage 1: Exact-pixel stepD=1 coarse scan (stepX=4, ~55 rows) -> catches 1px crisp fonts in ~2-3ms
        const int maxCandidates = 6;
        int[] candD = new int[maxCandidates];
        double[] candScore = new double[maxCandidates];
        int candCount = 0;

        int coarseStepY = Math.Max(1, activeH / 55);
        for (int d = 1; d <= maxD; d++)
        {
            int good, bad, actRows, okRows;
            EvaluateShift(a, b, activeTop, activeBot, d, coarseStepY, 4, out good, out bad, out actRows, out okRows);
            if (good < 4 || good < bad * 1.5) continue;
            // Normalized quality score so large fast shifts with smaller overlap aren't beaten by partial periodic matches
            double ratio = (double)good / (good + bad * 2.0);
            double conf = Math.Min(1.0, good / 30.0);
            double score = ratio * (0.65 + 0.35 * conf);

            int mergeIdx = -1;
            for (int k = 0; k < candCount; k++)
            {
                if (Math.Abs(candD[k] - d) <= 4) { mergeIdx = k; break; }
            }
            if (mergeIdx >= 0)
            {
                if (score > candScore[mergeIdx]) { candD[mergeIdx] = d; candScore[mergeIdx] = score; }
            }
            else if (candCount < maxCandidates)
            {
                candD[candCount] = d;
                candScore[candCount] = score;
                candCount++;
            }
            else
            {
                int minIdx = 0;
                for (int k = 1; k < candCount; k++)
                    if (candScore[k] < candScore[minIdx]) minIdx = k;
                if (score > candScore[minIdx])
                {
                    candD[minIdx] = d;
                    candScore[minIdx] = score;
                }
            }
        }

        // Seed expectedDy neighborhood
        if (expectedDy >= 1 && expectedDy <= maxD)
        {
            bool hasExp = false;
            for (int k = 0; k < candCount; k++)
                if (Math.Abs(candD[k] - expectedDy) <= 3) { hasExp = true; break; }
            if (!hasExp)
            {
                if (candCount < maxCandidates) candD[candCount++] = expectedDy;
                else candD[maxCandidates - 1] = expectedDy;
            }
        }

        // Stage 2: High-density verification around top candidate peaks
        bool[] tested = new bool[maxD + 1];
        int fineStepY = Math.Max(1, activeH / 180);

        int bestD = -1;
        double bestScore = 0;
        double secondBestScore = 0;

        for (int k = 0; k < candCount; k++)
        {
            int c = candD[k];
            for (int d = c - 2; d <= c + 2; d++)
            {
                if (d < 1 || d > maxD || tested[d]) continue;
                tested[d] = true;

                int good, bad, actRows, okRows;
                EvaluateShift(a, b, activeTop, activeBot, d, fineStepY, 1, out good, out bad, out actRows, out okRows);

                // Strict acceptance: prevents false random locks when user scrolls past overlap
                if (good < 28 || good < bad * 2.5) continue;
                if (actRows >= 4 && okRows * 100 < actRows * 55) continue;

                double ratio = (double)good / (good + bad * 2.5);
                double conf = Math.Min(1.0, good / 120.0);
                double score = ratio * (0.75 + 0.25 * conf);
                if (expectedDy > 0 && Math.Abs(expectedDy - d) <= 2)
                    score *= 1.03;

                if (score > bestScore)
                {
                    if (bestD > 0 && Math.Abs(d - bestD) > 4 && bestScore > secondBestScore)
                        secondBestScore = bestScore;
                    bestScore = score;
                    bestD = d;
                }
                else if (bestD > 0 && Math.Abs(d - bestD) > 4 && score > secondBestScore)
                {
                    secondBestScore = score;
                }
            }
        }

        // Guard against periodic / ambiguous matches
        if (bestD > 0 && secondBestScore > bestScore * 0.94 && bestScore < 0.85)
            return -1;

        return bestD;
    }

    private Bitmap Grab()
    {
        Bitmap b = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        using (Graphics g = Graphics.FromImage(b))
            g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
        return b;
    }

    private void ClearPendingLocked()
    {
        if (pendingFrame != null) { pendingFrame.Dispose(); pendingFrame = null; }
        pendingSig = null;
        pendingDy = 0;
    }

    public void First(Bitmap b)
    {
        lock (sync)
        {
            ClearPendingLocked();
            if (prev != null) prev.Dispose();
            prev = b;
            lastSig = ExtractSignature(b);
            candidateSig = null;
            stableTicks = 0;
            missCount = 0;
        }
    }

    // Immediate stitch (used by tests)
    public int Add(Bitmap b)
    {
        byte[] sig = ExtractSignature(b);
        lock (sync)
        {
            if (CountDiffPoints(sig, lastSig, 24) < 24)
            {
                b.Dispose();
                return 0;
            }
            int dy = Match(lastSig, sig, expected);
            if (dy < 1)
            {
                b.Dispose();
                return -1;
            }
            ClearPendingLocked();
            CommitLocked(b, sig, dy);
            return dy;
        }
    }

    // Fast-scroll resilient + smooth-scroll aware add:
    // Buffers deferred intermediate frames so rapid wheel flicks seamlessly bridge without losing overlap.
    public int AddDebounced(Bitmap b)
    {
        byte[] sig = ExtractSignature(b);
        lock (sync)
        {
            if (CountDiffPoints(sig, lastSig, 24) < 24)
            {
                candidateSig = null;
                stableTicks = 0;
                b.Dispose();
                return 0;
            }

            bool isStable = candidateSig != null && CountDiffPoints(sig, candidateSig, 16) < 16;
            if (isStable)
                stableTicks++;
            else
            {
                candidateSig = sig;
                stableTicks = 0;
            }

            int dy = Match(lastSig, sig, expected);
            if (dy < 1)
            {
                // If user scrolled rapidly past direct overlap with lastSig, try bridging via buffered pendingFrame!
                if (pendingFrame != null && pendingSig != null)
                {
                    int bridgeDy = Match(pendingSig, sig, expected);
                    if (bridgeDy >= 1)
                    {
                        Bitmap pf = pendingFrame;
                        byte[] ps = pendingSig;
                        int pd = pendingDy;
                        pendingFrame = null;
                        pendingSig = null;
                        pendingDy = 0;

                        CommitLocked(pf, ps, pd);
                        CommitLocked(b, sig, bridgeDy);
                        candidateSig = null;
                        stableTicks = 0;
                        return pd + bridgeDy;
                    }
                }
                b.Dispose();
                return -1;
            }

            int commitThreshold = Math.Max(28, area.Height / 8);
            if (dy < commitThreshold && stableTicks < 2)
            {
                // Buffer this valid intermediate frame instead of discarding it
                if (pendingFrame != null) pendingFrame.Dispose();
                pendingFrame = b;
                pendingSig = sig;
                pendingDy = dy;
                return 0;
            }

            ClearPendingLocked();
            CommitLocked(b, sig, dy);
            candidateSig = null;
            stableTicks = 0;
            return dy;
        }
    }

    private void CommitLocked(Bitmap b, byte[] sig, int dy)
    {
        int seam = (area.Height + dy) / 2;
        int offset = length == 0 ? 0 : area.Height - tail;
        int sliceHeight = Math.Max(1, seam - offset);

        Segment seg = new Segment();
        seg.Slice = prev.Clone(new Rectangle(0, offset, area.Width, sliceHeight), PixelFormat.Format32bppRgb);
        seg.Dy = dy;
        seg.PrevLength = length;
        seg.PrevTail = tail;
        seg.PrevExpected = expected;
        seg.PrevSig = lastSig;
        seg.PrevFrame = prev; // keep for undo window

        segments.Add(seg);
        if (segments.Count > MaxUndoFrames)
        {
            Segment oldSeg = segments[segments.Count - 1 - MaxUndoFrames];
            if (oldSeg.PrevFrame != null)
            {
                oldSeg.PrevFrame.Dispose();
                oldSeg.PrevFrame = null;
                oldSeg.PrevSig = null;
            }
        }

        tail = area.Height - (seam - dy);
        length += dy;
        prev = b;
        lastSig = sig;
        expected = dy;
    }

    public bool UndoLast()
    {
        lock (sync)
        {
            ClearPendingLocked();
            if (segments.Count == 0) return false;
            Segment last = segments[segments.Count - 1];
            if (last.PrevFrame == null) return false;

            segments.RemoveAt(segments.Count - 1);
            if (prev != null) prev.Dispose();
            prev = last.PrevFrame;
            last.PrevFrame = null;
            lastSig = last.PrevSig;
            length = last.PrevLength;
            tail = last.PrevTail;
            expected = last.PrevExpected;
            candidateSig = null;
            stableTicks = 0;
            missCount = 0;
            last.Dispose();
            return true;
        }
    }

    public Bitmap Build(bool releaseSlices)
    {
        lock (sync)
        {
            Bitmap result = new Bitmap(area.Width, length + area.Height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(result))
            {
                if (prev != null)
                    g.DrawImageUnscaled(prev, 0, length);

                int y = 0;
                for (int i = 0; i < segments.Count; i++)
                {
                    Segment seg = segments[i];
                    if (seg.Slice != null)
                    {
                        g.DrawImageUnscaled(seg.Slice, 0, y);
                        y += seg.Slice.Height;
                        if (releaseSlices)
                        {
                            seg.Dispose();
                        }
                    }
                }
            }
            if (releaseSlices)
            {
                segments.Clear();
                if (prev != null) { prev.Dispose(); prev = null; }
            }
            return result;
        }
    }

    public Bitmap Build()
    {
        return Build(false);
    }

    public Bitmap BuildThumbnail(int targetW, int maxViewH, out int scaledTotalH)
    {
        lock (sync)
        {
            int totalH = length + area.Height;
            double sc = (double)targetW / Math.Max(1, area.Width);
            scaledTotalH = Math.Max(1, (int)Math.Round(totalH * sc));
            int viewH = Math.Max(1, Math.Min(scaledTotalH, maxViewH));

            double srcTopPx = scaledTotalH > maxViewH ? (totalH - maxViewH / sc) : 0.0;
            Bitmap thumb = new Bitmap(Math.Max(1, targetW), viewH, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(thumb))
            {
                g.Clear(Color.FromArgb(14, 24, 35));
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;

                if (prev != null)
                {
                    float py = (float)((length - srcTopPx) * sc);
                    float ph = (float)(prev.Height * sc);
                    g.DrawImage(prev, new RectangleF(0, py, targetW, ph),
                        new RectangleF(0, 0, prev.Width, prev.Height), GraphicsUnit.Pixel);
                }

                int segY = 0;
                for (int i = 0; i < segments.Count; i++)
                {
                    Bitmap slice = segments[i].Slice;
                    if (slice == null) continue;
                    int segEnd = segY + slice.Height;
                    if (segEnd > srcTopPx)
                    {
                        float sy = (float)((segY - srcTopPx) * sc);
                        float sh = (float)(slice.Height * sc);
                        g.DrawImage(slice, new RectangleF(0, sy, targetW, sh),
                            new RectangleF(0, 0, slice.Width, slice.Height), GraphicsUnit.Pixel);
                    }
                    segY = segEnd;
                }
            }
            return thumb;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            ClearPendingLocked();
            foreach (Segment seg in segments) seg.Dispose();
            segments.Clear();
            if (prev != null) { prev.Dispose(); prev = null; }
        }
    }

    public bool Run(Font font)
    {
        return Run(font, null);
    }

    public bool Run(Font font, Action hideOverlay)
    {
        using (DimSurroundForm dim = new DimSurroundForm(area))
        using (LivePreviewForm preview = new LivePreviewForm(area, font))
        using (ManualBar ui = new ManualBar(area, font))
        {
            Action<string, bool> pushPreview = delegate(string shortState, bool ok)
            {
                if (preview.IsDisposed || !preview.IsHandleCreated) return;
                int scaledH;
                Bitmap thumb = BuildThumbnail(preview.CanvasWidth, preview.CanvasHeight, out scaledH);
                int hNow = Height;
                int cntNow = SegmentCount;
                try
                {
                    preview.BeginInvoke((MethodInvoker)delegate
                    {
                        if (!preview.IsDisposed) preview.UpdateSnapshot(thumb, area.Width, hNow, cntNow, scaledH, shortState, ok);
                        else thumb.Dispose();
                    });
                }
                catch { thumb.Dispose(); }
            };

            ui.UndoRequested += delegate
            {
                if (UndoLast())
                {
                    ui.UpdateState(Height, SegmentCount, CanUndo, "已撤销上段 · 继续下滚");
                    pushPreview("已撤销上段", true);
                }
            };

            // Show dark surround + control bar + live preview BEFORE hiding OverlayForm so surroundings stay dark with zero flash
            dim.Show();
            preview.Show();
            ui.Show();
            Application.DoEvents();
            if (hideOverlay != null) hideOverlay();
            Application.DoEvents();
            Thread.Sleep(200);
            if (ui.Cancelled) return false;

            First(Grab());
            ui.UpdateState(Height, 0, false, "在框内向下滚动鼠标");
            {
                int scaledH;
                Bitmap firstThumb = BuildThumbnail(preview.CanvasWidth, preview.CanvasHeight, out scaledH);
                preview.UpdateSnapshot(firstThumb, area.Width, Height, 0, scaledH, "等待向下滚动", true);
            }

            // Dedicated high-frequency (~60fps) background capture & match loop to handle fast scrolling cleanly
            bool stopWorker = false;
            Thread worker = new Thread(delegate()
            {
                bool reachedLimit = false;
                while (!stopWorker && !ui.Cancelled && !ui.Done)
                {
                    if (reachedLimit)
                    {
                        Thread.Sleep(40);
                        continue;
                    }

                    int curH = Height;
                    if (curH + area.Height > MaxHeightPx || (long)(curH + area.Height) * area.Width > MaxPixels)
                    {
                        reachedLimit = true;
                        if (!ui.IsDisposed && ui.IsHandleCreated)
                        {
                            int cntNow = SegmentCount;
                            bool canU = CanUndo;
                            try
                            {
                                ui.BeginInvoke((MethodInvoker)delegate
                                {
                                    if (!ui.IsDisposed) ui.UpdateState(curH, cntNow, canU, "已达高度上限，请点完成");
                                });
                            }
                            catch { }
                        }
                        pushPreview("已达上限", true);
                        continue;
                    }

                    Bitmap frame = null;
                    try { frame = Grab(); }
                    catch
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    int d = AddDebounced(frame);
                    string msg = null;
                    bool stitched = false;
                    bool missed = false;
                    if (d > 0)
                    {
                        missCount = 0;
                        msg = "已拼接 · 继续向下滚动";
                        stitched = true;
                    }
                    else if (d == -1)
                    {
                        if (++missCount >= 6)
                        {
                            msg = "滚动过快未接上 · 请稍往回滚";
                            missed = true;
                        }
                    }
                    else if (d == 0 && missCount > 0)
                    {
                        missCount = 0;
                        msg = "在框内向下滚动鼠标";
                    }

                    if (stitched)
                    {
                        pushPreview("拼接中", true);
                    }
                    else if (missed && !preview.IsDisposed && preview.IsHandleCreated)
                    {
                        try
                        {
                            preview.BeginInvoke((MethodInvoker)delegate
                            {
                                if (!preview.IsDisposed) preview.UpdateStatusOnly("滚太快，请稍回滚", false);
                            });
                        }
                        catch { }
                    }

                    if (msg != null && !ui.IsDisposed && ui.IsHandleCreated)
                    {
                        int hNow = Height;
                        int cntNow = SegmentCount;
                        bool canU = CanUndo;
                        try
                        {
                            ui.BeginInvoke((MethodInvoker)delegate
                            {
                                if (!ui.IsDisposed) ui.UpdateState(hNow, cntNow, canU, msg);
                            });
                        }
                        catch { }
                    }

                    Thread.Sleep(16);
                }
            });
            worker.IsBackground = true;
            worker.Start();

            while (!ui.LoopEnded && !ui.Cancelled && !ui.Done)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }

            stopWorker = true;
            worker.Join(800);

            // Commit any buffered final settled frame before building result
            lock (sync)
            {
                if (ui.Done && !ui.Cancelled && pendingFrame != null && pendingSig != null && pendingDy >= 1)
                {
                    Bitmap pf = pendingFrame;
                    byte[] ps = pendingSig;
                    int pd = pendingDy;
                    pendingFrame = null;
                    pendingSig = null;
                    pendingDy = 0;
                    CommitLocked(pf, ps, pd);
                }
            }

            return ui.Done && !ui.Cancelled;
        }
    }
}

sealed class DimSurroundForm : Form
{
    private Region dimRegion;

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public DimSurroundForm(Rectangle captureArea)
    {
        Rectangle vs = SystemInformation.VirtualScreen;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopMost = true;
        ShowInTaskbar = false;
        Bounds = vs;
        BackColor = Color.FromArgb(5, 13, 24);
        Opacity = 0.42;

        Rectangle hole = captureArea;
        hole.Offset(-vs.X, -vs.Y);
        hole.Inflate(2, 2);

        dimRegion = new Region(new Rectangle(0, 0, vs.Width, vs.Height));
        dimRegion.Exclude(hole);
        Region = dimRegion;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Win32.ExcludeFromCapture(Handle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && dimRegion != null)
        {
            dimRegion.Dispose();
            dimRegion = null;
        }
        base.Dispose(disposing);
    }
}

sealed class LivePreviewForm : Form
{
    private static readonly Color Mint = Color.FromArgb(86, 237, 204);
    private static readonly Color Dark = Color.FromArgb(19, 32, 46);
    private static readonly Color Amber = Color.FromArgb(255, 196, 60);

    private readonly float scale;
    private readonly Font titleFont;
    private readonly Font infoFont;
    private readonly Rectangle canvasRect;

    private Bitmap snapshot;
    private int imgWidth;
    private int imgHeight;
    private int segCount;
    private int scaledTotalH;
    private string stateText = "准备中";
    private bool stateOk = true;

    public int CanvasWidth { get { return Math.Max(40, canvasRect.Width); } }
    public int CanvasHeight { get { return Math.Max(40, canvasRect.Height); } }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public LivePreviewForm(Rectangle captureArea, Font baseFont)
    {
        Rectangle scr = Screen.FromRectangle(captureArea).Bounds;
        scale = Win32.GetDpiScaleAt(new Point(captureArea.Left + captureArea.Width / 2, captureArea.Top + captureArea.Height / 2));

        titleFont = new Font("Microsoft YaHei UI", Math.Max(11.5f, 12.5f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
        infoFont = new Font("Microsoft YaHei UI", Math.Max(10.5f, 11.5f * scale), FontStyle.Regular, GraphicsUnit.Pixel);

        int w = U(216);
        int h = Math.Max(U(260), Math.Min(captureArea.Height, scr.Height - U(110)));
        int gap = U(12);
        int x;
        if (captureArea.Right + gap + w <= scr.Right - U(8))
            x = captureArea.Right + gap;
        else if (captureArea.Left - gap - w >= scr.Left + U(8))
            x = captureArea.Left - gap - w;
        else
            x = scr.Right - w - U(12);

        int y = Math.Max(scr.Top + U(8), Math.Min(captureArea.Top, scr.Bottom - h - U(8)));

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Dark;
        Bounds = new Rectangle(x, y, w, h);

        int pad = U(6);
        int headerH = U(28);
        int footerH = U(26);
        canvasRect = new Rectangle(pad, headerH, w - pad * 2, Math.Max(40, h - headerH - footerH));
        imgWidth = captureArea.Width;
        imgHeight = captureArea.Height;
    }

    private int U(int v) { return (int)Math.Round(v * scale); }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Win32.ExcludeFromCapture(Handle);
    }

    public void UpdateSnapshot(Bitmap newBmp, int w, int h, int count, int totalScaledPx, string status, bool ok)
    {
        Bitmap old = snapshot;
        snapshot = newBmp;
        imgWidth = w;
        imgHeight = h;
        segCount = count;
        scaledTotalH = totalScaledPx;
        stateText = status;
        stateOk = ok;
        if (old != null) old.Dispose();
        Invalidate();
    }

    public void UpdateStatusOnly(string status, bool ok)
    {
        stateText = status;
        stateOk = ok;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Dark);

        using (Pen border = new Pen(stateOk ? Mint : Amber, Math.Max(1.5f, 1.5f * scale)))
            g.DrawRectangle(border, 1, 1, Width - 2, Height - 2);

        Rectangle hdrLeft = new Rectangle(U(8), U(4), Width - U(72), U(22));
        Rectangle hdrRight = new Rectangle(Width - U(64), U(4), U(56), U(22));
        TextRenderer.DrawText(g, "实时预览", titleFont, hdrLeft, Mint, Dark,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(g, segCount + " 段", infoFont, hdrRight, Color.FromArgb(180, 198, 212), Dark,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        using (Brush bg = new SolidBrush(Color.FromArgb(12, 20, 30)))
            g.FillRectangle(bg, canvasRect);

        if (snapshot != null)
        {
            int drawH = Math.Min(snapshot.Height, canvasRect.Height);
            Rectangle dest = new Rectangle(canvasRect.X, canvasRect.Y, canvasRect.Width, drawH);
            g.DrawImage(snapshot, dest, new Rectangle(0, 0, snapshot.Width, drawH), GraphicsUnit.Pixel);

            // Subtle scroll indicator on right edge when image exceeds preview height
            if (scaledTotalH > canvasRect.Height)
            {
                int barW = Math.Max(3, U(4));
                int thumbH = Math.Max(U(20), (int)((double)canvasRect.Height * canvasRect.Height / scaledTotalH));
                Rectangle thumb = new Rectangle(canvasRect.Right - barW - 1, canvasRect.Bottom - thumbH - 1, barW, thumbH);
                using (Brush tb = new SolidBrush(Color.FromArgb(190, Mint)))
                    g.FillRectangle(tb, thumb);
            }
        }

        using (Pen cb = new Pen(Color.FromArgb(60, 160, 180, 195), 1))
            g.DrawRectangle(cb, canvasRect.X, canvasRect.Y, canvasRect.Width - 1, canvasRect.Height - 1);

        int footY = canvasRect.Bottom + U(3);
        int footH = Height - footY - U(3);
        Rectangle footLeft = new Rectangle(U(8), footY, Width / 2, footH);
        Rectangle footRight = new Rectangle(Width / 2, footY, Width / 2 - U(8), footH);

        TextRenderer.DrawText(g, stateText, infoFont, footLeft, stateOk ? Color.White : Amber, Dark,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, imgWidth + "×" + imgHeight, infoFont, footRight, Mint, Dark,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (snapshot != null) { snapshot.Dispose(); snapshot = null; }
            titleFont.Dispose();
            infoFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class ManualBar : Form
{
    public bool Cancelled;
    public bool Done;
    public bool LoopEnded;
    public event Action UndoRequested;

    private readonly Rectangle box;
    private readonly Rectangle bar;
    private readonly Rectangle btnDone;
    private readonly Rectangle btnCancel;
    private readonly Rectangle btnUndo;
    private readonly int targetWidth;
    private readonly bool inside;

    private bool hkDone;
    private bool hkCancel;
    private bool canUndo;
    private int hoverBtn = -1; // 0=undo, 1=cancel, 2=done
    private string status = "准备中";
    private Region currentRegion;

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public ManualBar(Rectangle r, Font font)
    {
        Font = font;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;

        Rectangle s = Screen.FromRectangle(r).Bounds;
        int u = Math.Max(16, font.Height);
        int h = (int)(2.2 * u) + 6;
        int w = Math.Min(s.Width - 16, 30 * u);
        int x = Math.Max(s.Left + 8, Math.Min(r.Right - w, s.Right - w - 8));
        int y = r.Bottom + 6;
        if (y + h > s.Bottom - 6) y = r.Top - 6 - h;
        if (y < s.Top + 6)
        {
            inside = true;
            y = s.Bottom - h - 8;
        }

        bar = new Rectangle(x, y, w, h);
        Rectangle outline = Rectangle.Inflate(r, 2, 2);
        Rectangle bounds = Rectangle.Union(outline, bar);
        Bounds = bounds;

        box = outline;
        box.Offset(-bounds.X, -bounds.Y);
        bar.Offset(-bounds.X, -bounds.Y);
        targetWidth = r.Width;

        int pad = 5;
        int bh = h - pad * 2;
        int doneW = (int)(4.8 * u);
        int cancelW = (int)(3.6 * u);
        int undoW = (int)(4.8 * u);

        btnDone = new Rectangle(bar.Right - pad - doneW, bar.Y + pad, doneW, bh);
        btnCancel = new Rectangle(btnDone.X - pad - cancelW, bar.Y + pad, cancelW, bh);
        btnUndo = new Rectangle(btnCancel.X - pad - undoW, bar.Y + pad, undoW, bh);

        BackColor = Color.FromArgb(86, 237, 204);
        ApplyRegion(true);
    }

    private void ApplyRegion(bool includeBar)
    {
        Region rg = new Region(box);
        rg.Exclude(Rectangle.Inflate(box, -2, -2));
        if (includeBar) rg.Union(bar);
        Region old = currentRegion;
        currentRegion = rg;
        Region = rg;
        if (old != null) old.Dispose();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Non-intrusive hotkeys: Ctrl+Enter finishes, Shift+Esc cancels (does not hijack bare Enter/Esc globally)
        hkDone = Win32.RegisterHotKey(Handle, 1, Win32.MOD_CONTROL | Win32.MOD_NOREPEAT, (uint)Keys.Enter);
        hkCancel = Win32.RegisterHotKey(Handle, 2, Win32.MOD_SHIFT | Win32.MOD_NOREPEAT, (uint)Keys.Escape);

        bool excluded = Win32.ExcludeFromCapture(Handle);
        if (inside && !excluded)
        {
            if (!hkDone || !hkCancel)
            {
                Cancelled = true;
                CloseLoop();
                MessageBox.Show("当前系统不支持穿透排除，请在选区上方或下方留出工具栏空间。", "1m截图");
                return;
            }
            ApplyRegion(false);
        }
        Invalidate();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (hkDone) Win32.UnregisterHotKey(Handle, 1);
        if (hkCancel) Win32.UnregisterHotKey(Handle, 2);
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && currentRegion != null)
        {
            currentRegion.Dispose();
            currentRegion = null;
        }
        base.Dispose(disposing);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32.WM_HOTKEY)
        {
            if (m.WParam.ToInt32() == 1) Done = true;
            else Cancelled = true;
            CloseLoop();
            return;
        }
        base.WndProc(ref m);
    }

    public void CloseLoop()
    {
        LoopEnded = true;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!Done) Cancelled = true;
        LoopEnded = true;
        base.OnFormClosing(e);
    }

    private int HitButton(Point pt)
    {
        if (btnDone.Contains(pt)) return 2;
        if (btnCancel.Contains(pt)) return 1;
        if (btnUndo.Contains(pt) && canUndo) return 0;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = HitButton(e.Location);
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
        if (h != hoverBtn)
        {
            hoverBtn = h;
            Invalidate(bar);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (hoverBtn != -1)
        {
            hoverBtn = -1;
            Invalidate(bar);
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        int h = HitButton(e.Location);
        if (h == 2) { Done = true; CloseLoop(); }
        else if (h == 1) { Cancelled = true; CloseLoop(); }
        else if (h == 0 && UndoRequested != null) UndoRequested();
    }

    public void UpdateState(int h, int count, bool undoAvailable, string message)
    {
        string label = message + "  " + targetWidth + "×" + h + (count > 0 ? " (" + count + "段)" : "");
        if (status != label || canUndo != undoAvailable)
        {
            status = label;
            canUndo = undoAvailable;
            Invalidate(bar);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color dark = Color.FromArgb(19, 32, 46);
        Color mint = BackColor;

        using (Brush b = new SolidBrush(dark)) g.FillRectangle(b, bar);
        using (Pen border = new Pen(Color.FromArgb(90, 160, 180, 195), 1))
            g.DrawRectangle(border, bar.X, bar.Y, bar.Width - 1, bar.Height - 1);

        Color doneBg = hoverBtn == 2 ? Color.FromArgb(116, 245, 218) : mint;
        Color cancelBg = hoverBtn == 1 ? Color.FromArgb(53, 67, 85) : dark;
        Color undoBg = (hoverBtn == 0 && canUndo) ? Color.FromArgb(53, 67, 85) : dark;

        using (Brush b = new SolidBrush(doneBg)) g.FillRectangle(b, btnDone);
        if (hoverBtn == 1)
            using (Brush b = new SolidBrush(cancelBg)) g.FillRectangle(b, btnCancel);
        if (hoverBtn == 0 && canUndo)
            using (Brush b = new SolidBrush(undoBg)) g.FillRectangle(b, btnUndo);

        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(g, status, Font, new Rectangle(bar.X + 8, bar.Y, btnUndo.Left - bar.X - 12, bar.Height), Color.White, dark,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, "撤销上段", Font, btnUndo, canUndo ? Color.White : Color.FromArgb(110, 125, 140), undoBg, flags);
        TextRenderer.DrawText(g, "取消", Font, btnCancel, Color.White, cancelBg, flags);
        TextRenderer.DrawText(g, "完成", Font, btnDone, dark, doneBg, flags);
    }
}
