using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

// ============================================================================
//  KnobRemap  —— 把指定键盘的旋钮从「调音量」改成「丝滑滚动」
//
//  设计要点
//  1. 设备隔离：低级键盘钩子无法区分设备，用 Raw Input 的 HID 消费类报告
//     (Col03) 做时间关联，只有「这把键盘」的旋钮才会被改写，其他音量键不受影响。
//  2. 音量保护：Windows 会从消费类报告直接走 WM_APPCOMMAND 改音量，钩子拦不住；
//     因此在旋钮动作前后记录/还原主音量，做到净音量为零变化。
//  3. 丝滑滚动：一个旋钮刻度不直接翻一页，而是产生一串滚轮事件，由 15ms 定时器
//     逐帧发出，形成平滑加速的滚动。灵敏度可调（每刻度 1~5 格）。
//  4. 托盘图标：右下角常驻，可调灵敏度、开关平滑/音量保护、开机自启。
//
//  无内核驱动。设置保存在 exe 同目录 settings.ini。
// ============================================================================

namespace KnobRemap
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest")
            {
                SelfTest.Run();
                return;
            }
            bool probe = args.Length > 0 && args[0] == "--probe";
            Application.EnableVisualStyles();
            Application.Run(new AppContext(probe));
        }
    }

    internal sealed class Settings
    {
        public float StepPerTick = 0.6f;  // 每刻度滚动的「格子数」，0.2 ~ 2.0
        public bool Smooth = true;        // 平滑滚动
        public bool VolumeGuard = true;   // 音量保护
        public bool AutoStart = false;
        public bool ScrollMode = true;    // true=翻页模式，false=音量模式（点按旋钮切换）
        public string Match = "VID_05AC&PID_024F";

        private string Path_ = "";
        public void Load(string path)
        {
            Path_ = path;
            try
            {
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();
                    switch (k)
                    {
                        case "StepPerTick":
                            float f;
                            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f))
                                StepPerTick = ClampStep(f);
                            break;
                        case "Smooth": Smooth = v == "1"; break;
                        case "VolumeGuard": VolumeGuard = v == "1"; break;
                        case "AutoStart": AutoStart = v == "1"; break;
                        case "ScrollMode": ScrollMode = v == "1"; break;
                        case "Match": if (v.Length > 0) Match = v; break;
                    }
                }
            }
            catch { }
        }

        public static float ClampStep(float v)
        {
            if (v < 0.2f) v = 0.2f;
            if (v > 2.0f) v = 2.0f;
            return (float)Math.Round(v, 1);
        }

        public void Save()
        {
            try
            {
                File.WriteAllLines(Path_, new[]
                {
                    "StepPerTick=" + StepPerTick.ToString("0.0", CultureInfo.InvariantCulture),
                    "Smooth=" + (Smooth ? "1" : "0"),
                    "VolumeGuard=" + (VolumeGuard ? "1" : "0"),
                    "AutoStart=" + (AutoStart ? "1" : "0"),
                    "ScrollMode=" + (ScrollMode ? "1" : "0"),
                    "Match=" + Match,
                }, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    //  CoreAudio：读写主音量（用于回滚）
    // ------------------------------------------------------------------
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
        int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        int GetMasterVolumeLevel(out float levelDb);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint ch, float levelDb, ref Guid ctx);
        int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        int GetChannelVolumeLevel(uint ch, out float levelDb);
        int GetChannelVolumeLevelScalar(uint ch, out float level);
        int SetMute(bool mute, ref Guid ctx);
        int GetMute(out bool mute);
    }

    internal static class Audio
    {
        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsCtx, ref Guid iid, out IntPtr obj);

        private static IAudioEndpointVolume _vol;
        private static readonly Guid GUID_MMDEVICE_ENUM = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IMMDeviceEnumerator = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        private static readonly object _lock = new object();

        private static bool Ensure()
        {
            if (_vol != null) return true;
            try
            {
                var en = new MMDeviceEnumerator() as IMMDeviceEnumerator;
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 0 /*eConsole*/, out dev) != 0) return false;
                object o;
                var iid = IID_IAudioEndpointVolume;
                if (dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o) != 0) return false;
                _vol = o as IAudioEndpointVolume;
                return _vol != null;
            }
            catch { return false; }
        }

        public static bool TryGetVolume(out float scalar)
        {
            scalar = 0f;
            lock (_lock)
            {
                if (!Ensure()) return false;
                try { return _vol.GetMasterVolumeLevelScalar(out scalar) == 0; }
                catch { return false; }
            }
        }

        public static bool TrySetVolume(float scalar)
        {
            lock (_lock)
            {
                if (!Ensure()) return false;
                try
                {
                    Guid ctx = Guid.Empty;
                    return _vol.SetMasterVolumeLevelScalar(scalar, ref ctx) == 0;
                }
                catch { return false; }
            }
        }

        public static bool TryGetMute(out bool mute)
        {
            mute = false;
            lock (_lock)
            {
                if (!Ensure()) return false;
                try { return _vol.GetMute(out mute) == 0; }
                catch { return false; }
            }
        }

        public static bool TrySetMute(bool mute)
        {
            lock (_lock)
            {
                if (!Ensure()) return false;
                try
                {
                    Guid ctx = Guid.Empty;
                    return _vol.SetMute(mute, ref ctx) == 0;
                }
                catch { return false; }
            }
        }
    }

    internal static class SelfTest
    {
        public static void Run()
        {
            float before, mid, after;
            Console.WriteLine("GetVolume -> " + Audio.TryGetVolume(out before) + "  value=" + before);
            Console.WriteLine("SetVolume(0.5) -> " + Audio.TrySetVolume(0.5f));
            Audio.TryGetVolume(out mid);
            Console.WriteLine("after set: " + mid);
            Console.WriteLine("Restore -> " + Audio.TrySetVolume(before));
            Audio.TryGetVolume(out after);
            Console.WriteLine("restored: " + after + "  (orig=" + before + ")");
        }
    }

    // ------------------------------------------------------------------
    //  主程序
    // ------------------------------------------------------------------
    internal sealed class AppContext : ApplicationContext
    {
        private readonly HiddenForm _form;
        private readonly NotifyIcon _tray;

        public AppContext(bool probe)
        {
            var settings = new Settings();
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory);
            settings.Load(Path.Combine(dir, "settings.ini"));

            _form = new HiddenForm(settings, probe);
            _form.Show();

            _tray = new NotifyIcon();
            _tray.Icon = MakeIcon();
            _tray.Text = TrayText(settings);
            _tray.Visible = true;

            BuildMenu(settings);

            // 模式切换只更新托盘提示与菜单文字，不弹气泡
            _form.OnModeChanged = (scroll) =>
            {
                if (_modeItem != null)
                    _modeItem.Text = "当前模式：" + (scroll ? "翻页" : "音量") + "（点按旋钮切换）";
                _tray.Text = TrayText(_settings);
            };

            _tray.DoubleClick += (s, e) => { }; // 双击不再弹提示
        }

        private static string TrayText(Settings s)
        {
            string t = "KnobRemap · " + (s.ScrollMode ? "翻页" : "音量")
                     + " · " + s.StepPerTick.ToString("0.0", CultureInfo.InvariantCulture) + "格";
            return t.Length > 63 ? t.Substring(0, 63) : t;
        }

        private readonly List<ToolStripMenuItem> _sensItems = new List<ToolStripMenuItem>();
        private ToolStripMenuItem _modeItem;
        private Settings _settings;

        private void BuildMenu(Settings settings)
        {
            _settings = settings;
            var menu = new ContextMenuStrip();

            _modeItem = new ToolStripMenuItem(
                "当前模式：" + (settings.ScrollMode ? "翻页" : "音量") + "（点按旋钮切换）",
                null,
                (s, e) => _form.ToggleModePublic());
            menu.Items.Add(_modeItem);
            menu.Items.Add(new ToolStripSeparator());

            var sens = new ToolStripMenuItem("灵敏度（每刻度滚动格数）");
            _sensItems.Clear();
            for (int i = 2; i <= 20; i++)
            {
                float val = i / 10f;
                var item = new ToolStripMenuItem(
                    val.ToString("0.0", CultureInfo.InvariantCulture) + " 格",
                    null,
                    (s, e) => SetSensitivity(val))
                {
                    Tag = val,
                    Checked = Math.Abs(settings.StepPerTick - val) < 0.001f
                };
                _sensItems.Add(item);
                sens.DropDownItems.Add(item);
            }
            menu.Items.Add(sens);

            var smooth = new ToolStripMenuItem("平滑滚动", null, (s, e) =>
            {
                var it = (ToolStripMenuItem)s;
                it.Checked = !it.Checked;
                _settings.Smooth = it.Checked;
                _settings.Save();
                _form.ApplySettings();
            })
            { Checked = settings.Smooth };
            menu.Items.Add(smooth);

            var vg = new ToolStripMenuItem("音量保护（防音量被旋钮改动）", null, (s, e) =>
            {
                var it = (ToolStripMenuItem)s;
                it.Checked = !it.Checked;
                _settings.VolumeGuard = it.Checked;
                _settings.Save();
                _form.ApplySettings();
            })
            { Checked = settings.VolumeGuard };
            menu.Items.Add(vg);

            menu.Items.Add(new ToolStripSeparator());

            var auto = new ToolStripMenuItem("开机自动启动", null, (s, e) =>
            {
                var it = (ToolStripMenuItem)s;
                bool want = !it.Checked;
                if (AutoStart.Set(want))
                {
                    it.Checked = want;
                    _settings.AutoStart = want;
                    _settings.Save();
                }
            })
            { Checked = AutoStart.IsEnabled() };
            menu.Items.Add(auto);

            menu.Items.Add(new ToolStripMenuItem("打开日志", null, (s, e) => _form.OpenLog()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("退出", null, (s, e) => ExitApp()));

            _tray.ContextMenuStrip = menu;
        }

        private void SetSensitivity(float n)
        {
            _settings.StepPerTick = Settings.ClampStep(n);
            _settings.Save();
            foreach (var it in _sensItems)
                it.Checked = Math.Abs((float)it.Tag - _settings.StepPerTick) < 0.001f;
            _tray.Text = TrayText(_settings);
            _form.ApplySettings();
        }

        private void ExitApp()
        {
            _form.Release();
            _tray.Visible = false;
            _tray.Dispose();
            ExitThread();
        }

        private static Icon MakeIcon()
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(Color.FromArgb(60, 160, 255)))
                    g.FillEllipse(b, 1, 1, 14, 14);
                using (var p = new Pen(Color.White, 1.8f))
                {
                    g.DrawLine(p, 8, 3.5f, 8, 10.5f);
                    g.DrawLine(p, 5.5f, 8, 8, 10.5f);
                    g.DrawLine(p, 10.5f, 8, 8, 10.5f);
                }
            }
            IntPtr h = bmp.GetHicon();
            return Icon.FromHandle(h);
        }
    }

    internal static class AutoStart
    {
        private const string RUN_KEY = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string NAME = "KnobRemap";

        public static bool IsEnabled()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RUN_KEY))
                {
                    var v = k == null ? null : k.GetValue(NAME) as string;
                    return !string.IsNullOrEmpty(v);
                }
            }
            catch { return false; }
        }

        public static bool Set(bool on)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RUN_KEY))
                {
                    if (k == null) return false;
                    if (on) k.SetValue(NAME, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(NAME, false);
                }
                return true;
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------
    //  隐藏窗口：Raw Input + 键盘钩子 + 滚动动画
    // ------------------------------------------------------------------
    internal sealed class HiddenForm : Form
    {
        private const int WM_INPUT = 0x00FF;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        private const int WH_KEYBOARD_LL = 13;
        private const int LLKHF_INJECTED = 0x10;

        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIDI_DEVICENAME = 0x20000007;
        private const uint RIM_TYPEHID = 2;

        private const byte VK_VOLUME_MUTE = 0xAD;
        private const byte VK_VOLUME_DOWN = 0xAE;
        private const byte VK_VOLUME_UP = 0xAF;

        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const int WHEEL_DELTA = 120;

        private const int KNOB_WINDOW_MS = 200;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct INPUT
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public MOUSEINPUT mi;
            [FieldOffset(8)] public KEYBDINPUT ki;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetRawInputDeviceInfoW(IntPtr hDevice, uint uiCommand, StringBuilder pData, ref uint pcbSize);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private readonly Settings _settings;
        private readonly bool _probe;
        private readonly string _logPath;

        private IntPtr _hook = IntPtr.Zero;
        private LowLevelKeyboardProc _proc;

        private static readonly Stopwatch _clock = Stopwatch.StartNew();
        private static long NowMs() { return (long)_clock.Elapsed.TotalMilliseconds; }

        private long _lastKnobMs = -100000;

        private readonly Dictionary<IntPtr, string> _devCache = new Dictionary<IntPtr, string>();
        private readonly HashSet<string> _seenHid = new HashSet<string>();
        private readonly object _logLock = new object();

        // 滚动动画：以「滚轮单位」累积（120 单位 = 1 格），支持 0.2 格这种小数
        private readonly Timer _scrollTimer = new Timer();
        private int _scrollUnits = 0;
        private int _scrollSign = 0;
        private const int SCROLL_CHUNK_UNITS = 24; // 每 15ms 发出一小段（0.2 格）

        // 音量保护
        private readonly Timer _volTimer = new Timer();
        private float _volBefore = -1f;
        private bool _volArmed = false;

        // 静音保护（点按旋钮时不应真的静音，只用于切换模式）
        private readonly Timer _muteTimer = new Timer();
        private bool _muteBefore = false;

        // 模式切换回调：参数 true=翻页模式
        public Action<bool> OnModeChanged;

        public HiddenForm(Settings settings, bool probe)
        {
            _settings = settings;
            _probe = probe;
            _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "knob-remap.log");

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            Opacity = 0;
            WindowState = FormWindowState.Minimized;
            Load += OnLoad;
            FormClosing += (s, e) => Release();

            _scrollTimer.Interval = 15;
            _scrollTimer.Tick += (s, e) => OnScrollTick();

            _volTimer.Interval = 220;
            _volTimer.Tick += (s, e) => OnVolumeCheck();

            _muteTimer.Interval = 200;
            _muteTimer.Tick += (s, e) => OnMuteCheck();
        }

        public void ApplySettings()
        {
            Log("settings: step=" + _settings.StepPerTick + " smooth=" + _settings.Smooth
                + " volguard=" + _settings.VolumeGuard + " mode=" + (_settings.ScrollMode ? "scroll" : "volume"));
        }

        private void Log(string s)
        {
            // 正式运行不写日志（避免磁盘磨损与隐私痕迹）；
            // 只有 --probe 探测模式才记录，用于适配新键盘时排查。
            if (!_probe) return;
            try
            {
                lock (_logLock)
                    File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        public void OpenLog()
        {
            try { Process.Start("notepad.exe", _logPath); } catch { }
        }

        private void OnLoad(object sender, EventArgs e)
        {
            Hide();

            var devs = new RAWINPUTDEVICE[]
            {
                new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = RIDEV_INPUTSINK, hwndTarget = Handle },
                new RAWINPUTDEVICE { usUsagePage = 0x0C, usUsage = 0x01, dwFlags = RIDEV_INPUTSINK, hwndTarget = Handle },
            };
            bool okRaw = RegisterRawInputDevices(devs, (uint)devs.Length, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));

            _proc = HookProc;
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, IntPtr.Zero, 0);

            Log("=== start ===");
            Log("probe=" + _probe + " match=" + _settings.Match + " rawinput=" + okRaw + " hook=" + (_hook != IntPtr.Zero));
            ApplySettings();
        }

        public void Release()
        {
            try { _scrollTimer.Stop(); } catch { }
            try { _volTimer.Stop(); } catch { }
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
                Log("hook removed");
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT)
            {
                try { HandleRawInput(m.LParam); }
                catch (Exception ex) { Log("rawinput error: " + ex.Message); }
            }
            base.WndProc(ref m);
        }

        private string DeviceName(IntPtr hDevice)
        {
            string name;
            if (_devCache.TryGetValue(hDevice, out name)) return name;
            uint size = 0;
            GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, null, ref size);
            if (size == 0) { _devCache[hDevice] = ""; return ""; }
            var sb = new StringBuilder((int)size + 1);
            name = (GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, sb, ref size) > 0) ? sb.ToString() : "";
            _devCache[hDevice] = name;
            return name;
        }

        private static string ShortDev(string dev)
        {
            if (string.IsNullOrEmpty(dev)) return "(none)";
            int i = dev.IndexOf("HID#", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return dev;
            int j = dev.IndexOf('#', i + 4);
            return j > i ? dev.Substring(i, j - i) : dev.Substring(i);
        }

        private bool IsTargetDevice(string dev)
        {
            if (string.IsNullOrEmpty(dev)) return false;

            // 1) 直接匹配（USB 有线：...VID_05AC&PID_024F...）
            if (dev.IndexOf(_settings.Match, StringComparison.OrdinalIgnoreCase) >= 0) return true;

            // 2) 兼容蓝牙低功耗路径格式：...DEV_VID&0205AC_PID&024F...
            //    匹配串形如 VID_05AC&PID_024F 时，退化为「VID 与 PID 各自出现即可」
            var m = System.Text.RegularExpressions.Regex.Match(
                _settings.Match, @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})");
            if (m.Success)
            {
                string vid = m.Groups[1].Value;
                string pid = m.Groups[2].Value;
                return dev.IndexOf(vid, StringComparison.OrdinalIgnoreCase) >= 0
                    && dev.IndexOf(pid, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            return false;
        }

        private void HandleRawInput(IntPtr lParam)
        {
            uint size = 0;
            uint headerSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize);
            if (size == 0) return;

            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(lParam, RID_INPUT, buf, ref size, headerSize) != size) return;
                var hdr = (RAWINPUTHEADER)Marshal.PtrToStructure(buf, typeof(RAWINPUTHEADER));
                if (hdr.dwType != RIM_TYPEHID) return;

                string dev = DeviceName(hdr.hDevice);

                // 探测模式：把见过的每个 HID 设备路径记一次，便于适配新键盘/新连接方式
                if (_probe && _seenHid.Add(dev))
                    Log("HID seen: " + ShortDev(dev));

                if (!IsTargetDevice(dev)) return;

                long now = NowMs();
                bool burstStart = (now - _lastKnobMs) > 350;
                _lastKnobMs = now;

                if (burstStart)
                {
                    // 记录静音状态：点按旋钮不应真的静音，只是切换模式
                    bool m;
                    if (Audio.TryGetMute(out m)) _muteBefore = m;

                    if (_settings.VolumeGuard && _settings.ScrollMode)
                    {
                        float v;
                        if (Audio.TryGetVolume(out v)) { _volBefore = v; _volArmed = true; }
                    }
                }
                if (_settings.VolumeGuard && _settings.ScrollMode)
                {
                    _volTimer.Stop();
                    _volTimer.Start();
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private void OnVolumeCheck()
        {
            _volTimer.Stop();
            if (!_volArmed || !_settings.VolumeGuard || !_settings.ScrollMode) return;
            _volArmed = false;
            float cur;
            if (!Audio.TryGetVolume(out cur)) return;
            if (Math.Abs(cur - _volBefore) > 0.004f)
            {
                Audio.TrySetVolume(_volBefore);
                Log("VOL restored " + cur.ToString("0.000") + " -> " + _volBefore.ToString("0.000"));
            }
        }

        private void OnMuteCheck()
        {
            _muteTimer.Stop();
            bool cur;
            if (!Audio.TryGetMute(out cur)) return;
            if (cur != _muteBefore)
            {
                Audio.TrySetMute(_muteBefore);
                Log("MUTE restored " + cur + " -> " + _muteBefore);
            }
        }

        private void ToggleMode()
        {
            _settings.ScrollMode = !_settings.ScrollMode;
            _settings.Save();

            // 切到音量模式时，取消进行中的音量还原，避免互相打架
            _volArmed = false;
            _volTimer.Stop();

            Log("MODE -> " + (_settings.ScrollMode ? "scroll" : "volume"));
            if (OnModeChanged != null) OnModeChanged(_settings.ScrollMode);
        }

        // 供托盘菜单调用（与点按旋钮等价）
        public void ToggleModePublic()
        {
            ToggleMode();
            _muteTimer.Stop();
            _muteTimer.Start();
        }

        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                int msg = wParam.ToInt32();
                bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                bool up = msg == WM_KEYUP || msg == WM_SYSKEYUP;

                if ((k.vkCode == VK_VOLUME_UP || k.vkCode == VK_VOLUME_DOWN) && (down || up))
                {
                    long delta = NowMs() - _lastKnobMs;
                    bool isKnob = delta >= 0 && delta <= KNOB_WINDOW_MS;

                    if (isKnob && !_probe)
                    {
                        if (_settings.ScrollMode)
                        {
                            if (down) QueueScroll(k.vkCode == VK_VOLUME_UP ? -1 : 1);
                            return (IntPtr)1; // 吞掉原始音量键
                        }
                        // 音量模式：放行，交回系统处理
                    }
                }

                // 点按旋钮 = 切换「翻页 / 音量」模式
                if (k.vkCode == VK_VOLUME_MUTE && (down || up))
                {
                    long delta = NowMs() - _lastKnobMs;
                    bool isKnob = delta >= 0 && delta <= KNOB_WINDOW_MS;

                    if (isKnob && !_probe)
                    {
                        if (down)
                        {
                            ToggleMode();
                            _muteTimer.Stop();
                            _muteTimer.Start();
                        }
                        return (IntPtr)1; // 吞掉静音，不真的静音
                    }
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // ---------- 平滑滚动 ----------
        private void QueueScroll(int dir)
        {
            int add = (int)Math.Round(_settings.StepPerTick * WHEEL_DELTA);
            if (add < 1) add = 1;

            // 反向转动时丢弃未发完的余量，避免"回头"
            if (_scrollSign != 0 && _scrollSign != dir) _scrollUnits = 0;
            _scrollSign = dir;
            _scrollUnits += add;
            if (_scrollUnits > 1200) _scrollUnits = 1200; // 上限 10 格

            if (_settings.Smooth)
            {
                if (!_scrollTimer.Enabled) _scrollTimer.Start();
            }
            else
            {
                SendWheel(_scrollSign * _scrollUnits);
                _scrollUnits = 0;
            }
        }

        private void OnScrollTick()
        {
            if (_scrollUnits <= 0)
            {
                _scrollTimer.Stop();
                return;
            }
            int chunk = Math.Min(_scrollUnits, SCROLL_CHUNK_UNITS);
            SendWheel(_scrollSign * chunk);
            _scrollUnits -= chunk;
        }

        private static void SendWheel(int delta)
        {
            var inputs = new INPUT[1];
            inputs[0].type = INPUT_MOUSE;
            inputs[0].mi.dwFlags = MOUSEEVENTF_WHEEL;
            inputs[0].mi.mouseData = unchecked((uint)delta);
            SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        }
    }
}
