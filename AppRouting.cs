using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TorUploadTray
{
    internal interface ISettingsHost
    {
        bool RouteEnabled { get; }
        string RestartSelectedApps();
    }

    internal sealed class AppRouteSettings
    {
        public readonly HashSet<string> Selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static AppRouteSettings Load(string root)
        {
            AppRouteSettings s = new AppRouteSettings();
            try
            {
                string file = Path.Combine(root, "selected-apps.txt");
                if (File.Exists(file))
                {
                    foreach (string raw in File.ReadAllLines(file))
                    {
                        string path = raw.Trim();
                        if (path.Length > 0) s.Selected.Add(path);
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save(string root)
        {
            try
            {
                List<string> list = Snapshot();
                list.Sort(StringComparer.OrdinalIgnoreCase);
                File.WriteAllLines(Path.Combine(root, "selected-apps.txt"), list.ToArray(), new UTF8Encoding(false));
            }
            catch { }
        }

        public List<string> Snapshot()
        {
            return new List<string>(Selected);
        }
    }

    internal sealed class AppEntry
    {
        public readonly string Name;
        public readonly string Path;

        public AppEntry(string name, string path)
        {
            Name = name;
            Path = path;
        }
    }

    internal static class AppCatalog
    {
        public static List<AppEntry> Load(string root, IEnumerable<string> selectedPaths)
        {
            Dictionary<string, AppEntry> map = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
            AddStartMenu(map, Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), root);
            AddStartMenu(map, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), root);
            AddRunning(map, root);
            if (selectedPaths != null)
            {
                foreach (string path in selectedPaths) Add(map, AppRouting.FriendlyName(path), path, root);
            }
            List<AppEntry> list = new List<AppEntry>(map.Values);
            list.Sort(delegate(AppEntry a, AppEntry b)
            {
                int n = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
                if (n != 0) return n;
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        public static AppEntry MakeEntry(string path, string root)
        {
            return new AppEntry(AppRouting.FriendlyName(path), Path.GetFullPath(path));
        }

        private static bool AddStartMenu(Dictionary<string, AppEntry> map, string dir, string root)
        {
            bool changed = false;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            Stack<string> pending = new Stack<string>();
            pending.Push(dir);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                string[] links = null;
                string[] dirs = null;
                try { links = Directory.GetFiles(current, "*.lnk"); } catch { }
                try { dirs = Directory.GetDirectories(current); } catch { }
                if (dirs != null) foreach (string d in dirs) pending.Push(d);
                if (links == null) continue;
                foreach (string lnk in links)
                {
                    try
                    {
                        string target = ResolveShortcut(lnk);
                        if (string.IsNullOrEmpty(target)) continue;
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (name.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        string file = Path.GetFileName(target);
                        if (file.IndexOf("unins", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (Add(map, name, target, root)) changed = true;
                    }
                    catch { }
                }
            }
            return changed;
        }

        private static void AddRunning(Dictionary<string, AppEntry> map, string root)
        {
            Process[] procs = null;
            try { procs = Process.GetProcesses(); } catch { return; }
            foreach (Process p in procs)
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    string path = p.MainModule.FileName;
                    if (string.IsNullOrEmpty(path)) continue;
                    string name = AppRouting.FriendlyName(path);
                    bool sameName = false;
                    foreach (AppEntry existing in map.Values)
                    {
                        if (string.Equals(existing.Name, name, StringComparison.CurrentCultureIgnoreCase)) { sameName = true; break; }
                    }
                    if (!sameName) Add(map, name, path, root);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }

        private static bool Add(Dictionary<string, AppEntry> map, string name, string path, string root)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
                string full = Path.GetFullPath(path);
                if (full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
                if (full.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && (name.IndexOf("PowerShell", StringComparison.OrdinalIgnoreCase) < 0)
                    && (name.IndexOf("Command Prompt", StringComparison.OrdinalIgnoreCase) < 0)
                    && (name.IndexOf("Microsoft Edge", StringComparison.OrdinalIgnoreCase) < 0)) return false;
                if (map.ContainsKey(full)) return false;
                if (string.IsNullOrEmpty(name)) name = Path.GetFileNameWithoutExtension(full);
                map[full] = new AppEntry(name, full);
                return true;
            }
            catch { return false; }
        }

        private static string ResolveShortcut(string lnk)
        {
            object shell = null;
            object shortcut = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                shell = Activator.CreateInstance(t);
                shortcut = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                if (shortcut == null) return null;
                object target = shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null);
                return target as string;
            }
            catch { return null; }
            finally
            {
                try { if (shortcut != null) Marshal.FinalReleaseComObject(shortcut); } catch { }
                try { if (shell != null) Marshal.FinalReleaseComObject(shell); } catch { }
            }
        }
    }

    internal static class AppRouting
    {
        public static AppRouteSettings Settings = new AppRouteSettings();
        private const string ProfileName = "TorUploadProxy";
        private const uint ProxyLaneTrayId = 102;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
        private static extern bool ShellNotifyIcon(uint message, ref NOTIFYICONDATAW data);

        private const string ProfileIni =
            "[options]\r\n" +
            "lastselected=" + ProfileName + "\r\n" +
            "DecryptHTTPS=0\r\n" +
            "DecryptQUIC=0\r\n" +
            "DisableLLMNR=1\r\n" +
            "DisableMDNS=1\r\n" +
            "\r\n" +
            "[proxy_" + ProfileName + "]\r\n" +
            "HookChildProcess=1\r\n" +
            "HookTCP=1\r\n" +
            "HookUDP=0\r\n" +
            "BlockUDP=1\r\n" +
            "BlockIPv6=1\r\n" +
            "dnsOpt=1\r\n" +
            "ChildFilter=\r\n" +
            "ChildFilterMode=1\r\n" +
            "TargetFilter=\r\n" +
            "TargetFilterMode=1\r\n" +
            "Type=SOCKS5\r\n" +
            "Host=127.0.0.1\r\n" +
            "Port=9150\r\n" +
            "User=\r\n" +
            "Pass=\r\n" +
            "Transport=PLAIN\r\n" +
            "PSK=\r\n";

        public static void Initialize(string root)
        {
            Settings = AppRouteSettings.Load(root);
        }

        public static string PerAppDir(string root)
        {
            return Path.Combine(root, "perapp");
        }

        public static string ProxyLaneExe(string root)
        {
            return Path.Combine(PerAppDir(root), "ProxyLane64.exe");
        }

        public static string FriendlyName(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    string desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
                    if (!string.IsNullOrEmpty(desc)) return desc.Trim();
                }
            }
            catch { }
            return Path.GetFileNameWithoutExtension(path);
        }

        public static void EnsureProfile(string root)
        {
            string dir = PerAppDir(root);
            string exe = Path.Combine(dir, "ProxyLane64.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("Не найден компонент маршрутизации perapp\\ProxyLane64.exe");
            string flag = Path.Combine(dir, "portable.flag");
            if (!File.Exists(flag)) File.WriteAllText(flag, "");
            string ini = Path.Combine(dir, "ProxyLane.ini");
            bool rewrite = !File.Exists(ini);
            if (!rewrite)
            {
                try
                {
                    string text = File.ReadAllText(ini, Encoding.Unicode);
                    if (text.IndexOf("Type=SOCKS5", StringComparison.OrdinalIgnoreCase) < 0 ||
                        text.IndexOf("Host=127.0.0.1", StringComparison.OrdinalIgnoreCase) < 0 ||
                        text.IndexOf("Port=9150", StringComparison.OrdinalIgnoreCase) < 0 ||
                        text.IndexOf("BlockUDP=1", StringComparison.OrdinalIgnoreCase) < 0 ||
                        text.IndexOf("BlockIPv6=1", StringComparison.OrdinalIgnoreCase) < 0 ||
                        text.IndexOf("dnsOpt=1", StringComparison.OrdinalIgnoreCase) < 0)
                        rewrite = true;
                }
                catch { rewrite = true; }
            }
            if (rewrite) File.WriteAllText(ini, ProfileIni, Encoding.Unicode);
        }

        public static void LaunchThroughTor(string root, string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new FileNotFoundException("Приложение не найдено", path);
            EnsureProfile(root);
            string exe = ProxyLaneExe(root);
            string dir = PerAppDir(root);
            string args = "--auto --profile " + QuoteArg(ProfileName) +
                          " --run " + QuoteArg(path) +
                          " --working-directory " + QuoteArg(Path.GetDirectoryName(path));
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.WorkingDirectory = dir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
            ThreadPool.QueueUserWorkItem(delegate
            {
                // ProxyLane always adds its own tray icon in --auto mode. The
                // host is our private backend, so keep its icon out of the tray.
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(200);
                    SuppressProxyLaneTray(root);
                }
            });
        }

        public static bool AnySelectedAppRunning(IEnumerable<string> paths)
        {
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.MainModule == null) continue;
                        string module = p.MainModule.FileName;
                        string moduleName = Path.GetFileName(module);
                        foreach (string raw in paths)
                        {
                            if (string.IsNullOrEmpty(raw)) continue;
                            if (string.Equals(module, Path.GetFullPath(raw), StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(moduleName, Path.GetFileName(raw), StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return false;
        }

        public static int StopSelectedApplications(string root, IEnumerable<string> paths)
        {
            List<string> targets = new List<string>();
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in paths)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                targets.Add(Path.GetFullPath(raw));
                names.Add(Path.GetFileName(raw));
            }
            if (targets.Count == 0) return 0;

            List<Process> found = new List<Process>();
            Process current = Process.GetCurrentProcess();
            string perapp = Path.GetFullPath(PerAppDir(root)) + Path.DirectorySeparatorChar;
            foreach (Process p in Process.GetProcesses())
            {
                bool keep = false;
                try
                {
                    if (p.Id == current.Id) continue;
                    string module = p.MainModule.FileName;
                    if (Path.GetFullPath(module).StartsWith(perapp, StringComparison.OrdinalIgnoreCase)) continue;
                    bool match = false;
                    foreach (string target in targets)
                    {
                        if (string.Equals(module, target, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFileName(module), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
                        { match = true; break; }
                    }
                    if (match) { found.Add(p); keep = true; }
                }
                catch { }
                finally { if (!keep) { try { p.Dispose(); } catch { } } }
            }

            foreach (Process p in found)
            {
                try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { }
            }
            DateTime deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline)
            {
                bool alive = false;
                foreach (Process p in found)
                {
                    try { if (!p.HasExited) { alive = true; break; } } catch { }
                }
                if (!alive) break;
                Thread.Sleep(150);
            }
            foreach (Process p in found)
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
            }
            foreach (Process p in found)
            {
                try { p.WaitForExit(2000); } catch { }
                try { p.Dispose(); } catch { }
            }
            return found.Count;
        }

        public static bool IsProxyLaneHostRunning(string root)
        {
            return GetProxyLaneHostPids(root).Count > 0;
        }

        public static void SuppressProxyLaneTray(string root)
        {
            List<int> pids = GetProxyLaneHostPids(root);
            if (pids.Count == 0) return;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (!pids.Contains((int)pid)) return true;
                StringBuilder cls = new StringBuilder(64);
                GetClassName(hWnd, cls, cls.Capacity);
                if (cls.ToString() != "#32770") return true;
                NOTIFYICONDATAW nid = new NOTIFYICONDATAW();
                nid.cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATAW));
                nid.hWnd = hWnd;
                nid.uID = ProxyLaneTrayId;
                nid.szTip = "";
                nid.szInfo = "";
                nid.szInfoTitle = "";
                ShellNotifyIcon(2, ref nid); // NIM_DELETE
                return true;
            }, IntPtr.Zero);
        }

        private static List<int> GetProxyLaneHostPids(string root)
        {
            List<int> result = new List<int>();
            string expected = Path.GetFullPath(ProxyLaneExe(root));
            Process[] procs = null;
            try { procs = Process.GetProcessesByName("ProxyLane64"); } catch { return result; }
            foreach (Process p in procs)
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(p.MainModule.FileName), expected, StringComparison.OrdinalIgnoreCase))
                        result.Add(p.Id);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            return result;
        }

        public static void StopProxyLaneHost(string root)
        {
            SuppressProxyLaneTray(root);
            string expected = Path.GetFullPath(ProxyLaneExe(root));
            string[] names = new string[] { "ProxyLane64", "ProxyLane" };
            foreach (string name in names)
            {
                Process[] procs = null;
                try { procs = Process.GetProcessesByName(name); } catch { continue; }
                foreach (Process p in procs)
                {
                    try
                    {
                        string file = p.MainModule.FileName;
                        if (string.Equals(Path.GetFullPath(file), expected, StringComparison.OrdinalIgnoreCase))
                        {
                            p.Kill();
                            try { p.WaitForExit(1500); } catch { }
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
        }

        private static string QuoteArg(string s)
        {
            if (s == null) s = "";
            if (s.Length > 0 && s.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return s;
            StringBuilder sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in s)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', slashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', slashes);
                    sb.Append(c);
                }
                slashes = 0;
            }
            sb.Append('\\', slashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }

    internal static class UiUtil
    {
        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class FlatButton : Button
    {
        public Color NormalBack = Color.FromArgb(42, 45, 53);
        public Color HoverBack = Color.FromArgb(54, 58, 68);
        public Color PressedBack = Color.FromArgb(34, 37, 44);
        private bool _hover;
        private bool _down;

        public FlatButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
            Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            ForeColor = Color.FromArgb(236, 239, 244);
            TabStop = true;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color under = Parent != null ? Parent.BackColor : BackColor;
            using (SolidBrush bg = new SolidBrush(under)) g.FillRectangle(bg, ClientRectangle);
            Color back = !Enabled ? Color.FromArgb(34, 36, 42) : (_down ? PressedBack : (_hover ? HoverBack : NormalBack));
            using (GraphicsPath path = UiUtil.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), 9))
            using (SolidBrush b = new SolidBrush(back)) g.FillPath(b, path);
            Color fg = Enabled ? ForeColor : Color.FromArgb(120, 125, 136);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    internal sealed class ToggleSwitch : Control
    {
        private bool _checked;
        public bool Silent;
        public event EventHandler CheckedChanged;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            Size = new Size(38, 20);
            Cursor = Cursors.Hand;
            TabStop = true;
            BackColor = Color.Transparent;
        }

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                if (!Silent && CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color track = _checked ? Color.FromArgb(55, 200, 148) : Color.FromArgb(72, 76, 87);
            using (GraphicsPath p = UiUtil.RoundRect(new Rectangle(1, 2, Width - 3, Height - 5), (Height - 5) / 2))
            using (SolidBrush b = new SolidBrush(track)) g.FillPath(b, p);
            int d = Height - 6;
            int x = _checked ? Width - d - 4 : 4;
            using (SolidBrush kb = new SolidBrush(Color.FromArgb(247, 249, 252))) g.FillEllipse(kb, x, 3, d, d);
            if (Focused)
            {
                using (Pen pen = new Pen(Color.FromArgb(140, 160, 180), 1)) g.DrawEllipse(pen, 1, 1, Width - 2, Height - 2);
            }
        }

        protected override void OnClick(EventArgs e)
        {
            Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                Checked = !Checked;
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }
    }

    internal sealed class AppRow : Panel
    {
        public readonly string AppPath;
        public readonly string AppName;
        private readonly ToggleSwitch _switch;
        private readonly Color _normalColor = Color.FromArgb(30, 32, 38);
        private readonly Color _hoverColor = Color.FromArgb(38, 41, 49);

        public event EventHandler Toggled;

        public AppRow(AppEntry entry, Bitmap icon, bool selected)
        {
            AppPath = entry.Path;
            AppName = entry.Name;
            Height = 50;
            Margin = new Padding(0, 0, 0, 4);
            BackColor = _normalColor;
            Cursor = Cursors.Hand;

            PictureBox pic = new PictureBox();
            pic.Size = new Size(28, 28);
            pic.Location = new Point(10, 11);
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = _normalColor;
            pic.Image = icon;
            Controls.Add(pic);

            Label name = new Label();
            name.AutoEllipsis = true;
            name.AutoSize = false;
            name.Location = new Point(48, 5);
            name.Height = 21;
            name.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            name.ForeColor = Color.FromArgb(238, 241, 247);
            name.Text = entry.Name;
            name.UseMnemonic = false;
            name.BackColor = _normalColor;
            Controls.Add(name);

            Label sub = new Label();
            sub.AutoEllipsis = true;
            sub.AutoSize = false;
            sub.Location = new Point(48, 25);
            sub.Height = 18;
            sub.Font = new Font("Segoe UI", 8F, FontStyle.Regular);
            sub.ForeColor = Color.FromArgb(137, 144, 158);
            sub.Text = entry.Path;
            sub.UseMnemonic = false;
            sub.BackColor = _normalColor;
            Controls.Add(sub);

            _switch = new ToggleSwitch();
            _switch.Size = new Size(38, 20);
            _switch.Location = new Point(Width - 52, 15);
            _switch.Checked = selected;
            Controls.Add(_switch);
            _switch.CheckedChanged += delegate { if (Toggled != null) Toggled(this, EventArgs.Empty); };

            MouseEnter += delegate { SetHover(true); };
            MouseLeave += delegate { SetHover(false); };
            pic.MouseEnter += delegate { SetHover(true); };
            name.MouseEnter += delegate { SetHover(true); };
            sub.MouseEnter += delegate { SetHover(true); };
            MouseLeave += delegate { SetHover(false); };
            name.Click += delegate { Toggle(); };
            sub.Click += delegate { Toggle(); };
            pic.Click += delegate { Toggle(); };
            OnResize(EventArgs.Empty);
            MouseLeave += delegate { SetHover(false); };
            pic.MouseLeave += delegate { SetHover(false); };
            name.MouseLeave += delegate { SetHover(false); };
            sub.MouseLeave += delegate { SetHover(false); };
            _switch.MouseEnter += delegate { SetHover(true); };
            _switch.MouseLeave += delegate { SetHover(false); };
            Click += delegate { Toggle(); };
        }

        public bool Selected
        {
            get { return _switch.Checked; }
            set { _switch.Silent = true; _switch.Checked = value; _switch.Silent = false; }
        }

        public void Toggle()
        {
            _switch.Checked = !_switch.Checked;
        }

        private void SetHover(bool on)
        {
            Color c = on ? _hoverColor : _normalColor;
            BackColor = c;
            foreach (Control child in Controls) child.BackColor = c;
            Invalidate(true);
        }

        protected override void OnResize(EventArgs eventargs)
        {
            base.OnResize(eventargs);
            if (_switch == null) return;
            _switch.Location = new Point(Math.Max(10, Width - 52), 15);
            foreach (Control c in Controls)
            {
                if (c is Label && c.Left == 48) c.Width = Math.Max(60, Width - 48 - 64);
            }
        }
    }
}
