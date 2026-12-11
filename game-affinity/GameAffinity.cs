// GameAffinity: when a game from the NVIDIA app's list is running, pin it to the 3D V-Cache CCD and move
// listed background processes (WSL, browsers, Claude, dev tools...) to the other CCD. Restores everything
// when the game exits. Shows a small draggable status widget (right-click for menu).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class Native
{
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetProcessAffinityMask(IntPtr h, out UIntPtr proc, out UIntPtr sys);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetProcessAffinityMask(IntPtr h, UIntPtr mask);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetLogicalProcessorInformationEx(int rel, IntPtr buf, ref int len);
    [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
    public const uint QUERY_LIMITED = 0x1000, SET_INFO = 0x0200;

    public static bool TryGetAffinity(int pid, out ulong mask)
    {
        mask = 0;
        IntPtr h = OpenProcess(QUERY_LIMITED, false, pid);
        if (h == IntPtr.Zero) return false;
        try { UIntPtr p, s; if (!GetProcessAffinityMask(h, out p, out s)) return false; mask = p.ToUInt64(); return mask != 0; }
        finally { CloseHandle(h); }
    }

    public static bool TrySetAffinity(int pid, ulong mask)
    {
        IntPtr h = OpenProcess(SET_INFO | QUERY_LIMITED, false, pid);
        if (h == IntPtr.Zero) return false;
        try { return SetProcessAffinityMask(h, new UIntPtr(mask)); }
        finally { CloseHandle(h); }
    }

    public static string GetPath(int pid)
    {
        IntPtr h = OpenProcess(QUERY_LIMITED, false, pid);
        if (h == IntPtr.Zero) return null;
        try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null; }
        finally { CloseHandle(h); }
    }

    // Finds the CCD with the bigger L3 (3D V-Cache) and the other CCD(s), as logical-processor masks.
    public static void DetectCcds(out ulong cache, out ulong other, out bool detected)
    {
        cache = 0xFFFF; other = 0xFFFF0000; detected = false;
        int len = 0;
        GetLogicalProcessorInformationEx(2, IntPtr.Zero, ref len);
        if (len <= 0) return;
        IntPtr buf = Marshal.AllocHGlobal(len);
        try
        {
            if (!GetLogicalProcessorInformationEx(2, buf, ref len)) return;
            var l3 = new List<KeyValuePair<uint, ulong>>();
            int off = 0;
            while (off < len)
            {
                int rel = Marshal.ReadInt32(buf, off), size = Marshal.ReadInt32(buf, off + 4);
                if (size <= 0) break;
                if (rel == 2 && Marshal.ReadByte(buf, off + 8) == 3)
                    l3.Add(new KeyValuePair<uint, ulong>((uint)Marshal.ReadInt32(buf, off + 12), (ulong)Marshal.ReadInt64(buf, off + 40)));
                off += size;
            }
            if (l3.Count < 2) return;
            uint biggest = l3.Max(x => x.Key);
            if (l3.All(x => x.Key == biggest)) return; // symmetric CCDs: no V-Cache asymmetry
            cache = 0; other = 0;
            foreach (var x in l3) { if (x.Key == biggest) cache |= x.Value; else other |= x.Value; }
            detected = true;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}

class CpuSampler
{
    readonly int n = Environment.ProcessorCount;
    readonly long[] prevIdle, prevTotal;
    public readonly double[] Load;
    public CpuSampler() { prevIdle = new long[n]; prevTotal = new long[n]; Load = new double[n]; Sample(); }

    public void Sample()
    {
        int sz = 48 * n, ret;
        IntPtr b = Marshal.AllocHGlobal(sz);
        try
        {
            if (Native.NtQuerySystemInformation(8, b, sz, out ret) != 0) return;
            for (int i = 0; i < n; i++)
            {
                long idle = Marshal.ReadInt64(b, i * 48), kern = Marshal.ReadInt64(b, i * 48 + 8), user = Marshal.ReadInt64(b, i * 48 + 16);
                long tot = kern + user, di = idle - prevIdle[i], dt = tot - prevTotal[i];
                Load[i] = dt > 0 ? Math.Max(0, Math.Min(1, 1.0 - (double)di / dt)) : 0;
                prevIdle[i] = idle; prevTotal[i] = tot;
            }
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    public double Avg(ulong mask)
    {
        double s = 0; int c = 0;
        for (int i = 0; i < n && i < 64; i++) if (((mask >> i) & 1) != 0) { s += Load[i]; c++; }
        return c > 0 ? s / c : 0;
    }
}

class GameDef { public string Name, Path, Exe; }

class Engine
{
    public readonly string Dir, ConfigPath, LogPath;
    static readonly string NvidiaPath = Environment.ExpandEnvironmentVariables(
        @"%LOCALAPPDATA%\NVIDIA Corporation\NVIDIA App\NvBackend\ApplicationStorage.json");

    public ulong CacheMask, OtherMask;
    public bool CcdsDetected, IsAdmin;
    public List<GameDef> Games = new List<GameDef>();
    Dictionary<string, List<GameDef>> gamesByExe = new Dictionary<string, List<GameDef>>(StringComparer.OrdinalIgnoreCase);
    HashSet<string> background = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public bool Active, GamePinned;
    public string ActiveGame = "", LastEvent = "";
    public int Moved, Failed;
    readonly Dictionary<int, ulong> original = new Dictionary<int, ulong>();
    readonly HashSet<int> attempted = new HashSet<int>();
    DateTime cfgStamp, nvStamp;

    public Engine()
    {
        Dir = AppDomain.CurrentDomain.BaseDirectory;
        ConfigPath = Path.Combine(Dir, "config.json");
        LogPath = Path.Combine(Dir, "log.txt");
        IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        Native.DetectCcds(out CacheMask, out OtherMask, out CcdsDetected);
        if (!File.Exists(ConfigPath)) File.WriteAllText(ConfigPath, DefaultConfig);
        Log(string.Format("Started (admin={0}). V-Cache mask 0x{1:X}, other 0x{2:X}{3}", IsAdmin, CacheMask, OtherMask, CcdsDetected ? "" : " (fallback, not detected)"));
        ReloadIfChanged();
    }

    public void Log(string msg)
    {
        try
        {
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1000000) File.Delete(LogPath);
            File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss  ") + msg + Environment.NewLine);
        }
        catch { }
    }

    static IEnumerable<string> Strings(object o)
    {
        var e = o as IEnumerable;
        if (e == null || o is string) yield break;
        foreach (var x in e) if (x is string) yield return (string)x;
    }

    void ReloadIfChanged()
    {
        DateTime c = File.Exists(ConfigPath) ? File.GetLastWriteTimeUtc(ConfigPath) : DateTime.MinValue;
        DateTime nv = File.Exists(NvidiaPath) ? File.GetLastWriteTimeUtc(NvidiaPath) : DateTime.MinValue;
        if (c == cfgStamp && nv == nvStamp) return;
        cfgStamp = c; nvStamp = nv;
        var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extra = new List<string>();
        var bg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var cfg = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(ConfigPath));
            object v;
            if (cfg.TryGetValue("excludeNvidiaApps", out v)) foreach (var s in Strings(v)) exclude.Add(s);
            if (cfg.TryGetValue("extraGames", out v)) foreach (var s in Strings(v)) extra.Add(s);
            if (cfg.TryGetValue("backgroundProcesses", out v)) foreach (var s in Strings(v)) bg.Add(s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s.Substring(0, s.Length - 4) : s);
        }
        catch (Exception ex) { Log("Config error: " + ex.Message); }

        var games = new List<GameDef>();
        try
        {
            if (File.Exists(NvidiaPath))
            {
                var root = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(NvidiaPath));
                object apps;
                if (root.TryGetValue("Applications", out apps))
                    foreach (var item in (IEnumerable)apps)
                    {
                        var d = item as Dictionary<string, object>; object a;
                        if (d == null || !d.TryGetValue("Application", out a)) continue;
                        var app = a as Dictionary<string, object>; if (app == null) continue;
                        object nameObj, imgs;
                        string name = app.TryGetValue("DisplayName", out nameObj) ? nameObj as string : null;
                        if (name == null || exclude.Contains(name)) continue;
                        if (app.TryGetValue("ImageFiles", out imgs))
                            foreach (var p in Strings(imgs))
                                games.Add(new GameDef { Name = name, Path = p, Exe = Path.GetFileNameWithoutExtension(p) });
                    }
            }
        }
        catch (Exception ex) { Log("NVIDIA list error: " + ex.Message); }

        foreach (var e in extra)
        {
            bool isPath = e.Contains("\\");
            string exe = Path.GetFileNameWithoutExtension(e);
            games.Add(new GameDef { Name = exe, Path = isPath ? e : null, Exe = exe });
        }

        Games = games;
        gamesByExe = new Dictionary<string, List<GameDef>>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in games)
        {
            List<GameDef> l;
            if (!gamesByExe.TryGetValue(g.Exe, out l)) gamesByExe[g.Exe] = l = new List<GameDef>();
            l.Add(g);
        }
        background = bg;
        Log(string.Format("Loaded {0} game executables ({1} games), {2} background process names",
            games.Count, games.Select(g => g.Name).Distinct().Count(), bg.Count));
    }

    public int GameCount { get { return Games.Select(g => g.Name).Distinct().Count(); } }

    public void Tick()
    {
        ReloadIfChanged();
        Process[] procs = Process.GetProcesses();
        try
        {
            var gamePids = new List<KeyValuePair<int, GameDef>>();
            foreach (var p in procs)
            {
                List<GameDef> defs;
                if (!gamesByExe.TryGetValue(p.ProcessName, out defs)) continue;
                string path = null; bool gotPath = false;
                foreach (var d in defs)
                {
                    if (d.Path != null)
                    {
                        if (!gotPath) { path = Native.GetPath(p.Id); gotPath = true; }
                        if (path == null || !string.Equals(path, d.Path, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    gamePids.Add(new KeyValuePair<int, GameDef>(p.Id, d));
                    break;
                }
            }

            if (gamePids.Count > 0)
            {
                if (!Active)
                {
                    Active = true; Moved = 0; Failed = 0; GamePinned = false;
                    Log("Game mode ON: " + gamePids[0].Value.Name);
                }
                ActiveGame = gamePids[0].Value.Name;
                var gameSet = new HashSet<int>(gamePids.Select(x => x.Key));
                foreach (var g in gamePids)
                {
                    if (!attempted.Add(g.Key)) continue;
                    if (Apply(g.Key, CacheMask, g.Value.Exe)) GamePinned = true;
                }
                foreach (var p in procs)
                {
                    if (gameSet.Contains(p.Id) || p.Id == Process.GetCurrentProcess().Id || !background.Contains(p.ProcessName)) continue;
                    if (!attempted.Add(p.Id)) continue;
                    if (Apply(p.Id, OtherMask, p.ProcessName)) Moved++; else Failed++;
                }
            }
            else if (Active)
            {
                Restore();
            }
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    bool Apply(int pid, ulong mask, string name)
    {
        ulong orig;
        if (!Native.TryGetAffinity(pid, out orig) || !Native.TrySetAffinity(pid, mask))
        {
            Log(string.Format("  could not set {0} ({1}): error {2}", name, pid, Marshal.GetLastWin32Error()));
            return false;
        }
        original[pid] = orig;
        return true;
    }

    public void Restore()
    {
        if (!Active && original.Count == 0) return;
        int n = 0;
        foreach (var kv in original) if (Native.TrySetAffinity(kv.Key, kv.Value)) n++;
        original.Clear(); attempted.Clear();
        Active = false;
        LastEvent = string.Format("Restored {0} processes at {1:HH:mm}", n, DateTime.Now);
        Log("Game mode OFF. " + LastEvent);
    }

    const string DefaultConfig = @"{
  ""_comment"": ""Games come from the NVIDIA app's list automatically. Saved changes here are picked up within a few seconds."",

  ""excludeNvidiaApps"": [""VLC media player"", ""Ollama"", ""LM Studio"", ""Discord""],

  ""extraGames"": [],

  ""backgroundProcesses"": [
    ""vmmemWSL"", ""vmmem"", ""wsl"", ""wslhost"", ""wslrelay"", ""wslservice"",
    ""com.docker.backend"", ""Docker Desktop"",
    ""claude"", ""node"", ""python"", ""pythonw"", ""uv"",
    ""ollama"", ""ollama app"", ""ollama_llama_server"", ""LM Studio"", ""lms"",
    ""Code"", ""pycharm64"", ""idea64"", ""studio64"", ""java"", ""git"",
    ""msedge"", ""chrome"", ""firefox"", ""msedgewebview2"",
    ""Discord"", ""steamwebhelper"", ""OneDrive"", ""Obsidian"", ""Roon"", ""RoonAppliance"",
    ""makemkvcon64"", ""ffmpeg"", ""HandBrake""
  ]
}
";
}

class Widget : Form
{
    readonly Engine eng = new Engine();
    readonly CpuSampler cpu = new CpuSampler();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly string posFile;

    static readonly Color Bg = Color.FromArgb(24, 24, 27), Text1 = Color.FromArgb(236, 236, 240), Text2 = Color.FromArgb(150, 150, 160),
        Green = Color.FromArgb(74, 222, 128), Amber = Color.FromArgb(251, 191, 36), Track = Color.FromArgb(52, 52, 58),
        CacheBar = Color.FromArgb(96, 165, 250), OtherBar = Color.FromArgb(167, 139, 250);
    readonly Font fTitle = new Font("Segoe UI Semibold", 17, GraphicsUnit.Pixel);
    readonly Font fBody = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
    readonly Font fSmall = new Font("Segoe UI", 12, GraphicsUnit.Pixel);

    public Widget()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(340, 176);
        BackColor = Bg;
        DoubleBuffered = true;
        Text = "GameAffinity";
        posFile = Path.Combine(eng.Dir, "widget.pos");
        Location = LoadPos();
        using (var path = Rounded(new Rectangle(0, 0, Width, Height), 12)) Region = new Region(path);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open config", null, (s, e) => Process.Start("notepad.exe", "\"" + eng.ConfigPath + "\""));
        menu.Items.Add("Open log", null, (s, e) => Process.Start("notepad.exe", "\"" + eng.LogPath + "\""));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit (restores affinities)", null, (s, e) => Close());
        ContextMenuStrip = menu;

        MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) { Native.ReleaseCapture(); Native.SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); } };
        ResizeEnd += (s, e) => SavePos();
        Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => eng.Restore();

        timer.Interval = 1500;
        timer.Tick += (s, e) => { SafeTick(); cpu.Sample(); Invalidate(); };
        SafeTick();
        timer.Start();
    }

    void SafeTick() { try { eng.Tick(); } catch (Exception ex) { eng.Log("Error: " + ex); } }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; } // tool window: no Alt+Tab
    }

    protected override void OnFormClosing(FormClosingEventArgs e) { timer.Stop(); eng.Restore(); base.OnFormClosing(e); }

    Point LoadPos()
    {
        try
        {
            var parts = File.ReadAllText(posFile).Split(',');
            var p = new Point(int.Parse(parts[0]), int.Parse(parts[1]));
            if (Screen.AllScreens.Any(s => s.WorkingArea.Contains(p.X + 20, p.Y + 20))) return p;
        }
        catch { }
        var side = Screen.AllScreens.Where(s => !s.Primary).OrderBy(s => s.Bounds.X).FirstOrDefault() ?? Screen.PrimaryScreen;
        return new Point(side.WorkingArea.Right - Width - 24, side.WorkingArea.Top + 24);
    }

    void SavePos() { try { File.WriteAllText(posFile, Location.X + "," + Location.Y); } catch { } }

    static GraphicsPath Rounded(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        int x = 16, y = 12, w = Width - 32;

        using (var b = new SolidBrush(eng.Active ? Green : Text2)) g.FillEllipse(b, x, y + 6, 10, 10);
        using (var b = new SolidBrush(Text1)) g.DrawString(eng.Active ? "Game mode" : "Idle", fTitle, b, x + 16, y);
        using (var b = new SolidBrush(Text2))
        {
            string right = eng.IsAdmin ? "" : "not elevated";
            var sz = g.MeasureString(right, fSmall);
            g.DrawString(right, fSmall, b, Width - 16 - sz.Width, y + 4);
        }
        y += 26;

        string line2;
        Color c2 = Text2;
        if (eng.Active)
        {
            line2 = eng.ActiveGame + (eng.GamePinned ? "  ·  pinned to V-Cache" : "  ·  couldn't pin");
            if (!eng.GamePinned) c2 = Amber;
        }
        else line2 = "Watching " + eng.GameCount + " games from the NVIDIA app";
        using (var b = new SolidBrush(c2)) g.DrawString(Ellipsize(g, line2, fBody, w), fBody, b, x, y);
        y += 30;

        DrawRow(g, x, y, w, "V-Cache CCD", eng.Active ? "game" : "", cpu.Avg(eng.CacheMask), CacheBar); y += 40;
        DrawRow(g, x, y, w, "Other CCD", eng.Active ? eng.Moved + " processes moved" : "", cpu.Avg(eng.OtherMask), OtherBar); y += 38;

        string foot; Color fc = Text2;
        if (eng.Active && eng.Failed > 0) { foot = eng.Failed + " couldn't be moved (see log)"; fc = Amber; }
        else foot = eng.LastEvent;
        using (var b = new SolidBrush(fc)) g.DrawString(foot, fSmall, b, x, y);
    }

    void DrawRow(Graphics g, int x, int y, int w, string label, string note, double load, Color bar)
    {
        using (var b1 = new SolidBrush(Text1)) g.DrawString(label, fBody, b1, x, y);
        if (note != "")
        {
            var lsz = g.MeasureString(label, fBody);
            using (var b2 = new SolidBrush(Text2)) g.DrawString("·  " + note, fSmall, b2, x + lsz.Width + 2, y + 2);
        }
        string pct = Math.Round(load * 100) + "%";
        var psz = g.MeasureString(pct, fBody);
        using (var b1 = new SolidBrush(Text1)) g.DrawString(pct, fBody, b1, x + w - psz.Width, y);
        int by = y + 22;
        using (var t = new SolidBrush(Track)) g.FillRectangle(t, x, by, w, 6);
        using (var f = new SolidBrush(bar)) g.FillRectangle(f, x, by, (int)(w * load), 6);
    }

    static string Ellipsize(Graphics g, string s, Font f, int w)
    {
        if (g.MeasureString(s, f).Width <= w) return s;
        while (s.Length > 1 && g.MeasureString(s + "…", f).Width > w) s = s.Substring(0, s.Length - 1);
        return s + "…";
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        bool isNew;
        using (new Mutex(true, "Local\\GameAffinity", out isNew))
        {
            if (!isNew) return;
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.Run(new Widget());
        }
    }
}
