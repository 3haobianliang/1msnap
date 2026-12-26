using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

class OverlayForm : Form
{
    private Bitmap bg;
    private MosaicCache mosaic;
    private List<Rectangle> windowRects;
    private readonly Rectangle virtualArea;
    private readonly string hotkeyHint;
    private readonly IntPtr hostHwnd;
    private readonly AppConfig config;
    private readonly Action<string> onSaved;

    private Rectangle sel;
    private Rectangle oldSel;
    private Rectangle snapRect;
    private Rectangle bar;
    private Rectangle subBar;
    private Rectangle viewRect;
    private Rectangle oldViewRect;
    private bool previewMode;
    private bool isFullscreen;
    private float viewZoom = 1f;

    private Point start;
    private Point mouse;
    private int mode; // 0=idle, 1=selecting, 2=moving, 3=drawing, >=16=resizing edge bitmask
    private ToolKind tool = ToolKind.Move;
    private int hoverBtn = -1;
    private int hoverSub = -1; // 0..2 = sizes, 10..15 = colors
    private int colorIndex;
    private int sizeLevel = 1;
    private string toastMsg;
    private int toastTicks;

    private readonly List<Stroke> marks = new List<Stroke>();
    private readonly List<Stroke> redo = new List<Stroke>();
    private readonly Dictionary<int, Font> fontCache = new Dictionary<int, Font>();
    private readonly TextBox textEditor;
    private Font textEditorFont;
    private Point textAnchorLocal;
    private Timer toastTimer;

    private static readonly Color Mint = Color.FromArgb(86, 237, 204);
    private static readonly Color Dark = Color.FromArgb(19, 32, 46);

    private static readonly string[] BtnNames =
    {
        "移动", "方框", "箭头", "画笔", "马赛克", "文字", "撤销", "重做", "长截屏", "保存", "另存", "取消", "复制"
    };
    private static readonly string[] BtnTips =
    {
        "拖动选区 (1)", "矩形标注 (2 · Shift正方)", "箭头标注 (3 · Shift对齐)",
        "自由画笔 (4)", "马赛克打码 (5)", "文字标注 (6)",
        "撤销  Ctrl+Z", "重做  Ctrl+Y", "手动长截屏  L",
        "默认保存  Ctrl+S", "临时另存  Ctrl+Shift+S", "退出  Esc", "复制  Enter"
    };
    private static readonly int[] BtnBaseWidths =
    {
        44, 44, 44, 44, 56, 44, 44, 44, 56, 44, 44, 44, 62
    };

    private Rectangle[] btnRects = new Rectangle[13];
    private Rectangle[] sizeRects = new Rectangle[3];
    private Rectangle[] colorRects = new Rectangle[Stroke.Palette.Length];

    public OverlayForm(Bitmap capturedBg, Rectangle area, List<Rectangle> windows, string hotkeyLabel)
        : this(capturedBg, area, windows, hotkeyLabel, IntPtr.Zero, null, null) { }

    public OverlayForm(Bitmap capturedBg, Rectangle area, List<Rectangle> windows, string hotkeyLabel, IntPtr ownerHostHwnd, AppConfig appConfig, Action<string> savedCallback)
    {
        bg = capturedBg;
        mosaic = new MosaicCache(bg);
        virtualArea = area;
        windowRects = windows ?? new List<Rectangle>();
        hotkeyHint = string.IsNullOrEmpty(hotkeyLabel) ? "" : (" · 快捷键 " + hotkeyLabel);
        hostHwnd = ownerHostHwnd;
        config = appConfig ?? new AppConfig();
        onSaved = savedCallback;

        Text = "1m截图";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = area;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        KeyPreview = true;

        Point cur = Control.MousePosition;
        mouse = new Point(cur.X - area.X, cur.Y - area.Y);

        textEditor = new TextBox
        {
            Visible = false,
            Multiline = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(24, 34, 48),
            ForeColor = Stroke.Palette[0],
            AcceptsReturn = true
        };
        textEditor.KeyDown += TextEditor_KeyDown;
        textEditor.LostFocus += delegate { CommitTextEditor(); };
        Controls.Add(textEditor);

        toastTimer = new Timer { Interval = 200 };
        toastTimer.Tick += delegate
        {
            if (toastTicks > 0)
            {
                toastTicks--;
                if (toastTicks == 0)
                {
                    toastMsg = null;
                    toastTimer.Stop();
                    Invalidate();
                }
            }
        };

        UpdateSnapTarget();
        Shown += delegate
        {
            Bounds = virtualArea;
            Activate();
            Focus();
        };
    }

    private bool Ready { get { return sel.Width > 0 && sel.Height > 0; } }
    private Rectangle DisplayRect { get { return previewMode ? viewRect : sel; } }

    public void EnterFullscreenView()
    {
        ResetSelection();
        sel = new Rectangle(Point.Empty, bg.Size);
        EnterPreviewMode(true);
    }

    private void EnterPreviewMode(bool fullscreen)
    {
        previewMode = true;
        isFullscreen = fullscreen;
        ComputePreviewLayout(0f);
        LayoutBar();
        Invalidate();
    }

    private void ComputePreviewLayout(float customZoom)
    {
        if (!Ready) return;
        Point anchorPt = isFullscreen ? mouse : new Point(sel.X + sel.Width / 2, sel.Y + sel.Height / 2);
        Rectangle scr = ActiveScreenLocal(anchorPt);
        float s = ScaleAt(anchorPt);
        double maxW = Math.Max(200, scr.Width * 0.84);
        double maxH = Math.Max(160, scr.Height - U(155, s));
        double fit = Math.Min(maxW / Math.Max(1, sel.Width), maxH / Math.Max(1, sel.Height));
        float defaultZoom = (float)Math.Min(0.84, Math.Max(0.20, fit));
        float maxZoom = isFullscreen ? 0.95f : (float)Math.Min(2.0, Math.Max(0.95, fit * 1.15));

        viewZoom = customZoom > 0f ? Math.Max(0.25f, Math.Min(maxZoom, customZoom)) : defaultZoom;
        int dispW = Math.Max(1, (int)Math.Round(sel.Width * viewZoom));
        int dispH = Math.Max(1, (int)Math.Round(sel.Height * viewZoom));

        int topMargin = U(42, s);
        int bottomReserve = U(104, s);
        int vx = scr.Left + (scr.Width - dispW) / 2;
        int vy = scr.Top + topMargin + Math.Max(0, (scr.Height - topMargin - bottomReserve - dispH) / 2);
        vy = Fit(vy, scr.Top + U(8, s), Math.Max(scr.Top + U(8, s), scr.Bottom - dispH - U(8, s)));
        viewRect = new Rectangle(vx, vy, dispW, dispH);
    }

    private Rectangle ActiveScreenLocal(Point clientPt)
    {
        Point screenPt = new Point(virtualArea.X + clientPt.X, virtualArea.Y + clientPt.Y);
        Rectangle r = Screen.FromPoint(screenPt).Bounds;
        r.Offset(-virtualArea.X, -virtualArea.Y);
        Rectangle clipped = Rectangle.Intersect(r, new Rectangle(Point.Empty, bg.Size));
        return clipped.IsEmpty ? new Rectangle(Point.Empty, bg.Size) : clipped;
    }

    private Rectangle ActiveScreenLocal(Rectangle clientRect)
    {
        Rectangle sr = new Rectangle(virtualArea.X + clientRect.X, virtualArea.Y + clientRect.Y,
            Math.Max(1, clientRect.Width), Math.Max(1, clientRect.Height));
        Rectangle r = Screen.FromRectangle(sr).Bounds;
        r.Offset(-virtualArea.X, -virtualArea.Y);
        Rectangle clipped = Rectangle.Intersect(r, new Rectangle(Point.Empty, bg.Size));
        return clipped.IsEmpty ? new Rectangle(Point.Empty, bg.Size) : clipped;
    }

    private float ScaleAt(Point clientPt)
    {
        Point screenPt = new Point(virtualArea.X + clientPt.X, virtualArea.Y + clientPt.Y);
        Rectangle scr = Screen.FromPoint(screenPt).Bounds;
        float s = Win32.GetDpiScaleAt(screenPt);
        return Math.Max(0.85f, Math.Min(s, scr.Width / 700f));
    }

    private float ScaleForSelection()
    {
        if (!Ready) return ScaleAt(mouse);
        Rectangle r = DisplayRect;
        Point center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        return ScaleAt(center);
    }

    private static int U(int v, float s) { return (int)Math.Round(v * s); }
    private static int Fit(int v, int lo, int hi) { return Math.Max(lo, Math.Min(v, hi)); }

    private Font GetUiFont(float scale, float basePx, FontStyle style)
    {
        int px = Math.Max(10, (int)Math.Round(basePx * scale));
        int key = px * 10 + (int)style;
        Font f;
        if (!fontCache.TryGetValue(key, out f))
        {
            f = new Font("Microsoft YaHei UI", px, style, GraphicsUnit.Pixel);
            fontCache[key] = f;
        }
        return f;
    }

    private void ShowToast(string msg)
    {
        toastMsg = msg;
        toastTicks = 8; // ~1.6s
        toastTimer.Start();
        Invalidate();
    }

    private void UpdateSnapTarget()
    {
        snapRect = Rectangle.Empty;
        if (Ready || mode != 0) return;
        for (int i = 0; i < windowRects.Count; i++)
        {
            if (windowRects[i].Contains(mouse))
            {
                snapRect = windowRects[i];
                break;
            }
        }
    }

    private void LayoutBar()
    {
        if (!Ready)
        {
            bar = Rectangle.Empty;
            subBar = Rectangle.Empty;
            return;
        }

        Rectangle anchor = DisplayRect;
        float s = ScaleForSelection();
        Rectangle scr = ActiveScreenLocal(anchor);
        int pad = U(6, s);
        int gapBtn = U(2, s);
        int btnH = U(34, s);
        int barH = btnH + pad * 2;

        int totalW = pad * 2;
        for (int i = 0; i < BtnBaseWidths.Length; i++)
            totalW += U(BtnBaseWidths[i], s) + (i > 0 ? gapBtn : 0);

        bool needSub = (tool >= ToolKind.Rect && tool <= ToolKind.Text);
        int subH = needSub ? U(34, s) : 0;
        int subGap = needSub ? U(5, s) : 0;
        int gap = U(8, s);

        // Place main bar + optional sub-bar cleanly below or above anchor inside current monitor
        int y = anchor.Bottom + gap;
        bool subBelow = true;
        if (y + barH + subGap + subH > scr.Bottom - gap)
        {
            y = anchor.Top - gap - barH;
            subBelow = false;
            if (y - subGap - subH < scr.Top + gap)
            {
                y = Math.Min(anchor.Bottom, scr.Bottom) - gap - barH;
                subBelow = false;
            }
        }

        int preferredX = previewMode ? (anchor.Left + (anchor.Width - totalW) / 2) : (anchor.Right - totalW);
        int x = Fit(preferredX, scr.Left + gap, Math.Max(scr.Left + gap, scr.Right - gap - totalW));
        y = Fit(y, scr.Top + gap, Math.Max(scr.Top + gap, scr.Bottom - gap - barH));
        bar = new Rectangle(x, y, totalW, barH);

        int bx = bar.X + pad;
        for (int i = 0; i < BtnBaseWidths.Length; i++)
        {
            int bw = U(BtnBaseWidths[i], s);
            btnRects[i] = new Rectangle(bx, bar.Y + pad, bw, btnH);
            bx += bw + gapBtn;
        }

        if (!needSub)
        {
            subBar = Rectangle.Empty;
            return;
        }

        bool showColors = (tool != ToolKind.Mosaic);
        int swSize = U(20, s);
        int swGap = U(6, s);
        int szBtnW = U(32, s);
        int subW = pad * 2 + 3 * szBtnW + 2 * gapBtn + (showColors ? U(12, s) + Stroke.Palette.Length * (swSize + swGap) - swGap : 0);

        int subY = subBelow ? (bar.Bottom + subGap) : (bar.Top - subGap - subH);
        subY = Fit(subY, scr.Top + gap, Math.Max(scr.Top + gap, scr.Bottom - gap - subH));
        int subX = Fit(bar.X, scr.Left + gap, Math.Max(scr.Left + gap, scr.Right - gap - subW));
        subBar = new Rectangle(subX, subY, subW, subH);

        int sx = subBar.X + pad;
        int sh = subBar.Height - U(8, s);
        for (int i = 0; i < 3; i++)
        {
            sizeRects[i] = new Rectangle(sx, subBar.Y + U(4, s), szBtnW, sh);
            sx += szBtnW + gapBtn;
        }

        if (showColors)
        {
            sx += U(12, s);
            int cy = subBar.Y + (subBar.Height - swSize) / 2;
            for (int i = 0; i < Stroke.Palette.Length; i++)
            {
                colorRects[i] = new Rectangle(sx, cy, swSize, swSize);
                sx += swSize + swGap;
            }
        }
        else
        {
            for (int i = 0; i < colorRects.Length; i++)
                colorRects[i] = Rectangle.Empty;
        }
    }

    private int HitBar(Point p)
    {
        if (!bar.Contains(p)) return -1;
        for (int i = 0; i < btnRects.Length; i++)
            if (btnRects[i].Contains(p)) return i;
        return -1;
    }

    private int HitSubBar(Point p)
    {
        if (subBar.IsEmpty || !subBar.Contains(p)) return -1;
        for (int i = 0; i < sizeRects.Length; i++)
            if (sizeRects[i].Contains(p)) return i;
        for (int i = 0; i < colorRects.Length; i++)
            if (!colorRects[i].IsEmpty && colorRects[i].Contains(p)) return 10 + i;
        return -1;
    }

    private int HitEdge(Point p)
    {
        if (!Ready || isFullscreen || textEditor.Visible) return 0;
        Rectangle box = DisplayRect;
        float s = ScaleForSelection();
        int pad = U(6, s);
        if (!Rectangle.Inflate(box, pad, pad).Contains(p)) return 0;
        int tol = U(5, s);
        return (Math.Abs(p.X - box.Left) <= tol ? 1 : Math.Abs(p.X - box.Right) <= tol ? 2 : 0) |
               (Math.Abs(p.Y - box.Top) <= tol ? 4 : Math.Abs(p.Y - box.Bottom) <= tol ? 8 : 0);
    }

    private Point ToLocal(Point p)
    {
        if (previewMode)
        {
            int ix = (int)Math.Round((p.X - viewRect.X) / viewZoom);
            int iy = (int)Math.Round((p.Y - viewRect.Y) / viewZoom);
            return new Point(Fit(ix, 0, Math.Max(0, sel.Width - 1)), Fit(iy, 0, Math.Max(0, sel.Height - 1)));
        }
        return new Point(p.X - sel.X, p.Y - sel.Y);
    }

    private Point ClampToSel(Point p)
    {
        Rectangle box = DisplayRect;
        return new Point(Fit(p.X, box.Left, box.Right - 1), Fit(p.Y, box.Top, box.Bottom - 1));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            if (textEditor.Visible) { CancelTextEditor(); return; }
            if (mode == 0) Back();
            return;
        }
        if (e.Button != MouseButtons.Left || mode != 0) return;

        mouse = start = e.Location;

        if (textEditor.Visible)
        {
            CommitTextEditor();
            if (!bar.Contains(mouse) && !subBar.Contains(mouse))
                return;
        }

        if (bar.Contains(mouse))
        {
            int idx = HitBar(mouse);
            if (idx >= 0) ExecuteAction(idx);
            return;
        }

        if (!subBar.IsEmpty && subBar.Contains(mouse))
        {
            int sub = HitSubBar(mouse);
            if (sub >= 0 && sub < 3)
            {
                sizeLevel = sub;
                Invalidate();
            }
            else if (sub >= 10)
            {
                colorIndex = sub - 10;
                Invalidate();
            }
            return;
        }

        oldSel = sel;
        oldViewRect = viewRect;
        int edge = HitEdge(mouse);
        if (edge != 0)
        {
            mode = 16 + edge;
        }
        else if (DisplayRect.Contains(mouse))
        {
            if (e.Clicks == 2 && tool == ToolKind.Move)
            {
                Copy();
                return;
            }
            if (tool == ToolKind.Move)
            {
                mode = 2;
            }
            else if (tool == ToolKind.Text)
            {
                OpenTextEditor(mouse);
                return;
            }
            else
            {
                mode = 3;
                Stroke m = new Stroke
                {
                    Kind = tool,
                    Color = Stroke.Palette[colorIndex],
                    SizeLevel = sizeLevel,
                    Scale = ScaleForSelection()
                };
                m.Pts.Add(ToLocal(mouse));
                marks.Add(m);
                redo.Clear();
            }
        }
        else
        {
            // Protect scaled preview and existing annotations from accidental outside clicks
            if (previewMode || (Ready && (tool != ToolKind.Move || marks.Count > 0)))
            {
                return;
            }
            ResetSelection();
            mode = 1;
        }

        Capture = true;
        hoverBtn = -1;
        hoverSub = -1;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        mouse = e.Location;
        if (mode == 0)
        {
            if (!Ready)
            {
                Rectangle prevSnap = snapRect;
                UpdateSnapTarget();
                Cursor = Cursors.Cross;
                Invalidate(); // update magnifier and snap highlight
                return;
            }

            int hb = HitBar(mouse);
            int hs = HitSubBar(mouse);
            int k = (bar.Contains(mouse) || subBar.Contains(mouse)) ? 0 : HitEdge(mouse);

            Cursor = (bar.Contains(mouse) || subBar.Contains(mouse)) ? Cursors.Hand
                : (k == 5 || k == 10) ? Cursors.SizeNWSE
                : (k == 6 || k == 9) ? Cursors.SizeNESW
                : k > 3 ? Cursors.SizeNS
                : k > 0 ? Cursors.SizeWE
                : (DisplayRect.Contains(mouse) && tool == ToolKind.Move) ? Cursors.SizeAll
                : (DisplayRect.Contains(mouse) && tool == ToolKind.Text) ? Cursors.IBeam
                : (previewMode && !DisplayRect.Contains(mouse)) ? Cursors.Default
                : Cursors.Cross;

            if (hb != hoverBtn || hs != hoverSub)
            {
                hoverBtn = hb;
                hoverSub = hs;
                Invalidate();
            }
            return;
        }

        Point p = new Point(Fit(mouse.X, 0, bg.Width - 1), Fit(mouse.Y, 0, bg.Height - 1));

        if (mode == 1)
        {
            Rectangle b = Stroke.MakeBox(start, p);
            b.Width++;
            b.Height++;
            sel = Rectangle.Intersect(b, new Rectangle(0, 0, bg.Width, bg.Height));
        }
        else if (mode == 2)
        {
            if (previewMode)
            {
                Rectangle scr = ActiveScreenLocal(oldViewRect);
                int nx = Fit(oldViewRect.X + p.X - start.X, scr.Left, Math.Max(scr.Left, scr.Right - oldViewRect.Width));
                int ny = Fit(oldViewRect.Y + p.Y - start.Y, scr.Top, Math.Max(scr.Top, scr.Bottom - oldViewRect.Height));
                viewRect.Location = new Point(nx, ny);
            }
            else
            {
                sel.Location = new Point(
                    Fit(oldSel.X + p.X - start.X, 0, bg.Width - oldSel.Width),
                    Fit(oldSel.Y + p.Y - start.Y, 0, bg.Height - oldSel.Height));
            }
        }
        else if (mode == 3 && marks.Count > 0)
        {
            Point clamped = ClampToSel(p);
            Point lp = ToLocal(clamped);
            Stroke m = marks[marks.Count - 1];
            if (tool == ToolKind.Rect || tool == ToolKind.Arrow)
            {
                if ((ModifierKeys & Keys.Shift) != 0)
                    lp = Stroke.ConstrainPoint(tool, m.Pts[0], lp);
                if (m.Pts.Count > 1) m.Pts[1] = lp;
                else m.Pts.Add(lp);
            }
            else
            {
                if (m.Pts[m.Pts.Count - 1] != lp)
                    m.Pts.Add(lp);
            }
        }
        else if (mode >= 16)
        {
            Rectangle prevSel = sel;
            int px = previewMode ? (oldSel.X + (int)Math.Round((p.X - oldViewRect.X) / viewZoom)) : p.X;
            int py = previewMode ? (oldSel.Y + (int)Math.Round((p.Y - oldViewRect.Y) / viewZoom)) : p.Y;
            px = Fit(px, 0, bg.Width - 1);
            py = Fit(py, 0, bg.Height - 1);

            int left = oldSel.Left, right = oldSel.Right, top = oldSel.Top, bottom = oldSel.Bottom;

            if ((mode & 1) != 0)
            {
                if (px < oldSel.Right) left = px;
                else { left = oldSel.Right - 1; right = px + 1; }
            }
            if ((mode & 2) != 0)
            {
                if (px >= oldSel.Left) right = px + 1;
                else { left = px; right = oldSel.Left + 1; }
            }
            if ((mode & 4) != 0)
            {
                if (py < oldSel.Bottom) top = py;
                else { top = oldSel.Bottom - 1; bottom = py + 1; }
            }
            if ((mode & 8) != 0)
            {
                if (py >= oldSel.Top) bottom = py + 1;
                else { top = py; bottom = oldSel.Top + 1; }
            }

            left = Fit(left, 0, bg.Width - 1);
            top = Fit(top, 0, bg.Height - 1);
            right = Fit(Math.Max(left + 1, right), left + 1, bg.Width);
            bottom = Fit(Math.Max(top + 1, bottom), top + 1, bg.Height);

            sel = Rectangle.FromLTRB(left, top, right, bottom);

            if (previewMode)
            {
                int vx = oldViewRect.X + (int)Math.Round((sel.X - oldSel.X) * viewZoom);
                int vy = oldViewRect.Y + (int)Math.Round((sel.Y - oldSel.Y) * viewZoom);
                int vw = Math.Max(4, (int)Math.Round(sel.Width * viewZoom));
                int vh = Math.Max(4, (int)Math.Round(sel.Height * viewZoom));
                viewRect = new Rectangle(vx, vy, vw, vh);
            }

            // Keep existing annotations pinned to their exact screen coordinates
            int shiftX = prevSel.X - sel.X;
            int shiftY = prevSel.Y - sel.Y;
            if (shiftX != 0 || shiftY != 0)
            {
                foreach (Stroke m in marks) m.Offset(shiftX, shiftY);
                foreach (Stroke m in redo) m.Offset(shiftX, shiftY);
            }
        }

        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || mode == 0) return;
        OnMouseMove(e);

        int finishedMode = mode;
        if (finishedMode == 1)
        {
            bool tinyDrag = Math.Abs(mouse.X - start.X) < 3 && Math.Abs(mouse.Y - start.Y) < 3;
            if (tinyDrag && !snapRect.IsEmpty)
            {
                sel = snapRect;
            }
            else if (sel.Width < 3 || sel.Height < 3)
            {
                sel = Rectangle.Empty;
            }
        }
        else if (finishedMode == 3 && marks.Count > 0)
        {
            Stroke m = marks[marks.Count - 1];
            if ((m.Kind == ToolKind.Rect || m.Kind == ToolKind.Arrow) && m.Pts.Count < 2)
                marks.RemoveAt(marks.Count - 1);
        }

        mode = 0;
        Capture = false;

        if (finishedMode >= 16 && previewMode && Ready)
        {
            ComputePreviewLayout(viewZoom);
        }
        LayoutBar();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (previewMode && mode == 0 && !textEditor.Visible)
        {
            float factor = e.Delta > 0 ? 1.08f : (1f / 1.08f);
            ComputePreviewLayout(viewZoom * factor);
            LayoutBar();
            Invalidate();
            return;
        }
        base.OnMouseWheel(e);
    }

    private void OpenTextEditor(Point clientPt)
    {
        Rectangle box = DisplayRect;
        float s = ScaleForSelection();
        textAnchorLocal = ToLocal(clientPt);
        float pxSize = Math.Max(11f, Stroke.FontSizes[sizeLevel] * s * (previewMode ? viewZoom : 1f));

        Font oldF = textEditorFont;
        textEditorFont = new Font("Microsoft YaHei UI", pxSize, FontStyle.Bold, GraphicsUnit.Pixel);
        textEditor.Font = textEditorFont;
        if (oldF != null) oldF.Dispose();

        textEditor.ForeColor = Stroke.Palette[colorIndex];
        textEditor.Text = "";
        int maxW = Math.Max(80, box.Right - clientPt.X - 4);
        int w = Math.Min(maxW, Math.Max(U(160, s), (int)(pxSize * 8)));
        int h = Math.Max(U(34, s), (int)(pxSize * 2.2f));
        int ex = Fit(clientPt.X, box.Left + 2, Math.Max(box.Left + 2, box.Right - w - 2));
        int ey = Fit(clientPt.Y, box.Top + 2, Math.Max(box.Top + 2, box.Bottom - h - 2));
        textEditor.Bounds = new Rectangle(ex, ey, w, h);
        textEditor.Visible = true;
        textEditor.Focus();
    }

    private void TextEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            CancelTextEditor();
            e.SuppressKeyPress = true;
        }
        else if (e.Control && e.KeyCode == Keys.Enter)
        {
            CommitTextEditor();
            e.SuppressKeyPress = true;
        }
    }

    private void CancelTextEditor()
    {
        textEditor.Text = "";
        textEditor.Visible = false;
        Focus();
        Invalidate();
    }

    private void CommitTextEditor()
    {
        if (!textEditor.Visible) return;
        string txt = textEditor.Text.TrimEnd('\r', '\n');
        textEditor.Visible = false;
        if (!string.IsNullOrEmpty(txt))
        {
            Stroke m = new Stroke
            {
                Kind = ToolKind.Text,
                Color = Stroke.Palette[colorIndex],
                SizeLevel = sizeLevel,
                Scale = ScaleForSelection(),
                Text = txt
            };
            m.Pts.Add(textAnchorLocal);
            marks.Add(m);
            redo.Clear();
        }
        Focus();
        Invalidate();
    }

    private void ResetSelection()
    {
        CancelTextEditor();
        marks.Clear();
        redo.Clear();
        previewMode = false;
        isFullscreen = false;
        viewRect = Rectangle.Empty;
        viewZoom = 1f;
        sel = bar = subBar = Rectangle.Empty;
        tool = ToolKind.Move;
        hoverBtn = hoverSub = -1;
        UpdateSnapTarget();
        Invalidate();
    }

    private void Back()
    {
        if (Ready) ResetSelection();
        else Close();
    }

    private void Undo()
    {
        CommitTextEditor();
        if (marks.Count == 0) return;
        Stroke m = marks[marks.Count - 1];
        marks.RemoveAt(marks.Count - 1);
        redo.Add(m);
        Invalidate();
    }

    private void Redo()
    {
        CommitTextEditor();
        if (redo.Count == 0) return;
        Stroke m = redo[redo.Count - 1];
        redo.RemoveAt(redo.Count - 1);
        marks.Add(m);
        Invalidate();
    }

    private void ExecuteAction(int i)
    {
        if (i <= 5)
        {
            CommitTextEditor();
            tool = (ToolKind)i;
            LayoutBar();
            Invalidate();
            return;
        }
        if (i == 6) { Undo(); return; }
        if (i == 7) { Redo(); return; }
        if (i == 8) { if (!isFullscreen) LongShot(); return; }
        if (i == 9) { QuickSave(); return; }
        if (i == 10) { SaveAs(); return; }
        if (i == 11) { Close(); return; }
        if (i == 12) { Copy(); return; }
    }

    private void RecaptureDesktop()
    {
        using (Graphics g = Graphics.FromImage(bg))
            g.CopyFromScreen(virtualArea.Location, Point.Empty, bg.Size, CopyPixelOperation.SourceCopy);
        mosaic.Dispose();
        mosaic = new MosaicCache(bg);
        windowRects = Win32.GetVisibleWindowRects(virtualArea, hostHwnd);
    }

    private void DelayCapture()
    {
        CommitTextEditor();
        Hide();
        bool completed;
        using (CountdownForm cd = new CountdownForm(3))
        {
            completed = (cd.ShowDialog() == DialogResult.OK);
        }
        if (completed)
        {
            System.Threading.Thread.Sleep(90);
            RecaptureDesktop();
            ResetSelection();
        }
        Show();
        Activate();
        Focus();
        Invalidate();
    }

    private void LongShot()
    {
        CommitTextEditor();
        if (sel.Height < 160 || sel.Width < 80)
        {
            MessageBox.Show(this, "请框选可滚动的区域，至少宽 80、高 160 像素。", Text);
            return;
        }
        if (marks.Count > 0)
        {
            MessageBox.Show(this, "开始长截屏前请先撤销当前标注（长图拼好后可在预览窗口中直接标注）。", Text);
            return;
        }

        Rectangle area = sel;
        area.Offset(virtualArea.X, virtualArea.Y);
        Capture = false;

        try
        {
            float s = ScaleForSelection();
            Font barFont = GetUiFont(s, 13.5f, FontStyle.Regular);
            using (ScrollShot job = new ScrollShot(area))
            {
                if (job.Run(barFont, delegate { Hide(); }))
                {
                    using (Bitmap result = job.Build(true))
                    using (LongPreviewForm preview = new LongPreviewForm(result, "手动长截屏", config, onSaved))
                    {
                        preview.ShowDialog();
                    }
                    Close();
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, Text);
        }

        RecaptureDesktop();
        hoverBtn = hoverSub = -1;
        Show();
        Activate();
        Focus();
        Invalidate();
    }

    private void NudgeSelection(int dx, int dy, bool resize)
    {
        if (!Ready || isFullscreen) return;
        Rectangle prevSel = sel;
        if (!resize)
        {
            sel.X = Fit(sel.X + dx, 0, bg.Width - sel.Width);
            sel.Y = Fit(sel.Y + dy, 0, bg.Height - sel.Height);
        }
        else
        {
            int newW = Fit(sel.Width + dx, 4, bg.Width - sel.X);
            int newH = Fit(sel.Height + dy, 4, bg.Height - sel.Y);
            sel = new Rectangle(sel.X, sel.Y, newW, newH);
        }
        if (sel != prevSel)
        {
            if (previewMode) ComputePreviewLayout(viewZoom);
            LayoutBar();
            Invalidate();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (textEditor.Visible) return;

        if (e.KeyCode == Keys.Escape) { Close(); return; }
        if (mode != 0) return;

        if (e.KeyCode == Keys.F3) { DelayCapture(); return; }
        if (e.Control && e.KeyCode == Keys.A)
        {
            EnterFullscreenView();
            return;
        }

        if (!Ready)
        {
            if (e.KeyCode == Keys.C && !e.Control)
            {
                Point p = new Point(Fit(mouse.X, 0, bg.Width - 1), Fit(mouse.Y, 0, bg.Height - 1));
                Color c = bg.GetPixel(p.X, p.Y);
                string hex = string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
                try
                {
                    Clipboard.SetText(hex);
                    ShowToast("已复制色值 " + hex);
                }
                catch { }
            }
            return;
        }

        if (e.KeyCode == Keys.L) { if (!isFullscreen) LongShot(); return; }
        if (e.KeyCode == Keys.Enter || (e.Control && e.KeyCode == Keys.C)) { Copy(); return; }
        if (e.Control && e.KeyCode == Keys.S) { if (e.Shift) SaveAs(); else QuickSave(); return; }
        if (e.Control && e.KeyCode == Keys.Z) { if (e.Shift) Redo(); else Undo(); return; }
        if (e.Control && e.KeyCode == Keys.Y) { Redo(); return; }

        if (!e.Control && !e.Alt && e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D6)
        {
            ExecuteAction(e.KeyCode - Keys.D1);
            return;
        }

        int step = e.Shift ? 10 : 1;
        if (e.KeyCode == Keys.Left) { NudgeSelection(-step, 0, e.Control); return; }
        if (e.KeyCode == Keys.Right) { NudgeSelection(step, 0, e.Control); return; }
        if (e.KeyCode == Keys.Up) { NudgeSelection(0, -step, e.Control); return; }
        if (e.KeyCode == Keys.Down) { NudgeSelection(0, step, e.Control); return; }
    }

    private void RenderAnnotations(Graphics g)
    {
        GraphicsState state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (Stroke m in marks)
            m.Paint(g, mosaic, sel.Location);
        g.Restore(state);
    }

    public Bitmap Crop()
    {
        CommitTextEditor();
        Bitmap b = bg.Clone(sel, PixelFormat.Format32bppRgb);
        using (Graphics g = Graphics.FromImage(b))
            RenderAnnotations(g);
        return b;
    }

    private void Copy()
    {
        try
        {
            string autoSavedPath = null;
            using (Bitmap b = Crop())
            {
                Win32.CopyImageToClipboard(b);
                autoSavedPath = config.TryAutoSave(b, false);
            }
            Close();
            if (!string.IsNullOrEmpty(autoSavedPath) && onSaved != null)
                onSaved(autoSavedPath);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "复制失败，请重试或保存图片。\n" + e.Message, Text);
        }
    }

    private void QuickSave()
    {
        CommitTextEditor();
        try
        {
            string savedPath;
            using (Bitmap b = Crop())
                savedPath = config.SaveToDefaultDir(b, false, this);
            if (string.IsNullOrEmpty(savedPath)) return;
            Close();
            if (onSaved != null) onSaved(savedPath);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "保存失败：\n" + e.Message, Text);
        }
    }

    private void SaveAs()
    {
        CommitTextEditor();
        try
        {
            string path;
            using (Bitmap b = Crop())
                path = Win32.RunSaveAsDialog(this, b, config, false);
            if (string.IsNullOrEmpty(path)) return;
            Close();
            if (onSaved != null) onSaved(path);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, e.Message, Text);
        }
    }

    private static void DrawRoundedPanel(Graphics g, Rectangle r, Color c, int radius)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        int d = Math.Min(Math.Min(r.Width, r.Height), Math.Max(2, radius * 2));
        using (GraphicsPath p = new GraphicsPath())
        using (Brush b = new SolidBrush(c))
        {
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            g.FillPath(b, p);
        }
    }

    private static void DrawLabel(Graphics g, Rectangle r, string str, Font f, Color c, Color bgColor)
    {
        TextRenderer.DrawText(g, str, f, r, c, bgColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    private static void DrawLabel(Graphics g, Rectangle r, string str, Font f, Color c)
    {
        DrawLabel(g, r, str, f, c, Dark);
    }

    private void DrawMagnifier(Graphics g)
    {
        Point cur = new Point(Fit(mouse.X, 0, bg.Width - 1), Fit(mouse.Y, 0, bg.Height - 1));
        float s = ScaleAt(cur);
        Rectangle scr = ActiveScreenLocal(cur);

        const int grid = 11; // 11x11 pixels around cursor
        int cell = Math.Max(9, U(12, s));
        int boxW = grid * cell;
        int infoH = U(46, s);
        int pad = U(4, s);
        int panelW = boxW + pad * 2;
        int panelH = boxW + infoH + pad * 2;
        int offset = U(20, s);

        int px = cur.X + offset;
        int py = cur.Y + offset;
        if (px + panelW > scr.Right - 4) px = cur.X - offset - panelW;
        if (py + panelH > scr.Bottom - 4) py = cur.Y - offset - panelH;
        px = Fit(px, scr.Left + 4, Math.Max(scr.Left + 4, scr.Right - panelW - 4));
        py = Fit(py, scr.Top + 4, Math.Max(scr.Top + 4, scr.Bottom - panelH - 4));

        Rectangle panel = new Rectangle(px, py, panelW, panelH);
        Rectangle imgBox = new Rectangle(px + pad, py + pad, boxW, boxW);

        DrawRoundedPanel(g, Rectangle.Inflate(panel, 1, 1), Color.FromArgb(140, 155, 170, 184), U(8, s));
        DrawRoundedPanel(g, panel, Dark, U(7, s));

        // Sample 11x11 region around cursor safely
        int half = grid / 2;
        using (Bitmap patch = new Bitmap(grid, grid, PixelFormat.Format32bppRgb))
        {
            for (int dy = -half; dy <= half; dy++)
            {
                int sy = cur.Y + dy;
                for (int dx = -half; dx <= half; dx++)
                {
                    int sx = cur.X + dx;
                    Color col = (sx >= 0 && sx < bg.Width && sy >= 0 && sy < bg.Height)
                        ? bg.GetPixel(sx, sy)
                        : Color.Black;
                    patch.SetPixel(dx + half, dy + half, col);
                }
            }

            GraphicsState st = g.Save();
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(patch, imgBox, new Rectangle(0, 0, grid, grid), GraphicsUnit.Pixel);
            g.Restore(st);
        }

        // Crosshair highlighting center pixel
        int cx = imgBox.X + half * cell;
        int cy = imgBox.Y + half * cell;
        using (Pen crossPen = new Pen(Color.FromArgb(180, Mint), 1))
        {
            g.DrawLine(crossPen, imgBox.Left, cy + cell / 2, imgBox.Right, cy + cell / 2);
            g.DrawLine(crossPen, cx + cell / 2, imgBox.Top, cx + cell / 2, imgBox.Bottom);
        }
        using (Pen centerPen = new Pen(Mint, 2))
            g.DrawRectangle(centerPen, cx, cy, cell, cell);
        using (Pen borderPen = new Pen(Color.FromArgb(90, 255, 255, 255), 1))
            g.DrawRectangle(borderPen, imgBox);

        Color centerCol = bg.GetPixel(cur.X, cur.Y);
        string hex = string.Format("#{0:X2}{1:X2}{2:X2}", centerCol.R, centerCol.G, centerCol.B);
        string line1 = Ready ? (sel.Width + " × " + sel.Height) : ("X:" + cur.X + "  Y:" + cur.Y);
        string line2 = hex + (Ready ? "" : " · C复制");

        Font smallF = GetUiFont(s, 11.5f, FontStyle.Regular);
        Rectangle r1 = new Rectangle(imgBox.X, imgBox.Bottom + U(4, s), imgBox.Width, U(18, s));
        Rectangle r2 = new Rectangle(imgBox.X + U(16, s), r1.Bottom + U(2, s), imgBox.Width - U(16, s), U(18, s));

        DrawLabel(g, r1, line1, smallF, Mint);
        Rectangle swatch = new Rectangle(imgBox.X + U(2, s), r2.Y + U(3, s), U(11, s), U(11, s));
        using (Brush sb = new SolidBrush(centerCol)) g.FillRectangle(sb, swatch);
        g.DrawRectangle(Pens.White, swatch);
        TextRenderer.DrawText(g, line2, smallF, r2, Color.White, Dark,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.DrawImageUnscaled(bg, 0, 0);

        Rectangle highlight = previewMode ? Rectangle.Empty : (Ready ? sel : snapRect);
        GraphicsState st = g.Save();
        if (highlight.Width > 0 && highlight.Height > 0)
            g.ExcludeClip(highlight);
        using (Brush dim = new SolidBrush(previewMode ? Color.FromArgb(205, 8, 15, 26) : Color.FromArgb(104, 5, 13, 24)))
            g.FillRectangle(dim, ClientRectangle);
        g.Restore(st);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (!Ready)
        {
            float ms = ScaleAt(mouse);
            Rectangle scr = ActiveScreenLocal(mouse);

            string hintText = !string.IsNullOrEmpty(toastMsg)
                ? toastMsg
                : ("拖动框选或单击吸附窗口 · F3 延时 · Ctrl+A 全屏 · Esc 退出" + hotkeyHint);
            Font hf = GetUiFont(ms, 13f, FontStyle.Regular);
            Size measured = TextRenderer.MeasureText(g, hintText, hf, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int brandW = U(74, ms);
            int hintW = Math.Min(scr.Width - U(24, ms), brandW + measured.Width + U(34, ms));
            Rectangle hint = new Rectangle(scr.Left + (scr.Width - hintW) / 2, scr.Top + U(36, ms), hintW, U(46, ms));

            if (!snapRect.IsEmpty)
            {
                using (Pen p = new Pen(Color.FromArgb(200, Mint), 2 * ms))
                    g.DrawRectangle(p, snapRect);
                int sbY = Math.Max(scr.Top + 4, snapRect.Y - U(32, ms));
                Rectangle sb = new Rectangle(
                    Fit(snapRect.X, scr.Left + 4, Math.Max(scr.Left + 4, scr.Right - U(150, ms) - 4)),
                    sbY, U(150, ms), U(26, ms));
                if (sb.IntersectsWith(hint)) sb.Y = snapRect.Y + U(6, ms);
                DrawRoundedPanel(g, sb, Dark, U(6, ms));
                DrawLabel(g, sb, snapRect.Width + " × " + snapRect.Height + " · 点击选中", GetUiFont(ms, 12f, FontStyle.Regular), Mint);
            }

            DrawRoundedPanel(g, hint, Dark, U(12, ms));
            DrawLabel(g, new Rectangle(hint.X + U(8, ms), hint.Y, brandW, hint.Height), "1m截图", GetUiFont(ms, 13.5f, FontStyle.Bold), Mint);
            DrawLabel(g, new Rectangle(hint.X + brandW + U(10, ms), hint.Y, hint.Width - brandW - U(20, ms), hint.Height), hintText, hf, Color.White);

            DrawMagnifier(g);
            return;
        }

        float s = ScaleForSelection();
        Rectangle box = DisplayRect;
        Rectangle activeScr = ActiveScreenLocal(box);

        if (previewMode)
        {
            // Draw scaled-down captured region centered on dimmed backdrop
            using (Brush shadow = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                g.FillRectangle(shadow, Rectangle.Inflate(box, U(4, s), U(4, s)));
            GraphicsState imgSt = g.Save();
            g.InterpolationMode = viewZoom < 1f ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(bg, box, sel, GraphicsUnit.Pixel);
            g.Restore(imgSt);

            st = g.Save();
            g.SetClip(box);
            g.TranslateTransform(box.X, box.Y);
            g.ScaleTransform(viewZoom, viewZoom);
            RenderAnnotations(g);
            g.Restore(st);
        }
        else
        {
            st = g.Save();
            g.SetClip(sel);
            g.TranslateTransform(sel.X, sel.Y);
            RenderAnnotations(g);
            g.Restore(st);
        }

        using (Pen p = new Pen(Mint, 2 * s))
            g.DrawRectangle(p, box);

        // Resize handles on corners and midpoints (hidden in fullscreen mode)
        if (mode == 0 && !isFullscreen)
        {
            int hr = U(4, s);
            int hd = hr * 2;
            int mx = box.Left + box.Width / 2;
            int my = box.Top + box.Height / 2;
            Point[] handles =
            {
                new Point(box.Left, box.Top), new Point(mx, box.Top), new Point(box.Right, box.Top),
                new Point(box.Left, my), new Point(box.Right, my),
                new Point(box.Left, box.Bottom), new Point(mx, box.Bottom), new Point(box.Right, box.Bottom)
            };
            foreach (Point hp in handles)
            {
                g.FillEllipse(Brushes.White, hp.X - hr, hp.Y - hr, hd, hd);
                using (Pen border = new Pen(Dark, 1))
                    g.DrawEllipse(border, hp.X - hr, hp.Y - hr, hd, hd);
            }
        }

        // Dimensions badge clamped to active screen
        int pct = (int)Math.Round(viewZoom * 100);
        string badgeText = isFullscreen
            ? string.Format("{0} × {1} · 全屏 {2}%", sel.Width, sel.Height, pct)
            : (previewMode ? string.Format("{0} × {1} · {2}%", sel.Width, sel.Height, pct) : (sel.Width + " × " + sel.Height));
        int badgeW = isFullscreen ? U(216, s) : (previewMode ? U(176, s) : U(132, s));
        int badgeH = U(28, s);
        int badgeX = Fit(box.X, activeScr.Left + 4, Math.Max(activeScr.Left + 4, activeScr.Right - badgeW - 4));
        int badgeY = box.Y - badgeH - U(6, s);
        if (badgeY < activeScr.Top + 4) badgeY = box.Y + U(6, s);
        Rectangle badge = new Rectangle(badgeX, badgeY, badgeW, badgeH);
        DrawRoundedPanel(g, badge, Dark, U(6, s));
        DrawLabel(g, badge, badgeText, GetUiFont(s, 13f, FontStyle.Regular), Mint);

        if (mode == 1 || (!previewMode && mode >= 16))
        {
            DrawMagnifier(g);
            return;
        }
        if (mode != 0) return;

        // Main toolbar
        Font btnFont = GetUiFont(s, 13f, FontStyle.Regular);
        DrawRoundedPanel(g, Rectangle.Inflate(bar, 1, 1), Color.FromArgb(100, 155, 170, 184), U(11, s));
        DrawRoundedPanel(g, bar, Dark, U(10, s));

        for (int i = 0; i < btnRects.Length; i++)
        {
            Rectangle r = btnRects[i];
            bool isCopy = (i == 12);
            bool isActiveTool = (i <= 5 && i == (int)tool);
            bool isDisabled = (i == 6 && marks.Count == 0) || (i == 7 && redo.Count == 0) || (i == 8 && isFullscreen);
            bool isHover = (i == hoverBtn && !isDisabled);

            Color btnBg = Dark;
            if (isCopy || isActiveTool || isHover)
            {
                btnBg = isCopy
                    ? (isHover ? Color.FromArgb(116, 245, 218) : Mint)
                    : isActiveTool ? Color.FromArgb(36, 78, 82)
                    : Color.FromArgb(53, 67, 85);
                DrawRoundedPanel(g, r, btnBg, U(7, s));
            }

            Color fg = isCopy ? Dark
                : isActiveTool ? Mint
                : isDisabled ? Color.FromArgb(105, 120, 135)
                : Color.White;
            DrawLabel(g, r, BtnNames[i], btnFont, fg, btnBg);
        }

        // Style sub-bar (stroke sizes + color palette)
        if (!subBar.IsEmpty)
        {
            DrawRoundedPanel(g, Rectangle.Inflate(subBar, 1, 1), Color.FromArgb(90, 155, 170, 184), U(9, s));
            DrawRoundedPanel(g, subBar, Dark, U(8, s));

            string[] szLabels = { "细", "中", "粗" };
            Font subFont = GetUiFont(s, 12f, FontStyle.Regular);
            for (int i = 0; i < 3; i++)
            {
                bool active = (i == sizeLevel);
                Color szBg = Dark;
                if (active || hoverSub == i)
                {
                    szBg = active ? Color.FromArgb(36, 78, 82) : Color.FromArgb(53, 67, 85);
                    DrawRoundedPanel(g, sizeRects[i], szBg, U(6, s));
                }
                DrawLabel(g, sizeRects[i], szLabels[i], subFont, active ? Mint : Color.White, szBg);
            }

            for (int i = 0; i < colorRects.Length; i++)
            {
                Rectangle cr = colorRects[i];
                if (cr.IsEmpty) continue;
                using (Brush cb = new SolidBrush(Stroke.Palette[i]))
                    g.FillEllipse(cb, cr);
                bool selCol = (i == colorIndex);
                using (Pen cp = new Pen(selCol ? Mint : Color.FromArgb(170, 255, 255, 255), selCol ? 2.2f : 1f))
                    g.DrawEllipse(cp, cr);
            }
        }

        // Tooltip clamped to active monitor
        if (hoverBtn >= 0)
        {
            int tipW = U(168, s);
            int tipH = U(28, s);
            int tipX = Fit(btnRects[hoverBtn].X + btnRects[hoverBtn].Width / 2 - tipW / 2,
                activeScr.Left + 4, Math.Max(activeScr.Left + 4, activeScr.Right - tipW - 4));
            int tipY = bar.Y - tipH - U(6, s);
            if (!subBar.IsEmpty && subBar.Y < bar.Y) tipY = subBar.Y - tipH - U(6, s);
            if (tipY < activeScr.Top + 4) tipY = (subBar.IsEmpty || subBar.Y < bar.Y ? bar.Bottom : subBar.Bottom) + U(6, s);

            Rectangle tip = new Rectangle(tipX, tipY, tipW, tipH);
            DrawRoundedPanel(g, tip, Dark, U(6, s));
            DrawLabel(g, tip, BtnTips[hoverBtn], GetUiFont(s, 12f, FontStyle.Regular), Color.White);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (toastTimer != null) { toastTimer.Dispose(); toastTimer = null; }
            if (mosaic != null) { mosaic.Dispose(); mosaic = null; }
            if (textEditorFont != null) { textEditorFont.Dispose(); textEditorFont = null; }
            foreach (Font f in fontCache.Values) f.Dispose();
            fontCache.Clear();
        }
        base.Dispose(disposing);
    }
}

sealed class CountdownForm : Form
{
    private int remaining;
    private readonly Timer timer;
    private readonly Font bigFont;
    private readonly Font smallFont;
    private readonly float scale;
    private bool hkEsc;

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

    public CountdownForm(int seconds)
    {
        remaining = Math.Max(1, seconds);
        Point cur = Control.MousePosition;
        Rectangle scr = Screen.FromPoint(cur).WorkingArea;
        scale = Win32.GetDpiScaleAt(cur);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(19, 32, 46);

        int w = (int)(130 * scale);
        int h = (int)(100 * scale);
        Bounds = new Rectangle(scr.Right - w - (int)(24 * scale), scr.Top + (int)(24 * scale), w, h);

        bigFont = new Font("Microsoft YaHei UI", 42f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        smallFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);

        timer = new Timer { Interval = 1000 };
        timer.Tick += delegate
        {
            remaining--;
            if (remaining <= 0)
            {
                timer.Stop();
                DialogResult = DialogResult.OK;
                Close();
            }
            else
            {
                Invalidate();
            }
        };

        Click += delegate
        {
            timer.Stop();
            DialogResult = DialogResult.Cancel;
            Close();
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Win32.ExcludeFromCapture(Handle);
        hkEsc = Win32.RegisterHotKey(Handle, 9, Win32.MOD_NOREPEAT, (uint)Keys.Escape);
        timer.Start();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (hkEsc) Win32.UnregisterHotKey(Handle, 9);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32.WM_HOTKEY && m.WParam.ToInt32() == 9)
        {
            timer.Stop();
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        using (Pen p = new Pen(Color.FromArgb(86, 237, 204), 2))
            g.DrawRectangle(p, 1, 1, Width - 2, Height - 2);
        TextRenderer.DrawText(g, remaining.ToString(), bigFont,
            new Rectangle(0, (int)(8 * scale), Width, (int)(62 * scale)),
            Color.FromArgb(86, 237, 204),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, "Esc 或点击取消", smallFont,
            new Rectangle(0, Height - (int)(26 * scale), Width, (int)(22 * scale)),
            Color.FromArgb(200, 215, 228),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            bigFont.Dispose();
            smallFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
