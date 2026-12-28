// SPDX-License-Identifier: GPL-2.0-or-later
//
//   NanoTest.exe selftest   checks the message handling with a pretend controller; touches nothing
//   NanoTest.exe padcheck   makes a virtual controller for a moment and checks that games would see it
//   NanoTest.exe play       (admin) plays with the Nano until Enter is pressed
//   NanoTest.exe            the real test (admin): connects the Nano and shows its buttons
//
// The real test pauses XBwake's service, switches the adapter's driver, and puts both back at the end.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;

static class NanoTestProgram
{
    delegate bool CtrlHandler(uint type);
    [DllImport("kernel32.dll")]
    static extern bool SetConsoleCtrlHandler(CtrlHandler h, bool add);
    static readonly CtrlHandler onClose = Closing;
    static volatile bool quit, pausedService, play;

    static int Main(string[] a)
    {
        if (a.Length > 0 && a[0] == "selftest") return SelfTest();
        if (a.Length > 0 && a[0] == "padcheck") return PadCheck();
        if (a.Length > 1 && a[0] == "recording")
        {
            int seen = 0;
            var watch = new ControllerWatch(delegate(int v, int p, bool adapter, byte[] from) { seen++; Console.WriteLine("met " + v.ToString("X4") + ":" + p.ToString("X4") + ", over the adapter: " + adapter + ", address " + (from == null ? "none" : Frames.Tail(from))); });
            int r = watch.Follow(a[1]);
            Console.WriteLine("code " + r + ", controllers " + seen);
            return seen > 0 ? 0 : 1;
        }
        if (a.Length > 0 && a[0] == "padhold") { new VirtualPad().Send(new PadState { LT = 200 }); Console.WriteLine("ready"); Thread.Sleep(60000); return 0; }
        play = a.Length > 0 && a[0] == "play";
        int code = 1;
        try { code = Real(); }
        catch (Exception ex) { Log.Write("ERROR: " + ex.Message); }
        Console.WriteLine();
        Console.WriteLine(code == 0 ? "  DONE. You can close this window." : "  It did not work, but the details are saved. You can close this window.");
        Console.ReadLine();
        return code;
    }

    // Closing the window ends this program at once. The service then puts Microsoft's driver back.
    static bool Closing(uint type)
    {
        quit = true;
        if (type != 0 && pausedService) { try { new ServiceController("XBwake").Start(); } catch (Exception) { } }
        return true;
    }

    static void Service(bool run)
    {
        using (var s = new ServiceController("XBwake"))
        {
            if (run) { if (s.Status == ServiceControllerStatus.Stopped) s.Start(); s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)); pausedService = false; return; }
            if (s.Status == ServiceControllerStatus.Stopped) return;
            pausedService = true;
            s.Stop();
            s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        }
    }

    static byte[] Known()
    {
        string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"XBwake\adapter-address.txt");
        return File.Exists(f) ? RealSystem.ParseAddress(File.ReadAllText(f)) : null;
    }

    static int Real()
    {
        XBwakeProgram.OpenLog("nano");
        SetConsoleCtrlHandler(onClose, true);
        var pc = new RealSystem();
        string trouble = pc.Problem();
        if (trouble != null) throw new LabException(trouble);
        bool ok = false;
        try
        {
            if (play && !VirtualPad.Available) throw new LabException("ViGEmBus is not installed");
            Service(false);
            Say("Turn BOTH controllers off, and unplug the Nano's cable.");
            for (int i = 0; i < 120 && pc.ControllerOn() && !quit; i++) Thread.Sleep(500);
            if (pc.ControllerOn()) throw new LabException("a controller is still on");
            Thread.Sleep(1500);
            pc.SwitchToWake();
            ok = play ? Play() : Connect();
        }
        finally
        {
            Say("Putting everything back...");
            bool back = false;
            for (int i = 1; i <= 4 && !back; i++)
                try { if (!pc.OnOfficialDriver()) pc.SwitchToOfficial(); back = true; }
                catch (Exception ex) { Log.Write("switch back, attempt " + i + ": " + ex.Message); Thread.Sleep(2000); }
            try { Service(true); } catch (Exception ex) { Log.Write("XBwake's service did not start: " + ex.Message); back = false; }
            Log.Write("RESULT restored: " + back);
        }
        return ok ? 0 : 1;
    }

    static void Say(string s) { Console.WriteLine(); Console.WriteLine("  >>> " + s); Log.FileOnly("TOLD: " + s); }

    static readonly KeyValuePair<string, Func<PadState, bool>>[] Controls = {
        On("A", PadState.A), On("B", PadState.B), On("X", PadState.X), On("Y", PadState.Y), On("LB", PadState.LB), On("RB", PadState.RB),
        On("D-pad up", PadState.Up), On("D-pad down", PadState.Down), On("D-pad left", PadState.Left), On("D-pad right", PadState.Right),
        On("View", PadState.View), On("Menu", PadState.Menu), On("Left stick click", PadState.LS), On("Right stick click", PadState.RS),
        Is("Xbox button", delegate(PadState p) { return p.Guide; }),
        Is("Left trigger", delegate(PadState p) { return p.LT > 900; }), Is("Right trigger", delegate(PadState p) { return p.RT > 900; }),
        Is("Left stick up", delegate(PadState p) { return p.LY > 25000; }), Is("Left stick right", delegate(PadState p) { return p.LX > 25000; }),
        Is("Right stick up", delegate(PadState p) { return p.RY > 25000; }), Is("Right stick right", delegate(PadState p) { return p.RX > 25000; }) };

    static KeyValuePair<string, Func<PadState, bool>> On(string name, int bit) { return Is(name, delegate(PadState p) { return (p.Buttons & bit) != 0; }); }
    static KeyValuePair<string, Func<PadState, bool>> Is(string name, Func<PadState, bool> f) { return new KeyValuePair<string, Func<PadState, bool>>(name, f); }

    static bool Connect()
    {
        Power.Start(true);
        Radio.AllowRestart = true;
        Radio.Recall = Known;
        using (var usb = new UsbDevice(Pnp.WakeInterfacePath()))
        {
            var radio = new Radio(usb);
            radio.LoadFirmware(new Firmware(RealSystem.FirmwarePath()));
            var link = new ControllerLink(usb, radio);
            usb.StartReading();
            radio.Init();
            Log.Write("adapter ready, address " + Frames.Tail(radio.Address) + ", channel " + radio.ChannelIndex);

            var missing = new List<string>();
            foreach (KeyValuePair<string, Func<PadState, bool>> c in Controls) missing.Add(c.Key);
            int all = missing.Count, inputs = 0;
            long firstInput = -1, longest = 0, last = -1, since = -1, buzz = -1, told = 0;
            string product = null;
            Stopwatch w = Stopwatch.StartNew();
            link.Connected = delegate { since = w.ElapsedMilliseconds; Say("The controller connected. Press EVERY button, pull both triggers fully, and push both sticks up and right."); };
            link.Lost = delegate { last = -1; Say("The controller disconnected. Turn it on again."); };
            link.Changed = delegate(Client who, PadState p)
            {
                long now = w.ElapsedMilliseconds;
                inputs++;
                if (firstInput < 0) { firstInput = now; Log.Write("FIRST INPUT, " + (now - since) + " ms after connecting"); }
                if (last >= 0) longest = Math.Max(longest, now - last);
                last = now;
                foreach (KeyValuePair<string, Func<PadState, bool>> c in Controls)
                    if (missing.Contains(c.Key) && c.Value(p))
                    {
                        missing.Remove(c.Key);
                        Log.Write("ok  " + c.Key + "   (" + missing.Count + " left)");
                        if (c.Key == "A" && buzz < 0) buzz = now;
                    }
            };
            Say("NOW turn the NANO on.");
            bool pairHint = false;
            while (!quit && !usb.Gone)
            {
                link.Work(100);
                long now = w.ElapsedMilliseconds;
                if (link.Pad != null && link.Pad.Product != 0) product = link.Pad.Vendor.ToString("X4") + ":" + link.Pad.Product.ToString("X4");
                if (buzz >= 0 && link.Pad != null)
                {
                    if (buzz <= now && told == 0) { told = 1; link.Pad.SetRumble(60, 60); Log.Write("vibration on for half a second"); }
                    if (now > buzz + 500 && told == 1) { told = 2; link.Pad.SetRumble(0, 0); }
                }
                if (link.Connections == 0 && now > 25000 && !pairHint) { pairHint = true; Say("Not connected yet. Press the adapter's small button, then hold the Nano's pair button until it blinks quickly."); }
                if (link.Connections == 0 && now > 100000) break;
                // Everything pressed, and connected long enough to trust it
                if (missing.Count == 0 && now - since > 30000 && link.Pad != null) break;
                if (link.Connections > 0 && now > 180000) break;
            }
            Log.Write("RESULT controller " + (product ?? "unknown") + "; connections " + link.Connections + ", lost " + link.Losses + "; controls seen " + (all - missing.Count) + " of " + all
                + "; input messages " + inputs + "; longest gap " + longest + " ms; connected now: " + (link.Pad != null) + "; adapter gone: " + usb.Gone);
            if (missing.Count > 0) Log.Write("RESULT not seen: " + string.Join(", ", missing.ToArray()));
            if (link.Pad != null)
            {
                Log.Write("RESULT damaged " + link.Pad.Damaged + ", late " + link.Pad.Late + ", overflow " + link.Overflow);
                foreach (KeyValuePair<byte, int> k in link.Pad.Seen) Log.FileOnly("message " + k.Key.ToString("X2") + " x " + k.Value);
            }
            foreach (KeyValuePair<string, int> k in link.Kinds) Log.FileOnly("received " + k.Value + " x " + k.Key);
            if (!usb.Gone)
                try { link.Close(); radio.Led(2); } catch (Exception ex) { Log.Write("closing: " + ex.Message); }
            return inputs > 0;
        }
    }

    static bool Play()
    {
        Power.Start(true);
        Radio.AllowRestart = true;
        Radio.Recall = Known;
        using (var usb = new UsbDevice(Pnp.WakeInterfacePath()))
        {
            var radio = new Radio(usb);
            radio.LoadFirmware(new Firmware(RealSystem.FirmwarePath()));
            var link = new ControllerLink(usb, radio);
            usb.StartReading();
            radio.Init();
            Log.Write("adapter ready, address " + Frames.Tail(radio.Address) + ", channel " + radio.ChannelIndex);
            Say("Turn the NANO on, then play. Come back here and press ENTER when you are finished.");
            new Thread(delegate() { Console.ReadLine(); quit = true; }) { IsBackground = true }.Start();
            int sent;
            using (var player = new Player(link))
            {
                while (!quit && !usb.Gone) player.Work(10);
                sent = player.Sent;
                Log.Write("RESULT connections " + link.Connections + ", lost " + link.Losses + ", sent to games " + sent + ", overflow " + link.Overflow + ", adapter gone: " + usb.Gone
                    + (link.Pad == null ? "" : ", damaged " + link.Pad.Damaged + ", late " + link.Pad.Late));
                if (!usb.Gone)
                    try { link.Close(); radio.Led(2); } catch (Exception ex) { Log.Write("closing: " + ex.Message); }
            }
            return sent > 0;
        }
    }

    // ------------------------------------------------------------------ virtual controller
    [StructLayout(LayoutKind.Sequential)]
    struct XState { public uint packet; public ushort buttons; public byte lt, rt; public short lx, ly, rx, ry; }
    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    static extern uint Get14(uint i, out XState s);
    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    static extern uint Get91(uint i, out XState s);
    [DllImport("xinput1_4.dll")]
    static extern uint XInputSetState(uint i, ref uint motors);

    static int Pads() { int n = 0; XState s; for (uint i = 0; i < 4; i++) if (Get14(i, out s) == 0) n++; return n; }
    static bool Soon(Func<bool> f, int ms) { Stopwatch w = Stopwatch.StartNew(); while (!f()) { if (w.ElapsedMilliseconds > ms) return false; Thread.Sleep(20); } return true; }

    // Small trigger and stick values only, so that nothing on the screen reacts
    static int PadCheck()
    {
        TwoPlayers();
        int before = Pads();
        Ok("controllers before: " + before, true);

        using (var pad = new VirtualPad())
        {
            int strong = -1, weak = -1;
            pad.Rumble = delegate(int a, int b) { strong = a; weak = b; };
            uint slot = 9;
            pad.Send(new PadState { LT = 200, RT = 100, LX = 3000, LY = -2000, RX = 1000, RY = 1500 });
            XState s = new XState(), t = new XState();
            Ok("Windows gives it a player number", Soon(delegate { for (uint i = 0; i < 4; i++) if (Get14(i, out s) == 0 && s.lt == 50 && s.lx == 3000) slot = i; return slot < 4; }, 5000));
            if (slot > 3) return ++bad;
            Ok("XInput 1.4 sees the values", Soon(delegate { return Get14(slot, out s) == 0 && s.lt == 50; }, 3000) && s.rt == 25 && s.lx == 3000 && s.ly == -2000 && s.rx == 1000 && s.ry == 1500 && s.buttons == 0);
            Ok("XInput 9.1.0 sees them too", Soon(delegate { return Get91(slot, out t) == 0 && t.lt == 50 && t.lx == 3000; }, 3000));
            Stopwatch w = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++) pad.Send(new PadState { LT = 200 + i % 4 });
            Ok("1000 updates in " + w.ElapsedMilliseconds + " ms", w.ElapsedMilliseconds < 2000);
            uint motors = 0x4000u << 16 | 0x8000u;
            XInputSetState(slot, ref motors);
            Ok("vibration arrives", Soon(delegate { return strong > 0 && weak > 0; }, 3000));
            Ok("  strong " + strong + ", weak " + weak, strong == 128 && weak == 64);
            motors = 0; XInputSetState(slot, ref motors);
            Ok("vibration stops", Soon(delegate { return strong == 0 && weak == 0; }, 3000));
        }
        Ok("removed afterwards", Soon(delegate { return Pads() == before; }, 5000));
        // What if XBwake crashes while a controller is on?
        var info = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "padhold") { UseShellExecute = false, RedirectStandardOutput = true };
        using (Process p = Process.Start(info))
        {
            p.StandardOutput.ReadLine();
            Ok("a second program can make one", Soon(delegate { return Pads() == before + 1; }, 5000));
            p.Kill();
        }
        Ok("it disappears when that program crashes", Soon(delegate { return Pads() == before; }, 6000));
        Console.WriteLine(bad == 0 ? "ALL CHECKS PASSED" : bad + " CHECKS FAILED");
        return bad;
    }

    // ------------------------------------------------------------------ self-test
    static int bad;
    static void Ok(string name, bool good) { Console.WriteLine((good ? "ok    " : "FAIL  ") + name); if (!good) bad++; }
    static string Hex(byte[] b) { return BitConverter.ToString(b).Replace('-', ' '); }

    static byte[] Received(byte[] from, byte[] data, bool padded)
    {
        int length = 26 + data.Length;
        var b = new byte[36 + length + (padded ? 2 : 0) + 4 + 3];
        BitConverter.GetBytes(padded ? 1u << 14 : 0u).CopyTo(b, 4);
        BitConverter.GetBytes(((uint)length << 16) | 1).CopyTo(b, 8);
        b[36] = 0x88; b[37] = 0x01;
        from.CopyTo(b, 46);
        data.CopyTo(b, 36 + 26 + (padded ? 2 : 0));
        return b;
    }

    static int SelfTest()
    {
        byte[] nano = { 0x7E, 0xED, 1, 2, 3, 4 }, own = { 0x62, 0x45, 0xBD, 1, 2, 3 }, from;
        Ok("power-on message", Hex(Gip.Packet(5, 0x20, 1, new byte[] { 0 })) == "05 20 01 01 00");
        Ok("security message header", Hex(Gip.Packet(6, 0x30, 9, new byte[58])).StartsWith("06 30 09 3A 00"));
        Ok("a long message gets an even header", Hex(Gip.Packet(6, 0, 9, new byte[200])).StartsWith("06 00 09 C8 81 00 00"));

        byte[] t = Radio.DataPacket(1, nano, own, new byte[] { 5, 0x20, 1, 1, 0 });
        Ok("sent data: length word", BitConverter.ToUInt32(t, 0) == (0x50000000u | 64) && t.Length == 72);       // 8+20+26+2+5 = 61, rounded up to 64
        Ok("sent data: send info", Hex(t).Substring(12 * 3, 20 * 3).StartsWith("A0 00 00 20 01 00 1F 00"));
        Ok("sent data: frame", t[32] == 0x88 && t[33] == 0x02 && t[34] == 0x90 && t[36] == 0x7E && t[42] == 0x62 && t[48] == 0x62);
        Ok("sent data: message", t[60] == 5 && t[61] == 0x20 && t[63] == 1);

        t = Radio.DataPacket(3, nano, own, new byte[] { 5, 0x20, 1, 1, 0 });
        Ok("sent data for the third controller", t[7] == 2 && t[12 + 5] == 2 && t.Length == 72);

        byte[] msg = { 1, 2, 3, 4, 5 };
        Ok("received data", Hex(DataFrame.Read(Received(nano, msg, false), out from)) == Hex(msg) && Hex(from) == Hex(nano));
        Ok("received data with padding", Hex(DataFrame.Read(Received(nano, msg, true), out from)) == Hex(msg));
        byte[] lie = Received(nano, msg, false); lie[11] = 0x3F;
        Ok("a wrong length is refused", DataFrame.Read(lie, out from) == null);

        // A pretend controller: says hello, describes itself in pieces, then sends input
        var sent = new List<byte[]>();
        var g = new Gip(sent.Add, delegate(string s) { }, 0, false);
        var hello = new byte[28]; hello[8] = 0x5E; hello[9] = 0x04; hello[10] = 0x4C; hello[11] = 0x0B; hello[12] = 6; hello[14] = 19;
        g.Receive(Gip.Packet(2, 0x20, 1, hello), 10); g.Tick(10);
        Ok("hello leads to a question", g.Product == 0x0B4C && sent.Count == 1 && Hex(sent[0]) == "04 20 01 00");
        var about = new byte[130];
        System.Text.Encoding.ASCII.GetBytes("Windows.Xbox.Input.Gamepad").CopyTo(about, 60);
        sent.Clear();
        g.Receive(Piece(4, 0xF0, 5, 130, about, 0, 58), 20);
        Ok("first piece is acknowledged", sent.Count == 1 && Hex(sent[0]) == "01 20 05 09 00 04 20 3A 00 00 00 48 00");
        g.Receive(Piece(4, 0xA0, 5, 58, about, 58, 58), 21);
        Ok("a middle piece is not", sent.Count == 1);
        g.Receive(Piece(4, 0xB0, 5, 116, about, 116, 14), 22);
        Ok("the last piece is", sent.Count == 2 && Hex(sent[1]) == "01 20 05 09 00 04 20 82 00 00 00 00 00");
        g.Receive(Piece(4, 0xA0, 5, 130, about, 0, 0), 23);
        Ok("description complete", g.Identified);
        sent.Clear(); g.Tick(700); Ok("not started too early", sent.Count == 0);
        g.Tick(730);
        Ok("start: power, light, vibration off", sent.Count == 3 && Hex(sent[0]) == "05 20 02 01 00" && Hex(sent[1]) == "0A 20 03 03 00 01 14" && Hex(sent[2]) == "09 00 04 09 00 0F 00 00 00 00 FF 00 EB");

        var still = new PadState { LX = 300, LT = 20 };
        Ok("a resting stick doesn't count as use", !Player.Used(still, new PadState()) && Player.Used(new PadState { LX = 9000 }, still) && Player.Used(new PadState { Buttons = PadState.A }, still));
        var map = new[] { new[] { PadState.Up, 1 }, new[] { PadState.Down, 2 }, new[] { PadState.Left, 4 }, new[] { PadState.Right, 8 }, new[] { PadState.Menu, 0x10 }, new[] { PadState.View, 0x20 },
            new[] { PadState.LS, 0x40 }, new[] { PadState.RS, 0x80 }, new[] { PadState.LB, 0x100 }, new[] { PadState.RB, 0x200 }, new[] { PadState.A, 0x1000 }, new[] { PadState.B, 0x2000 }, new[] { PadState.X, 0x4000 }, new[] { PadState.Y, 0x8000 } };
        bool same = true;
        foreach (int[] m in map) same &= BitConverter.ToUInt16(VirtualPad.Report(1, new PadState { Buttons = m[0] }), 8) == m[1];
        Ok("all 14 buttons go to the right place", same && BitConverter.ToUInt16(VirtualPad.Report(1, new PadState { Guide = true }), 8) == 0x400);

        int told = 0; g.Changed = delegate { told++; };
        byte[] input = { 0x10, 0x10, 0xFF, 0x03, 0x00, 0x02, 0xFF, 0x7F, 0x00, 0x80, 1, 0, 0xFF, 0xFF, 0, 0, 0, 0 };
        g.Receive(Gip.Packet(0x20, 0, 7, input), 800);
        PadState p = g.Pad;
        Ok("input", told == 1 && p.Buttons == (PadState.A | PadState.LB) && p.LT == 1023 && p.RT == 512 && p.LX == 32767 && p.LY == -32768 && p.RX == 1 && p.RY == -1);
        g.Receive(Gip.Packet(0x20, 0, 6, new byte[18]), 801);
        Ok("an overtaken message is dropped", g.Late == 1 && p.LT == 1023);
        g.Receive(Gip.Packet(7, 0x30, 8, new byte[] { 1, 0x5B }), 802);
        Ok("Xbox button", p.Guide);
        sent.Clear(); g.Receive(Gip.Packet(3, 0x20, 9, new byte[] { 0x87, 0, 0, 0 }), 803);
        Ok("still there, battery full", !g.Goodbye && g.Battery == 3);
        g.Receive(Gip.Packet(3, 0x20, 10, new byte[] { 0x07, 0, 0, 0 }), 804);
        Ok("goodbye", g.Goodbye);
        byte[] two = new byte[10]; Gip.Packet(7, 0x20, 11, new byte[] { 0, 0x5B }).CopyTo(two, 0);
        g.Receive(two, 805); Ok("trailing zeros do no harm", !p.Guide);

        g = new Gip(sent.Add, delegate(string s) { }, 0, true);
        sent.Clear();
        g.Receive(Gip.Packet(2, 0x20, 1, hello), 0);
        for (int now = 0; now < 6000; now += 100) g.Tick(now);
        Ok("no description: asked three times, started anyway", sent.FindAll(delegate(byte[] x) { return x[0] == 4; }).Count == 3 && g.Started);
        byte[] sec = sent.Find(delegate(byte[] x) { return x[0] == 6; });
        Ok("security check begins", sec != null && sec.Length == 62 && Hex(sec).Substring(12, 30).StartsWith("00 41 00 01 00 2C 01 01 00 28"));

        LinkCheck();
        AskCheck();
        AnswerCheck();
        StuckCheck();
        KnownCheck();

        // Whatever a radio neighbour sends must not crash it
        var r = new Random(1);
        Exception fault = null;
        try
        {
            for (int i = 0; i < 300000; i++)
            {
                var junk = new byte[r.Next(0, 160)]; r.NextBytes(junk);
                if (i % 3 == 0 && junk.Length > 40) { junk[0] = junk[1] = junk[2] = junk[3] = 0; junk[36] = 0x88; }
                DataFrame.Read(junk, out from);
                if (junk.Length > 3 && i % 2 == 0) { junk[0] = (byte)r.Next(0, 12); junk[3] &= 0x3F; }
                g.Receive(junk, i); g.Tick(i);
                if (sent.Count > 1000) sent.Clear();
            }
        }
        catch (Exception ex) { fault = ex; }
        Ok("300,000 random messages" + (fault == null ? "" : ": " + fault), fault == null);
        // About this PC, not about the program: only when XBwake has saved an address on it
        if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"XBwake\adapter-address.txt")))
            Ok("the remembered adapter address can be read", Known() != null && Known().Length == 6);
        else Console.WriteLine("SKIPPED  XBwake is not installed here or has not prepared the adapter yet, so the remembered adapter address was not checked");
        Console.WriteLine(bad == 0 ? "ALL CHECKS PASSED" : bad + " CHECKS FAILED");
        return bad;
    }

    // ------------------------------------------------------------------ several pretend controllers
    class FakeAir : IAir
    {
        public byte[] Own { get { return new byte[] { 0x62, 0x45, 0xBD, 1, 2, 3 }; } }
        public readonly List<string> Did = new List<string>();
        public uint Lamp = 9;
        public ControllerLink Link;
        public bool Obey = true;                // the pretend controllers switch off when told
        public void AnswerPairing(byte[] c) { Did.Add("pair " + c[5]); }
        public void AnswerConnect(int s, byte[] c) { Did.Add("join " + s + "=" + c[5]); }
        public void RemoveController(int s) { Did.Add("out " + s); }
        public void Beacon(bool p) { Did.Add("beacon " + p); }
        public void Led(uint m) { Lamp = m; }
        public void SendData(int s, byte[] c, byte[] d)
        {
            if (d[0] == 9 && (d[8] != 0 || d[9] != 0)) Did.Add("buzz " + s + "=" + c[5] + " " + d[8] + "," + d[9]);
            if (d[0] != 5 || d[4] != 4) return;
            Did.Add("off " + s + "=" + c[5]);
            if (Obey) Link.Arrived(0x84, Received(c, Gip.Packet(3, 0x20, 99, new byte[4]), false));
        }
    }

    static byte[] Who(int n) { return new byte[] { 0x7E, 0xED, 1, 2, 3, (byte)n }; }

    static byte[] Asks(byte type, int who, byte[] to, params byte[] body)
    {
        var b = new byte[36 + 24 + body.Length + 8];
        b[36] = type;
        to.CopyTo(b, 40); Who(who).CopyTo(b, 46); body.CopyTo(b, 60);
        return b;
    }

    static byte[] Event(int kind, int slot)
    {
        var b = new byte[12];
        BitConverter.GetBytes((1u << 27) | ((uint)kind << 20) | 4).CopyTo(b, 0);
        b[4] = (byte)slot;
        return b;
    }

    static byte[] Moves(int who, byte seq, int buttons, int lt, short lx)
    {
        var d = new byte[18];
        BitConverter.GetBytes((ushort)buttons).CopyTo(d, 0); BitConverter.GetBytes((ushort)lt).CopyTo(d, 2); BitConverter.GetBytes(lx).CopyTo(d, 6);
        return Received(Who(who), Gip.Packet(0x20, 0, seq, d), false);
    }

    static void LinkCheck()
    {
        var air = new FakeAir();
        var link = new ControllerLink(air, delegate { return false; });
        air.Link = link;
        var got = new Dictionary<int, int>();
        link.Changed = delegate(Client c, PadState p) { got[c.Slot] = p.Buttons; };
        byte[] own = air.Own, other = { 0x62, 0x45, 0xBD, 9, 9, 9 };
        for (int i = 1; i <= 9; i++) link.Arrived(0x84, Asks(0, i, own));
        link.Arrived(0x84, Asks(0, 20, other));
        link.Arrived(0x84, Asks(0, 2, own));
        link.Work(20);
        Ok("eight controllers connect, the ninth and a neighbour's don't", link.Count == 8 && string.Join(" ", air.Did.ToArray()) == "join 1=1 join 2=2 join 3=3 join 4=4 join 5=5 join 6=6 join 7=7 join 8=8" && air.Lamp == 1);
        for (int i = 1; i <= 8; i++) link.Arrived(0x84, Moves(i, 1, 0x10 * i, 0, 0));
        link.Arrived(0x84, Moves(30, 1, 0x10, 0, 0));
        link.Work(20);
        bool right = got.Count == 8;
        for (int i = 1; i <= 8; i++) right &= got[i] == 0x10 * i;
        Ok("each one's buttons stay its own", right);
        air.Did.Clear();
        link.Arrived(0x85, Event(0x0E, 3)); link.Arrived(0x85, Event(0x0E, 77)); link.Arrived(0x84, Asks(0xA0, 5, own)); link.Work(20);
        Ok("two leave, six stay", link.Count == 6 && string.Join(" ", air.Did.ToArray()) == "out 3 out 5");
        link.Arrived(0x84, Asks(0, 9, own)); link.Arrived(0x84, Asks(0, 3, own)); link.Work(20);
        Ok("free places are used again", link.Count == 8 && air.Did.Contains("join 3=9") && air.Did.Contains("join 5=3"));
        air.Did.Clear();
        link.Arrived(0x84, Asks(0x70, 40, own, 0x70, 1)); link.Work(20);
        Ok("no pairing unless asked", air.Did.Count == 0);
        link.Arrived(0x85, Event(4, 0)); link.Work(20);
        bool blink = air.Lamp == 0;
        link.Arrived(0x84, Asks(0x70, 40, own, 0x70, 1)); link.Work(20);
        Ok("pairing while others play", blink && air.Lamp == 1 && link.Count == 8 && string.Join(" ", air.Did.ToArray()) == "beacon True pair 40 beacon False");
        air.Did.Clear(); link.Close();
        Ok("all are switched off at the end", link.Count == 0 && air.Did.FindAll(delegate(string x) { return x.StartsWith("off"); }).Count == 8 && air.Did.FindAll(delegate(string x) { return x.StartsWith("out"); }).Count == 8 && air.Lamp == 2);
        air.Obey = false; air.Did.Clear();
        link.Arrived(0x84, Asks(0, 1, own)); link.Work(20);
        Stopwatch w = Stopwatch.StartNew(); link.Close();
        Ok("one that won't switch off is let go after " + w.ElapsedMilliseconds + " ms", link.Count == 0 && w.ElapsedMilliseconds < 1750);
        link.Arrived(0x84, Asks(0, 1, own)); link.Work(20);
        w = Stopwatch.StartNew(); link.Close(8);
        Ok("and after " + w.ElapsedMilliseconds + " ms when the PC goes to sleep", link.Count == 0 && w.ElapsedMilliseconds < 1000);
    }

    // After a wake-up only a Nano gets an answer, until everyone is let in
    static void AskCheck()
    {
        var air = new FakeAir();
        var link = new ControllerLink(air, delegate { return false; }) { OnlyThese = new HashSet<string> { Frames.Mac(Who(2)) } };
        air.Link = link;
        link.Work(20);
        bool quiet = link.Caller == 0;
        link.Arrived(0x84, Asks(0, 1, air.Own)); link.Work(20);
        Ok("another controller is noticed, not answered", quiet && link.Caller == 2 && link.Count == 0 && air.Did.Count == 0);
        link.Arrived(0x84, Asks(0, 2, air.Own)); link.Work(20);
        Ok("a Nano is answered", link.Caller == 1 && link.Count == 1);
        link.OnlyThese = null;
        link.Arrived(0x84, Asks(0, 1, air.Own)); link.Work(20);
        Ok("then everyone is", link.Count == 2);
        link.Close();
    }

    // A controller that missed our answer gets another one, and one that talks is left alone
    static void AnswerCheck()
    {
        var air = new FakeAir();
        var link = new ControllerLink(air, delegate { return false; });
        air.Link = link;
        Func<int> joins = delegate { return air.Did.FindAll(delegate(string x) { return x == "join 1=1"; }).Count; };
        link.Arrived(0x84, Asks(0, 1, air.Own)); link.Work(20);
        link.Arrived(0x84, Asks(0, 1, air.Own)); link.Work(20);
        bool once = joins() == 1;
        link.Work(130); link.Arrived(0x84, Asks(0, 1, air.Own)); link.Work(20);
        Ok("asking again gets another answer, but not at once", once && joins() == 2 && link.Count == 1 && link.Losses == 0);
        link.Work(800);
        Ok("a silent controller gets another answer", joins() == 3 && link.Count == 1);
        link.Arrived(0x84, Moves(1, 1, 0, 0, 0)); link.Work(800);
        Ok("one that talks doesn't", joins() == 3 && link.Count == 1);
        link.Close(); air.Did.Clear();
        link.Arrived(0x84, Asks(0, 1, air.Own)); link.Work(3400);
        Ok("it stops after four answers", joins() == 4);
        link.Close();
    }

    // A controller that hears nothing from us says hello and asks to connect, over and over
    static void StuckCheck()
    {
        var air = new FakeAir();
        var link = new ControllerLink(air, delegate { return false; });
        air.Link = link;
        Action<int> hello = delegate(int who)
        {
            link.Arrived(0x84, Asks(0, who, air.Own));
            link.Arrived(0x84, Received(Who(who), Gip.Packet(2, 0x20, 1, new byte[28]), false));
            link.Work(1050);
        };
        hello(1);
        bool none = link.Stuck == 0;
        hello(1);
        bool one = link.Stuck == 1;
        hello(1);
        Ok("hello without a description, twice in a row, counts as stuck", none && one && link.Stuck == 2);
        link.Arrived(0x84, Received(Who(1), Gip.Packet(4, 0x20, 2, new byte[8]), false)); link.Work(20);
        bool clear = link.Stuck == 0;
        hello(1);
        Ok("one that described itself doesn't", clear && link.Stuck == 0);
        link.Arrived(0x84, Received(Who(1), Gip.Packet(4, 0x20, 2, new byte[8]), false)); link.Work(20);
        hello(2); hello(2); hello(2);
        Ok("nor while another controller works", link.Stuck < 2 && link.Count == 2);
        link.Close();
    }

    // A Nano whose hello got lost still counts as one if it was met before
    static void KnownCheck()
    {
        var air = new FakeAir();
        var link = new ControllerLink(air, delegate { return false; });
        air.Link = link;
        using (var player = new Player(link) { Known = new HashSet<string> { Frames.Mac(Who(1)) } })
        {
            link.Arrived(0x84, Asks(0, 1, air.Own)); link.Arrived(0x84, Asks(0, 2, air.Own)); player.Work(20);
            bool silent = player.Air == "2 0 2";
            for (int i = 1; i <= 2; i++) link.Arrived(0x84, Received(Who(i), Gip.Packet(3, 0x20, 1, new byte[] { 0x82, 0, 0, 0 }), false));
            player.Work(20);
            Ok("a Nano without a hello is recognised by its address, another controller isn't", silent && player.Air == "2 1 1");
            link.Close();
        }
    }

    // Two pretend controllers all the way to what games see
    static void TwoPlayers()
    {
        int before = Pads();
        var air = new FakeAir();
        var link = new ControllerLink(air, delegate { return false; });
        air.Link = link;
        using (var player = new Player(link))
        {
            link.Arrived(0x84, Asks(0, 1, air.Own)); link.Arrived(0x84, Asks(0, 2, air.Own));
            player.Work(50);
            Ok("silent controllers don't show up in games", player.Count == 0 && Pads() == before);
            byte seq = 0;
            Func<int, int> find = delegate(int lt) { XState s; for (uint i = 0; i < 4; i++) if (Get14(i, out s) == 0 && s.lt == lt) return (int)i; return -1; };
            bool both = Soon(delegate
            {
                seq++;
                link.Arrived(0x84, Moves(1, seq, 0, 160, 1500)); link.Arrived(0x84, Moves(2, seq, 0, 240, -1500));
                player.Work(20);
                return find(40) >= 0 && find(60) >= 0;
            }, 6000);
            int one = find(40), two = find(60);
            Ok("games see two controllers, players " + (one + 1) + " and " + (two + 1), both && one != two && Pads() == before + 2);
            if (!both) return;
            XState a, b;
            Get14((uint)one, out a); Get14((uint)two, out b);
            Ok("their sticks are not mixed up", a.lx == 1500 && b.lx == -1500);
            uint motors = 0xFFFF;
            XInputSetState((uint)two, ref motors);
            Ok("vibration reaches only the second", Soon(delegate { player.Work(20); return air.Did.Contains("buzz 2=2 100,0"); }, 3000) && !air.Did.Exists(delegate(string x) { return x.StartsWith("buzz 1"); }));
            motors = 0; XInputSetState((uint)two, ref motors);
            link.Arrived(0x84, Asks(0xA0, 1, air.Own)); player.Work(50);
            Ok("when the first leaves, the second plays on", Soon(delegate { return Pads() == before + 1; }, 4000) && find(60) == two);
            link.Close();
            Ok("both gone", Soon(delegate { return Pads() == before; }, 4000) && player.Count == 0);
        }
    }

    static byte[] Piece(byte cmd, byte options, byte seq, int offset, byte[] all, int at, int count)
    {
        var l = new List<byte> { cmd, options, seq, (byte)count };
        l.Add((byte)((offset & 0x7F) | (offset > 127 ? 0x80 : 0)));
        if (offset > 127) l.Add((byte)(offset >> 7));
        for (int i = 0; i < count; i++) l.Add(all[at + i]);
        return l.ToArray();
    }
}
