// SPDX-License-Identifier: GPL-2.0-or-later
//
// Notices a controller that Microsoft's driver is about to turn away. That driver reports every
// controller it meets to Windows' event tracing; this only reads along and changes nothing.
// The provider's number was found by xdongle (github.com/zfleeman/xbox-nano-wireless-adapter-fix).

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

class ControllerWatch
{
    const string Session = "XBwakeControllers";
    static readonly Guid Gip = new Guid("2f294903-5481-4aa0-b4ef-14784cc95ce6");     // Microsoft.Windows.Xbox.GIP

    delegate void RecordCallback(IntPtr record);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int StartTraceW(out ulong session, string name, IntPtr properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int ControlTraceW(ulong session, string name, IntPtr properties, uint code);
    [DllImport("advapi32.dll")]
    static extern int EnableTraceEx2(ulong session, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern ulong OpenTraceW(IntPtr logfile);
    [DllImport("advapi32.dll")]
    static extern int ProcessTrace(ulong[] handles, uint count, IntPtr from, IntPtr to);
    [DllImport("advapi32.dll")]
    static extern int CloseTrace(ulong handle);

    readonly Action<int, int, bool, byte[]> met;        // vendor, product, over the adapter, radio address or null
    readonly RecordCallback callback;           // kept alive while Windows uses it
    public string Trouble;
    volatile bool running;

    public ControllerWatch(Action<int, int, bool, byte[]> met) { this.met = met; callback = OnRecord; }

    // EVENT_TRACE_PROPERTIES with room for the name behind it, 64-bit layout
    static IntPtr Properties()
    {
        const int size = 120 + 512;
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        Marshal.WriteInt32(p, 0, size);
        Marshal.WriteInt32(p, 40, 1);           // clock: performance counter
        Marshal.WriteInt32(p, 44, 0x20000);     // WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);          // buffer size in KB
        Marshal.WriteInt32(p, 64, 0x100);       // live, no file
        Marshal.WriteInt32(p, 68, 1);           // hand events over every second
        Marshal.WriteInt32(p, 116, 120);        // where the name goes
        return p;
    }

    static int EndSession()
    {
        IntPtr p = Properties();
        try { return ControlTraceW(0, Session, p, 1); } finally { Marshal.FreeHGlobal(p); }
    }

    // Needs administrator rights, which the service has
    public bool Start()
    {
        if (running) return true;
        EndSession();                           // one left behind by a crash
        ulong session;
        IntPtr p = Properties();
        int e;
        try { e = StartTraceW(out session, Session, p); } finally { Marshal.FreeHGlobal(p); }
        if (e != 0) { Trouble = "Windows did not allow watching for controllers, error " + e; return false; }
        Guid g = Gip;
        e = EnableTraceEx2(session, ref g, 1, 0xFF, 0xFFFFFFFFFFFFFFFF, 0, 0, IntPtr.Zero);
        if (e != 0) { EndSession(); Trouble = "the controller driver can't be watched, error " + e; return false; }
        running = true;
        Trouble = null;
        new Thread(delegate()
        {
            int r = Follow(null);
            if (running) Log.Write("watching for controllers ended, code " + r);
            running = false;
        }) { IsBackground = true }.Start();
        return true;
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        EndSession();
    }

    public bool Running { get { return running; } }

    // The live session, or a recording for the self-test. Returns when it ends.
    public int Follow(string file)
    {
        const int size = 448;                   // EVENT_TRACE_LOGFILEW, 64-bit layout
        IntPtr l = Marshal.AllocHGlobal(size), name = Marshal.StringToHGlobalUni(file ?? Session);
        try
        {
            Marshal.Copy(new byte[size], 0, l, size);
            Marshal.WriteIntPtr(l, file != null ? 0 : 8, name);
            Marshal.WriteInt32(l, 28, 0x10000000 | (file != null ? 0 : 0x100));      // event records, live
            Marshal.WriteIntPtr(l, 424, Marshal.GetFunctionPointerForDelegate(callback));
            ulong h = OpenTraceW(l);
            if (h == ulong.MaxValue) return Marshal.GetLastWin32Error();
            int r = ProcessTrace(new[] { h }, 1, IntPtr.Zero, IntPtr.Zero);
            CloseTrace(h);
            return r;
        }
        finally { Marshal.FreeHGlobal(l); Marshal.FreeHGlobal(name); }
    }

    void OnRecord(IntPtr r)
    {
        try
        {
            var id = new byte[16];
            Marshal.Copy(r + 24, id, 0, 16);
            if (new Guid(id) != Gip) return;
            int extras = (ushort)Marshal.ReadInt16(r, 84), length = (ushort)Marshal.ReadInt16(r, 86);
            IntPtr extra = Marshal.ReadIntPtr(r, 88), user = Marshal.ReadIntPtr(r, 96);
            for (int i = 0; i < extras; i++)
            {
                IntPtr x = extra + i * 16;
                if (Marshal.ReadInt16(x, 2) != 11) continue;        // the event's own description
                var schema = new byte[(ushort)Marshal.ReadInt16(x, 6)];
                Marshal.Copy(Marshal.ReadIntPtr(x, 8), schema, 0, schema.Length);
                var data = new byte[length];
                Marshal.Copy(user, data, 0, length);
                Read(schema, data);
                return;
            }
        }
        catch (Exception ex) { Log.Write("controller event: " + ex.Message); }
    }

    void Read(byte[] schema, byte[] data)
    {
        string name;
        Dictionary<string, long> v = Decode(schema, data, out name);
        long vid, pid, type;
        if (name == "DeviceConnected" && v.TryGetValue("VID", out vid) && v.TryGetValue("PID", out pid) && v.TryGetValue("ConnectionType", out type))
        {
            long mac;
            byte[] address = null;
            if (v.TryGetValue("MACID", out mac) && mac != 0) { address = new byte[6]; Buffer.BlockCopy(BitConverter.GetBytes(mac), 0, address, 0, 6); }
            met((int)vid, (int)pid, type == 1, address);
        }
    }

    static string Text(byte[] b, ref int at)
    {
        int from = at;
        while (at < b.Length && b[at] != 0) at++;
        string s = Encoding.UTF8.GetString(b, from, at - from);
        at++;
        return s;
    }

    // The numbers in a self-describing (TraceLogging) event. Stops at anything it doesn't know.
    public static Dictionary<string, long> Decode(byte[] schema, byte[] data, out string name)
    {
        var found = new Dictionary<string, long>();
        int s = 2, d = 0;
        while (s < schema.Length && (schema[s++] & 0x80) != 0) { }          // tags
        name = Text(schema, ref s);
        while (s < schema.Length)
        {
            string field = Text(schema, ref s);
            if (s >= schema.Length) break;
            byte type = schema[s++];
            if ((type & 0x80) != 0 && s < schema.Length && (schema[s++] & 0x80) != 0)
                while (s < schema.Length && (schema[s++] & 0x80) != 0) { }
            if ((type & 0x60) != 0) return found;                           // a list
            int size;
            switch (type & 0x1F)
            {
                case 1: size = 2; while (d + size <= data.Length && (data[d + size - 2] | data[d + size - 1]) != 0) size += 2; break;
                case 2: size = 1; while (d + size <= data.Length && data[d + size - 1] != 0) size++; break;
                case 3: case 4: size = 1; break;
                case 5: case 6: size = 2; break;
                case 7: case 8: case 11: case 13: case 20: size = 4; break;
                case 9: case 10: case 12: case 17: case 21: size = 8; break;
                case 15: case 18: size = 16; break;
                case 14: case 22: case 23: if (d + 2 > data.Length) return found; size = 2 + BitConverter.ToUInt16(data, d); break;
                default: return found;
            }
            if (d + size > data.Length) return found;
            int t = type & 0x1F;
            if ((t >= 3 && t <= 10) || t == 13 || t == 20 || t == 21)
            {
                long n = 0;
                for (int i = size - 1; i >= 0; i--) n = (n << 8) | data[d + i];
                found[field] = n;
            }
            d += size;
        }
        return found;
    }
}

// Controllers that need Nano mode, remembered by radio address so that a wake-up can tell them apart
static class NanoList
{
    public const int Vendor = 0x045E, Product = 0x0B4C;
    static readonly string FileName = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "nano-controllers.txt");

    public static HashSet<string> Load()
    {
        try { if (File.Exists(FileName)) return new HashSet<string>(File.ReadAllLines(FileName)); }
        catch (Exception ex) { Log.Write("remembered controllers: " + ex.Message); }
        return new HashSet<string>();
    }

    public static void Learn(byte[] address)
    {
        try
        {
            HashSet<string> all = Load();
            if (!all.Add(Frames.Mac(address))) return;
            File.WriteAllLines(FileName, new List<string>(all).ToArray());
            Log.Write("remembered " + Frames.Tail(address) + " as a controller that needs Nano mode");
        }
        catch (Exception ex) { Log.Write("controller not remembered: " + ex.Message); }
    }
}
