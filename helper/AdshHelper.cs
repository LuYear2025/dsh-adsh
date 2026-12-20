// ADSH (Ask DeepSeek Harness) — Windows overlay helper.
// Responsibilities:
//   * global low-level keyboard hook: typing /adst or /adsr in ANY app triggers ADSH
//   * full-screen flat capture page (dimmed frozen screen, accent selection, graphical hints)
//   * boundary "running light" (marquee) that runs while the capture page is already usable
//   * always-on-top flat answer window with custom-drawn answer text, model picker and
//     icon buttons (stop / copy / close)
// Protocol: one JSON object per line on stdin (host -> helper) and stdout (helper -> host).
// Built with .NET Framework 4.x csc; keep the syntax C# 5 compatible.
//
// Performance notes:
//   * every pixel metric is scaled by the system DPI (fonts already scale), so the UI is the
//     same logical size on 100% / 175% / 200% displays instead of looking cramped;
//   * the capture page repaints ONLY the actual update region scans from the frozen bitmap
//     (never the bounding box of the region), so dragging / the marquee stays cheap;
//   * the answer window is fully custom-painted with double buffering and a cached text
//     layout; stream deltas are coalesced by the host (~70 ms) and flushed here (~80 ms);
//   * idle: no timers, no polling, the only global hook is a low-level keyboard hook.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Adsh
{
    internal static class Native
    {
        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
    }

    internal static class Ui
    {
        public static readonly float Scale = ComputeScale();

        private static float ComputeScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    float s = g.DpiX / 96f;
                    if (s < 1f) s = 1f;
                    if (s > 4f) s = 4f;
                    return s;
                }
            }
            catch { return 1f; }
        }

        public static int Px(float v)
        {
            return (int)Math.Round(v * Scale);
        }

        public static float Pf(float v)
        {
            return v * Scale;
        }
    }

    internal static class Palette
    {
        // Flat dark theme shared by the capture page and the answer window.
        public static readonly Color Bg = Color.FromArgb(18, 21, 26);
        public static readonly Color Header = Color.FromArgb(22, 26, 32);
        public static readonly Color Panel = Color.FromArgb(21, 25, 31);
        public static readonly Color Elevated = Color.FromArgb(30, 35, 43);
        public static readonly Color Hover = Color.FromArgb(39, 45, 55);
        public static readonly Color Border = Color.FromArgb(44, 50, 60);
        public static readonly Color Text = Color.FromArgb(233, 238, 243);
        public static readonly Color Muted = Color.FromArgb(148, 158, 172);
        public static readonly Color Faint = Color.FromArgb(98, 108, 121);
        public static readonly Color Danger = Color.FromArgb(255, 138, 128);
        public static readonly Color DangerBg = Color.FromArgb(58, 36, 40);
        public static readonly Color DangerHover = Color.FromArgb(80, 44, 49);
    }

    internal static class DrawUtil
    {
        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = radius * 2;
            if (d <= 0) { path.AddRectangle(r); return path; }
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static Color Alpha(Color c, int alpha)
        {
            if (alpha < 0) alpha = 0;
            if (alpha > 255) alpha = 255;
            return Color.FromArgb(alpha, c.R, c.G, c.B);
        }
    }

    internal sealed class Wire
    {
        public static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer();
        private readonly object _lock = new object();
        private readonly StreamWriter _out;

        public Wire(Stream stdout)
        {
            Serializer.MaxJsonLength = int.MaxValue;
            _out = new StreamWriter(stdout, new UTF8Encoding(false), 8192);
            _out.AutoFlush = true;
        }

        public static Dictionary<string, object> AsObject(object value)
        {
            return value as Dictionary<string, object>;
        }

        public static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return "";
        }

        public static long GetLong(Dictionary<string, object> d, string key, long fallback)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt64(v); }
                catch { }
            }
            return fallback;
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool fallback)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is bool) return (bool)v;
            return fallback;
        }

        public static object[] GetArray(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                object[] arr = v as object[];
                if (arr != null) return arr;
                System.Collections.ArrayList list = v as System.Collections.ArrayList;
                if (list != null) return list.ToArray();
            }
            return new object[0];
        }

        public void Send(Dictionary<string, object> msg)
        {
            lock (_lock)
            {
                try { _out.WriteLine(Serializer.Serialize(msg)); }
                catch { }
            }
        }
    }

    internal sealed class OverlaySettings
    {
        public Color Accent = Color.FromArgb(140, 233, 228);
        public bool AutoSend = true;
        public int MarqueeMs = 1500;
        public bool ShowHints = true;

        public void Apply(Dictionary<string, object> d)
        {
            if (d == null) return;
            string accent = Wire.GetString(d, "accentColor");
            Color c;
            if (TryParseColor(accent, out c)) Accent = c;
            AutoSend = Wire.GetBool(d, "autoSend", AutoSend);
            ShowHints = Wire.GetBool(d, "showHints", ShowHints);
            int ms = (int)Wire.GetLong(d, "marqueeMs", MarqueeMs);
            if (ms >= 300 && ms <= 10000) MarqueeMs = ms;
        }

        public static bool TryParseColor(string hex, out Color color)
        {
            color = Color.Empty;
            if (string.IsNullOrEmpty(hex)) return false;
            string s = hex.Trim();
            if (s.StartsWith("#")) s = s.Substring(1);
            if (s.Length != 6) return false;
            try
            {
                int r = Convert.ToInt32(s.Substring(0, 2), 16);
                int g = Convert.ToInt32(s.Substring(2, 2), 16);
                int b = Convert.ToInt32(s.Substring(4, 2), 16);
                color = Color.FromArgb(255, r, g, b);
                return true;
            }
            catch { return false; }
        }
    }

    internal sealed class AdshApp
    {
        private readonly Wire _wire;
        private Control _invoker;
        private ResultForm _result;
        private IntPtr _hook = IntPtr.Zero;
        private Native.LowLevelKeyboardProc _hookProc;
        private readonly StringBuilder _typed = new StringBuilder(32);
        private volatile bool _capturing;
        private CaptureForm _captureForm;
        private readonly OverlaySettings _settings = new OverlaySettings();

        public AdshApp()
        {
            _wire = new Wire(Console.OpenStandardOutput());
        }

        public OverlaySettings Settings
        {
            get { return _settings; }
        }

        public void SendEvent(string type, params object[] kv)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["type"] = type;
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                d[Convert.ToString(kv[i])] = kv[i + 1];
            }
            _wire.Send(d);
        }

        public void Start()
        {
            _invoker = new Control();
            IntPtr forced = _invoker.Handle;
            GC.KeepAlive(forced);
            Thread reader = new Thread(ReadStdin);
            reader.IsBackground = true;
            reader.Name = "adsh-stdin";
            reader.Start();
            _hookProc = HookCallback;
            _hook = Native.SetWindowsHookEx(13, _hookProc, Native.GetModuleHandle(null), 0);
            SendEvent("ready");
        }

        public void Dispose()
        {
            try { if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; } catch { }
            try { if (_result != null && !_result.IsDisposed) _result.Dispose(); } catch { }
        }

        private void ReadStdin()
        {
            try
            {
                using (StreamReader reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;
                        Dictionary<string, object> msg = null;
                        try { msg = Wire.AsObject(Wire.Serializer.DeserializeObject(line)); }
                        catch { }
                        if (msg == null) continue;
                        Dictionary<string, object> captured = msg;
                        try { _invoker.BeginInvoke((Action)(delegate { HandleHostMessage(captured); })); }
                        catch { }
                    }
                }
            }
            catch { }
            try { _invoker.BeginInvoke((Action)(delegate { Application.Exit(); })); }
            catch { }
        }

        private void EnsureResult()
        {
            if (_result == null || _result.IsDisposed)
            {
                _result = new ResultForm(this, _settings.Accent);
            }
        }

        private void HandleHostMessage(Dictionary<string, object> msg)
        {
            string type = Wire.GetString(msg, "type");
            if (type == "configure")
            {
                _settings.Apply(Wire.AsObject(msg != null && msg.ContainsKey("settings") ? msg["settings"] : null));
                EnsureResult();
                _result.ApplyAccent(_settings.Accent);
                _result.Configure(msg);
            }
            else if (type == "settings")
            {
                _settings.Apply(Wire.AsObject(msg != null && msg.ContainsKey("settings") ? msg["settings"] : null));
                if (_result != null && !_result.IsDisposed) _result.ApplyAccent(_settings.Accent);
            }
            else if (type == "preview")
            {
                OnCommand("adsr");
            }
            else if (type == "stream-start")
            {
                EnsureResult();
                _result.StartStream(Wire.GetString(msg, "requestId"), Wire.GetString(msg, "modelLabel"));
            }
            else if (type == "stream-delta")
            {
                if (_result != null) _result.AppendDelta(Wire.GetString(msg, "requestId"), Wire.GetString(msg, "text"));
            }
            else if (type == "stream-status")
            {
                if (_result != null) _result.SetStatus(Wire.GetString(msg, "requestId"), Wire.GetString(msg, "status"), Wire.GetLong(msg, "tokens", -1), Wire.GetLong(msg, "limit", -1));
            }
            else if (type == "stream-usage")
            {
                if (_result != null) _result.SetUsage(Wire.GetString(msg, "requestId"), Wire.GetLong(msg, "tokens", 0), Wire.GetLong(msg, "limit", 0));
            }
            else if (type == "stream-end")
            {
                if (_result != null) _result.EndStream(Wire.GetString(msg, "requestId"), Wire.GetString(msg, "reason"), Wire.GetString(msg, "message"), Wire.GetLong(msg, "tokens", 0), Wire.GetLong(msg, "limit", 0));
            }
        }

        // ------------------------------------------------------------ keyboard hook

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && !_capturing)
                {
                    int m = wParam.ToInt32();
                    if (m == 0x0100 || m == 0x0104)
                    {
                        int vk = Marshal.ReadInt32(lParam);
                        HandleKey(vk);
                    }
                }
            }
            catch { }
            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private void HandleKey(int vk)
        {
            // Ignore Shift presses without breaking the typed sequence.
            if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) return;
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool win = ((Native.GetAsyncKeyState(0x5B) | Native.GetAsyncKeyState(0x5C)) & 0x8000) != 0;
            if (ctrl || alt || win)
            {
                _typed.Length = 0;
                return;
            }
            if (vk == 0x08)
            {
                if (_typed.Length > 0) _typed.Length = _typed.Length - 1;
                return;
            }
            char ch = '\0';
            if (vk >= 0x41 && vk <= 0x5A) ch = (char)(vk + 32);
            else if (vk == 0xBF) ch = '/';
            if (ch == '\0')
            {
                _typed.Length = 0;
                return;
            }
            _typed.Append(ch);
            if (_typed.Length > 16) _typed.Remove(0, _typed.Length - 16);
            string s = _typed.ToString();
            string cmd = null;
            if (s.EndsWith("/adst", StringComparison.Ordinal)) cmd = "adst";
            else if (s.EndsWith("/adsr", StringComparison.Ordinal)) cmd = "adsr";
            if (cmd != null)
            {
                _typed.Length = 0;
                if (!_capturing)
                {
                    string capturedCmd = cmd;
                    try { _invoker.BeginInvoke((Action)(delegate { OnCommand(capturedCmd); })); }
                    catch { }
                }
            }
        }

        // ------------------------------------------------------------ capture flow

        private void OnCommand(string command)
        {
            if (_capturing) return;
            _capturing = true;
            SendEvent("trigger", "command", command);
            Bitmap screen = null;
            Bitmap dimmed = null;
            string sourcePath = null;
            try
            {
                // Freeze the screen BEFORE any overlay appears, so the capture is instant
                // and the marquee / hints never end up inside the screenshot.
                Rectangle vb = SystemInformation.VirtualScreen;
                screen = new Bitmap(vb.Width, vb.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(screen))
                {
                    g.CopyFromScreen(vb.Left, vb.Top, 0, 0, new Size(vb.Width, vb.Height), CopyPixelOperation.SourceCopy);
                }
                // Pre-dim once: every drag / marquee frame then blits a ready dimmed background
                // instead of alpha-blending a translucent dim layer over the frozen screen.
                dimmed = new Bitmap(vb.Width, vb.Height, PixelFormat.Format32bppRgb);
                using (Graphics gd = Graphics.FromImage(dimmed))
                {
                    gd.DrawImageUnscaled(screen, 0, 0);
                    using (SolidBrush db = new SolidBrush(Color.FromArgb(126, 8, 10, 14)))
                    {
                        gd.FillRectangle(db, 0, 0, vb.Width, vb.Height);
                    }
                }
                // Keep the undimmed original out of memory: save it to a temp PNG in the
                // background, decode it only when the final crop (or manual-mode brighten) needs it.
                sourcePath = Path.Combine(Path.GetTempPath(), "adsh-src-" + Guid.NewGuid().ToString("N") + ".png");
                ManualResetEvent sourceSaved = new ManualResetEvent(false);
                Bitmap toSave = screen;
                screen = null;
                Thread saver = new Thread(delegate()
                {
                    try { toSave.Save(sourcePath, ImageFormat.Png); }
                    catch { }
                    finally
                    {
                        try { toSave.Dispose(); } catch { }
                        try { sourceSaved.Set(); } catch { }
                    }
                });
                saver.IsBackground = true;
                saver.Name = "adsh-src-save";
                saver.Start();
                CaptureForm form = new CaptureForm(dimmed, sourcePath, sourceSaved, vb, _settings, delegate(string imagePath)
                {
                    _captureForm = null;
                    _capturing = false;
                    if (imagePath != null) SendEvent("query", "command", command, "imagePath", imagePath);
                    else SendEvent("capture-cancelled");
                });
                dimmed = null;
                _captureForm = form;
                form.Show();
            }
            catch (Exception ex)
            {
                if (screen != null) { try { screen.Dispose(); } catch { } }
                if (dimmed != null) { try { dimmed.Dispose(); } catch { } }
                if (sourcePath != null) { try { File.Delete(sourcePath); } catch { } }
                _capturing = false;
                SendEvent("log", "message", "capture start failed: " + ex.Message);
                SendEvent("capture-cancelled");
            }
        }
    }

    /// <summary>Flat region-capture page: dimmed frozen screen, accent selection, graphical hints.</summary>
    internal sealed class CaptureForm : Form
    {
        private readonly Bitmap _screen;
        private readonly string _sourcePath;
        private readonly ManualResetEvent _sourceSaved;
        private Bitmap _originalPic;
        private readonly OverlaySettings _settings;
        private Action<string> _done;
        private readonly Color _accent;
        private Point _start;
        private Point _current;
        private bool _dragging;
        private bool _hasSelection;
        private bool _finished;
        private Rectangle _sel;
        private Rectangle _lastPaintedSel;
        private Rectangle _hintsRect;
        private readonly float _s;
        private readonly Font _fontTitle;
        private readonly Font _fontTileTitle;
        private readonly Font _fontBadge;
        private readonly int _marqueeMs;
        private readonly DateTime _marqueeStart;
        private readonly System.Windows.Forms.Timer _marqueeTimer;
        private List<MarqueeStrip> _strips;
        private double _prevLightElapsed;
        private readonly System.Windows.Forms.Timer _dragTimer;
        private Rectangle _pendingDirty;
        private readonly SolidBrush _panelBrush;
        private readonly Pen _panelBorderPen;
        private readonly Pen _accentPen;
        private readonly SolidBrush _accentBrush;
        private readonly SolidBrush _accentSoftBrush;
        private readonly Pen _baseBorderPen;
        private readonly SolidBrush _marqueeHeadBrush;
        private readonly SolidBrush _marqueeTailBrush;
        private readonly SolidBrush _marqueeDotBrush;
        private readonly Pen _cornerPen;
        private readonly SolidBrush _badgeFillBrush;
        private readonly Pen _badgeBorderPen;

        public CaptureForm(Bitmap dimmedScreen, string sourcePath, ManualResetEvent sourceSaved, Rectangle virtualBounds, OverlaySettings settings, Action<string> done)
        {
            _screen = dimmedScreen;
            _sourcePath = sourcePath;
            _sourceSaved = sourceSaved;
            _settings = settings;
            _done = done;
            _accent = settings.Accent;
            _s = Ui.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = virtualBounds;
            BackColor = Color.FromArgb(8, 10, 14);
            // No full-window back buffer here: we repaint only the actual update region.
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, false);
            SetStyle(ControlStyles.DoubleBuffer, false);
            Cursor = Cursors.Cross;
            KeyPreview = true;

            _fontTitle = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _fontTileTitle = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _fontBadge = new Font("Segoe UI", 9f, FontStyle.Bold);

            _panelBrush = new SolidBrush(Color.FromArgb(246, 22, 26, 32));
            _panelBorderPen = new Pen(Color.FromArgb(46, 52, 62), Pf(1f));
            _accentPen = new Pen(_accent, Pf(2f));
            _accentBrush = new SolidBrush(_accent);
            _accentSoftBrush = new SolidBrush(DrawUtil.Alpha(_accent, 34));
            _baseBorderPen = new Pen(DrawUtil.Alpha(_accent, 84), Pf(2f));
            _marqueeHeadBrush = new SolidBrush(_accent);
            _marqueeTailBrush = new SolidBrush(DrawUtil.Alpha(_accent, 96));
            _marqueeDotBrush = new SolidBrush(Color.FromArgb(255, 255, 255, 255));
            _cornerPen = new Pen(Color.FromArgb(255, 255, 255, 255), Pf(3f));
            _cornerPen.StartCap = LineCap.Round;
            _cornerPen.EndCap = LineCap.Round;
            _badgeFillBrush = new SolidBrush(Color.FromArgb(238, 16, 20, 26));
            _badgeBorderPen = new Pen(DrawUtil.Alpha(_accent, 170), Pf(1f));

            int panelW = Px(344);
            int panelH = Px(92);
            _hintsRect = new Rectangle(Px(26), ClientSize.Height - panelH - Px(26), panelW, panelH);

            _marqueeMs = settings.MarqueeMs < 300 ? 300 : settings.MarqueeMs;
            _marqueeStart = DateTime.UtcNow;
            _dragTimer = new System.Windows.Forms.Timer();
            _dragTimer.Interval = 40;
            _dragTimer.Tick += delegate { OnDragTick(); };
            _marqueeTimer = new System.Windows.Forms.Timer();
            _marqueeTimer.Interval = 33;
            _marqueeTimer.Tick += delegate { OnMarqueeTick(); };
            Shown += delegate
            {
                Activate();
                Focus();
                if (_marqueeMs > 0)
                {
                    // Let the frozen screen paint first, then bring up the running light.
                    BeginInvoke((Action)(delegate
                    {
                        if (_finished || IsDisposed) return;
                        EnsureStrips();
                        _prevLightElapsed = 0.0;
                        InvalidateStripLight(0.0);
                        _marqueeTimer.Start();
                    }));
                }
            };
        }

        private int Px(float v)
        {
            return (int)Math.Round(v * _s);
        }

        private float Pf(float v)
        {
            return v * _s;
        }

        private void OnMarqueeTick()
        {
            double elapsed = (DateTime.UtcNow - _marqueeStart).TotalMilliseconds;
            if (elapsed >= _marqueeMs + 40)
            {
                _marqueeTimer.Stop();
                HideStrips();
                return;
            }
            double cur = Math.Min(elapsed, _marqueeMs);
            InvalidateStripLight(_prevLightElapsed);
            if (cur != _prevLightElapsed) InvalidateStripLight(cur);
            _prevLightElapsed = cur;
        }

        private void InvalidateStripLight(double elapsed)
        {
            if (_strips == null || elapsed >= _marqueeMs) return;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 16 || h <= 16) return;
            double p = elapsed / _marqueeMs;
            if (p < 0) p = 0;
            if (p > 1) p = 1;
            double per = 2.0 * (w + h);
            double head = p * per;
            double blockLen = Math.Min(Pf(190f), per * 0.22);
            if (blockLen < Pf(60f)) blockLen = Pf(60f);
            int thick = Px(7) + Px(6);
            List<Rectangle> rects = new List<Rectangle>();
            double a = head - blockLen;
            double b = head;
            double per2 = 2.0 * (w + h);
            if (a < 0)
            {
                AddPerimeterRects(rects, a + per2, per2, w, h, thick);
                AddPerimeterRects(rects, 0, b, w, h, thick);
            }
            else if (b > per2)
            {
                AddPerimeterRects(rects, a, per2, w, h, thick);
                AddPerimeterRects(rects, 0, b - per2, w, h, thick);
            }
            else
            {
                AddPerimeterRects(rects, a, b, w, h, thick);
            }
            PointF hp = PerimeterPoint(head, w, h);
            float r = (thick + Px(4)) * 0.5f;
            rects.Add(new Rectangle((int)(hp.X - r), (int)(hp.Y - r), (int)(r * 2), (int)(r * 2)));
            for (int i = 0; i < rects.Count; i++)
            {
                Rectangle rect = rects[i];
                for (int s = 0; s < _strips.Count; s++)
                {
                    MarqueeStrip strip = _strips[s];
                    Rectangle local = new Rectangle(rect.X - strip.Left, rect.Y - strip.Top, rect.Width, rect.Height);
                    local.Intersect(new Rectangle(0, 0, strip.Width, strip.Height));
                    if (local.Width > 0 && local.Height > 0) strip.Invalidate(local, false);
                }
            }
        }

        private static void AddPerimeterRects(List<Rectangle> list, double a, double b, int w, int h, int t)
        {
            if (b <= a) return;
            double per = 2.0 * (w + h);
            double[] bounds = { 0, w, w + h, 2.0 * w + h, per };
            for (int e = 0; e < 4; e++)
            {
                double lo = bounds[e];
                double hi = bounds[e + 1];
                double s0 = Math.Max(a, lo);
                double s1 = Math.Min(b, hi);
                if (s1 <= s0) continue;
                float l0 = (float)(s0 - lo);
                float l1 = (float)(s1 - lo);
                Rectangle rr;
                if (e == 0) rr = new Rectangle((int)l0, 0, (int)Math.Ceiling(l1 - l0), t);
                else if (e == 1) rr = new Rectangle(w - t, (int)l0, t, (int)Math.Ceiling(l1 - l0));
                else if (e == 2) rr = new Rectangle(w - (int)Math.Ceiling(l1), h - t, (int)Math.Ceiling(l1 - l0), t);
                else rr = new Rectangle(0, h - (int)Math.Ceiling(l1), t, (int)Math.Ceiling(l1 - l0));
                list.Add(rr);
            }
        }

        // Thin border child windows own the running light, so each repaint only touches a tiny
        // strip (a few dozen pixels tall/wide) instead of the full-screen capture surface.
        private void EnsureStrips()
        {
            if (_strips != null) return;
            _strips = new List<MarqueeStrip>();
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            int t = Px(14);
            if (w <= 2 * t || h <= 2 * t) return;
            _strips.Add(new MarqueeStrip(this, 0, 0, w, t));
            _strips.Add(new MarqueeStrip(this, 0, t, t, h - 2 * t));
            _strips.Add(new MarqueeStrip(this, w - t, t, t, h - 2 * t));
            _strips.Add(new MarqueeStrip(this, 0, h - t, w, t));
            for (int i = 0; i < _strips.Count; i++)
            {
                Controls.Add(_strips[i]);
                _strips[i].BringToFront();
                _strips[i].SetBackground(this);
            }
        }

        private void HideStrips()
        {
            if (_strips == null) return;
            for (int i = 0; i < _strips.Count; i++) _strips[i].Hide();
        }

        private void PaintStrip(MarqueeStrip strip, Graphics g, Rectangle clip)
        {
            Rectangle pr = strip.Bounds;
            if (clip.Width <= 0 || clip.Height <= 0) clip = new Rectangle(0, 0, strip.Width, strip.Height);
            g.SmoothingMode = SmoothingMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.None;
            Bitmap bg = strip.Background;
            if (bg != null) g.DrawImage(bg, clip, clip, GraphicsUnit.Pixel);
            GraphicsState state = g.Save();
            try
            {
                g.TranslateTransform(-pr.X, -pr.Y);
                DrawMarqueeLight(g);
            }
            finally { g.Restore(state); }
        }

        private sealed class MarqueeStrip : Control
        {
            private readonly CaptureForm _owner;

            public MarqueeStrip(CaptureForm owner, int x, int y, int w, int h)
            {
                _owner = owner;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
                SetStyle(ControlStyles.OptimizedDoubleBuffer, false);
                SetStyle(ControlStyles.DoubleBuffer, false);
                SetStyle(ControlStyles.Selectable, false);
                Bounds = new Rectangle(x, y, w, h);
                TabStop = false;
            }

            public Bitmap Background;

            public void SetBackground(CaptureForm owner)
            {
                try
                {
                    Bitmap bg = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
                    using (Graphics g = Graphics.FromImage(bg))
                    {
                        g.DrawImage(owner._screen, new Rectangle(0, 0, Width, Height), Bounds, GraphicsUnit.Pixel);
                        GraphicsState st = g.Save();
                        g.TranslateTransform(-Left, -Top);
                        owner.DrawBaseBorder(g);
                        g.Restore(st);
                    }
                    Background = bg;
                }
                catch { }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { if (Background != null) { Background.Dispose(); Background = null; } } catch { }
                }
                base.Dispose(disposing);
            }

            protected override void WndProc(ref Message m)
            {
                // Let every mouse event fall through to the capture page underneath.
                if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; }
                base.WndProc(ref m);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                _owner.PaintStrip(this, e.Graphics, e.ClipRectangle);
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return false; }
        }

        private static Rectangle NormalizeRect(Point a, Point b)
        {
            int x = Math.Min(a.X, b.X);
            int y = Math.Min(a.Y, b.Y);
            int w = Math.Abs(a.X - b.X);
            int h = Math.Abs(a.Y - b.Y);
            return new Rectangle(x, y, w, h);
        }

        private Point ClampPoint(Point p)
        {
            int x = Math.Max(0, Math.Min(ClientSize.Width, p.X));
            int y = Math.Max(0, Math.Min(ClientSize.Height, p.Y));
            return new Point(x, y);
        }

        private static Rectangle Inflate(Rectangle r, int n)
        {
            return new Rectangle(r.X - n, r.Y - n, r.Width + 2 * n, r.Height + 2 * n);
        }

        private void InvalidateSel(Rectangle r)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            Rectangle d = Inflate(r, Px(48));
            d.Intersect(ClientRectangle);
            if (d.Width > 0 && d.Height > 0) Invalidate(d, false);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_finished) return;
            if (e.Button == MouseButtons.Left)
            {
                Rectangle old = _lastPaintedSel;
                _dragging = true;
                _hasSelection = false;
                _dragTimer.Stop();
                _pendingDirty = Rectangle.Empty;
                _start = ClampPoint(e.Location);
                _current = _start;
                _sel = Rectangle.Empty;
                _lastPaintedSel = Rectangle.Empty;
                InvalidateSel(old);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging || _finished) return;
            _current = ClampPoint(e.Location);
            Rectangle ns = NormalizeRect(_start, _current);
            _sel = ns;
            Rectangle dirty = Rectangle.Union(Inflate(_lastPaintedSel, Px(48)), Inflate(ns, Px(48)));
            dirty.Intersect(ClientRectangle);
            _lastPaintedSel = ns;
            if (dirty.Width > 0 && dirty.Height > 0)
            {
                _pendingDirty = _pendingDirty.IsEmpty ? dirty : Rectangle.Union(_pendingDirty, dirty);
                if (!_dragTimer.Enabled) _dragTimer.Start();
            }
        }

        private void OnDragTick()
        {
            if (!_pendingDirty.IsEmpty)
            {
                Rectangle d = _pendingDirty;
                _pendingDirty = Rectangle.Empty;
                Invalidate(d, false);
            }
            if (!_dragging) _dragTimer.Stop();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_finished || !_dragging || e.Button != MouseButtons.Left) return;
            _dragging = false;
            _dragTimer.Stop();
            _current = ClampPoint(e.Location);
            Rectangle rs = NormalizeRect(_start, _current);
            _sel = rs;
            _hasSelection = rs.Width >= Px(8) && rs.Height >= Px(8);
            if (!_hasSelection)
            {
                Rectangle old = _lastPaintedSel;
                _sel = Rectangle.Empty;
                _lastPaintedSel = Rectangle.Empty;
                Rectangle dr = Rectangle.Union(_pendingDirty, Inflate(old, Px(48)));
                _pendingDirty = Rectangle.Empty;
                dr.Intersect(ClientRectangle);
                if (dr.Width > 0 && dr.Height > 0) Invalidate(dr, false);
                return;
            }
            if (_settings.AutoSend)
            {
                Finish(rs);
                return;
            }
            Rectangle dirty = Rectangle.Union(Inflate(_lastPaintedSel, Px(48)), Inflate(rs, Px(48)));
            dirty = Rectangle.Union(dirty, _pendingDirty);
            _pendingDirty = Rectangle.Empty;
            dirty.Intersect(ClientRectangle);
            _lastPaintedSel = rs;
            if (dirty.Width > 0 && dirty.Height > 0) Invalidate(dirty, false);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (_finished || !_settings.AutoSend) return;
            if (e.Button == MouseButtons.Left)
            {
                Rectangle all = new Rectangle(0, 0, _screen.Width, _screen.Height);
                Finish(all);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                Finish(null);
            }
            else if (e.KeyCode == Keys.Enter && _hasSelection && !_settings.AutoSend)
            {
                Finish(_sel);
            }
        }

        private void Finish(Rectangle? rect)
        {
            if (_finished) return;
            _finished = true;
            string output = null;
            if (rect.HasValue)
            {
                try
                {
                    Rectangle r = rect.Value;
                    r.Intersect(new Rectangle(0, 0, _screen.Width, _screen.Height));
                    if (r.Width > 0 && r.Height > 0 && EnsureOriginal())
                    {
                        string imagePath = Path.Combine(Path.GetTempPath(), "adsh-" + Guid.NewGuid().ToString("N") + ".png");
                        using (Bitmap crop = _originalPic.Clone(r, _originalPic.PixelFormat))
                        {
                            crop.Save(imagePath, ImageFormat.Png);
                        }
                        output = imagePath;
                    }
                }
                catch { output = null; }
            }
            Close();
            Action<string> cb = _done;
            _done = null;
            if (cb != null) cb(output);
        }

        private bool EnsureOriginal()
        {
            if (_originalPic != null) return true;
            try
            {
                if (_sourceSaved != null) _sourceSaved.WaitOne(8000);
                if (string.IsNullOrEmpty(_sourcePath) || !File.Exists(_sourcePath)) return false;
                _originalPic = new Bitmap(_sourcePath);
                return true;
            }
            catch { return false; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { _marqueeTimer.Stop(); _marqueeTimer.Dispose(); } catch { }
            try { _dragTimer.Stop(); _dragTimer.Dispose(); } catch { }
            try { _screen.Dispose(); } catch { }
            try { if (_originalPic != null) _originalPic.Dispose(); } catch { }
            try
            {
                if (!string.IsNullOrEmpty(_sourcePath) && (_sourceSaved == null || _sourceSaved.WaitOne(5000)))
                {
                    File.Delete(_sourcePath);
                }
            }
            catch { }
            try { _fontTitle.Dispose(); } catch { }
            try { _fontTileTitle.Dispose(); } catch { }
            try { _fontBadge.Dispose(); } catch { }
            try { _panelBrush.Dispose(); } catch { }
            try { _panelBorderPen.Dispose(); } catch { }
            try { _accentPen.Dispose(); } catch { }
            try { _accentBrush.Dispose(); } catch { }
            try { _accentSoftBrush.Dispose(); } catch { }
            try { _baseBorderPen.Dispose(); } catch { }
            try { _marqueeHeadBrush.Dispose(); } catch { }
            try { _marqueeTailBrush.Dispose(); } catch { }
            try { _marqueeDotBrush.Dispose(); } catch { }
            try { _cornerPen.Dispose(); } catch { }
            try { _badgeFillBrush.Dispose(); } catch { }
            try { _badgeBorderPen.Dispose(); } catch { }
            base.OnFormClosed(e);
        }

        // ------------------------------------------------------------ painting

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.None;

            Rectangle sel = _dragging ? NormalizeRect(_start, _current) : _sel;
            bool anyHints = false;
            bool anySel = false;

            // The real update region can be several disjoint strips (marquee + selection).
            // Repaint each of its scans individually instead of the whole bounding box.
            Region region = g.Clip.Clone();
            try
            {
                using (Matrix m = new Matrix())
                {
                    RectangleF[] scans = region.GetRegionScans(m);
                    for (int i = 0; i < scans.Length; i++)
                    {
                        Rectangle ri = Rectangle.Round(scans[i]);
                        ri.Intersect(ClientRectangle);
                        if (ri.Width <= 0 || ri.Height <= 0) continue;

                        g.DrawImage(_screen, ri, ri, GraphicsUnit.Pixel);

                        if (sel.Width > 1 && sel.Height > 1)
                        {
                            if (!_dragging)
                            {
                                Rectangle inter = Rectangle.Intersect(sel, ri);
                                if (inter.Width > 0 && inter.Height > 0)
                                {
                                    if (_originalPic == null) EnsureOriginal();
                                    if (_originalPic != null) g.DrawImage(_originalPic, inter, inter, GraphicsUnit.Pixel);
                                }
                            }
                            if (ri.IntersectsWith(Inflate(sel, Px(52)))) anySel = true;
                        }
                        if (ri.IntersectsWith(_hintsRect)) anyHints = true;
                    }
                }
            }
            finally { region.Dispose(); }

            if (anySel && sel.Width > 1 && sel.Height > 1) DrawSelectionChrome(g, sel);
            if (anyHints && _settings.ShowHints) DrawHints(g);
            DrawBaseBorder(g);
        }

        private void DrawBaseBorder(Graphics g)
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 16 || h <= 16) return;
            g.SmoothingMode = SmoothingMode.None;
            float inset = Pf(1f);
            g.DrawRectangle(_baseBorderPen, inset, inset, w - inset * 2f, h - inset * 2f);
        }

        private void DrawMarqueeLight(Graphics g)
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 16 || h <= 16) return;
            double elapsed = (DateTime.UtcNow - _marqueeStart).TotalMilliseconds;
            if (elapsed >= _marqueeMs) return;
            double p = elapsed / _marqueeMs;
            if (p < 0) p = 0;
            if (p > 1) p = 1;
            double per = 2.0 * (w + h);
            double head = p * per;
            double blockLen = Math.Min(Pf(190f), per * 0.22);
            if (blockLen < Pf(60f)) blockLen = Pf(60f);
            double headLen = Math.Min(Pf(70f), blockLen * 0.40);
            double tailLen = blockLen - headLen;
            double hStart = head - headLen;
            double tStart = hStart - tailLen;
            int thick = Px(7);

            FillWrappedRange(g, tStart, hStart, w, h, thick, _marqueeTailBrush);
            FillWrappedRange(g, hStart, head, w, h, thick, _marqueeHeadBrush);

            PointF hp = PerimeterPoint(head, w, h);
            float r = (thick + Pf(2f)) * 0.5f;
            g.FillEllipse(_marqueeDotBrush, hp.X - r, hp.Y - r, r * 2f, r * 2f);
        }

        private static PointF PerimeterPoint(double s, int w, int h)
        {
            double per = 2.0 * (w + h);
            if (per <= 0) return new PointF(0, 0);
            s = s % per;
            if (s < 0) s += per;
            float inset = Ui.Pf(2f);
            if (s < w) return new PointF((float)s, inset);
            s -= w;
            if (s < h) return new PointF(w - inset, (float)s);
            s -= h;
            if (s < w) return new PointF(w - (float)s, h - inset);
            s -= w;
            return new PointF(inset, h - (float)s);
        }

        private static void FillWrappedRange(Graphics g, double a, double b, int w, int h, int t, SolidBrush brush)
        {
            if (b <= a) return;
            double per = 2.0 * (w + h);
            if (per <= 0) return;
            a = a % per;
            if (a < 0) a += per;
            b = b % per;
            if (b < 0) b += per;
            if (b >= a)
            {
                FillPerimeterRange(g, a, b, w, h, t, brush);
            }
            else
            {
                FillPerimeterRange(g, a, per, w, h, t, brush);
                FillPerimeterRange(g, 0, b, w, h, t, brush);
            }
        }

        private static void FillPerimeterRange(Graphics g, double a, double b, int w, int h, int t, SolidBrush brush)
        {
            if (b <= a) return;
            double per = 2.0 * (w + h);
            double[] bounds = { 0, w, w + h, 2.0 * w + h, per };
            for (int e = 0; e < 4; e++)
            {
                double lo = bounds[e];
                double hi = bounds[e + 1];
                double s0 = Math.Max(a, lo);
                double s1 = Math.Min(b, hi);
                if (s1 <= s0) continue;
                float l0 = (float)(s0 - lo);
                float l1 = (float)(s1 - lo);
                RectangleF rr;
                if (e == 0) rr = new RectangleF(l0, 0, l1 - l0, t);
                else if (e == 1) rr = new RectangleF(w - t, l0, t, l1 - l0);
                else if (e == 2) rr = new RectangleF(w - l1, h - t, l1 - l0, t);
                else rr = new RectangleF(0, h - l1, t, l1 - l0);
                g.FillRectangle(brush, rr);
            }
        }

        private void DrawSelectionChrome(Graphics g, Rectangle sel)
        {
            SmoothingMode oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (GraphicsPath box = DrawUtil.RoundRect(sel, Px(5)))
            {
                g.DrawPath(_accentPen, box);
            }

            int len = Math.Min(Px(18), Math.Min(sel.Width, sel.Height) / 3);
            if (len >= Px(5))
            {
                g.DrawLine(_cornerPen, sel.Left, sel.Top + len, sel.Left, sel.Top);
                g.DrawLine(_cornerPen, sel.Left, sel.Top, sel.Left + len, sel.Top);
                g.DrawLine(_cornerPen, sel.Right - len, sel.Top, sel.Right, sel.Top);
                g.DrawLine(_cornerPen, sel.Right, sel.Top, sel.Right, sel.Top + len);
                g.DrawLine(_cornerPen, sel.Right, sel.Bottom - len, sel.Right, sel.Bottom);
                g.DrawLine(_cornerPen, sel.Right, sel.Bottom, sel.Right - len, sel.Bottom);
                g.DrawLine(_cornerPen, sel.Left + len, sel.Bottom, sel.Left, sel.Bottom);
                g.DrawLine(_cornerPen, sel.Left, sel.Bottom, sel.Left, sel.Bottom - len);
            }

            string badge = sel.Width + " × " + sel.Height;
            Size ts = TextRenderer.MeasureText(badge, _fontBadge, new Size(Px(600), Px(80)), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int bw = ts.Width + Px(20);
            int bh = Px(26);
            int bx = sel.Left;
            int by = sel.Top - bh - Px(8);
            if (by < Px(8)) { by = sel.Top + Px(8); bx = sel.Left + Px(8); }
            if (bx + bw > ClientSize.Width - Px(8)) bx = ClientSize.Width - bw - Px(8);
            if (bx < Px(8)) bx = Px(8);
            Rectangle badgeRect = new Rectangle(bx, by, bw, bh);
            using (GraphicsPath bp = DrawUtil.RoundRect(badgeRect, Px(8)))
            {
                g.FillPath(_badgeFillBrush, bp);
                g.DrawPath(_badgeBorderPen, bp);
            }
            TextRenderer.DrawText(g, badge, _fontBadge, badgeRect, _accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            g.SmoothingMode = oldMode;
        }

        private void DrawHints(Graphics g)
        {
            SmoothingMode oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle panel = _hintsRect;
            using (GraphicsPath path = DrawUtil.RoundRect(panel, Px(14)))
            {
                g.FillPath(_panelBrush, path);
                g.DrawPath(_panelBorderPen, path);
            }

            // title row: accent bar + title
            using (GraphicsPath bar = DrawUtil.RoundRect(new Rectangle(panel.Left + Px(18), panel.Top + Px(15), Px(3), Px(14)), Px(2)))
            {
                g.FillPath(_accentBrush, bar);
            }
            TextRenderer.DrawText(g, "ADSH", _fontTitle, new Point(panel.Left + Px(29), panel.Top + Px(12)), Palette.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            int tileY = panel.Top + Px(40);
            int tileW = Px(96);
            int gap = Px(10);
            int x = panel.Left + Px(18);
            DrawHintTile(g, x, tileY, tileW, 0, "框选");
            DrawHintTile(g, x + tileW + gap, tileY, tileW, 1, "发送");
            DrawHintTile(g, x + (tileW + gap) * 2, tileY, tileW, 2, "取消");

            g.SmoothingMode = oldMode;
        }

        private void DrawHintTile(Graphics g, int x, int y, int w, int icon, string label)
        {
            Rectangle iconBox = new Rectangle(x, y, Px(36), Px(36));
            using (GraphicsPath ip = DrawUtil.RoundRect(iconBox, Px(9)))
            {
                g.FillPath(_accentSoftBrush, ip);
            }
            DrawHintIcon(g, iconBox, icon);

            Rectangle lr = new Rectangle(x + Px(46), y, w - Px(46), Px(36));
            TextRenderer.DrawText(g, label, _fontTileTitle, lr, Palette.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        private void DrawHintIcon(Graphics g, Rectangle box, int kind)
        {
            int ox = box.Left;
            int oy = box.Top;
            if (kind == 0)
            {
                using (Pen dash = new Pen(_accent, Pf(1.6f)))
                {
                    dash.DashStyle = DashStyle.Dash;
                    using (GraphicsPath frame = DrawUtil.RoundRect(new Rectangle(ox + Px(4), oy + Px(6), Px(20), Px(15)), Px(3)))
                    {
                        g.DrawPath(dash, frame);
                    }
                }
                PointF[] cursor = new PointF[]
                {
                    new PointF(ox + Pf(21), oy + Pf(17)), new PointF(ox + Pf(21), oy + Pf(29)),
                    new PointF(ox + Pf(24.5f), oy + Pf(25.5f)), new PointF(ox + Pf(27.5f), oy + Pf(31)),
                    new PointF(ox + Pf(30), oy + Pf(29.5f)), new PointF(ox + Pf(27), oy + Pf(24.5f)),
                    new PointF(ox + Pf(31), oy + Pf(24))
                };
                g.FillPolygon(_accentBrush, cursor);
            }
            else if (kind == 1)
            {
                using (Pen p = new Pen(_accent, Pf(2.2f)))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    p.LineJoin = LineJoin.Round;
                    g.DrawLine(p, ox + Pf(7), oy + Pf(26), ox + Pf(27), oy + Pf(8));
                    g.DrawLine(p, ox + Pf(17), oy + Pf(8), ox + Pf(27), oy + Pf(8));
                    g.DrawLine(p, ox + Pf(27), oy + Pf(8), ox + Pf(27), oy + Pf(18));
                }
            }
            else
            {
                using (Pen p = new Pen(_accent, Pf(1.8f)))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    g.DrawEllipse(p, ox + Pf(9), oy + Pf(9), Pf(18), Pf(18));
                    g.DrawLine(p, ox + Pf(14.5f), oy + Pf(14.5f), ox + Pf(21.5f), oy + Pf(21.5f));
                    g.DrawLine(p, ox + Pf(21.5f), oy + Pf(14.5f), ox + Pf(14.5f), oy + Pf(21.5f));
                }
            }
        }
    }

    internal sealed class ResultForm : Form
    {
        private sealed class ModelEntry
        {
            public readonly string Key;
            public readonly string Label;

            public ModelEntry(string key, string label)
            {
                Key = key;
                Label = label;
            }
        }

        private sealed class TextLine
        {
            public string Text;
            public float Y;
            public int Start;
            public float Height;
        }

        private readonly AdshApp _app;
        private Color _accent;
        private readonly float _s;

        // fonts
        private readonly Font _fontTitle;
        private readonly Font _fontPill;
        private readonly Font _fontBody;
        private readonly Font _fontStatus;
        private readonly Font _fontSmall;
        private readonly Font _fontTooltip;
        private readonly float _lineH;

        // brushes / pens
        private SolidBrush _bgBrush;
        private SolidBrush _headerBrush;
        private SolidBrush _pillBrush;
        private SolidBrush _pillHoverBrush;
        private SolidBrush _hoverBrush;
        private SolidBrush _dangerBgBrush;
        private SolidBrush _dangerHoverBrush;
        private SolidBrush _dropdownBrush;
        private SolidBrush _trackBrush;
        private Pen _borderPen;
        private Pen _sepPen;
        private SolidBrush _accentBrush;
        private SolidBrush _accentSoftBrush;
        private SolidBrush _accentTrackBrush;
        private SolidBrush _accentBarBrush;
        private SolidBrush _selBrush;
        private Pen _accentPen;
        private Pen _accentThinPen;

        // model / state
        private readonly List<ModelEntry> _models = new List<ModelEntry>();
        private int _selectedIndex = -1;
        private string _statusText = "就绪";
        private int _statusIcon = 0;
        private long _tokenLimit = 10000000;
        private long _lastTokens = 0;
        private string _requestId = "";
        private bool _generating;
        private bool _stopping;

        // answer text
        private readonly StringBuilder _text = new StringBuilder();
        private readonly object _bufLock = new object();
        private readonly StringBuilder _buf = new StringBuilder();
        private System.Windows.Forms.Timer _flushTimer;
        private readonly List<TextLine> _lines = new List<TextLine>();
        private readonly Dictionary<string, float> _measureCache = new Dictionary<string, float>();
        private bool _layoutDirty = true;
        private int _layoutTextLen = 0;
        private float _layoutWidth = 0f;
        private float _contentHeight;
        private float _scrollY;
        private bool _followTail = true;
        private int _selStart = -1;
        private int _selEnd = -1;
        private int _selectAnchor = -1;
        private bool _selecting;
        private bool _draggingScroll;
        private float _scrollDragOffset;

        // hit areas (computed in ComputeLayout)
        private Rectangle _headerRect;
        private Rectangle _logoRect;
        private Rectangle _titleRect;
        private Rectangle _btnStop;
        private Rectangle _btnCopy;
        private Rectangle _btnClose;
        private Rectangle _pillRect;
        private Rectangle _bodyRect;
        private Rectangle _textRect;
        private Rectangle _footerRect;
        private Rectangle _dropdownRect;
        private Rectangle _scrollTrack;
        private Rectangle _scrollThumb;
        private int _rowH;
        private int _dropPad;

        // hover / dropdown
        private int _hoverBtn = -1;
        private bool _hoverPill;
        private bool _dropdownOpen;
        private int _dropdownHover = -1;
        private int _dropdownScroll = 0;

        public ResultForm(AdshApp app, Color accent)
        {
            _app = app;
            _accent = accent;
            _s = Ui.Scale;
            Text = "ADSH";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            MinimumSize = new Size(Px(640), Px(380));
            Size = new Size(Px(720), Px(540));
            BackColor = Palette.Bg;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
            DoubleBuffered = true;

            _fontTitle = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold);
            _fontPill = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _fontBody = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular);
            _fontStatus = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _fontSmall = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            _fontTooltip = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);

            Size sz = TextRenderer.MeasureText("国Ag", _fontBody, new Size(Px(1000), Px(1000)), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _lineH = sz.Height + Pf(8f);
            _rowH = Px(36);
            _dropPad = Px(5);

            _bgBrush = new SolidBrush(Palette.Bg);
            _headerBrush = new SolidBrush(Palette.Header);
            _pillBrush = new SolidBrush(Palette.Elevated);
            _pillHoverBrush = new SolidBrush(Palette.Hover);
            _hoverBrush = new SolidBrush(Palette.Hover);
            _dangerBgBrush = new SolidBrush(Palette.DangerBg);
            _dangerHoverBrush = new SolidBrush(Palette.DangerHover);
            _dropdownBrush = new SolidBrush(Color.FromArgb(27, 32, 40));
            _trackBrush = new SolidBrush(Color.FromArgb(38, 44, 54));
            _borderPen = new Pen(Palette.Border, Pf(1f));
            _sepPen = new Pen(Color.FromArgb(36, 41, 49), Pf(1f));

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - Px(24), wa.Bottom - Height - Px(24));

            _flushTimer = new System.Windows.Forms.Timer();
            _flushTimer.Interval = 80;
            _flushTimer.Tick += delegate { FlushBuffer(); };

            ApplyAccent(accent);
            ComputeLayout();
            ApplyRegion();
        }

        private int Px(float v)
        {
            return (int)Math.Round(v * _s);
        }

        private float Pf(float v)
        {
            return v * _s;
        }

        // ------------------------------------------------------------ resources

        public void ApplyAccent(Color accent)
        {
            _accent = accent;
            try { if (_accentBrush != null) _accentBrush.Dispose(); } catch { }
            try { if (_accentSoftBrush != null) _accentSoftBrush.Dispose(); } catch { }
            try { if (_accentTrackBrush != null) _accentTrackBrush.Dispose(); } catch { }
            try { if (_accentBarBrush != null) _accentBarBrush.Dispose(); } catch { }
            try { if (_selBrush != null) _selBrush.Dispose(); } catch { }
            try { if (_accentPen != null) _accentPen.Dispose(); } catch { }
            try { if (_accentThinPen != null) _accentThinPen.Dispose(); } catch { }
            _accentBrush = new SolidBrush(_accent);
            _accentSoftBrush = new SolidBrush(DrawUtil.Alpha(_accent, 38));
            _accentTrackBrush = new SolidBrush(DrawUtil.Alpha(_accent, 55));
            _accentBarBrush = new SolidBrush(DrawUtil.Alpha(_accent, 210));
            _selBrush = new SolidBrush(DrawUtil.Alpha(_accent, 70));
            _accentPen = new Pen(_accent, Pf(2f));
            _accentThinPen = new Pen(DrawUtil.Alpha(_accent, 150), Pf(1f));
            if (IsHandleCreated) Invalidate();
        }

        private void ApplyRegion()
        {
            try
            {
                using (GraphicsPath path = DrawUtil.RoundRect(new Rectangle(0, 0, Width, Height), Px(14)))
                {
                    Region old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            catch { }
        }

        private void ComputeLayout()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            int headerH = Px(58);
            int footerH = Px(44);
            _headerRect = new Rectangle(0, 0, w, headerH);
            _logoRect = new Rectangle(Px(20), Px(14), Px(30), Px(30));
            _titleRect = new Rectangle(Px(60), Px(14), Px(200), Px(30));
            int btn = Px(34);
            int gap = Px(8);
            int right = w - Px(18);
            int top = Px(12);
            _btnClose = new Rectangle(right - btn, top, btn, btn);
            _btnCopy = new Rectangle(_btnClose.Left - gap - btn, top, btn, btn);
            _btnStop = _generating ? new Rectangle(_btnCopy.Left - gap - btn, top, btn, btn) : Rectangle.Empty;
            int pillRight = (_generating ? _btnStop.Left : _btnCopy.Left) - Px(12);
            int pillW = Px(206);
            int pillLeft = pillRight - pillW;
            if (pillLeft < Px(268)) pillLeft = Px(268);
            pillW = pillRight - pillLeft;
            if (pillW < Px(120)) pillW = Px(120);
            _pillRect = new Rectangle(pillLeft, top, pillW, btn);
            _bodyRect = new Rectangle(0, headerH, w, Math.Max(Px(40), h - headerH - footerH));
            _footerRect = new Rectangle(0, h - footerH, w, footerH);
            _textRect = new Rectangle(Px(24), _bodyRect.Top + Px(12), Math.Max(Px(40), w - Px(24) - Px(28)), Math.Max(Px(20), _bodyRect.Height - Px(24)));
            _scrollTrack = new Rectangle(w - Px(13), _bodyRect.Top + Px(16), Px(4), Math.Max(Px(10), _bodyRect.Height - Px(32)));

            int rows = Math.Min(_models.Count, 8);
            int ddW = Math.Max(Px(260), _pillRect.Width + Px(40));
            int ddH = rows * _rowH + _dropPad * 2;
            int ddX = _pillRect.Right - ddW;
            if (ddX < Px(12)) ddX = Px(12);
            _dropdownRect = new Rectangle(ddX, _pillRect.Bottom + Px(6), ddW, Math.Max(Px(46), ddH));
        }

        // ------------------------------------------------------------ host events

        public void Configure(Dictionary<string, object> msg)
        {
            long tl = Wire.GetLong(msg, "tokenLimit", 0);
            if (tl > 0) _tokenLimit = tl;
            string error = Wire.GetString(msg, "error");
            string selectedKey = Wire.GetString(msg, "selectedKey");
            _models.Clear();
            _selectedIndex = -1;
            object[] models = Wire.GetArray(msg, "models");
            for (int i = 0; i < models.Length; i++)
            {
                Dictionary<string, object> m = Wire.AsObject(models[i]);
                if (m == null) continue;
                string key = Wire.GetString(m, "key");
                string label = Wire.GetString(m, "label");
                _models.Add(new ModelEntry(key, label));
                if (key == selectedKey) _selectedIndex = _models.Count - 1;
            }
            if (!string.IsNullOrEmpty(error)) SetStatusInternal("模型加载失败");
            ComputeLayout();
            if (IsHandleCreated) Invalidate();
        }

        public void StartStream(string requestId, string modelLabel)
        {
            FlushBuffer();
            _requestId = requestId;
            lock (_bufLock) { _buf.Length = 0; }
            _text.Length = 0;
            _lines.Clear();
            _layoutTextLen = 0;
            _layoutWidth = 0f;
            _layoutDirty = true;
            _contentHeight = 0f;
            _scrollY = 0f;
            _followTail = true;
            _selStart = -1;
            _selEnd = -1;
            _selecting = false;
            _dropdownOpen = false;
            _dropdownHover = -1;
            _generating = true;
            _stopping = false;
            SetStatusInternal("生成中…");
            _lastTokens = 0;
            ComputeLayout();
            if (!_flushTimer.Enabled) _flushTimer.Start();
            if (!Visible) Show();
            TopMost = true;
            BringToFront();
            if (IsHandleCreated) Invalidate();
        }

        public void AppendDelta(string requestId, string text)
        {
            if (requestId != _requestId || string.IsNullOrEmpty(text)) return;
            lock (_bufLock) { _buf.Append(text); }
        }

        public void SetStatus(string requestId, string status, long tokens, long limit)
        {
            if (requestId != _requestId) return;
            if (limit > 0) _tokenLimit = limit;
            if (tokens >= 0) _lastTokens = tokens;
            if (!string.IsNullOrEmpty(status)) SetStatusInternal(status);
            if (IsHandleCreated) Invalidate(_footerRect);
        }

        public void SetUsage(string requestId, long tokens, long limit)
        {
            if (requestId != _requestId) return;
            if (limit > 0) _tokenLimit = limit;
            if (tokens != _lastTokens)
            {
                _lastTokens = tokens;
                if (IsHandleCreated) Invalidate(_footerRect);
            }
        }

        public void EndStream(string requestId, string reason, string message, long tokens, long limit)
        {
            // A stale end event (from an aborted run) must never wipe the current answer.
            if (requestId != _requestId) return;
            FlushBuffer();
            _flushTimer.Stop();
            _generating = false;
            _stopping = false;
            _lastTokens = tokens;
            if (limit > 0) _tokenLimit = limit;
            if (reason == "done")
            {
                SetStatusInternal(string.IsNullOrEmpty(message) ? "完成" : message);
            }
            else if (reason == "aborted")
            {
                SetStatusInternal("已终止");
            }
            else if (reason == "limit")
            {
                SetStatusInternal("已到达上限");
            }
            else
            {
                string err = string.IsNullOrEmpty(message) ? "未知错误" : message;
                SetStatusInternal("出错");
                if (_text.Length == 0)
                {
                    _text.Append("⚠ " + err);
                    _layoutDirty = true;
                    _followTail = true;
                }
            }
            ComputeLayout();
            if (_followTail) ScrollToTail();
            if (IsHandleCreated) Invalidate();
        }

        private void SetStatusInternal(string text)
        {
            _statusText = string.IsNullOrEmpty(text) ? "" : text;
            _statusIcon = IconForStatus(_statusText);
        }

        private static int IconForStatus(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            if (s.StartsWith("出错") || s.StartsWith("复制失败") || s.StartsWith("模型加载失败")) return 5;
            if (s == "完成" || s.StartsWith("已完成") || s.StartsWith("已复制")) return 3;
            if (s.StartsWith("已终止") || s.StartsWith("正在终止") || s.StartsWith("已到达上限")) return 4;
            if (s.StartsWith("搜索") || s.StartsWith("联网搜索") || s.StartsWith("已搜索") || s.StartsWith("读取")) return 2;
            if (s.StartsWith("生成中") || s.StartsWith("整理") || s.StartsWith("正在思考")) return 1;
            return 0;
        }

        private void FlushBuffer()
        {
            string s = null;
            lock (_bufLock)
            {
                if (_buf.Length > 0)
                {
                    s = _buf.ToString();
                    _buf.Length = 0;
                }
            }
            if (string.IsNullOrEmpty(s)) return;
            s = s.Replace("\r", "").Replace("\t", " ");
            _text.Append(s);
            _layoutDirty = true;
            EnsureLayout();
            if (_followTail) ScrollToTail();
            if (IsHandleCreated) Invalidate(_bodyRect);
        }

        // ------------------------------------------------------------ mouse / keyboard

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_logoRect.Width == 0) return;
            ComputeLayout();
            ApplyRegion();
            _layoutDirty = true;
            ClampScroll();
            if (IsHandleCreated) Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x84 && m.Result == (IntPtr)1)
            {
                int lp = m.LParam.ToInt32();
                int sx = unchecked((short)(lp & 0xFFFF));
                int sy = unchecked((short)((lp >> 16) & 0xFFFF));
                Point p = PointToClient(new Point(sx, sy));
                int w = ClientSize.Width;
                int h = ClientSize.Height;
                int edge = Px(7);
                int corner = Px(18);
                bool right = p.X >= w - edge;
                bool left = p.X < edge;
                bool bottom = p.Y >= h - edge;
                bool top = p.Y < edge;
                if (right && bottom) m.Result = (IntPtr)17;
                else if (left && bottom) m.Result = (IntPtr)16;
                else if (right && top) m.Result = (IntPtr)14;
                else if (left && top) m.Result = (IntPtr)13;
                else if (right) m.Result = (IntPtr)11;
                else if (left) m.Result = (IntPtr)10;
                else if (bottom) m.Result = (IntPtr)15;
                else if (top) m.Result = (IntPtr)12;
            }
        }

        private int DropdownItemAt(Point p)
        {
            if (!_dropdownRect.Contains(p)) return -1;
            int top = _dropdownRect.Top + _dropPad;
            if (p.Y < top) return -1;
            int row = (p.Y - top) / _rowH;
            if (row < 0 || row >= 8) return -1;
            int idx = _dropdownScroll + row;
            if (idx < 0 || idx >= _models.Count) return -1;
            return idx;
        }

        private Rectangle ButtonRect(int btn)
        {
            if (btn == 0) return _btnStop;
            if (btn == 1) return _btnCopy;
            return _btnClose;
        }

        private void UpdateHover(Point p)
        {
            int oldBtn = _hoverBtn;
            int oldItem = _dropdownHover;
            bool oldPill = _hoverPill;
            _hoverBtn = -1;
            _hoverPill = false;
            _dropdownHover = -1;
            if (!_dropdownOpen)
            {
                if (_generating && _btnStop.Contains(p)) _hoverBtn = 0;
                else if (_btnCopy.Contains(p)) _hoverBtn = 1;
                else if (_btnClose.Contains(p)) _hoverBtn = 2;
                else if (_models.Count > 0 && _pillRect.Contains(p)) _hoverPill = true;
            }
            else
            {
                _dropdownHover = DropdownItemAt(p);
            }
            if (oldBtn != _hoverBtn || oldItem != _dropdownHover || oldPill != _hoverPill)
            {
                if (IsHandleCreated) Invalidate();
            }
            if (_hoverBtn >= 0 || _hoverPill || _dropdownHover >= 0) Cursor = Cursors.Hand;
            else if (_dropdownOpen && _dropdownRect.Contains(p)) Cursor = Cursors.Default;
            else if (TextHasFocus(p)) Cursor = Cursors.IBeam;
            else Cursor = Cursors.Default;
        }

        private bool TextHasFocus(Point p)
        {
            if (_text.Length == 0) return false;
            if (_scrollThumb.Contains(p) || _scrollTrack.Contains(p)) return false;
            return _textRect.Contains(p);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_draggingScroll)
            {
                UpdateScrollDrag(e.Y);
                return;
            }
            if (_selecting)
            {
                int idx = IndexAtPoint(e.Location);
                if (idx != _selEnd)
                {
                    _selEnd = idx;
                    if (IsHandleCreated) Invalidate(_bodyRect);
                }
                return;
            }
            UpdateHover(e.Location);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverBtn != -1 || _hoverPill || _dropdownHover != -1)
            {
                _hoverBtn = -1;
                _hoverPill = false;
                _dropdownHover = -1;
                if (IsHandleCreated) Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Point p = e.Location;
            if (_dropdownOpen)
            {
                if (_pillRect.Contains(p))
                {
                    _dropdownOpen = false;
                    _dropdownHover = -1;
                    ComputeLayout();
                    if (IsHandleCreated) Invalidate();
                    return;
                }
                if (_dropdownRect.Contains(p))
                {
                    int idx = DropdownItemAt(p);
                    if (idx >= 0) SelectModel(idx);
                    _dropdownOpen = false;
                    _dropdownHover = -1;
                    ComputeLayout();
                    if (IsHandleCreated) Invalidate();
                    return;
                }
                _dropdownOpen = false;
                _dropdownHover = -1;
                if (IsHandleCreated) Invalidate();
            }
            if (_generating && _btnStop.Contains(p))
            {
                if (!_stopping)
                {
                    _stopping = true;
                    SetStatusInternal("正在终止…");
                    _app.SendEvent("abort", "requestId", _requestId);
                    if (IsHandleCreated) Invalidate();
                }
                return;
            }
            if (_btnCopy.Contains(p))
            {
                CopyToClipboard();
                return;
            }
            if (_btnClose.Contains(p))
            {
                Hide();
                return;
            }
            if (_models.Count > 0 && _pillRect.Contains(p))
            {
                _dropdownOpen = true;
                _dropdownHover = -1;
                int maxScroll = Math.Max(0, _models.Count - 8);
                _dropdownScroll = Math.Max(0, Math.Min(maxScroll, _selectedIndex - 3));
                ComputeLayout();
                if (IsHandleCreated) Invalidate();
                return;
            }
            if (IsScrollVisible() && (_scrollThumb.Contains(p) || _scrollTrack.Contains(p)))
            {
                _draggingScroll = true;
                if (_scrollThumb.Contains(p)) _scrollDragOffset = p.Y - _scrollThumb.Top;
                else _scrollDragOffset = _scrollThumb.Height * 0.5f;
                UpdateScrollDrag(p.Y);
                Capture = true;
                return;
            }
            if (_textRect.Contains(p))
            {
                _selecting = true;
                _selStart = -1;
                _selEnd = -1;
                _selectAnchor = IndexAtPoint(p);
                _selStart = _selectAnchor;
                _selEnd = _selectAnchor;
                _dropdownOpen = false;
                Capture = true;
                if (IsHandleCreated) Invalidate(_bodyRect);
                return;
            }
            if (p.Y < _headerRect.Height)
            {
                Native.ReleaseCapture();
                Native.SendMessage(Handle, 0xA1, 0x2, 0);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_selecting)
            {
                _selecting = false;
                Capture = false;
                if (_selStart == _selEnd)
                {
                    _selStart = -1;
                    _selEnd = -1;
                }
                if (IsHandleCreated) Invalidate(_bodyRect);
            }
            if (_draggingScroll)
            {
                _draggingScroll = false;
                Capture = false;
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_dropdownOpen)
            {
                int maxScroll = Math.Max(0, _models.Count - 8);
                int old = _dropdownScroll;
                if (e.Delta > 0) _dropdownScroll = Math.Max(0, _dropdownScroll - 1);
                else _dropdownScroll = Math.Min(maxScroll, _dropdownScroll + 1);
                if (old != _dropdownScroll)
                {
                    _dropdownHover = -1;
                    if (IsHandleCreated) Invalidate(_dropdownRect);
                }
                return;
            }
            EnsureLayout();
            float max = MaxScroll();
            if (max <= 0.5f) return;
            float step = _lineH * 2.4f;
            float next = _scrollY - (e.Delta / 120f) * step;
            _scrollY = Math.Max(0f, Math.Min(max, next));
            _followTail = _scrollY >= max - 1f;
            if (IsHandleCreated) Invalidate(_bodyRect);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                if (_dropdownOpen)
                {
                    _dropdownOpen = false;
                    _dropdownHover = -1;
                    if (IsHandleCreated) Invalidate();
                }
                return;
            }
            if (e.Control && e.KeyCode == Keys.C)
            {
                CopyToClipboard();
                e.Handled = true;
                return;
            }
            if (_dropdownOpen)
            {
                if (e.KeyCode == Keys.Down)
                {
                    int next = _dropdownHover < 0 ? _dropdownScroll : _dropdownHover + 1;
                    if (next >= _models.Count) next = _models.Count - 1;
                    _dropdownHover = next;
                    if (_dropdownHover >= _dropdownScroll + 8) _dropdownScroll = _dropdownHover - 7;
                    if (_dropdownHover < _dropdownScroll) _dropdownScroll = _dropdownHover;
                    if (IsHandleCreated) Invalidate(_dropdownRect);
                    e.Handled = true;
                }
                else if (e.KeyCode == Keys.Up)
                {
                    int next = _dropdownHover <= 0 ? 0 : _dropdownHover - 1;
                    _dropdownHover = next;
                    if (_dropdownHover < _dropdownScroll) _dropdownScroll = _dropdownHover;
                    if (IsHandleCreated) Invalidate(_dropdownRect);
                    e.Handled = true;
                }
                else if (e.KeyCode == Keys.Enter)
                {
                    int idx = _dropdownHover >= 0 ? _dropdownHover : _selectedIndex;
                    if (idx >= 0) SelectModel(idx);
                    _dropdownOpen = false;
                    _dropdownHover = -1;
                    ComputeLayout();
                    if (IsHandleCreated) Invalidate();
                    e.Handled = true;
                }
            }
        }

        private void SelectModel(int idx)
        {
            if (idx < 0 || idx >= _models.Count) return;
            if (idx == _selectedIndex) return;
            _selectedIndex = idx;
            _app.SendEvent("model", "key", _models[idx].Key);
            if (IsHandleCreated) Invalidate();
        }

        private void CopyToClipboard()
        {
            try
            {
                string s = SelectedText();
                if (string.IsNullOrEmpty(s)) s = _text.ToString();
                if (s.Length > 0)
                {
                    Clipboard.SetText(s);
                    SetStatusInternal("已复制");
                }
            }
            catch
            {
                try { SetStatusInternal("复制失败"); }
                catch { }
            }
            if (IsHandleCreated) Invalidate(_footerRect);
        }

        private string SelectedText()
        {
            if (_selStart < 0 || _selEnd < 0) return "";
            int a = Math.Min(_selStart, _selEnd);
            int b = Math.Max(_selStart, _selEnd);
            if (b <= a || a >= _text.Length) return "";
            if (b > _text.Length) b = _text.Length;
            return _text.ToString(a, b - a);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { _flushTimer.Stop(); _flushTimer.Dispose(); } catch { }
            try { _fontTitle.Dispose(); } catch { }
            try { _fontPill.Dispose(); } catch { }
            try { _fontBody.Dispose(); } catch { }
            try { _fontStatus.Dispose(); } catch { }
            try { _fontSmall.Dispose(); } catch { }
            try { _fontTooltip.Dispose(); } catch { }
            try { _bgBrush.Dispose(); } catch { }
            try { _headerBrush.Dispose(); } catch { }
            try { _pillBrush.Dispose(); } catch { }
            try { _pillHoverBrush.Dispose(); } catch { }
            try { _hoverBrush.Dispose(); } catch { }
            try { _dangerBgBrush.Dispose(); } catch { }
            try { _dangerHoverBrush.Dispose(); } catch { }
            try { _dropdownBrush.Dispose(); } catch { }
            try { _trackBrush.Dispose(); } catch { }
            try { _borderPen.Dispose(); } catch { }
            try { _sepPen.Dispose(); } catch { }
            try { if (_accentBrush != null) _accentBrush.Dispose(); } catch { }
            try { if (_accentSoftBrush != null) _accentSoftBrush.Dispose(); } catch { }
            try { if (_accentTrackBrush != null) _accentTrackBrush.Dispose(); } catch { }
            try { if (_accentBarBrush != null) _accentBarBrush.Dispose(); } catch { }
            try { if (_selBrush != null) _selBrush.Dispose(); } catch { }
            try { if (_accentPen != null) _accentPen.Dispose(); } catch { }
            try { if (_accentThinPen != null) _accentThinPen.Dispose(); } catch { }
            base.OnFormClosed(e);
        }

        // ------------------------------------------------------------ text layout

        private float MeasureToken(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            float w;
            if (_measureCache.TryGetValue(s, out w)) return w;
            Size sz = TextRenderer.MeasureText(s, _fontBody, new Size(Px(10000), Px(1000)), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            w = sz.Width;
            if (_measureCache.Count < 20000) _measureCache[s] = w;
            return w;
        }

        private static bool IsWordChar(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '\'';
        }

        private void EnsureLayout()
        {
            if (!_layoutDirty) return;
            float width = Math.Max(Px(60), _textRect.Width - Pf(8f));
            int n = _text.Length;
            if (n == 0)
            {
                _lines.Clear();
                _contentHeight = 0f;
                _layoutTextLen = 0;
                _layoutWidth = width;
                _layoutDirty = false;
                return;
            }
            float lineH = _lineH;
            string full = _text.ToString();
            bool rebuild = _layoutTextLen <= 0 || n < _layoutTextLen || Math.Abs(_layoutWidth - width) > 0.01f;
            int start = 0;
            if (rebuild)
            {
                _lines.Clear();
                _contentHeight = 0f;
            }
            else
            {
                if (n == _layoutTextLen)
                {
                    _layoutDirty = false;
                    ClampScroll();
                    return;
                }
                start = full.LastIndexOf('\n', _layoutTextLen - 1) + 1;
                int keep = _lines.Count;
                while (keep > 0 && _lines[keep - 1].Start >= start) keep--;
                if (keep < _lines.Count) _lines.RemoveRange(keep, _lines.Count - keep);
                if (keep > 0)
                {
                    TextLine lastKept = _lines[keep - 1];
                    _contentHeight = lastKept.Y + lastKept.Height;
                }
                else
                {
                    _contentHeight = 0f;
                }
            }
            int i = start;
            bool first = start == 0;
            while (i <= n)
            {
                int nl = full.IndexOf('\n', i);
                int paraEnd = nl < 0 ? n : nl;
                if (!first) _contentHeight += Pf(8f);
                first = false;
                if (paraEnd == i)
                {
                    TextLine blank = new TextLine();
                    blank.Text = "";
                    blank.Y = _contentHeight;
                    blank.Start = i;
                    blank.Height = lineH * 0.8f;
                    _lines.Add(blank);
                    _contentHeight += blank.Height;
                }
                else
                {
                    WrapParagraph(full, i, paraEnd, width, lineH);
                }
                if (nl < 0) break;
                i = nl + 1;
            }
            _layoutTextLen = n;
            _layoutWidth = width;
            _layoutDirty = false;
            ClampScroll();
        }

        private void AddLine(string full, int start, int end)
        {
            if (end <= start) return;
            TextLine line = new TextLine();
            line.Text = full.Substring(start, end - start);
            line.Y = _contentHeight;
            line.Start = start;
            line.Height = _lineH;
            _lines.Add(line);
            _contentHeight += _lineH;
        }

        private void WrapParagraph(string full, int start, int end, float width, float lineH)
        {
            int lineStart = start;
            int lineEnd = start;
            float lineW = 0f;
            int i = start;
            while (i < end)
            {
                char c = full[i];
                if (c == ' ')
                {
                    float sw = MeasureToken(" ");
                    if (lineEnd == lineStart)
                    {
                        i++;
                        lineStart = i;
                        lineEnd = i;
                        continue;
                    }
                    if (lineW + sw > width + 0.5f)
                    {
                        AddLine(full, lineStart, lineEnd);
                        i++;
                        lineStart = i;
                        lineEnd = i;
                        lineW = 0f;
                        continue;
                    }
                    lineW += sw;
                    lineEnd = i + 1;
                    i++;
                    continue;
                }
                int tokStart = i;
                int tokEnd;
                if (IsWordChar(c))
                {
                    i++;
                    while (i < end && IsWordChar(full[i])) i++;
                    tokEnd = i;
                }
                else
                {
                    i++;
                    tokEnd = i;
                }
                string tok = full.Substring(tokStart, tokEnd - tokStart);
                float tw = MeasureToken(tok);
                if (lineEnd > lineStart && lineW + tw > width + 0.5f)
                {
                    AddLine(full, lineStart, lineEnd);
                    lineStart = tokStart;
                    lineEnd = tokStart;
                    lineW = 0f;
                }
                if (tw > width + 0.5f && lineEnd == lineStart)
                {
                    for (int k = tokStart; k < tokEnd; k++)
                    {
                        string ch = full.Substring(k, 1);
                        float cw = MeasureToken(ch);
                        if (lineEnd > lineStart && lineW + cw > width + 0.5f)
                        {
                            AddLine(full, lineStart, lineEnd);
                            lineStart = k;
                            lineEnd = k;
                            lineW = 0f;
                        }
                        lineW += cw;
                        lineEnd = k + 1;
                    }
                }
                else
                {
                    lineW += tw;
                    lineEnd = tokEnd;
                }
            }
            if (lineEnd > lineStart) AddLine(full, lineStart, lineEnd);
        }

        private float MaxScroll()
        {
            float vp = Math.Max(10f, _textRect.Height);
            float max = _contentHeight - vp;
            return max < 0f ? 0f : max;
        }

        private void ClampScroll()
        {
            float max = MaxScroll();
            if (_scrollY > max) _scrollY = max;
            if (_scrollY < 0f) _scrollY = 0f;
        }

        private void ScrollToTail()
        {
            EnsureLayout();
            _scrollY = MaxScroll();
            _followTail = true;
        }

        private bool IsScrollVisible()
        {
            return _text.Length > 0 && _contentHeight > _textRect.Height + 0.5f;
        }

        private int IndexAtPoint(Point p)
        {
            EnsureLayout();
            if (_lines.Count == 0) return 0;
            float y = p.Y - _textRect.Top + _scrollY;
            int li = -1;
            for (int k = 0; k < _lines.Count; k++)
            {
                TextLine L = _lines[k];
                if (y >= L.Y && y < L.Y + L.Height)
                {
                    li = k;
                    break;
                }
            }
            if (li < 0) li = y < _lines[0].Y ? 0 : _lines.Count - 1;
            TextLine line = _lines[li];
            float x = p.X - _textRect.Left;
            int off = 0;
            float acc = 0f;
            int len = line.Text.Length;
            for (int k = 0; k < len; k++)
            {
                float cw = MeasureToken(line.Text.Substring(k, 1));
                if (x < acc + cw * 0.5f) break;
                acc += cw;
                off++;
            }
            int idx = line.Start + off;
            if (idx < 0) idx = 0;
            if (idx > _text.Length) idx = _text.Length;
            return idx;
        }

        private float PrefixWidth(string s, int n)
        {
            if (n <= 0) return 0f;
            if (n > s.Length) n = s.Length;
            return MeasureToken(s.Substring(0, n));
        }

        private void UpdateScrollDrag(int mouseY)
        {
            EnsureLayout();
            if (!IsScrollVisible()) return;
            float max = MaxScroll();
            int trackTop = _scrollTrack.Top;
            float trackH = _scrollTrack.Height;
            float thumbH = _scrollThumb.Height;
            float span = trackH - thumbH;
            if (span <= 1f) return;
            float targetThumbTop = mouseY - _scrollDragOffset - trackTop;
            if (targetThumbTop < 0f) targetThumbTop = 0f;
            if (targetThumbTop > span) targetThumbTop = span;
            _scrollY = (targetThumbTop / span) * max;
            _followTail = _scrollY >= max - 1f;
            if (IsHandleCreated) Invalidate(_bodyRect);
        }

        // ------------------------------------------------------------ painting

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int headerH = Px(58);
            int footerH = Px(44);

            g.FillRectangle(_bgBrush, 0, 0, w, h);
            g.FillRectangle(_headerBrush, 0, 0, w, headerH);
            g.FillRectangle(_headerBrush, 0, h - footerH, w, footerH);
            g.DrawLine(_sepPen, 0, headerH, w, headerH);
            g.DrawLine(_sepPen, 0, h - footerH, w, h - footerH);

            using (GraphicsPath lp = DrawUtil.RoundRect(_logoRect, Px(9)))
            {
                g.FillPath(_accentBrush, lp);
            }
            DrawLogoStar(g, _logoRect);

            TextRenderer.DrawText(g, "ADSH", _fontTitle, _titleRect, Palette.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            DrawPill(g);
            DrawButtons(g);
            DrawAnswer(g);
            DrawFooter(g);
            if (_dropdownOpen) DrawDropdown(g);
            if (_hoverBtn >= 0 && !_dropdownOpen) DrawTooltip(g);
            DrawBorder(g);
        }

        private void DrawLogoStar(Graphics g, Rectangle box)
        {
            float cx = box.Left + box.Width * 0.5f;
            float cy = box.Top + box.Height * 0.5f;
            float outer = box.Width * 0.27f;
            float inner = outer * 0.34f;
            PointF[] pts = new PointF[8];
            for (int i = 0; i < 8; i++)
            {
                double ang = -Math.PI / 2.0 + i * Math.PI / 4.0;
                float r = (i % 2 == 0) ? outer : inner;
                pts[i] = new PointF(cx + (float)Math.Cos(ang) * r, cy + (float)Math.Sin(ang) * r);
            }
            using (SolidBrush sb = new SolidBrush(Color.FromArgb(12, 20, 24)))
            {
                g.FillPolygon(sb, pts);
            }
        }

        private void DrawPill(Graphics g)
        {
            if (_pillRect.Width <= 0) return;
            using (GraphicsPath pp = DrawUtil.RoundRect(_pillRect, Px(17)))
            {
                g.FillPath(_hoverPill ? _pillHoverBrush : _pillBrush, pp);
                g.DrawPath(_accentThinPen, pp);
            }
            string label = "选择模型";
            if (_models.Count == 0) label = "未配置模型";
            else if (_selectedIndex >= 0 && _selectedIndex < _models.Count) label = _models[_selectedIndex].Label;
            Rectangle tr = new Rectangle(_pillRect.Left + Px(12), _pillRect.Top, _pillRect.Width - Px(38), _pillRect.Height);
            TextRenderer.DrawText(g, label, _fontPill, tr, Palette.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            int cx = _pillRect.Right - Px(18);
            int cy = _pillRect.Top + _pillRect.Height / 2;
            using (Pen cp = new Pen(Palette.Muted, Pf(1.8f)))
            {
                cp.StartCap = LineCap.Round;
                cp.EndCap = LineCap.Round;
                g.DrawLine(cp, cx - Pf(4f), cy - Pf(2f), cx, cy + Pf(2f));
                g.DrawLine(cp, cx, cy + Pf(2f), cx + Pf(4f), cy - Pf(2f));
            }
        }

        private void DrawButtons(Graphics g)
        {
            if (_generating && _btnStop.Width > 0)
            {
                DrawIconButtonBackground(g, _btnStop, _hoverBtn == 0, true, false);
                Rectangle sq = new Rectangle(_btnStop.Left + Px(11), _btnStop.Top + Px(11), Px(12), Px(12));
                using (GraphicsPath sp = DrawUtil.RoundRect(sq, Px(2)))
                using (SolidBrush sb = new SolidBrush(Palette.Danger))
                {
                    g.FillPath(sb, sp);
                }
            }
            DrawIconButtonBackground(g, _btnCopy, _hoverBtn == 1, false, false);
            using (Pen cp = new Pen(Palette.Text, Pf(1.7f)))
            {
                cp.StartCap = LineCap.Round;
                cp.EndCap = LineCap.Round;
                cp.LineJoin = LineJoin.Round;
                using (GraphicsPath back = DrawUtil.RoundRect(new Rectangle(_btnCopy.Left + Px(9), _btnCopy.Top + Px(8), Px(13), Px(15)), Px(3)))
                {
                    g.DrawPath(cp, back);
                }
                using (GraphicsPath front = DrawUtil.RoundRect(new Rectangle(_btnCopy.Left + Px(13), _btnCopy.Top + Px(12), Px(13), Px(15)), Px(3)))
                using (SolidBrush fb = new SolidBrush(Palette.Header))
                {
                    g.FillPath(fb, front);
                    g.DrawPath(cp, front);
                }
            }
            DrawIconButtonBackground(g, _btnClose, _hoverBtn == 2, false, _hoverBtn == 2);
            using (Pen xp = new Pen(_hoverBtn == 2 ? Palette.Danger : Palette.Text, Pf(1.9f)))
            {
                xp.StartCap = LineCap.Round;
                xp.EndCap = LineCap.Round;
                g.DrawLine(xp, _btnClose.Left + Px(12), _btnClose.Top + Px(12), _btnClose.Right - Px(12), _btnClose.Bottom - Px(12));
                g.DrawLine(xp, _btnClose.Right - Px(12), _btnClose.Top + Px(12), _btnClose.Left + Px(12), _btnClose.Bottom - Px(12));
            }
        }

        private void DrawIconButtonBackground(Graphics g, Rectangle r, bool hover, bool danger, bool dangerHover)
        {
            using (GraphicsPath p = DrawUtil.RoundRect(r, Px(10)))
            {
                if (hover)
                {
                    if (danger || dangerHover) g.FillPath(_dangerHoverBrush, p);
                    else g.FillPath(_hoverBrush, p);
                }
                else if (danger)
                {
                    g.FillPath(_dangerBgBrush, p);
                }
                else
                {
                    g.FillPath(_headerBrush, p);
                }
            }
        }

        private void DrawAnswer(Graphics g)
        {
            EnsureLayout();
            if (_text.Length == 0) return;

            int selA = -1;
            int selB = -1;
            if (_selStart >= 0 && _selEnd >= 0)
            {
                selA = Math.Min(_selStart, _selEnd);
                selB = Math.Max(_selStart, _selEnd);
                if (selB <= selA) { selA = -1; selB = -1; }
            }

            float topY = _textRect.Top - _scrollY;
            float vpTop = _textRect.Top;
            float vpBottom = _textRect.Top + _textRect.Height;

            for (int k = 0; k < _lines.Count; k++)
            {
                TextLine line = _lines[k];
                float ly = topY + line.Y;
                if (ly + line.Height < vpTop - 2f) continue;
                if (ly > vpBottom + 2f) break;
                if (line.Text.Length == 0) continue;

                if (selA >= 0)
                {
                    int ls = line.Start;
                    int le = line.Start + line.Text.Length;
                    if (selB > ls && selA < le)
                    {
                        int i1 = Math.Max(selA, ls) - ls;
                        int i2 = Math.Min(selB, le) - ls;
                        float w1 = PrefixWidth(line.Text, i1);
                        float w2 = PrefixWidth(line.Text, i2);
                        RectangleF sr = new RectangleF(_textRect.Left + w1, ly + Pf(1f), w2 - w1, line.Height - Pf(4f));
                        g.FillRectangle(_selBrush, sr);
                    }
                }

                TextRenderer.DrawText(g, line.Text, _fontBody, new Point(_textRect.Left, (int)ly), Palette.Text,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }

            if (IsScrollVisible())
            {
                float max = MaxScroll();
                int trackTop = _scrollTrack.Top;
                float trackH = _scrollTrack.Height;
                float vp = Math.Max(10f, _textRect.Height);
                float thumbH = Math.Max(Pf(28f), trackH * (vp / Math.Max(vp, _contentHeight)));
                if (thumbH > trackH) thumbH = trackH;
                float ratio = max > 0.5f ? (_scrollY / max) : 0f;
                float thumbTop = trackTop + (trackH - thumbH) * ratio;
                _scrollThumb = new Rectangle(_scrollTrack.Left, (int)Math.Round(thumbTop), _scrollTrack.Width, (int)Math.Round(thumbH));
                using (GraphicsPath tp = DrawUtil.RoundRect(_scrollTrack, Px(2)))
                {
                    g.FillPath(_trackBrush, tp);
                }
                using (GraphicsPath thp = DrawUtil.RoundRect(_scrollThumb, Px(2)))
                {
                    g.FillPath(_accentBarBrush, thp);
                }
            }
            else
            {
                _scrollThumb = Rectangle.Empty;
            }
        }

        private void DrawFooter(Graphics g)
        {
            int top = _footerRect.Top;
            DrawStatusIcon(g, Px(20), top + Px(14), _statusIcon);

            Rectangle sr = new Rectangle(Px(42), top, Math.Max(Px(60), _footerRect.Width - Px(42) - Px(232)), Px(44));
            TextRenderer.DrawText(g, _statusText, _fontStatus, sr, Palette.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            int barW = Px(64);
            int barX = _footerRect.Right - Px(18) - Px(150) - Px(12) - barW;
            Rectangle bar = new Rectangle(barX, top + Px(20), barW, Px(4));
            using (GraphicsPath bp = DrawUtil.RoundRect(bar, Px(2)))
            {
                g.FillPath(_trackBrush, bp);
            }
            double ratio = _tokenLimit > 0 ? (double)_lastTokens / _tokenLimit : 0;
            if (ratio < 0) ratio = 0;
            if (ratio > 1) ratio = 1;
            int fillW = (int)Math.Round(barW * ratio);
            if (_lastTokens > 0 && fillW < Px(2)) fillW = Px(2);
            if (fillW > barW) fillW = barW;
            if (fillW > 0)
            {
                Rectangle fill = new Rectangle(barX, top + Px(20), fillW, Px(4));
                using (GraphicsPath fp = DrawUtil.RoundRect(fill, Px(2)))
                {
                    g.FillPath(_accentBrush, fp);
                }
            }
            string tok = FormatTokens(_lastTokens) + " / " + FormatTokens(_tokenLimit);
            Rectangle tr = new Rectangle(_footerRect.Right - Px(18) - Px(150), top, Px(150), Px(44));
            TextRenderer.DrawText(g, tok, _fontSmall, tr, Palette.Faint,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        private static string FormatTokens(long v)
        {
            if (v <= 0) return "0";
            if (v >= 1000000) return (v / 1000000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "M";
            if (v >= 1000) return (v / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "k";
            return v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private void DrawStatusIcon(Graphics g, int x, int y, int kind)
        {
            using (Pen p = new Pen(_accent, Pf(1.8f)))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                if (kind == 0)
                {
                    using (SolidBrush b = new SolidBrush(_accent)) g.FillEllipse(b, x + Pf(5f), y + Pf(5f), Pf(5f), Pf(5f));
                }
                else if (kind == 1)
                {
                    g.DrawLine(p, x + Pf(7f), y + Pf(2f), x + Pf(7f), y + Pf(13f));
                    g.DrawLine(p, x + Pf(2f), y + Pf(7f), x + Pf(13f), y + Pf(7f));
                    g.DrawLine(p, x + Pf(3.5f), y + Pf(3.5f), x + Pf(10.5f), y + Pf(10.5f));
                    g.DrawLine(p, x + Pf(10.5f), y + Pf(3.5f), x + Pf(3.5f), y + Pf(10.5f));
                }
                else if (kind == 2)
                {
                    g.DrawEllipse(p, x + Pf(2f), y + Pf(2f), Pf(9f), Pf(9f));
                    g.DrawLine(p, x + Pf(10f), y + Pf(10f), x + Pf(14f), y + Pf(14f));
                }
                else if (kind == 3)
                {
                    g.DrawLine(p, x + Pf(2.5f), y + Pf(8f), x + Pf(6f), y + Pf(12f));
                    g.DrawLine(p, x + Pf(6f), y + Pf(12f), x + Pf(13.5f), y + Pf(4f));
                }
                else if (kind == 4)
                {
                    using (GraphicsPath sp = DrawUtil.RoundRect(new Rectangle(x + Px(4), y + Px(4), Px(8), Px(8)), Px(1))) g.FillPath(_accentBrush, sp);
                }
                else
                {
                    using (Pen dp = new Pen(Palette.Danger, Pf(1.8f)))
                    {
                        dp.StartCap = LineCap.Round;
                        dp.EndCap = LineCap.Round;
                        g.DrawEllipse(dp, x + Pf(2f), y + Pf(2f), Pf(12f), Pf(12f));
                        g.DrawLine(dp, x + Pf(8f), y + Pf(4.5f), x + Pf(8f), y + Pf(9f));
                        using (SolidBrush b = new SolidBrush(Palette.Danger)) g.FillEllipse(b, x + Pf(7f), y + Pf(10.5f), Pf(2f), Pf(2f));
                    }
                }
            }
        }

        private void DrawDropdown(Graphics g)
        {
            Rectangle r = _dropdownRect;
            using (GraphicsPath p = DrawUtil.RoundRect(r, Px(10)))
            {
                g.FillPath(_dropdownBrush, p);
                g.DrawPath(_borderPen, p);
            }
            int rows = Math.Min(8, _models.Count);
            for (int row = 0; row < rows; row++)
            {
                int idx = _dropdownScroll + row;
                if (idx < 0 || idx >= _models.Count) continue;
                Rectangle ir = new Rectangle(r.Left + _dropPad, r.Top + _dropPad + row * _rowH, r.Width - _dropPad * 2, _rowH - Px(4));
                bool hover = idx == _dropdownHover;
                bool selected = idx == _selectedIndex;
                using (GraphicsPath ip = DrawUtil.RoundRect(ir, Px(6)))
                {
                    if (selected) g.FillPath(_accentSoftBrush, ip);
                    else if (hover) g.FillPath(_hoverBrush, ip);
                }
                Rectangle tr = new Rectangle(ir.Left + Px(12), ir.Top, ir.Width - Px(48), ir.Height);
                TextRenderer.DrawText(g, _models[idx].Label, _fontPill, tr, Palette.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                if (selected)
                {
                    using (Pen cp = new Pen(_accent, Pf(2f)))
                    {
                        cp.StartCap = LineCap.Round;
                        cp.EndCap = LineCap.Round;
                        g.DrawLine(cp, ir.Right - Pf(24f), ir.Top + Pf(17f), ir.Right - Pf(20f), ir.Top + Pf(21f));
                        g.DrawLine(cp, ir.Right - Pf(20f), ir.Top + Pf(21f), ir.Right - Pf(13f), ir.Top + Pf(12f));
                    }
                }
            }
            if (_models.Count > rows)
            {
                using (Pen mp = new Pen(Palette.Faint, Pf(1.5f)))
                {
                    if (_dropdownScroll > 0)
                    {
                        g.DrawLine(mp, r.Right - Pf(28f), r.Top + Pf(12f), r.Right - Pf(20f), r.Top + Pf(6f));
                        g.DrawLine(mp, r.Right - Pf(20f), r.Top + Pf(6f), r.Right - Pf(12f), r.Top + Pf(12f));
                    }
                    if (_dropdownScroll + rows < _models.Count)
                    {
                        g.DrawLine(mp, r.Right - Pf(28f), r.Bottom - Pf(12f), r.Right - Pf(20f), r.Bottom - Pf(6f));
                        g.DrawLine(mp, r.Right - Pf(20f), r.Bottom - Pf(6f), r.Right - Pf(12f), r.Bottom - Pf(12f));
                    }
                }
            }
        }

        private void DrawTooltip(Graphics g)
        {
            if (_hoverBtn < 0) return;
            string tip;
            if (_hoverBtn == 0) tip = "停止";
            else if (_hoverBtn == 1) tip = HasSelection() ? "复制选中" : "复制";
            else tip = "关闭";
            Size ts = TextRenderer.MeasureText(tip, _fontTooltip, new Size(Px(200), Px(60)), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int tw = ts.Width + Px(18);
            int th = Px(26);
            Rectangle anchor = ButtonRect(_hoverBtn);
            int tx = anchor.Left + anchor.Width / 2 - tw / 2;
            if (tx < Px(8)) tx = Px(8);
            if (tx + tw > ClientSize.Width - Px(8)) tx = ClientSize.Width - Px(8) - tw;
            Rectangle tr = new Rectangle(tx, Px(62), tw, th);
            using (GraphicsPath p = DrawUtil.RoundRect(tr, Px(7)))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(246, 12, 15, 20))) g.FillPath(b, p);
                g.DrawPath(_borderPen, p);
            }
            TextRenderer.DrawText(g, tip, _fontTooltip, tr, Palette.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        private bool HasSelection()
        {
            return _selStart >= 0 && _selEnd >= 0 && _selStart != _selEnd;
        }

        private void DrawBorder(Graphics g)
        {
            using (GraphicsPath p = DrawUtil.RoundRect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), Px(14)))
            {
                g.DrawPath(_borderPen, p);
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                // System-DPI aware: every monitor uses the same logical scale, so the
                // full-virtual-screen capture page has one consistent DPI factor.
                try { Native.SetProcessDpiAwarenessContext(new IntPtr(-2)); }
                catch { Native.SetProcessDPIAware(); }
            }
            catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            AdshApp app = new AdshApp();
            app.Start();
            Application.Run(new ApplicationContext());
            app.Dispose();
        }
    }
}
