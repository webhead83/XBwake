// SPDX-License-Identifier: GPL-2.0-or-later
//
// A virtual Xbox 360 controller, which is what most PC games look for. Needs the ViGEmBus driver by
// Nefarius Software Solutions, which the user installs separately. The driver's interface is taken
// from its published headers (ViGEmClient, MIT licence); none of its files are included here.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

class VirtualPad : IDisposable
{
    public const string Missing = "Nano mode needs the ViGEmBus driver, which is not installed or not running";
    public const string Page = "https://github.com/nefarius/ViGEmBus/releases/tag/v1.22.0";
    const uint Plug = 0x2AA004, Unplug = 0x2AA008, CheckVersion = 0x2AA00C, WaitReady = 0x2AA010, Submit = 0x2AA808, Listen = 0x2AE804, UserIndex = 0x2AE81C;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string id, [Out] char[] buf, int len, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr p, uint d, uint f, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr input, int inLen, IntPtr output, int outLen, IntPtr done, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int done, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);

    readonly SafeFileHandle bus;
    readonly uint serial;
    readonly Thread listener;
    volatile bool closed;

    public Action<int, int> Rumble;             // strong and weak motor, 0 to 255; called from another thread

    static string Path()
    {
        var cls = new Guid("96e42b22-f5e9-42f8-b043-ed0f932f014f");
        var b = new char[2048];
        return CM_Get_Device_Interface_ListW(ref cls, null, b, b.Length, 0) != 0 ? "" : new string(b).Split('\0')[0];
    }

    public static bool Available { get { return Path().Length > 0; } }

    public VirtualPad()
    {
        string path = Path();
        if (path.Length == 0) throw new LabException("the ViGEmBus driver is not installed");
        bus = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero);
        if (bus.IsInvalid) throw new LabException("ViGEmBus could not be opened, error " + Marshal.GetLastWin32Error());
        try
        {
            int e = Call(CheckVersion, Words(8, 1), false);
            if (e != 0) throw new LabException("this version of ViGEmBus is not supported, error " + e);
            for (serial = 1; ; serial++)
            {
                // Size, number, kind 0 = Xbox 360, and the IDs of Microsoft's wired controller
                e = Call(Plug, Words(16, serial, 0, 0x028E045E), false);
                if (e == 0) break;
                if (serial == 16) throw new LabException("ViGEmBus did not accept a new controller, error " + e);
            }
            e = Call(WaitReady, Words(8, serial), false);
            if (e != 0 && e != 87) { Call(Unplug, Words(8, serial), false); throw new LabException("the virtual controller did not start, error " + e); }
        }
        catch { bus.Dispose(); throw; }
        listener = new Thread(ListenForRumble) { IsBackground = true };
        listener.Start();
    }

    static byte[] Words(params uint[] w)
    {
        var b = new byte[w.Length * 4];
        Buffer.BlockCopy(w, 0, b, 0, b.Length);
        return b;
    }

    // Returns 0 or the Windows error. With an answer, the same buffer is filled in.
    int Call(uint code, byte[] data, bool answer)
    {
        IntPtr buf = Marshal.AllocHGlobal(data.Length), ov = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
        using (var ready = new ManualResetEvent(false))
            try
            {
                Marshal.Copy(data, 0, buf, data.Length);
                Marshal.StructureToPtr(new NativeOverlapped { EventHandle = ready.SafeWaitHandle.DangerousGetHandle() }, ov, false);
                int done;
                if (!DeviceIoControl(bus, code, buf, data.Length, answer ? buf : IntPtr.Zero, answer ? data.Length : 0, IntPtr.Zero, ov))
                {
                    int e = Marshal.GetLastWin32Error();
                    if (e != 997) return e;
                }
                if (!GetOverlappedResult(bus, ov, out done, true)) return Marshal.GetLastWin32Error();
                if (answer) Marshal.Copy(buf, data, 0, data.Length);
                return 0;
            }
            finally { Marshal.FreeHGlobal(buf); Marshal.FreeHGlobal(ov); }
    }

    void ListenForRumble()
    {
        while (!closed)
        {
            byte[] b = Words(12, serial, 0);
            int e = Call(Listen, b, true);
            if (closed || e == 5 || e == 995 || e == 6) return;
            if (e != 0) { Thread.Sleep(200); continue; }
            Action<int, int> r = Rumble;
            if (r != null) r(b[8], b[9]);
        }
    }

    // Which player Windows made it, 0 to 3, or -1
    public int Player()
    {
        byte[] b = Words(12, serial, 0);
        return Call(UserIndex, b, true) == 0 ? BitConverter.ToInt32(b, 8) : -1;
    }

    // Size, number, then buttons, triggers and sticks the way XInput has them
    public static byte[] Report(uint serial, PadState p)
    {
        int b = ((p.Buttons >> 8) & 0x000F)             // D-pad
              | ((p.Buttons & 0x000C) << 2)             // Menu, View
              | ((p.Buttons & 0x3000) >> 4)             // LB, RB
              | ((p.Buttons & 0xC000) >> 8)             // stick clicks
              | ((p.Buttons & 0x00F0) << 8)             // A B X Y
              | (p.Guide ? 0x0400 : 0);
        byte[] r = Words(20, serial, 0, 0, 0);
        r[8] = (byte)b; r[9] = (byte)(b >> 8);
        r[10] = (byte)(p.LT >> 2); r[11] = (byte)(p.RT >> 2);
        BitConverter.GetBytes(p.LX).CopyTo(r, 12); BitConverter.GetBytes(p.LY).CopyTo(r, 14);
        BitConverter.GetBytes(p.RX).CopyTo(r, 16); BitConverter.GetBytes(p.RY).CopyTo(r, 18);
        return r;
    }

    public void Send(PadState p)
    {
        int e = Call(Submit, Report(serial, p), false);
        if (e != 0) throw new LabException("the virtual controller did not accept input, error " + e);
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        Call(Unplug, Words(8, serial), false);
        CancelIoEx(bus, IntPtr.Zero);
        listener.Join(1000);
        bus.Dispose();
    }
}

// Gives every connected controller its own virtual controller, for as long as it is on
class Player : IDisposable
{
    class Seat
    {
        public VirtualPad Pad;
        public int Wanted, Given;               // vibration: strong * 1000 + weak, 0 to 100 each
        public PadState Moved = new PadState();
        public readonly System.Diagnostics.Stopwatch Unused = System.Diagnostics.Stopwatch.StartNew();
    }

    readonly ControllerLink link;
    readonly Dictionary<Client, Seat> seats = new Dictionary<Client, Seat>();
    public int Sent;
    public int Count { get { return seats.Count; } }

    // Microsoft's driver isn't there to save the batteries, so do it here
    const int IdleMinutes = 15;

    // Sticks are never quite still, so small changes don't count
    public static bool Used(PadState a, PadState b)
    {
        return a.Buttons != b.Buttons || a.Guide != b.Guide || Math.Abs(a.LT - b.LT) > 100 || Math.Abs(a.RT - b.RT) > 100
            || Math.Abs(a.LX - b.LX) > 4000 || Math.Abs(a.LY - b.LY) > 4000 || Math.Abs(a.RX - b.RX) > 4000 || Math.Abs(a.RY - b.RY) > 4000;
    }

    public Player(ControllerLink link)
    {
        this.link = link;
        link.Changed = delegate(Client c, PadState p)
        {
            Seat s;
            if (!seats.TryGetValue(c, out s)) return;
            s.Pad.Send(p);
            Sent++;
            if (Used(p, s.Moved)) { s.Moved = p.Copy(); s.Unused.Restart(); }
        };
        link.Lost = Remove;
    }

    // The service reads this line for the tray's status
    void Tell() { Log.Write("IN GAMES: " + seats.Count); }

    string air = "0 0 0";
    readonly HashSet<Client> learned = new HashSet<Client>();
    public Action<byte[]> Learn;
    // Nanos met before. One whose hello got lost is recognised by its address.
    public HashSet<string> Known = new HashSet<string>();
    public string Air { get { return air; } }

    // All, those that need Nano mode, and those that didn't say what they are yet
    void TellAir()
    {
        int all = 0, nanos = 0, unknown = 0;
        foreach (Client c in link.Clients)
        {
            all++;
            if (c.Pad.Product == 0) { if (c.Heard && Known.Contains(Frames.Mac(c.Address))) nanos++; else unknown++; continue; }
            if (c.Pad.Vendor != NanoList.Vendor || c.Pad.Product != NanoList.Product) continue;
            nanos++;
            if (learned.Add(c) && Learn != null) Learn(c.Address);
        }
        string now = all + " " + nanos + " " + unknown;
        if (now == air) return;
        air = now;
        Log.Write("ON AIR: " + now);
    }

    public void Work(int ms)
    {
        link.Work(ms);
        TellAir();
        foreach (Client c in new List<Client>(link.Clients))
        {
            Seat s;
            // Only once it really sends something, so that a failed connection doesn't show up in games
            if (!seats.TryGetValue(c, out s))
            {
                if (c.Pad.Inputs == 0) continue;
                s = new Seat { Pad = new VirtualPad() };
                Seat me = s;
                s.Pad.Rumble = delegate(int strong, int weak) { Interlocked.Exchange(ref me.Wanted, strong * 100 / 255 * 1000 + weak * 100 / 255); };
                seats[c] = s;
                s.Pad.Send(c.Pad.Pad);
                Log.Write("(" + c.Slot + ") games can see the controller");
                Tell();
            }
            if (s.Unused.Elapsed.TotalMinutes > IdleMinutes)
            {
                Log.Write("(" + c.Slot + ") not used for " + IdleMinutes + " minutes, switching it off");
                s.Unused.Restart();
                c.Pad.PowerOff();
            }
            int now = Thread.VolatileRead(ref s.Wanted);
            if (now != s.Given) { s.Given = now; c.Pad.SetRumble(now / 1000, now % 1000); }
        }
    }

    void Remove(Client c)
    {
        Seat s;
        if (!seats.TryGetValue(c, out s)) return;
        seats.Remove(c);
        s.Pad.Dispose();
        Tell();
    }

    public void Dispose()
    {
        foreach (Seat s in seats.Values) s.Pad.Dispose();
        seats.Clear();
    }
}
