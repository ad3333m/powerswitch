using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

// Lets the PowerSwitch iPhone app put this PC to sleep or shut it down. Turning it on is the phone's job (Wake-on-LAN).
static class Power
{
    [DllImport("powrprof.dll")] static extern bool SetSuspendState(bool hibernate, bool force, bool disableWakeEvent);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string system, string name, out long luid);
    [DllImport("advapi32.dll")] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int len, IntPtr prev, IntPtr retLen);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct TokenPrivileges { public int Count; public long Luid; public int Attributes; }

    // SetSuspendState needs SeShutdownPrivilege, which every user has but which starts disabled.
    static void EnableShutdownPrivilege()
    {
        IntPtr token;
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x28 /* ADJUST_PRIVILEGES | QUERY */, out token)) return;
        var tp = new TokenPrivileges { Count = 1, Attributes = 2 /* SE_PRIVILEGE_ENABLED */ };
        if (LookupPrivilegeValue(null, "SeShutdownPrivilege", out tp.Luid)) AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        CloseHandle(token);
    }

    public static void Sleep() { EnableShutdownPrivilege(); SetSuspendState(false, false, false); }

    public static void ShutDown() { Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false }); }
}

class Request
{
    public string Method = "", Path = "";
    public byte[] Body = new byte[0];
    public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public string Header(string name) { string v; return Headers.TryGetValue(name, out v) ? v : ""; }
}

delegate int Handler(Request request, out string reply);

// Tiny HTTP server: GET /ping, POST /sleep, POST /shutdown for the phone, POST /crash and GET /crash/<id> for the
// CrashDoc Switch overlay. Every request needs the pairing code in an X-Key header.
static class Server
{
    public const int Port = 47823;
    const int MaxBody = 8 << 20;

    public static void Start(Handler handle)
    {
        var listener = new TcpListener(IPAddress.Any, Port);
        listener.Start();
        new Thread(delegate()
        {
            while (true)
            {
                var client = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(delegate { Serve(client, handle); });
            }
        }) { IsBackground = true }.Start();
    }

    // %TEMP%\PowerSwitch-net.log: who reached the helper, for "can't find the PC" problems. Restarts when it passes 256 KB.
    static readonly string LogPath = Path.Combine(Path.GetTempPath(), "PowerSwitch-net.log");
    static void Log(string line)
    {
        try
        {
            lock (LogPath)
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256 * 1024) File.Delete(LogPath);
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss ") + line + "\r\n");
            }
        }
        catch (IOException) { }
    }

    // CrashDoc finds this PC by broadcasting "crashdoc?" to UDP 47823; the reply's sender address is the PC.
    public static void StartDiscovery()
    {
        var udp = new UdpClient(Port);
        byte[] reply = Encoding.ASCII.GetBytes("crashdoc!");
        new Thread(delegate()
        {
            while (true)
            {
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    string got = Encoding.ASCII.GetString(udp.Receive(ref from));
                    Log("udp from " + from + ": " + got);
                    if (got == "crashdoc?") udp.Send(reply, reply.Length, from);
                }
                catch (SocketException) { }
            }
        }) { IsBackground = true }.Start();
    }

    static void Serve(TcpClient client, Handler handle)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                stream.ReadTimeout = 5000;
                var r = new Request();
                string[] lines = ReadHead(stream).Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] first = lines[0].Split(' ');
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0) r.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }

                int status, length;
                string reply = null;
                int.TryParse(r.Header("Content-Length"), out length);
                if (first.Length < 2) status = 400;
                else if (length < 0 || length > MaxBody) status = 413;
                else
                {
                    r.Method = first[0];
                    r.Path = first[1];
                    Log("tcp from " + client.Client.RemoteEndPoint + ": " + r.Method + " " + r.Path);
                    r.Body = ReadExactly(stream, length);
                    status = handle(r, out reply);
                }

                string reason = status == 200 ? "ok" : status == 202 ? "working" : status == 401 ? "wrong code" : status == 404 ? "not found" : "error";
                byte[] body = Encoding.UTF8.GetBytes(reply ?? reason);
                byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
                stream.Write(head, 0, head.Length);
                stream.Write(body, 0, body.Length);
            }
        }
        catch (Exception) { } // a bad request must never take the tray app down
    }

    // Request line + headers, up to the blank line. Byte by byte so the body stays in the stream.
    static string ReadHead(Stream s)
    {
        var head = new StringBuilder();
        while (head.Length < 16384)
        {
            int b = s.ReadByte();
            if (b < 0) break;
            head.Append((char)b);
            if (head.Length >= 4 && head[head.Length - 1] == '\n' && head.ToString(head.Length - 4, 4) == "\r\n\r\n") break;
        }
        return head.ToString().TrimEnd();
    }

    static byte[] ReadExactly(Stream s, int length)
    {
        var buf = new byte[length];
        for (int got = 0, n; got < length; got += n)
            if ((n = s.Read(buf, got, length - got)) <= 0) throw new IOException("body cut short");
        return buf;
    }
}

// CrashDoc: the Switch overlay posts a crash report, some console context and a screenshot. Claude Code (claude -p,
// no tools) diagnoses it; the answer goes back to the overlay (GET /crash/<id>) and to Telegram.
// Everything is kept in Claude Work\switch-crashes\<id>\.
static class Crashes
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Root = Path.Combine(Home, @"Claude Work\switch-crashes");
    static readonly Dictionary<string, string> jobs = new Dictionary<string, string>(); // id -> null while working, the answer, or "!error"

    public static int Handle(Request r, out string reply)
    {
        reply = null;
        if (r.Method == "GET" && r.Path.StartsWith("/crash/")) return Poll(r.Path.Substring(7), out reply);
        if (r.Method != "POST" || r.Path != "/crash") return 404;

        // Body = report bytes + context text + JPEG, sized by X-Parts: "report,context,jpeg".
        int[] parts;
        try { parts = r.Header("X-Parts").Split(',').Select(int.Parse).ToArray(); }
        catch (FormatException) { parts = new int[0]; }
        if (parts.Length != 3 || parts.Any(p => p < 0) || parts.Sum() != r.Body.Length) { reply = "bad X-Parts"; return 400; }
        byte[] report = r.Body.Take(parts[0]).ToArray();
        string context = Encoding.UTF8.GetString(r.Body, parts[0], parts[1]);
        byte[] jpeg = r.Body.Skip(parts[0] + parts[1]).ToArray();

        string tid = new string(r.Header("X-Title").Where(Uri.IsHexDigit).Take(16).ToArray()).ToUpperInvariant();
        string kind = r.Header("X-Kind");
        string name = Uri.UnescapeDataString(r.Header("X-Name"));
        string file = new string(Uri.UnescapeDataString(r.Header("X-File")).Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.').ToArray()).TrimStart('.');
        if (file == "") file = "report.txt";
        if (name == "") name = tid;

        string id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + tid, dir = Path.Combine(Root, id);
        for (int n = 2; Directory.Exists(dir); n++) dir = Path.Combine(Root, id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + tid + "_" + n);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, file), report);
        File.WriteAllText(Path.Combine(dir, "context.txt"), context);
        if (jpeg.Length > 0) File.WriteAllBytes(Path.Combine(dir, "screen.jpg"), jpeg);

        lock (jobs) jobs[id] = null;
        string reportText = kind == "fatalbin" ? HexDump(report) : Encoding.UTF8.GetString(report);
        string picture = jpeg.Length == 0 ? null : r.Header("X-Shot") == "crash"
            ? "The picture is the program's last frame, saved by Atmosphère's creport at the moment it crashed."
            : "The picture is the screen when the overlay was opened after the crash. It may show the error message, or just the HOME menu.";
        string prompt = Prompt(kind, tid, name, file, context, reportText, picture);
        new Thread(delegate() { Run(id, dir, name, prompt, jpeg); }) { IsBackground = true }.Start();
        reply = id;
        return 200;
    }

    static int Poll(string id, out string reply)
    {
        reply = null;
        if (id == "" || !id.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')) return 404;
        string state;
        bool known;
        lock (jobs) known = jobs.TryGetValue(id, out state);
        if (!known)
        {
            // Helper restarted since: the answer file is still there.
            string saved = Path.Combine(Root, id, "answer.txt");
            if (!File.Exists(saved)) return 404;
            reply = File.ReadAllText(saved);
            return 200;
        }
        if (state == null) return 202;
        if (state.StartsWith("!")) { reply = state.Substring(1); return 500; }
        reply = state;
        return 200;
    }

    static void Run(string id, string dir, string name, string prompt, byte[] jpeg)
    {
        string answer;
        try
        {
            answer = AskClaude(dir, prompt, jpeg);
            File.WriteAllText(Path.Combine(dir, "answer.txt"), answer);
            lock (jobs) jobs[id] = answer;
        }
        catch (Exception e)
        {
            answer = "Claude couldn't answer: " + e.Message;
            lock (jobs) jobs[id] = "!" + e.Message;
        }
        Telegram("Switch crash: " + name + "\n\n" + answer + "\n\nswitch-crashes\\" + id);
    }

    static string Prompt(string kind, string tid, string name, string file, string context, string report, string picture)
    {
        string what = kind == "crash" ? "Atmosphère creport crash report (a program crashed and was closed)"
            : kind == "fatal" ? "Atmosphère fatal report (the console hit a fatal error)"
            : "Atmosphère fatal_errors context, binary AFE2 shown as hex. Layout, little-endian: u32 magic 'AFE2' @0, u32 error_desc @4 "
              + "(0xFFE = std::abort), u64 program_id @8, u64 gprs[32] @16 (x29=fp, x30=lr, x31=sp), u64 pc @272, u64 module_base @280, "
              + "u32 pstate/afsr0/afsr1/esr @288..300, u64 far @304, u64 report_identifier @312, u64 stack_trace_size @320, "
              + "u64 stack_dump_size @328, u64 stack_trace[32] @336, u8 stack_dump[256] @592, u8 tls[256] @848";
        if (report.Length > 150000) report = report.Substring(0, 150000) + "\n[cut]";
        return "A program on a modded Nintendo Switch just crashed. Work out why and what to do about it.\n"
            + "Your reply is shown on a small Switch overlay, about 40 characters per line: plain text only, no markdown, no tables, at most 900 characters.\n"
            + "First line: the most likely cause, in one sentence. Then the fix, as short numbered steps. If a mod, plugin or sysmodule is to blame, "
            + "name it (match the PC/LR and backtrace addresses against the module list). If the report isn't enough to tell, say so plainly.\n\n"
            + "Program: " + name + " (" + tid + ")\nReport: " + file + " - " + what + "\n"
            + (picture == null ? "" : picture + "\n")
            + "\n--- console context ---\n" + context + "\n\n--- report ---\n" + report;
    }

    static string HexDump(byte[] b)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < b.Length; i += 16)
        {
            sb.Append(i.ToString("X4")).Append(": ");
            for (int j = i; j < i + 16 && j < b.Length; j++) sb.Append(b[j].ToString("X2")).Append(' ');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // claude -p with no tools: the report goes in, plain text comes out. The picture rides along as an image block.
    static string AskClaude(string dir, string prompt, byte[] jpeg)
    {
        var content = new List<object> { new Dictionary<string, object> { { "type", "text" }, { "text", prompt } } };
        if (jpeg.Length > 0)
            content.Add(new Dictionary<string, object> { { "type", "image" }, { "source", new Dictionary<string, object> {
                { "type", "base64" }, { "media_type", "image/jpeg" }, { "data", Convert.ToBase64String(jpeg) } } } });
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        string message = json.Serialize(new Dictionary<string, object> { { "type", "user" },
            { "message", new Dictionary<string, object> { { "role", "user" }, { "content", content } } } });

        string exe = Path.Combine(Home, @".local\bin\claude.exe");
        if (!File.Exists(exe)) exe = "claude";
        var psi = new ProcessStartInfo(exe, "-p --input-format stream-json --output-format stream-json --verbose --tools \"\" "
            + "--strict-mcp-config --setting-sources \"\" --no-session-persistence --model sonnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using (var p = Process.Start(psi))
        using (new System.Threading.Timer(delegate { try { p.Kill(); } catch (Exception) { } }, null, 300000, Timeout.Infinite))
        {
            var errors = p.StandardError.ReadToEndAsync();
            byte[] input = new UTF8Encoding(false).GetBytes(message + "\n");
            p.StandardInput.BaseStream.Write(input, 0, input.Length);
            p.StandardInput.Close();

            string result = null, line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (!line.StartsWith("{")) continue;
                var obj = json.Deserialize<Dictionary<string, object>>(line);
                object type, text;
                if (obj.TryGetValue("type", out type) && (type as string) == "result" && obj.TryGetValue("result", out text)) result = text as string;
            }
            p.WaitForExit(10000);
            if (string.IsNullOrEmpty(result))
            {
                string err = errors.Wait(2000) ? errors.Result.Trim() : "";
                throw new Exception(err == "" ? "no answer (exit " + (p.HasExited ? p.ExitCode.ToString() : "timeout") + ")" : err.Split('\n').Last().Trim());
            }
            return result.Trim();
        }
    }

    // Same bot as ~\.claude\notify.ps1. Skipped quietly if it isn't set up.
    static void Telegram(string text)
    {
        try
        {
            string dir = Path.Combine(Home, ".claude"), tokenFile = Path.Combine(dir, "telegram.txt"), chatFile = Path.Combine(dir, "telegram-chat.txt");
            if (!File.Exists(tokenFile) || !File.Exists(chatFile)) return;
            string token = File.ReadLines(tokenFile).First().Trim(), chat = File.ReadLines(chatFile).First().Trim();
            if (text.Length > 4000) text = text.Substring(0, 4000);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var web = new WebClient())
                web.UploadValues("https://api.telegram.org/bot" + token + "/sendMessage",
                    new System.Collections.Specialized.NameValueCollection { { "chat_id", chat }, { "text", text } });
        }
        catch (Exception) { }
    }
}

class MainForm : Form
{
    const string SettingsKey = @"Software\PowerSwitch", RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly Color Bg = Color.FromArgb(24, 24, 27), Card = Color.FromArgb(39, 39, 42),
        Accent = Color.FromArgb(16, 185, 129), Fg = Color.FromArgb(244, 244, 245), Dim = Color.FromArgb(161, 161, 170);

    readonly string code;
    NotifyIcon tray;
    TextBox ipBox, macBox;
    bool quitting, startHidden;

    public MainForm(bool hidden)
    {
        startHidden = hidden;
        code = LoadOrCreateCode();

        Text = "PowerSwitch";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg;
        Font = new Font("Segoe UI", 10f);
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 318);

        Controls.Add(new Label { Text = "PowerSwitch", ForeColor = Fg, Font = new Font("Segoe UI Semibold", 13f), Location = new Point(20, 14), AutoSize = true });
        Controls.Add(new Label { Text = "Type these into PowerSwitch on your iPhone.", ForeColor = Dim, Location = new Point(20, 44), AutoSize = true });
        ipBox = Field("PC address", 76);
        macBox = Field("MAC address", 126);
        Field("Pairing code", 176).Text = code;
        Controls.Add(new Label
        {
            Text = "Over Wi-Fi the phone can wake this PC from Sleep. Waking it after Shut Down needs an Ethernet cable.",
            ForeColor = Dim, Location = new Point(20, 228), Size = new Size(380, 40)
        });

        var startup = new CheckBox { Text = "Start with Windows", ForeColor = Fg, Location = new Point(20, 280), AutoSize = true, Checked = StartsWithWindows(), TabStop = false };
        startup.CheckedChanged += delegate { SetStartWithWindows(startup.Checked); };
        Controls.Add(startup);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, delegate { ShowWindow(); });
        menu.Items.Add("Exit", null, delegate { quitting = true; Close(); });
        tray = new NotifyIcon { Icon = Icon, Text = "PowerSwitch", ContextMenuStrip = menu, Visible = true };
        tray.MouseDoubleClick += delegate { ShowWindow(); };

        RefreshAddress();
        NetworkChange.NetworkAddressChanged += delegate { BeginInvoke((Action)RefreshAddress); };
    }

    TextBox Field(string label, int y)
    {
        Controls.Add(new Label { Text = label, ForeColor = Dim, Location = new Point(20, y + 12), AutoSize = true });
        var box = new TextBox
        {
            ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Card, ForeColor = Fg,
            Font = new Font("Consolas", 13f), Location = new Point(140, y + 8), Width = 260, TabStop = false
        };
        Controls.Add(new Panel { BackColor = Card, Location = new Point(130, y), Size = new Size(270, 40) });
        Controls.Add(box);
        box.BringToFront();
        return box;
    }

    // The Wi-Fi or Ethernet adapter that has the default gateway (skips VPN tunnels like NordLynx).
    void RefreshAddress()
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.OperationalStatus == OperationalStatus.Up &&
            (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) &&
            n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork) &&
            !n.Description.ToLower().Contains("virtual"));
        if (nic == null) { ipBox.Text = "not connected"; macBox.Text = ""; return; }
        var ip = nic.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
        ipBox.Text = ip == null ? "" : ip.Address.ToString();
        macBox.Text = string.Join(":", nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
    }

    // ---- pairing code ----

    static string LoadOrCreateCode()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
        {
            var existing = k.GetValue("Code") as string;
            if (!string.IsNullOrEmpty(existing)) return existing;
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 32 symbols, no 0/O or 1/I
            var bytes = new byte[10];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            string code = new string(bytes.Select(b => alphabet[b % 32]).ToArray());
            k.SetValue("Code", code);
            SetStartWithWindows(true); // first run: it only helps if it is running
            return code;
        }
    }

    static bool SameCode(string a, string b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= char.ToUpperInvariant(a[i]) ^ b[i];
        return diff == 0;
    }

    // Runs on a server thread; the actual sleep/shutdown waits a moment so the reply reaches the phone first.
    int OnRequest(Request r, out string reply)
    {
        reply = null;
        string path = r.Path;
        bool crash = path == "/crash" || path.StartsWith("/crash/");
        if (path != "/ping" && path != "/sleep" && path != "/shutdown" && !crash) return 404;
        if (!SameCode(r.Header("X-Key"), code)) return 401;
        if (crash) return Crashes.Handle(r, out reply);
        if (path == "/sleep") Later(Power.Sleep);
        if (path == "/shutdown") Later(Power.ShutDown);
        return 200;
    }

    void Later(Action act)
    {
        BeginInvoke((Action)delegate
        {
            var t = new System.Windows.Forms.Timer { Interval = 800 };
            t.Tick += delegate { t.Dispose(); act(); };
            t.Start();
        });
    }

    // ---- start with Windows ----

    static bool StartsWithWindows()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue("PowerSwitch") != null;
    }

    static void SetStartWithWindows(bool on)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            if (on) k.SetValue("PowerSwitch", "\"" + Application.ExecutablePath + "\" /tray");
            else k.DeleteValue("PowerSwitch", false);
    }

    // ---- window / tray ----

    protected override void SetVisibleCore(bool value)
    {
        if (!IsHandleCreated)
        {
            CreateHandle();
            try { Server.Start(OnRequest); }
            catch (SocketException)
            {
                MessageBox.Show("Port " + Server.Port + " is already in use, so the iPhone app can't reach this PC.", "PowerSwitch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            try { Server.StartDiscovery(); }
            catch (SocketException) { } // CrashDoc can still use the IP in its config.ini
            if (startHidden) value = false;
        }
        base.SetVisibleCore(value);
    }

    void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
        tray.Visible = false;
        base.OnFormClosing(e);
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        bool fresh;
        using (new Mutex(true, "PowerSwitch.SingleInstance", out fresh))
        {
            if (!fresh) return;
            Application.EnableVisualStyles();
            Application.Run(new MainForm(args.Contains("/tray")));
        }
    }
}
