// SPDX-License-Identifier: GPL-2.0-or-later
//
// Radio part of XBwake, for the slim Xbox Wireless Adapter (045E:02FE).
//
// The radio code is a port of parts of xone's transport/mt76.c (GPL-2.0-or-later,
// Severin von Wnuck-Lipinski and contributors), by way of xdongle's mt76.py
// (GPL-2.0-or-later, github.com/zfleeman/xbox-nano-wireless-adapter-fix).
// Ported to C# and changed for XBwake in December 2026.
//
// SAFETY: the chip's one-time-programmable eFuse is only ever READ. Firmware goes to
// the adapter's RAM only and is lost on unplug. It is Microsoft's own file, read from
// this PC; it is never copied or redistributed by this program.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

static class Log
{
    static readonly object gate = new object();
    static StreamWriter file;

    public static void Open(string mode)
    {
        string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + mode + ".log");
        file = new StreamWriter(path, false, new UTF8Encoding(false));
        file.AutoFlush = true;
        Write("log file: " + path);
    }

    public static void FileOnly(string s)
    {
        lock (gate) if (file != null) file.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s);
    }

    public static void Write(string s)
    {
        string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s;
        lock (gate)
        {
            Console.WriteLine(line);
            if (file != null) file.WriteLine(line);
        }
    }
}

class LabException : Exception { public LabException(string m) : base(m) { } }

class ReplugException : LabException
{
    public ReplugException() : base("the adapter still holds firmware from an earlier run. Unplug it, wait 5 seconds, plug it back in and run this again") { }
}

class DeviceGoneException : Exception { public DeviceGoneException(string m) : base(m) { } }

// ---------------------------------------------------------------------- Plug and Play
static class Pnp
{
    public const string AdapterPrefix = @"USB\VID_045E&PID_02FE\";
    // Must match DeviceInterfaceGUIDs in driver\xbox-wake-winusb.inf
    public static readonly Guid WakeInterface = new Guid("7b0c7c52-6f5e-4d0c-9d3b-2f0a51c6e8a4");
    static readonly Guid DevicePropSet = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");

    [StructLayout(LayoutKind.Sequential)]
    struct PropKey { public Guid fmtid; public uint pid; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_List_SizeW(out int len, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buf, int len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Locate_DevNodeW(out uint inst, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_DevNode_PropertyW(uint inst, ref PropKey key, out uint type, byte[] buf, ref int len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid cls, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string id, [Out] char[] buf, int len, uint flags);

    static List<string> Split(char[] buf)
    {
        return new List<string>(new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries));
    }

    // Every present device whose instance ID mentions Microsoft's vendor ID or GIP
    public static List<string> XboxDevices()
    {
        const uint present = 0x100;   // CM_GETIDLIST_FILTER_PRESENT
        var result = new List<string>();
        int len;
        if (CM_Get_Device_ID_List_SizeW(out len, null, present) != 0) return result;
        var buf = new char[len + 1024];
        if (CM_Get_Device_ID_ListW(null, buf, buf.Length, present) != 0) return result;
        foreach (string id in Split(buf))
        {
            string u = id.ToUpperInvariant();
            if (u.Contains("VID_045E") || u.Contains("XBOXGIP") || u.StartsWith(@"GIP\")) result.Add(u);
        }
        return result;
    }

    public static string AdapterId()
    {
        foreach (string id in XboxDevices())
            if (id.StartsWith(AdapterPrefix)) return id;
        return null;
    }

    internal static byte[] Prop(string id, uint pid)
    {
        uint inst;
        if (id == null || CM_Locate_DevNodeW(out inst, id, 0) != 0) return null;
        var key = new PropKey { fmtid = DevicePropSet, pid = pid };
        var buf = new byte[1024];
        int len = buf.Length;
        uint type;
        if (CM_Get_DevNode_PropertyW(inst, ref key, out type, buf, ref len, 0) != 0) return null;
        Array.Resize(ref buf, len);
        return buf;
    }

    public static string Service(string id)
    {
        byte[] b = Prop(id, 6);       // DEVPKEY_Device_Service
        return b == null ? "(none)" : Encoding.Unicode.GetString(b).TrimEnd('\0');
    }

    // Reading this does not wake the device
    public static string PowerState(string id)
    {
        byte[] b = Prop(id, 32);      // DEVPKEY_Device_PowerData, CM_POWER_DATA
        if (b == null || b.Length < 8) return "absent";
        int s = BitConverter.ToInt32(b, 4);
        return s >= 1 && s <= 4 ? "D" + (s - 1) : "unknown";
    }

    public static string WakeInterfacePath()
    {
        Guid g = WakeInterface;
        int len;
        if (CM_Get_Device_Interface_List_SizeW(out len, ref g, null, 0) != 0 || len < 2) return null;
        var buf = new char[len];
        if (CM_Get_Device_Interface_ListW(ref g, null, buf, len, 0) != 0) return null;
        List<string> l = Split(buf);
        return l.Count > 0 ? l[0] : null;
    }
}

// ---------------------------------------------------------------------- screen and sleep
static class Power
{
    public static volatile int Display = -1;    // 0 off, 1 on, 2 dimmed
    public static int Suspends, Resumes;
    public static Action<uint> Changed;         // 4 going to sleep, 18 awake, 7 awake and someone is there
    public static readonly ManualResetEvent DisplayOn = new ManualResetEvent(false);

    delegate uint NotifyCallback(IntPtr ctx, uint type, IntPtr setting);
    static readonly NotifyCallback displayCb = OnDisplay, sleepCb = OnSleep;   // kept alive

    [StructLayout(LayoutKind.Sequential)]
    struct SubscribeParams { public NotifyCallback cb; public IntPtr ctx; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ReasonContext { public uint version; public uint flags; [MarshalAs(UnmanagedType.LPWStr)] public string reason; }
    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Input { public uint type; public MouseInput mi; }

    [DllImport("powrprof.dll")]
    static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, ref SubscribeParams p, out IntPtr h);
    [DllImport("powrprof.dll")]
    static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref SubscribeParams p, out IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr PowerCreateRequest(ref ReasonContext ctx);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool PowerSetRequest(IntPtr h, int type);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool PowerClearRequest(IntPtr h, int type);
    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint n, Input[] inputs, int size);
    [DllImport("user32.dll")]
    static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")]
    static extern IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool wakeEventsOff);

    // Same as Start > Sleep. Returns once the PC is awake again.
    public static void Sleep()
    {
        if (!SetSuspendState(false, false, false)) throw new LabException("Windows refused to sleep, error " + Marshal.GetLastWin32Error());
    }

    static IntPtr request = IntPtr.Zero;
    static bool keep;

    static uint OnDisplay(IntPtr ctx, uint type, IntPtr setting)
    {
        if (setting == IntPtr.Zero) return 0;
        int state = Marshal.ReadInt32(setting, 20);   // POWERBROADCAST_SETTING: GUID, length, data
        Display = state;
        if (state == 0) DisplayOn.Reset(); else DisplayOn.Set();
        Log.Write("SCREEN " + (state == 0 ? "off" : state == 1 ? "on" : "dimmed"));
        // Windows drops the keep-running request when the user puts the PC to sleep
        if (state == 0 && keep && request != IntPtr.Zero) { PowerClearRequest(request, 3); PowerSetRequest(request, 3); }
        return 0;
    }

    static uint OnSleep(IntPtr ctx, uint type, IntPtr setting)
    {
        string s = type == 4 ? "suspend" : type == 7 ? "resume (user)" : type == 18 ? "resume (automatic)" : "event " + type;
        if (type == 4) Interlocked.Increment(ref Suspends);
        if (type == 7 || type == 18) Interlocked.Increment(ref Resumes);
        Log.Write("WINDOWS " + s);
        Action<uint> c = Changed;
        if (c != null) try { c(type); } catch (Exception ex) { Log.Write("sleep event: " + ex.Message); }
        return 0;
    }

    public static void Start(bool keepRunning)
    {
        var guid = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");  // GUID_CONSOLE_DISPLAY_STATE
        IntPtr h;
        var d = new SubscribeParams { cb = displayCb };
        uint e = PowerSettingRegisterNotification(ref guid, 2, ref d, out h);
        if (e != 0) Log.Write("warning: display notifications failed, error " + e);
        var s = new SubscribeParams { cb = sleepCb };
        e = PowerRegisterSuspendResumeNotification(2, ref s, out h);
        if (e != 0) Log.Write("warning: sleep notifications failed, error " + e);

        var rc = new ReasonContext { version = 0, flags = 1, reason = "XBwake" };
        request = PowerCreateRequest(ref rc);
        if (request == new IntPtr(-1)) { request = IntPtr.Zero; Log.Write("warning: no power request, error " + Marshal.GetLastWin32Error()); }
        else if (keepRunning)
        {
            keep = true;
            // Asks Windows not to freeze this process in Modern Standby (time-limited on battery)
            bool ok = PowerSetRequest(request, 3);    // PowerRequestExecutionRequired
            Log.Write("keep-running request: " + (ok ? "granted" : "refused, error " + Marshal.GetLastWin32Error()));
        }
    }

    // For the signed-in user's session: a service can't do this itself
    public static uint Nudge()
    {
        SetThreadExecutionState(0x80000000 | 1 | 2);     // keep the screen on while this program runs
        var i = new Input[2];
        i[0].mi.dx = 1; i[0].mi.flags = 1;
        i[1].mi.dx = -1; i[1].mi.flags = 1;
        return SendInput(2, i, Marshal.SizeOf(typeof(Input))) == 2 ? 0 : (uint)Math.Max(1, Marshal.GetLastWin32Error());
    }

}

// ---------------------------------------------------------------------- WinUSB
class UsbDevice : IDisposable
{
    const byte EpOut = 0x04;
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct Setup { public byte type, request; public ushort value, index, length; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr p, uint d, uint f, IntPtr t);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Initialize(SafeFileHandle h, out IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Free(IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_ControlTransfer(IntPtr usb, Setup s, byte[] buf, int len, out int done, IntPtr ov);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_WritePipe(IntPtr usb, byte pipe, byte[] buf, int len, out int done, IntPtr ov);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, byte[] buf, int len, out int done, IntPtr ov);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_AbortPipe(IntPtr usb, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_ResetPipe(IntPtr usb, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_SetPipePolicy(IntPtr usb, byte pipe, uint policy, int len, ref uint val);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_SetPowerPolicy(IntPtr usb, uint policy, int len, ref byte val);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_SetPowerPolicy(IntPtr usb, uint policy, int len, ref uint val);

    readonly SafeFileHandle file;
    IntPtr usb;
    readonly List<Thread> readers = new List<Thread>();
    volatile bool running, gone;
    readonly object outGate = new object();
    public event Action<byte, byte[]> Received;
    public bool Gone { get { return gone; } }

    public UsbDevice(string path)
    {
        file = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero);
        if (file.IsInvalid) throw new LabException("cannot open the adapter, error " + Marshal.GetLastWin32Error());
        if (!WinUsb_Initialize(file, out usb))
        {
            int e = Marshal.GetLastWin32Error();
            file.Dispose();
            throw new LabException("WinUsb_Initialize failed, error " + e);
        }
        uint ms = 1000;
        WinUsb_SetPipePolicy(usb, 0, 3, 4, ref ms);        // PIPE_TRANSFER_TIMEOUT
        WinUsb_SetPipePolicy(usb, EpOut, 3, 4, ref ms);
        AutoSuspend(false, 0);
    }

    static Exception Fail(string what, int err, ref bool gone)
    {
        // no such device, gen failure, bad command, device not connected, device removed
        if (err == 433 || err == 31 || err == 22 || err == 1167 || err == 1617 || err == 2)
        {
            gone = true;
            return new DeviceGoneException(what + ": the adapter left the bus, error " + err);
        }
        return new LabException(what + " failed, error " + err);
    }

    Exception Fail(string what)
    {
        bool g = false;
        Exception ex = Fail(what, Marshal.GetLastWin32Error(), ref g);
        if (g) gone = true;
        return ex;
    }

    public void AutoSuspend(bool enable, uint delayMs)
    {
        if (enable && !WinUsb_SetPowerPolicy(usb, 0x83, 4, ref delayMs)) throw Fail("SUSPEND_DELAY");
        byte on = enable ? (byte)1 : (byte)0;
        if (!WinUsb_SetPowerPolicy(usb, 0x81, 1, ref on) && enable) throw Fail("AUTO_SUSPEND");
    }

    public byte[] ControlIn(byte request, ushort value, ushort index, int length)
    {
        var buf = new byte[length];
        int n;
        var s = new Setup { type = 0xC0, request = request, value = value, index = index, length = (ushort)length };
        if (!WinUsb_ControlTransfer(usb, s, buf, length, out n, IntPtr.Zero)) throw Fail("control read");
        if (n != length) throw new LabException("short control read: " + n + " of " + length);
        return buf;
    }

    public void ControlOut(byte request, ushort value, ushort index, byte[] data)
    {
        int n;
        var s = new Setup { type = 0x40, request = request, value = value, index = index, length = (ushort)data.Length };
        if (!WinUsb_ControlTransfer(usb, s, data, data.Length, out n, IntPtr.Zero)) throw Fail("control write");
    }

    public void Write(byte[] data)
    {
        lock (outGate)
        {
            int n;
            if (!WinUsb_WritePipe(usb, EpOut, data, data.Length, out n, IntPtr.Zero)) throw Fail("bulk write");
            if (n != data.Length) throw new LabException("short bulk write");
        }
    }

    // Throws away whatever the adapter still wants to deliver. Only before StartReading.
    public void Drain()
    {
        var buf = new byte[0x8400];
        foreach (byte pipe in new byte[] { 0x84, 0x85 })
        {
            uint ms = 20;
            WinUsb_SetPipePolicy(usb, pipe, 3, 4, ref ms);
            Stopwatch w = Stopwatch.StartNew();
            int n;
            while (w.ElapsedMilliseconds < 250 && WinUsb_ReadPipe(usb, pipe, buf, buf.Length, out n, IntPtr.Zero)) { }
            ms = 0;
            WinUsb_SetPipePolicy(usb, pipe, 3, 4, ref ms);
        }
    }

    public void StartReading()
    {
        running = true;
        for (int i = 0; i < 4; i++) { AddReader(0x85, 0x0800); AddReader(0x84, 0x8400); }
    }

    void AddReader(byte pipe, int size)
    {
        var t = new Thread(delegate()
        {
            var buf = new byte[size];
            int errors = 0;
            while (running && !gone)
            {
                int n;
                if (WinUsb_ReadPipe(usb, pipe, buf, size, out n, IntPtr.Zero))
                {
                    errors = 0;
                    if (n == 0) continue;
                    var copy = new byte[n];
                    Buffer.BlockCopy(buf, 0, copy, 0, n);
                    Action<byte, byte[]> h = Received;
                    if (h != null) try { h(pipe, copy); } catch (Exception ex) { Log.Write("receive handler: " + ex.Message); }
                    continue;
                }
                int e = Marshal.GetLastWin32Error();
                if (!running) return;
                if (e == 995) { Thread.Sleep(50); continue; }   // cancelled, e.g. by a power change
                bool g = false;
                Fail("read", e, ref g);
                // A failed read can also be a stall, so only give up after repeats
                if (++errors >= 5) { if (g) gone = true; Log.Write("reader on pipe " + pipe.ToString("X2") + " stopped, error " + e); return; }
                WinUsb_ResetPipe(usb, pipe);
                Thread.Sleep(100);
            }
        });
        t.IsBackground = true;
        t.Start();
        readers.Add(t);
    }

    public void Dispose()
    {
        running = false;
        if (usb != IntPtr.Zero)
        {
            WinUsb_AbortPipe(usb, 0x84);
            WinUsb_AbortPipe(usb, 0x85);
            foreach (Thread t in readers) t.Join(1000);
            WinUsb_Free(usb);
            usb = IntPtr.Zero;
        }
        file.Dispose();
    }
}

// ---------------------------------------------------------------------- firmware file
class Firmware
{
    // The build in Microsoft's 1.0.46.1 package for 045E:02FE, the only one this was written for
    public const string KnownSha256 = "48084d9fa53b9bb04358f3bb127b7495dc8f7bb0b3ca1437bd24ef2b6eabdf66";
    public readonly byte[] Data;
    public readonly int Ilm, Dlm;
    public readonly string Build;

    public Firmware(string path)
    {
        Data = File.ReadAllBytes(path);
        if (Data.Length < 32) throw new LabException("firmware file is too small");
        using (SHA256 sha = SHA256.Create())
        {
            string h = BitConverter.ToString(sha.ComputeHash(Data)).Replace("-", "").ToLowerInvariant();
            if (h != KnownSha256) throw new LabException("unexpected firmware file, SHA-256 " + h);
        }
        Ilm = BitConverter.ToInt32(Data, 0);
        Dlm = BitConverter.ToInt32(Data, 4);
        Build = Encoding.ASCII.GetString(Data, 16, 16).TrimEnd('\0', '_');
        if (Ilm <= 0 || Dlm <= 0 || 32L + Ilm + Dlm != Data.Length) throw new LabException("firmware size does not match its header");
    }
}

// ---------------------------------------------------------------------- radio
partial class Radio
{
    const uint Cfg = 1u << 30;                 // register lives in the CFG space
    const uint FceDmaAddr = 0x0230, FceDmaLen = 0x0234, MacSysCtrl = 0x1004, RxFilter = 0x1400, BeaconTime = 0x1114;
    const uint EnableRxTx = 0x0C;

    class Channel { public byte Index, Band, Bandwidth, Group, Power; }

    readonly UsbDevice usb;
    public byte[] Address = new byte[6];
    Channel channel;
    static bool loadedByThisRun;
    public static bool AllowRestart;       // take over an adapter that already runs firmware, as xone does

    public Radio(UsbDevice u) { usb = u; }
    public int ChannelIndex { get { return channel == null ? -1 : channel.Index; } }

    // ---- registers
    public uint Read(uint addr)
    {
        byte req = (addr & Cfg) != 0 ? (byte)0x47 : (byte)0x07;
        addr &= ~Cfg;
        return BitConverter.ToUInt32(usb.ControlIn(req, (ushort)(addr >> 16), (ushort)addr, 4), 0);
    }

    public void Write(uint addr, uint val)
    {
        byte req = (addr & Cfg) != 0 ? (byte)0x46 : (byte)0x06;
        addr &= ~Cfg;
        usb.ControlOut(req, (ushort)(addr >> 16), (ushort)addr, BitConverter.GetBytes(val));
    }

    bool Poll(uint addr, uint mask, uint val)
    {
        for (int i = 0; i < 50; i++)
        {
            if ((Read(addr) & mask) == val) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    // Mode bits 7:6 are cleared, which selects READ. This never writes the eFuse.
    byte[] ReadEfuse(uint addr, int length)
    {
        uint ctrl = Read(0x24);
        ctrl &= ~(0x03FF0000u | 0x000000C0u);
        ctrl |= (1u << 30) | (((addr & ~0x0Fu) << 16) & 0x03FF0000u);
        Write(0x24, ctrl);
        if (!Poll(0x24, 1u << 30, 0)) throw new LabException("eFuse read timed out");
        var o = new byte[length];
        for (int i = 0; i < length; i += 4)
        {
            byte[] v = BitConverter.GetBytes(Read(0x28 + (addr & 0x0C) + (uint)i));
            Buffer.BlockCopy(v, 0, o, i, Math.Min(4, length - i));
        }
        return o;
    }

    // ---- MCU commands
    public static byte[] Frame(byte[] payload, uint info)
    {
        int len = (payload.Length + 3) & ~3;
        var b = new byte[4 + len + 4];
        BitConverter.GetBytes(info | (uint)len).CopyTo(b, 0);
        payload.CopyTo(b, 4);
        return b;
    }

    public static byte[] Command(byte cmd, byte[] payload)
    {
        return Frame(payload, (1u << 30) | (2u << 27) | ((uint)cmd << 20));
    }

    static byte[] Join(params object[] parts)
    {
        var m = new MemoryStream();
        foreach (object p in parts)
        {
            byte[] b = p as byte[];
            if (b == null) b = p is byte ? new[] { (byte)p } : p is ushort ? BitConverter.GetBytes((ushort)p) : BitConverter.GetBytes((uint)p);
            m.Write(b, 0, b.Length);
        }
        return m.ToArray();
    }

    void Send(byte cmd, params object[] parts) { usb.Write(Command(cmd, Join(parts))); }
    void Ms(uint cmd, params object[] parts) { Send(3, cmd, Join(parts)); }          // Microsoft-firmware commands
    void Burst(uint addr, byte[] data) { Send(8, addr + 0x410000u, data); }
    void PowerMode(uint mode) { Send(20, mode); }                                   // 0x30 off, 0x31 on, 0x32 off + auto wake
    public void Led(uint mode) { Send(16, mode); }                                  // 0 blink, 1 on, 2 off
    void WowEnable(bool on) { Send(24, 1u, on ? (byte)1 : (byte)0, channel.Index); }
    void WowTraffic(bool toHost) { Send(24, 3u, toHost ? (byte)1 : (byte)0); }

    void Switch(Channel c, bool scan)
    {
        var m = new byte[20];
        m[0] = c.Index; m[4] = 1; m[5] = 1; m[16] = c.Bandwidth; m[17] = c.Power; m[18] = scan ? (byte)1 : (byte)0;
        Send(30, m);
        Thread.Sleep(50);           // piled-up commands can hang the chip
    }

    // ---- firmware
    void SendPart(uint offset, byte[] fw, int start, int length)
    {
        const int chunk = 0x3800;
        for (int pos = 0; pos < length; pos += chunk)
        {
            var part = new byte[Math.Min(chunk, length - pos)];
            Buffer.BlockCopy(fw, start + pos, part, 0, part.Length);
            uint len = (uint)((part.Length + 3) & ~3);
            Write(FceDmaAddr | Cfg, offset + (uint)pos);
            Write(FceDmaLen | Cfg, len << 16);
            usb.Write(Command(0, part));
            if (!Poll(FceDmaLen | Cfg, 0xFFFFFFFF, 0xC0000000u | (len << 16)))
                throw new LabException("firmware block at 0x" + (offset + pos).ToString("X") + " was not acknowledged");
        }
    }

    void StartMcu()
    {
        Write(0x0130 | Cfg, Read(0x0130 | Cfg) & ~(1u << 19));
        usb.ControlOut(1, 0x12, 0, new byte[0]);
    }

    // What the previous driver left in the chip. Reads only. Controllers paired with that
    // driver look for its address, so this program has to use the same one.
    byte[] inherited;

    byte[] ReadBytes(uint addr, int length)
    {
        var o = new byte[length];
        for (int i = 0; i < length; i += 4) BitConverter.GetBytes(Read(addr + (uint)i)).CopyTo(o, i);
        return o;
    }

    // The address Microsoft's driver uses, kept for when the chip has lost it
    public static Func<byte[]> Recall;
    public static Action<byte[]> Remember;
    static bool Same(byte[] a, byte[] b) { return BitConverter.ToString(a) == BitConverter.ToString(b); }

    public void Inspect()
    {
        byte[] mac = ReadBytes(0x1008, 8);
        var a = new byte[6];
        Buffer.BlockCopy(mac, 0, a, 0, 6);
        bool empty = Array.TrueForAll(a, delegate(byte x) { return x == 0; }) || Array.TrueForAll(a, delegate(byte x) { return x == 0xFF; });
        inherited = empty || (a[0] & 1) != 0 ? null : a;
    }

    // xone's quiesce and firmware reset. Afterwards the adapter waits for firmware again.
    public void Reset(bool drain)
    {
        uint before = Read(FceDmaAddr | Cfg);
        Write(MacSysCtrl, 0);
        Thread.Sleep(20);
        if (drain) usb.Drain();
        usb.ControlOut(1, 0x01, 0, new byte[0]);
        Thread.Sleep(10);
        if (!Poll(FceDmaAddr | Cfg, 1, 0)) throw new LabException("the adapter did not reset");
        uint after = Read(FceDmaAddr | Cfg);
        Write(FceDmaAddr | Cfg, 0);
        Log.Write("adapter reset; firmware register " + before.ToString("X8") + " -> " + after.ToString("X8") + " -> " + Read(FceDmaAddr | Cfg).ToString("X8"));
    }

    public void LoadFirmware(Firmware fw)
    {
        if (Read(FceDmaAddr | Cfg) != 0)
        {
            // Restarting a chip that another driver or run left in an unknown state can stall it
            if (!loadedByThisRun && !AllowRestart) throw new ReplugException();
            if (loadedByThisRun)
            {
                Log.Write("firmware is already in the adapter; restarting it");
                StartMcu();
                if (!Poll(FceDmaAddr | Cfg, 0x80000000, 0x80000000)) throw new LabException("adapter restart timed out");
                Thread.Sleep(500);
                return;
            }
            Reset(true);
        }
        Log.Write("loading Microsoft firmware build " + fw.Build + " into the adapter's RAM");
        Write(0x9018 | Cfg, (1u << 22) | (1u << 23));
        Write(0x0800, 1);
        Write(0x09A0, 0x00400230);
        Write(0x09A4, 1);
        Write(0x09A8, 1);
        Write(0x09C4, 0x44);
        Write(0x0A6C, 3);
        SendPart(0x080000, fw.Data, 32, fw.Ilm);
        SendPart(0x110800, fw.Data, 32 + fw.Ilm, fw.Dlm);
        Write(FceDmaAddr | Cfg, 0);
        loadedByThisRun = true;
        StartMcu();
        Thread.Sleep(500);          // the chip can drop off the bus here while it starts
        if (!Poll(FceDmaAddr | Cfg, 1, 1)) throw new LabException("firmware did not start");
    }

    // ---- bring-up
    static readonly uint[] InitRegs = {
        0x1004, 0x03, 0x0238, 0, 0x1004, 0, 0x1204, 0, 0x0070, 0x6B006464, 0x0208, 0x70,
        0x0214, 0x2273, 0x0218, 0x2344, 0x021C, 0x34AA, 0x0230, 0x041200, 0x0250, 0,
        0x0400, 0x080C00, 0x0408, 0x1FBF1F1F, 0x0800, 0x01, 0x1004, 0x0C, 0x1404, 0x13,
        0x1018, 0x3E3FFF, 0x1030, 0xFFFC9855, 0x1034, 0xFF, 0x1104, 0x0109, 0x1204, 0,
        0x1300, 0x064320, 0x1304, 0x0A4700, 0x1308, 0x043238, 0x130C, 0x03212F,
        0x1328, 0x150F0F, 0x1330, 0x101001, 0x1334, 0x010000, 0x1340, 0x10583F,
        0x1348, 0x0A0F90, 0x134C, 0x47D01F0F, 0x1364, 0x03F40003, 0x1368, 0x03F40003,
        0x136C, 0x01742004, 0x1374, 0x01742004, 0x1378, 0x03F42084, 0x1380, 0x2C00DC,
        0x13A8, 0x22160A00, 0x13AC, 0x22160A76, 0x13B0, 0x3F3F1818, 0x13C0, 0x0606,
        0x13EC, 0x060FFF, 0x1400, 0x017F17, 0x1408, 0x017F, 0x140C, 0x8003, 0x150C, 0x02,
        0x1608, 0x02, 0x13E0, 0xE3F42004, 0x13E4, 0xE3F42084, 0x13E8, 0xE3F42104,
        0x1264, 0, 0x1228, 0xEE000000, 0x122C, 0xEE000000, 0x13A0, 0x0F3C3C3C,
        0x13A4, 0x0F3C3C3C, 0x0404, 0x1EFEBCF5, 0x0A38, 0x0A, 0x0504, 0x7F000000,
        0x050C, 0x1A800000, 0x1100, 0x33A40E0A, 0x080C, 0x03FF0223, 0x1344, 0,
        0x1114, 0x0640, 0x141C, 0xF0E4, 0x110C, 0x015F };

    void CalibrateCrystal()
    {
        byte[] t = ReadEfuse(0x9E, 4);
        int val = (t[3] << 8) | t[2];
        int offset = val & 0x7F;
        if ((val & 0xFF) == 0xFF) offset = 0;
        else if ((val & 0x80) != 0) offset = -offset;
        val >>= 8;
        if (val == 0 || val == 0xFF)
        {
            t = ReadEfuse(0x3A, 4);
            val = t[2];
            if (val == 0 || val == 0xFF) val = 0x14;
        }
        uint v = (uint)((val & 0x7F) + offset) & 0xFFFF;
        Write(0x0114 | Cfg, (Read(0x0114 | Cfg) & ~0x7F00u) | (v << 8));
        Write(0x0118 | Cfg, 0x7F00);
        Write(0x0020, 0x0091A7FF);
    }

    void CalibrateRadio()
    {
        Write(0x2320, 0x18365EFA);
        Write(0x2324, 0x18365EFA);
        Write(MacSysCtrl, 0);
        Write(0x0504, 0);
        Write(0x050C, 0);
        foreach (uint[] cal in new[] { new uint[] { 2, 0 }, new uint[] { 3, 1 }, new uint[] { 4, 0 } })
        {
            Send(31, cal[0], cal[1]);
            Thread.Sleep(50);
        }
        Write(MacSysCtrl, EnableRxTx);
    }

    byte ChannelPower(Channel c)
    {
        int idx = c.Bandwidth == 0 ? 4 : 5;
        byte[] e = ReadEfuse(c.Bandwidth == 0 ? 0x56u : 0x62u + c.Group * 5u, 8);
        int target = e[idx], off = e[idx + c.Band];
        if ((off & 0x80) == 0) return (byte)target;
        return (byte)((off & 0x40) != 0 ? target + (off & 0x3F) : target - (off & 0x3F));
    }

    public void Init()
    {
        Inspect();      // readable only once firmware runs, and before anything here writes to it
        Send(1, 1u, 1u);
        PowerMode(0x31);
        Send(2, new byte[] { 2, 0, 0, 0 });
        for (int i = 0; i < InitRegs.Length; i += 2) Write(InitRegs[i], InitRegs[i + 1]);
        CalibrateCrystal();

        Address = ReadEfuse(0x04, 6);
        FactoryAddress = (byte[])Address.Clone();
        if (Address[0] != 0x62) { Address[0] = 0x62; Address[1] = 0x45; Address[2] = 0xBD; }  // controllers expect this prefix
        Log.Write("address from the chip: " + Frames.Tail(Address) + "; left by the previous driver: " + (inherited == null ? "none" : Frames.Tail(inherited)));
        // A freshly started chip holds its own address, or none. That says nothing about the controller.
        if (inherited != null && (Same(inherited, FactoryAddress) || Same(inherited, Address))) inherited = null;
        if (inherited == null && Recall != null && (inherited = Recall()) != null) Log.Write("using the remembered address " + Frames.Tail(inherited));
        else if (inherited != null && Remember != null) Remember(inherited);
        if (inherited != null) Address = inherited;
        Burst(0x1008, Address);
        Burst(0x1010, Address);
        Ms(0, Address);
        Ms(5, 64u);
        CalibrateRadio();

        // index, band, bandwidth, group, same table and order as xone
        byte[,] t = { {0x01,1,0,0},{0x06,2,0,0},{0x0B,3,0,0},{0x24,1,1,1},{0x28,1,1,1},{0x2C,2,1,1},
                      {0x30,2,1,1},{0x95,1,2,5},{0x99,1,2,5},{0x9D,2,2,5},{0xA1,2,2,5},{0xA5,2,2,5} };
        var scan = new List<byte> { 0x01, 0x06, 0x0B, 0x24, 0x2C, 0x95, 0x9D };
        var all = new List<Channel>();
        Write(RxFilter, 0x014F13);
        channel = null;
        for (int i = 0; i < t.GetLength(0); i++)
        {
            var c = new Channel { Index = t[i, 0], Band = t[i, 1], Bandwidth = t[i, 2], Group = t[i, 3] };
            c.Power = ChannelPower(c);
            all.Add(c);
            Switch(c, scan.Contains(c.Index));
            if (c.Power > (channel == null ? 0 : channel.Power)) channel = c;
        }
        if (channel == null) channel = all[all.Count - 1];
        Write(RxFilter, 0x017F17);
        Switch(channel, true);
        PowerMode(0x30);
        Thread.Sleep(50);
        PowerMode(0x31);
        Switch(channel, false);
        var cand = new List<object> { 1u, (uint)channel.Index, (uint)(all.Count - 1) };
        foreach (Channel c in all) if (c != channel) cand.Add((uint)c.Index);
        Ms(7, cand.ToArray());
        Thread.Sleep(1000);         // mandatory after a channel change

        WowTraffic(false);
        WowEnable(false);
        Beacon(false);
        Led(1);
    }

    public byte[] FactoryAddress;

    // The beacon is how a paired controller finds the adapter
    public void Beacon(bool pairing)
    {
        Write(RxFilter, pairing ? 0x014F13u : 0x017F17u);
        byte[] mgmt = Join((ushort)0x0080, (ushort)0, new byte[] { 255, 255, 255, 255, 255, 255 }, Address, Address, (ushort)0,
                           0u, 0u, (ushort)100, (ushort)0xC631,
                           new byte[] { 0, 0, 0xDD, 0x10, 0, 0x50, 0xF2, 0x11, 1, 0x10, pairing ? (byte)1 : (byte)0,
                                        0xA5, 0x30, 0x99, channel.Index, 0, 0, 0, 0, 0 });
        byte[] txwi = Join((ushort)0x08, (ushort)(1 << 13), (byte)2, (byte)0, (ushort)mgmt.Length, 0u, 0u, 0u);
        Burst(0xC000, Join(txwi, mgmt));
        Write(BeaconTime, 0x001F0640);
    }

    // Free choice of the same steps, for comparing settings
    public void ArmCustom(bool mac, bool wow, bool toHost, bool autoWakePower)
    {
        if (!mac) Write(MacSysCtrl, 0);
        if (wow) { WowEnable(true); WowTraffic(toHost); }
        if (autoWakePower) PowerMode(0x32);
    }

    // xone's system-resume sequence
    public void DisarmWake()
    {
        WowTraffic(false);
        WowEnable(false);
        PowerMode(0x31);
        CalibrateRadio();
        Switch(channel, false);
        Thread.Sleep(1000);
        Beacon(false);
        Write(MacSysCtrl, EnableRxTx);
    }
}

// ---------------------------------------------------------------------- received frames
static class Frames
{
    static ushort U16(byte[] b, int o) { return BitConverter.ToUInt16(b, o); }

    public static string Mac(byte[] a) { return BitConverter.ToString(a).Replace("-", ":").ToLowerInvariant(); }

    // For the log: enough to compare two addresses, without recording the whole one
    public static string Tail(byte[] a) { return "*" + Mac(a).Substring(12); }

    // Splits a received management frame; null if it is anything else
    public static byte[][] Management(byte pipe, byte[] b)
    {
        const int f = 36;
        if (pipe != 0x84 || b.Length < f + 24 || (b[f] & 0x0C) != 0) return null;
        var to = new byte[6]; var from = new byte[6]; var body = new byte[b.Length - f - 24];
        Buffer.BlockCopy(b, f + 4, to, 0, 6);
        Buffer.BlockCopy(b, f + 10, from, 0, 6);
        Buffer.BlockCopy(b, f + 24, body, 0, body.Length);
        return new[] { new[] { (byte)(b[f] & 0xFC) }, to, from, body };
    }

    // True for a request to connect (type 00) sent to this adapter. Requests to other adapters nearby don't count.
    public static bool ConnectRequest(byte pipe, byte[] b, byte[] own)
    {
        byte[][] m = Management(pipe, b);
        return m != null && m[0][0] == 0 && Mac(m[1]) == Mac(own);
    }

    // True for a frame from a controller whose address starts with 7E:ED, in either wrapping. Seen on the
    // controller this was written with; others may differ, so nothing may depend on this alone.
    public static bool FromController(byte pipe, byte[] b)
    {
        int f = pipe == 0x84 ? 36 : 40;
        return b.Length >= f + 16 && b[f + 10] == 0x7E && b[f + 11] == 0xED;
    }

    public static int Event(byte pipe, byte[] b)
    {
        if (pipe != 0x85 || b.Length < 4) return -1;
        uint info = BitConverter.ToUInt32(b, 0);
        return ((info >> 27) & 7) == 1 && ((info >> 16) & 15) == 0 ? (int)((info >> 20) & 15) : -1;
    }

    // Short label for counting what arrives
    public static string Kind(byte pipe, byte[] b)
    {
        if (b.Length < 4) return pipe.ToString("X2") + " short";
        uint info = BitConverter.ToUInt32(b, 0);
        string s = pipe.ToString("X2") + " port " + ((info >> 27) & 7) + " seq " + ((info >> 16) & 15) + " event " + ((info >> 20) & 15).ToString("X");
        return pipe == 0x84 && b.Length >= 38 ? s + " frame " + (U16(b, 36) & 0xFC).ToString("X2") : s;
    }

}

// ---------------------------------------------------------------------- listening while the PC sleeps
static class Listener
{
    static readonly ManualResetEvent quit = new ManualResetEvent(false);

    internal static UsbDevice Open()
    {
        string path = Pnp.WakeInterfacePath();
        for (int i = 0; i < 50 && path == null; i++) { Thread.Sleep(100); path = Pnp.WakeInterfacePath(); }
        if (path == null) throw new LabException("the adapter is not on the XBwake driver");
        return new UsbDevice(path);
    }

    // The sleep button: get the adapter listening, sleep, and let go of it after waking.
    // "dry" does everything except sleeping.
    internal const string ButtonPressed = "the Xbox button was pressed";
    internal static void RequestStop() { quit.Set(); }

    static void Tell(bool who, int caller) { if (who) Log.Write("CALLER: " + (caller == 1 ? "nano" : caller == 2 ? "other" : "none")); }

    internal static void SleepNow(Firmware fw, bool dry, bool quiet, bool who)
    {
        Stopwatch w = Stopwatch.StartNew();
        Power.Start(false);
        using (UsbDevice usb = Open())
        {
            var radio = new Radio(usb);
            radio.LoadFirmware(fw);
            long heard = 0;
            int pressed = 0, caller = 0;        // 1 needs Nano mode, 2 any other
            HashSet<string> nanos = who ? NanoList.Load() : new HashSet<string>();
            usb.Received += delegate(byte pipe, byte[] b)
            {
                bool asks = Frames.ConnectRequest(pipe, b, radio.Address);
                byte[][] m = who ? Frames.Management(pipe, b) : null;
                if (m != null && nanos.Contains(Frames.Mac(m[2]))) Interlocked.Exchange(ref caller, 1);
                else if (asks) Interlocked.CompareExchange(ref caller, 2, 0);
                if (!asks && !Frames.FromController(pipe, b)) return;
                Interlocked.Exchange(ref heard, w.ElapsedMilliseconds);
                if (asks) Interlocked.Exchange(ref pressed, 1);
                Log.FileOnly("controller: " + Frames.Kind(pipe, b) + (asks ? ", asks to connect" : ""));
            };
            usb.StartReading();
            radio.Init();
            Log.Write("adapter ready, address " + Frames.Tail(radio.Address) + ", channel " + radio.ChannelIndex);
            if (quiet)
            {
                // The controller goes off when the PC sleeps, so one that asks to connect now was
                // just switched on by someone who wants the PC on.
                long from = w.ElapsedMilliseconds;
                while (w.ElapsedMilliseconds - Math.Max(from, Interlocked.Read(ref heard)) < 4500 && pressed == 0 && !quit.WaitOne(100))
                    if (w.ElapsedMilliseconds - from > 25000) throw new LabException("the controller is still on and looking for the adapter");
                if (pressed != 0) { Tell(who, caller); throw new LabException(ButtonPressed); }
                Log.Write("no controller heard for 4.5 s; last heard at " + Interlocked.Read(ref heard) + " ms");
            }
            string id = Pnp.AdapterId();
            bool listening = false;
            for (int attempt = 1; attempt <= 3 && !listening; attempt++)
            {
                radio.ArmCustom(false, true, true, false);
                usb.AutoSuspend(true, 2000);
                for (int i = 0; i < 100 && !listening && !quit.WaitOne(100); i++) listening = Pnp.PowerState(id) == "D2";
                // It must stay asleep for a moment, or a controller that is still on would wake the PC at once
                for (int i = 0; i < 15 && listening && !quit.WaitOne(100); i++) listening = Pnp.PowerState(id) == "D2";
                if (quit.WaitOne(0) || usb.Gone) break;
                if (listening) break;
                if (quiet && pressed != 0) { Tell(who, caller); throw new LabException(ButtonPressed); }
                Log.Write("the adapter did not stay asleep, attempt " + attempt);
                usb.AutoSuspend(false, 0);
                radio.DisarmWake();
            }
            if (!listening || quit.WaitOne(0)) throw new LabException("the adapter is not listening, so the PC was not put to sleep");
            Log.Write("LISTENING after " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");

            if (dry) { Log.Write("rehearsal: not sleeping"); quit.WaitOne(3000); }
            else
            {
                Log.Write("GOING TO SLEEP");
                Power.Sleep();
                for (int i = 0; i < 100 && Power.Resumes == 0; i++) Thread.Sleep(50);
                Log.Write("AWAKE; suspends " + Power.Suspends + ", resumes " + Power.Resumes + ", adapter " + Pnp.PowerState(id));
            }
            w.Restart();
            // Failing here must not stop the switch back to Microsoft's driver
            try
            {
                usb.AutoSuspend(false, 0);
                radio.DisarmWake();
            }
            catch (Exception ex) { Log.Write("letting go: " + ex.Message); }
            Log.Write("released after " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
        }
    }
}
