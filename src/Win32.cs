using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

static class Win32
{
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TRANSPARENT = 0x00000020;

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public Rectangle ToRectangle()
        {
            return Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public static float GetDpiScaleAt(Point screenPt)
    {
        try
        {
            IntPtr hmon = MonitorFromPoint(screenPt, MONITOR_DEFAULTTONEAREST);
            if (hmon != IntPtr.Zero)
            {
                uint dx, dy;
                if (GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out dx, out dy) == 0 && dx >= 96)
                    return Math.Max(1f, dx / 96f);
            }
        }
        catch { }

        try
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                return Math.Max(1f, g.DpiX / 96f);
        }
        catch
        {
            return 1f;
        }
    }

    public static List<Rectangle> GetVisibleWindowRects(Rectangle virtualScreen)
    {
        return GetVisibleWindowRects(virtualScreen, IntPtr.Zero);
    }

    public static List<Rectangle> GetVisibleWindowRects(Rectangle virtualScreen, IntPtr excludeHwnd)
    {
        List<Rectangle> list = new List<Rectangle>();
        IntPtr shell = GetShellWindow();
        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
        {
            if (hWnd == shell || hWnd == excludeHwnd || !IsWindowVisible(hWnd) || IsIconic(hWnd))
                return true;

            int exStyle = GetWindowLong(hWnd, -20);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                return true;

            int cloaked = 0;
            try
            {
                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, Marshal.SizeOf(typeof(int))) == 0 && cloaked != 0)
                    return true;
            }
            catch { }

            RECT rc;
            Rectangle rect;
            bool gotDwm = false;
            try
            {
                gotDwm = DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf(typeof(RECT))) == 0;
            }
            catch
            {
                rc = new RECT();
            }

            if (gotDwm)
                rect = rc.ToRectangle();
            else if (GetWindowRect(hWnd, out rc))
                rect = rc.ToRectangle();
            else
                return true;

            rect = Rectangle.Intersect(rect, virtualScreen);
            if (rect.Width >= 24 && rect.Height >= 24)
            {
                rect.Offset(-virtualScreen.X, -virtualScreen.Y);
                list.Add(rect);
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static string SaveTempClipboardPng(Bitmap bmp)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "1m截图");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string file = Path.Combine(dir, "1m截图_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
            bmp.Save(file, ImageFormat.Png);

            // Keep only the 20 most recent temp clipboard PNGs
            try
            {
                string[] existing = Directory.GetFiles(dir, "1m截图_*.png");
                if (existing.Length > 20)
                {
                    Array.Sort(existing, delegate(string a, string b)
                    {
                        return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
                    });
                    for (int i = 20; i < existing.Length; i++)
                    {
                        try { File.Delete(existing[i]); } catch { }
                    }
                }
            }
            catch { }

            return file;
        }
        catch
        {
            return null;
        }
    }

    public static void CopyImageToClipboard(Bitmap bmp)
    {
        string tempFile = SaveTempClipboardPng(bmp);
        using (MemoryStream pngStream = new MemoryStream())
        using (MemoryStream dropEffect = new MemoryStream(BitConverter.GetBytes(1))) // DROPEFFECT_COPY
        {
            bmp.Save(pngStream, ImageFormat.Png);
            pngStream.Position = 0;

            DataObject data = new DataObject();
            data.SetData(DataFormats.Bitmap, true, bmp);
            data.SetData("PNG", false, pngStream);
            if (!string.IsNullOrEmpty(tempFile))
            {
                StringCollection files = new StringCollection();
                files.Add(tempFile);
                data.SetFileDropList(files);
                data.SetData("Preferred DropEffect", false, dropEffect);
            }
            Clipboard.SetDataObject(data, true, 8, 70);
        }
    }

    public static void SaveImageByExtension(Bitmap bmp, string filePath, int filterIndex)
    {
        string ext = Path.GetExtension(filePath);
        bool isJpeg = false;
        if (!string.IsNullOrEmpty(ext))
        {
            isJpeg = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                  || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            isJpeg = (filterIndex == 2);
        }

        if (!isJpeg)
        {
            bmp.Save(filePath, ImageFormat.Png);
            return;
        }

        ImageCodecInfo jpegCodec = null;
        foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
        {
            if (codec.FormatID == ImageFormat.Jpeg.Guid)
            {
                jpegCodec = codec;
                break;
            }
        }
        if (jpegCodec == null)
        {
            bmp.Save(filePath, ImageFormat.Jpeg);
            return;
        }
        using (EncoderParameters ep = new EncoderParameters(1))
        {
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
            bmp.Save(filePath, jpegCodec, ep);
        }
    }

    public static bool ExcludeFromCapture(IntPtr handle)
    {
        try
        {
            uint val;
            return SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE)
                && GetWindowDisplayAffinity(handle, out val)
                && val == WDA_EXCLUDEFROMCAPTURE;
        }
        catch
        {
            return false;
        }
    }

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "1m截图";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                if (key == null) return false;
                string val = key.GetValue(RunValueName) as string;
                return !string.IsNullOrEmpty(val);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool SetAutoStart(bool enable, out string error)
    {
        error = null;
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (key == null)
                {
                    error = "无法访问开机启动注册表项。";
                    return false;
                }
                if (enable)
                    key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\" --tray");
                else
                    key.DeleteValue(RunValueName, false);
                return true;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static Icon GetAppIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch { return null; }
    }

    public static string RunSaveAsDialog(IWin32Window owner, Bitmap bmp, AppConfig config, bool isLongShot)
    {
        using (SaveFileDialog dlg = new SaveFileDialog())
        {
            dlg.Filter = "PNG 图片|*.png|JPEG 图片|*.jpg";
            dlg.FileName = (isLongShot ? "1m截图_长图_" : "1m截图_") + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            dlg.RestoreDirectory = true;
            string initDir = (config != null && config.HasSaveDir) ? config.EffectiveSaveDir : AppConfig.FallbackPicturesDir();
            if (Directory.Exists(initDir)) dlg.InitialDirectory = initDir;
            if (dlg.ShowDialog(owner) != DialogResult.OK) return null;
            SaveImageByExtension(bmp, dlg.FileName, dlg.FilterIndex);
            return dlg.FileName;
        }
    }

    public static void RevealFileInExplorer(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + filePath + "\"");
            else
            {
                string d = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d))
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + d + "\"");
            }
        }
        catch { }
    }

    public static string FormatHotkey(uint mods, Keys key)
    {
        List<string> parts = new List<string>();
        if ((mods & MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & MOD_SHIFT) != 0) parts.Add("Shift");
        if ((mods & MOD_WIN) != 0) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join("+", parts.ToArray());
    }
}

sealed class AppConfig
{
    public uint HotkeyMods = Win32.MOD_CONTROL | Win32.MOD_ALT;
    public Keys HotkeyKey = Keys.A;
    public bool AutoSave;
    public string SaveDir = "";
    public string ConfigPath = DefaultConfigPath();

    public bool HasSaveDir
    {
        get { return !string.IsNullOrEmpty(SaveDir) && SaveDir.Trim().Length > 0; }
    }

    public string EffectiveSaveDir
    {
        get { return HasSaveDir ? SaveDir.Trim() : ""; }
    }

    public static string FallbackPicturesDir()
    {
        string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return string.IsNullOrEmpty(pics)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : pics;
    }

    public static string DefaultConfigPath()
    {
        return Path.Combine(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "1m截图"),
            "config.ini");
    }

    public void Load(string path)
    {
        ConfigPath = path;
        try
        {
            if (!File.Exists(path)) return;
            foreach (string line in File.ReadAllLines(path, System.Text.Encoding.UTF8))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                uint u;
                int n;
                bool b;
                if (k == "mods" && uint.TryParse(v, out u)) HotkeyMods = u;
                else if (k == "key" && int.TryParse(v, out n) && n > 0) HotkeyKey = (Keys)n;
                else if (k == "autoSave" && bool.TryParse(v, out b)) AutoSave = b;
                else if (k == "saveDir") SaveDir = v;
            }
        }
        catch { }
    }

    public void Save()
    {
        if (!string.IsNullOrEmpty(ConfigPath))
            Save(ConfigPath);
    }

    public void Save(string path)
    {
        ConfigPath = path;
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllLines(path, new string[]
            {
                "mods=" + HotkeyMods,
                "key=" + (int)HotkeyKey,
                "autoSave=" + AutoSave,
                "saveDir=" + EffectiveSaveDir
            }, System.Text.Encoding.UTF8);
        }
        catch { }
    }

    public string EnsureDefaultSaveDir(IWin32Window owner)
    {
        if (!HasSaveDir)
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "请选择默认保存图片位置（后续点“保存”将直接存到此目录，并与设置同步）";
                string fallback = FallbackPicturesDir();
                if (Directory.Exists(fallback)) fbd.SelectedPath = fallback;
                if (fbd.ShowDialog(owner) != DialogResult.OK || string.IsNullOrEmpty(fbd.SelectedPath))
                    return null;
                SaveDir = fbd.SelectedPath.Trim();
                Save();
            }
        }

        string dir = EffectiveSaveDir;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        return dir;
    }

    public string SaveToDefaultDir(Bitmap bmp, bool isLongShot, IWin32Window owner)
    {
        string dir = EnsureDefaultSaveDir(owner);
        if (string.IsNullOrEmpty(dir)) return null;
        string prefix = isLongShot ? "1m截图_长图_" : "1m截图_";
        string path = Path.Combine(dir, prefix + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    public string TryAutoSave(Bitmap bmp, bool isLongShot)
    {
        if (!AutoSave || !HasSaveDir) return null;
        string dir = EffectiveSaveDir;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        string prefix = isLongShot ? "1m截图_长图_" : "1m截图_";
        string path = Path.Combine(dir, prefix + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
        bmp.Save(path, ImageFormat.Png);
        return path;
    }
}
