using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

class TestOverlay : OverlayForm
{
    public TestOverlay(Bitmap b, List<Rectangle> wins)
        : base(b, new Rectangle(0, 0, b.Width, b.Height), wins, "Ctrl+Alt+A") { }

    public void MouseDownAt(int x, int y, MouseButtons btn)
    {
        OnMouseDown(new MouseEventArgs(btn, 1, x, y, 0));
    }

    public void MouseMoveTo(int x, int y, MouseButtons btn)
    {
        OnMouseMove(new MouseEventArgs(btn, 0, x, y, 0));
    }

    public void MouseUpAt(int x, int y, MouseButtons btn)
    {
        OnMouseUp(new MouseEventArgs(btn, 1, x, y, 0));
    }

    public void Drag(int x1, int y1, int x2, int y2)
    {
        MouseDownAt(x1, y1, MouseButtons.Left);
        MouseMoveTo(x2, y2, MouseButtons.Left);
        MouseUpAt(x2, y2, MouseButtons.Left);
    }

    public void PressKey(Keys keyData)
    {
        OnKeyDown(new KeyEventArgs(keyData));
    }

    public void PaintTo(Bitmap target)
    {
        using (Graphics g = Graphics.FromImage(target))
            OnPaint(new PaintEventArgs(g, ClientRectangle));
    }

    public Rectangle CurrentSelection
    {
        get
        {
            FieldInfo fi = typeof(OverlayForm).GetField("sel", BindingFlags.NonPublic | BindingFlags.Instance);
            return (Rectangle)fi.GetValue(this);
        }
    }

    public Rectangle CurrentViewRect
    {
        get
        {
            FieldInfo fi = typeof(OverlayForm).GetField("viewRect", BindingFlags.NonPublic | BindingFlags.Instance);
            return (Rectangle)fi.GetValue(this);
        }
    }

    public bool IsPreviewMode
    {
        get
        {
            FieldInfo fi = typeof(OverlayForm).GetField("previewMode", BindingFlags.NonPublic | BindingFlags.Instance);
            return (bool)fi.GetValue(this);
        }
    }

    public bool IsFullscreen
    {
        get
        {
            FieldInfo fi = typeof(OverlayForm).GetField("isFullscreen", BindingFlags.NonPublic | BindingFlags.Instance);
            return (bool)fi.GetValue(this);
        }
    }

    public float CurrentZoom
    {
        get
        {
            FieldInfo fi = typeof(OverlayForm).GetField("viewZoom", BindingFlags.NonPublic | BindingFlags.Instance);
            return (float)fi.GetValue(this);
        }
    }
}

static class SelfTest
{
    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }

    [STAThread]
    static int Main()
    {
        try
        {
            TestScrollStitchingAndUndo();
            TestSelectionAnnotationsAndBugs();
            TestSaveFormatByExtension();
            TestClipboardImageAndFileDrop();
            TestConfigAndAutoSave();
            Console.WriteLine("ALL TESTS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            return 1;
        }
    }

    static void TestScrollStitchingAndUndo()
    {
        using (Bitmap page = new Bitmap(760, 3200, PixelFormat.Format32bppRgb))
        {
            using (Graphics g = Graphics.FromImage(page))
            {
                g.Clear(Color.White);
                for (int i = 0; i < 110; i++)
                {
                    Color c = Color.FromArgb((i * 37) % 200, (i * 73) % 200, (i * 19) % 200);
                    using (Brush b = new SolidBrush(c))
                        g.DrawString("长截屏拼接验证行 " + i + " " + new string((char)('A' + i % 24), (i % 20) + 5), SystemFonts.DefaultFont, b, 24, i * 28);
                }
            }

            Func<int, Bitmap> grabFrame = delegate(int y)
            {
                Bitmap b = page.Clone(new Rectangle(0, y, 760, 720), PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(b))
                {
                    // Simulate fixed top header & bottom footer
                    g.FillRectangle(Brushes.Navy, 0, 0, 760, 56);
                    g.FillRectangle(Brushes.DarkRed, 0, 692, 760, 28);
                }
                return b;
            };

            using (ScrollShot job = new ScrollShot(new Rectangle(0, 0, 760, 720)))
            {
                job.First(grabFrame(0));
                int top = 0;
                // Include fast jumps up to 510px (>70% of 720px frame height)
                int[] deltas = { 120, 340, 510, 95, 420 };
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                foreach (int d in deltas)
                {
                    top += d;
                    int actual = job.Add(grabFrame(top));
                    Assert(actual == d, "scroll match expected " + d + " got " + actual);
                }
                sw.Stop();
                Assert(sw.ElapsedMilliseconds < 350, "fast coarse-to-fine matching should be very fast, took " + sw.ElapsedMilliseconds + "ms");

                // Overscroll teleport (zero real overlap): MUST return -1 and NOT corrupt with false match
                Assert(job.Add(grabFrame(top + 900)) == -1, "overscroll with zero overlap must be rejected");

                // Zero movement returns 0
                Assert(job.Add(grabFrame(top)) == 0, "zero movement should return 0");

                // Test UndoLast and re-stitch
                Assert(job.CanUndo, "CanUndo should be true");
                Assert(job.UndoLast(), "UndoLast should succeed");
                top -= 420;
                Assert(job.Height == top + 720, "Height after undo mismatch");

                // Test AddDebounced bridge: small deferred step (60px) followed by rapid jump (500px from buffered frame)
                Assert(job.AddDebounced(grabFrame(top + 60)) == 0, "small step should buffer");
                int bridged = job.AddDebounced(grabFrame(top + 60 + 500));
                Assert(bridged == 560, "bridge should commit buffered 60 + 500 = 560, got " + bridged);
                top += 560;

                int scaledH;
                using (Bitmap thumb = job.BuildThumbnail(180, 320, out scaledH))
                {
                    Assert(thumb.Width == 180 && thumb.Height > 0 && thumb.Height <= 320, "thumbnail size");
                    Assert(scaledH > 0, "scaledTotalH positive");
                }

                using (Bitmap result = job.Build(true))
                {
                    Assert(result.Height == top + 720, "final height mismatch");
                    for (int y = 56; y < result.Height - 28; y++)
                    {
                        for (int x = 0; x < 760; x += 4)
                        {
                            Assert(result.GetPixel(x, y) == page.GetPixel(x, y), "pixel mismatch at " + x + "," + y);
                        }
                    }
                }
            }
        }
        Console.WriteLine("OK: ScrollShot fast coarse-to-fine matching, bridge, overscroll rejection, undo & build");
    }

    static void TestSelectionAnnotationsAndBugs()
    {
        using (Bitmap bg = new Bitmap(900, 600, PixelFormat.Format32bppRgb))
        {
            using (Graphics g = Graphics.FromImage(bg))
            {
                g.Clear(Color.CornflowerBlue);
                // Checkerboard area for mosaic test
                for (int y = 200; y < 300; y += 2)
                    for (int x = 200; x < 340; x += 2)
                        bg.SetPixel(x, y, ((x + y) % 4 == 0) ? Color.Black : Color.White);
            }
            bg.SetPixel(130, 100, Color.Lime);

            List<Rectangle> fakeWins = new List<Rectangle> { new Rectangle(100, 80, 400, 300) };

            using (TestOverlay t = new TestOverlay(bg, fakeWins))
            {
                // 1. Test 1px thin line drag is discarded (fixed && -> || bug)
                t.Drag(20, 20, 120, 20);
                Assert(t.CurrentSelection.IsEmpty, "1px tall drag should be discarded");

                // 2. Test click to auto-snap window
                t.MouseMoveTo(200, 150, MouseButtons.None);
                t.MouseDownAt(200, 150, MouseButtons.Left);
                t.MouseUpAt(200, 150, MouseButtons.Left);
                Assert(t.CurrentSelection == fakeWins[0], "click should snap to hovered window");

                // Right-click resets selection
                t.MouseDownAt(200, 150, MouseButtons.Right);
                Assert(t.CurrentSelection.IsEmpty, "right-click should reset selection");

                // 3. Normal drag selection stays 1:1 in-place (not scaled preview)
                t.Drag(749, 379, 130, 100);
                Assert(!t.IsPreviewMode, "region drag should stay 1:1 in-place");
                using (Bitmap c = t.Crop())
                {
                    Assert(c.Width == 620 && c.Height == 280, "crop dimensions");
                    Assert(c.GetPixel(0, 0).ToArgb() == Color.Lime.ToArgb(), "top-left pixel");
                }

                // 4. Arrow tool (key 3) + Undo + Redo
                t.PressKey(Keys.D3);
                t.Drag(180, 170, 430, 170);
                using (Bitmap c = t.Crop()) Assert(c.GetPixel(100, 70).R > 200, "arrow drawn");

                // Clicking outside sel while in annotation mode must NOT wipe selection or annotations!
                t.MouseDownAt(2, 2, MouseButtons.Left);
                t.MouseUpAt(2, 2, MouseButtons.Left);
                Assert(!t.CurrentSelection.IsEmpty, "outside click in annotation mode must keep selection");
                using (Bitmap c = t.Crop()) Assert(c.GetPixel(100, 70).R > 200, "outside click must keep annotation");

                // Undo and Redo
                t.PressKey(Keys.Control | Keys.Z);
                using (Bitmap c = t.Crop()) Assert(c.GetPixel(100, 70).R < 200, "undo arrow");
                t.PressKey(Keys.Control | Keys.Y);
                using (Bitmap c = t.Crop()) Assert(c.GetPixel(100, 70).R > 200, "redo arrow");

                // 5. Resize left edge while annotation exists: selection shrinks AND annotation stays pinned
                t.Drag(130, 200, 150, 200);
                Assert(t.CurrentSelection.X == 150 && t.CurrentSelection.Width == 600,
                    "edge resize with annotations, got " + t.CurrentSelection);
                using (Bitmap c = t.Crop()) Assert(c.GetPixel(80, 70).R > 200, "annotation stays pinned after left-edge resize");

                // 6. Mosaic tool (key 5) over checkerboard
                t.PressKey(Keys.D5);
                t.Drag(220, 240, 320, 240);
                using (Bitmap c = t.Crop())
                {
                    Color sample = c.GetPixel(100, 140);
                    Assert(sample.R > 20 && sample.R < 235, "mosaic should blend checkerboard, got " + sample);
                }

                // 7. Reverse edge flip must not produce 0-width selection
                t.Drag(150, 200, 760, 200);
                Assert(t.CurrentSelection.Width >= 1 && t.CurrentSelection.Height >= 1, "flipped edge resize stays valid");

                // 8. Arrow key 1px nudge
                Rectangle beforeNudge = t.CurrentSelection;
                t.PressKey(Keys.Left);
                Assert(t.CurrentSelection.X == beforeNudge.X - 1, "arrow key nudge left 1px");

                // 9. Ctrl+A enters scaled-down fullscreen view, maps annotations to 1:1 full-res Crop()
                t.PressKey(Keys.Control | Keys.A);
                Assert(t.IsPreviewMode && t.IsFullscreen, "Ctrl+A should activate scaled fullscreen view");
                Rectangle vr = t.CurrentViewRect;
                Assert(vr.Width > 0 && vr.Width < bg.Width && vr.Height > 0 && vr.Height < bg.Height,
                    "fullscreen viewRect should be scaled down, got " + vr);
                t.PressKey(Keys.D3); // Arrow
                t.Drag(vr.X + vr.Width / 4, vr.Y + vr.Height / 2, vr.X + vr.Width * 3 / 4, vr.Y + vr.Height / 2);
                using (Bitmap fullCrop = t.Crop())
                {
                    Assert(fullCrop.Size == bg.Size, "fullView Crop should preserve 100% original resolution");
                    Assert(fullCrop.GetPixel(bg.Width / 2, bg.Height / 2).R > 200, "annotation drawn on scaled fullscreen view should map accurately to full-res image");
                }

                // 10. Paint preview snapshot without throwing
                using (Bitmap view = new Bitmap(900, 600))
                    t.PaintTo(view);
            }
        }
        Console.WriteLine("OK: Selection, Auto-snap, Mosaic, Arrow, Undo/Redo, Resize-with-marks, Nudge");
    }

    static void TestSaveFormatByExtension()
    {
        string tmpDir = Path.GetTempPath();
        string jpgPath = Path.Combine(tmpDir, "1msnap_test_" + Guid.NewGuid().ToString("N") + ".jpg");
        string pngPath = Path.Combine(tmpDir, "1msnap_test_" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            using (Bitmap b = new Bitmap(32, 32, PixelFormat.Format32bppRgb))
            {
                // Even if filterIndex=1 (PNG), saving to .jpg must write real JPEG header (FF D8)
                Win32.SaveImageByExtension(b, jpgPath, 1);
                byte[] jpgHdr = File.ReadAllBytes(jpgPath);
                Assert(jpgHdr.Length > 2 && jpgHdr[0] == 0xFF && jpgHdr[1] == 0xD8, "JPEG header mismatch");

                Win32.SaveImageByExtension(b, pngPath, 2);
                byte[] pngHdr = File.ReadAllBytes(pngPath);
                Assert(pngHdr.Length > 4 && pngHdr[0] == 0x89 && pngHdr[1] == 0x50, "PNG header mismatch");
            }
        }
        finally
        {
            if (File.Exists(jpgPath)) File.Delete(jpgPath);
            if (File.Exists(pngPath)) File.Delete(pngPath);
        }
        Console.WriteLine("OK: Save format matches actual file extension");
    }

    static void TestClipboardImageAndFileDrop()
    {
        using (Bitmap b = new Bitmap(48, 32, PixelFormat.Format32bppRgb))
        {
            using (Graphics g = Graphics.FromImage(b)) g.Clear(Color.Teal);
            Win32.CopyImageToClipboard(b);
        }
        Assert(Clipboard.ContainsImage(), "clipboard should contain image");
        Assert(Clipboard.ContainsFileDropList(), "clipboard should contain FileDrop list for folder paste");
        var files = Clipboard.GetFileDropList();
        Assert(files != null && files.Count == 1 && File.Exists(files[0]), "temp PNG file should exist");
        byte[] hdr = File.ReadAllBytes(files[0]);
        Assert(hdr.Length > 4 && hdr[0] == 0x89 && hdr[1] == 0x50, "temp file should be valid PNG");
        Console.WriteLine("OK: Clipboard supports both image paste and folder FileDrop paste");
    }

    static void TestConfigAndAutoSave()
    {
        string dir = Path.Combine(Path.GetTempPath(), "1msnap_cfgtest_" + Guid.NewGuid().ToString("N"));
        string ini = Path.Combine(dir, "config.ini");
        try
        {
            AppConfig emptyCfg = new AppConfig();
            Assert(!emptyCfg.HasSaveDir, "fresh AppConfig should start with unset SaveDir so first Save prompts");

            AppConfig cfg = new AppConfig();
            cfg.HotkeyMods = Win32.MOD_CONTROL | Win32.MOD_SHIFT;
            cfg.HotkeyKey = Keys.S;
            cfg.AutoSave = true;
            cfg.SaveDir = dir;
            cfg.Save(ini);

            AppConfig loaded = new AppConfig();
            loaded.Load(ini);
            Assert(loaded.HotkeyMods == cfg.HotkeyMods && loaded.HotkeyKey == cfg.HotkeyKey, "hotkey config roundtrip");
            Assert(loaded.AutoSave, "autoSave config roundtrip");
            Assert(loaded.SaveDir == dir, "saveDir config roundtrip");

            using (Bitmap b = new Bitmap(24, 24, PixelFormat.Format32bppRgb))
            {
                string saved = loaded.TryAutoSave(b, false);
                Assert(!string.IsNullOrEmpty(saved) && File.Exists(saved), "TryAutoSave should write PNG");
                string quickSaved = loaded.SaveToDefaultDir(b, false, null);
                Assert(!string.IsNullOrEmpty(quickSaved) && File.Exists(quickSaved), "SaveToDefaultDir should write PNG without dialog when SaveDir is set");
            }
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
        Console.WriteLine("OK: AppConfig persistence and AutoSave");
    }
}
