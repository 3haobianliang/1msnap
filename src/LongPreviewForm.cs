using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

sealed class LongPreviewForm : Form
{
    private readonly Bitmap source;
    private readonly MosaicCache mosaic;
    private readonly AppConfig config;
    private readonly Action<string> onSaved;
    private readonly List<Stroke> marks = new List<Stroke>();
    private readonly List<Stroke> redo = new List<Stroke>();
    private readonly Font uiFont;
    private readonly float dpiScale;

    private readonly LongCanvas canvas;
    private readonly VScrollBar vbar;
    private readonly HScrollBar hbar;
    private readonly TextBox textEditor;
    private Font textEditorFont;
    private readonly Label infoLabel;

    private ToolKind activeTool = ToolKind.Move;
    private int colorIndex;
    private int sizeLevel = 1;
    private float zoom = 1f;
    private bool drawing;
    private Point dragStartImg;
    private Point textAnchorImg;

    private readonly Button[] toolButtons = new Button[6];
    private readonly Panel[] colorSwatches = new Panel[Stroke.Palette.Length];
    private readonly Button[] sizeButtons = new Button[3];

    private static readonly Color Mint = Color.FromArgb(86, 237, 204);
    private static readonly Color Dark = Color.FromArgb(19, 32, 46);
    private static readonly Color BarBg = Color.FromArgb(26, 41, 58);

    public LongPreviewForm(Bitmap bmp, string titleSuffix)
        : this(bmp, titleSuffix, null, null) { }

    public LongPreviewForm(Bitmap bmp, string titleSuffix, AppConfig appConfig, Action<string> savedCallback)
    {
        source = bmp;
        mosaic = new MosaicCache(source);
        config = appConfig ?? new AppConfig();
        onSaved = savedCallback;
        dpiScale = Win32.GetDpiScaleAt(Control.MousePosition);
        uiFont = new Font("Microsoft YaHei UI", Math.Max(12f, 13f * dpiScale), FontStyle.Regular, GraphicsUnit.Pixel);

        Rectangle scr = Screen.FromPoint(Control.MousePosition).WorkingArea;
        Text = "1m截图 · " + source.Width + " × " + source.Height + " · " + titleSuffix;
        Icon appIcon = Win32.GetAppIcon();
        if (appIcon != null) Icon = appIcon;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(Math.Min((int)(960 * dpiScale), scr.Width - 60), Math.Min((int)(860 * dpiScale), scr.Height - 60));
        MinimumSize = new Size((int)(640 * dpiScale), (int)(420 * dpiScale));
        BackColor = Dark;
        ForeColor = Color.White;
        Font = uiFont;
        KeyPreview = true;
        TopMost = true;

        // Top toolbar
        Panel topBar = new Panel { Dock = DockStyle.Top, Height = U(46), BackColor = BarBg, Padding = new Padding(U(8), U(6), U(8), U(6)) };
        string[] toolLabels = { "浏览", "方框", "箭头", "画笔", "马赛克", "文字" };
        int x = U(8);
        for (int i = 0; i < 6; i++)
        {
            Button btn = new Button
            {
                Text = toolLabels[i],
                Tag = i,
                FlatStyle = FlatStyle.Flat,
                Bounds = new Rectangle(x, U(6), U(i == 4 ? 62 : 50), U(32)),
                ForeColor = Color.White,
                BackColor = BarBg,
                TabStop = false
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.Click += OnToolBtnClick;
            toolButtons[i] = btn;
            topBar.Controls.Add(btn);
            x += btn.Width + U(4);
        }

        // Color swatches
        x += U(8);
        for (int i = 0; i < Stroke.Palette.Length; i++)
        {
            Panel sw = new Panel
            {
                Tag = i,
                Bounds = new Rectangle(x, U(12), U(20), U(20)),
                BackColor = Stroke.Palette[i],
                Cursor = Cursors.Hand
            };
            sw.Paint += OnSwatchPaint;
            sw.Click += OnSwatchClick;
            colorSwatches[i] = sw;
            topBar.Controls.Add(sw);
            x += U(24);
        }

        // Stroke sizes
        x += U(8);
        string[] sizeLabels = { "细", "中", "粗" };
        for (int i = 0; i < 3; i++)
        {
            Button sb = new Button
            {
                Text = sizeLabels[i],
                Tag = i,
                FlatStyle = FlatStyle.Flat,
                Bounds = new Rectangle(x, U(8), U(30), U(28)),
                ForeColor = Color.White,
                BackColor = BarBg,
                TabStop = false
            };
            sb.FlatAppearance.BorderSize = 0;
            sb.Click += OnSizeBtnClick;
            sizeButtons[i] = sb;
            topBar.Controls.Add(sb);
            x += U(32);
        }

        // Right-aligned action buttons
        FlowLayoutPanel rightOps = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = U(316),
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, U(4), U(4), 0),
            BackColor = BarBg,
            WrapContents = false
        };
        Button btnCopy = MakeActionButton("复制", Mint, Dark, U(66));
        Button btnSave = MakeActionButton("保存", Color.White, Dark, U(60));
        Button btnSaveAs = MakeActionButton("另存", Color.FromArgb(48, 64, 82), Color.White, U(54));
        Button btnUndo = MakeActionButton("撤销", Color.FromArgb(48, 64, 82), Color.White, U(50));
        Button btnRedo = MakeActionButton("重做", Color.FromArgb(48, 64, 82), Color.White, U(50));

        btnCopy.Click += delegate { CopyResult(); };
        btnSave.Click += delegate { QuickSaveResult(); };
        btnSaveAs.Click += delegate { SaveAsResult(); };
        btnUndo.Click += delegate { Undo(); };
        btnRedo.Click += delegate { Redo(); };

        rightOps.Controls.Add(btnCopy);
        rightOps.Controls.Add(btnSave);
        rightOps.Controls.Add(btnSaveAs);
        rightOps.Controls.Add(btnRedo);
        rightOps.Controls.Add(btnUndo);
        topBar.Controls.Add(rightOps);

        // Status bar at bottom
        Panel bottomBar = new Panel { Dock = DockStyle.Bottom, Height = U(26), BackColor = Color.FromArgb(14, 24, 35) };
        infoLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(U(10), 0, 0, 0),
            ForeColor = Color.FromArgb(175, 195, 210),
            Text = "滚轮滚动 · Ctrl+滚轮缩放 · Ctrl+Z 撤销 · Ctrl+Y 重做 · Ctrl+C 复制 · Ctrl+S 保存 · Esc 关闭"
        };
        bottomBar.Controls.Add(infoLabel);

        // Virtualized canvas + scrollbars (no 32767px Win32 control height limit)
        Panel host = new Panel { Dock = DockStyle.Fill, BackColor = Dark };
        vbar = new VScrollBar { Dock = DockStyle.Right, Visible = false };
        hbar = new HScrollBar { Dock = DockStyle.Bottom, Visible = false };
        canvas = new LongCanvas { Dock = DockStyle.Fill, BackColor = Dark };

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
        canvas.Controls.Add(textEditor);

        canvas.Paint += Canvas_Paint;
        canvas.Resize += delegate { UpdateScrollBars(); canvas.Invalidate(); };
        canvas.MouseWheel += Canvas_MouseWheel;
        canvas.MouseDown += Canvas_MouseDown;
        canvas.MouseMove += Canvas_MouseMove;
        canvas.MouseUp += Canvas_MouseUp;

        vbar.Scroll += delegate { canvas.Invalidate(); };
        hbar.Scroll += delegate { canvas.Invalidate(); };

        host.Controls.Add(canvas);
        host.Controls.Add(vbar);
        host.Controls.Add(hbar);

        Controls.Add(host);
        Controls.Add(topBar);
        Controls.Add(bottomBar);

        SelectTool(ToolKind.Move);
        RefreshSwatches();
        RefreshSizes();

        Shown += delegate
        {
            FitInitialZoom();
            UpdateScrollBars();
            canvas.Focus();
            canvas.Invalidate();
        };
    }

    private int U(int v) { return (int)Math.Round(v * dpiScale); }

    private void OnToolBtnClick(object sender, EventArgs e)
    {
        SelectTool((ToolKind)(int)((Control)sender).Tag);
    }

    private void OnSwatchPaint(object sender, PaintEventArgs e)
    {
        Panel sw = (Panel)sender;
        int idx = (int)sw.Tag;
        Color borderCol = idx == colorIndex ? Mint : Color.FromArgb(140, 255, 255, 255);
        using (Pen p = new Pen(borderCol, idx == colorIndex ? 2f : 1f))
            e.Graphics.DrawRectangle(p, 0, 0, sw.Width - 1, sw.Height - 1);
    }

    private void OnSwatchClick(object sender, EventArgs e)
    {
        colorIndex = (int)((Control)sender).Tag;
        RefreshSwatches();
        if (textEditor.Visible) textEditor.ForeColor = Stroke.Palette[colorIndex];
    }

    private void OnSizeBtnClick(object sender, EventArgs e)
    {
        sizeLevel = (int)((Control)sender).Tag;
        RefreshSizes();
    }

    private Button MakeActionButton(string text, Color bg, Color fg, int width)
    {
        Button b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = fg,
            Size = new Size(width, U(32)),
            Margin = new Padding(U(4), 0, 0, 0),
            TabStop = false
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    private void SelectTool(ToolKind kind)
    {
        CommitTextEditor();
        activeTool = kind;
        for (int i = 0; i < toolButtons.Length; i++)
        {
            bool sel = (i == (int)kind);
            toolButtons[i].BackColor = sel ? Color.FromArgb(36, 78, 82) : BarBg;
            toolButtons[i].ForeColor = sel ? Mint : Color.White;
        }
        canvas.Cursor = kind == ToolKind.Move ? Cursors.Default : (kind == ToolKind.Text ? Cursors.IBeam : Cursors.Cross);
    }

    private void RefreshSwatches()
    {
        foreach (Panel p in colorSwatches) p.Invalidate();
    }

    private void RefreshSizes()
    {
        for (int i = 0; i < sizeButtons.Length; i++)
        {
            sizeButtons[i].BackColor = i == sizeLevel ? Color.FromArgb(53, 67, 85) : BarBg;
            sizeButtons[i].ForeColor = i == sizeLevel ? Mint : Color.White;
        }
    }

    private void FitInitialZoom()
    {
        int availW = Math.Max(100, canvas.Width - SystemInformation.VerticalScrollBarWidth - 24);
        zoom = source.Width > availW ? (float)availW / source.Width : 1f;
        zoom = Math.Max(0.15f, Math.Min(2f, zoom));
    }

    private void UpdateScrollBars()
    {
        int dispW = Math.Max(1, (int)Math.Round(source.Width * zoom));
        int dispH = Math.Max(1, (int)Math.Round(source.Height * zoom));

        bool needV = dispH > canvas.Height;
        bool needH = dispW > canvas.Width;
        vbar.Visible = needV;
        hbar.Visible = needH;

        if (needV)
        {
            vbar.Minimum = 0;
            vbar.LargeChange = Math.Max(1, canvas.Height);
            vbar.SmallChange = Math.Max(20, canvas.Height / 10);
            vbar.Maximum = Math.Max(0, dispH - 1);
            int maxVal = Math.Max(0, dispH - canvas.Height);
            if (vbar.Value > maxVal) vbar.Value = maxVal;
        }
        else
        {
            vbar.Value = 0;
        }

        if (needH)
        {
            hbar.Minimum = 0;
            hbar.LargeChange = Math.Max(1, canvas.Width);
            hbar.SmallChange = Math.Max(20, canvas.Width / 10);
            hbar.Maximum = Math.Max(0, dispW - 1);
            int maxVal = Math.Max(0, dispW - canvas.Width);
            if (hbar.Value > maxVal) hbar.Value = maxVal;
        }
        else
        {
            hbar.Value = 0;
        }

        infoLabel.Text = string.Format("缩放 {0}%  |  {1}×{2}  |  滚轮滚动 · Ctrl+滚轮缩放 · Ctrl+Z/Y 撤销重做 · Ctrl+C 复制 · Ctrl+S 保存 · Esc 关闭",
            (int)Math.Round(zoom * 100), source.Width, source.Height);
    }

    private int ContentOffsetX()
    {
        int dispW = (int)Math.Round(source.Width * zoom);
        if (dispW < canvas.Width) return (canvas.Width - dispW) / 2;
        return -hbar.Value;
    }

    private int ContentOffsetY()
    {
        int dispH = (int)Math.Round(source.Height * zoom);
        if (dispH < canvas.Height) return (canvas.Height - dispH) / 2;
        return -vbar.Value;
    }

    private Point ClientToImage(Point pt)
    {
        int ix = (int)Math.Round((pt.X - ContentOffsetX()) / zoom);
        int iy = (int)Math.Round((pt.Y - ContentOffsetY()) / zoom);
        ix = Math.Max(0, Math.Min(source.Width - 1, ix));
        iy = Math.Max(0, Math.Min(source.Height - 1, iy));
        return new Point(ix, iy);
    }

    private void Canvas_MouseWheel(object sender, MouseEventArgs e)
    {
        if ((ModifierKeys & Keys.Control) != 0)
        {
            CommitTextEditor();
            float factor = e.Delta > 0 ? 1.15f : (1f / 1.15f);
            float newZoom = Math.Max(0.15f, Math.Min(3f, zoom * factor));
            if (Math.Abs(newZoom - zoom) > 0.001f)
            {
                double ratio = (double)(vbar.Value + e.Y) / Math.Max(1.0, source.Height * zoom);
                zoom = newZoom;
                UpdateScrollBars();
                if (vbar.Visible)
                {
                    int target = (int)Math.Round(ratio * source.Height * zoom) - e.Y;
                    int maxVal = Math.Max(0, (int)Math.Round(source.Height * zoom) - canvas.Height);
                    vbar.Value = Math.Max(0, Math.Min(maxVal, target));
                }
                canvas.Invalidate();
            }
            return;
        }

        if (vbar.Visible)
        {
            int step = Math.Max(40, (int)(120 * dpiScale));
            int delta = e.Delta > 0 ? -step : step;
            int maxVal = Math.Max(0, (int)Math.Round(source.Height * zoom) - canvas.Height);
            vbar.Value = Math.Max(0, Math.Min(maxVal, vbar.Value + delta));
            canvas.Invalidate();
        }
    }

    private void Canvas_MouseDown(object sender, MouseEventArgs e)
    {
        canvas.Focus();
        if (textEditor.Visible) CommitTextEditor();
        if (e.Button != MouseButtons.Left || activeTool == ToolKind.Move) return;

        Point imgPt = ClientToImage(e.Location);
        if (activeTool == ToolKind.Text)
        {
            OpenTextEditor(e.Location, imgPt);
            return;
        }

        drawing = true;
        dragStartImg = imgPt;
        Stroke s = new Stroke
        {
            Kind = activeTool,
            Color = Stroke.Palette[colorIndex],
            SizeLevel = sizeLevel,
            Scale = 1f
        };
        s.Pts.Add(imgPt);
        marks.Add(s);
        redo.Clear();
        canvas.Capture = true;
        canvas.Invalidate();
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!drawing || marks.Count == 0) return;
        Point imgPt = ClientToImage(e.Location);
        Stroke s = marks[marks.Count - 1];
        if (activeTool == ToolKind.Rect || activeTool == ToolKind.Arrow)
        {
            if ((ModifierKeys & Keys.Shift) != 0)
                imgPt = Stroke.ConstrainPoint(activeTool, dragStartImg, imgPt);
            if (s.Pts.Count > 1) s.Pts[1] = imgPt;
            else s.Pts.Add(imgPt);
        }
        else
        {
            if (s.Pts[s.Pts.Count - 1] != imgPt) s.Pts.Add(imgPt);
        }
        canvas.Invalidate();
    }

    private void Canvas_MouseUp(object sender, MouseEventArgs e)
    {
        if (!drawing) return;
        Canvas_MouseMove(sender, e);
        drawing = false;
        canvas.Capture = false;
        if (marks.Count > 0)
        {
            Stroke s = marks[marks.Count - 1];
            if ((s.Kind == ToolKind.Rect || s.Kind == ToolKind.Arrow) && s.Pts.Count < 2)
                marks.RemoveAt(marks.Count - 1);
        }
        canvas.Invalidate();
    }

    private void OpenTextEditor(Point clientPt, Point imgPt)
    {
        textAnchorImg = imgPt;
        float pxSize = Math.Max(12f, Stroke.FontSizes[sizeLevel] * zoom);
        Font oldFont = textEditorFont;
        textEditorFont = new Font("Microsoft YaHei UI", pxSize, FontStyle.Bold, GraphicsUnit.Pixel);
        textEditor.Font = textEditorFont;
        if (oldFont != null) oldFont.Dispose();
        textEditor.ForeColor = Stroke.Palette[colorIndex];
        textEditor.Text = "";
        int w = Math.Min(canvas.Width - 20, Math.Max(140, (int)(220 * dpiScale)));
        int h = Math.Max(32, (int)(pxSize * 2.2f));
        textEditor.Bounds = new Rectangle(
            Math.Max(4, Math.Min(clientPt.X, canvas.Width - w - 4)),
            Math.Max(4, Math.Min(clientPt.Y, canvas.Height - h - 4)),
            w, h);
        textEditor.Visible = true;
        textEditor.Focus();
    }

    private void TextEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            textEditor.Text = "";
            textEditor.Visible = false;
            canvas.Focus();
            e.SuppressKeyPress = true;
        }
        else if (e.Control && e.KeyCode == Keys.Enter)
        {
            CommitTextEditor();
            canvas.Focus();
            e.SuppressKeyPress = true;
        }
    }

    private void CommitTextEditor()
    {
        if (!textEditor.Visible) return;
        string txt = textEditor.Text.TrimEnd('\r', '\n');
        textEditor.Visible = false;
        if (!string.IsNullOrEmpty(txt))
        {
            Stroke s = new Stroke
            {
                Kind = ToolKind.Text,
                Color = Stroke.Palette[colorIndex],
                SizeLevel = sizeLevel,
                Scale = 1f,
                Text = txt
            };
            s.Pts.Add(textAnchorImg);
            marks.Add(s);
            redo.Clear();
            canvas.Invalidate();
        }
    }

    private void Canvas_Paint(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        int offX = ContentOffsetX();
        int offY = ContentOffsetY();
        int dispW = (int)Math.Round(source.Width * zoom);
        int dispH = (int)Math.Round(source.Height * zoom);

        Rectangle destAll = new Rectangle(offX, offY, dispW, dispH);
        Rectangle visDest = Rectangle.Intersect(destAll, canvas.ClientRectangle);
        if (visDest.Width <= 0 || visDest.Height <= 0) return;

        // Draw only visible slice of the long image for smooth 60fps scrolling
        float srcX = (visDest.X - offX) / zoom;
        float srcY = (visDest.Y - offY) / zoom;
        float srcW = visDest.Width / zoom;
        float srcH = visDest.Height / zoom;

        g.InterpolationMode = zoom < 1f ? InterpolationMode.HighQualityBilinear : InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(source, visDest, new RectangleF(srcX, srcY, srcW, srcH), GraphicsUnit.Pixel);

        if (marks.Count > 0)
        {
            GraphicsState st = g.Save();
            g.SetClip(visDest);
            g.TranslateTransform(offX, offY);
            g.ScaleTransform(zoom, zoom);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (Stroke m in marks)
                m.Paint(g, mosaic, Point.Empty);
            g.Restore(st);
        }
    }

    private void Undo()
    {
        CommitTextEditor();
        if (marks.Count == 0) return;
        Stroke s = marks[marks.Count - 1];
        marks.RemoveAt(marks.Count - 1);
        redo.Add(s);
        canvas.Invalidate();
    }

    private void Redo()
    {
        CommitTextEditor();
        if (redo.Count == 0) return;
        Stroke s = redo[redo.Count - 1];
        redo.RemoveAt(redo.Count - 1);
        marks.Add(s);
        canvas.Invalidate();
    }

    private Bitmap RenderFinal()
    {
        CommitTextEditor();
        Bitmap outBmp = (Bitmap)source.Clone();
        if (marks.Count > 0)
        {
            using (Graphics g = Graphics.FromImage(outBmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (Stroke m in marks)
                    m.Paint(g, mosaic, Point.Empty);
            }
        }
        return outBmp;
    }

    private void CopyResult()
    {
        try
        {
            string autoSavedPath = null;
            using (Bitmap b = RenderFinal())
            {
                Win32.CopyImageToClipboard(b);
                autoSavedPath = config.TryAutoSave(b, true);
            }
            Close();
            if (!string.IsNullOrEmpty(autoSavedPath) && onSaved != null)
                onSaved(autoSavedPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "复制失败：" + ex.Message, "1m截图");
        }
    }

    private void QuickSaveResult()
    {
        try
        {
            string savedPath;
            using (Bitmap b = RenderFinal())
                savedPath = config.SaveToDefaultDir(b, true, this);
            if (string.IsNullOrEmpty(savedPath)) return;
            Close();
            if (onSaved != null) onSaved(savedPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存失败：" + ex.Message, "1m截图");
        }
    }

    private void SaveAsResult()
    {
        try
        {
            string path;
            using (Bitmap b = RenderFinal())
                path = Win32.RunSaveAsDialog(this, b, config, true);
            if (string.IsNullOrEmpty(path)) return;
            Close();
            if (onSaved != null) onSaved(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存失败：" + ex.Message, "1m截图");
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (textEditor.Visible) return;
        if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; return; }
        if (e.Control && e.KeyCode == Keys.C) { CopyResult(); e.Handled = true; return; }
        if (e.Control && e.KeyCode == Keys.S)
        {
            if (e.Shift) SaveAsResult(); else QuickSaveResult();
            e.Handled = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.Z)
        {
            if (e.Shift) Redo(); else Undo();
            e.Handled = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.Y) { Redo(); e.Handled = true; return; }
        if (e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D6)
        {
            SelectTool((ToolKind)(e.KeyCode - Keys.D1));
            e.Handled = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            mosaic.Dispose();
            if (textEditorFont != null) { textEditorFont.Dispose(); textEditorFont = null; }
            uiFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class LongCanvas : Panel
    {
        public LongCanvas()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
    }
}
