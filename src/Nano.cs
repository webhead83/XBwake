// SPDX-License-Identifier: GPL-2.0-or-later
//
// Runs controllers on the adapter without Microsoft's driver, for controllers that driver
// turns away, such as the Xbox Nano. The radio side and the message format are ported from xone
// (medusalix and contributors) and xdongle (zfleeman), both GPL-2.0-or-later.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

// ---------------------------------------------------------------------- radio: talking to one controller
partial class Radio : IAir
{
    public byte[] Own { get { return Address; } }

    static byte[] Mgmt(ushort kind, byte[] to, byte[] from, byte[] body)
    {
        return Join(kind, (ushort)0, to, from, from, (ushort)0, body);
    }

    // One 802.11 frame, not tied to a connected controller
    public static byte[] WlanPacket(byte[] frame)
    {
        byte[] txwi = Join((ushort)(5 << 5), (ushort)(1 << 13), (byte)1, (byte)0xFF, (ushort)frame.Length, 0u, 0u, 0u);
        return Frame(Join(txwi, frame), (2u << 25) | (1u << 24) | (1u << 19));
    }

    public static byte[] PairAnswer(byte[] controller, byte[] own)
    {
        return Mgmt(0x70, controller, own, new byte[] { 0x70, 0x02, 0x00, 0x45, 0x55, 0x01, 0x0F, 0x8F, 0xFF, 0x87, 0x1F });
    }

    public static byte[] ConnectAnswer(byte[] controller, byte[] own)
    {
        return Mgmt(0x10, controller, own, Join((ushort)0, (ushort)0x0110, (ushort)0x0F00, new byte[8]));
    }

    // Data for a connected controller. Slots are 1 to 8, but sending counts from 0.
    public static byte[] DataPacket(int slot, byte[] controller, byte[] own, byte[] data)
    {
        const int header = 26;
        return Command(0, Join(new byte[] { 0, 0, 0, (byte)(slot - 1), 0, 0, 0, 0 },
            (ushort)(5 << 5), (ushort)(1 << 13), (byte)1, (byte)(slot - 1), (ushort)(header + data.Length), 0u, 0u, 0u,
            (ushort)0x0288, (ushort)144, controller, own, own, (ushort)0, (ushort)0,
            (ushort)0, data));
    }

    public void AnswerPairing(byte[] controller) { usb.Write(WlanPacket(PairAnswer(controller, Address))); }

    public void AnswerConnect(int slot, byte[] controller)
    {
        Burst(0x1800u + (uint)slot * 8, controller);
        Ms(1, new byte[] { (byte)(slot - 1), 0, 0, 0, 0x40, 0x1F, 0, 0 });
        usb.Write(WlanPacket(ConnectAnswer(controller, Address)));
    }

    public void SendData(int slot, byte[] controller, byte[] data) { usb.Write(DataPacket(slot, controller, Address, data)); }

    public void RemoveController(int slot)
    {
        Ms(2, new byte[] { (byte)(slot - 1), 0, 0, 0 });
        Burst(0x1800u + (uint)slot * 8, new byte[8]);
    }
}

// ---------------------------------------------------------------------- radio: received data
static class DataFrame
{
    // The controller's message inside a received buffer, or null for anything else
    public static byte[] Read(byte[] b, out byte[] from)
    {
        from = null;
        const int f = 36;                       // adapter header 4, receive info 32
        if (b.Length < f + 24 + 4) return null;
        uint info = BitConverter.ToUInt32(b, 0);
        uint port = (info >> 27) & 7, evt = (info >> 20) & 15;
        if (((info >> 16) & 15) == 1 || !(port == 0 || (port == 1 && evt == 0x0C))) return null;
        ushort fc = BitConverter.ToUInt16(b, f);
        if ((fc & 0x0C) != 0x08) return null;
        int header = (fc & 0x0300) == 0x0300 ? 30 : 24;
        if ((fc & 0x80) != 0) header += (fc & 0x8000) != 0 ? 6 : 2;
        bool padded = (BitConverter.ToUInt32(b, 4) & (1u << 14)) != 0;
        int length = (int)((BitConverter.ToUInt32(b, 8) >> 16) & 0x3FFF);     // header and message, without the padding
        int start = f + header + (padded ? 2 : 0), count = length - header;
        if (count <= 0 || start + count > b.Length - 4) return null;
        from = new byte[6];
        Buffer.BlockCopy(b, f + 10, from, 0, 6);
        var data = new byte[count];
        Buffer.BlockCopy(b, start, data, 0, count);
        return data;
    }
}

// ---------------------------------------------------------------------- the controller's own messages (GIP)
class PadState
{
    public const int Menu = 0x0004, View = 0x0008, A = 0x0010, B = 0x0020, X = 0x0040, Y = 0x0080, Up = 0x0100, Down = 0x0200,
        Left = 0x0400, Right = 0x0800, LB = 0x1000, RB = 0x2000, LS = 0x4000, RS = 0x8000;
    public int Buttons, LT, RT;                 // triggers 0 to 1023
    public short LX, LY, RX, RY;                // up and right are positive
    public bool Guide;
    public PadState Copy() { return (PadState)MemberwiseClone(); }
}

class Gip
{
    const byte Ack = 1, Announce = 2, Status = 3, Identify = 4, PowerCmd = 5, Auth = 6, Key = 7, Rumble = 9, Led = 10, InputCmd = 0x20;
    const byte WantsAck = 0x10, Internal = 0x20, Start = 0x40, Chunk = 0x80;

    readonly Action<byte[]> send;
    readonly Action<string> say;
    readonly long begun;
    readonly bool handshake;
    byte sequence;
    byte[] buffer; byte bufferCmd;
    long askAt = -1, startAt = -1;
    int asked, lastInput = -1;

    public readonly PadState Pad = new PadState();
    public Action<PadState> Changed;
    public ushort Vendor, Product;
    public bool Announced, Identified, Started, Goodbye;
    public int Inputs, Damaged, Late, Battery = -1;
    public readonly SortedDictionary<byte, int> Seen = new SortedDictionary<byte, int>();

    public Gip(Action<byte[]> send, Action<string> say, long now, bool handshake) { this.send = send; this.say = say; begun = now; this.handshake = handshake; }

    // ---- sending
    static void Number(List<byte> to, int v)
    {
        do { byte b = (byte)(v & 0x7F); v >>= 7; to.Add(v != 0 ? (byte)(b | 0x80) : b); } while (v != 0);
    }

    public static byte[] Packet(byte cmd, byte options, byte seq, byte[] data)
    {
        var p = new List<byte> { cmd, options, seq };
        Number(p, data.Length);
        if ((p.Count & 1) != 0) { p[p.Count - 1] |= 0x80; p.Add(0); }       // the header has an even length
        p.AddRange(data);
        return p.ToArray();
    }

    void Send(byte cmd, byte options, params byte[] data)
    {
        if (++sequence == 0) sequence = 1;
        send(Packet(cmd, options, sequence, data));
    }

    void Acknowledge(byte cmd, byte options, byte seq, int got, int total)
    {
        int left = total > got ? total - got : 0;
        byte client = (byte)(options & 0x0F);
        send(Packet(Ack, (byte)(client | Internal), seq, new byte[] { 0, cmd, (byte)(client | Internal), (byte)got, (byte)(got >> 8), 0, 0, (byte)left, (byte)(left >> 8) }));
    }

    public void SetRumble(int strong, int weak)     // 0 to 100
    {
        Send(Rumble, 0, 0, 0x0F, 0, 0, (byte)strong, (byte)weak, 0xFF, 0, 0xEB);
    }

    public void PowerOff() { Send(PowerCmd, Internal, 4); }

    // ---- receiving
    static bool Number(byte[] d, ref int at, out int v)
    {
        v = 0;
        for (int i = 0; i < 4; i++)
        {
            if (at >= d.Length) return false;
            byte b = d[at++];
            v |= (b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    public void Receive(byte[] d, long now)
    {
        int at = 0;
        while (d.Length - at > 3)
        {
            byte cmd = d[at], options = d[at + 1], seq = d[at + 2];
            int length, offset = 0;
            at += 3;
            if (!Number(d, ref at, out length) || ((options & Chunk) != 0 && !Number(d, ref at, out offset)) || length > d.Length - at) { Damaged++; return; }
            var data = new byte[length];
            Buffer.BlockCopy(d, at, data, 0, length);
            at += length;
            One(cmd, options, seq, offset, data, now);
        }
    }

    void One(byte cmd, byte options, byte seq, int offset, byte[] data, long now)
    {
        bool ack = (options & WantsAck) != 0;
        if ((options & 0x0F) != 0) { if (ack) Acknowledge(cmd, options, seq, data.Length, 0); return; }     // a headset, not handled
        if ((options & Chunk) == 0)
        {
            if (ack) Acknowledge(cmd, options, seq, data.Length, 0);
            Whole(cmd, seq, data, now);
            return;
        }
        if ((options & Start) != 0)
        {
            // Here the offset is the length of the whole message
            if (offset == 0 || offset > 0xFFFF || data.Length > offset) { Damaged++; return; }
            buffer = new byte[offset]; bufferCmd = cmd; offset = 0;
        }
        else if (buffer == null) { if (ack) Acknowledge(cmd, options, seq, offset + data.Length, 0); return; }
        else if (data.Length == 0)
        {
            byte[] done = buffer; buffer = null;
            if (ack) Acknowledge(cmd, options, seq, done.Length, done.Length);
            Whole(bufferCmd, seq, done, now);
            return;
        }
        if (cmd != bufferCmd || offset + data.Length > buffer.Length) { Damaged++; buffer = null; return; }
        data.CopyTo(buffer, offset);
        if (ack || offset + data.Length == buffer.Length) Acknowledge(cmd, options, seq, offset + data.Length, buffer.Length);
    }

    void Whole(byte cmd, byte seq, byte[] d, long now)
    {
        int n;
        Seen.TryGetValue(cmd, out n);
        Seen[cmd] = n + 1;
        if (cmd == Announce && d.Length >= 28)
        {
            Vendor = BitConverter.ToUInt16(d, 8);
            Product = BitConverter.ToUInt16(d, 10);
            if (!Announced) say("controller says hello: " + Vendor.ToString("X4") + ":" + Product.ToString("X4") + ", firmware "
                + BitConverter.ToUInt16(d, 12) + "." + BitConverter.ToUInt16(d, 14) + "." + BitConverter.ToUInt16(d, 16) + "." + BitConverter.ToUInt16(d, 18));
            Announced = true;
            if (!Identified && asked == 0) askAt = now;
        }
        else if (cmd == Identify && !Identified)
        {
            Identified = true;
            if (startAt < 0) startAt = now + 700;
            say("controller described itself, " + d.Length + " bytes" + (Encoding.ASCII.GetString(d).Contains("Windows.Xbox.Input.Gamepad") ? ", a gamepad" : ""));
        }
        else if (cmd == Status && d.Length >= 1)
        {
            if ((d[0] & 0x80) != 0 && Battery != (d[0] & 3)) { Battery = d[0] & 3; say("battery level " + Battery + " of 3"); }
            if ((d[0] & 0x80) == 0) Goodbye = true;
        }
        else if (cmd == Key && d.Length >= 2 && d[1] == 0x5B) { Pad.Guide = d[0] != 0; Tell(); }
        else if (cmd == InputCmd && d.Length >= 14)
        {
            // Several reads run side by side, so a packet can be overtaken by the next one
            if (lastInput >= 0 && (byte)(seq - lastInput) > 128) { Late++; return; }
            lastInput = seq;
            Inputs++;
            Pad.Buttons = BitConverter.ToUInt16(d, 0) & 0xFFFC;
            Pad.LT = Math.Min(1023, (int)BitConverter.ToUInt16(d, 2));
            Pad.RT = Math.Min(1023, (int)BitConverter.ToUInt16(d, 4));
            Pad.LX = BitConverter.ToInt16(d, 6); Pad.LY = BitConverter.ToInt16(d, 8);
            Pad.RX = BitConverter.ToInt16(d, 10); Pad.RY = BitConverter.ToInt16(d, 12);
            Tell();
        }
        else if (cmd == Ack && d.Length >= 2 && d[1] == Auth && handshake && Seen[Ack] < 20 && !askedHello)
        {
            askedHello = true;
            Send(Auth, WantsAck | Internal, 0, 0x42, 0, 0x02, 0, 84, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        else if (cmd == Auth) say("security answer, " + d.Length + " bytes, starts " + BitConverter.ToString(d, 0, Math.Min(8, d.Length)));
    }

    bool askedHello;
    void Tell() { if (Changed != null) Changed(Pad); }

    // Called often: whatever has to happen after a while
    public void Tick(long now)
    {
        if (askAt >= 0 && now >= askAt && !Identified)
        {
            if (asked++ < 3) { Send(Identify, Internal); askAt = now + 1000; }
            else { askAt = -1; if (startAt < 0) { startAt = now; say("no description from the controller; starting it anyway"); } }
        }
        if (!Announced && startAt < 0 && now - begun > 3000) { startAt = now; say("no hello from the controller; starting it anyway"); }
        if (Started || startAt < 0 || now < startAt) return;
        Started = true;
        Send(PowerCmd, Internal, 0);
        Send(Led, Internal, 0, 1, 20);
        if (handshake) Send(Auth, WantsAck | Internal, Hello());
        SetRumble(0, 0);
        say("start commands sent" + (handshake ? ", with the first step of the security check" : ""));
    }

    static byte[] Hello()
    {
        var h = new byte[58];
        new byte[] { 0, 0x41, 0, 1, 0, 44, 1, 1, 0, 40 }.CopyTo(h, 0);
        var r = new byte[32];
        using (RandomNumberGenerator g = RandomNumberGenerator.Create()) g.GetBytes(r);
        r.CopyTo(h, 10);
        return h;
    }
}

// ---------------------------------------------------------------------- keeps the controllers connected
// The part of the radio this needs. The self-test replaces it with a pretend one.
interface IAir
{
    byte[] Own { get; }
    void AnswerPairing(byte[] controller);
    void AnswerConnect(int slot, byte[] controller);
    void SendData(int slot, byte[] controller, byte[] data);
    void RemoveController(int slot);
    void Beacon(bool pairing);
    void Led(uint mode);
}

class Client
{
    public int Slot;                            // 1 to 8, the adapter's own numbering
    public byte[] Address;
    public Gip Pad;
    public long Since;
    // Until it sends something, nobody knows whether our answer arrived
    public bool Heard;
    public long Answered;
    public int Answers, Repeats;
}

class ControllerLink
{
    public const int Most = 8;                  // what the adapter is made for
    readonly IAir radio;
    readonly Func<bool> gone;
    readonly BlockingCollection<KeyValuePair<byte, byte[]>> todo = new BlockingCollection<KeyValuePair<byte, byte[]>>();
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly Client[] slots = new Client[Most + 1];
    readonly HashSet<string> wantsCheck = new HashSet<string>();     // controllers that dropped out without the security check
    long pairingUntil = -1;

    public Action<Client, PadState> Changed;
    public Action<Client> Connected = null, Lost = null;
    public int Connections, Losses, Overflow;
    // How often in a row a controller said hello, got no reaction to it and asked to connect again
    public const string Unreached = "our messages don't reach the controller";
    public int Stuck;
    // Others get no answer, so that Microsoft's driver can have them. Caller: 1 one of these, 2 any other.
    public HashSet<string> OnlyThese;
    public int Caller;
    public readonly SortedDictionary<string, int> Kinds = new SortedDictionary<string, int>();

    public ControllerLink(UsbDevice usb, Radio radio) : this(radio, delegate { return usb.Gone; }) { usb.Received += Arrived; }
    public ControllerLink(IAir radio, Func<bool> gone) { this.radio = radio; this.gone = gone; }

    public IEnumerable<Client> Clients { get { for (int i = 1; i <= Most; i++) if (slots[i] != null) yield return slots[i]; } }
    public int Count { get { int n = 0; foreach (Client c in Clients) n++; return n; } }
    // The first one, or null while nothing is connected
    public Gip Pad { get { foreach (Client c in Clients) return c.Pad; return null; } }

    Client Find(byte[] address)
    {
        string a = Frames.Mac(address);
        foreach (Client c in Clients) if (Frames.Mac(c.Address) == a) return c;
        return null;
    }

    public void Arrived(byte pipe, byte[] b)
    {
        if (todo.Count > 4000) { Overflow++; return; }
        todo.Add(new KeyValuePair<byte, byte[]>(pipe, b));
    }

    // Handles what arrived within the given time. Always call it from the same thread.
    public void Work(int ms)
    {
        long end = clock.ElapsedMilliseconds + ms;
        do
        {
            KeyValuePair<byte, byte[]> item;
            if (todo.TryTake(out item, (int)Math.Max(0, Math.Min(20, end - clock.ElapsedMilliseconds)))) One(item.Key, item.Value);
            long now = clock.ElapsedMilliseconds;
            for (int i = 1; i <= Most; i++)
            {
                Client c = slots[i];
                if (c == null) continue;
                // It normally says hello after 0.5 s
                if (!c.Heard && c.Answers < 4 && now - c.Answered > 700) Answer(c, now);
                c.Pad.Tick(now);
                if (c.Pad.Identified) Stuck = 0;            // it answered a question, so sending works
                if (c.Pad.Goodbye) Drop(c, "the controller said goodbye", true);
            }
            if (pairingUntil >= 0 && now > pairingUntil) Pairing(false);
        } while (clock.ElapsedMilliseconds < end && !gone());
    }

    void Lamp() { radio.Led(pairingUntil >= 0 ? 0u : Count > 0 ? 1u : 2u); }

    void Pairing(bool on)
    {
        pairingUntil = on ? clock.ElapsedMilliseconds + 60000 : -1;
        radio.Beacon(on);
        Lamp();
        Log.Write(on ? "pairing for 60 s" : "pairing ended");
    }

    void Drop(Client c, string why, bool onPurpose)
    {
        long lasted = clock.ElapsedMilliseconds - c.Since;
        Losses++;
        slots[c.Slot] = null;
        if (!c.Heard) Log.Write("(" + c.Slot + ") was never heard; answers " + c.Answers + ", asked again " + c.Repeats);
        Log.Write("DISCONNECTED " + Frames.Tail(c.Address) + " (" + c.Slot + ") after " + (lasted / 1000.0).ToString("0.0") + " s: " + why);
        // Perhaps it insists on the security check, so begin one the next time
        if (!onPurpose && lasted < 30000 && wantsCheck.Add(Frames.Mac(c.Address))) Log.Write("its next connection starts the security check too");
        if (Lost != null) Lost(c);
        radio.RemoveController(c.Slot);
        Lamp();
    }

    void One(byte pipe, byte[] b)
    {
        string kind = Frames.Kind(pipe, b);
        int n;
        if (Kinds.TryGetValue(kind, out n) || Kinds.Count < 60) Kinds[kind] = n + 1;

        int ev = Frames.Event(pipe, b);
        if (ev == 4) { Pairing(true); return; }
        if (ev == 0x0E)
        {
            int slot = b.Length > 4 ? b[4] : 0;
            if (slot >= 1 && slot <= Most && slots[slot] != null) Drop(slots[slot], "the adapter lost it", false);
            return;
        }

        byte[] from;
        byte[] data = DataFrame.Read(b, out from);
        if (data != null)
        {
            Client c = Find(from);
            if (c == null) return;
            if (!c.Heard)
            {
                c.Heard = true;
                if (c.Answers > 1 || c.Repeats > 0) Log.Write("(" + c.Slot + ") first heard after " + (clock.ElapsedMilliseconds - c.Since) + " ms; answers " + c.Answers + ", asked again " + c.Repeats);
            }
            c.Pad.Receive(data, clock.ElapsedMilliseconds);
            return;
        }

        byte[][] m = Frames.Management(pipe, b);
        if (m == null) return;
        byte type = m[0][0];
        byte[] sender = m[2], body = m[3];
        if ((sender[0] & 1) != 0 || Array.TrueForAll(sender, delegate(byte x) { return x == 0; })) return;
        // Only while pairing, so that a neighbour's controller can't join
        if (type == 0x70 && body.Length >= 2 && body[0] == 0x70 && body[1] == 0x01 && pairingUntil >= 0)
        {
            radio.AnswerPairing(sender);
            Log.Write("paired with " + Frames.Tail(sender));
            Pairing(false);
            return;
        }
        if (Frames.Mac(m[1]) != Frames.Mac(radio.Own)) return;
        if (type == 0xA0) { Client c = Find(sender); if (c != null) Drop(c, "the controller left", true); }
        else if (type == 0x00)
        {
            bool wanted = OnlyThese == null || OnlyThese.Contains(Frames.Mac(sender));
            if (wanted) Caller = 1; else if (Caller == 0) Caller = 2;
            if (wanted) Join(sender);
        }
    }

    void Answer(Client c, long now)
    {
        c.Answers++;
        c.Answered = now;
        if (c.Answers > 1) Log.Write("(" + c.Slot + ") silent, so it gets answer " + c.Answers + " after " + (now - c.Since) + " ms");
        radio.AnswerConnect(c.Slot, c.Address);
    }

    void Join(byte[] sender)
    {
        long now = clock.ElapsedMilliseconds;
        Client c = Find(sender);
        if (c != null)
        {
            if (now - c.Since < 1000)
            {
                // The same request again: perhaps it missed the answer. Not too often, that can hang the chip.
                c.Repeats++;
                if (!c.Heard && now - c.Answered > 100) Answer(c, now);
                return;
            }
            if (c.Pad.Announced && !c.Pad.Identified && c.Pad.Inputs == 0) Stuck++;
            Drop(c, "it asked to connect again", false);
        }
        int slot = 1;
        while (slot <= Most && slots[slot] != null) slot++;
        if (slot > Most) return;
        byte[] to = (byte[])sender.Clone();
        c = new Client { Slot = slot, Address = to, Since = now };
        string name = "(" + slot + ") ";
        c.Pad = new Gip(delegate(byte[] p) { radio.SendData(slot, to, p); }, delegate(string s) { Log.Write(name + s); }, now, wantsCheck.Contains(Frames.Mac(to)));
        Client me = c;
        c.Pad.Changed = delegate(PadState p) { if (Changed != null) Changed(me, p); };
        slots[slot] = c;
        Answer(c, now);
        Lamp();
        Connections++;
        Log.Write("CONNECTED: controller " + Frames.Tail(to) + " (" + slot + ")");
        if (Connected != null) Connected(c);
    }

    // Turns the controllers off and waits a moment for them
    public void Close(int tenths = 15)
    {
        if (Count == 0) return;
        foreach (Client c in Clients) c.Pad.PowerOff();
        long until = clock.ElapsedMilliseconds + tenths * 100;
        while (clock.ElapsedMilliseconds < until && Count > 0 && !gone()) Work(20);
        for (int i = 1; i <= Most && !gone(); i++)
            if (slots[i] != null) Drop(slots[i], "it did not switch off in time", true);
    }
}
