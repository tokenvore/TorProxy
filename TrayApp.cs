using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("TorProxy")]
[assembly: AssemblyDescription("TorProxy — быстрый Tor-маршрут для сайтов и приложений")]
[assembly: AssemblyProduct("TorProxy")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]

namespace TorUploadTray
{
    internal static class Program
    {
        private static Mutex _instanceMutex;

        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            _instanceMutex = new Mutex(true, "Local\\TorProxyTray_v1", out createdNew);
            if (!createdNew) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            TrayContext context = new TrayContext();
            bool showSettings = context.FirstRun;
            if (args != null)
            {
                foreach (string arg in args)
                {
                    if (string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase))
                    {
                        showSettings = true;
                        break;
                    }
                }
            }
            if (showSettings) context.ShowSettings();
            Application.Run(context);
            GC.KeepAlive(_instanceMutex);
        }
    }

    internal sealed class TrayContext : ApplicationContext, ISettingsHost
    {
        private const int PacPort = 48650;
        private const string RunValueName = "TorProxy";
        private const string LegacyRunValueName = "TorUploadProxy";
        private const string NoneMarker = "__NONE__";
        private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const int MonitorTickMs = 5000;
        // Only rebuild after a sustained stall. Fast movers stay on their circuit.
        private const double LowSpeedBytesPerSec = 32.0 * 1024.0;
        private const int SlowTriggerTicks = 12;
        private const long SlowTriggerBytes = 64 * 1024;
        private const int RebuildCooldownSeconds = 300;
        private const int BootstrapStallSeconds = 60;
        private const string DefaultListContent =
            "# list-general.txt — сайты, которые идут через Tor.\n" +
            "# Один домен на строку; поддомены учитываются автоматически.\n" +
            "# Комментарии: строки, начинающиеся с #, игнорируются.\n" +
            "# Пример: example.com (и все его поддомены) или ^example.com (только сам домен).\n";

        private readonly string _root;
        private readonly string _torDir;
        private readonly string _torExe;
        private readonly string _torrc;
        private readonly string _settingsFile;
        private readonly string _originalFile;
        private readonly string _torDataDir;
        private readonly string _monitorLogFile;
        private readonly string _autoRebuildFile;
        private readonly string _listFile;

        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _settingsItem;
        private readonly ToolStripMenuItem _toggleItem;
        private readonly ToolStripMenuItem _startupItem;
        private readonly ToolStripMenuItem _autoRebuildItem;
        private readonly ToolStripMenuItem _rebuildNowItem;
        private readonly ToolStripMenuItem _openListFileItem;
        private readonly ToolStripMenuItem _exitItem;
        private readonly Icon _iconOn;
        private readonly Icon _iconOff;

        private TcpListener _listener;
        private Thread _listenerThread;
        private volatile bool _listening;
        private readonly EventWaitHandle _toggleEvent;
        private readonly EventWaitHandle _rebuildEvent;
        private volatile bool _togglePending;
        private volatile bool _rebuildPending;
        private System.Threading.Timer _monitorTimer;
        private readonly object _monitorLock = new object();
        private long _lastTrafficTotal;
        private DateTime _lastMonitorSampleUtc = DateTime.MinValue;
        private int _slowTicks;
        private long _slowBytes;
        private DateTime _lastActivityUtc = DateTime.MinValue;
        private DateTime _lastRebuildUtc = DateTime.MinValue;
        private DateTime _suppressUntilUtc = DateTime.MinValue;
        private DateTime _enabledAtUtc = DateTime.MinValue;
        private DateTime _noListenerSinceUtc = DateTime.MinValue;
        private bool _autoRebuild;
        private double _lastRateBytesPerSec;
        private DateTime _lastRateUtc = DateTime.MinValue;
        private DateTime _listFileLastWriteUtc = DateTime.MinValue;
        private DateTime _appsLaunchedAtUtc = DateTime.MinValue;
        private volatile bool _bridgeOptimizePending;
        private string _bridgeOptimizeReason = "";
        private bool _bridgeOptimizeTriedThisSession;
        private int _bridgeOptimizeGeneration;
        private SettingsForm _settingsForm;
        private bool _enabled;

        [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        public TrayContext()
        {
            _root = Path.GetDirectoryName(Application.ExecutablePath);
            _torDir = Path.Combine(_root, "bundle\\tor");
            _torExe = Path.Combine(_torDir, "tor.exe");
            _torrc = Path.Combine(_root, "torrc");
            _settingsFile = Path.Combine(_root, "settings.ini");
            _originalFile = Path.Combine(_root, "original_autoconfig.txt");
            _torDataDir = Path.Combine(_root, "tor-data-fast1");
            _monitorLogFile = Path.Combine(_root, "monitor.log");
            _autoRebuildFile = Path.Combine(_root, "autorebuild.ini");
            _autoRebuild = ReadAutoRebuild();
            _listFile = Path.Combine(_root, "list-general.txt");
            EnsureListFile();
            _listFileLastWriteUtc = GetListFileWriteUtc();
            AppRouting.Initialize(_root);
            MigrateLegacyStartup();
            FirstRun = !File.Exists(_settingsFile);

            _iconOn = new Icon(Path.Combine(_root, "tray-on.ico"));
            _iconOff = new Icon(Path.Combine(_root, "tray-off.ico"));

            _statusItem = new ToolStripMenuItem("Статус: выключено");
            _statusItem.Enabled = false;
            _settingsItem = new ToolStripMenuItem("Настройки");
            _toggleItem = new ToolStripMenuItem("Включить");
            _startupItem = new ToolStripMenuItem("Запускать с Windows");
            _autoRebuildItem = new ToolStripMenuItem("Автопересборка цепи");
            _rebuildNowItem = new ToolStripMenuItem("Пересобрать цепь Tor");
            _openListFileItem = new ToolStripMenuItem("Открыть list-general.txt");
            _exitItem = new ToolStripMenuItem("Выход (выключить)");

            _menu = new ContextMenuStrip();
            _menu.Renderer = new DarkMenuRenderer();
            _menu.BackColor = Color.FromArgb(44, 44, 44);
            _menu.ForeColor = Color.White;
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_settingsItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_toggleItem);
            _menu.Items.Add(_startupItem);
            _menu.Items.Add(_autoRebuildItem);
            _menu.Items.Add(_rebuildNowItem);
            _menu.Items.Add(_openListFileItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_exitItem);
            _menu.Opening += OnMenuOpening;

            _toggleItem.Click += OnToggleClick;
            _settingsItem.Click += OnSettingsClick;
            _startupItem.Click += OnStartupClick;
            _autoRebuildItem.Click += OnAutoRebuildClick;
            _rebuildNowItem.Click += OnRebuildNowClick;
            _openListFileItem.Click += OnOpenListFileClick;
            _exitItem.Click += OnExitClick;

            _tray = new NotifyIcon();
            _tray.ContextMenuStrip = _menu;
            _tray.Icon = _iconOff;
            _tray.Text = "TorProxy: выключен";
            _tray.Visible = true;
            _tray.DoubleClick += OnToggleClick;

            _toggleEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\TorUploadProxyTray_Toggle");
            Thread toggleThread = new Thread(ExternalToggleLoop);
            toggleThread.IsBackground = true;
            toggleThread.Start();

            _rebuildEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\TorUploadProxyTray_Rebuild");
            Thread rebuildThread = new Thread(ExternalRebuildLoop);
            rebuildThread.IsBackground = true;
            rebuildThread.Start();

            System.Windows.Forms.Timer toggleTimer = new System.Windows.Forms.Timer();
            toggleTimer.Interval = 200;
            toggleTimer.Tick += delegate
            {
                if (_togglePending)
                {
                    _togglePending = false;
                    if (_enabled) Disable();
                    else Enable();
                }
                if (_rebuildPending)
                {
                    _rebuildPending = false;
                    if (_enabled) TriggerRebuild("manual");
                }
                if (_menu.Visible) UpdateUi();
            };
            toggleTimer.Start();

            _monitorTimer = new System.Threading.Timer(MonitorTick, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _enabled = ReadEnabled();
            if (_enabled) Enable();
            else CleanupDisabledState();
            UpdateUi();
        }

        private void ExternalToggleLoop()
        {
            while (true)
            {
                try { _toggleEvent.WaitOne(); }
                catch { return; }
                _togglePending = true;
            }
        }

        private void ExternalRebuildLoop()
        {
            while (true)
            {
                try { _rebuildEvent.WaitOne(); }
                catch { return; }
                _rebuildPending = true;
            }
        }

        private bool ReadAutoRebuild()
        {
            try
            {
                if (!File.Exists(_autoRebuildFile)) return true;
                foreach (string line in File.ReadAllLines(_autoRebuildFile))
                {
                    if (line.Trim().StartsWith("enabled=", StringComparison.OrdinalIgnoreCase))
                        return line.Trim().Substring(8).Trim() == "1";
                }
            }
            catch { }
            return true;
        }

        private void SaveAutoRebuild()
        {
            try { File.WriteAllText(_autoRebuildFile, "enabled=" + (_autoRebuild ? "1" : "0") + Environment.NewLine); }
            catch { }
        }

        private static bool IsPortListening(int port)
        {
            try
            {
                IPEndPoint[] eps = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                foreach (IPEndPoint ep in eps) if (ep.Port == port) return true;
            }
            catch { }
            return false;
        }

        private static int CountActiveSocksConnections()
        {
            try
            {
                TcpConnectionInformation[] cs = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
                int n = 0;
                foreach (TcpConnectionInformation c in cs)
                {
                    if (c.State == TcpState.Established && c.RemoteEndPoint != null && c.RemoteEndPoint.Port == 9150) n++;
                }
                return n;
            }
            catch { return -1; }
        }

        private static bool IsStatusLine(string line, out char sep)
        {
            sep = ' ';
            if (line == null || line.Length < 4) return false;
            if (!char.IsDigit(line[0]) || !char.IsDigit(line[1]) || !char.IsDigit(line[2])) return false;
            if (line[3] != ' ' && line[3] != '-' && line[3] != '+') return false;
            sep = line[3];
            return true;
        }

        private static string ReadControlReply(StreamReader reader)
        {
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                string line = reader.ReadLine();
                if (line == null) break;
                char sep;
                if (IsStatusLine(line, out sep) && sep == '+')
                {
                    sb.AppendLine(line);
                    while (true)
                    {
                        string d = reader.ReadLine();
                        if (d == null) break;
                        if (d == ".") break;
                        sb.AppendLine(d);
                    }
                    continue;
                }
                sb.AppendLine(line);
                if (IsStatusLine(line, out sep) && sep == ' ') break;
            }
            return sb.ToString();
        }

        private string TorControlCommand(string command)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, 9051, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(700)) return null;
                    try { c.EndConnect(ar); } catch { return null; }
                    c.ReceiveTimeout = 2500;
                    c.SendTimeout = 2500;
                    using (NetworkStream ns = c.GetStream())
                    using (StreamReader rd = new StreamReader(ns, Encoding.ASCII, false, 4096, true))
                    {
                        byte[] ck = File.ReadAllBytes(Path.Combine(_torDataDir, "control_auth_cookie"));
                        string hex = BitConverter.ToString(ck).Replace("-", "");
                        byte[] a = Encoding.ASCII.GetBytes("AUTHENTICATE " + hex + "\n");
                        ns.Write(a, 0, a.Length);
                        string auth = ReadControlReply(rd);
                        if (auth == null || auth.IndexOf("250", StringComparison.Ordinal) < 0) return null;
                        byte[] cb = Encoding.ASCII.GetBytes(command + "\n");
                        ns.Write(cb, 0, cb.Length);
                        return ReadControlReply(rd);
                    }
                }
            }
            catch { return null; }
        }

        private bool TryReadTorTraffic(out long total)
        {
            total = 0;
            string reply = TorControlCommand("GETINFO traffic/read traffic/written");
            if (string.IsNullOrEmpty(reply)) return false;
            long r = -1, w = -1;
            foreach (string raw in reply.Split('\n'))
            {
                string line = raw.Trim();
                int i = line.IndexOf("traffic/read=", StringComparison.Ordinal);
                if (i >= 0)
                {
                    long v;
                    if (long.TryParse(line.Substring(i + 13), out v)) r = v;
                }
                i = line.IndexOf("traffic/written=", StringComparison.Ordinal);
                if (i >= 0)
                {
                    long v;
                    if (long.TryParse(line.Substring(i + 16), out v)) w = v;
                }
            }
            if (r < 0 || w < 0) return false;
            total = r + w;
            return true;
        }

        private bool ProbeTorIsFast(out double speed)
        {
            speed = 0;
            try
            {
                string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
                string args = "--silent --show-error --ipv4 --max-time 15 --connect-timeout 10 --proxy socks5h://127.0.0.1:9150 --output NUL --write-out \"%{http_code}:%{size_download}:%{time_total}:%{speed_download}\" \"https://speed.cloudflare.com/__down?bytes=131072\"";
                ProcessStartInfo psi = new ProcessStartInfo(curl, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(20000))
                    {
                        try { p.Kill(); } catch { }
                        return false;
                    }
                    string[] parts = o.Trim().Split(':');
                    if (parts.Length >= 4 && parts[0] == "200")
                    {
                        double sp;
                        if (double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out sp))
                        {
                            speed = sp;
                            return sp >= LowSpeedBytesPerSec;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static List<string> ParseGeneralCircuitIds(string reply)
        {
            List<string> ids = new List<string>();
            if (string.IsNullOrEmpty(reply)) return ids;
            foreach (string raw in reply.Split('\n'))
            {
                string line = raw.Trim();
                if (line.IndexOf(" BUILT ", StringComparison.Ordinal) < 0) continue;
                if (line.IndexOf("IS_INTERNAL", StringComparison.Ordinal) >= 0) continue;
                if (line.IndexOf("PURPOSE=GENERAL", StringComparison.Ordinal) < 0 &&
                    line.IndexOf("PURPOSE=CONFLUX_LINKED", StringComparison.Ordinal) < 0) continue;
                int sp = line.IndexOf(' ');
                if (sp > 0) ids.Add(line.Substring(0, sp));
            }
            return ids;
        }

        private void WriteMonitorLog(string message)
        {
            try
            {
                if (File.Exists(_monitorLogFile) && new FileInfo(_monitorLogFile).Length > 1024 * 1024)
                    File.Delete(_monitorLogFile);
                File.AppendAllText(_monitorLogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        private bool RebuildTorChain(string reason)
        {
            bool signaled = false;
            int closed = 0;
            try
            {
                string r = TorControlCommand("SIGNAL NEWNYM");
                signaled = r != null && r.IndexOf("250", StringComparison.Ordinal) >= 0;
                string cs = TorControlCommand("GETINFO circuit-status");
                if (cs != null)
                {
                    foreach (string id in ParseGeneralCircuitIds(cs))
                    {
                        string rr = TorControlCommand("CLOSECIRCUIT " + id);
                        if (rr != null && rr.IndexOf("250", StringComparison.Ordinal) >= 0) closed++;
                    }
                }
            }
            catch { }
            if (signaled)
            {
                WriteMonitorLog("REBUILD (" + reason + "): NEWNYM ok, circuits closed=" + closed + ", ExitNodes=" + ExitNodeSummary());
                return true;
            }
            WriteMonitorLog("REBUILD (" + reason + "): control failed -> restart Tor");
            StopTor();
            try { StartTorIfNeeded(); } catch { }
            _enabledAtUtc = DateTime.UtcNow;
            return false;
        }

        private string ExitNodeSummary()
        {
            try
            {
                string reply = TorControlCommand("GETCONF ExitNodes");
                if (string.IsNullOrEmpty(reply)) return "неизвестно";
                foreach (string raw in reply.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("ExitNodes=", StringComparison.Ordinal))
                    {
                        string value = line.Substring(10).Trim();
                        if (value.Length > 0) return value;
                    }
                }
                return "auto";
            }
            catch { return "неизвестно"; }
        }

        private void TriggerRebuild(string reason)
        {
            RebuildTorChain(reason);
            DateTime now = DateTime.UtcNow;
            _lastRebuildUtc = now;
            _slowTicks = 0;
            _slowBytes = 0;
            _lastActivityUtc = DateTime.MinValue;
            _lastMonitorSampleUtc = DateTime.MinValue;
            _lastRateUtc = DateTime.MinValue;
            _lastRateBytesPerSec = 0;
            _suppressUntilUtc = now.AddSeconds(90);
            _bridgeOptimizeReason = reason;
            _bridgeOptimizePending = true;
        }

        private sealed class BridgeProbeResult
        {
            public BridgeCandidate Candidate;
            public bool Bootstrapped;
            public int BootMs;
            public double Speed;
            public string Error;
        }

        private int TorBootstrapProgress()
        {
            try
            {
                string reply = TorControlCommand("GETINFO status/bootstrap-phase");
                if (string.IsNullOrEmpty(reply)) return -1;
                Match m = Regex.Match(reply, "PROGRESS=(\\d+)");
                int progress;
                if (m.Success && int.TryParse(m.Groups[1].Value, out progress)) return progress;
            }
            catch { }
            return -1;
        }

        private static List<string> ReadBridgeLines(string path)
        {
            List<string> lines = new List<string>();
            try
            {
                if (!File.Exists(path)) return lines;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase))
                        lines.Add(line.Substring(7).Trim());
                }
            }
            catch { }
            return lines;
        }

        private List<BridgeCandidate> LoadBridgePool()
        {
            List<BridgeCandidate> current = BridgePool.FromLines(ReadBridgeLines(_torrc));
            List<BridgeCandidate> defaults = BridgePool.FromLines(ReadBridgeLines(Path.Combine(_root, "torrc.default")));
            List<BridgeCandidate> saved = new List<BridgeCandidate>();
            try
            {
                string pool = Path.Combine(_root, "bridges.pool.txt");
                if (File.Exists(pool)) saved = BridgePool.FromLines(File.ReadAllLines(pool));
            }
            catch { }
            return BridgePool.Merge(current, BridgePool.Merge(defaults, saved, 24), 24);
        }

        private void SaveBridgePool(List<BridgeCandidate> pool)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (BridgeCandidate c in pool) sb.AppendLine(c.Line);
                File.WriteAllText(Path.Combine(_root, "bridges.pool.txt"), sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        private string CurrentBridgeKeyFromTorrc()
        {
            string line = "";
            try
            {
                foreach (string raw in File.ReadAllLines(_torrc))
                {
                    if (raw.TrimStart().StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase))
                    {
                        line = raw.Trim().Substring(7).Trim();
                        break;
                    }
                }
            }
            catch { }
            return BridgePool.Key(line);
        }

        private string FirstBridgeLineFromTorrc()
        {
            try
            {
                foreach (string raw in File.ReadAllLines(_torrc))
                {
                    if (raw.TrimStart().StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase))
                        return raw.Trim().Substring(7).Trim();
                }
            }
            catch { }
            return "";
        }

        private static int FreeTcpPort()
        {
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch { return 0; }
            finally { try { if (listener != null) listener.Stop(); } catch { } }
        }

        private double MeasureSocksSpeed(int port)
        {
            try
            {
                string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
                if (!File.Exists(curl)) return 0;
                string args = "--silent --show-error --ipv4 --max-time 14 --connect-timeout 6 " +
                              "--proxy socks5h://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) +
                              " --output NUL --write-out \"%{http_code}:%{size_download}:%{time_total}:%{speed_download}\" " +
                              "\"https://speed.cloudflare.com/__down?bytes=131072\"";
                ProcessStartInfo psi = new ProcessStartInfo(curl, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(18000))
                    {
                        try { p.Kill(); } catch { }
                        return 0;
                    }
                    string[] parts = o.Trim().Split(':');
                    if (parts.Length >= 4 && parts[0] == "200")
                    {
                        double sp;
                        if (double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out sp))
                            return sp;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static bool FileContains(string path, string text)
        {
            try
            {
                if (!File.Exists(path)) return false;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                    return sr.ReadToEnd().IndexOf(text, StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
        }

        private BridgeProbeResult ProbeBridge(BridgeCandidate candidate, int generation)
        {
            BridgeProbeResult result = new BridgeProbeResult();
            result.Candidate = candidate;
            string id = Guid.NewGuid().ToString("N").Substring(0, 12);
            string logName = "bridge-probe-" + id + ".log";
            string dataName = "bridge-probe-data-" + id;
            string cfgName = "bridge-probe-" + id + ".torrc";
            string logPath = Path.Combine(_root, logName);
            string dataPath = Path.Combine(_root, dataName);
            string cfgPath = Path.Combine(_root, cfgName);
            int port = FreeTcpPort();
            if (port <= 0)
            {
                result.Error = "no free port";
                return result;
            }
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Log notice file ../../" + logName);
                sb.AppendLine("SocksPort 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("DataDirectory ../../" + dataName);
                sb.AppendLine("GeoIPFile ../data/geoip");
                sb.AppendLine("GeoIPv6File ../data/geoip6");
                sb.AppendLine("ClientTransportPlugin " + candidate.Type + " exec ./pluggable_transports/lyrebird.exe");
                sb.AppendLine("UseBridges 1");
                sb.AppendLine("Bridge " + candidate.Line);
                sb.AppendLine("ConfluxEnabled 0");
                try
                {
                    foreach (string raw in File.ReadAllLines(_torrc))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("ExitNodes ", StringComparison.OrdinalIgnoreCase) ||
                            line.StartsWith("StrictNodes ", StringComparison.OrdinalIgnoreCase))
                            sb.AppendLine(line);
                    }
                }
                catch { }
                File.WriteAllText(cfgPath, sb.ToString(), new UTF8Encoding(false));

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = _torExe;
                psi.Arguments = "-f \"" + cfgPath + "\"";
                psi.WorkingDirectory = _torDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 15000)
                    {
                        if (!IsBridgeOptimizationCurrent(generation)) break;
                        if (p.HasExited) break;
                        if (FileContains(logPath, "Bootstrapped 100%")) { result.Bootstrapped = true; break; }
                        Thread.Sleep(200);
                    }
                    result.BootMs = (int)sw.ElapsedMilliseconds;
                    if (result.Bootstrapped && IsBridgeOptimizationCurrent(generation))
                    {
                        for (int attempt = 0; attempt < 2 && IsBridgeOptimizationCurrent(generation); attempt++)
                        {
                            double speed = MeasureSocksSpeed(port);
                            if (speed > 0) { result.Speed = speed; break; }
                            Thread.Sleep(1200);
                        }
                    }
                    try { if (!p.HasExited) p.Kill(); } catch { }
                    try { p.WaitForExit(2000); } catch { }
                }
                Thread.Sleep(350);
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
            }
            finally
            {
                try { if (File.Exists(logPath)) File.Delete(logPath); } catch { }
                try { if (File.Exists(cfgPath)) File.Delete(cfgPath); } catch { }
                try { if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true); } catch { }
            }
            return result;
        }

        private BridgeProbeResult PickBestProbe(List<BridgeProbeResult> results)
        {
            BridgeProbeResult best = null;
            foreach (BridgeProbeResult r in results)
            {
                if (!r.Bootstrapped) continue;
                if (best == null) { best = r; continue; }
                if (r.Speed > best.Speed || (Math.Abs(r.Speed - best.Speed) < 1.0 && r.BootMs < best.BootMs)) best = r;
            }
            return best;
        }

        private static List<BridgeCandidate> TakeCandidates(List<BridgeCandidate> source, string currentKey, int limit)
        {
            List<BridgeCandidate> result = new List<BridgeCandidate>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (currentKey.Length > 0)
            {
                foreach (BridgeCandidate c in source)
                {
                    if (string.Equals(BridgePool.Key(c.Line), currentKey, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(c);
                        seen.Add(BridgePool.Key(c.Line));
                        break;
                    }
                }
            }
            foreach (BridgeCandidate c in source)
            {
                if (result.Count >= limit) break;
                string key = BridgePool.Key(c.Line);
                if (seen.Add(key)) result.Add(c);
            }
            return result;
        }

        private List<BridgeCandidate> FetchMoatCandidates()
        {
            List<BridgeCandidate> empty = new List<BridgeCandidate>();
            string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
            if (!File.Exists(curl))
            {
                WriteMonitorLog("BRIDGE-MOAT curl.exe not found");
                return empty;
            }
            string country = "";
            try
            {
                country = (RegionInfo.CurrentRegion.TwoLetterISORegionName ?? "").Trim().ToLowerInvariant();
                if (country.Length != 2) country = "";
            }
            catch { country = ""; }
            string body = country.Length == 2
                ? "{\"country\":\"" + country + "\"}"
                : "{}";
            string id = Guid.NewGuid().ToString("N");
            // Use the app folder: it is always writable by the current user,
            // unlike %TEMP% under restrictive Windows/sandbox policies.
            string bodyPath = Path.Combine(_root, "torproxy-moat-" + id + ".json");
            string outPath = Path.Combine(_root, "torproxy-moat-" + id + ".out");
            try
            {
                File.WriteAllText(bodyPath, body, new UTF8Encoding(false));
                string args = "--silent --show-error --max-time 30 --socks5-hostname 127.0.0.1:9150 " +
                              "-H \"Content-Type: application/vnd.api+json\" -H \"Accept: application/vnd.api+json\" " +
                              "-X POST --data-binary \"@" + bodyPath + "\" --output \"" + outPath + "\" " +
                              "--write-out \"%{http_code}\" \"https://bridges.torproject.org/moat/circumvention/settings\"";
                ProcessStartInfo psi = new ProcessStartInfo(curl, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string code = p.StandardOutput.ReadToEnd().Trim();
                    string err = p.StandardError.ReadToEnd().Trim();
                    if (!p.WaitForExit(35000))
                    {
                        try { p.Kill(); } catch { }
                        WriteMonitorLog("BRIDGE-MOAT timeout");
                        return empty;
                    }
                    if (p.ExitCode != 0 || code != "200")
                    {
                        WriteMonitorLog("BRIDGE-MOAT http=" + code + " err=" + err);
                        return empty;
                    }
                }
                List<BridgeCandidate> found = BridgePool.ParseMoatSettings(File.ReadAllText(outPath));
                WriteMonitorLog("BRIDGE-MOAT country=" + (country.Length == 2 ? country : "auto") + " candidates=" + found.Count);
                return found;
            }
            catch (Exception ex)
            {
                WriteMonitorLog("BRIDGE-MOAT error: " + ex.Message);
                return empty;
            }
            finally
            {
                try { if (File.Exists(bodyPath)) File.Delete(bodyPath); } catch { }
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            }
        }

        private void ApplyBridgeChoice(BridgeCandidate chosen)
        {
            List<string> kept = new List<string>();
            foreach (string raw in File.ReadAllLines(_torrc))
            {
                string line = raw.TrimStart();
                if (line.StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("ClientTransportPlugin ", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("UseBridges ", StringComparison.OrdinalIgnoreCase)) continue;
                kept.Add(raw);
            }
            while (kept.Count > 0 && kept[kept.Count - 1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
            kept.Add("ClientTransportPlugin " + chosen.Type + " exec ./pluggable_transports/lyrebird.exe");
            kept.Add("UseBridges 1");
            kept.Add("Bridge " + chosen.Line);
            File.WriteAllText(_torrc, string.Join(Environment.NewLine, kept.ToArray()) + Environment.NewLine, new UTF8Encoding(false));
        }

        private bool IsBridgeOptimizationCurrent(int generation)
        {
            return generation == Thread.VolatileRead(ref _bridgeOptimizeGeneration);
        }

        private bool WaitForTorBootstrap(int seconds, int generation)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsBridgeOptimizationCurrent(generation)) return false;
                Thread.Sleep(700);
                if (!IsBridgeOptimizationCurrent(generation)) return false;
                if (!IsOurTorRunning()) continue;
                if (TorBootstrapProgress() >= 100) return true;
            }
            return false;
        }

        private void RunBridgeOptimization(string reason)
        {
            int generation = Thread.VolatileRead(ref _bridgeOptimizeGeneration);
            WriteMonitorLog("BRIDGE-OPTIMIZE start (" + reason + ")");
            try
            {
                List<BridgeCandidate> oldPool = LoadBridgePool();
                if (!IsBridgeOptimizationCurrent(generation)) return;
                List<BridgeCandidate> fresh = new List<BridgeCandidate>();
                int bootstrapProgress = TorBootstrapProgress();
                if (bootstrapProgress >= 100)
                {
                    fresh = FetchMoatCandidates();
                    if (!IsBridgeOptimizationCurrent(generation)) return;
                }
                else
                {
                    WriteMonitorLog("BRIDGE-MOAT skipped: Tor not connected (bootstrap=" + bootstrapProgress + "%)");
                }
                List<BridgeCandidate> merged = BridgePool.Merge(fresh, oldPool, 20);
                if (merged.Count > 0) SaveBridgePool(merged);

                string currentKey = CurrentBridgeKeyFromTorrc();
                string previousLine = FirstBridgeLineFromTorrc();
                List<BridgeCandidate> web = new List<BridgeCandidate>();
                List<BridgeCandidate> other = new List<BridgeCandidate>();
                foreach (BridgeCandidate c in merged)
                {
                    if (c.Type == "webtunnel") web.Add(c); else other.Add(c);
                }
                List<BridgeProbeResult> results = new List<BridgeProbeResult>();
                List<BridgeCandidate> first = TakeCandidates(web.Count > 0 ? web : other, currentKey, 5);
                foreach (BridgeCandidate c in first)
                {
                    if (!IsBridgeOptimizationCurrent(generation)) return;
                    BridgeProbeResult r = ProbeBridge(c, generation);
                    if (!IsBridgeOptimizationCurrent(generation)) return;
                    results.Add(r);
                    WriteMonitorLog("BRIDGE-TEST " + BridgePool.Key(c.Line) + " boot=" + (r.Bootstrapped ? r.BootMs.ToString() : "-") +
                                    "ms speed=" + ((int)(r.Speed / 1024)).ToString() + "KB/s" + (r.Error == null ? "" : " err=" + r.Error));
                }
                BridgeProbeResult best = PickBestProbe(results);
                if (best == null && web.Count > 0 && other.Count > 0)
                {
                    foreach (BridgeCandidate c in TakeCandidates(other, currentKey, 3))
                    {
                        if (!IsBridgeOptimizationCurrent(generation)) return;
                        BridgeProbeResult r = ProbeBridge(c, generation);
                        if (!IsBridgeOptimizationCurrent(generation)) return;
                        results.Add(r);
                        WriteMonitorLog("BRIDGE-TEST " + BridgePool.Key(c.Line) + " boot=" + (r.Bootstrapped ? r.BootMs.ToString() : "-") +
                                        "ms speed=" + ((int)(r.Speed / 1024)).ToString() + "KB/s" + (r.Error == null ? "" : " err=" + r.Error));
                    }
                    best = PickBestProbe(results);
                }
                if (best == null)
                {
                    WriteMonitorLog("BRIDGE-OPTIMIZE no working bridge; keeping current config");
                    return;
                }
                WriteMonitorLog("BRIDGE-BEST " + BridgePool.Key(best.Candidate.Line) + " boot=" + best.BootMs +
                                "ms speed=" + ((int)(best.Speed / 1024)).ToString() + "KB/s");
                if (string.Equals(currentKey, BridgePool.Key(best.Candidate.Line), StringComparison.OrdinalIgnoreCase))
                {
                    WriteMonitorLog("BRIDGE-OPTIMIZE current bridge is the best");
                    return;
                }

                if (!IsBridgeOptimizationCurrent(generation)) return;
                ApplyBridgeChoice(best.Candidate);
                if (!IsBridgeOptimizationCurrent(generation)) return;
                StopTor();
                if (!IsBridgeOptimizationCurrent(generation)) return;
                StartTorIfNeeded();
                bool bootstrapped = WaitForTorBootstrap(22, generation);
                if (!IsBridgeOptimizationCurrent(generation)) return;
                if (bootstrapped)
                {
                    WriteMonitorLog("BRIDGE-SWITCHED to " + BridgePool.Key(best.Candidate.Line));
                    _lastRebuildUtc = DateTime.UtcNow;
                }
                else if (previousLine.Length > 0)
                {
                    WriteMonitorLog("BRIDGE-SWITCH failed to bootstrap; rolling back");
                    ApplyBridgeChoice(new BridgeCandidate(previousLine));
                    StopTor();
                    if (!IsBridgeOptimizationCurrent(generation)) return;
                    StartTorIfNeeded();
                }
            }
            catch (Exception ex)
            {
                WriteMonitorLog("BRIDGE-OPTIMIZE error: " + ex.Message);
            }
            finally
            {
                if (IsBridgeOptimizationCurrent(generation))
                {
                    _lastMonitorSampleUtc = DateTime.MinValue;
                    _lastRateUtc = DateTime.MinValue;
                    _slowTicks = 0;
                    _slowBytes = 0;
                    _lastActivityUtc = DateTime.MinValue;
                    _suppressUntilUtc = DateTime.UtcNow.AddSeconds(20);
                    _bridgeOptimizeTriedThisSession = true;
                    _bridgeOptimizePending = false;
                }
            }
        }

        private void MonitorTick(object state)
        {
            if (!Monitor.TryEnter(_monitorLock)) return;
            try
            {
                if (!_enabled) return;
                CheckListFileChanged();
                DateTime now = DateTime.UtcNow;

                // The ProxyLane helper is a short-lived backend: while selected
                // applications are alive it is kept, and when none are alive it
                // is terminated. Its own tray icon is removed by AppRouting.
                try
                {
                    if (AppRouting.IsProxyLaneHostRunning(_root))
                    {
                        AppRouting.SuppressProxyLaneTray(_root);
                        bool gracePassed = _appsLaunchedAtUtc == DateTime.MinValue ||
                            (now - _appsLaunchedAtUtc).TotalSeconds >= 12.0;
                        if (gracePassed && !AppRouting.AnySelectedAppRunning(AppRouting.Settings.Snapshot()))
                        {
                            AppRouting.StopProxyLaneHost(_root);
                            _appsLaunchedAtUtc = DateTime.MinValue;
                            WriteMonitorLog("ProxyLane stopped: no selected applications are running");
                        }
                    }
                }
                catch { }

                // Pick a working bridge for this country/network on first connect,
                // and re-check the pool whenever a rebuild was requested.
                try
                {
                    int bootstrapProgress = TorBootstrapProgress();
                    if (_bridgeOptimizePending)
                    {
                        string reason = _bridgeOptimizeReason;
                        _bridgeOptimizeReason = "";
                        _bridgeOptimizePending = false;
                        RunBridgeOptimization(reason);
                        return;
                    }
                    if (!_bridgeOptimizeTriedThisSession && now >= _suppressUntilUtc)
                    {
                        if (bootstrapProgress >= 100)
                        {
                            RunBridgeOptimization("startup");
                            return;
                        }
                        if ((now - _enabledAtUtc).TotalSeconds >= BootstrapStallSeconds)
                        {
                            WriteMonitorLog("BRIDGE-STALL bootstrap=" + bootstrapProgress + "% after " +
                                            ((int)(now - _enabledAtUtc).TotalSeconds).ToString() + "s -> trying alternatives");
                            RunBridgeOptimization("bootstrap-stalled");
                            return;
                        }
                    }
                }
                catch { }

                if (now < _suppressUntilUtc) return;

                if (!IsOurTorRunning())
                {
                    bool started = false;
                    try { StartTorIfNeeded(); started = true; } catch { }
                    _lastMonitorSampleUtc = DateTime.MinValue;
                    _slowTicks = 0;
                    _slowBytes = 0;
                    _enabledAtUtc = now;
                    _suppressUntilUtc = now.AddSeconds(20);
                    if (started) WriteMonitorLog("Tor process was missing -> started");
                    return;
                }

                if (!IsPortListening(9150))
                {
                    if (_noListenerSinceUtc == DateTime.MinValue) _noListenerSinceUtc = now;
                    double sinceEnabled = (now - _enabledAtUtc).TotalSeconds;
                    if (sinceEnabled >= 90 && (now - _noListenerSinceUtc).TotalSeconds >= 20)
                    {
                        WriteMonitorLog("SOCKS port missing -> restart Tor");
                        TriggerRebuild("no_socks_port");
                        _noListenerSinceUtc = DateTime.MinValue;
                    }
                    return;
                }
                _noListenerSinceUtc = DateTime.MinValue;

                long total;
                if (!TryReadTorTraffic(out total)) return;

                if (_lastMonitorSampleUtc == DateTime.MinValue)
                {
                    _lastMonitorSampleUtc = now;
                    _lastTrafficTotal = total;
                    return;
                }
                double seconds = (now - _lastMonitorSampleUtc).TotalSeconds;
                long delta = total - _lastTrafficTotal;
                if (delta < 0) delta = 0;
                _lastMonitorSampleUtc = now;
                _lastTrafficTotal = total;
                if (seconds <= 0.1) return;

                double rate = delta / seconds;
                _lastRateBytesPerSec = rate;
                _lastRateUtc = now;

                int active = CountActiveSocksConnections();
                if (active <= 0)
                {
                    _slowTicks = 0;
                    _slowBytes = 0;
                    _lastActivityUtc = DateTime.MinValue;
                    return;
                }
                if (delta >= 4096) _lastActivityUtc = now;
                bool recentlyActive = _lastActivityUtc != DateTime.MinValue &&
                    (now - _lastActivityUtc).TotalSeconds <= 60.0;

                if (recentlyActive && rate < LowSpeedBytesPerSec)
                {
                    if (_slowTicks < 100000) _slowTicks++;
                    _slowBytes += delta;
                    if (_autoRebuild && _slowTicks >= SlowTriggerTicks && _slowBytes >= SlowTriggerBytes)
                    {
                        if ((now - _lastRebuildUtc).TotalSeconds >= RebuildCooldownSeconds)
                        {
                            double probeSpeed;
                            bool fast = ProbeTorIsFast(out probeSpeed);
                            _lastMonitorSampleUtc = DateTime.MinValue;
                            _lastRateUtc = DateTime.MinValue;
                            if (fast)
                            {
                                _slowTicks = 0;
                                _slowBytes = 0;
                                _suppressUntilUtc = now.AddSeconds(180);
                                WriteMonitorLog("probe ok (" + ((int)(probeSpeed / 1024)).ToString() + " KB/s) -> idle, no rebuild");
                            }
                            else
                            {
                                WriteMonitorLog("LOW SPEED rate=" + ((int)(rate / 1024)).ToString() + " KB/s, probe=" +
                                    ((int)(probeSpeed / 1024)).ToString() + " KB/s -> rebuild");
                                TriggerRebuild("low_speed");
                            }
                        }
                    }
                }
                else
                {
                    _slowTicks = 0;
                    _slowBytes = 0;
                }
            }
            catch { }
            finally { Monitor.Exit(_monitorLock); }
        }

        private bool ReadEnabled()
        {
            try
            {
                // On a fresh extraction there is no settings.ini yet: start enabled.
                if (!File.Exists(_settingsFile)) return true;
                foreach (string line in File.ReadAllLines(_settingsFile))
                {
                    if (line.Trim().StartsWith("enabled=", StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Trim().Substring(8).Trim() == "1";
                    }
                }
            }
            catch { }
            return false;
        }

        private void SaveEnabled()
        {
            try { File.WriteAllText(_settingsFile, "enabled=" + (_enabled ? "1" : "0") + Environment.NewLine); }
            catch { }
        }

        private string ReadOriginalAutoConfig()
        {
            try
            {
                if (File.Exists(_originalFile))
                {
                    string s = File.ReadAllText(_originalFile).Trim();
                    if (s.Length > 0) return s;
                }
            }
            catch { }
            return NoneMarker;
        }

        private bool IsOurs(string url)
        {
            return !string.IsNullOrEmpty(url) && url.StartsWith("http://127.0.0.1:" + PacPort + "/", StringComparison.OrdinalIgnoreCase);
        }

        private void SetAutoConfig(bool on)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true))
                {
                    if (key == null) return;
                    if (on)
                    {
                        string url = "http://127.0.0.1:" + PacPort + "/tor-upload.pac?v=" + Guid.NewGuid().ToString("N");
                        key.SetValue("AutoConfigURL", url, RegistryValueKind.String);
                    }
                    else
                    {
                        string cur = key.GetValue("AutoConfigURL") as string;
                        if (IsOurs(cur))
                        {
                            string orig = ReadOriginalAutoConfig();
                            if (orig == NoneMarker) key.DeleteValue("AutoConfigURL", false);
                            else key.SetValue("AutoConfigURL", orig, RegistryValueKind.String);
                        }
                    }
                }
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
            }
            catch { }
        }

        private bool IsOurTorRunning()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("tor"))
                {
                    try
                    {
                        if (string.Equals(p.MainModule.FileName, _torExe, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private const string TorConfigMarker = "# TorProxy config for ";

        private void EnsureTorConfig()
        {
            string currentRoot = _root.Replace('\\', '/');
            if (File.Exists(_torrc))
            {
                try
                {
                    string first = null;
                    using (StreamReader reader = new StreamReader(_torrc))
                        first = reader.ReadLine();
                    if (first != null && first.StartsWith(TorConfigMarker, StringComparison.Ordinal))
                    {
                        string oldRoot = first.Substring(TorConfigMarker.Length).Trim();
                        if (oldRoot.Length > 0 &&
                            !string.Equals(oldRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            string moved = File.ReadAllText(_torrc);
                            moved = moved.Replace(oldRoot, currentRoot);
                            File.WriteAllText(_torrc, moved, new UTF8Encoding(false));
                            WriteMonitorLog("torrc paths updated: " + oldRoot + " -> " + currentRoot);
                        }
                    }
                }
                catch { }
                return;
            }

            string defaultValue = Path.Combine(_root, "torrc.default");
            string example = Path.Combine(_root, "torrc.example");
            string template = File.Exists(defaultValue) ? defaultValue : example;
            if (!File.Exists(template))
                throw new FileNotFoundException("Не найден torrc.default или torrc.example");

            string text = File.ReadAllText(template).Replace("__APP_DIR__", currentRoot);
            text = TorConfigMarker + currentRoot + Environment.NewLine + text;
            File.WriteAllText(_torrc, text, new UTF8Encoding(false));
            WriteMonitorLog("torrc created: " + _torrc);
        }

        private void StartTorIfNeeded()
        {
            if (IsOurTorRunning()) return;
            EnsureTorConfig();
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _torExe;
            psi.Arguments = "-f \"" + _torrc + "\"";
            psi.WorkingDirectory = _torDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }

        private void StopTor()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("tor"))
                {
                    try
                    {
                        if (string.Equals(p.MainModule.FileName, _torExe, StringComparison.OrdinalIgnoreCase)) p.Kill();
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void StartPacServer()
        {
            if (_listening) return;
            TcpListener l = new TcpListener(IPAddress.Loopback, PacPort);
            l.Start();
            _listener = l;
            _listening = true;
            _listenerThread = new Thread(PacLoop);
            _listenerThread.IsBackground = true;
            _listenerThread.Start();
        }

        private void PacLoop()
        {
            while (_listening)
            {
                TcpClient client = null;
                try { client = _listener.AcceptTcpClient(); }
                catch { break; }
                try
                {
                    client.ReceiveTimeout = 2000;
                    client.SendTimeout = 2000;
                    using (NetworkStream ns = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        try { ns.Read(buf, 0, buf.Length); } catch { }
                        byte[] body = Encoding.UTF8.GetBytes(BuildPacScript());
                        string head = "HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nContent-Length: " +
                            body.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
                        byte[] hb = Encoding.ASCII.GetBytes(head);
                        ns.Write(hb, 0, hb.Length);
                        ns.Write(body, 0, body.Length);
                        ns.Flush();
                    }
                }
                catch { }
                try { client.Close(); } catch { }
            }
        }

        private void StopPacServer()
        {
            _listening = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            _listener = null;
        }

        private void EnsureListFile()
        {
            try
            {
                if (!File.Exists(_listFile))
                    File.WriteAllText(_listFile, DefaultListContent, new UTF8Encoding(false));
            }
            catch { }
        }

        private DateTime GetListFileWriteUtc()
        {
            try { return File.GetLastWriteTimeUtc(_listFile); }
            catch { return DateTime.MinValue; }
        }

        private static bool IsValidDomainName(string d)
        {
            if (d.Length == 0 || d.Length > 253) return false;
            if (d.IndexOf('.') <= 0) return false;
            foreach (char c in d)
            {
                if (!(char.IsLetterOrDigit(c) || c == '-' || c == '.')) return false;
            }
            string[] parts = d.Split('.');
            foreach (string p in parts)
            {
                if (p.Length == 0 || p.Length > 63) return false;
                if (p[0] == '-' || p[p.Length - 1] == '-') return false;
            }
            return true;
        }

        private string BuildPacScript()
        {
            List<string> exact = new List<string>();
            List<string> suffixes = new List<string>();
            try
            {
                if (File.Exists(_listFile))
                {
                    foreach (string raw in File.ReadAllLines(_listFile))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        int hash = line.IndexOf('#');
                        if (hash >= 0) line = line.Substring(0, hash).Trim();
                        if (line.Length == 0) continue;
                        bool exactOnly = false;
                        if (line.StartsWith("^")) { exactOnly = true; line = line.Substring(1).Trim(); }
                        if (line.StartsWith("*.")) line = line.Substring(2);
                        if (line.StartsWith(".")) line = line.Substring(1);
                        line = line.ToLowerInvariant();
                        if (line.EndsWith(".")) line = line.Substring(0, line.Length - 1);
                        if (!IsValidDomainName(line)) continue;
                        exact.Add(line);
                        if (!exactOnly) suffixes.Add("." + line);
                    }
                }
            }
            catch { }

            StringBuilder sb = new StringBuilder();
            sb.Append("function FindProxyForURL(url, host) {\n");
            sb.Append("  host = host.toLowerCase();\n");
            if (exact.Count == 0)
            {
                sb.Append("  return \"DIRECT\";\n");
            }
            else
            {
                sb.Append("  if (");
                for (int i = 0; i < exact.Count; i++)
                {
                    if (i > 0) sb.Append(" || ");
                    sb.Append("host === \"").Append(exact[i]).Append("\"");
                }
                foreach (string suffix in suffixes)
                {
                    sb.Append(" || dnsDomainIs(host, \"").Append(suffix).Append("\")");
                }
                sb.Append(") return \"SOCKS5 127.0.0.1:9150\";\n");
                sb.Append("  return \"DIRECT\";\n");
            }
            sb.Append("}\n");
            return sb.ToString();
        }

        private void CheckListFileChanged()
        {
            DateTime m = GetListFileWriteUtc();
            if (m == _listFileLastWriteUtc) return;
            _listFileLastWriteUtc = m;
            if (!File.Exists(_listFile))
            {
                EnsureListFile();
                _listFileLastWriteUtc = GetListFileWriteUtc();
            }
            if (_enabled) SetAutoConfig(true);
            WriteMonitorLog("list-general.txt changed -> PAC updated");
        }

        private void Enable()
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                Interlocked.Increment(ref _bridgeOptimizeGeneration);
                _enabledAtUtc = now;
                _suppressUntilUtc = now.AddSeconds(20);
                _lastMonitorSampleUtc = DateTime.MinValue;
                _slowTicks = 0;
                _slowBytes = 0;
                _lastActivityUtc = DateTime.MinValue;
                _noListenerSinceUtc = DateTime.MinValue;
                _lastRateBytesPerSec = 0;
                _lastRateUtc = DateTime.MinValue;
                StartTorIfNeeded();
                StartPacServer();
                SetAutoConfig(true);
                _enabled = true;
                _bridgeOptimizeTriedThisSession = false;
                _bridgeOptimizePending = false;
                SaveEnabled();
                if (_monitorTimer != null) _monitorTimer.Change(MonitorTickMs, MonitorTickMs);
                WriteMonitorLog("ENABLED; " + GetZapretStatusSummary());
                UpdateUi();
                NotifySettingsState();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось включить Tor-маршрут:\n\n" + ex.Message,
                    "TorProxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Disable()
        {
            Interlocked.Increment(ref _bridgeOptimizeGeneration);
            _bridgeOptimizePending = false;
            SetAutoConfig(false);
            _appsLaunchedAtUtc = DateTime.MinValue;
            AppRouting.StopProxyLaneHost(_root);
            StopTor();
            StopPacServer();
            _slowTicks = 0;
            _slowBytes = 0;
            _lastActivityUtc = DateTime.MinValue;
            _lastMonitorSampleUtc = DateTime.MinValue;
            _lastRateBytesPerSec = 0;
            _lastRateUtc = DateTime.MinValue;
            _enabled = false;
            if (_monitorTimer != null) _monitorTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            SaveEnabled();
            UpdateUi();
            NotifySettingsState();
        }

        private void CleanupDisabledState()
        {
            bool changed = false;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
                {
                    if (key != null && IsOurs(key.GetValue("AutoConfigURL") as string)) changed = true;
                }
            }
            catch { }
            if (changed) SetAutoConfig(false);
            AppRouting.StopProxyLaneHost(_root);
            StopTor();
            StopPacServer();
        }

        private bool StartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    if (key == null) return false;
                    string v = key.GetValue(RunValueName) as string;
                    return v != null && v.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        private void MigrateLegacyStartup()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    string old = key.GetValue(LegacyRunValueName) as string;
                    if (string.IsNullOrEmpty(old)) return;
                    key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\" --autostart", RegistryValueKind.String);
                    key.DeleteValue(LegacyRunValueName, false);
                }
            }
            catch { }
        }

        private void SetStartup(bool on)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    if (on) key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\" --autostart", RegistryValueKind.String);
                    else key.DeleteValue(RunValueName, false);
                }
            }
            catch { }
        }

        private void RemoveStartup()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key != null)
                    {
                        key.DeleteValue(RunValueName, false);
                        key.DeleteValue(LegacyRunValueName, false);
                    }
                }
            }
            catch { }
            try
            {
                string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                string lnk = Path.Combine(startup, "TorProxy.lnk");
                string legacyLnk = Path.Combine(startup, "TorUploadProxy.lnk");
                if (File.Exists(lnk)) File.Delete(lnk);
                if (File.Exists(legacyLnk)) File.Delete(legacyLnk);
            }
            catch { }
        }

        private void UpdateUi()
        {
            try
            {
                _statusItem.Text = _enabled ? "Статус: включён" : "Статус: выключен";
                _toggleItem.Text = _enabled ? "Выключить" : "Включить";
                _startupItem.Checked = StartupEnabled();
                _autoRebuildItem.Checked = _autoRebuild;
                _rebuildNowItem.Enabled = _enabled;
                _tray.Icon = _enabled ? _iconOn : _iconOff;
                _tray.Text = _enabled ? "TorProxy: включён" : "TorProxy: выключен";
            }
            catch { }
        }

        // Read-only check: the app never starts, stops or reconfigures the zapret service.
        private static string GetZapretStatusSummary()
        {
            try
            {
                using (ServiceController sc = new ServiceController("zapret"))
                {
                    if (sc.Status == ServiceControllerStatus.Running) return "Zapret: работает (не изменяется)";
                    if (sc.Status == ServiceControllerStatus.Stopped) return "Zapret: остановлен (не изменяется)";
                    return "Zapret: " + sc.Status.ToString();
                }
            }
            catch (InvalidOperationException)
            {
                return "Zapret: служба не найдена";
            }
            catch
            {
                return "Zapret: статус недоступен";
            }
        }

        private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            UpdateUi();
        }

        public bool RouteEnabled { get { return _enabled; } }
        internal string AppRoot { get { return _root; } }
        internal bool FirstRun { get; private set; }

        private void OnSettingsClick(object sender, EventArgs e)
        {
            ShowSettings();
        }

        internal void ShowSettings()
        {
            try
            {
                if (_settingsForm == null || _settingsForm.IsDisposed)
                {
                    _settingsForm = new SettingsForm(this, _root);
                    _settingsForm.FormClosed += delegate { _settingsForm = null; };
                }
                _settingsForm.Show();
                _settingsForm.WindowState = FormWindowState.Normal;
                _settingsForm.BringToFront();
                _settingsForm.Activate();
                _settingsForm.RefreshStatus();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось открыть настройки:\n\n" + ex.Message,
                    "TorProxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void NotifySettingsState()
        {
            try
            {
                if (_settingsForm != null && !_settingsForm.IsDisposed && _settingsForm.Visible)
                    _settingsForm.RefreshStatus();
            }
            catch { }
        }

        public string RestartSelectedApps()
        {
            List<string> selected = AppRouting.Settings.Snapshot();
            if (selected.Count == 0)
            {
                string empty = "Сначала отметь приложения в настройках.";
                SetSettingsStatus(empty, false);
                return empty;
            }
            if (!_enabled)
            {
                string off = "Сначала включи Tor-маршрут в трее — сейчас он выключен.";
                SetSettingsStatus(off, false);
                return off;
            }

            bool running = AppRouting.AnySelectedAppRunning(selected);
            if (running)
            {
                DialogResult answer = MessageBox.Show(
                    _settingsForm,
                    "Перезапустить выбранные приложения через Tor?\n\nЗапущенные экземпляры будут закрыты. Несохранённые данные могут потеряться.",
                    "TorProxy",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                {
                    const string cancelled = "Перезапуск отменён.";
                    SetSettingsStatus(cancelled, false);
                    return cancelled;
                }
            }

            int closed = 0;
            try
            {
                closed = AppRouting.StopSelectedApplications(_root, selected);
            }
            catch (Exception ex)
            {
                WriteMonitorLog("APP-RESTART stop error: " + ex.Message);
            }
            if (closed > 0) Thread.Sleep(450);

            List<string> launched = new List<string>();
            List<string> failed = new List<string>();
            foreach (string path in selected)
            {
                string name = AppRouting.FriendlyName(path);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    failed.Add(name);
                    continue;
                }
                try
                {
                    AppRouting.LaunchThroughTor(_root, path);
                    launched.Add(name);
                    WriteMonitorLog("APP-RESTART via Tor: " + path);
                }
                catch (Exception ex)
                {
                    failed.Add(name);
                    WriteMonitorLog("APP-RESTART failed: " + path + " : " + ex.Message);
                }
            }
            _appsLaunchedAtUtc = DateTime.UtcNow;
            if (launched.Count > 0) AppRouting.SuppressProxyLaneTray(_root);

            string msg;
            if (launched.Count > 0)
                msg = "Перезапущено через Tor: " + string.Join(", ", launched.ToArray());
            else
                msg = "Приложения не перезапущены.";
            if (failed.Count > 0) msg += ". Не удалось: " + string.Join(", ", failed.ToArray());
            SetSettingsStatus(msg, launched.Count > 0);
            return msg;
        }

        private void SetSettingsStatus(string text, bool success)
        {
            try
            {
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SetStatus(text, success);
            }
            catch { }
        }

        private void OnToggleClick(object sender, EventArgs e)
        {
            if (_enabled) Disable();
            else Enable();
            try { _tray.ShowBalloonTip(1500, "TorProxy", _enabled ? "Включён" : "Выключен", ToolTipIcon.Info); }
            catch { }
        }

        private void OnStartupClick(object sender, EventArgs e)
        {
            SetStartup(!StartupEnabled());
            UpdateUi();
        }

        private void OnAutoRebuildClick(object sender, EventArgs e)
        {
            _autoRebuild = !_autoRebuild;
            SaveAutoRebuild();
            _slowTicks = 0;
            _slowBytes = 0;
            UpdateUi();
        }

        private void OnRebuildNowClick(object sender, EventArgs e)
        {
            if (!_enabled) return;
            TriggerRebuild("manual");
            try { _tray.ShowBalloonTip(1500, "TorProxy", "Цепь Tor пересобрана", ToolTipIcon.Info); }
            catch { }
        }

        private void OnOpenListFileClick(object sender, EventArgs e)
        {
            try
            {
                EnsureListFile();
                Process.Start("notepad.exe", "\"" + _listFile + "\"");
            }
            catch { }
        }

        private void OnExitClick(object sender, EventArgs e)
        {
            if (_enabled) Disable();
            _tray.Visible = false;
            ExitThread();
        }

        private void OnRemoveClick(object sender, EventArgs e)
        {
            DialogResult r = MessageBox.Show(
                "Удалить приложение, остановить Tor и восстановить настройки прокси?",
                "TorProxy", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            if (_enabled) Disable();
            RemoveStartup();
            _tray.Visible = false;
            try { StartUninstaller(); } catch { }
            ExitThread();
        }

        private void StartUninstaller()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "toruploadproxy-uninstall-" + Guid.NewGuid().ToString("N") + ".cmd");
            string script =
                "@echo off\r\n" +
                "ping 127.0.0.1 -n 4 >nul\r\n" +
                "for /L %%i in (1,1,20) do (\r\n" +
                "  if not exist \"" + _root + "\" goto done\r\n" +
                "  rmdir /s /q \"" + _root + "\" >nul 2>nul\r\n" +
                "  ping 127.0.0.1 -n 2 >nul\r\n" +
                ")\r\n" +
                ":done\r\n" +
                "del /f /q \"%~f0\" >nul 2>nul\r\n";
            File.WriteAllText(tmp, script, Encoding.Default);
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + tmp + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }

        protected override void ExitThreadCore()
        {
            try { _appsLaunchedAtUtc = DateTime.MinValue; } catch { }
            try { AppRouting.StopProxyLaneHost(_root); } catch { }
            try
            {
                if (_settingsForm != null)
                {
                    _settingsForm.Close();
                    _settingsForm = null;
                }
            }
            catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            base.ExitThreadCore();
        }
    }
}
