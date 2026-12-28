using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace OltLauncher
{
    public class OltEntry
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Host { get; set; }
        public int Port { get; set; }
        public string Protocol { get; set; }      // SSH, TELNET, AUTO, WEB
        public string User { get; set; }
        public string ProtectedPass { get; set; } // Base64 DPAPI (CurrentUser)
        public string HostKey { get; set; }       // SHA256:...
        public bool InBandAuth { get; set; }      // e.g. Softel GCOM SSH
        public string Url { get; set; }           // For WEB OLTs
        public string Note { get; set; }
        public string Group { get; set; }
    }

    public class SavedCommand
    {
        public string Group { get; set; }   // ALL, ZTE, SOFTEL, or specific OLT Name/Host
        public string Label { get; set; }
        public string Command { get; set; }
    }

    internal class InputHistoryEngine
    {
        private readonly List<string> _history = new List<string>();
        private readonly StringBuilder _line = new StringBuilder();
        private readonly List<byte> _escBuf = new List<byte>();
        private int _cursor = 0;
        private int _histIdx = -1;
        private string _draft = "";
        private string _prefix = "";
        private bool _inEsc = false;
        private bool _lastWasCr = false;
        private readonly OltEntry _entry;
        private readonly string _commandsPath;
        public bool Enabled { get; set; }
        public int LoadedCount { get; private set; }
        public Action<string> OnStatusChange { get; set; }

        public InputHistoryEngine(OltEntry entry, string commandsPath)
        {
            _entry = entry;
            _commandsPath = commandsPath;
            Enabled = true;
            Reload();
        }

        public void Reload()
        {
            var fresh = new List<string>();
            try
            {
                if (File.Exists(_commandsPath))
                {
                    string json = File.ReadAllText(_commandsPath, Encoding.UTF8);
                    var ser = new JavaScriptSerializer();
                    var items = ser.Deserialize<List<SavedCommand>>(json);
                    if (items != null)
                    {
                        string nameUp = (_entry.Name ?? "").ToUpperInvariant();
                        string noteUp = (_entry.Note ?? "").ToUpperInvariant();
                        string groupUp = (_entry.Group ?? "").ToUpperInvariant();
                        string host = (_entry.Host ?? "").Trim();
                        bool isSoftel = nameUp.Contains("SOFTEL") || noteUp.Contains("SOFTEL") || groupUp.Contains("SOFTEL");
                        bool isTitan = !isSoftel && (
                            nameUp.Contains("TITAN") ||
                            noteUp.Contains("TITAN") ||
                            groupUp.Contains("TITAN"));
                        bool isZteC300 = !isSoftel && !isTitan;

                        foreach (var it in items)
                        {
                            if (it == null || string.IsNullOrWhiteSpace(it.Command)) continue;
                            string g = (it.Group ?? "ALL").Trim();
                            bool match =
                                g.Equals("ALL", StringComparison.OrdinalIgnoreCase) ||
                                (isSoftel && g.Equals("SOFTEL", StringComparison.OrdinalIgnoreCase)) ||
                                (isTitan && (g.Equals("TITAN", StringComparison.OrdinalIgnoreCase) || g.Equals("ZTE", StringComparison.OrdinalIgnoreCase))) ||
                                (isZteC300 && (g.Equals("ZTE_C300", StringComparison.OrdinalIgnoreCase) || g.Equals("ZTE", StringComparison.OrdinalIgnoreCase))) ||
                                g.Equals(_entry.Name, StringComparison.OrdinalIgnoreCase) ||
                                g.Equals(host, StringComparison.OrdinalIgnoreCase);
                            if (match && !fresh.Contains(it.Command))
                                fresh.Add(it.Command);
                        }
                    }
                }
            }
            catch { }

            // Preserve any commands typed during this session at the top, followed by saved commands
            foreach (var c in fresh)
            {
                if (!_history.Contains(c)) _history.Add(c);
            }
            LoadedCount = fresh.Count;
        }

        public void ResetLine()
        {
            _line.Clear();
            _cursor = 0;
            _histIdx = -1;
            _draft = "";
            _prefix = "";
        }

        private void RecordExecuted(string cmd)
        {
            cmd = (cmd ?? "").Trim();
            if (cmd.Length == 0) return;
            _history.RemoveAll(x => string.Equals(x, cmd, StringComparison.Ordinal));
            _history.Insert(0, cmd);
            if (_history.Count > 100) _history.RemoveRange(100, _history.Count - 100);
        }

        private void EmitReplaceLine(List<byte> outBytes, string newText)
        {
            // Move cursor to end of current line if in middle
            if (_cursor < _line.Length)
            {
                int rightSteps = _line.Length - _cursor;
                for (int k = 0; k < rightSteps; k++)
                {
                    outBytes.Add(0x1B); outBytes.Add((byte)'['); outBytes.Add((byte)'C');
                }
            }
            // Erase current line using Backspace (0x08), verified across ZTE C300/TITAN/Telnet & Softel
            for (int k = 0; k < _line.Length; k++)
                outBytes.Add(0x08);

            if (!string.IsNullOrEmpty(newText))
            {
                byte[] nb = Encoding.ASCII.GetBytes(newText);
                outBytes.AddRange(nb);
            }
            _line.Clear();
            if (!string.IsNullOrEmpty(newText)) _line.Append(newText);
            _cursor = _line.Length;
        }

        private int FindMatchIndex(int startIdx, int step, string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                int idx = startIdx + step;
                if (idx >= 0 && idx < _history.Count) return idx;
                return -1;
            }
            for (int i = startIdx + step; i >= 0 && i < _history.Count; i += step)
            {
                if (_history[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        private void HandleUpArrow(List<byte> outBytes)
        {
            if (!Enabled || _history.Count == 0)
            {
                outBytes.Add(0x1B); outBytes.Add((byte)'['); outBytes.Add((byte)'A');
                return;
            }
            if (_histIdx == -1)
            {
                _draft = _line.ToString();
                _prefix = _draft;
            }
            int next = FindMatchIndex(_histIdx, +1, _prefix);
            if (next < 0 && !string.IsNullOrEmpty(_prefix) && _histIdx == -1)
            {
                // No prefix match -> fall back to full saved command cycle
                _prefix = "";
                next = FindMatchIndex(-1, +1, "");
            }
            if (next >= 0)
            {
                _histIdx = next;
                EmitReplaceLine(outBytes, _history[_histIdx]);
            }
        }

        private void HandleDownArrow(List<byte> outBytes)
        {
            if (!Enabled || _histIdx < 0)
            {
                outBytes.Add(0x1B); outBytes.Add((byte)'['); outBytes.Add((byte)'B');
                return;
            }
            int prev = FindMatchIndex(_histIdx, -1, _prefix);
            if (prev >= 0)
            {
                _histIdx = prev;
                EmitReplaceLine(outBytes, _history[_histIdx]);
            }
            else
            {
                _histIdx = -1;
                EmitReplaceLine(outBytes, _draft);
            }
        }

        public byte[] ProcessBytes(byte[] data, int count, bool isTelnet)
        {
            var outBytes = new List<byte>(count + 32);
            for (int i = 0; i < count; i++)
            {
                byte b = data[i];

                if (_inEsc)
                {
                    _escBuf.Add(b);
                    if (_escBuf.Count == 2 && b != (byte)'[' && b != (byte)'O')
                    {
                        outBytes.AddRange(_escBuf);
                        _escBuf.Clear(); _inEsc = false;
                        continue;
                    }
                    // Complete CSI (\x1b[...<letter/~>) or SS3 (\x1bO<letter>)
                    bool done = false;
                    if (_escBuf.Count >= 3)
                    {
                        if (_escBuf[1] == (byte)'O') done = true;
                        else if (_escBuf[1] == (byte)'[' && ((b >= 0x40 && b <= 0x7E))) done = true;
                        else if (_escBuf.Count > 12) done = true;
                    }
                    if (!done) continue;

                    string seq = Encoding.ASCII.GetString(_escBuf.ToArray());
                    _escBuf.Clear();
                    _inEsc = false;

                    if (seq == "\x1b[A" || seq == "\x1bOA")
                    {
                        HandleUpArrow(outBytes);
                    }
                    else if (seq == "\x1b[B" || seq == "\x1bOB")
                    {
                        HandleDownArrow(outBytes);
                    }
                    else if (seq == "\x1b[D" || seq == "\x1bOD")
                    {
                        if (_cursor > 0) _cursor--;
                        outBytes.AddRange(Encoding.ASCII.GetBytes(seq));
                    }
                    else if (seq == "\x1b[C" || seq == "\x1bOC")
                    {
                        if (_cursor < _line.Length) _cursor++;
                        outBytes.AddRange(Encoding.ASCII.GetBytes(seq));
                    }
                    else if (seq == "\x1b[H" || seq == "\x1bOH")
                    {
                        _cursor = 0;
                        outBytes.AddRange(Encoding.ASCII.GetBytes(seq));
                    }
                    else if (seq == "\x1b[F" || seq == "\x1bOF")
                    {
                        _cursor = _line.Length;
                        outBytes.AddRange(Encoding.ASCII.GetBytes(seq));
                    }
                    else if (seq == "\x1b[3~")
                    {
                        if (_cursor < _line.Length) _line.Remove(_cursor, 1);
                        _histIdx = -1;
                        outBytes.AddRange(Encoding.ASCII.GetBytes(seq));
                    }
                    else if (seq == "\x1bOQ" || seq == "\x1b[12~") // F2: toggle Up-Arrow saved history
                    {
                        Enabled = !Enabled;
                        if (OnStatusChange != null) OnStatusChange(Enabled ? "Historial Flecha ↑: ON" : "Historial Flecha ↑: OFF (nativo OLT)");
                    }
                    else if (seq == "\x1b[15~") // F5: hot-reload config\commands.json
                    {
                        Reload();
                        if (OnStatusChange != null) OnStatusChange("Comandos recargados (" + LoadedCount + ")");
                    }
                    else
                    {
                        outBytes.AddRange(Encoding.ASCII.GetBytes(seq));
                    }
                    continue;
                }

                if (b == 0x1B)
                {
                    _inEsc = true;
                    _escBuf.Clear();
                    _escBuf.Add(0x1B);
                    _lastWasCr = false;
                    continue;
                }

                if (b == 0x0A && _lastWasCr && isTelnet)
                {
                    _lastWasCr = false;
                    continue; // collapse CR+LF on Telnet pastes
                }
                _lastWasCr = (b == 0x0D);

                if (b == 0x0D)
                {
                    RecordExecuted(_line.ToString());
                    ResetLine();
                    outBytes.Add(0x0D);
                    if (isTelnet) outBytes.Add(0x00); // RFC 854 CR-NUL
                }
                else if (b == 0x08 || b == 0x7F)
                {
                    if (_cursor > 0)
                    {
                        _line.Remove(_cursor - 1, 1);
                        _cursor--;
                    }
                    _histIdx = -1;
                    outBytes.Add(0x08);
                }
                else if (b == 0x03 || b == 0x1A || b == 0x15) // Ctrl+C, Ctrl+Z, Ctrl+U
                {
                    ResetLine();
                    outBytes.Add(b);
                }
                else if (b == 0x09) // Tab (native OLT completion)
                {
                    outBytes.Add(b);
                }
                else if (b >= 0x20 && b <= 0x7E)
                {
                    _line.Insert(_cursor, (char)b);
                    _cursor++;
                    _histIdx = -1;
                    outBytes.Add(b);
                }
                else
                {
                    outBytes.Add(b);
                }
            }
            return outBytes.ToArray();
        }
    }

    internal static class NativeConsole
    {
        public const int STD_INPUT_HANDLE = -10;
        public const int STD_OUTPUT_HANDLE = -11;

        public const uint ENABLE_PROCESSED_INPUT = 0x0001;
        public const uint ENABLE_LINE_INPUT = 0x0002;
        public const uint ENABLE_ECHO_INPUT = 0x0004;
        public const uint ENABLE_QUICK_EDIT_MODE = 0x0040;
        public const uint ENABLE_EXTENDED_FLAGS = 0x0080;
        public const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;

        public const uint ENABLE_PROCESSED_OUTPUT = 0x0001;
        public const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);
    }

    class Program
    {
        private const string PlinkPath = @"C:\Program Files\PuTTY\plink.exe";
        private const string PuttyProfileName = "OLT_FAST_NOC";
        private const int CliKeepaliveIdleSeconds = 25; // ZTE VTY drops at 60s -> send silent 0x00 every 25s (2x safety margin)

        private static string BaseDir;
        private static string ConfigPath;
        private static string CommandsPath;

        static int Main(string[] args)
        {
            var utf8NoBom = new UTF8Encoding(false);
            Console.OutputEncoding = utf8NoBom;
            Console.InputEncoding = utf8NoBom;

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            BaseDir = Directory.GetParent(exeDir.TrimEnd('\\')).FullName;
            ConfigPath = Path.Combine(BaseDir, "config", "olts.json");
            CommandsPath = Path.Combine(BaseDir, "config", "commands.json");

            EnsurePuttyProfile();

            if (args.Length == 0 || args[0].Equals("menu", StringComparison.OrdinalIgnoreCase))
            {
                RunInteractiveMenu();
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            if (cmd == "connect" && args.Length >= 2)
            {
                var entry = FindOlt(args[1]);
                if (entry == null)
                {
                    WriteColor(ConsoleColor.Red, "[ERROR] No se encontró la OLT: " + args[1] + "\n");
                    PauseKey();
                    return 1;
                }
                return ConnectInteractiveLoop(entry);
            }
            if (cmd == "test" && args.Length >= 2)
            {
                var entry = FindOlt(args[1]);
                if (entry == null)
                {
                    Console.WriteLine("TEST_FAIL: OLT not found: " + args[1]);
                    return 1;
                }
                int holdSec = (args.Length >= 3) ? int.Parse(args[2]) : 0;
                return RunSelfTest(entry, holdSec, false);
            }
            if (cmd == "test-up" && args.Length >= 2)
            {
                var entry = FindOlt(args[1]);
                if (entry == null)
                {
                    Console.WriteLine("TEST_FAIL: OLT not found: " + args[1]);
                    return 1;
                }
                return RunSelfTest(entry, 0, true);
            }
            if (cmd == "status")
            {
                RunQuickStatus();
                return 0;
            }
            if (cmd == "encrypt" && args.Length >= 2)
            {
                Console.WriteLine(ProtectString(args[1]));
                return 0;
            }

            Console.WriteLine("Uso: olt-connect.exe [menu | connect <id|host> | status | test <id|host> [holdSec]]");
            return 1;
        }

        private static List<OltEntry> LoadOlts()
        {
            if (!File.Exists(ConfigPath))
                throw new FileNotFoundException("No se encontró el archivo de configuración: " + ConfigPath);
            string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            var ser = new JavaScriptSerializer();
            return ser.Deserialize<List<OltEntry>>(json);
        }

        private static OltEntry FindOlt(string query)
        {
            var list = LoadOlts();
            int num;
            if (int.TryParse(query, out num))
            {
                foreach (var o in list) if (o.Id == num) return o;
            }
            foreach (var o in list)
            {
                if (string.Equals(o.Host, query, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(o.Name, query, StringComparison.OrdinalIgnoreCase))
                    return o;
            }
            foreach (var o in list)
            {
                if (o.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    o.Host.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    return o;
            }
            return null;
        }

        public static string ProtectString(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] data = Encoding.UTF8.GetBytes(plain);
            byte[] enc = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        private static string UnprotectString(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return "";
            byte[] enc = Convert.FromBase64String(b64);
            byte[] data = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }

        private static void EnsurePuttyProfile()
        {
            try
            {
                string keyPath = @"Software\SimonTatham\PuTTY\Sessions\" + PuttyProfileName;
                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key == null) return;
                    // ecdh first (TITAN <1s), then dh-group1-sha1 (ZTE C300/C320 ~2-3s & SOFTEL ~2s), avoiding 17s group16-sha512!
                    key.SetValue("KEX", "ecdh,dh-group1-sha1,dh-group14-sha1,dh-gex-sha1,dh-group16-sha512,ntru-curve25519,WARN", RegistryValueKind.String);
                    key.SetValue("Cipher", "aes,aesgcm,chacha20,3des,blowfish,WARN,des,arcfour", RegistryValueKind.String);
                    key.SetValue("HostKey", "ed25519,ecdsa,rsa,dsa,ed448,WARN", RegistryValueKind.String);
                    key.SetValue("PingInterval", 0, RegistryValueKind.DWord);
                    key.SetValue("PingIntervalSecs", 20, RegistryValueKind.DWord);
                    key.SetValue("TCPKeepalives", 1, RegistryValueKind.DWord);
                    key.SetValue("AgentFwd", 0, RegistryValueKind.DWord);
                    key.SetValue("X11Forward", 0, RegistryValueKind.DWord);
                    key.SetValue("Compression", 0, RegistryValueKind.DWord);
                    key.SetValue("TryAgent", 0, RegistryValueKind.DWord);
                    key.SetValue("TryGSSAPIAuth", 0, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        private static void RunInteractiveMenu()
        {
            Console.Title = "NOC OLT Launcher — Acceso Rápido Anti-Desconexión";
            try { Console.WindowWidth = Math.Max(Console.WindowWidth, 108); Console.WindowHeight = Math.Max(Console.WindowHeight, 34); } catch { }

            var list = LoadOlts();
            while (true)
            {
                Console.Clear();
                WriteColor(ConsoleColor.Cyan, "====================================================================================================\n");
                WriteColor(ConsoleColor.White, "   NOC OLT LAUNCHER  |  Fast Auto-Login (0.4-3s) + Anti-60s ZTE Keepalive\n");
                WriteColor(ConsoleColor.Cyan, "====================================================================================================\n");
                Console.WriteLine("  #   OLT                              Host / IP                     Proto   Notes");
                WriteColor(ConsoleColor.DarkGray, "  --- -------------------------------- ----------------------------- ------- -----------------------\n");

                string lastGroup = null;
                foreach (var o in list)
                {
                    string grp = string.IsNullOrWhiteSpace(o.Group) ? "REGION_A" : o.Group.ToUpperInvariant();
                    if (grp != lastGroup)
                    {
                        lastGroup = grp;
                        ConsoleColor gc = (grp == "REGION_B") ? ConsoleColor.Red : ConsoleColor.Cyan;
                        WriteColor(gc, string.Format("  --- [ {0} ] ------------------------------------------------------------------------------------\n", grp));
                    }
                    ConsoleColor c = ConsoleColor.Gray;
                    if (o.Protocol == "SSH") c = ConsoleColor.Green;
                    else if (o.Protocol == "TELNET") c = ConsoleColor.Yellow;
                    else if (o.Protocol == "WEB") c = ConsoleColor.Cyan;
                    else if (o.Protocol == "AUTO") c = ConsoleColor.DarkYellow;

                    Console.Write("  ");
                    WriteColor(ConsoleColor.White, o.Id.ToString("00"));
                    Console.Write("  ");
                    Console.Write(o.Name.PadRight(32));
                    Console.Write(" ");
                    string dest = (o.Protocol == "WEB" && !string.IsNullOrEmpty(o.Url)) ? o.Host + (o.Port != 80 ? ":" + o.Port : "") : o.Host;
                    Console.Write(dest.PadRight(29));
                    Console.Write(" ");
                    WriteColor(c, o.Protocol.PadRight(7));
                    Console.Write(" ");
                    WriteColor(ConsoleColor.DarkGray, (o.Note ?? "") + "\n");
                }

                WriteColor(ConsoleColor.Cyan, "----------------------------------------------------------------------------------------------------\n");
                WriteColor(ConsoleColor.White, "  Escribe el número (1-21) o parte del nombre/IP para abrir en nueva ventana.\n");
                WriteColor(ConsoleColor.DarkGray, "  Comandos: [status] probar todas en vivo  |  [q] salir\n");
                WriteColor(ConsoleColor.Cyan, "====================================================================================================\n");
                Console.Write("  > ");

                string input = (Console.ReadLine() ?? "").Trim();
                if (string.IsNullOrEmpty(input)) continue;
                if (input.Equals("q", StringComparison.OrdinalIgnoreCase) || input.Equals("exit", StringComparison.OrdinalIgnoreCase))
                    break;
                if (input.Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    RunQuickStatus();
                    PauseKey();
                    continue;
                }

                var entry = FindOlt(input);
                if (entry == null)
                {
                    WriteColor(ConsoleColor.Red, "  [!] No coincide ninguna OLT con: " + input + "\n");
                    Thread.Sleep(1100);
                    continue;
                }

                if (entry.Protocol.Equals("WEB", StringComparison.OrdinalIgnoreCase))
                {
                    LaunchWebOlt(entry, false);
                    Thread.Sleep(1400);
                }
                else
                {
                    string selfExe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    var psi = new ProcessStartInfo
                    {
                        FileName = selfExe,
                        Arguments = "connect " + entry.Id,
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                    WriteColor(ConsoleColor.Green, "  [OK] Abriendo ventana para " + entry.Name + " (" + entry.Host + ")...\n");
                    Thread.Sleep(600);
                }
            }
        }

        private static void RunQuickStatus()
        {
            var list = LoadOlts();
            Console.WriteLine();
            WriteColor(ConsoleColor.Cyan, "Probando las " + list.Count + " OLTs en paralelo (ping + puerto)...\n\n");
            var results = new string[list.Count];
            var colors = new ConsoleColor[list.Count];
            var handles = new ManualResetEvent[list.Count];

            for (int i = 0; i < list.Count; i++)
            {
                int idx = i;
                handles[idx] = new ManualResetEvent(false);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var o = list[idx];
                    try
                    {
                        string pingStr = "TIMEOUT";
                        try
                        {
                            using (var ping = new Ping())
                            {
                                var reply = ping.Send(o.Host, 1200);
                                if (reply != null && reply.Status == IPStatus.Success)
                                    pingStr = reply.RoundtripTime + "ms";
                            }
                        }
                        catch { }

                        int testPort = o.Port > 0 ? o.Port : (o.Protocol == "TELNET" ? 23 : (o.Protocol == "WEB" ? 80 : 22));
                        bool portOpen = TestTcpPort(o.Host, testPort, 1800);
                        if (!portOpen && o.Protocol == "AUTO")
                        {
                            if (TestTcpPort(o.Host, 23, 1500)) { testPort = 23; portOpen = true; }
                        }

                        if (portOpen)
                        {
                            results[idx] = string.Format("  {0:00}  {1,-30} {2,-15} {3,-6}  ONLINE   (Ping: {4,-6} | Puerto {5} OK)", o.Id, o.Name, o.Host, o.Protocol, pingStr, testPort);
                            colors[idx] = ConsoleColor.Green;
                        }
                        else
                        {
                            results[idx] = string.Format("  {0:00}  {1,-30} {2,-15} {3,-6}  OFFLINE  (Ping: {4,-6} | Puerto {5} sin resp.)", o.Id, o.Name, o.Host, o.Protocol, pingStr, testPort);
                            colors[idx] = ConsoleColor.Red;
                        }
                    }
                    finally
                    {
                        handles[idx].Set();
                    }
                });
            }

            foreach (var h in handles) h.WaitOne(5000);
            for (int i = 0; i < list.Count; i++)
                WriteColor(colors[i], results[i] + "\n");
            Console.WriteLine();
        }

        private static bool TestTcpPort(string host, int port, int timeoutMs)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(host, port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(timeoutMs, false) && c.Connected)
                    {
                        c.EndConnect(ar);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static int ConnectInteractiveLoop(OltEntry entry)
        {
            try
            {
                Console.Title = string.Format("{0} ({1}) [{2}]", entry.Name, entry.Host, entry.Protocol);
                if (Console.WindowWidth < 110) Console.WindowWidth = 110;
                if (Console.WindowHeight < 34) Console.WindowHeight = 34;
            }
            catch { }

            if (entry.Protocol.Equals("WEB", StringComparison.OrdinalIgnoreCase))
            {
                LaunchWebOlt(entry, true);
                return 0;
            }

            string passwordOverride = null;

            while (true)
            {
                Console.Clear();
                string effectiveProto = entry.Protocol.ToUpperInvariant();
                if (effectiveProto == "AUTO")
                {
                    WriteColor(ConsoleColor.Cyan, "[*] Detectando protocolo disponible en " + entry.Host + " (22/23)...\n");
                    if (TestTcpPort(entry.Host, 22, 2200)) effectiveProto = "SSH";
                    else if (TestTcpPort(entry.Host, 23, 2200)) effectiveProto = "TELNET";
                    else
                    {
                        WriteColor(ConsoleColor.Red, "\n[X] La OLT " + entry.Name + " (" + entry.Host + ") no responde en puerto 22 ni 23.\n");
                        WriteColor(ConsoleColor.Yellow, "    Posible equipo apagado o sin ruteo desde el gateway actual.\n");
                        if (!PromptReconnect()) return 1;
                        continue;
                    }
                }

                string pass = passwordOverride ?? UnprotectString(entry.ProtectedPass);
                int status;
                if (effectiveProto == "SSH")
                    status = RunSshSession(entry, pass, false, 0, false);
                else
                    status = RunTelnetSession(entry, pass, false, 0, false);

                if (status == 401)
                {
                    WriteColor(ConsoleColor.Yellow, "\n[!] La contraseña guardada fue rechazada por " + entry.Name + " (" + entry.Host + ").\n");
                    Console.Write("    Ingresa otra contraseña para probar ahora (o Enter para salir): ");
                    string alt = ReadMaskedPassword();
                    Console.WriteLine();
                    if (string.IsNullOrEmpty(alt)) return 1;
                    passwordOverride = alt;
                    continue;
                }

                if (!PromptReconnect()) return 0;
            }
        }

        private static bool PromptReconnect()
        {
            Console.WriteLine();
            WriteColor(ConsoleColor.DarkGray, "================================================================================\n");
            WriteColor(ConsoleColor.Yellow, "  Sesión finalizada.  ");
            WriteColor(ConsoleColor.White, "[Enter] Reconectar");
            WriteColor(ConsoleColor.DarkGray, "   |   ");
            WriteColor(ConsoleColor.White, "[Q] Cerrar ventana\n");
            WriteColor(ConsoleColor.DarkGray, "================================================================================\n");
            while (true)
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Enter || k.Key == ConsoleKey.R) return true;
                if (k.Key == ConsoleKey.Q || k.Key == ConsoleKey.Escape) return false;
            }
        }

        private static void LaunchWebOlt(OltEntry entry, bool waitBeforeExit)
        {
            string url = !string.IsNullOrEmpty(entry.Url) ? entry.Url : ("http://" + entry.Host + "/");
            string pass = UnprotectString(entry.ProtectedPass);
            WriteColor(ConsoleColor.Cyan, "\n============================================================\n");
            WriteColor(ConsoleColor.White, "  " + entry.Name + " (WEB)\n");
            WriteColor(ConsoleColor.Cyan, "============================================================\n");
            Console.WriteLine("  URL      : " + url);
            Console.WriteLine("  Usuario  : " + entry.User);

            // Copy password directly to clipboard so user can just Ctrl+V
            try
            {
                var clip = new ProcessStartInfo("cmd.exe", "/c clip")
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(clip))
                {
                    p.StandardInput.Write(pass);
                    p.StandardInput.Close();
                    p.WaitForExit(1500);
                }
                WriteColor(ConsoleColor.Green, "  Clave    : [Copiada al portapapeles -> pega con Ctrl+V]\n");
            }
            catch
            {
                Console.WriteLine("  Clave    : " + pass);
            }

            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                WriteColor(ConsoleColor.Green, "\n  [OK] Abriendo en el navegador predeterminado...\n");
            }
            catch (Exception ex)
            {
                WriteColor(ConsoleColor.Red, "  [ERROR] No se pudo abrir el navegador: " + ex.Message + "\n");
            }

            if (waitBeforeExit)
            {
                Console.WriteLine("\n  Presiona cualquier tecla para cerrar esta ventana...");
                Console.ReadKey(true);
            }
        }

        private static string ProbeHostKey(string host, string user)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = PlinkPath,
                    Arguments = string.Format("-v -batch -ssh -load {0} -l {1} {2}", PuttyProfileName, user, host),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(8000);
                    var m = Regex.Match(err, @"SHA256:[A-Za-z0-9+/=]+");
                    if (m.Success) return m.Value;
                }
            }
            catch { }
            return null;
        }

        private static string CreateSecureTempPasswordFile(string password)
        {
            string path = Path.Combine(Path.GetTempPath(), "olt_" + Guid.NewGuid().ToString("N") + ".pw");
            File.WriteAllText(path, password, Encoding.ASCII);
            try
            {
                var fs = new FileSecurity();
                var me = WindowsIdentity.GetCurrent().User;
                fs.SetAccessRuleProtection(true, false);
                fs.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
                File.SetAccessControl(path, fs);
            }
            catch { }
            return path;
        }

        private static void ShredFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path))
                {
                    File.WriteAllBytes(path, new byte[64]);
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static int RunSshSession(OltEntry entry, string pass, bool selfTest, int holdSeconds, bool testUpArrow)
        {
            if (!File.Exists(PlinkPath))
            {
                WriteColor(ConsoleColor.Red, "[ERROR] No se encontró PuTTY plink.exe en: " + PlinkPath + "\n");
                return 1;
            }

            string hostKey = entry.HostKey;
            if (string.IsNullOrEmpty(hostKey))
            {
                if (!selfTest) WriteColor(ConsoleColor.Cyan, "[*] Obteniendo huella SSH de " + entry.Host + "...\n");
                hostKey = ProbeHostKey(entry.Host, entry.User);
                if (string.IsNullOrEmpty(hostKey))
                {
                    if (!selfTest) WriteColor(ConsoleColor.Red, "[X] No se pudo obtener respuesta SSH de " + entry.Host + "\n");
                    else Console.WriteLine("TEST_FAIL: Cannot probe SSH hostkey for " + entry.Host);
                    return 1;
                }
            }

            var hist = new InputHistoryEngine(entry, CommandsPath);
            if (!selfTest)
            {
                hist.OnStatusChange = (msg) => { try { Console.Title = string.Format("{0} ({1}) [SSH | {2}]", entry.Name, entry.Host, msg); } catch { } };
                WriteColor(ConsoleColor.Cyan, string.Format("[*] Conectando por SSH a {0} ({1}) como '{2}'...\n", entry.Name, entry.Host, entry.User));
                WriteColor(ConsoleColor.DarkGray, string.Format("    Perfil: OLT_FAST_NOC | Keepalive anti-60s: cada {0}s | Flecha ↑: {1} comandos (F2: alternar, F5: recargar)\n\n", CliKeepaliveIdleSeconds, hist.LoadedCount));
            }

            string pwFile = CreateSecureTempPasswordFile(pass);
            var sw = Stopwatch.StartNew();
            Process p = null;
            IntPtr hIn = NativeConsole.GetStdHandle(NativeConsole.STD_INPUT_HANDLE);
            IntPtr hOut = NativeConsole.GetStdHandle(NativeConsole.STD_OUTPUT_HANDLE);
            uint origInMode = 0, origOutMode = 0;
            bool consoleModified = false;
            int authDenied = 0;
            int sessionEnded = 0;
            int loggedIn = 0;
            int inBandSent = 0;
            long lastActivityTicks = DateTime.UtcNow.Ticks;
            var testOutBuf = new StringBuilder();
            var testLock = new object();

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = PlinkPath,
                    Arguments = string.Format("-batch -ssh -load {0} -hostkey \"{1}\" -l {2} -pwfile \"{3}\" -t {4}",
                        PuttyProfileName, hostKey, entry.User, pwFile, entry.Host),
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                p = Process.Start(psi);

                // Enable Raw VT Console for interactive mode
                if (!selfTest && NativeConsole.GetConsoleMode(hIn, out origInMode) && NativeConsole.GetConsoleMode(hOut, out origOutMode))
                {
                    uint newOut = origOutMode | NativeConsole.ENABLE_PROCESSED_OUTPUT | NativeConsole.ENABLE_VIRTUAL_TERMINAL_PROCESSING;
                    uint newIn = (origInMode & (NativeConsole.ENABLE_QUICK_EDIT_MODE | NativeConsole.ENABLE_EXTENDED_FLAGS)) | NativeConsole.ENABLE_VIRTUAL_TERMINAL_INPUT;
                    NativeConsole.SetConsoleMode(hOut, newOut);
                    NativeConsole.SetConsoleMode(hIn, newIn);
                    consoleModified = true;
                }

                // Thread 1: Read plink stderr
                var errThread = new Thread(() =>
                {
                    try
                    {
                        string line;
                        while ((line = p.StandardError.ReadLine()) != null)
                        {
                            if (line.IndexOf("Access denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                line.IndexOf("password was not accepted", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                Interlocked.Exchange(ref authDenied, 1);
                            }
                            if (!selfTest)
                            {
                                if (line.StartsWith("Using username", StringComparison.OrdinalIgnoreCase) ||
                                    line.StartsWith("Access granted", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (!string.IsNullOrWhiteSpace(line))
                                    WriteColor(ConsoleColor.Red, "\r\n[SSH] " + line + "\r\n");
                            }
                        }
                    }
                    catch { }
                }) { IsBackground = true };
                errThread.Start();

                // Thread 2: Read plink stdout -> direct console output + in-band auth detection
                var outThread = new Thread(() =>
                {
                    byte[] buf = new byte[4096];
                    var recent = new StringBuilder();
                    try
                    {
                        Stream s = p.StandardOutput.BaseStream;
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (selfTest)
                            {
                                string chunk = Encoding.ASCII.GetString(buf, 0, n);
                                lock (testLock) testOutBuf.Append(chunk);
                            }
                            else
                            {
                                uint written;
                                NativeConsole.WriteFile(hOut, buf, (uint)n, out written, IntPtr.Zero);
                            }

                            if (Volatile.Read(ref loggedIn) == 0)
                            {
                                recent.Append(Encoding.GetEncoding(28591).GetString(buf, 0, n));
                                if (recent.Length > 1024) recent.Remove(0, recent.Length - 512);
                                string txt = recent.ToString();
                                string cleanTxt = Regex.Replace(txt, @"\x1B\[[0-9;?]*[A-Za-z]", "");
                                cleanTxt = Regex.Replace(cleanTxt, @"[^\x20-\x7E\r\n]", "");

                                if (entry.InBandAuth && Volatile.Read(ref inBandSent) == 0 && Regex.IsMatch(cleanTxt, @"Password.*:", RegexOptions.IgnoreCase))
                                {
                                    Interlocked.Exchange(ref inBandSent, 1);
                                    byte[] pb = Encoding.ASCII.GetBytes(pass + "\r");
                                    p.StandardInput.BaseStream.Write(pb, 0, pb.Length);
                                    p.StandardInput.BaseStream.Flush();
                                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                }
                                else if ((!entry.InBandAuth || Volatile.Read(ref inBandSent) == 1) && Regex.IsMatch(cleanTxt, @"[A-Za-z0-9_\-\.]{2,}[>#]\s*$"))
                                {
                                    Interlocked.Exchange(ref loggedIn, 1);
                                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                    ShredFile(pwFile);
                                    if (!selfTest)
                                    {
                                        try { Console.Title = string.Format("{0} ({1}) [SSH - {2:0.0}s | Keepalive OK]", entry.Name, entry.Host, sw.Elapsed.TotalSeconds); } catch { }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref sessionEnded, 1);
                    }
                }) { IsBackground = true };
                outThread.Start();

                // Thread 3: Silent Anti-60s ZTE CLI Keepalive (sends 0x00 after 35s idle) + temp pw cleanup
                var kaThread = new Thread(() =>
                {
                    DateTime startUtc = DateTime.UtcNow;
                    bool pwCleaned = false;
                    byte[] nulByte = new byte[] { 0x00 };
                    while (Volatile.Read(ref sessionEnded) == 0 && !p.HasExited)
                    {
                        Thread.Sleep(1000);
                        if (!pwCleaned && (DateTime.UtcNow - startUtc).TotalSeconds > 8)
                        {
                            ShredFile(pwFile);
                            pwCleaned = true;
                        }
                        if (Volatile.Read(ref loggedIn) == 1 && !p.HasExited)
                        {
                            long last = Interlocked.Read(ref lastActivityTicks);
                            double idleSec = (DateTime.UtcNow - new DateTime(last, DateTimeKind.Utc)).TotalSeconds;
                            if (idleSec >= CliKeepaliveIdleSeconds)
                            {
                                try
                                {
                                    p.StandardInput.BaseStream.Write(nulByte, 0, 1);
                                    p.StandardInput.BaseStream.Flush();
                                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                }
                                catch { break; }
                            }
                        }
                    }
                }) { IsBackground = true };
                kaThread.Start();

                if (selfTest)
                {
                    // Wait for login up to 14s
                    DateTime loginDeadline = DateTime.UtcNow.AddSeconds(14);
                    while (DateTime.UtcNow < loginDeadline && !p.HasExited && Volatile.Read(ref loggedIn) == 0)
                        Thread.Sleep(60);

                    if (Volatile.Read(ref loggedIn) == 0)
                    {
                        string reason = Volatile.Read(ref authDenied) == 1 ? "AUTH_DENIED" : "LOGIN_TIMEOUT";
                        Console.WriteLine(string.Format("TEST_FAIL | {0} ({1}) | SSH | {2} | {3}ms", entry.Name, entry.Host, reason, sw.ElapsedMilliseconds));
                        try { if (!p.HasExited) p.Kill(); } catch { }
                        return Volatile.Read(ref authDenied) == 1 ? 401 : 1;
                    }

                    long loginMs = sw.ElapsedMilliseconds;
                    bool alive = true;
                    if (holdSeconds > 0)
                    {
                        DateTime holdEnd = DateTime.UtcNow.AddSeconds(holdSeconds);
                        while (DateTime.UtcNow < holdEnd && !p.HasExited)
                            Thread.Sleep(200);
                        if (p.HasExited) alive = false;
                        else
                        {
                            int lenBefore;
                            lock (testLock) lenBefore = testOutBuf.Length;
                            byte[] cr = new byte[] { 0x0D };
                            p.StandardInput.BaseStream.Write(cr, 0, 1);
                            p.StandardInput.BaseStream.Flush();
                            DateTime chkEnd = DateTime.UtcNow.AddSeconds(3);
                            alive = false;
                            while (DateTime.UtcNow < chkEnd && !p.HasExited)
                            {
                                lock (testLock) { if (testOutBuf.Length > lenBefore) { alive = true; break; } }
                                Thread.Sleep(80);
                            }
                        }
                    }

                    if (testUpArrow)
                    {
                        // Simulate: Up Arrow (cmd 1) -> Up Arrow (cmd 2) -> Down Arrow (cmd 1) -> Down Arrow (clear) -> exit
                        byte[] up = new byte[] { 0x1B, (byte)'[', (byte)'A' };
                        byte[] dn = new byte[] { 0x1B, (byte)'[', (byte)'B' };
                        byte[] s1 = hist.ProcessBytes(up, 3, false);
                        p.StandardInput.BaseStream.Write(s1, 0, s1.Length); p.StandardInput.BaseStream.Flush();
                        Thread.Sleep(350);
                        byte[] s2 = hist.ProcessBytes(up, 3, false);
                        p.StandardInput.BaseStream.Write(s2, 0, s2.Length); p.StandardInput.BaseStream.Flush();
                        Thread.Sleep(350);
                        byte[] s3 = hist.ProcessBytes(dn, 3, false);
                        p.StandardInput.BaseStream.Write(s3, 0, s3.Length); p.StandardInput.BaseStream.Flush();
                        Thread.Sleep(250);
                        byte[] s4 = hist.ProcessBytes(dn, 3, false);
                        p.StandardInput.BaseStream.Write(s4, 0, s4.Length); p.StandardInput.BaseStream.Flush();
                        Thread.Sleep(250);
                    }

                    try
                    {
                        byte[] ex = Encoding.ASCII.GetBytes("exit\r");
                        p.StandardInput.BaseStream.Write(ex, 0, ex.Length);
                        p.StandardInput.BaseStream.Flush();
                        p.WaitForExit(1200);
                    }
                    catch { }
                    bool exitedClean = p.HasExited;
                    try { if (!p.HasExited) p.Kill(); } catch { }

                    string tail;
                    lock (testLock)
                    {
                        tail = Regex.Replace(testOutBuf.ToString(), @"[\r\n]+", " | ").Trim();
                        if (tail.Length > 95) tail = tail.Substring(tail.Length - 95);
                    }
                    bool passTest = testUpArrow ? (alive && exitedClean) : alive;
                    Console.WriteLine(string.Format("{0} | {1,-26} | {2,-13} | SSH | Login={3}ms | UpTest={4} | {5}",
                        passTest ? "TEST_PASS" : "TEST_FAIL", entry.Name, entry.Host, loginMs, testUpArrow ? ("Cmds=" + hist.LoadedCount + ",CleanExit=" + exitedClean) : ("Hold=" + holdSeconds + "s"), tail));
                    return passTest ? 0 : 1;
                }

                // Interactive mode: Thread 4 reads raw console keystrokes -> passes through InputHistoryEngine -> forwards to plink stdin
                var inThread = new Thread(() =>
                {
                    byte[] ibuf = new byte[256];
                    try
                    {
                        Stream dst = p.StandardInput.BaseStream;
                        while (Volatile.Read(ref sessionEnded) == 0 && !p.HasExited)
                        {
                            uint read;
                            if (!NativeConsole.ReadFile(hIn, ibuf, (uint)ibuf.Length, out read, IntPtr.Zero) || read == 0)
                                break;
                            byte[] toSend = hist.ProcessBytes(ibuf, (int)read, false);
                            if (toSend.Length > 0)
                            {
                                dst.Write(toSend, 0, toSend.Length);
                                dst.Flush();
                                Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                            }
                        }
                    }
                    catch { }
                }) { IsBackground = true };
                inThread.Start();

                p.WaitForExit();
                Interlocked.Exchange(ref sessionEnded, 1);
                NativeConsole.CancelIoEx(hIn, IntPtr.Zero);
                outThread.Join(500);
                errThread.Join(500);

                return Volatile.Read(ref authDenied) == 1 ? 401 : 0;
            }
            catch (Exception ex)
            {
                if (!selfTest) WriteColor(ConsoleColor.Red, "\n[ERROR SSH] " + ex.Message + "\n");
                else Console.WriteLine("TEST_FAIL | " + entry.Name + " | " + ex.Message);
                return 1;
            }
            finally
            {
                ShredFile(pwFile);
                if (consoleModified)
                {
                    NativeConsole.SetConsoleMode(hIn, origInMode);
                    NativeConsole.SetConsoleMode(hOut, origOutMode);
                }
                if (p != null) { try { if (!p.HasExited) p.Kill(); p.Dispose(); } catch { } }
            }
        }

        private static int RunTelnetSession(OltEntry entry, string pass, bool selfTest, int holdSeconds, bool testUpArrow)
        {
            var hist = new InputHistoryEngine(entry, CommandsPath);
            if (!selfTest)
            {
                hist.OnStatusChange = (msg) => { try { Console.Title = string.Format("{0} ({1}) [TELNET | {2}]", entry.Name, entry.Host, msg); } catch { } };
                WriteColor(ConsoleColor.Cyan, string.Format("[*] Conectando por TELNET a {0} ({1}) como '{2}'...\n", entry.Name, entry.Host, entry.User));
                WriteColor(ConsoleColor.DarkGray, string.Format("    RFC-854 CR-NUL | Keepalive anti-60s: cada {0}s | Flecha ↑: {1} comandos (F2: alternar, F5: recargar)\n\n", CliKeepaliveIdleSeconds, hist.LoadedCount));
            }

            var sw = Stopwatch.StartNew();
            TcpClient tcp = null;
            IntPtr hIn = NativeConsole.GetStdHandle(NativeConsole.STD_INPUT_HANDLE);
            IntPtr hOut = NativeConsole.GetStdHandle(NativeConsole.STD_OUTPUT_HANDLE);
            uint origInMode = 0, origOutMode = 0;
            bool consoleModified = false;
            int sessionEnded = 0;
            int loggedIn = 0;
            int authDenied = 0;
            long lastActivityTicks = DateTime.UtcNow.Ticks;
            var testOutBuf = new StringBuilder();
            var writeLock = new object();

            try
            {
                tcp = new TcpClient();
                var ar = tcp.BeginConnect(entry.Host, entry.Port > 0 ? entry.Port : 23, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(4000, false) || !tcp.Connected)
                    throw new TimeoutException("Tiempo de espera agotado conectando al puerto 23");
                tcp.EndConnect(ar);
                tcp.NoDelay = true;

                // Enable TCP KeepAlive (15s idle, 5s interval)
                byte[] kaVals = new byte[12];
                BitConverter.GetBytes((uint)1).CopyTo(kaVals, 0);
                BitConverter.GetBytes((uint)15000).CopyTo(kaVals, 4);
                BitConverter.GetBytes((uint)5000).CopyTo(kaVals, 8);
                try { tcp.Client.IOControl(IOControlCode.KeepAliveValues, kaVals, null); } catch { }

                NetworkStream ns = tcp.GetStream();

                if (!selfTest && NativeConsole.GetConsoleMode(hIn, out origInMode) && NativeConsole.GetConsoleMode(hOut, out origOutMode))
                {
                    uint newOut = origOutMode | NativeConsole.ENABLE_PROCESSED_OUTPUT | NativeConsole.ENABLE_VIRTUAL_TERMINAL_PROCESSING;
                    uint newIn = (origInMode & (NativeConsole.ENABLE_QUICK_EDIT_MODE | NativeConsole.ENABLE_EXTENDED_FLAGS)) | NativeConsole.ENABLE_VIRTUAL_TERMINAL_INPUT;
                    NativeConsole.SetConsoleMode(hOut, newOut);
                    NativeConsole.SetConsoleMode(hIn, newIn);
                    consoleModified = true;
                }

                Action<byte[]> safeWrite = (data) =>
                {
                    lock (writeLock)
                    {
                        if (Volatile.Read(ref sessionEnded) == 0 && tcp.Connected)
                        {
                            ns.Write(data, 0, data.Length);
                            ns.Flush();
                        }
                    }
                };

                Action sendNaws = () =>
                {
                    int w = 110, h = 34;
                    try { w = Console.WindowWidth; h = Console.WindowHeight; } catch { }
                    byte[] naws = new byte[] {
                        255, 250, 31,
                        (byte)((w >> 8) & 0xFF), (byte)(w & 0xFF),
                        (byte)((h >> 8) & 0xFF), (byte)(h & 0xFF),
                        255, 240
                    };
                    safeWrite(naws);
                };

                // Thread 1: Read Telnet stream, negotiate IAC cleanly, handle auto-login
                var readThread = new Thread(() =>
                {
                    byte[] buf = new byte[4096];
                    var loginBuf = new StringBuilder();
                    var afterPassBuf = new StringBuilder();
                    bool sentUser = false, sentPass = false;
                    // IAC parser state: 0=DATA, 1=IAC, 2=CMD(DO/DONT/WILL/WONT), 3=SB, 4=SB_IAC
                    int state = 0;
                    byte cmdByte = 0;
                    var sbData = new List<byte>();

                    try
                    {
                        int n;
                        while ((n = ns.Read(buf, 0, buf.Length)) > 0)
                        {
                            var outBytes = new List<byte>(n);
                            var iacReply = new List<byte>();

                            for (int i = 0; i < n; i++)
                            {
                                byte b = buf[i];
                                if (state == 0)
                                {
                                    if (b == 255) state = 1;
                                    else outBytes.Add(b);
                                }
                                else if (state == 1)
                                {
                                    if (b == 255) { outBytes.Add(255); state = 0; }
                                    else if (b == 251 || b == 252 || b == 253 || b == 254) { cmdByte = b; state = 2; }
                                    else if (b == 250) { sbData.Clear(); state = 3; }
                                    else state = 0;
                                }
                                else if (state == 2)
                                {
                                    if (cmdByte == 253) // DO
                                    {
                                        if (b == 3 || b == 31 || b == 24) // SGA, NAWS, TTYPE
                                        {
                                            iacReply.Add(255); iacReply.Add(251); iacReply.Add(b); // WILL
                                            if (b == 31)
                                            {
                                                int w = 110, h = 34;
                                                try { w = Console.WindowWidth; h = Console.WindowHeight; } catch { }
                                                iacReply.AddRange(new byte[] { 255, 250, 31, (byte)(w >> 8), (byte)(w & 0xFF), (byte)(h >> 8), (byte)(h & 0xFF), 255, 240 });
                                            }
                                        }
                                        else { iacReply.Add(255); iacReply.Add(252); iacReply.Add(b); } // WONT
                                    }
                                    else if (cmdByte == 251) // WILL
                                    {
                                        if (b == 1 || b == 3) { iacReply.Add(255); iacReply.Add(253); iacReply.Add(b); } // DO ECHO/SGA
                                        else { iacReply.Add(255); iacReply.Add(254); iacReply.Add(b); } // DONT
                                    }
                                    state = 0;
                                }
                                else if (state == 3)
                                {
                                    if (b == 255) state = 4;
                                    else sbData.Add(b);
                                }
                                else if (state == 4)
                                {
                                    if (b == 240) // SE
                                    {
                                        if (sbData.Count >= 2 && sbData[0] == 24 && sbData[1] == 1) // TTYPE SEND
                                        {
                                            iacReply.AddRange(new byte[] { 255, 250, 24, 0 });
                                            iacReply.AddRange(Encoding.ASCII.GetBytes("xterm"));
                                            iacReply.AddRange(new byte[] { 255, 240 });
                                        }
                                        state = 0;
                                    }
                                    else if (b == 255) { sbData.Add(255); state = 3; }
                                    else state = 0;
                                }
                            }

                            if (iacReply.Count > 0) safeWrite(iacReply.ToArray());

                            if (outBytes.Count > 0)
                            {
                                byte[] clean = outBytes.ToArray();
                                if (selfTest)
                                {
                                    lock (testOutBuf) testOutBuf.Append(Encoding.ASCII.GetString(clean));
                                }
                                else
                                {
                                    uint written;
                                    NativeConsole.WriteFile(hOut, clean, (uint)clean.Length, out written, IntPtr.Zero);
                                }

                                if (Volatile.Read(ref loggedIn) == 0)
                                {
                                    string chunk = Encoding.GetEncoding(28591).GetString(clean);
                                    loginBuf.Append(chunk);
                                    if (sentPass) afterPassBuf.Append(chunk);

                                    if (!sentUser && Regex.IsMatch(loginBuf.ToString(), @"(Username|Login|User)\s*:", RegexOptions.IgnoreCase))
                                    {
                                        sentUser = true;
                                        safeWrite(Encoding.ASCII.GetBytes(entry.User + "\r\0")); // RFC 854 CR-NUL
                                        Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                    }
                                    else if (sentUser && !sentPass && Regex.IsMatch(loginBuf.ToString(), @"Password\s*:", RegexOptions.IgnoreCase))
                                    {
                                        sentPass = true;
                                        safeWrite(Encoding.ASCII.GetBytes(pass + "\r\0")); // RFC 854 CR-NUL
                                        Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                    }
                                    else if (sentPass)
                                    {
                                        string ap = Regex.Replace(afterPassBuf.ToString(), @"\x1B\[[0-9;?]*[A-Za-z]", "");
                                        ap = Regex.Replace(ap, @"[^\x20-\x7E\r\n]", "");
                                        string apCheck = Regex.Replace(ap, @"0\s+authentication\s+failure[s]?", "", RegexOptions.IgnoreCase);
                                        if (Regex.IsMatch(ap, @"[A-Za-z0-9_\-\.]{2,}[>#]\s*$"))
                                        {
                                            Interlocked.Exchange(ref loggedIn, 1);
                                            Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                            if (!selfTest)
                                            {
                                                try { Console.Title = string.Format("{0} ({1}) [TELNET - {2:0.0}s | Keepalive OK]", entry.Name, entry.Host, sw.Elapsed.TotalSeconds); } catch { }
                                            }
                                        }
                                        else if (Regex.IsMatch(apCheck, @"(Bad password|Invalid|Authentication fail|Login fail|Access denied|incorrect|Username\s*:)", RegexOptions.IgnoreCase))
                                        {
                                            Interlocked.Exchange(ref authDenied, 1);
                                            Interlocked.Exchange(ref sessionEnded, 1);
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref sessionEnded, 1);
                    }
                }) { IsBackground = true };
                readThread.Start();

                // Thread 2: Silent Anti-60s CLI keepalive (0x00 every 35s idle) + window resize tracking
                var kaThread = new Thread(() =>
                {
                    int lastW = 110, lastH = 34;
                    try { lastW = Console.WindowWidth; lastH = Console.WindowHeight; } catch { }
                    byte[] nulByte = new byte[] { 0x00 };
                    while (Volatile.Read(ref sessionEnded) == 0 && tcp.Connected)
                    {
                        Thread.Sleep(1000);
                        if (!selfTest)
                        {
                            try
                            {
                                if (Console.WindowWidth != lastW || Console.WindowHeight != lastH)
                                {
                                    lastW = Console.WindowWidth; lastH = Console.WindowHeight;
                                    sendNaws();
                                }
                            }
                            catch { }
                        }
                        if (Volatile.Read(ref loggedIn) == 1)
                        {
                            long last = Interlocked.Read(ref lastActivityTicks);
                            double idleSec = (DateTime.UtcNow - new DateTime(last, DateTimeKind.Utc)).TotalSeconds;
                            if (idleSec >= CliKeepaliveIdleSeconds)
                            {
                                try
                                {
                                    safeWrite(nulByte);
                                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                                }
                                catch { break; }
                            }
                        }
                    }
                }) { IsBackground = true };
                kaThread.Start();

                if (selfTest)
                {
                    DateTime loginDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < loginDeadline && Volatile.Read(ref sessionEnded) == 0 && Volatile.Read(ref loggedIn) == 0)
                        Thread.Sleep(50);

                    if (Volatile.Read(ref loggedIn) == 0)
                    {
                        string reason = Volatile.Read(ref authDenied) == 1 ? "AUTH_DENIED" : "LOGIN_TIMEOUT";
                        Console.WriteLine(string.Format("TEST_FAIL | {0} ({1}) | TELNET | {2} | {3}ms", entry.Name, entry.Host, reason, sw.ElapsedMilliseconds));
                        return Volatile.Read(ref authDenied) == 1 ? 401 : 1;
                    }

                    long loginMs = sw.ElapsedMilliseconds;
                    bool alive = true;
                    string failDetail = "";
                    if (holdSeconds > 0)
                    {
                        DateTime holdStart = DateTime.UtcNow;
                        DateTime holdEnd = holdStart.AddSeconds(holdSeconds);
                        while (DateTime.UtcNow < holdEnd && Volatile.Read(ref sessionEnded) == 0)
                            Thread.Sleep(200);
                        if (Volatile.Read(ref sessionEnded) == 1) { alive = false; failDetail = string.Format("DROPPED_AT_{0:0.0}s", (DateTime.UtcNow - holdStart).TotalSeconds); }
                        else
                        {
                            int lenBefore;
                            lock (testOutBuf) lenBefore = testOutBuf.Length;
                            safeWrite(new byte[] { 0x0D });
                            DateTime chkEnd = DateTime.UtcNow.AddSeconds(3);
                            alive = false;
                            while (DateTime.UtcNow < chkEnd && Volatile.Read(ref sessionEnded) == 0)
                            {
                                lock (testOutBuf) { if (testOutBuf.Length > lenBefore) { alive = true; break; } }
                                Thread.Sleep(80);
                            }
                            if (!alive) failDetail = "NO_ECHO_AFTER_HOLD";
                        }
                    }

                    if (testUpArrow)
                    {
                        byte[] up = new byte[] { 0x1B, (byte)'[', (byte)'A' };
                        byte[] dn = new byte[] { 0x1B, (byte)'[', (byte)'B' };
                        safeWrite(hist.ProcessBytes(up, 3, true)); Thread.Sleep(300);
                        safeWrite(hist.ProcessBytes(up, 3, true)); Thread.Sleep(300);
                        safeWrite(hist.ProcessBytes(dn, 3, true)); Thread.Sleep(250);
                        safeWrite(hist.ProcessBytes(dn, 3, true)); Thread.Sleep(250);
                    }

                    try { safeWrite(Encoding.ASCII.GetBytes("exit\r\0")); Thread.Sleep(500); } catch { }
                    bool closedClean = (Volatile.Read(ref sessionEnded) == 1);
                    string tail;
                    lock (testOutBuf)
                    {
                        tail = Regex.Replace(testOutBuf.ToString(), @"[\r\n]+", " | ").Trim();
                        if (tail.Length > 95) tail = tail.Substring(tail.Length - 95);
                    }
                    bool passTest = testUpArrow ? (alive && closedClean) : alive;
                    Console.WriteLine(string.Format("{0} | {1,-26} | {2,-13} | TELNET | Login={3}ms | {4} {5}| {6}",
                        passTest ? "TEST_PASS" : "TEST_FAIL", entry.Name, entry.Host, loginMs,
                        testUpArrow ? ("UpTest=Cmds:" + hist.LoadedCount + ",CleanExit:" + closedClean) : ("Hold=" + holdSeconds + "s"),
                        failDetail != "" ? "(" + failDetail + ") " : "", tail));
                    return passTest ? 0 : 1;
                }

                // Interactive input forwarding through InputHistoryEngine
                var inThread = new Thread(() =>
                {
                    byte[] ibuf = new byte[256];
                    try
                    {
                        while (Volatile.Read(ref sessionEnded) == 0 && tcp.Connected)
                        {
                            uint read;
                            if (!NativeConsole.ReadFile(hIn, ibuf, (uint)ibuf.Length, out read, IntPtr.Zero) || read == 0)
                                break;
                            byte[] toSend = hist.ProcessBytes(ibuf, (int)read, true);
                            if (toSend.Length > 0)
                            {
                                safeWrite(toSend);
                                Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                            }
                        }
                    }
                    catch { }
                }) { IsBackground = true };
                inThread.Start();

                readThread.Join();
                Interlocked.Exchange(ref sessionEnded, 1);
                NativeConsole.CancelIoEx(hIn, IntPtr.Zero);
                return Volatile.Read(ref authDenied) == 1 ? 401 : 0;
            }
            catch (Exception ex)
            {
                if (!selfTest) WriteColor(ConsoleColor.Red, "\n[ERROR TELNET] " + ex.Message + "\n");
                else Console.WriteLine("TEST_FAIL | " + entry.Name + " | " + ex.Message);
                return 1;
            }
            finally
            {
                if (consoleModified)
                {
                    NativeConsole.SetConsoleMode(hIn, origInMode);
                    NativeConsole.SetConsoleMode(hOut, origOutMode);
                }
                if (tcp != null) { try { tcp.Close(); } catch { } }
            }
        }

        private static int RunSelfTest(OltEntry entry, int holdSeconds, bool testUpArrow)
        {
            if (entry.Protocol.Equals("WEB", StringComparison.OrdinalIgnoreCase))
            {
                bool ok = TestTcpPort(entry.Host, entry.Port > 0 ? entry.Port : 80, 3000);
                Console.WriteLine(string.Format("{0} | {1,-26} | {2,-13} | WEB | Port={3}", ok ? "TEST_PASS" : "TEST_FAIL", entry.Name, entry.Host, entry.Port));
                return ok ? 0 : 1;
            }
            string proto = entry.Protocol.ToUpperInvariant();
            if (proto == "AUTO")
            {
                if (TestTcpPort(entry.Host, 22, 2000)) proto = "SSH";
                else if (TestTcpPort(entry.Host, 23, 2000)) proto = "TELNET";
                else
                {
                    Console.WriteLine(string.Format("TEST_OFFLINE | {0,-26} | {1,-13} | AUTO | Unreachable (ports 22/23 timeout)", entry.Name, entry.Host));
                    return 2;
                }
            }
            string pass = UnprotectString(entry.ProtectedPass);
            if (proto == "SSH") return RunSshSession(entry, pass, true, holdSeconds, testUpArrow);
            return RunTelnetSession(entry, pass, true, holdSeconds, testUpArrow);
        }

        private static string ReadMaskedPassword()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Enter) break;
                if (k.Key == ConsoleKey.Backspace && sb.Length > 0)
                {
                    sb.Remove(sb.Length - 1, 1);
                    Console.Write("\b \b");
                }
                else if (!char.IsControl(k.KeyChar))
                {
                    sb.Append(k.KeyChar);
                    Console.Write("*");
                }
            }
            return sb.ToString();
        }

        private static void WriteColor(ConsoleColor c, string text)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = c;
            Console.Write(text);
            Console.ForegroundColor = prev;
        }

        private static void PauseKey()
        {
            Console.Write("\nPresiona cualquier tecla para continuar...");
            Console.ReadKey(true);
        }
    }
}
