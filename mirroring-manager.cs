using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MirroringManager
{
    static class Log
    {
        static readonly object Lock = new object();
        public static string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static void W(string s)
        {
            lock (Lock)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    string f = Path.Combine(Dir, "mirroring-manager.log");
                    if (File.Exists(f) && new FileInfo(f).Length > 2 * 1024 * 1024)
                    {
                        File.Copy(f, f + ".old", true);
                        File.Delete(f);
                    }
                    File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + s + "\r\n", Encoding.UTF8);
                }
                catch { }
            }
        }
    }

    static class Nv
    {
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr QI(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int D_Init();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int D_EnumDisp(uint i, out IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int D_OutId(IntPtr h, out uint outId);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int D_Name(IntPtr h, [MarshalAs(UnmanagedType.LPArray, SizeConst = 64)] byte[] name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int D_GpusFromDisp(IntPtr h, [Out] IntPtr[] gpus, out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int D_I2C(IntPtr gpu, ref I2CInfo info);

        [StructLayout(LayoutKind.Sequential)]
        struct I2CInfo
        {
            public uint version; public uint displayMask; public byte bIsDDCPort; public byte i2cDevAddress;
            public IntPtr pbI2cRegAddress; public uint regAddrSize; public IntPtr pbData; public uint cbSize;
            public uint i2cSpeed; public int i2cSpeedKhz; public byte portId; public uint bIsPortIdSet;
        }

        static T F<T>(uint id) where T : class
        {
            IntPtr p = QI(id);
            if (p == IntPtr.Zero) throw new Exception("nvapi QueryInterface failed 0x" + id.ToString("X8"));
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        static D_I2C rd, wr;
        static readonly object BusLock = new object();

        public class Output { public uint OutId; public IntPtr Gpu; public string Edid; public string GdiName; }

        public static List<Output> Init()
        {
            int st = F<D_Init>(0x0150E828)();
            if (st != 0) throw new Exception("NvAPI_Initialize=" + st);
            rd = F<D_I2C>(0x2FDE12C5); wr = F<D_I2C>(0xE812EB07);
            var enumD = F<D_EnumDisp>(0x9ABDD40D); var outId = F<D_OutId>(0xD995937E); var gfd = F<D_GpusFromDisp>(0x34EF9506); var name = F<D_Name>(0x22A78B05);
            var list = new List<Output>();
            for (uint i = 0; i < 16; i++)
            {
                IntPtr h; if (enumD(i, out h) != 0) break;
                var o = new Output();
                uint id; outId(h, out id); o.OutId = id;
                var g = new IntPtr[64]; uint c; gfd(h, g, out c); o.Gpu = g[0];
                var nb = new byte[64]; name(h, nb); o.GdiName = Encoding.ASCII.GetString(nb).TrimEnd('\0');
                o.Edid = Dc.EdidOfGdi(o.GdiName);
                list.Add(o);
            }
            return list;
        }

        static int Xfer(bool write, Output o, byte addr, byte[] reg, byte[] data)
        {
            var info = new I2CInfo();
            info.version = (uint)Marshal.SizeOf(typeof(I2CInfo)) | (3u << 16);
            info.displayMask = o.OutId; info.bIsDDCPort = 1; info.i2cDevAddress = addr;
            info.i2cSpeed = 0xFFFF; info.i2cSpeedKhz = 0;
            GCHandle hr = GCHandle.Alloc(reg ?? new byte[0], GCHandleType.Pinned);
            GCHandle hd = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                info.pbI2cRegAddress = reg == null ? IntPtr.Zero : hr.AddrOfPinnedObject();
                info.regAddrSize = reg == null ? 0u : (uint)reg.Length;
                info.pbData = hd.AddrOfPinnedObject(); info.cbSize = (uint)data.Length;
                return write ? wr(o.Gpu, ref info) : rd(o.Gpu, ref info);
            }
            finally { hr.Free(); hd.Free(); }
        }

        public static string ReadEdidId(Output o)
        {
            lock (BusLock)
            {
                foreach (byte reg in new byte[] { 0x08, 0x00 })
                {
                    var b = new byte[16];
                    int st = Xfer(false, o, 0xA0, new byte[] { reg }, b);
                    LastEdidRaw = "st=" + st + " reg=" + reg + " raw=" + BitConverter.ToString(b);
                    if (st != 0) continue;
                    int off = -1;
                    if (b[0] == 0x00 && b[1] == 0xFF && b[7] == 0x00) off = 8;
                    else if (reg == 0x08) off = 0;
                    if (off < 0) continue;
                    int raw = (b[off] << 8) | b[off + 1];
                    string mfg = "" + (char)(64 + ((raw >> 10) & 31)) + (char)(64 + ((raw >> 5) & 31)) + (char)(64 + (raw & 31));
                    return mfg + (b[off + 2] | (b[off + 3] << 8)).ToString("X4");
                }
                return "?";
            }
        }
        public static string LastEdidRaw = "";

        public enum Kind { Ok, Null, Error }
        public struct Reading { public Kind Kind; public int Value; public override string ToString() { return Kind == Kind.Ok ? "0x" + Value.ToString("X2") : Kind.ToString(); } }

        public static Reading ReadInput(Output o)
        {
            lock (BusLock)
            {
                var res = new Reading(); res.Kind = Kind.Error;
                byte[] q = new byte[] { 0x82, 0x01, 0x60, 0 };
                q[3] = (byte)(0x6E ^ 0x51 ^ q[0] ^ q[1] ^ q[2]);
                if (Xfer(true, o, 0x6E, new byte[] { 0x51 }, q) != 0) return res;
                Thread.Sleep(50);
                var r = new byte[12];
                if (Xfer(false, o, 0x6F, null, r) != 0) return res;
                if (r[0] == 0x6E && r[1] == 0x80) { res.Kind = Kind.Null; return res; }
                for (int i = 0; i + 7 < r.Length; i++)
                {
                    if (r[i] == 0x02 && r[i + 2] == 0x60 && r[i + 1] == 0x00)
                    {
                        res.Kind = Kind.Ok; res.Value = r[i + 7]; return res;
                    }
                }
                return res;
            }
        }
    }

    static class Dc
    {
        [StructLayout(LayoutKind.Sequential)] public struct LUID { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] public struct RATIONAL { public uint N, D; }
        [StructLayout(LayoutKind.Sequential)]
        public struct PATH_SOURCE { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }
        [StructLayout(LayoutKind.Sequential)]
        public struct PATH_TARGET
        {
            public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology; public uint rotation;
            public uint scaling; public RATIONAL refreshRate; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
        }
        [StructLayout(LayoutKind.Sequential)] public struct PATH_INFO { public PATH_SOURCE source; public PATH_TARGET target; public uint flags; }
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        public struct MODE_INFO
        {
            [FieldOffset(0)] public uint infoType; [FieldOffset(4)] public uint id; [FieldOffset(8)] public LUID adapterId;
            [FieldOffset(16)] public uint srcWidth; [FieldOffset(20)] public uint srcHeight; [FieldOffset(24)] public uint srcPixelFormat;
            [FieldOffset(28)] public int srcX; [FieldOffset(32)] public int srcY;
            [FieldOffset(16)] public ulong u0; [FieldOffset(24)] public ulong u1; [FieldOffset(32)] public ulong u2;
            [FieldOffset(40)] public ulong u3; [FieldOffset(48)] public ulong u4; [FieldOffset(56)] public ulong u5;
        }
        [StructLayout(LayoutKind.Sequential)] struct HEADER { public uint type; public uint size; public LUID adapterId; public uint id; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct TARGET_NAME
        {
            public HEADER header; public uint flags; public uint outputTechnology; public ushort edidManufactureId; public ushort edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
        }

        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths, ref uint numModes, [Out] MODE_INFO[] modes, IntPtr topologyId);
        [DllImport("user32.dll")] static extern int SetDisplayConfig(uint numPaths, [In] PATH_INFO[] paths, uint numModes, [In] MODE_INFO[] modes, uint flags);
        [DllImport("user32.dll")] static extern int SetDisplayConfig(uint numPaths, IntPtr paths, uint numModes, IntPtr modes, uint flags);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TARGET_NAME req);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SOURCE_NAME { public HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName; }
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SOURCE_NAME req);

        public static string GdiOf(PATH_INFO p)
        {
            var s = new SOURCE_NAME();
            s.header.type = 1; s.header.size = (uint)Marshal.SizeOf(typeof(SOURCE_NAME));
            s.header.adapterId = p.source.adapterId; s.header.id = p.source.id;
            return DisplayConfigGetDeviceInfo(ref s) == 0 ? s.viewGdiDeviceName : "?";
        }

        public static string EdidOfGdi(string gdi)
        {
            foreach (var p in Query().Paths) if (GdiOf(p) == gdi) return EdidOf(p);
            return "?";
        }

        const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        const uint SDC_APPLY = 0x80, SDC_USE_SUPPLIED = 0x20, SDC_ALLOW_CHANGES = 0x400, SDC_TOPOLOGY_EXTEND = 0x4, SDC_SAVE_TO_DATABASE = 0x200;

        public class Config { public PATH_INFO[] Paths; public MODE_INFO[] Modes; }

        public static Config Query()
        {
            uint np, nm;
            int r = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out np, out nm);
            if (r != 0) throw new Exception("GetDisplayConfigBufferSizes=" + r);
            var c = new Config { Paths = new PATH_INFO[np], Modes = new MODE_INFO[nm] };
            r = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, c.Paths, ref nm, c.Modes, IntPtr.Zero);
            if (r != 0) throw new Exception("QueryDisplayConfig=" + r);
            Array.Resize(ref c.Paths, (int)np); Array.Resize(ref c.Modes, (int)nm);
            return c;
        }

        public static string EdidOf(PATH_INFO p)
        {
            var t = new TARGET_NAME();
            t.header.type = 2;
            t.header.size = (uint)Marshal.SizeOf(typeof(TARGET_NAME));
            t.header.adapterId = p.target.adapterId; t.header.id = p.target.id;
            if (DisplayConfigGetDeviceInfo(ref t) != 0) return "?";
            int m = ((t.edidManufactureId & 0xFF) << 8) | (t.edidManufactureId >> 8);
            string mfg = "" + (char)(64 + ((m >> 10) & 31)) + (char)(64 + ((m >> 5) & 31)) + (char)(64 + (m & 31));
            return mfg + t.edidProductCodeId.ToString("X4");
        }

        public static string Describe(Config c)
        {
            var sb = new StringBuilder();
            foreach (var p in c.Paths) sb.Append("[" + EdidOf(p) + "] ");
            return sb.ToString().Trim();
        }

        public static bool IsActive(string edid)
        {
            foreach (var p in Query().Paths) if (EdidOf(p) == edid) return true;
            return false;
        }

        public static int Detach(string edid)
        {
            var c = Query();
            var keep = new List<PATH_INFO>();
            foreach (var p in c.Paths) if (EdidOf(p) != edid) keep.Add(p);
            if (keep.Count == c.Paths.Length) return -1;
            if (keep.Count == 0) return -2;
            var modes = (MODE_INFO[])c.Modes.Clone();
            int minX = int.MaxValue, minY = int.MaxValue;
            foreach (var p in keep)
            {
                var m = modes[p.source.modeInfoIdx];
                if (m.infoType == 1) { minX = Math.Min(minX, m.srcX); minY = Math.Min(minY, m.srcY); }
            }
            if (minX != int.MaxValue)
            {
                foreach (var p in keep)
                {
                    uint i = p.source.modeInfoIdx;
                    if (modes[i].infoType == 1) { modes[i].srcX -= minX; modes[i].srcY -= minY; }
                }
            }
            var arr = keep.ToArray();
            return SetDisplayConfig((uint)arr.Length, arr, (uint)modes.Length, modes, SDC_APPLY | SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES);
        }

        public static int Restore(Config saved)
        {
            int r = -1;
            if (saved != null)
                r = SetDisplayConfig((uint)saved.Paths.Length, saved.Paths, (uint)saved.Modes.Length, saved.Modes, SDC_APPLY | SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES);
            if (r != 0) r = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
            return r;
        }
    }

    class Mon
    {
        public string Edid;
        public string Name;
        public Nv.Output Out;
        public int Home = 0x0F;
        public bool Away;
        public bool DetachedByUs;
        public int NotHome, HomeOk;
        public DateTime? NonOkSince;
        public DateTime QuietUntil = DateTime.MinValue;
        public string Last = "";
    }

    class Engine
    {
        readonly List<Mon> mons = new List<Mon>();
        Dc.Config saved;
        volatile bool stop;
        Thread th;
        public string Status = "起動中";
        public volatile bool DisplayOff;
        DateTime graceUntil = DateTime.MinValue;
        public void SetDisplayState(bool on)
        {
            if (on)
            {
                graceUntil = DateTime.Now.AddSeconds(8);
                foreach (var m in mons) { m.NotHome = 0; m.NonOkSince = null; m.HomeOk = 0; }
            }
            DisplayOff = !on;
            Log.W("画面の電源: " + (on ? "オン (8秒後に検知再開)" : "オフ (検知を停止)"));
        }

        const int PollMs = 1000;
        const double NullAwaySec = 4.0;
        const int NotHomeAway = 2;
        const int HomeBack = 2;

        public void Start()
        {
            if (Dc.Query().Paths.Length < 2)
            {
                int rr = Dc.Restore(null);
                Log.W("起動時にモニターが外れていたので拡張表示に戻す r=" + rr);
                Thread.Sleep(1500);
            }
            var outs = Nv.Init();
            var cfg = Dc.Query();
            Log.W("起動: NVIDIA出力=" + outs.Count + " / 有効なモニター=" + Dc.Describe(cfg));
            var names = new Dictionary<string, string>();
            names["GSM5BB2"] = "LG ULTRAGEAR"; names["IOD44C1"] = "GD251UH";
            foreach (var o in outs)
            {
                if (o.Edid == "?") { Log.W("モニター特定失敗 outputId=0x" + o.OutId.ToString("X") + " gdi=" + o.GdiName); continue; }
                var m = new Mon { Edid = o.Edid, Out = o, Name = names.ContainsKey(o.Edid) ? names[o.Edid] : o.Edid };
                mons.Add(m);
                Log.W("監視対象: " + m.Name + " (" + m.Edid + ") outputId=0x" + o.OutId.ToString("X"));
            }
            if (cfg.Paths.Length >= 2) saved = cfg;
            th = new Thread(Loop) { IsBackground = true, Name = "poll" };
            th.Start();
        }

        public void Stop()
        {
            stop = true;
            if (th != null) th.Join(3000);
            foreach (var m in mons)
                if (m.DetachedByUs)
                {
                    int r = Dc.Restore(saved);
                    Log.W("終了時に復帰: " + m.Name + " r=" + r);
                    break;
                }
        }

        void Loop()
        {
            while (!stop)
            {
                try { Tick(); }
                catch (Exception e) { Log.W("例外: " + e.Message); }
                Thread.Sleep(PollMs);
            }
        }

        void Tick()
        {
            if (DisplayOff || DateTime.Now < graceUntil) { Status = DisplayOff ? "画面オフ中" : "待機中"; return; }
            var sb = new StringBuilder();
            foreach (var m in mons)
            {
                var r = Nv.ReadInput(m.Out);
                string s = r.ToString();
                if (s != m.Last) { Log.W(m.Name + ": " + s + (m.Away ? " (別入力中)" : "")); m.Last = s; }
                DateTime now = DateTime.Now;
                if (now < m.QuietUntil) { m.NotHome = 0; m.HomeOk = 0; m.NonOkSince = null; sb.Append(m.Name + ":" + (m.Away ? "別入力" : "このPC") + "  "); continue; }
                if (!m.Away)
                {
                    if (r.Kind == Nv.Kind.Ok) { m.NonOkSince = null; m.NotHome = (r.Value != m.Home) ? m.NotHome + 1 : 0; }
                    else { if (m.NonOkSince == null) m.NonOkSince = now; }
                    bool byValue = m.NotHome >= NotHomeAway;
                    bool bySilence = m.NonOkSince != null && (now - m.NonOkSince.Value).TotalSeconds >= NullAwaySec;
                    if (byValue || bySilence) GoAway(m, byValue ? "入力値=" + s : "応答なし継続");
                }
                else
                {
                    m.HomeOk = (r.Kind == Nv.Kind.Ok && r.Value == m.Home) ? m.HomeOk + 1 : 0;
                    if (m.HomeOk >= HomeBack) GoHome(m);
                }
                sb.Append(m.Name + ":" + (m.Away ? "別入力" : "このPC") + "  ");
            }
            Status = sb.ToString().Trim();
        }

        void GoAway(Mon m, string why)
        {
            m.Away = true; m.HomeOk = 0; m.NotHome = 0; m.NonOkSince = null;
            foreach (var x in mons) x.QuietUntil = DateTime.Now.AddSeconds(10);
            Log.W("■ 別入力を検知: " + m.Name + " (" + why + ")");
            bool othersActive = false;
            foreach (var o in mons) if (o != m && !o.Away) othersActive = true;
            if (!othersActive) { Log.W("他に表示中のモニターが無いので外さない"); return; }
            try
            {
                var cur = Dc.Query();
                if (cur.Paths.Length >= 2) saved = cur;
                int r = Dc.Detach(m.Edid);
                m.DetachedByUs = (r == 0);
                Log.W("デスクトップから外す: " + m.Name + " r=" + r + " → " + Dc.Describe(Dc.Query()));
            }
            catch (Exception e) { Log.W("外す処理で例外: " + e.Message); }
        }

        void GoHome(Mon m)
        {
            m.Away = false; m.HomeOk = 0; m.NotHome = 0; m.NonOkSince = null;
            foreach (var x in mons) x.QuietUntil = DateTime.Now.AddSeconds(10);
            Log.W("■ このPCへの復帰を検知: " + m.Name);
            if (!m.DetachedByUs) return;
            bool otherDetached = false;
            foreach (var o in mons) if (o != m && o.DetachedByUs) otherDetached = true;
            try
            {
                int r;
                if (otherDetached)
                {
                    r = Dc.Restore(saved);
                    foreach (var o in mons) if (o != m && o.DetachedByUs) Dc.Detach(o.Edid);
                }
                else r = Dc.Restore(saved);
                m.DetachedByUs = false;
                Log.W("デスクトップに戻す: " + m.Name + " r=" + r + " → " + Dc.Describe(Dc.Query()));
            }
            catch (Exception e) { Log.W("戻す処理で例外: " + e.Message); }
        }
    }

    class PowerWindow : NativeWindow
    {
        [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
        static Guid ConsoleDisplayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
        readonly Action<bool> onChange;
        public PowerWindow(Action<bool> cb)
        {
            onChange = cb;
            CreateHandle(new CreateParams { Caption = "MirroringManagerPower" });
            RegisterPowerSettingNotification(Handle, ref ConsoleDisplayState, 0);
        }
        [StructLayout(LayoutKind.Sequential)] struct PBS { public Guid PowerSetting; public int DataLength; public byte Data; }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0218 && (int)m.WParam == 0x8013)
            {
                var p = (PBS)Marshal.PtrToStructure(m.LParam, typeof(PBS));
                if (p.PowerSetting == ConsoleDisplayState) onChange(p.Data != 0);
            }
            base.WndProc(ref m);
        }
    }

    class TrayApp : ApplicationContext
    {
        PowerWindow power;
        readonly NotifyIcon icon;
        readonly Engine engine = new Engine();
        readonly System.Windows.Forms.Timer timer;

        public TrayApp()
        {
            icon = new NotifyIcon { Icon = LoadAppIcon(), Text = "mirroring-manager", Visible = true };
            var menu = new ContextMenuStrip();
            menu.Items.Add("ログを開く", null, (s, e) => { try { System.Diagnostics.Process.Start(Log.Dir); } catch { } });
            menu.Items.Add("終了", null, (s, e) => Quit());
            icon.ContextMenuStrip = menu;
            power = new PowerWindow(on => engine.SetDisplayState(on));
            try { engine.Start(); }
            catch (Exception e) { Log.W("起動失敗: " + e.Message); icon.Text = "mirroring-manager: 起動失敗"; }
            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, e) => { string t = "mirroring-manager " + engine.Status; icon.Text = t.Length > 63 ? t.Substring(0, 63) : t; };
            timer.Start();
        }

        static Icon LoadAppIcon()
        {
            try
            {
                using (var st = typeof(TrayApp).Assembly.GetManifestResourceStream("mirroring-manager.ico"))
                    if (st != null) return new Icon(st, SystemInformation.SmallIconSize);
            }
            catch { }
            return SystemIcons.Application;
        }

        void Quit()
        {
            timer.Stop();
            engine.Stop();
            icon.Visible = false;
            Log.W("終了");
            ExitThread();
        }
    }

    static class Program
    {
        static void DetachTest(string edid)
        {
            Log.W("=== detachtest " + edid);
            Nv.Output target = null;
            foreach (var o in Nv.Init()) { Log.W("output 0x" + o.OutId.ToString("X") + " gdi=" + o.GdiName + " edid=" + o.Edid); if (o.Edid == edid) target = o; }
            var saved = Dc.Query();
            Log.W("before: " + Dc.Describe(saved) + " read=" + (target == null ? "-" : Nv.ReadInput(target).ToString()));
            if (target == null) return;
            int r = Dc.Detach(edid);
            Log.W("detach r=" + r + " → " + Dc.Describe(Dc.Query()));
            for (int i = 0; i < 8; i++) { Thread.Sleep(700); Log.W("detached+" + i + " read=" + Nv.ReadInput(target) + " active=" + Dc.IsActive(edid)); }
            r = Dc.Restore(saved);
            Log.W("restore r=" + r + " → " + Dc.Describe(Dc.Query()));
            for (int i = 0; i < 4; i++) { Thread.Sleep(700); Log.W("restored+" + i + " read=" + Nv.ReadInput(target)); }
        }

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "/detachtest") { DetachTest(args[1]); return; }
            bool created;
            using (var mtx = new Mutex(true, "Local\\MirroringManager_SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
