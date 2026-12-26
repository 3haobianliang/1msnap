using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("1m截图")]
[assembly: AssemblyDescription("轻量截图、标注与手动长截屏")]
[assembly: AssemblyVersion("2.0.1.0")]
[assembly: AssemblyFileVersion("2.0.1.0")]

static class ProjectLinks
{
    internal const string Home = "https://github.com/3haobianliang/1msnap";
    internal const string Latest = Home + "/releases/latest";
    internal const string Issues = Home + "/issues";

    internal static void Open(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            MessageBox.Show("无法打开默认浏览器，请手动访问：\n" + url, "1m截图");
        }
    }
}

static class Program
{
    private const string MutexName = "Local\\1mSnap_SingleInstance_v2";
    private static readonly uint WakeMsg = Win32.RegisterWindowMessage("1mSnap_ShowHint_v2");

    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

        bool startSilent = false;
        bool runOnce = false;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--tray", StringComparison.OrdinalIgnoreCase)) startSilent = true;
                if (args[i].Equals("--once", StringComparison.OrdinalIgnoreCase)) runOnce = true;
            }
        }

        if (runOnce)
        {
            try
            {
                AppConfig cfg = new AppConfig();
                cfg.Load(AppConfig.DefaultConfigPath());
                CaptureOnce(null, false, cfg, null);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "1m截图"); }
            return;
        }

        bool createdNew;
        using (Mutex mutex = new Mutex(true, MutexName, out createdNew))
        {
            if (!createdNew)
            {
                // Already running in tray: show reminder toast instead of capturing immediately
                Win32.PostMessage((IntPtr)0xFFFF, WakeMsg, IntPtr.Zero, IntPtr.Zero);
                return;
            }

            try
            {
                using (TrayApp app = new TrayApp(WakeMsg, startSilent))
                {
                    Application.Run(app);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "1m截图");
            }
        }
    }

    public static void CaptureOnce(string hotkeyLabel, bool fullscreenMode, AppConfig cfg, Action<string> onSaved)
    {
        Rectangle area = SystemInformation.VirtualScreen;
        List<Rectangle> windows = Win32.GetVisibleWindowRects(area);
        using (Bitmap b = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb))
        {
            using (Graphics g = Graphics.FromImage(b))
                g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
            using (OverlayForm f = new OverlayForm(b, area, windows, hotkeyLabel, IntPtr.Zero, cfg, onSaved))
            {
                if (fullscreenMode) f.EnterFullscreenView();
                f.ShowDialog();
            }
        }
    }
}

sealed class TrayApp : ApplicationContext
{
    private const int HotkeyId = 100;

    private readonly NotifyIcon tray;
    private readonly MessageWindow msgWin;
    private readonly string configPath;
    private readonly AppConfig config = new AppConfig();
    private readonly System.Windows.Forms.Timer delayTimer;

    private StartupToastForm activeToast;
    private string conflictOriginalHotkey;
    private bool hkRegistered;
    private bool capturing;

    public TrayApp(uint wakeMsg, bool startSilent)
    {
        configPath = AppConfig.DefaultConfigPath();
        config.Load(configPath);

        delayTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        delayTimer.Tick += delegate
        {
            delayTimer.Stop();
            StartCaptureNow();
        };

        msgWin = new MessageWindow(wakeMsg, HotkeyId, StartCaptureNow, ShowStartupHint);

        // Right-click menu strictly contains only "截图" and "设置"
        ContextMenuStrip menu = new ContextMenuStrip();
        ToolStripMenuItem snapItem = new ToolStripMenuItem("截图");
        snapItem.Click += delegate { ScheduleCapture(1000); };

        ToolStripMenuItem settingsItem = new ToolStripMenuItem("设置");
        settingsItem.Click += delegate { OpenSettingsDialog(); };

        menu.Items.Add(snapItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add("软件主页", null, delegate { ProjectLinks.Open(ProjectLinks.Home); });

        tray = new NotifyIcon
        {
            Icon = Win32.GetAppIcon() ?? SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.MouseUp += delegate(object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                ScheduleCapture(1000);
        };

        RegisterConfiguredHotkey(true);
        UpdateTrayTooltip();

        if (!startSilent || !string.IsNullOrEmpty(conflictOriginalHotkey))
        {
            ShowStartupHint();
        }
    }

    private void ShowStartupHint()
    {
        if (capturing) return;
        string hk = hkRegistered ? Win32.FormatHotkey(config.HotkeyMods, config.HotkeyKey) : null;
        string title = "1m截图 已在托盘运行";
        string body;
        if (hkRegistered && !string.IsNullOrEmpty(conflictOriginalHotkey))
        {
            title = "1m截图 已在托盘运行（快捷键已自动切换）";
            body = conflictOriginalHotkey + " 已被占用，已改用 " + hk + "（右键托盘→设置可改）";
        }
        else if (!hkRegistered && !string.IsNullOrEmpty(conflictOriginalHotkey))
        {
            title = "1m截图 已在托盘运行（快捷键冲突）";
            body = conflictOriginalHotkey + " 及备用热键均被占用，请右键托盘→设置修改";
        }
        else if (!string.IsNullOrEmpty(hk))
        {
            body = "可按 " + hk + " 截图，或右键托盘图标截图";
        }
        else
        {
            body = "请右键点击托盘图标开始截图或设置快捷键";
        }

        if (activeToast != null && !activeToast.IsDisposed)
        {
            activeToast.Close();
            activeToast.Dispose();
        }
        activeToast = new StartupToastForm(title, body, null);
        activeToast.Show();
    }

    private void ShowSavedToast(string savedFilePath)
    {
        if (string.IsNullOrEmpty(savedFilePath)) return;
        DismissToast();
        string filePath = savedFilePath;
        activeToast = new StartupToastForm("已保存截图（点击打开目录）", filePath, delegate { Win32.RevealFileInExplorer(filePath); });
        activeToast.Show();
    }

    private void ScheduleCapture(int delayMs)
    {
        if (capturing) return;
        DismissToast();
        delayTimer.Stop();
        delayTimer.Interval = Math.Max(50, delayMs);
        delayTimer.Start();
    }

    private void DismissToast()
    {
        if (activeToast != null && !activeToast.IsDisposed)
        {
            activeToast.Close();
            activeToast.Dispose();
            activeToast = null;
        }
    }

    private void StartCaptureNow()
    {
        delayTimer.Stop();
        if (capturing) return;
        DismissToast();
        capturing = true;
        try
        {
            string hkText = hkRegistered ? Win32.FormatHotkey(config.HotkeyMods, config.HotkeyKey) : "";
            Program.CaptureOnce(hkText, false, config, ShowSavedToast);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "1m截图");
        }
        finally
        {
            capturing = false;
        }
    }

    private void RegisterConfiguredHotkey(bool allowFallback)
    {
        conflictOriginalHotkey = null;
        if (hkRegistered)
        {
            Win32.UnregisterHotKey(msgWin.Handle, HotkeyId);
            hkRegistered = false;
        }

        string wanted = Win32.FormatHotkey(config.HotkeyMods, config.HotkeyKey);
        if (Win32.RegisterHotKey(msgWin.Handle, HotkeyId, config.HotkeyMods | Win32.MOD_NOREPEAT, (uint)config.HotkeyKey))
        {
            hkRegistered = true;
            return;
        }

        conflictOriginalHotkey = wanted;
        if (allowFallback)
        {
            uint[] fbMods = { Win32.MOD_CONTROL | Win32.MOD_SHIFT, Win32.MOD_ALT };
            Keys[] fbKeys = { Keys.A, Keys.Q };
            for (int i = 0; i < fbMods.Length; i++)
            {
                if (Win32.RegisterHotKey(msgWin.Handle, HotkeyId, fbMods[i] | Win32.MOD_NOREPEAT, (uint)fbKeys[i]))
                {
                    config.HotkeyMods = fbMods[i];
                    config.HotkeyKey = fbKeys[i];
                    hkRegistered = true;
                    return;
                }
            }
        }
    }

    private void UpdateTrayTooltip()
    {
        string hk = hkRegistered ? Win32.FormatHotkey(config.HotkeyMods, config.HotkeyKey) : "未绑定";
        string tip = "1m截图 (" + hk + ")";
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    private void OpenSettingsDialog()
    {
        DismissToast();
        using (SettingsDialog dlg = new SettingsDialog(config))
        {
            DialogResult res = dlg.ShowDialog();
            if (dlg.ExitRequested)
            {
                ExitThread();
                return;
            }
            if (res != DialogResult.OK) return;

            uint oldMods = config.HotkeyMods;
            Keys oldKey = config.HotkeyKey;
            bool hotkeyChanged = (oldMods != dlg.SelectedMods || oldKey != dlg.SelectedKey);

            config.HotkeyMods = dlg.SelectedMods;
            config.HotkeyKey = dlg.SelectedKey;
            config.AutoSave = dlg.AutoSaveEnabled;
            config.SaveDir = dlg.SelectedSaveDir;

            if (hotkeyChanged || !hkRegistered)
            {
                RegisterConfiguredHotkey(false);
                if (!hkRegistered)
                {
                    MessageBox.Show("快捷键 " + Win32.FormatHotkey(config.HotkeyMods, config.HotkeyKey) + " 已被其他程序占用，已恢复原快捷键。", "1m截图");
                    config.HotkeyMods = oldMods;
                    config.HotkeyKey = oldKey;
                    RegisterConfiguredHotkey(false);
                }
            }

            config.Save(configPath);

            if (dlg.AutoStartEnabled != Win32.IsAutoStartEnabled())
            {
                string err;
                if (!Win32.SetAutoStart(dlg.AutoStartEnabled, out err))
                    MessageBox.Show("设置开机自启动失败：" + err, "1m截图");
            }

            UpdateTrayTooltip();
        }
    }

    protected override void ExitThreadCore()
    {
        delayTimer.Stop();
        delayTimer.Dispose();
        DismissToast();
        if (hkRegistered)
        {
            Win32.UnregisterHotKey(msgWin.Handle, HotkeyId);
            hkRegistered = false;
        }
        tray.Visible = false;
        tray.Dispose();
        msgWin.DestroyHandle();
        base.ExitThreadCore();
    }

    private sealed class MessageWindow : NativeWindow
    {
        private readonly uint wakeMsg;
        private readonly int hotkeyId;
        private readonly Action onHotkey;
        private readonly Action onWake;

        public MessageWindow(uint wakeMessage, int hkId, Action hotkeyAction, Action wakeAction)
        {
            wakeMsg = wakeMessage;
            hotkeyId = hkId;
            onHotkey = hotkeyAction;
            onWake = wakeAction;
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_HOTKEY && m.WParam.ToInt32() == hotkeyId)
            {
                if (onHotkey != null) onHotkey();
                return;
            }
            if ((uint)m.Msg == wakeMsg)
            {
                if (onWake != null) onWake();
                return;
            }
            base.WndProc(ref m);
        }
    }
}

sealed class StartupToastForm : Form
{
    private readonly string titleText;
    private readonly string bodyText;
    private readonly Action onClick;
    private readonly float scale;
    private readonly Font titleFont;
    private readonly Font bodyFont;
    private readonly System.Windows.Forms.Timer closeTimer;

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

    public StartupToastForm(string title, string body, Action clickAction)
    {
        titleText = title;
        bodyText = body;
        onClick = clickAction;

        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        scale = Win32.GetDpiScaleAt(new Point(wa.Right - 10, wa.Bottom - 10));

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        BackColor = Color.FromArgb(19, 32, 46);

        titleFont = new Font("Microsoft YaHei UI", Math.Max(13f, 14f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
        bodyFont = new Font("Microsoft YaHei UI", Math.Max(12f, 12.5f * scale), FontStyle.Regular, GraphicsUnit.Pixel);

        int textW = Math.Max(
            TextRenderer.MeasureText(titleText, titleFont).Width,
            TextRenderer.MeasureText(bodyText, bodyFont).Width);
        int maxW = Math.Max(U(360), wa.Width / 2);
        int w = Math.Min(maxW, Math.Max(U(320), textW + U(40)));
        int h = U(76);
        Bounds = new Rectangle(wa.Right - w - U(16), wa.Bottom - h - U(16), w, h);

        Click += delegate
        {
            Close();
            if (onClick != null) onClick();
        };
        closeTimer = new System.Windows.Forms.Timer { Interval = 3800 };
        closeTimer.Tick += delegate
        {
            closeTimer.Stop();
            Close();
        };
        Shown += delegate { closeTimer.Start(); };
    }

    private int U(int v) { return (int)Math.Round(v * scale); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color dark = Color.FromArgb(19, 32, 46);
        Color mint = Color.FromArgb(86, 237, 204);

        using (Pen p = new Pen(mint, Math.Max(1.5f, 1.5f * scale)))
            g.DrawRectangle(p, 1, 1, Width - 2, Height - 2);

        TextRenderer.DrawText(g, titleText, titleFont,
            new Rectangle(U(16), U(12), Width - U(32), U(24)), mint, dark,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        TextRenderer.DrawText(g, bodyText, bodyFont,
            new Rectangle(U(16), U(40), Width - U(32), U(24)), Color.White, dark,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.PathEllipsis);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            closeTimer.Dispose();
            titleFont.Dispose();
            bodyFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class SettingsDialog : Form
{
    public uint SelectedMods { get; private set; }
    public Keys SelectedKey { get; private set; }
    public bool AutoSaveEnabled { get { return chkAutoSave.Checked; } }
    public bool AutoStartEnabled { get { return chkAutoStart.Checked; } }
    public string SelectedSaveDir { get { return boxSaveDir.Text.Trim(); } }
    public bool ExitRequested { get; private set; }

    private readonly float scale;
    private readonly Font uiFont;
    private readonly TextBox boxHotkey;
    private readonly CheckBox chkAutoSave;
    private readonly CheckBox chkAutoStart;
    private readonly TextBox boxSaveDir;

    public SettingsDialog(AppConfig current)
    {
        SelectedMods = current.HotkeyMods;
        SelectedKey = current.HotkeyKey;

        scale = Win32.GetDpiScaleAt(Control.MousePosition);
        uiFont = new Font("Microsoft YaHei UI", Math.Max(12f, 13f * scale), FontStyle.Regular, GraphicsUnit.Pixel);

        Text = "1m截图 · 设置";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        Font = uiFont;
        ClientSize = new Size(U(470), U(320));
        Icon appIcon = Win32.GetAppIcon();
        if (appIcon != null) Icon = appIcon;

        int pad = U(16);
        int innerW = ClientSize.Width - pad * 2;

        Label lblHotkey = new Label
        {
            Text = "截图快捷键（点击输入框后按下组合键，如 Ctrl+Alt+A 或 F1）：",
            Bounds = new Rectangle(pad, U(14), innerW, U(22)),
            TextAlign = ContentAlignment.MiddleLeft
        };

        boxHotkey = new TextBox
        {
            Bounds = new Rectangle(pad, U(40), innerW, U(28)),
            ReadOnly = true,
            TextAlign = HorizontalAlignment.Center,
            BackColor = Color.White,
            Text = Win32.FormatHotkey(current.HotkeyMods, current.HotkeyKey)
        };
        boxHotkey.KeyDown += BoxHotkey_KeyDown;

        chkAutoSave = new CheckBox
        {
            Text = "复制截图时自动保存 PNG 图片",
            Checked = current.AutoSave,
            Bounds = new Rectangle(pad, U(80), innerW, U(26))
        };

        chkAutoStart = new CheckBox
        {
            Text = "开机自启动（静默运行到托盘）",
            Checked = Win32.IsAutoStartEnabled(),
            Bounds = new Rectangle(pad, U(112), innerW, U(26))
        };

        Label lblDir = new Label
        {
            Text = "默认保存图片位置（留空则在首次点“保存”时选择，两边自动同步）：",
            Bounds = new Rectangle(pad, U(148), innerW, U(22)),
            TextAlign = ContentAlignment.MiddleLeft
        };

        int browseW = U(66);
        int openW = U(76);
        int gap = U(6);
        boxSaveDir = new TextBox
        {
            Bounds = new Rectangle(pad, U(174), innerW - browseW - openW - gap * 2, U(28)),
            Text = current.EffectiveSaveDir
        };

        Button btnBrowse = new Button
        {
            Text = "浏览...",
            Bounds = new Rectangle(boxSaveDir.Right + gap, U(173), browseW, U(30))
        };
        btnBrowse.Click += delegate
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "选择默认保存图片位置";
                string startDir = boxSaveDir.Text.Trim();
                if (Directory.Exists(startDir))
                    fbd.SelectedPath = startDir;
                else if (Directory.Exists(AppConfig.FallbackPicturesDir()))
                    fbd.SelectedPath = AppConfig.FallbackPicturesDir();
                if (fbd.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(fbd.SelectedPath))
                    boxSaveDir.Text = fbd.SelectedPath;
            }
        };

        Button btnOpenDir = new Button
        {
            Text = "打开位置",
            Bounds = new Rectangle(btnBrowse.Right + gap, U(173), openW, U(30))
        };
        btnOpenDir.Click += delegate
        {
            string dir = boxSaveDir.Text.Trim();
            if (string.IsNullOrEmpty(dir))
            {
                MessageBox.Show(this, "尚未设置默认保存图片位置，请先点击“浏览...”选择文件夹。", "1m截图");
                return;
            }
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开目录：" + ex.Message, "1m截图");
            }
        };

        int btnY = U(226);
        int btnH = U(32);

        Button btnExit = new Button
        {
            Text = "退出软件",
            Bounds = new Rectangle(pad, btnY, U(92), btnH),
            ForeColor = Color.FromArgb(190, 40, 45)
        };
        btnExit.Click += delegate
        {
            ExitRequested = true;
            DialogResult = DialogResult.Abort;
            Close();
        };

        Button btnCancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Bounds = new Rectangle(ClientSize.Width - pad - U(80), btnY, U(80), btnH)
        };

        Button btnOk = new Button
        {
            Text = "保存",
            Bounds = new Rectangle(btnCancel.Left - gap - U(80), btnY, U(80), btnH)
        };
        btnOk.Click += delegate
        {
            if (chkAutoSave.Checked && string.IsNullOrEmpty(boxSaveDir.Text.Trim()))
            {
                MessageBox.Show(this, "开启“复制截图时自动保存”前，请先选择默认保存图片位置。", "1m截图");
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.Add(lblHotkey);
        Controls.Add(boxHotkey);
        Controls.Add(chkAutoSave);
        Controls.Add(chkAutoStart);
        Controls.Add(lblDir);
        Controls.Add(boxSaveDir);
        Controls.Add(btnBrowse);
        Controls.Add(btnOpenDir);
        Controls.Add(btnExit);
        Controls.Add(btnOk);
        Controls.Add(btnCancel);

        Controls.Add(new Label {
            Bounds = new Rectangle(pad, U(273), innerW, 1),
            BackColor = SystemColors.ControlLight, AutoSize = false
        });
        Controls.Add(new Label {
            Text = "1m截图 v" + typeof(Program).Assembly.GetName().Version.ToString(3),
            Bounds = new Rectangle(pad, U(281), innerW - U(252), U(28)),
            ForeColor = SystemColors.GrayText, TextAlign = ContentAlignment.MiddleLeft
        });
        AddProjectLink("软件主页", ProjectLinks.Home, 3);
        AddProjectLink("下载最新版", ProjectLinks.Latest, 2);
        AddProjectLink("反馈问题", ProjectLinks.Issues, 1);

        AcceptButton = btnOk;
        CancelButton = btnCancel;
    }

    private readonly ToolTip linkTips = new ToolTip();

    private void AddProjectLink(string title, string url, int slot)
    {
        LinkLabel link = new LinkLabel {
            Text = title, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(ClientSize.Width - U(16 + 84 * slot), U(281), U(84), U(28)),
            LinkBehavior = LinkBehavior.HoverUnderline, LinkColor = Color.FromArgb(0, 96, 160)
        };
        linkTips.SetToolTip(link, url == ProjectLinks.Latest
            ? "查看 GitHub 最新正式版，下载前请核对版本号" : url);
        link.LinkClicked += delegate { ProjectLinks.Open(url); };
        Controls.Add(link);
    }

    private int U(int v) { return (int)Math.Round(v * scale); }

    private void BoxHotkey_KeyDown(object sender, KeyEventArgs e)
    {
        e.SuppressKeyPress = true;
        Keys k = e.KeyCode;
        if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin)
            return;

        uint mods = 0;
        if (e.Control) mods |= Win32.MOD_CONTROL;
        if (e.Alt) mods |= Win32.MOD_ALT;
        if (e.Shift) mods |= Win32.MOD_SHIFT;

        bool isFunctionKey = (k >= Keys.F1 && k <= Keys.F12);
        if (mods == 0 && !isFunctionKey)
            return;

        SelectedMods = mods;
        SelectedKey = k;
        boxHotkey.Text = Win32.FormatHotkey(mods, k);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) linkTips.Dispose();
        if (disposing && uiFont != null) uiFont.Dispose();
        base.Dispose(disposing);
    }
}
