// BateriaBarra — mostra a bateria do mouse Logitech e do fone Bluetooth em TODAS as barras de tarefas.
//
// Como funciona (resumo):
//  * Fone Bluetooth: lê a propriedade de bateria que o próprio Windows mantém no dispositivo
//    (DEVPKEY_Bluetooth_Battery). A conexão é conferida pelo estado do ponto de áudio (MMDevices),
//    porque o Windows guarda o último valor mesmo com o fone desligado.
//  * Mouse/teclado Logitech: conversa com o receptor (LIGHTSPEED/Bolt/Unifying) pelo protocolo HID++ 2.0,
//    usando os recursos 0x1004 (Unified Battery), 0x1000 (Battery Status) ou 0x1001 (Battery Voltage).
//  * Interface: uma janelinha transparente por barra de tarefas, posicionada à esquerda do relógio,
//    mantida logo acima da barra na ordem Z. NÃO injeta nada no Explorer (não usa SetParent na barra).
//
// Compilar (sem instalar nada): veja build.cmd. Código C# 5 (compilador do .NET Framework 4.x).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BateriaBarra
{
    enum Kind { Mouse, Keyboard, Headset, Other }

    class DeviceStatus
    {
        public string Key;
        public string Name;
        public Kind Kind;
        public int Percent = -1;      // -1 = desconhecido
        public bool Charging;
        public bool Online;
        public bool Estimated;        // true quando o % vem de tensão (aproximação)
        public bool Asleep;           // mouse/teclado Logitech pareado que não respondeu agora (dormindo)
        public DateTime Updated;
    }

    // ------------------------------------------------------------------ configuração
    class Config
    {
        public string[] Bluetooth = new[] { "*" };
        public bool Logitech = true;
        public int Alert = 15;
        public bool Gradient = true;
        public int BluetoothSeconds = 20;
        public int LogitechSeconds = 60;

        public static string Dir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        public static string FilePath { get { return Path.Combine(Dir, "config.ini"); } }

        public static Config Load()
        {
            var c = new Config();
            if (!File.Exists(FilePath))
            {
                File.WriteAllText(FilePath,
                    "# BateriaBarra - configuração (salve e clique em \"Atualizar agora\")\r\n" +
                    "# Parte do nome dos dispositivos Bluetooth a mostrar, separados por ;  (use * para todos)\r\n" +
                    "bluetooth=*\r\n" +
                    "# Mostrar mouse/teclado Logitech ligados por receptor LIGHTSPEED/Bolt/Unifying (1 = sim, 0 = não)\r\n" +
                    "logitech=1\r\n" +
                    "# Percentual a partir do qual o número fica vermelho\r\n" +
                    "alerta=15\r\n" +
                    "# Cor do número: gradiente (vermelho -> amarelo -> verde) ou branco (só fica vermelho no alerta)\r\n" +
                    "cores=gradiente\r\n", new UTF8Encoding(true));
            }
            foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                int n;
                if (k == "bluetooth") c.Bluetooth = v.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                else if (k == "logitech") c.Logitech = v != "0";
                else if (k == "alerta" && int.TryParse(v, out n)) c.Alert = n;
                else if (k == "cores") c.Gradient = !v.Equals("branco", StringComparison.OrdinalIgnoreCase);
            }
            return c;
        }
    }

    static class Log
    {
        static readonly object L = new object();
        public static void Write(string msg)
        {
            try
            {
                lock (L)
                {
                    string p = Path.Combine(Config.Dir, "log.txt");
                    if (File.Exists(p) && new FileInfo(p).Length > 200000) File.Delete(p);
                    File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n");
                }
            }
            catch { }
        }
    }

    // Histórico: uma linha em historico.csv sempre que o %, a carga ou a conexão de um dispositivo muda.
    // UTF-8 com BOM e ";" para abrir direto no Excel pt-BR.
    static class History
    {
        static readonly Dictionary<string, string> lastState = new Dictionary<string, string>();
        public static void Record(List<DeviceStatus> devices)
        {
            try
            {
                string p = Path.Combine(Config.Dir, "historico.csv");
                var sb = new StringBuilder();
                if (!File.Exists(p)) sb.Append("data_hora;dispositivo;percentual;carregando;conectado\r\n");
                foreach (var d in devices)
                {
                    string state = d.Percent + "|" + d.Charging + "|" + d.Online, prev;
                    if (lastState.TryGetValue(d.Key, out prev) && prev == state) continue;
                    lastState[d.Key] = state;
                    sb.AppendFormat("{0:yyyy-MM-dd HH:mm:ss};{1};{2};{3};{4}\r\n", DateTime.Now, d.Name,
                        d.Percent >= 0 ? d.Percent.ToString() : "", d.Charging ? "sim" : "não", d.Online ? "sim" : "não");
                }
                if (sb.Length > 0) File.AppendAllText(p, sb.ToString(), new UTF8Encoding(true));
            }
            catch (Exception ex) { Log.Write("Histórico: " + ex.Message); }
        }
    }

    // ------------------------------------------------------------------ Win32
    static class Native
    {
        public const int DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4, DIGCF_DEVICEINTERFACE = 0x10;
        public static readonly IntPtr INVALID = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        public struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)]
        public struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, VersionNumber; }
        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices, NumberFeatureButtonCaps,
                NumberFeatureValueCaps, NumberFeatureDataIndices;
        }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; public int Width { get { return Right - Left; } } public int Height { get { return Bottom - Top; } } }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; public SIZE(int w, int h) { cx = w; cy = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }

        [DllImport("hid.dll")] public static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] public static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll")] public static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pd);
        [DllImport("hid.dll")] public static extern bool HidD_FreePreparsedData(IntPtr pd);
        [DllImport("hid.dll")] public static extern int HidP_GetCaps(IntPtr pd, out HIDP_CAPS caps);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr SetupDiGetClassDevs(ref Guid g, string enumerator, IntPtr hwnd, int flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr SetupDiGetClassDevs(IntPtr g, string enumerator, IntPtr hwnd, int flags);
        [DllImport("setupapi.dll", SetLastError = true)] public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int req, IntPtr devInfo);
        [DllImport("setupapi.dll", SetLastError = true)] public static extern bool SetupDiEnumDeviceInfo(IntPtr set, int idx, ref SP_DEVINFO_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA d, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int req, int flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA d, int prop, out int type, byte[] buf, int size, out int req);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA d, StringBuilder sb, int size, out int req);
        [DllImport("setupapi.dll")] public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool ReadFile(SafeFileHandle h, IntPtr buf, int n, IntPtr read, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool WriteFile(SafeFileHandle h, IntPtr buf, int n, IntPtr written, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int n, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateEvent(IntPtr a, bool manual, bool init, string name);
        [DllImport("kernel32.dll")] public static extern bool ResetEvent(IntPtr h);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);

        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pDst, ref SIZE size, IntPtr src, ref POINT pSrc, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);

        public static string ClassOf(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
        public static RECT RectOf(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }
        public static RECT MonitorRect(IntPtr h)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            GetMonitorInfo(MonitorFromWindow(h, 2), ref mi);
            return mi.rcMonitor;
        }

        // Barras de tarefas atuais: (janela, é a principal?)
        public static List<KeyValuePair<IntPtr, bool>> Taskbars()
        {
            var list = new List<KeyValuePair<IntPtr, bool>>();
            EnumWindows((h, l) =>
            {
                string c = ClassOf(h);
                if (c == "Shell_TrayWnd") list.Add(new KeyValuePair<IntPtr, bool>(h, true));
                else if (c == "Shell_SecondaryTrayWnd") list.Add(new KeyValuePair<IntPtr, bool>(h, false));
                return true;
            }, IntPtr.Zero);
            return list;
        }
    }

    // ------------------------------------------------------------------ HID com E/S sobreposta (timeout real)
    class HidChannel : IDisposable
    {
        readonly SafeFileHandle h;
        readonly IntPtr ov, buf, ev;
        public readonly int InLen, OutLen;

        public HidChannel(string path, int inLen, int outLen)
        {
            InLen = inLen; OutLen = outLen;
            h = Native.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000 /*OVERLAPPED*/, IntPtr.Zero);
            if (h.IsInvalid) throw new IOException("não abriu o HID (erro " + Marshal.GetLastWin32Error() + ")");
            ov = Marshal.AllocHGlobal(64);
            buf = Marshal.AllocHGlobal(Math.Max(64, Math.Max(inLen, outLen)));
            ev = Native.CreateEvent(IntPtr.Zero, true, false, null);
        }

        bool Io(bool write, byte[] data, int timeoutMs, out int n)
        {
            for (int i = 0; i < 64; i++) Marshal.WriteByte(ov, i, 0);
            Marshal.WriteIntPtr(ov, 2 * IntPtr.Size + 8, ev);   // OVERLAPPED.hEvent
            Native.ResetEvent(ev);
            if (write) Marshal.Copy(data, 0, buf, OutLen);
            bool ok = write ? Native.WriteFile(h, buf, OutLen, IntPtr.Zero, ov) : Native.ReadFile(h, buf, InLen, IntPtr.Zero, ov);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 997) { n = 0; return false; }                 // != ERROR_IO_PENDING
                if (Native.WaitForSingleObject(ev, (uint)timeoutMs) != 0)
                {
                    Native.CancelIoEx(h, ov);
                    Native.GetOverlappedResult(h, ov, out n, true);       // espera o cancelamento antes de liberar memória
                    n = 0; return false;
                }
            }
            if (!Native.GetOverlappedResult(h, ov, out n, false)) { n = 0; return false; }
            if (!write) Marshal.Copy(buf, data, 0, Math.Min(n, data.Length));
            return true;
        }

        public bool Write(byte[] report) { int n; return Io(true, report, 1000, out n); }
        public bool Read(byte[] into, int timeoutMs) { int n; return Io(false, into, timeoutMs, out n) && n > 0; }

        public void Dispose()
        {
            h.Dispose();
            Marshal.FreeHGlobal(ov); Marshal.FreeHGlobal(buf); Native.CloseHandle(ev);
        }
    }

    class HidppException : Exception { public int Code; public HidppException(string m) : base(m) { } }

    // ------------------------------------------------------------------ Logitech HID++ 2.0
    class LogitechProvider
    {
        const byte SW = 0x0D;   // "software id" para separar nossas respostas das do G HUB

        class Target { public string Path, ShortPath; public ushort Pid; public int InLen, OutLen, ShortIn, ShortOut; }

        // Canal longo (0x11, onde vão os pedidos e as respostas) + canal curto (0x10, onde o receptor
        // devolve "dispositivo inalcançável/não pareado"). No Windows cada um é uma coleção HID separada.
        class Link : IDisposable
        {
            public HidChannel Long, Short;
            public void Dispose() { if (Long != null) Long.Dispose(); if (Short != null) Short.Dispose(); }
        }
        class DevInfo { public int BattFeature; public int BattIndex; public string Name; public Kind Kind; }

        readonly Dictionary<string, DevInfo> known = new Dictionary<string, DevInfo>();      // chave: path|índice
        readonly Dictionary<string, DeviceStatus> last = new Dictionary<string, DeviceStatus>();
        readonly HashSet<string> asleep = new HashSet<string>();   // pareados que responderam "inalcançável"
        DateTime nextScan = DateTime.MinValue;
        public bool AnyAsleep { get { return asleep.Count > 0; } }
        public static StringBuilder Trace;   // só no --diag: despeja os relatórios trocados

        static List<Target> Enumerate(StringBuilder log)
        {
            var result = new List<Target>();
            var shorts = new Dictionary<string, string[]>();
            Guid g; Native.HidD_GetHidGuid(out g);
            IntPtr set = Native.SetupDiGetClassDevs(ref g, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
            if (set == Native.INVALID) return result;
            try
            {
                for (int i = 0; ; i++)
                {
                    var did = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA)) };
                    if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did)) break;
                    int req;
                    Native.SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    IntPtr det = Marshal.AllocHGlobal(req);
                    string path;
                    try
                    {
                        Marshal.WriteInt32(det, IntPtr.Size == 8 ? 8 : 6);
                        if (!Native.SetupDiGetDeviceInterfaceDetail(set, ref did, det, req, out req, IntPtr.Zero)) continue;
                        path = Marshal.PtrToStringUni(det + 4);
                    }
                    finally { Marshal.FreeHGlobal(det); }
                    if (path.IndexOf("vid_046d", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    using (var h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                    {
                        if (h.IsInvalid) continue;
                        var attr = new Native.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(Native.HIDD_ATTRIBUTES)) };
                        Native.HidD_GetAttributes(h, ref attr);
                        IntPtr pd;
                        if (!Native.HidD_GetPreparsedData(h, out pd)) continue;
                        Native.HIDP_CAPS caps;
                        Native.HidP_GetCaps(pd, out caps);
                        Native.HidD_FreePreparsedData(pd);
                        if (log != null) log.AppendFormat("  HID 046D:{0:X4} page={1:X4} usage={2:X4} in={3} out={4}\r\n", attr.ProductID, caps.UsagePage, caps.Usage, caps.InputReportByteLength, caps.OutputReportByteLength);
                        // coleção "longa" do HID++ (relatório 0x11, 20 bytes) e "curta" (0x10, 7 bytes)
                        if (caps.UsagePage == 0xFF00 && caps.Usage == 0x0002 && caps.OutputReportByteLength >= 20)
                            result.Add(new Target { Path = path, Pid = attr.ProductID, InLen = caps.InputReportByteLength, OutLen = caps.OutputReportByteLength });
                        else if (caps.UsagePage == 0xFF00 && caps.Usage == 0x0001 && caps.InputReportByteLength == 7)
                            shorts[GroupKey(path)] = new[] { path, caps.InputReportByteLength.ToString(), caps.OutputReportByteLength.ToString() };
                    }
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
            foreach (var t in result)
            {
                string[] s;
                if (shorts.TryGetValue(GroupKey(t.Path), out s)) { t.ShortPath = s[0]; t.ShortIn = int.Parse(s[1]); t.ShortOut = int.Parse(s[2]); }
            }
            return result;
        }

        // Coleções da mesma interface: hid#vid_046d&pid_c543&mi_02&col0N#7&1db48171&0&000N#{guid}
        // -> diferem só no "&col0N" e no último número da instância.
        static string GroupKey(string path)
        {
            string p = Regex.Replace(path.ToLowerInvariant(), "&col[0-9a-f]+", "");
            return Regex.Replace(p, "&[0-9a-f]{4}#\\{", "#{");
        }

        static byte[] Request(Link ln, byte dev, byte feat, int func, params byte[] args)
        {
            var ch = ln.Long;
            var req = new byte[ch.OutLen];
            req[0] = 0x11; req[1] = dev; req[2] = feat; req[3] = (byte)((func << 4) | SW);
            Array.Copy(args, 0, req, 4, Math.Min(args.Length, req.Length - 4));
            if (Trace != null) Trace.AppendLine("      >> " + BitConverter.ToString(req, 0, 8));
            if (!ch.Write(req)) throw new HidppException("falha ao enviar (erro " + Marshal.GetLastWin32Error() + ")");
            var deadline = DateTime.UtcNow.AddMilliseconds(800);
            var r = new byte[ch.InLen];
            var rs = ln.Short != null ? new byte[ln.Short.InLen] : null;
            while (DateTime.UtcNow < deadline)
            {
                // alterna leituras curtas nos dois canais (os relatórios ficam enfileirados no driver)
                if (ch.Read(r, 40))
                {
                    if (Trace != null) Trace.AppendLine("      << " + BitConverter.ToString(r, 0, Math.Min(10, r.Length)));
                    if (r[0] == 0x11 && r[1] == dev)
                    {
                        if (r[2] == feat && r[3] == req[3]) { var p = new byte[16]; Array.Copy(r, 4, p, 0, Math.Min(16, r.Length - 4)); return p; }
                        if (r[2] == 0xFF && r[3] == feat && r[4] == req[3]) throw new HidppException("erro HID++ " + r[5]);
                    }
                }
                if (rs != null && ln.Short.Read(rs, 40))
                {
                    if (Trace != null) Trace.AppendLine("      << " + BitConverter.ToString(rs, 0, rs.Length));
                    // HID++ 1.0: 10 dev 8F feat func|sw código
                    if (rs[0] == 0x10 && rs[1] == dev && rs[2] == 0x8F && rs[3] == feat && rs[4] == req[3])
                        throw new HidppException(rs[5] == 0x09 ? "pareado, mas inalcançável (dormindo/desligado)" : "não pareado (código " + rs[5] + ")") { Code = rs[5] };
                }
            }
            throw new HidppException("sem resposta");
        }

        static int FeatureIndex(Link ch, byte dev, int featureId)
        {
            var p = Request(ch, dev, 0x00, 0, (byte)(featureId >> 8), (byte)featureId);
            return p[0];
        }

        static DevInfo Discover(Link ch, byte dev, StringBuilder log)
        {
            var ping = Request(ch, dev, 0x00, 1, 0, 0, 0x5A);
            if (ping[0] < 2) return null;                    // HID++ 1.0: não suportado
            var info = new DevInfo { Kind = Kind.Mouse, Name = "Logitech" };
            foreach (int f in new[] { 0x1004, 0x1000, 0x1001 })
            {
                int idx = FeatureIndex(ch, dev, f);
                if (idx > 0) { info.BattFeature = f; info.BattIndex = idx; break; }
            }
            try
            {
                int ni = FeatureIndex(ch, dev, 0x0005);
                if (ni > 0)
                {
                    int len = Request(ch, dev, (byte)ni, 0)[0];
                    var sb = new StringBuilder();
                    while (sb.Length < len)
                    {
                        var part = Request(ch, dev, (byte)ni, 1, (byte)sb.Length);
                        int take = Math.Min(16, len - sb.Length);
                        sb.Append(Encoding.ASCII.GetString(part, 0, take).TrimEnd('\0'));
                        if (take < 16 || part[take - 1] == 0) break;
                    }
                    if (sb.Length > 0) info.Name = sb.ToString();
                    int type = Request(ch, dev, (byte)ni, 2)[0];
                    info.Kind = type == 0 ? Kind.Keyboard : type == 8 ? Kind.Headset : Kind.Mouse;
                }
            }
            catch (HidppException) { }
            if (log != null) log.AppendFormat("    dispositivo {0}: \"{1}\" bateria=0x{2:X4} (índice {3})\r\n", dev, info.Name, info.BattFeature, info.BattIndex);
            if (log != null)
            {
                // só no --diag: o que o recurso de bateria declara e se há outras fontes de leitura
                try
                {
                    if (info.BattFeature == 0x1004) log.AppendLine("    0x1004 capacidades: " + BitConverter.ToString(Request(ch, dev, (byte)info.BattIndex, 0), 0, 4));
                    foreach (int f in new[] { 0x1000, 0x1001, 0x1F20 })
                    {
                        int idx = FeatureIndex(ch, dev, f);
                        log.AppendFormat("    recurso 0x{0:X4}: índice {1}\r\n", f, idx);
                        if (idx > 0) log.AppendLine("      leitura: " + BitConverter.ToString(Request(ch, dev, (byte)idx, 0), 0, 6));
                    }
                }
                catch (HidppException ex) { log.AppendLine("    extra: " + ex.Message); }
            }
            return info.BattIndex > 0 ? info : null;
        }

        // Curva aproximada de Li-ion (tensão em mV -> %), usada só quando o mouse informa tensão.
        static readonly int[,] Curve = { { 4186, 100 }, { 4067, 90 }, { 3989, 80 }, { 3922, 70 }, { 3859, 60 }, { 3811, 50 }, { 3778, 40 }, { 3751, 30 }, { 3717, 20 }, { 3671, 10 }, { 3646, 5 }, { 3579, 2 }, { 3500, 0 } };
        static int VoltageToPercent(int mv)
        {
            if (mv >= Curve[0, 0]) return 100;
            for (int i = 1; i < Curve.GetLength(0); i++)
                if (mv >= Curve[i, 0])
                {
                    double t = (double)(mv - Curve[i, 0]) / (Curve[i - 1, 0] - Curve[i, 0]);
                    return (int)Math.Round(Curve[i, 1] + t * (Curve[i - 1, 1] - Curve[i, 1]));
                }
            return 0;
        }

        static void ReadBattery(Link ch, byte dev, DevInfo info, DeviceStatus s)
        {
            byte bi = (byte)info.BattIndex;
            if (info.BattFeature == 0x1004)
            {
                var p = Request(ch, dev, bi, 1);                 // get_status
                int soc = p[0];
                if (soc == 0 && p[1] != 0)                       // sem %: só nível (cheio/bom/baixo/crítico)
                    soc = (p[1] & 8) != 0 ? 90 : (p[1] & 4) != 0 ? 50 : (p[1] & 2) != 0 ? 20 : 5;
                s.Percent = soc;
                s.Charging = p[2] == 1 || p[2] == 2 || p[2] == 3;   // carregando, carga lenta, completa (no cabo)
            }
            else if (info.BattFeature == 0x1000)
            {
                var p = Request(ch, dev, bi, 0);
                s.Percent = p[0];
                s.Charging = p[2] >= 1 && p[2] <= 4;
            }
            else
            {
                var p = Request(ch, dev, bi, 0);
                int mv = (p[0] << 8) | p[1];
                s.Percent = VoltageToPercent(mv);
                s.Estimated = true;
                s.Charging = (p[2] & 0x80) != 0;
            }
        }

        public List<DeviceStatus> Poll(bool forceScan, StringBuilder log)
        {
            var targets = Enumerate(log);
            bool scan = forceScan || DateTime.Now >= nextScan;
            var seen = new HashSet<string>();
            foreach (var t in targets)
            {
                var ch = new Link();
                try
                {
                    ch.Long = new HidChannel(t.Path, t.InLen, t.OutLen);
                    if (t.ShortPath != null) ch.Short = new HidChannel(t.ShortPath, t.ShortIn, t.ShortOut);
                }
                catch (Exception ex) { if (log != null) log.AppendLine("    " + ex.Message); ch.Dispose(); continue; }
                using (ch)
                {
                    var indices = new List<byte>();
                    if (scan) { for (byte i = 1; i <= 6; i++) indices.Add(i); indices.Add(0xFF); }
                    else indices.AddRange(known.Keys.Concat(asleep).Distinct().Where(k => k.StartsWith(t.Path + "|")).Select(k => byte.Parse(k.Substring(t.Path.Length + 1))));

                    foreach (byte dev in indices)
                    {
                        string key = t.Path + "|" + dev;
                        DevInfo info;
                        try
                        {
                            if (!known.TryGetValue(key, out info) || scan)
                            {
                                info = Discover(ch, dev, log);
                                if (info == null) { known.Remove(key); asleep.Remove(key); continue; }
                                known[key] = info;
                            }
                            var s = new DeviceStatus { Key = "logi:" + key, Name = info.Name, Kind = info.Kind, Online = true, Updated = DateTime.Now };
                            ReadBattery(ch, dev, info, s);
                            last[key] = s;
                            seen.Add(key);
                            asleep.Remove(key);
                            if (log != null) log.AppendFormat("    -> {0}: {1}% carregando={2}\r\n", info.Name, s.Percent, s.Charging);
                        }
                        catch (HidppException ex)
                        {
                            if (log != null) log.AppendFormat("    dispositivo {0}: {1}\r\n", dev, ex.Message);
                            if (ex.Code == 0x09)
                            {
                                // pareado, mas dormindo: mostra o ícone apagado até ele acordar
                                asleep.Add(key);
                                if (!last.ContainsKey(key))
                                    last[key] = new DeviceStatus { Key = "logi:" + key, Name = known.ContainsKey(key) ? known[key].Name : "Mouse Logitech", Kind = known.ContainsKey(key) ? known[key].Kind : Kind.Mouse, Updated = DateTime.Now };
                            }
                            else if (ex.Code != 0) { known.Remove(key); asleep.Remove(key); last.Remove(key); }
                        }
                    }
                }
            }
            if (scan) nextScan = DateTime.Now.AddMinutes(10);

            // Dispositivo conhecido que não respondeu agora (dormindo): mantém o último valor por 15 min, apagado.
            var outList = new List<DeviceStatus>();
            foreach (var kv in last.ToList())
            {
                if (seen.Contains(kv.Key)) { outList.Add(kv.Value); continue; }
                if ((!known.ContainsKey(kv.Key) && !asleep.Contains(kv.Key)) || !targets.Any(t => kv.Key.StartsWith(t.Path + "|"))) { last.Remove(kv.Key); continue; }
                var old = kv.Value;
                // dormindo a bateria quase não muda: mantém o último % (apagado) até ele acordar
                old.Online = false; old.Asleep = true; old.Charging = false;
                outList.Add(old);
            }
            return outList;
        }
    }

    // ------------------------------------------------------------------ Bluetooth (bateria informada pelo Windows)
    static class BluetoothProvider
    {
        static Native.DEVPROPKEY BattKey = new Native.DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
        static readonly Regex MacRx = new Regex(@"DEV_([0-9A-F]{12})|&([0-9A-F]{12})_C0", RegexOptions.IgnoreCase);
        static readonly Regex Noise = new Regex(@"\s*(Hands-Free AG|Hands-Free|Transporte de Avrcp|Avrcp Transport|Stereo)\s*$", RegexOptions.IgnoreCase);

        static string Mac(string s) { var m = MacRx.Match(s); return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToUpperInvariant() : null; }

        // Conectado = algum ponto de áudio com o MAC do fone está ativo (estado 1) ou desativado pelo usuário (2).
        static Dictionary<string, bool> AudioConnections()
        {
            var map = new Dictionary<string, bool>();
            foreach (var flow in new[] { "Render", "Capture" })
            {
                using (var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\" + flow))
                {
                    if (root == null) continue;
                    foreach (var name in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (var ep = root.OpenSubKey(name))
                            using (var props = ep.OpenSubKey("Properties"))
                            {
                                if (props == null) continue;
                                var id = props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},2") as string;
                                if (id == null) continue;
                                string mac = Mac(id);
                                if (mac == null) continue;
                                int state = Convert.ToInt32(ep.GetValue("DeviceState", 0));
                                bool on = (state & 0x3) != 0;
                                bool prev;
                                map[mac] = map.TryGetValue(mac, out prev) ? prev || on : on;
                            }
                        }
                        catch { }
                    }
                }
            }
            return map;
        }

        // Propriedade {83DA6326-97A6-4088-9453-A1923F573B29} 15 dos nós BTHENUM\DEV_ / BTHLE\DEV_:
        // indicador de "conectado agora" (conferido na prática: True com o aparelho ligado, False quando está fora de alcance/desligado).
        static Native.DEVPROPKEY ConnKey = new Native.DEVPROPKEY { fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), pid = 15 };
        static Dictionary<string, bool> ConnectedFlags()
        {
            var map = new Dictionary<string, bool>();
            foreach (var enumerator in new[] { "BTHENUM", "BTHLE" })
            {
                IntPtr set = Native.SetupDiGetClassDevs(IntPtr.Zero, enumerator, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES);
                if (set == Native.INVALID) continue;
                try
                {
                    for (int i = 0; ; i++)
                    {
                        var dd = new Native.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA)) };
                        if (!Native.SetupDiEnumDeviceInfo(set, i, ref dd)) break;
                        uint type; int req; var buf = new byte[4];
                        if (!Native.SetupDiGetDevicePropertyW(set, ref dd, ref ConnKey, out type, buf, buf.Length, out req, 0) || type != 0x11 /*BOOLEAN*/) continue;
                        var sb = new StringBuilder(512);
                        Native.SetupDiGetDeviceInstanceIdW(set, ref dd, sb, sb.Capacity, out req);
                        string mac = Mac(sb.ToString());
                        if (mac != null && sb.ToString().IndexOf("\\DEV_", StringComparison.OrdinalIgnoreCase) > 0) map[mac] = buf[0] != 0;
                    }
                }
                finally { Native.SetupDiDestroyDeviceInfoList(set); }
            }
            return map;
        }

        public static List<DeviceStatus> Poll(string[] filters, StringBuilder log)
        {
            var conn = AudioConnections();
            var linked = ConnectedFlags();
            var byMac = new Dictionary<string, DeviceStatus>();
            foreach (var enumerator in new[] { "BTHENUM", "BTHLE" })
            {
                IntPtr set = Native.SetupDiGetClassDevs(IntPtr.Zero, enumerator, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_ALLCLASSES);
                if (set == Native.INVALID) continue;
                try
                {
                    for (int i = 0; ; i++)
                    {
                        var dd = new Native.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA)) };
                        if (!Native.SetupDiEnumDeviceInfo(set, i, ref dd)) break;
                        uint type; int req; var buf = new byte[8];
                        if (!Native.SetupDiGetDevicePropertyW(set, ref dd, ref BattKey, out type, buf, buf.Length, out req, 0) || req < 1) continue;
                        int pct = buf[0];

                        var sb = new StringBuilder(512);
                        Native.SetupDiGetDeviceInstanceIdW(set, ref dd, sb, sb.Capacity, out req);
                        string inst = sb.ToString(), mac = Mac(inst) ?? inst;

                        var nb = new byte[1024]; int rt;
                        string name = "";
                        if (Native.SetupDiGetDeviceRegistryPropertyW(set, ref dd, 0x0C /*FRIENDLYNAME*/, out rt, nb, nb.Length, out req) ||
                            Native.SetupDiGetDeviceRegistryPropertyW(set, ref dd, 0x00 /*DEVICEDESC*/, out rt, nb, nb.Length, out req))
                            name = Encoding.Unicode.GetString(nb, 0, Math.Max(0, req - 2)).TrimEnd('\0');
                        name = Noise.Replace(name, "");

                        bool wanted = filters.Any(f => f == "*" || name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
                        bool online;
                        // 1º: indicador de conexão do próprio Windows; 2º: ponto de áudio; sem nenhum dos dois, assume conectado
                        if (!linked.TryGetValue(mac, out online) && !conn.TryGetValue(mac, out online)) online = true;
                        if (log != null) log.AppendFormat("  BT {0} = {1}%  conectado={2}  mostrar={3}  [{4}]\r\n", name, pct, online, wanted, inst);
                        if (!wanted || byMac.ContainsKey(mac)) continue;
                        // Mesmo aparelho pareado mais de uma vez (ex.: teclado com vários canais Bluetooth, cada um com um MAC):
                        // mostra um só, preferindo o que está conectado.
                        var twin = byMac.Values.FirstOrDefault(d => d.Name == name);
                        if (twin != null) { if (twin.Online || !online) continue; byMac.Remove(twin.Key.Substring(3)); }

                        string low = name.ToLowerInvariant();
                        Kind k = Regex.IsMatch(low, "mouse|mx |pebble") ? Kind.Mouse : Regex.IsMatch(low, "keyboard|teclado|k86|keys") ? Kind.Keyboard : Kind.Headset;
                        byMac[mac] = new DeviceStatus { Key = "bt:" + mac, Name = name, Kind = k, Percent = online ? pct : -1, Online = online, Updated = DateTime.Now };
                    }
                }
                finally { Native.SetupDiDestroyDeviceInfoList(set); }
            }
            return byMac.Values.ToList();
        }
    }

    // ------------------------------------------------------------------ onde fica a bandeja/relógio em cada barra
    static class TrayLocator
    {
        // Retorna o X (pixels físicos) onde começa a área da bandeja/relógio, ou -1.
        public static int TrayLeft(IntPtr taskbar, bool primary)
        {
            var tb = Native.RectOf(taskbar);
            int best = int.MaxValue;
            try
            {
                var el = AutomationElement.FromHandle(taskbar);
                var all = el.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                foreach (AutomationElement e in all)
                {
                    string cls = e.Current.ClassName ?? "";
                    if (!cls.StartsWith("SystemTray.")) continue;
                    var r = e.Current.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 0 || r.Left < tb.Left || r.Right > tb.Right + 1) continue;
                    best = Math.Min(best, (int)r.Left);
                }
            }
            catch { }
            if (primary)
            {
                IntPtr tray = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
                if (tray != IntPtr.Zero)
                {
                    var r = Native.RectOf(tray);
                    if (r.Width > 0 && r.Left > tb.Left) best = Math.Min(best, r.Left);
                }
            }
            return best == int.MaxValue ? -1 : best;
        }
    }

    // ------------------------------------------------------------------ a janelinha sobre cada barra
    class TaskbarWidget : Form
    {
        public IntPtr Taskbar;
        List<DeviceStatus> items = new List<DeviceStatus>();
        bool hover, dark = true;
        int alert = 15;
        Native.RECT bar; int anchor;
        string lastSig = "";
        readonly ToolTip tip = new ToolTip { ShowAlways = true, InitialDelay = 300 };
        public event EventHandler RefreshRequested;
        public ContextMenuStrip PopupMenu;

        static readonly string TextFont = FontFamily.Families.Any(f => f.Name == "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
        static readonly string IconFont = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

        public TaskbarWidget()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            MouseEnter += (s, e) => { hover = true; Redraw(true); };
            MouseLeave += (s, e) => { hover = false; Redraw(true); };
            MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && PopupMenu != null) PopupMenu.Show(Cursor.Position);
                else if (e.Button == MouseButtons.Left && RefreshRequested != null) RefreshRequested(this, EventArgs.Empty);
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 /*LAYERED*/ | 0x80 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/ | 0x8 /*TOPMOST*/;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; }   // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            if (m.Msg == 0x02E0) { m.Result = IntPtr.Zero; return; } // WM_DPICHANGED: nós mesmos dimensionamos
            base.WndProc(ref m);
        }

        public void Apply(List<DeviceStatus> list, Native.RECT taskbarRect, int anchorX, bool darkTheme, int alertPct)
        {
            items = list; bar = taskbarRect; anchor = anchorX; dark = darkTheme; alert = alertPct;
            Redraw(false);
        }

        static string Glyph(Kind k) { return k == Kind.Keyboard ? "" : k == Kind.Headset ? "" : k == Kind.Mouse ? "" : ""; }

        void Redraw(bool force)
        {
            if (bar.Height <= 0 || items.Count == 0) return;
            string sig = string.Join("|", items.Select(i => i.Key + i.Percent + i.Charging + i.Online)) + bar.Left + "," + bar.Top + "," + bar.Width + "," + bar.Height + "," + anchor + dark + hover + alert + Gradient;
            if (!force && sig == lastSig) return;
            lastSig = sig;

            float s = bar.Height / 48f;
            int h = bar.Height;
            using (var fText = new Font(TextFont, 12f * s, GraphicsUnit.Pixel))
            using (var fIcon = new Font(IconFont, 15f * s, GraphicsUnit.Pixel))
            using (var fBolt = new Font(IconFont, 10f * s, GraphicsUnit.Pixel))
            using (var sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                float pad = 8 * s, gapIcon = 4 * s, gapItem = 12 * s;

                // medir
                var parts = new List<float[]>();
                float w = pad;
                using (var mb = new Bitmap(1, 1))
                using (var mg = Graphics.FromImage(mb))
                {
                    mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    foreach (var it in items)
                    {
                        float iw = mg.MeasureString(Glyph(it.Kind), fIcon, 1000, sf).Width;
                        float bw = it.Charging && it.Online ? mg.MeasureString("", fBolt, 1000, sf).Width + 1 * s : 0;
                        float tw = mg.MeasureString(Label(it), fText, 1000, sf).Width;
                        parts.Add(new[] { iw, bw, tw });
                        w += iw + gapIcon + bw + tw + gapItem;
                    }
                }
                w = w - gapItem + pad;
                int width = (int)Math.Ceiling(w);

                Color fg = dark ? Color.White : Color.FromArgb(255, 26, 26, 26);
                Color dim = Color.FromArgb(130, fg);
                Color red = dark ? Color.FromArgb(255, 255, 99, 99) : Color.FromArgb(255, 196, 43, 28);
                Color blue = dark ? Color.FromArgb(255, 76, 194, 255) : Color.FromArgb(255, 0, 95, 184);

                using (var bmp = new Bitmap(width, h, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(1, 0, 0, 0));    // alfa 1: invisível, mas recebe o mouse
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        if (hover)
                        {
                            float m = 4 * s;
                            using (var path = Rounded(new RectangleF(1, m, width - 2, h - 2 * m), 5 * s))
                            using (var b = new SolidBrush(dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0)))
                                g.FillPath(b, path);
                        }
                        float x = pad;
                        for (int i = 0; i < items.Count; i++)
                        {
                            var it = items[i]; var p = parts[i];
                            bool low = it.Online && it.Percent >= 0 && it.Percent <= alert && !it.Charging;
                            Color c = !it.Online || it.Percent < 0 ? dim
                                    : it.Charging ? blue                                   // carregando: % na mesma cor do raio
                                    : Gradient ? LevelColor(it.Percent, alert, dark) : low ? red : fg;
                            using (var b = new SolidBrush(!it.Online ? dim : fg)) g.DrawString(Glyph(it.Kind), fIcon, b, new RectangleF(x, 0, p[0] + 2, h), sf);
                            x += p[0] + gapIcon;
                            if (p[1] > 0) { using (var b = new SolidBrush(blue)) g.DrawString("", fBolt, b, new RectangleF(x, 0, p[1] + 2, h), sf); x += p[1]; }
                            using (var b = new SolidBrush(c)) g.DrawString(Label(it), fText, b, new RectangleF(x, 0, p[2] + 2, h), sf);
                            x += p[2] + gapItem;
                        }
                    }
                    int left = anchor - width - (int)(4 * s);
                    Push(bmp, left, bar.Top);
                }
            }

            tip.SetToolTip(this, string.Join("\n", items.Select(Describe)) + "\n\nClique: atualizar · Botão direito: opções");
        }

        // Cor gradual: vermelho até o alerta -> laranja -> amarelo -> verde em 100%.
        // Tons mais escuros no tema claro para continuar legível na barra branca.
        public static bool Gradient = true;
        static Color LevelColor(int pct, int alert, bool dark)
        {
            int[] at = { 0, alert, 35, 60, 100 };
            int[] rgb = dark ? new[] { 0xFF6363, 0xFF6363, 0xFF9F43, 0xFFD60A, 0x6CCB5F }
                             : new[] { 0xC42B1C, 0xC42B1C, 0xCA5010, 0x9D7A00, 0x107C10 };
            pct = Math.Max(0, Math.Min(100, pct));
            for (int i = 1; i < at.Length; i++)
            {
                if (pct > at[i] && i < at.Length - 1) continue;
                double t = at[i] == at[i - 1] ? 1 : Math.Max(0, Math.Min(1, (double)(pct - at[i - 1]) / (at[i] - at[i - 1])));
                Func<int, int, int> mix = (a, b) => (int)Math.Round(a + (b - a) * t);
                int c0 = rgb[i - 1], c1 = rgb[i];
                return Color.FromArgb(255, mix(c0 >> 16, c1 >> 16), mix((c0 >> 8) & 0xFF, (c1 >> 8) & 0xFF), mix(c0 & 0xFF, c1 & 0xFF));
            }
            return Color.FromArgb(255, Color.FromArgb(rgb[rgb.Length - 1]));
        }

        static string Label(DeviceStatus d) { return (d.Online || d.Asleep) && d.Percent >= 0 ? (d.Estimated ? "~" : "") + d.Percent + "%" : "--"; }

        static string Describe(DeviceStatus d)
        {
            string st = !d.Online ? (d.Asleep ? "dormindo" + (d.Percent >= 0 ? " (último: " + d.Percent + "%)" : "") : "desconectado") :
                        d.Percent < 0 ? "sem leitura" : d.Percent + "%" + (d.Estimated ? " (estimado pela tensão)" : "") + (d.Charging ? " · carregando" : "");
            return d.Name + ": " + st;
        }

        static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        void Push(Bitmap bmp, int x, int y)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero), mem = Native.CreateCompatibleDC(screen);
            IntPtr hb = bmp.GetHbitmap(Color.FromArgb(0)), old = Native.SelectObject(mem, hb);
            try
            {
                var size = new Native.SIZE(bmp.Width, bmp.Height); var src = new Native.POINT(0, 0); var dst = new Native.POINT(x, y);
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                Native.SelectObject(mem, old); Native.DeleteObject(hb); Native.DeleteDC(mem); Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // Mantém a janelinha logo ACIMA da barra (e abaixo de menus/flyouts que estejam acima dela).
        public void KeepAboveTaskbar()
        {
            IntPtr prev = Native.GetWindow(Taskbar, 3 /*GW_HWNDPREV*/);
            if (prev == Handle) return;
            Native.SetWindowPos(Handle, prev == IntPtr.Zero ? new IntPtr(-1) : prev, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 /*NOSIZE|NOMOVE|NOACTIVATE*/);
        }
    }

    // ------------------------------------------------------------------ orquestração
    class App : ApplicationContext
    {
        readonly Dictionary<IntPtr, TaskbarWidget> widgets = new Dictionary<IntPtr, TaskbarWidget>();
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 250 };
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem startup;
        readonly Control invoker = new Control();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly object sync = new object();
        Dictionary<IntPtr, int> anchors = new Dictionary<IntPtr, int>();
        List<DeviceStatus> devices = new List<DeviceStatus>();
        Config cfg = Config.Load();
        bool dark = true, forceLogi = true, exiting;
        DateTime nextTheme = DateTime.MinValue;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public App()
        {
            invoker.CreateControl();
            menu.Items.Add("Atualizar agora", null, (s, e) => RequestRefresh());
            startup = new ToolStripMenuItem("Iniciar com o Windows", null, (s, e) => ToggleStartup());
            menu.Items.Add(startup);
            menu.Items.Add("Editar configuração", null, (s, e) => Process.Start("notepad.exe", "\"" + Config.FilePath + "\""));
            menu.Items.Add("Abrir dispositivos Bluetooth", null, (s, e) => Process.Start("ms-settings:bluetooth"));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sair", null, (s, e) => Quit());
            menu.Opening += (s, e) => startup.Checked = StartupEnabled();

            tick.Tick += (s, e) => Layout();
            tick.Start();
            if (Program.Demo)   // --demo: valores falsos só para conferir o visual
            {
                devices = new List<DeviceStatus> {
                    new DeviceStatus { Key = "d1", Name = "100 (demo)", Kind = Kind.Mouse, Percent = 100, Online = true },
                    new DeviceStatus { Key = "d2", Name = "75 (demo)", Kind = Kind.Headset, Percent = 75, Charging = true, Online = true },
                    new DeviceStatus { Key = "logi:d3", Name = "50 dormindo (demo)", Kind = Kind.Mouse, Percent = 50, Online = false, Asleep = true },
                    new DeviceStatus { Key = "d4", Name = "30 (demo)", Kind = Kind.Headset, Percent = 30, Online = true },
                    new DeviceStatus { Key = "d5", Name = "12 (demo)", Kind = Kind.Mouse, Percent = 12, Online = true } };
                return;
            }
            var worker = new Thread(Worker) { IsBackground = true, Name = "poll" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        void RequestRefresh() { lock (sync) { forceLogi = true; cfg = Config.Load(); } wake.Set(); }

        static bool StartupEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("BateriaBarra") != null;
        }
        public static void SetStartup(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("BateriaBarra", "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue("BateriaBarra", false);
            }
        }
        void ToggleStartup() { SetStartup(!StartupEnabled()); }

        void Quit()
        {
            exiting = true; tick.Stop();
            foreach (var w in widgets.Values) w.Close();
            ExitThread();
        }

        void Worker()
        {
            var logi = new LogitechProvider();
            DateTime nextBt = DateTime.MinValue, nextLogi = DateTime.MinValue, nextTray = DateTime.MinValue;
            List<DeviceStatus> bt = new List<DeviceStatus>(), lg = new List<DeviceStatus>();
            while (!exiting)
            {
                Config c; bool force;
                lock (sync) { c = cfg; force = forceLogi; forceLogi = false; }
                bool changed = false;
                try
                {
                    if (force || DateTime.Now >= nextBt) { bt = BluetoothProvider.Poll(c.Bluetooth, null); nextBt = DateTime.Now.AddSeconds(c.BluetoothSeconds); changed = true; }
                }
                catch (Exception ex) { Log.Write("Bluetooth: " + ex); }
                try
                {
                    if (!c.Logitech) { if (lg.Count > 0) { lg = new List<DeviceStatus>(); changed = true; } }
                    else if (force || DateTime.Now >= nextLogi) { lg = logi.Poll(force, null); nextLogi = DateTime.Now.AddSeconds(logi.AnyAsleep ? 15 : c.LogitechSeconds); changed = true; }
                }
                catch (Exception ex) { Log.Write("Logitech: " + ex); nextLogi = DateTime.Now.AddSeconds(c.LogitechSeconds); }
                try
                {
                    if (DateTime.Now >= nextTray)
                    {
                        var map = new Dictionary<IntPtr, int>();
                        foreach (var tb in Native.Taskbars()) map[tb.Key] = TrayLocator.TrayLeft(tb.Key, tb.Value);
                        lock (sync) anchors = map;
                        nextTray = DateTime.Now.AddSeconds(5);
                    }
                }
                catch (Exception ex) { Log.Write("Bandeja: " + ex); }

                if (changed)
                {
                    // ordem fixa: Logitech primeiro (mouse), depois Bluetooth (fone)
                    var all = lg.OrderBy(d => d.Kind).Concat(bt.OrderBy(d => d.Name)).ToList();
                    History.Record(all);                                   // histórico guarda também as desconexões
                    // Bluetooth desconectado some da barra; mouse Logitech fica mesmo dormindo (apagado, com o último %)
                    var visible = all.Where(d => d.Online || d.Key.StartsWith("logi:")).ToList();
                    lock (sync) devices = visible;
                }
                wake.WaitOne(1000);
            }
        }

        static IntPtr FullscreenMonitor()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return IntPtr.Zero;
            string c = Native.ClassOf(fg);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return IntPtr.Zero;
            var r = Native.RectOf(fg); var m = Native.MonitorRect(fg);
            if (r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom) return Native.MonitorFromWindow(fg, 2);
            return IntPtr.Zero;
        }

        void Layout()
        {
            if (exiting) return;
            try
            {
                if (DateTime.Now >= nextTheme)
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                        dark = k == null || Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) == 0;
                    nextTheme = DateTime.Now.AddSeconds(5);
                }
                List<DeviceStatus> devs; Dictionary<IntPtr, int> anc; int alert;
                lock (sync) { devs = devices; anc = anchors; alert = cfg.Alert; TaskbarWidget.Gradient = cfg.Gradient; }

                var bars = Native.Taskbars();
                foreach (var gone in widgets.Keys.Where(k => !bars.Any(b => b.Key == k)).ToList())
                {
                    widgets[gone].Close(); widgets.Remove(gone);
                }
                IntPtr fsMon = FullscreenMonitor();

                foreach (var b in bars)
                {
                    TaskbarWidget w;
                    if (!widgets.TryGetValue(b.Key, out w))
                    {
                        w = new TaskbarWidget { Taskbar = b.Key, PopupMenu = menu };
                        w.RefreshRequested += (s, e) => RequestRefresh();
                        widgets[b.Key] = w;
                    }
                    var r = Native.RectOf(b.Key);
                    var mon = Native.MonitorRect(b.Key);
                    bool show = devs.Count > 0 && Native.IsWindowVisible(b.Key) && r.Height > 0 &&
                                r.Top >= mon.Top - 1 && r.Bottom <= mon.Bottom + 1 &&           // barra auto-ocultada fica fora da tela
                                Native.MonitorFromWindow(b.Key, 2) != fsMon;                    // jogo/vídeo em tela cheia
                    if (!show) { if (w.Visible) w.Hide(); continue; }

                    float sc = r.Height / 48f;
                    int a; if (!anc.TryGetValue(b.Key, out a) || a <= r.Left) a = r.Right - (int)((b.Value ? 330 : 120) * sc);
                    if (!w.Visible) w.Show();
                    w.Apply(devs, r, a, dark, alert);
                    w.KeepAboveTaskbar();
                }
            }
            catch (Exception ex) { Log.Write("Layout: " + ex); }
        }
    }

    static class Program
    {
        public static bool Demo;
        [STAThread]
        static void Main(string[] args)
        {
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));   // Per-Monitor v2: coordenadas físicas em todos os monitores

            if (args.Contains("--diag")) { Diag(); return; }
            if (args.Contains("--sniff")) { Sniff(); return; }
            if (args.Contains("--sem-inicializacao")) { App.SetStartup(false); return; }

            Demo = args.Contains("--demo");
            bool created;
            using (var mutex = new Mutex(true, Demo ? @"Local\BateriaBarraDemo" : @"Local\BateriaBarra", out created))
            {
                if (!created) return;   // já está rodando
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Write("UI: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("Fatal: " + e.ExceptionObject);
                Log.Write("iniciado");
                Application.Run(new App());
            }
        }

        [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, [Out] byte[] caps, ref ushort len, IntPtr pd);
        [DllImport("hid.dll")] static extern int HidP_GetButtonCaps(int type, [Out] byte[] caps, ref ushort len, IntPtr pd);

        // Escuta todas as coleções FF00 da Logitech ao mesmo tempo e manda pings por cada uma. Grava sniff.txt.
        static void Sniff()
        {
            var sb = new StringBuilder();
            var chans = new List<KeyValuePair<string, HidChannel>>();
            var writers = new Dictionary<string, HidChannel>();
            Guid g; Native.HidD_GetHidGuid(out g);
            IntPtr set = Native.SetupDiGetClassDevs(ref g, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
            for (int i = 0; ; i++)
            {
                var did = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA)) };
                if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did)) break;
                int req; Native.SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr det = Marshal.AllocHGlobal(req); Marshal.WriteInt32(det, 8);
                Native.SetupDiGetDeviceInterfaceDetail(set, ref did, det, req, out req, IntPtr.Zero);
                string path = Marshal.PtrToStringUni(det + 4); Marshal.FreeHGlobal(det);
                if (path.IndexOf("vid_046d", StringComparison.OrdinalIgnoreCase) < 0) continue;
                using (var h = Native.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    IntPtr pd; if (!Native.HidD_GetPreparsedData(h, out pd)) continue;
                    Native.HIDP_CAPS c; Native.HidP_GetCaps(pd, out c);
                    if (c.UsagePage == 0xFF00)
                    {
                        // ReportID das saídas (HIDP_VALUE_CAPS/BUTTON_CAPS: UsagePage ushort @0, ReportID byte @2; struct 72 bytes)
                        var ids = new List<string>();
                        foreach (int type in new[] { 0, 1 })
                        {
                            ushort n = 16; var vb = new byte[72 * 16];
                            if (HidP_GetValueCaps(type, vb, ref n, pd) == 0x110000) for (int k = 0; k < n; k++) ids.Add((type == 0 ? "in" : "out") + "V" + vb[k * 72 + 2].ToString("X2"));
                            n = 16; vb = new byte[72 * 16];
                            if (HidP_GetButtonCaps(type, vb, ref n, pd) == 0x110000) for (int k = 0; k < n; k++) ids.Add((type == 0 ? "in" : "out") + "B" + vb[k * 72 + 2].ToString("X2"));
                        }
                        string label = "usage" + c.Usage.ToString("X4") + "(" + c.InputReportByteLength + ")";
                        sb.AppendLine(label + " ids=" + string.Join(",", ids));
                        try
                        {
                            chans.Add(new KeyValuePair<string, HidChannel>(label, new HidChannel(path, c.InputReportByteLength, c.OutputReportByteLength)));
                            writers[label] = new HidChannel(path, c.InputReportByteLength, c.OutputReportByteLength);
                        }
                        catch (Exception ex) { sb.AppendLine("  " + ex.Message); }
                    }
                    Native.HidD_FreePreparsedData(pd);
                }
            }
            var lines = new List<string>(); var stop = false;
            var threads = chans.Select(kv => new Thread(() =>
            {
                var buf = new byte[kv.Value.InLen];
                while (!stop) if (kv.Value.Read(buf, 200)) lock (lines) lines.Add(DateTime.Now.ToString("ss.fff") + " " + kv.Key + " << " + BitConverter.ToString(buf));
            })).ToList();
            threads.ForEach(t => t.Start());
            Thread.Sleep(200);
            foreach (var kv in chans)
            {
                var ch = writers[kv.Key]; var r = new byte[ch.OutLen];
                byte rid = ch.OutLen == 7 ? (byte)0x10 : ch.OutLen == 20 ? (byte)0x11 : (byte)0x12;
                if (ch.OutLen != 20) continue;
                foreach (byte dev in new byte[] { 1, 2, 3, 4, 5, 6 })
                {
                    Array.Clear(r, 0, r.Length);
                    r[0] = rid; r[1] = dev; r[2] = 0; r[3] = 0x1D; r[6] = 0x5A;
                    if (ch.OutLen == 7 && dev == 0xFF) { r[2] = 0x81; r[3] = 0x02; r[6] = 0; }   // HID++1.0: ler registrador 0x02 do receptor
                    bool ok = ch.Write(r);
                    lock (lines) lines.Add(DateTime.Now.ToString("ss.fff") + " " + kv.Key + " >> " + BitConverter.ToString(r, 0, Math.Min(8, r.Length)) + (ok ? "" : " FALHOU " + Marshal.GetLastWin32Error()));
                    Thread.Sleep(400);
                }
            }
            Thread.Sleep(500); stop = true; threads.ForEach(t => t.Join());
            lock (lines) lines.ForEach(l => sb.AppendLine(l));
            File.WriteAllText(Path.Combine(Config.Dir, "sniff.txt"), sb.ToString());
        }

        // Diagnóstico: grava diag.txt ao lado do exe e sai.
        static void Diag()
        {
            var sb = new StringBuilder();
            sb.AppendLine("BateriaBarra --diag  " + DateTime.Now);
            var cfg = Config.Load();
            sb.AppendLine("== Bluetooth (filtro: " + string.Join(";", cfg.Bluetooth) + ")");
            try { foreach (var d in BluetoothProvider.Poll(cfg.Bluetooth, sb)) sb.AppendFormat("  => {0}: {1}% online={2}\r\n", d.Name, d.Percent, d.Online); }
            catch (Exception ex) { sb.AppendLine("  ERRO " + ex); }
            sb.AppendLine("== Logitech HID++");
            LogitechProvider.Trace = sb;
            try { foreach (var d in new LogitechProvider().Poll(true, sb)) sb.AppendFormat("  => {0}: {1}% carregando={2} online={3}\r\n", d.Name, d.Percent, d.Charging, d.Online); }
            catch (Exception ex) { sb.AppendLine("  ERRO " + ex); }
            sb.AppendLine("== Barras de tarefas");
            foreach (var tb in Native.Taskbars())
            {
                var r = Native.RectOf(tb.Key);
                sb.AppendFormat("  {0} rect={1},{2} {3}x{4} bandeja_x={5}\r\n", tb.Value ? "principal " : "secundária", r.Left, r.Top, r.Width, r.Height, TrayLocator.TrayLeft(tb.Key, tb.Value));
            }
            File.WriteAllText(Path.Combine(Config.Dir, "diag.txt"), sb.ToString(), new UTF8Encoding(true));
        }
    }
}
