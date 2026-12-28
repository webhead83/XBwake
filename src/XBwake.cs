// SPDX-License-Identifier: GPL-2.0-or-later
//
// XBwake: puts the PC to sleep so that the Xbox button can wake it, using the slim
// Xbox Wireless Adapter (045E:02FE). Built together with Radio.cs, which holds the radio code, and
// Nano.cs and VirtualPad.cs, which run a controller without Microsoft's driver (Nano mode).
//
//   XBwake.exe          tray icon (no admin rights; talks to the service)
//   XBwake.exe sleep    ask the service to sleep, then exit (for shortcuts)
//   XBwake.exe status   print the service's state
//   XBwake.exe rehearse  ask the service for a whole cycle without the sleep
//   XBwake.exe service  started by Windows, runs as SYSTEM
//   XBwake.exe cycle [dry]  started by the service: listen, sleep, let go
//   XBwake.exe play     started by the service in Nano mode: runs the controller
//   XBwake.exe curtain  started by the service while the PC starts: puts the lock screen picture away
//   XBwake.exe check    self-test, changes nothing
//   XBwake.exe version  print version and build number
//
// One cycle: Microsoft's driver -> WinUSB -> listen -> sleep -> wake -> Microsoft's driver.
// Normal Windows sleep (Game Bar, Start, power button, idle) can't wait for this, so the
// service lets the PC fall asleep, wakes it on a timer with the screen off, and runs the cycle then.
// The service puts Microsoft's driver back after every cycle, however it ended, and also
// when it finds the adapter still on WinUSB after a crash or power cut.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("XBwake")]
[assembly: AssemblyProduct("XBwake")]
// The version comes from the VERSION file, through the Version.cs that build.ps1 makes

// What a cycle needs from the PC. The self-test replaces this with a fake.
interface ISystem
{
    string Problem();                 // null if a cycle can start
    bool ControllerOn();
    bool OnWakeDriver();
    bool OnOfficialDriver();
    bool Plugged();
    void SwitchToWake();
    void SwitchToOfficial();
    // Returns null if it worked, otherwise what went wrong
    string Listen(string mode, WaitHandle cancel, Action<string> line);
    void Pause(int ms);
    void WakeIn(int seconds);         // 0 cancels
    void PlainSleep();
    void ScreenOn();                  // returns at once
    bool TimerWoke(DateTime since);   // did our own timer end the sleep, and not a person?
    string CanPlay();                 // Nano mode: null, or what is missing
    bool KnowsNano();                 // has a Nano ever been used here?
    // Returns null once the adapter is ready for the controller, otherwise what went wrong
    // With "ask" only a Nano gets an answer, and a line says who is calling
    string Play(bool ask, Action<string> line, Action<string> ended);
    void StopPlay();
    void ResetAdapter();              // restarts its USB port, like unplugging it for a moment
}

// ---------------------------------------------------------------------- one cycle at a time
class Engine
{
    public const string Idle = "idle", Busy = "busy", Failed = "failed";
    readonly ISystem pc;
    readonly object gate = new object();
    readonly ManualResetEvent cancel = new ManualResetEvent(false);
    Thread worker;
    string state = Idle, message = "Ready";

    // After a normal sleep. A controller that is still on needs time to give up, so later tries wait longer.
    static readonly int[] Delays = { 20, 120, 300 };
    public volatile bool AfterNormalSleep = true;
    volatile bool pending, preparing;
    int attempt, stuck;
    DateTime awake;

    // Nano mode: XBwake runs the controller itself instead of Microsoft's driver, so the adapter stays on WinUSB
    volatile bool nano, playing, gaveUp, stopping, suspending, deciding;
    volatile int pads;
    public int Pads { get { return pads; } }
    int failures;
    // Our messages don't reach the controller. Seen after a wake-up; it worked again on the fifth try.
    int unreached;
    const int MostUnreached = 6;
    volatile bool failing, resetFirst;
    string trouble;
    Stopwatch played = new Stopwatch();
    public Action<string> SaveNano;

    // Automatic: Microsoft's driver until a controller turns up that it would turn away, and again once all are off.
    // Then "nano" says what is wanted right now.
    volatile bool auto;
    volatile bool nanoCame, emptied, othersOnly;
    // After a wake-up the controller program first finds out who is calling, and answers only a Nano
    volatile bool asking, notNano;
    // Nano mode: the adapter already listens during this sleep, so the timer isn't needed
    volatile bool listening;
    readonly object timerGate = new object();
    volatile int onAir, nanosOn, unknownOn;
    Stopwatch still = Stopwatch.StartNew();
    public double EmptySeconds = 20, FirstSeconds = 60;

    public Engine(ISystem pc) { this.pc = pc; }

    // "on", "off" or "auto"
    public string NanoMode { get { return auto ? "auto" : nano ? "on" : "off"; } set { auto = value == "auto"; nano = value == "on"; } }
    bool Nano { get { return nano && !gaveUp && !stopping; } }

    public string Status { get { lock (gate) return state + "\t" + message; } }
    bool Working { get { lock (gate) return worker != null && worker.IsAlive; } }

    void Set(string s, string m)
    {
        lock (gate) { if (state == s && message == m) return; state = s; message = m; }
        Log.Write("STATE " + s + ": " + m);
    }

    bool Start(ThreadStart work)
    {
        lock (gate)
        {
            if (worker != null && worker.IsAlive) return false;
            cancel.Reset();
            state = Busy; message = "Starting";
            worker = new Thread(work) { IsBackground = true };
            worker.Start();
            return true;
        }
    }

    public string Command(string c)
    {
        if (c == "status") return Status;
        if (c == "cancel") { cancel.Set(); return "ok"; }
        if (c == "sleep") return Start(delegate { Cycle("", 60); }) ? "ok" : "already busy";
        if (c == "rehearse") return Start(delegate { Cycle("dry", 60); }) ? "ok" : "already busy";
        if (c == "nano") return NanoMode;
        if (c == "nano on" || c == "nano auto")
        {
            string why = pc.CanPlay();
            if (why != null) return why;
            failures = unreached = 0; gaveUp = false; trouble = null;
            Choose(c.Substring(5));
            Tick();
            return NanoMode;
        }
        if (c == "nano off") { Choose("off"); Tick(); return "off"; }
        return "unknown command";
    }

    void Choose(string mode)
    {
        auto = mode == "auto";
        // Someone who plays on a Nano right now can go on. Everyone else belongs on Microsoft's driver.
        nano = mode == "on" || (auto && playing && nanosOn > 0);
        asking = false;
        still = Stopwatch.StartNew();
        Log.Write("Nano mode: " + mode);
        if (SaveNano != null) SaveNano(mode);
    }

    // Microsoft's driver just met a controller that it will turn away
    public void NanoSeen()
    {
        if (!auto || nano || gaveUp || stopping || suspending) return;
        // Automatic is the default, also on PCs without the virtual controller driver
        string why = pc.CanPlay();
        if (why != null) { Log.Write("a Nano wants to connect, but " + why); return; }
        Log.Write("a Nano wants to connect, so Nano mode starts");
        nano = true;
        Later();
    }

    // Automatic: is there still a reason to stay in Nano mode?
    void LeaveNano()
    {
        if (!auto || !nano || !playing || pending || deciding || suspending || Working) return;
        bool empty = onAir == 0 && still.Elapsed.TotalSeconds > (nanoCame ? EmptySeconds : FirstSeconds);
        // The Nano that was seen did not make it, but another controller did. One that hasn't said what it is may be the Nano.
        bool missed = !nanoCame && onAir > 0 && unknownOn == 0 && played.Elapsed.TotalSeconds > FirstSeconds;
        if (!empty && !othersOnly && !missed && !notNano) return;
        Log.Write(notNano ? "no Nano is calling, so Microsoft's driver goes back" : empty ? "all controllers are off, so Microsoft's driver goes back" : "only controllers that work with Microsoft's driver are on, so it goes back");
        nano = false;
        Start(delegate { StopPlaying(); End(Restore(), null); });
    }

    // Called by Windows itself while it goes to sleep or wakes, so this has to be quick
    public void PowerEvent(uint type)
    {
        if (type == 4)
        {
            suspending = true;
            listening = false;
            if (Working || !AfterNormalSleep ||  !(pc.OnOfficialDriver() || (Nano && pc.OnWakeDriver()))) return;
            attempt = 0;
            Schedule();
        }
        else if (type == 7)
        {
            if (preparing) { Log.Write("someone is at the PC, so it stays on"); cancel.Set(); }
        }
        else if (type == 18)
        {
            suspending = false;
            if (listening) { listening = false; deciding = true; new Thread(delegate() { try { StartAfresh(); } finally { deciding = false; } }) { IsBackground = true }.Start(); }
            else if (pending) { deciding = true; awake = DateTime.UtcNow; new Thread(Resumed) { IsBackground = true }.Start(); }
            else if (nano) Later();
        }
    }

    void Schedule()
    {
        lock (timerGate) { pc.WakeIn(Delays[attempt]); pending = true; }
        Log.Write("normal sleep: the PC will wake in " + Delays[attempt] + " s to get the adapter ready");
    }

    void Resumed()
    {
        pending = false;
        try
        {
            pc.WakeIn(0);
            // Windows can also report "someone is there" for our own timer, so only its record of
            // what woke the PC can be trusted.
            if (pc.TimerWoke(awake)) { for (int i = 0; i < 100 && !Start(AfterSleep); i++) pc.Pause(100); return; }
            Log.Write("something else woke the PC, so it stays on");
            StartAfresh();
        }
        finally { deciding = false; }
    }

    // The controller program kept listening during the sleep, so it has to be started again
    void StartAfresh()
    {
        if (!nano) return;
        if (playing) StopPlaying();
        asking = auto;
        Later();
    }

    // The controller program reports this while Windows waits for it. If it comes too late, the timer simply stays.
    void NoTimer()
    {
        lock (timerGate)
        {
            if (!suspending || !pending) return;
            pc.WakeIn(0);
            pending = false;
            listening = true;
        }
        Log.Write("the adapter is listening already, so the PC can sleep on without the short wake-up");
    }

    // As soon as nothing else is going on: does the controller need to be started?
    void Later()
    {
        new Thread(delegate()
        {
            for (int i = 0; i < 600; i++)
            {
                if (!Working && !deciding && !failing) { PlayTick(); return; }
                pc.Pause(100);
            }
        }) { IsBackground = true }.Start();
    }

    void AfterSleep()
    {
        Log.Write("getting the adapter ready after a normal sleep, attempt " + (attempt + 1));
        preparing = true;
        string error = Cycle("quiet", 4);
        preparing = false;
        if (error == null || cancel.WaitOne(0)) return;
        // Whatever went wrong, the user wanted the PC asleep
        if (++attempt < Delays.Length) Schedule();
        Log.Write("back to sleep without the Xbox button");
        pc.PlainSleep();
    }

    // Called every so often: repairs what an interrupted cycle left behind
    public void Tick()
    {
        LeaveNano();
        if (Working) return;
        if (Nano) { PlayTick(); return; }
        if (playing) { Start(delegate { StopPlaying(); End(Restore(), null); }); return; }
        if (pc.OnWakeDriver()) { Start(delegate { Log.Write("the adapter was left on the wake driver"); End(Restore(), null); }); return; }
        // Neither driver runs: a switch got stuck. Seen twice, so not just being plugged in; and don't try for ever.
        if (pc.OnOfficialDriver() || !pc.Plugged()) { stuck = 0; return; }
        stuck++;
        if (stuck == 2 || stuck == 6) Start(delegate { Log.Write("the adapter has no working driver"); End(Restore(), null); });
    }

    // Starts the controller again when it should be running and isn't
    public void PlayTick()
    {
        LeaveNano();
        if (Nano && playing && !Working && !suspending) Set(Idle, Ready());
        if (!Nano || playing || pending || deciding || failing || suspending || Working) return;
        if (!pc.Plugged()) { Set(Idle, "Nano mode: the Xbox adapter is not plugged in"); return; }
        Start(EnterPlay);
    }

    void EnterPlay()
    {
        string error = pc.Problem();
        if (error == null) error = pc.CanPlay();
        // Not when automatic: whoever switched the Nano on is waiting for it
        if (error == null && !auto && !pc.OnWakeDriver())
        {
            // If it stays on, restarting the USB port gets past it
            WaitForControllerOff(60);
            if (cancel.WaitOne(0))
            {
                if (!stopping) Choose("off");
                End(true, null);
                return;
            }
        }
        if (error == null) error = BeginPlay();
        End(error == null || PlayFailed(error), null);
    }

    string BeginPlay()
    {
        Set(Busy, "Starting Nano mode");
        string error;
        pads = 0; onAir = nanosOn = unknownOn = 0; nanoCame = emptied = othersOnly = notNano = false; still = Stopwatch.StartNew(); playing = true;
        try
        {
            if (!pc.OnWakeDriver()) pc.SwitchToWake();
            if (resetFirst) { resetFirst = false; pc.ResetAdapter(); }
            error = pc.Play(asking, PlayLine, PlayEnded);
        }
        catch (Exception ex) { error = ex.Message; }
        if (error != null) playing = false;
        else { trouble = null; played = Stopwatch.StartNew(); }
        return error;
    }

    void StopPlaying() { playing = asking = false; pads = 0; pc.StopPlay(); }

    void PlayLine(string line)
    {
        if (line.Contains("LISTENING while the PC goes to sleep, adapter D2")) { NoTimer(); return; }
        if (line.Contains("CALLER: "))
        {
            if (!asking) return;
            asking = false;
            notNano = !line.Contains("CALLER: nano");
            Later();
            return;
        }
        const string air = "ON AIR: ", mark = "IN GAMES: ";
        int at = line.IndexOf(air), n;
        if (at >= 0)
        {
            // all, Nanos, not known yet
            string[] p = line.Substring(at + air.Length).Split(' ');
            int all = int.Parse(p[0]), nanos = int.Parse(p[1]), unknown = int.Parse(p[2]);
            if (nanos > 0) { nanoCame = true; emptied = false; }
            if (all == 0 && onAir > 0) { still = Stopwatch.StartNew(); if (nanoCame) emptied = true; }
            othersOnly = emptied && all > 0 && nanos == 0 && unknown == 0;
            unknownOn = unknown; onAir = all; nanosOn = nanos;
            return;
        }
        at = line.IndexOf(mark);
        if (at < 0 || !int.TryParse(line.Substring(at + mark.Length), out n)) return;
        pads = n;
        if (n > 0) unreached = 0;
        if (playing && !Working) Set(Idle, Ready());
    }

    // It ended by itself: null when the PC goes to sleep, otherwise what went wrong
    void PlayEnded(string error)
    {
        playing = false; pads = 0;
        if (suspending || stopping) return;
        if (error == null) { Later(); return; }
        Log.Write("Nano mode ended: " + error);
        // Nothing may start it again before this failure has been counted
        failing = true;
        try
        {
            pc.Pause(1000);
            if (played.Elapsed.TotalSeconds > 60) failures = 0;
            // Unplugging the adapter is not a failure
            if (pc.Plugged()) Start(delegate { End(PlayFailed(error), null); });
        }
        finally { failing = false; }
        Later();
    }

    // Three failures in a row: better a PC with Microsoft's driver than one that keeps trying.
    // Returns false if that driver could not be put back.
    bool PlayFailed(string error)
    {
        trouble = error;
        if (error.Contains(ControllerLink.Unreached) || error.Contains("bulk write failed"))
        {
            unreached++;
            Log.Write("Nano mode, the controller was not reached, " + unreached + " of " + MostUnreached + ": " + error);
            if (unreached < MostUnreached) { resetFirst = true; return true; }
        }
        else
        {
            failures++;
            Log.Write("Nano mode, failure " + failures + ": " + error);
            if (failures < 3) return true;
        }
        gaveUp = true;
        if (auto) nano = false;
        return Restore();
    }

    // The service ends: leave the PC with Microsoft's driver, unless there is no time for it
    public void Stop(int ms, bool restore)
    {
        stopping = true;
        cancel.Set();
        Thread t; lock (gate) t = worker;
        if (t != null && !t.Join(ms)) return;
        if (playing) StopPlaying();
        if (restore && nano && pc.OnWakeDriver()) End(Restore(), null);
    }

    // Returns null if it worked
    string Cycle(string mode, int controllerSeconds)
    {
        string error = null;
        bool touched = false;
        // Who wakes the PC only matters where Nano mode can run. Asking takes about 5 s, and without
        // a remembered Nano the answer is always "other": Microsoft's driver then meets a new one.
        bool ask = pc.CanPlay() == null && (nano || pc.KnowsNano());
        try
        {
            if (playing) { Set(Busy, "Turning the controllers off"); StopPlaying(); }
            bool ours = Nano && pc.OnWakeDriver();
            error = pc.Problem();
            if (error == null && !ours) error = WaitForControllerOff(controllerSeconds);
            // It goes off when the PC sleeps, so if it is connected now, someone switched it on
            if (error == StillOn && mode == "quiet") { Pressed(); End(GoOn(false), null); return null; }
            if (error == null)
            {
                Set(Busy, "Getting the adapter ready");
                touched = true;
                if (!ours) pc.SwitchToWake();
                error = pc.Listen(auto && ask ? (mode + " who").Trim() : mode, cancel, delegate(string line)
                {
                    // Pressed before the PC slept: who it was decides which driver the PC gets
                    if (auto && ask && line.Contains("CALLER: ")) nano = line.Contains("CALLER: nano");
                    if (line.Contains("GOING TO SLEEP")) preparing = false;
                    if (line.Contains("GOING TO SLEEP")) Set(Busy, "Going to sleep. Press the Xbox button to wake the PC");
                    if (line.Contains("AWAKE") && auto && ask && !gaveUp) nano = asking = true;
                    if (line.Contains("AWAKE")) { Set(Busy, "Awake. Getting the controller ready"); pc.ScreenOn(); }
                });
                if (error == Listener.ButtonPressed) { Pressed(); error = null; }
            }
        }
        catch (Exception ex) { error = ex.Message; }
        // Nano mode stays off while the PC is about to go back to sleep
        bool again = mode == "quiet" && error != null && !cancel.WaitOne(0);
        End(again && Nano || GoOn(touched), error);
        return error;
    }

    // After a cycle: back to whatever runs the controller. False if Microsoft's driver could not be put back.
    bool GoOn(bool touched)
    {
        if (!Nano) return !touched && !pc.OnWakeDriver() || Restore();
        string e = BeginPlay();
        return e == null || PlayFailed(e);
    }

    void Pressed()
    {
        Log.Write("the Xbox button was pressed, so the PC stays on");
        preparing = false;
        pc.ScreenOn();
    }

    string Ready()
    {
        if (!nano) return "Ready";
        if (playing && asking) return "Finding out which controller is calling";
        if (playing) return pads > 1 ? "Nano mode: " + pads + " controllers connected" : pads == 1 ? "Nano mode: controller connected" : "Nano mode: ready for the controller";
        return trouble == null ? "Nano mode: not started yet" : "Nano mode will try again: " + trouble;
    }

    void End(bool back, string error)
    {
        if (!back) Set(Failed, "Microsoft's driver could not be put back. Unplug the adapter and plug it back in");
        else if (cancel.WaitOne(0) && error != null) Set(Idle, "Cancelled");
        else if (error != null) Set(Failed, error);
        else if (gaveUp) Set(Failed, "Nano mode stopped, Microsoft's driver is in use: " + trouble);
        else Set(Idle, Ready());
    }

    const string StillOn = "The controller was still on, so the PC was not put to sleep";

    // Steam and games keep a connected controller open, which blocks the driver switch
    string WaitForControllerOff(int seconds)
    {
        if (!pc.ControllerOn()) return null;
        Set(Busy, "Turn the controller off: hold the Xbox button until its light goes out");
        for (int i = 0; i < seconds * 2; i++)
        {
            if (cancel.WaitOne(0)) return "Cancelled";
            pc.Pause(500);
            if (!pc.ControllerOn()) { pc.Pause(2000); return null; }
        }
        return StillOn;
    }

    // Right after waking Windows can still be busy with the adapter, so try more than once
    bool Restore()
    {
        Set(Busy, "Putting Microsoft's driver back");
        for (int i = 1; i <= 5; i++)
        {
            try { if (!pc.OnOfficialDriver()) pc.SwitchToOfficial(); return true; }
            catch (Exception ex) { Log.Write("switch back, attempt " + i + ": " + ex.Message); }
            pc.Pause(2000);
        }
        return false;
    }
}

// ---------------------------------------------------------------------- the signed-in user
static class UserSession
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public string reserved, desktop, title;
        public int x, y, w, h, cx, cy, fill, flags; public short show, cb2;
        public IntPtr reserved2, stdin, stdout, stderr;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr process, thread; public int pid, tid; }

    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQueryUserToken(uint session, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(IntPtr token, string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string dir, ref StartupInfo si, out ProcessInfo pi);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    // Runs this program in the user's session with the user's own rights
    public static void Run(string argument)
    {
        IntPtr token;
        if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out token))
            throw new LabException("nobody is signed in, error " + Marshal.GetLastWin32Error());
        try
        {
            string exe = Application.ExecutablePath;
            var si = new StartupInfo { desktop = @"winsta0\default" };
            si.cb = Marshal.SizeOf(typeof(StartupInfo));
            ProcessInfo pi;
            if (!CreateProcessAsUserW(token, exe, new StringBuilder("\"" + exe + "\" " + argument), IntPtr.Zero, IntPtr.Zero, false,
                0x08000000, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi))
                throw new LabException("could not start in the user's session, error " + Marshal.GetLastWin32Error());
            CloseHandle(pi.process);
            CloseHandle(pi.thread);
        }
        finally { CloseHandle(token); }
    }
}

// ---------------------------------------------------------------------- the real PC
class RealSystem : ISystem
{
    const string HardwareId = @"USB\VID_045E&PID_02FE";
    const string OfficialMark = "mt7612US.cat", WakeMark = "XBOX-WAKE-TOGGLE-WINUSB";

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string id, string inf, uint flags, out bool reboot);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Locate_DevNodeW(out uint inst, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_Parent(out uint parent, uint inst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_IDW(uint inst, StringBuilder id, int len, uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint inst, uint flags);

    public static List<string> Packages(string mark)
    {
        var found = new List<string>();
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        foreach (string f in Directory.GetFiles(dir, "oem*.inf"))
            try { if (File.ReadAllText(f).IndexOf(mark, StringComparison.OrdinalIgnoreCase) >= 0) found.Add(f); }
            catch (IOException) { }
        return found;
    }

    static string Package(string mark, string name)
    {
        List<string> l = Packages(mark);
        if (l.Count != 1) throw new LabException(name + (l.Count == 0 ? " is not installed" : " is installed more than once"));
        return l[0];
    }

    // Microsoft's own file, read where Windows keeps it. Firmware checks its fingerprint.
    public static string FirmwarePath()
    {
        string store = Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository");
        string other = null;
        foreach (string d in Directory.GetDirectories(store, "mt7612us_rl.inf_*"))
        {
            string f = Path.Combine(d, "FW_ACC_00U.bin");
            if (!File.Exists(f)) continue;
            // Windows can keep older versions next to the one in use
            try { new Firmware(f); return f; } catch (LabException) { other = f; }
        }
        throw new LabException(other == null ? "Microsoft's adapter driver is not in the Windows driver store" : "this version of Microsoft's adapter driver is not supported");
    }

    static string Parent(string id)
    {
        uint inst, parent;
        var b = new StringBuilder(256);
        if (CM_Locate_DevNodeW(out inst, id, 0) != 0 || CM_Get_Parent(out parent, inst, 0) != 0 || CM_Get_Device_IDW(parent, b, b.Capacity, 0) != 0) return "";
        return b.ToString();
    }

    static bool Started(string id)
    {
        uint inst, status, problem;
        return id != null && CM_Locate_DevNodeW(out inst, id, 0) == 0 && CM_Get_DevNode_Status(out status, out problem, inst, 0) == 0 && (status & 8) != 0 && problem == 0;
    }

    static bool On(string service)
    {
        string id = Pnp.AdapterId();
        return id != null && string.Equals(Pnp.Service(id), service, StringComparison.OrdinalIgnoreCase);
    }

    public string Problem()
    {
        if (Pnp.AdapterId() == null) return "The Xbox adapter is not plugged in";
        try
        {
            Package(OfficialMark, "Microsoft's adapter driver");
            Package(WakeMark, "The XBwake adapter driver");
            new Firmware(FirmwarePath());
        }
        catch (Exception ex) { return ex.Message; }
        return null;
    }

    // Controllers on this adapter only, so one on a cable doesn't get in the way
    public bool ControllerOn()
    {
        foreach (string id in Pnp.XboxDevices())
            if (id.StartsWith(@"USB\") && !id.StartsWith(Pnp.AdapterPrefix) && Parent(id).StartsWith(Pnp.AdapterPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public bool Plugged() { return Pnp.AdapterId() != null; }
    public bool OnWakeDriver() { return On("WinUSB"); }
    public bool OnOfficialDriver() { return On("mt7612US") && Started(Pnp.AdapterId()); }
    public void SwitchToWake() { Switch(Package(WakeMark, "The XBwake adapter driver"), delegate { return OnWakeDriver() && Pnp.WakeInterfacePath() != null; }); }
    public void SwitchToOfficial() { Switch(Package(OfficialMark, "Microsoft's adapter driver"), OnOfficialDriver); }

    static void Switch(string inf, Func<bool> ready)
    {
        Stopwatch w = Stopwatch.StartNew();
        for (int round = 1; round <= 2; round++)
        {
            bool blocked;
            // Force this package, and never show a window: a service has nobody to click it
            if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, inf, 1 | 4, out blocked))
                throw new LabException("Windows could not switch the adapter's driver, error 0x" + Marshal.GetLastWin32Error().ToString("X8"));
            if (blocked || !Until(ready, 12))
            {
                // A program that keeps the adapter open stops Windows from changing over. Unplugging would
                // finish the change, and restarting the USB port does the same.
                Log.Write((blocked ? "something keeps the adapter open" : "the adapter did not start") + "; restarting its USB port");
                RestartPort();
                if (!Until(ready, 12)) continue;
            }
            Log.Write("switched to " + Path.GetFileName(inf) + " in " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
            return;
        }
        throw new LabException("the adapter did not start after the driver switch");
    }

    static bool Until(Func<bool> ready, int seconds)
    {
        Stopwatch w = Stopwatch.StartNew();
        while (!ready())
        {
            if (w.Elapsed.TotalSeconds > seconds) return false;
            Thread.Sleep(200);
        }
        return true;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string id, [Out] char[] buf, int len, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint how, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, uint[] input, int inLen, [Out] uint[] output, int outLen, out int got, IntPtr o);

    // The hub the adapter is plugged into, and which of its ports
    public static string Port(out uint port)
    {
        string id = Pnp.AdapterId();
        byte[] address = Pnp.Prop(id, 30);          // DEVPKEY_Device_Address: the port number for a USB device
        if (id == null || address == null || address.Length < 4) throw new LabException("the adapter's USB port was not found");
        port = BitConverter.ToUInt32(address, 0);
        var hubs = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
        var b = new char[1024];
        int e = CM_Get_Device_Interface_ListW(ref hubs, Parent(id), b, b.Length, 0);
        string path = new string(b).Split('\0')[0];
        if (e != 0 || path.Length == 0 || port == 0) throw new LabException("the adapter's USB hub was not found, " + e);
        return path;
    }

    static void RestartPort()
    {
        uint port;
        string hub = Port(out port);
        using (var h = CreateFileW(hub, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (h.IsInvalid) throw new LabException("the USB hub could not be opened, error " + Marshal.GetLastWin32Error());
            var p = new[] { port, 0u };
            int got;
            if (!DeviceIoControl(h, 0x220444, p, 8, p, 8, out got, IntPtr.Zero))      // IOCTL_USB_HUB_CYCLE_PORT
                throw new LabException("the USB port could not be restarted, error " + Marshal.GetLastWin32Error());
            Log.Write("USB port " + port + " restarted, status " + p[1].ToString("X"));
        }
        Thread.Sleep(1500);
    }

    public void ResetAdapter()
    {
        Stopwatch w = Stopwatch.StartNew();
        RestartPort();
        if (!Until(delegate { return OnWakeDriver() && Pnp.WakeInterfacePath() != null; }, 12)) throw new LabException("the adapter did not come back after its USB port was restarted");
        Log.Write("the adapter is back after " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
    }

    // The radio address Microsoft's driver uses, which the controller looks for
    static readonly string AddressFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "adapter-address.txt");

    public static void Remember(byte[] a)
    {
        try { File.WriteAllText(AddressFile, Frames.Mac(a)); } catch (Exception ex) { Log.Write("address not saved: " + ex.Message); }
    }

    public static byte[] Recall()
    {
        try
        {
            string s = File.Exists(AddressFile) ? File.ReadAllText(AddressFile) : null;
            return s == null ? null : ParseAddress(s);
        }
        catch (Exception ex) { Log.Write("no remembered address: " + ex.Message); return null; }
    }

    public static byte[] ParseAddress(string s)
    {
        string[] p = s.Trim().Split(':', '-');
        if (p.Length != 6) throw new FormatException("not an address: " + s);
        return Array.ConvertAll(p, delegate(string x) { return Convert.ToByte(x, 16); });
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWaitableTimerW(IntPtr security, bool manual, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr done, IntPtr arg, bool resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelWaitableTimer(IntPtr h);
    static readonly IntPtr alarm = CreateWaitableTimerW(IntPtr.Zero, true, null);

    public void WakeIn(int seconds)
    {
        if (seconds == 0) { CancelWaitableTimer(alarm); return; }
        long at = DateTime.UtcNow.AddSeconds(seconds).ToFileTimeUtc();      // clock time, which goes on during sleep
        bool ok = SetWaitableTimer(alarm, ref at, 0, IntPtr.Zero, IntPtr.Zero, true);
        int e = Marshal.GetLastWin32Error();
        if (!ok || e == 50) throw new LabException("Windows did not accept the timed wake-up, error " + e);
    }

    public void PlainSleep() { Power.Sleep(); }

    // After a timed wake the screen stays off until someone uses the PC, and Windows ignores
    // screen requests from services. So do it as the signed-in user.
    public void ScreenOn()
    {
        new Thread(delegate()
        {
            try
            {
                if (Power.DisplayOn.WaitOne(1000)) { Log.Write("the screen is already on"); return; }
                for (int i = 1; i <= 3; i++)
                {
                    UserSession.Run("nudge");
                    bool on = Power.DisplayOn.WaitOne(3000);
                    Log.Write("screen, attempt " + i + ": " + (on ? "on" : "still off"));
                    if (on) return;
                }
            }
            catch (Exception ex) { Log.Write("screen: " + ex.Message); }
        }) { IsBackground = true }.Start();
    }

    // Windows writes this record about a second after waking. Type 8 is a timer and names its owner;
    // 5 is a device and 1 the power button. No record counts as a person: better on than asleep.
    public bool TimerWoke(DateTime since)
    {
        for (int i = 0; i < 40; i++)
        {
            foreach (string[] e in Wakes())
                if (DateTime.Parse(e[0], null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime() >= since.AddSeconds(-1))
                {
                    Log.Write("woken by: type " + e[1] + ", " + e[2]);
                    return e[1] == "8" && e[2].EndsWith(@"\XBwake.exe", StringComparison.OrdinalIgnoreCase);
                }
            Thread.Sleep(200);
        }
        Log.Write("Windows did not record what woke the PC");
        return false;
    }

    // The last few wakes, newest first: time, type, owner of the timer or name of the device
    public static List<string[]> Wakes()
    {
        var found = new List<string[]>();
        var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName,
            "*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]") { ReverseDirection = true };
        using (var r = new System.Diagnostics.Eventing.Reader.EventLogReader(q))
            for (int i = 0; i < 3; i++)
                using (System.Diagnostics.Eventing.Reader.EventRecord e = r.ReadEvent())
                {
                    if (e == null) break;
                    var x = new System.Xml.XmlDocument();
                    x.LoadXml(e.ToXml());
                    string type = "", owner = "", text = "";
                    foreach (System.Xml.XmlNode n in x.GetElementsByTagName("Data"))
                    {
                        string name = n.Attributes["Name"] == null ? "" : n.Attributes["Name"].Value;
                        if (name == "WakeSourceType") type = n.InnerText;
                        if (name == "WakeTimerOwner") owner = n.InnerText;
                        if (name == "WakeSourceText") text = n.InnerText;
                    }
                    found.Add(new[] { e.TimeCreated.Value.ToUniversalTime().ToString("o"), type, owner.Length > 0 ? owner : text });
                }
        return found;
    }

    public string Listen(string mode, WaitHandle cancel, Action<string> line)
    {
        var info = new ProcessStartInfo(Application.ExecutablePath, "cycle " + mode)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        string error = null;
        bool asleep = false;
        long since = Stopwatch.GetTimestamp();
        using (Process p = Process.Start(info))
        {
            p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                int at = e.Data.IndexOf("ERROR: ");
                if (at >= 0) error = e.Data.Substring(at + 7);
                if (e.Data.Contains("GOING TO SLEEP")) asleep = true;
                if (e.Data.Contains("AWAKE")) { Interlocked.Exchange(ref since, Stopwatch.GetTimestamp()); asleep = false; }
                line(e.Data);
            };
            p.BeginOutputReadLine();
            bool told = false;
            while (!p.WaitForExit(200))
            {
                if (!told && cancel.WaitOne(0)) { told = true; try { p.StandardInput.WriteLine("stop"); } catch (IOException) { } }
                // No limit while the PC sleeps
                if (!asleep && (Stopwatch.GetTimestamp() - Interlocked.Read(ref since)) / (double)Stopwatch.Frequency > 60)
                {
                    try { p.Kill(); } catch (InvalidOperationException) { }
                    return "The adapter did not respond in time";
                }
            }
            p.WaitForExit();      // also waits for the last output lines
            return p.ExitCode == 0 ? null : error ?? "The adapter program stopped with code " + p.ExitCode;
        }
    }

    public string CanPlay() { return VirtualPad.Available ? null : VirtualPad.Missing; }
    public bool KnowsNano() { return NanoList.Load().Count > 0; }

    Process player;

    public string Play(bool ask, Action<string> line, Action<string> ended)
    {
        var ready = new ManualResetEvent(false);
        string error = null;
        Process p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, ask ? "play ask" : "play")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        });
        p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            int at = e.Data.IndexOf("ERROR: ");
            if (at >= 0) error = e.Data.Substring(at + 7);
            if (e.Data.EndsWith("  PLAYING")) ready.Set();
            line(e.Data);
        };
        p.BeginOutputReadLine();
        for (int i = 0; i < 300 && !ready.WaitOne(100); i++)
            if (p.HasExited) { p.WaitForExit(); return error ?? "the controller program stopped with code " + p.ExitCode; }
        if (!ready.WaitOne(0)) { Kill(p); return "the adapter did not respond in time"; }
        player = p;
        new Thread(delegate()
        {
            p.WaitForExit();
            // StopPlay takes it first when the end was asked for
            if (Interlocked.CompareExchange(ref player, null, p) == p)
                ended(p.ExitCode == 0 ? null : error ?? "the controller program stopped with code " + p.ExitCode);
        }) { IsBackground = true }.Start();
        return null;
    }

    static void Kill(Process p) { try { p.Kill(); p.WaitForExit(5000); } catch (Exception ex) { Log.Write("controller program: " + ex.Message); } }

    public void StopPlay()
    {
        Process p = Interlocked.Exchange(ref player, null);
        if (p == null) return;
        try { p.StandardInput.WriteLine("stop"); } catch (IOException) { }
        if (!p.WaitForExit(8000)) { Log.Write("the controller program did not stop in time"); Kill(p); }
    }

    public void Pause(int ms) { Thread.Sleep(ms); }
}

// ---------------------------------------------------------------------- pipe between tray and service
static class Pipe
{
    public const string Name = "XBwake";

    // People signed in at this PC may talk to the service; nobody may over the network
    static PipeSecurity Rules()
    {
        var s = new PipeSecurity();
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
        return s;
    }

    public static void Serve(string name, Func<string, string> answer)
    {
        for (int i = 0; i < 3; i++)
        {
            var t = new Thread(delegate()
            {
                while (true)
                {
                    try
                    {
                        using (var p = new NamedPipeServerStream(name, PipeDirection.InOut, 3, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256, 1024, Rules()))
                        {
                            p.WaitForConnection();
                            // Someone who connects and says nothing is dropped
                            using (new System.Threading.Timer(delegate { try { p.Dispose(); } catch (Exception) { } }, null, 3000, Timeout.Infinite))
                            {
                                byte[] b = Encoding.UTF8.GetBytes(answer(ReadLine(p)) + "\n");
                                p.Write(b, 0, b.Length);
                                p.WaitForPipeDrain();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is ObjectDisposedException)) Log.Write("pipe: " + ex.Message);
                        Thread.Sleep(100);
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    static string ReadLine(Stream s)
    {
        var l = new List<byte>();
        for (int c = s.ReadByte(); c >= 0 && c != '\n' && l.Count < 500; c = s.ReadByte()) l.Add((byte)c);
        return Encoding.UTF8.GetString(l.ToArray()).Trim();
    }

    // null if the service doesn't answer in time
    public static string Ask(string name, string command)
    {
        try
        {
            using (var p = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                p.Connect(1000);
                byte[] b = Encoding.UTF8.GetBytes(command + "\n");
                p.Write(b, 0, b.Length);
                var got = new StringBuilder();
                var buf = new byte[512];
                while (got.ToString().IndexOf('\n') < 0)
                {
                    IAsyncResult r = p.BeginRead(buf, 0, buf.Length, null, null);
                    if (!r.AsyncWaitHandle.WaitOne(4000)) return null;      // closing the pipe ends the read
                    int n = p.EndRead(r);
                    if (n == 0) break;
                    got.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
                string a = got.ToString().Trim();
                return a.Length > 0 ? a : null;
            }
        }
        catch (Exception) { return null; }
    }
}

// ---------------------------------------------------------------------- Windows service
class WakeService : ServiceBase
{
    Engine engine;
    System.Threading.Timer timer, quick;

    public WakeService() { ServiceName = "XBwake"; CanShutdown = true; CanHandleSessionChangeEvent = true; }

    protected override void OnStart(string[] args)
    {
        XBwakeProgram.OpenLog("service");
        var pc = new RealSystem();
        engine = new Engine(pc);
        picture = new LockWatch(delegate { return engine.Pads > 0 || pc.ControllerOn(); });
        try { picture.Start(); } catch (Exception ex) { Log.Write("lock screen picture: " + ex.Message); }
        engine.AfterNormalSleep = !File.Exists(OffFile);
        engine.NanoMode = File.Exists(AutoFile) ? "auto" : File.Exists(NanoFile) ? "on" : "off";
        watch = new ControllerWatch(delegate(int vendor, int product, bool adapter, byte[] address)
        {
            Log.Write("Microsoft's driver met controller " + vendor.ToString("X4") + ":" + product.ToString("X4") + (adapter ? "" : ", not over the adapter"));
            if (!adapter || vendor != NanoList.Vendor || product != NanoList.Product) return;
            if (address != null) NanoList.Learn(address);
            engine.NanoSeen();
        });
        engine.SaveNano = delegate(string mode)
        {
            File.Delete(AutoFile); File.Delete(NanoFile);
            if (mode != "off") File.WriteAllText(mode == "auto" ? AutoFile : NanoFile, "");
            Watch();
        };
        Watch();
        Power.Changed = engine.PowerEvent;
        Power.Start(false);
        Pipe.Serve(Pipe.Name, Command);
        timer = new System.Threading.Timer(delegate { try { engine.Tick(); } catch (Exception ex) { Log.Write("check: " + ex.Message); } }, null, 2000, 30000);
        // An adapter that was unplugged should work again soon after it is back
        quick = new System.Threading.Timer(delegate { try { Watch(); engine.PlayTick(); } catch (Exception ex) { Log.Write("check: " + ex.Message); } }, null, 10000, 5000);
        Log.Write("service started; Nano mode " + engine.NanoMode);
    }

    static readonly string OffFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "normal-sleep-off");
    public static bool NormalSleepOff { get { return File.Exists(OffFile); } }
    static readonly string NanoFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "nano-mode-on");
    static readonly string AutoFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "nano-mode-auto");
    ControllerWatch watch;
    LockWatch picture;

    // Before Windows shows the sign-in screen again
    protected override void OnSessionChange(SessionChangeDescription c)
    {
        if (c.Reason == SessionChangeReason.SessionLogoff && c.SessionId == (int)ConsoleUser.WTSGetActiveConsoleSessionId()) picture.SignedOut();
    }

    // Only as long as it is needed
    void Watch()
    {
        if (engine.NanoMode != "auto") { watch.Stop(); return; }
        if (watch.Running) return;
        Log.Write(watch.Start() ? "watching for controllers" : watch.Trouble);
    }

    string Command(string c)
    {
        if (c == "normal on") { File.Delete(OffFile); engine.AfterNormalSleep = true; }
        else if (c == "normal off") { File.WriteAllText(OffFile, ""); engine.AfterNormalSleep = false; }
        else if (c == "screen") { new RealSystem().ScreenOn(); return "ok"; }
        else if (c != "normal") return engine.Command(c);
        Log.Write("after normal sleep: " + engine.AfterNormalSleep);
        return engine.AfterNormalSleep ? "on" : "off";
    }

    protected override void OnStop()
    {
        timer.Dispose();
        quick.Dispose();
        picture.End();
        watch.Stop();
        RequestAdditionalTime(120000);
        engine.Stop(55000, true);
        Log.Write("service stopped");
    }

    protected override void OnShutdown() { picture.ShutDown(); watch.Stop(); engine.Stop(10000, false); }
}

// ---------------------------------------------------------------------- tray icon
class Tray : ApplicationContext
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);

    class HotKey : NativeWindow
    {
        public Action Pressed;
        public readonly bool Works;
        public HotKey()
        {
            CreateHandle(new CreateParams());
            Works = RegisterHotKey(Handle, 1, 1 | 2 | 0x4000, (uint)Keys.S);     // Alt, Ctrl, no repeat
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && Pressed != null) Pressed();
            base.WndProc(ref m);
        }
    }

    readonly NotifyIcon icon = new NotifyIcon();
    readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripMenuItem sleep = new ToolStripMenuItem("Sleep now");
    readonly ToolStripMenuItem cancel = new ToolStripMenuItem("Cancel");
    readonly ToolStripMenuItem normal = new ToolStripMenuItem("Also after normal Windows sleep");
    readonly ToolStripMenuItem nano = new ToolStripMenuItem("Nano mode") { ToolTipText = "For controllers Microsoft's driver turns away. Games see an Xbox 360 controller." };
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly Icon ready = Draw(Color.FromArgb(40, 167, 69)), busy = Draw(Color.FromArgb(230, 145, 20)), off = Draw(Color.FromArgb(130, 130, 130));
    // Always the window thread. SynchronizationContext.Current is not that here, and a timer
    // touched from another thread stops without an error, which froze the icon in an early version.
    readonly SynchronizationContext ui = new WindowsFormsSynchronizationContext();
    readonly string pipe;
    readonly HotKey key = new HotKey();
    string last;
    bool asking;
    SettingsWindow window;

    public string Text { get { return icon.Text; } }

    public Tray(string pipe, bool visible)
    {
        this.pipe = pipe;
        if (key.Works) sleep.ShortcutKeyDisplayString = "Ctrl+Alt+S";
        key.Pressed = delegate { Send("sleep"); };
        sleep.Click += delegate { Send("sleep"); };
        cancel.Click += delegate { Send("cancel"); };
        normal.Click += delegate { Pipe.Ask(this.pipe, normal.Checked ? "normal off" : "normal on"); };
        foreach (string[] c in new[] { new[] { "auto", "Automatic: only while a Nano is used" }, new[] { "on", "Always on" }, new[] { "off", "Off" } })
        {
            string want = c[0];
            var item = new ToolStripMenuItem(c[1]) { Tag = want };
            item.Click += delegate
            {
                string a = Pipe.Ask(this.pipe, "nano " + want);
                if (a == VirtualPad.Missing)
                {
                    if (MessageBox.Show(a + ".\n\nIt is a free driver by Nefarius Software Solutions that gives games a virtual controller. Open its download page? Install it, then choose Nano mode again.", "XBwake", MessageBoxButtons.YesNo) == DialogResult.Yes)
                        try { Process.Start(VirtualPad.Page); } catch (Exception ex) { MessageBox.Show("The page could not be opened: " + ex.Message + "\n" + VirtualPad.Page, "XBwake"); }
                }
                else if (a != want) Balloon((a ?? "XBwake's background service isn't running") + ".", ToolTipIcon.Warning);
                Send("status");
            };
            nano.DropDownItems.Add(item);
        }
        var settings = new ToolStripMenuItem("Settings...");
        settings.Click += delegate
        {
            if (window != null) { window.Activate(); return; }
            try
            {
                using (window = new SettingsWindow()) window.ShowDialog();
            }
            catch (Exception ex) { MessageBox.Show("The settings could not be opened: " + ex.Message, "XBwake"); }
            finally { window = null; }
        };
        var update = new ToolStripMenuItem("Check for updates...");
        update.Click += delegate
        {
            update.Enabled = false;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string page, text = Updates.Check(out page);
                ui.Post(delegate { update.Enabled = true; Updates.Show(text, page); }, null);
            });
        };
        var exit = new ToolStripMenuItem("Exit");
        exit.Click += delegate { icon.Visible = false; ExitThread(); };
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] { status, new ToolStripSeparator(), sleep, cancel, normal, nano, settings, new ToolStripSeparator(), new ToolStripMenuItem("XBwake " + XBwakeProgram.VersionText) { Enabled = false }, update, exit });
        menu.Opening += delegate { normal.Checked = Pipe.Ask(this.pipe, "normal") == "on"; string mode = Pipe.Ask(this.pipe, "nano"); foreach (ToolStripMenuItem i in nano.DropDownItems) i.Checked = (string)i.Tag == mode; };
        icon.ContextMenuStrip = menu;
        icon.DoubleClick += delegate { Send("sleep"); };
        Show(null);
        icon.Visible = visible;
        timer.Tick += delegate
        {
            Send("status");
            if (visible) try { XboxButton.Follow(); } catch (Exception) { }      // not in the self-test; tried again soon
        };
        timer.Interval = 1000;
        timer.Start();
    }

    // Off the window thread, so a slow service can't freeze the menu
    public void Send(string command)
    {
        if (asking && command == "status") return;
        asking = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            string a = Pipe.Ask(pipe, command);
            string s = command == "status" ? a : Pipe.Ask(pipe, "status");
            ui.Post(delegate
            {
                asking = false;
                if (command == "sleep" && a == null) Balloon("XBwake's background service isn't running.", ToolTipIcon.Warning);
                Show(s);
            }, null);
        });
    }

    void Show(string s)
    {
        string[] p = s == null ? new[] { "off", "Service not running" } : s.Split(new[] { '\t' }, 2);
        string state = p[0], text = p.Length > 1 ? p[1] : p[0];
        bool working = state == Engine.Busy;
        status.Text = text;
        sleep.Enabled = s != null && !working;
        cancel.Visible = working;
        icon.Icon = working ? busy : s == null ? off : ready;
        string tip = "XBwake: " + text;
        icon.Text = tip.Length > 63 ? tip.Substring(0, 60) + "..." : tip;
        // Only news worth a pop-up: what the user has to do, and what went wrong
        if (s != last && last != null && s != null && (state == Engine.Failed || text.StartsWith("Turn the controller off")))
            Balloon(text + ".", state == Engine.Failed ? ToolTipIcon.Warning : ToolTipIcon.Info);
        last = s;
        timer.Interval = working ? 1000 : 5000;
    }

    void Balloon(string text, ToolTipIcon kind) { icon.ShowBalloonTip(8000, "XBwake", text, kind); }

    protected override void Dispose(bool all)
    {
        if (all) { timer.Dispose(); icon.Dispose(); }
        base.Dispose(all);
    }

    static Icon Draw(Color c)
    {
        using (Bitmap b = Picture(c, 32))
        {
            IntPtr h = b.GetHicon();
            try { using (Icon i = Icon.FromHandle(h)) return (Icon)i.Clone(); }
            finally { DestroyIcon(h); }
        }
    }

    // Used by build.ps1 to give the program its icon
    public static void SaveIcon(string path)
    {
        int[] sizes = { 16, 32, 48, 256 };
        var pictures = new List<byte[]>();
        foreach (int s in sizes)
            using (Bitmap b = Picture(Color.FromArgb(40, 167, 69), s))
            using (var m = new MemoryStream()) { b.Save(m, System.Drawing.Imaging.ImageFormat.Png); pictures.Add(m.ToArray()); }
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
            int at = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)sizes[i]); w.Write((byte)sizes[i]); w.Write((ushort)0);    // 256 is stored as 0
                w.Write((ushort)1); w.Write((ushort)32); w.Write(pictures[i].Length); w.Write(at);
                at += pictures[i].Length;
            }
            foreach (byte[] p in pictures) w.Write(p);
        }
    }

    public static Bitmap Picture(Color c, int size)
    {
        var b = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(b))
        using (var body = new SolidBrush(c))
        using (var pen = new Pen(Color.White, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 32f, size / 32f);
            g.FillEllipse(body, 1, 1, 30, 30);
            g.DrawArc(pen, 9, 10, 14, 14, -60, 300);
            g.DrawLine(pen, 16, 7, 16, 15);
        }
        return b;
    }
}

// ---------------------------------------------------------------------- updates
// Only when someone asks for it. Reads the public list of releases on GitHub, sends nothing about this
// PC and downloads nothing: whoever wants the new version gets the page it is on.
static class Updates
{
    // Tags look like v0.9.0-build100. The build number alone decides what is newer.
    static Match Newest(string releases)
    {
        Match best = null;
        foreach (Match m in Regex.Matches(releases, "\"tag_name\"\\s*:\\s*\"(v(\\d{1,4}\\.\\d{1,4}\\.\\d{1,4})-build(\\d{1,6}))\""))
            if (best == null || int.Parse(m.Groups[3].Value) > int.Parse(best.Groups[3].Value)) best = m;
        return best;
    }

    // What to tell the user, and the page of a newer version or null
    public static string Check(out string page)
    {
        page = null;
        if (BuildInfo.Repository.Length == 0) return "This copy of XBwake doesn't know where to look for updates.";
        string list;
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + BuildInfo.Repository + "/releases?per_page=20");
            q.UserAgent = "XBwake";                 // GitHub refuses requests without a name
            q.Accept = "application/vnd.github+json";
            q.Timeout = q.ReadWriteTimeout = 15000;
            using (WebResponse a = q.GetResponse())
            using (var r = new StreamReader(a.GetResponseStream(), Encoding.UTF8)) list = r.ReadToEnd();
        }
        catch (Exception ex) { return "XBwake could not check for updates: " + ex.Message; }
        return Compare(list, Assembly.GetExecutingAssembly().GetName().Version.Revision, out page);
    }

    public static string Compare(string list, int build, out string page)
    {
        page = null;
        Match m = Newest(list);
        if (m == null) return "No release of XBwake was found on GitHub.";
        if (int.Parse(m.Groups[3].Value) <= build) return "XBwake is up to date. You have " + XBwakeProgram.VersionText + ".";
        page = "https://github.com/" + BuildInfo.Repository + "/releases/tag/" + m.Groups[1].Value;
        return "XBwake " + m.Groups[2].Value + " (build " + m.Groups[3].Value + ") is available. You have " + XBwakeProgram.VersionText + ".";
    }

    public static void Show(string text, string page)
    {
        if (page == null) { MessageBox.Show(text, "XBwake"); return; }
        if (MessageBox.Show(text + "\n\nOpen the download page? To update, unpack the new ZIP and run Install.cmd. Your settings are kept.", "XBwake", MessageBoxButtons.YesNo) == DialogResult.Yes)
            try { Process.Start(page); } catch (Exception ex) { MessageBox.Show("The page could not be opened: " + ex.Message + "\n" + page, "XBwake"); }
    }
}

// ---------------------------------------------------------------------- start
static class XBwakeProgram
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    // "0.9.0 (build 100)"
    public static string VersionText
    {
        get { Version v = Assembly.GetExecutingAssembly().GetName().Version; return v.ToString(3) + " (build " + v.Revision + ")"; }
    }

    // Keeps the newest 20 logs of each kind
    public static void OpenLog(string kind)
    {
        try
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
            if (Directory.Exists(dir))
            {
                string[] f = Directory.GetFiles(dir, "*-" + kind + ".log");
                Array.Sort(f, StringComparer.Ordinal);
                for (int i = 0; i < f.Length - 19; i++) File.Delete(f[i]);
            }
            Log.Open(kind);
            Log.Write("XBwake " + VersionText);
        }
        catch (Exception ex) { Console.WriteLine("no log: " + ex.Message); }
    }

    [STAThread]
    static int Main(string[] a)
    {
        string mode = a.Length > 0 ? a[0].ToLowerInvariant() : "";
        switch (mode)
        {
            case "service": ServiceBase.Run(new WakeService()); return 0;
            case "cycle": return Cycle(string.Join(" ", a, 1, a.Length - 1));
            case "play": return Play(a.Length > 1 && a[1] == "ask");
            case "status": string s = Pipe.Ask(Pipe.Name, "status"); Console.WriteLine(s ?? "not running"); return s == null ? 1 : 0;
            case "rehearse":
                string b = Pipe.Ask(Pipe.Name, "rehearse");
                Console.WriteLine(b ?? "not running");
                return b == "ok" ? 0 : 1;
            case "curtain": return Curtain.Run();
            case "nudge": uint n = Power.Nudge(); Thread.Sleep(5000); return (int)n;
            case "screen": string sc = Pipe.Ask(Pipe.Name, "screen"); Console.WriteLine(sc ?? "not running"); return sc == "ok" ? 0 : 1;
            case "signin":
                var rest = new string[a.Length - 1];
                Array.Copy(a, 1, rest, 0, rest.Length);
                return SignIn.Run(rest);
            case "steam-restore": return SteamGuide.Restore();     // for the uninstaller, as the user
            case "settings":
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.Run(new SettingsWindow());
                return 0;
            case "version": Console.WriteLine(VersionText); return 0;
            case "update": string page; Console.WriteLine(Updates.Check(out page) + (page == null ? "" : " " + page)); return 0;
            case "icon": Tray.SaveIcon(a[1]); return 0;
            case "logo": using (Bitmap l = Tray.Picture(Color.FromArgb(40, 167, 69), int.Parse(a[2]))) l.Save(a[1]); return 0;
            case "check": return Checks.Run(a.Length > 1 ? a[1] : null);
            case "sleep":
                string r = Pipe.Ask(Pipe.Name, "sleep");
                if (r == null) MessageBox.Show("XBwake's background service isn't running.", "XBwake");
                return r == "ok" ? 0 : 1;
            case "":
                bool created;
                using (new Mutex(true, @"Local\XBwakeTray", out created))
                {
                    if (!created) return 3;
                    SetProcessDPIAware();
                    Application.EnableVisualStyles();
                    SteamHome.Refresh();
                    Application.Run(new Tray(Pipe.Name, true));
                }
                return 0;
        }
        Console.WriteLine("usage: XBwake [sleep | status | rehearse | check | version]");
        return 2;
    }

    // Runs in its own process, so that every cycle starts clean
    static int Cycle(string mode)
    {
        OpenLog("cycle");
        // The service says "stop" to cancel. If the service is gone, stop too.
        var t = new Thread(delegate() { Console.In.ReadLine(); Listener.RequestStop(); });
        t.IsBackground = true;
        t.Start();
        try
        {
            Radio.AllowRestart = true;
            Radio.Recall = RealSystem.Recall;
            Radio.Remember = RealSystem.Remember;
            Listener.SleepNow(new Firmware(RealSystem.FirmwarePath()), mode.Contains("dry"), mode.Contains("quiet"), mode.Contains("who"));
            return 0;
        }
        catch (Exception ex) { Log.Write("ERROR: " + ex.Message); return 1; }
    }

    // Nano mode: the adapter is ready anyway, so it can listen for the button from the start of a normal sleep.
    // It has to stay open until the PC is awake. The service's timer is still set, in case there is too little time.
    static void ListenAsleep(UsbDevice usb, Radio radio, Stopwatch since, int resumes, ManualResetEvent told, ManualResetEvent closed)
    {
        string id = null;
        try
        {
            id = Pnp.AdapterId();
            radio.ArmCustom(false, true, true, false);
            usb.AutoSuspend(true, 100);
            string power = "";
            while (since.ElapsedMilliseconds < 1600 && (power = Pnp.PowerState(id)) != "D2") Thread.Sleep(20);
            Log.Write("LISTENING while the PC goes to sleep, adapter " + power + ", after " + since.ElapsedMilliseconds + " ms");
            Thread.Sleep(150);      // time for the service to read that and cancel its timer
        }
        catch (Exception ex) { Log.Write("not listening: " + ex.Message); }
        closed.Set();
        while (Thread.VolatileRead(ref Power.Resumes) == resumes && !told.WaitOne(50)) { }
        try
        {
            Log.Write("the sleep is over, adapter " + (id == null ? "unknown" : Pnp.PowerState(id)));
            usb.AutoSuspend(false, 0);
            radio.DisarmWake();
        }
        catch (Exception ex) { Log.Write("letting go: " + ex.Message); }
    }

    // Runs the controller until the service says stop or the PC goes to sleep
    static int Play(bool ask)
    {
        OpenLog("play");
        var stop = new ManualResetEvent(false);
        var told = new ManualResetEvent(false);
        var suspend = new ManualResetEvent(false);
        var closed = new ManualResetEvent(false);
        Stopwatch since = Stopwatch.StartNew();
        int resumes = 0;
        new Thread(delegate() { Console.In.ReadLine(); told.Set(); stop.Set(); }) { IsBackground = true }.Start();
        // Windows waits a moment for this, enough to switch the controller off and start listening
        Power.Changed = delegate(uint type)
        {
            if (type != 4) return;
            resumes = Thread.VolatileRead(ref Power.Resumes);
            since = Stopwatch.StartNew();
            suspend.Set(); stop.Set();
            closed.WaitOne(1800);
        };
        Power.Start(false);
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal;
            Radio.AllowRestart = true;
            Radio.Recall = RealSystem.Recall;
            Radio.Remember = RealSystem.Remember;
            using (UsbDevice usb = Listener.Open())
            {
                var radio = new Radio(usb);
                radio.LoadFirmware(new Firmware(RealSystem.FirmwarePath()));
                var link = new ControllerLink(usb, radio);
                if (ask) link.OnlyThese = NanoList.Load();
                usb.StartReading();
                radio.Init();
                radio.Led(2);
                Log.Write("adapter ready, address " + Frames.Tail(radio.Address) + ", channel " + radio.ChannelIndex);
                Log.Write("PLAYING");
                using (var player = new Player(link) { Learn = NanoList.Learn, Known = NanoList.Load() })
                {
                    Stopwatch waiting = Stopwatch.StartNew();
                    long toldAt = -1;
                    while (!stop.WaitOne(0) && !usb.Gone)
                    {
                        player.Work(10);
                        if (link.Stuck >= 2) throw new LabException(ControllerLink.Unreached);
                        if (!ask) continue;
                        long now = waiting.ElapsedMilliseconds;
                        if (toldAt < 0 && (link.Caller != 0 || now > 4000))
                        {
                            toldAt = now;
                            Log.Write("CALLER: " + (link.Caller == 1 ? "nano" : link.Caller == 2 ? "other" : "none") + ", after " + now + " ms");
                        }
                        // For anyone else the service ends this now. If it doesn't, everyone is welcome.
                        if (toldAt >= 0 && (link.Caller == 1 || now > toldAt + 3000)) { ask = false; link.OnlyThese = null; }
                    }
                    Log.Write("ended: connections " + link.Connections + ", lost " + link.Losses + ", sent to games " + player.Sent + ", overflow " + link.Overflow);
                    if (usb.Gone) throw new LabException("the adapter was unplugged or restarted");
                    bool sleeping = suspend.WaitOne(0);
                    try { link.Close(sleeping ? 8 : 15); radio.Led(2); } catch (Exception ex) { Log.Write("closing: " + ex.Message); }
                    if (sleeping && !told.WaitOne(0) && !WakeService.NormalSleepOff) ListenAsleep(usb, radio, since, resumes, told, closed);
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (stop.WaitOne(0)) { Log.Write("while stopping: " + ex.Message); return 0; }
            Log.Write("ERROR: " + ex.Message);
            return 1;
        }
        finally { closed.Set(); }
    }
}

// ---------------------------------------------------------------------- self-test
class FakeSystem : ISystem
{
    public string Trouble, ListenError;
    public int ListenMs;
    public int ControllerPolls, FailWake, FailOfficial;     // how often each goes wrong before it works
    public bool Wake, WaitForCancel;
    public readonly List<string> Did = new List<string>();
    public string Problem() { return Trouble; }
    public bool ControllerOn() { return ControllerPolls-- > 0; }
    public bool OnWakeDriver() { return Wake; }
    public bool OnOfficialDriver() { return !Wake && !Stuck; }
    public bool Stuck, Unplugged;
    public bool Plugged() { return !Unplugged; }
    public void SwitchToWake() { Did.Add("wake"); Wake = true; if (FailWake-- > 0) throw new LabException("switch failed"); }
    public void SwitchToOfficial() { Did.Add("official"); if (FailOfficial-- > 0) throw new LabException("busy"); Wake = Stuck = false; }
    public void WakeIn(int s) { Did.Add("alarm" + s); }
    public void PlainSleep() { Did.Add("sleep"); }
    public void ScreenOn() { Did.Add("screen"); }
    public bool Person;
    public bool TimerWoke(DateTime since) { return !Person; }
    public string Listen(string mode, WaitHandle cancel, Action<string> line)
    {
        Did.Add(mode.Contains("dry") ? "rehearse" : mode.Contains("quiet") ? "quiet" : "listen");
        if (Caller != null && ListenError != null) line("CALLER: " + Caller);
        if (WaitForCancel) { cancel.WaitOne(5000); return "stopped"; }
        if (ListenError == null && mode != "dry") { line("GOING TO SLEEP"); Thread.Sleep(ListenMs); line("AWAKE"); }
        return ListenError;
    }
    public string Missing, Caller;
    public int FailPlay, PauseMs = 1;
    public string FailWith = "no radio";
    public void ResetAdapter() { Did.Add("reset"); }
    public Action<string> Ended, Line;
    public string CanPlay() { return Missing; }
    public bool NoNanoYet;
    public bool KnowsNano() { return !NoNanoYet; }
    public string Play(bool ask, Action<string> line, Action<string> ended)
    {
        Did.Add(ask ? "ask" : "play"); Line = line; Ended = ended;
        if (FailPlay-- > 0) return FailWith;
        if (ask) new Thread(delegate() { Thread.Sleep(CallerMs); line("CALLER: " + (Caller ?? "none")); }) { IsBackground = true }.Start();
        return null;
    }
    public int CallerMs = 30;
    public void StopPlay() { Did.Add("stop"); }
    public void Pause(int ms) { Thread.Sleep(PauseMs); }
}

static class Checks
{
    static int bad;
    static void Is(string name, bool good) { Log.Write((good ? "ok    " : "FAIL  ") + name); if (!good) bad++; }

    static string RunCycle(FakeSystem f, out Engine e)
    {
        e = new Engine(f);
        e.Command("sleep");
        for (int i = 0; i < 500 && e.Status.StartsWith(Engine.Busy); i++) Thread.Sleep(10);
        return e.Status;
    }

    static void Case(string name, FakeSystem f, string state, string did)
    {
        Engine e;
        string s = RunCycle(f, out e);
        string d = string.Join(" ", f.Did.ToArray());
        Is(name + " -> " + s.Replace("\t", ": ") + " [" + d + "]", s.StartsWith(state) && d == did);
    }

    static void Normal(string name, FakeSystem f, uint[] events, string did)
    {
        var e = new Engine(f);
        foreach (uint x in events)
        {
            if (x == 0) { Thread.Sleep(300); continue; }
            e.PowerEvent(x);
        }
        string d = "";
        for (int i = 0; i < 100; i++) { Thread.Sleep(20); d = string.Join(" ", f.Did.ToArray()); if (d == did && !e.Status.StartsWith(Engine.Busy)) break; }
        Thread.Sleep(100);
        d = string.Join(" ", f.Did.ToArray());
        Is(name + " [" + d + "]", d == did && !f.Wake);
    }

    static bool Settle(Engine e, FakeSystem f, string did)
    {
        for (int i = 0; i < 150; i++) { Thread.Sleep(20); if (string.Join(" ", f.Did.ToArray()) == did && !e.Status.StartsWith(Engine.Busy)) break; }
        Thread.Sleep(60);
        return string.Join(" ", f.Did.ToArray()) == did;
    }

    // Nano mode is on and running, then something happens
    static Engine Nano(string name, FakeSystem f, Action<Engine> then, string did, string status)
    {
        var e = new Engine(f);
        e.Command("nano on");
        bool started = Settle(e, f, "wake play") && e.Status == "idle\tNano mode: ready for the controller";
        f.Did.Clear();
        then(e);
        bool good = Settle(e, f, did);
        Is("Nano mode, " + name + " -> " + e.Status.Replace("\t", ": ") + " [" + string.Join(" ", f.Did.ToArray()) + "]", started && good && e.Status.StartsWith(status));
        return e;
    }

    // Automatic mode with Microsoft's driver running, then something happens
    static void Auto(string name, FakeSystem f, Action<Engine> then, string did, string status, string mode)
    {
        var e = new Engine(f) { EmptySeconds = 0.2, FirstSeconds = 0.6 };
        bool idle = e.Command("nano auto") == "auto" && Settle(e, f, "") && e.Status == "idle\tReady";
        then(e);
        for (int i = 0; i < 10; i++) { Thread.Sleep(20); e.PlayTick(); e.Tick(); }
        bool good = Settle(e, f, did);
        Is("Automatic, " + name + " -> " + e.Status.Replace("\t", ": ") + " [" + string.Join(" ", f.Did.ToArray()) + "]", idle && good && e.Status.StartsWith(status) && f.Wake == (mode == "nano") && e.NanoMode == "auto");
    }

    static void Wait(Engine e, FakeSystem f, string did) { Settle(e, f, did); }

    static void AutoChecks()
    {
        const string here = "idle\tNano mode: controller connected", ready = "idle\tNano mode: ready";
        var f = new FakeSystem();
        Auto("only the Elite", f, delegate { }, "", "idle\tReady", "official");
        f = new FakeSystem { ControllerPolls = 99999 };
        Auto("a Nano arrives while the Elite plays", f, delegate(Engine e) { e.NanoSeen(); e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 1 0"); f.Line("IN GAMES: 1"); }, "wake play", here, "nano");
        f = new FakeSystem();
        Auto("the Elite is back before the Nano", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 0 1"); f.Line("ON AIR: 1 0 0"); f.Line("IN GAMES: 1"); }, "wake play", here, "nano");
        f = new FakeSystem();
        Auto("the Nano goes off, the Elite plays on", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 2 1 0"); f.Line("ON AIR: 1 0 0"); f.Line("IN GAMES: 1"); Thread.Sleep(300); }, "wake play", here, "nano");
        f = new FakeSystem();
        Auto("a controller that doesn't say what it is plays on", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 0 1"); f.Line("IN GAMES: 1"); Thread.Sleep(700); }, "wake play", here, "nano");
        f = new FakeSystem();
        Auto("all go off", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 1 0"); f.Line("ON AIR: 0 0 0"); Thread.Sleep(300); }, "wake play stop official", "idle\tReady", "official");
        f = new FakeSystem();
        Auto("only the Elite comes back", f, delegate(Engine e) { e.EmptySeconds = 99; e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 1 0"); f.Line("ON AIR: 0 0 0"); f.Line("ON AIR: 1 0 1"); e.PlayTick(); f.Line("ON AIR: 1 0 0"); }, "wake play stop official", "idle\tReady", "official");
        f = new FakeSystem();
        Auto("the Nano comes back in time", f, delegate(Engine e) { e.EmptySeconds = 99; e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 1 0"); f.Line("ON AIR: 0 0 0"); f.Line("ON AIR: 1 0 1"); f.Line("ON AIR: 1 1 0"); f.Line("IN GAMES: 1"); }, "wake play", here, "nano");
        f = new FakeSystem();
        Auto("the Nano never comes", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); Thread.Sleep(700); }, "wake play stop official", "idle\tReady", "official");
        f = new FakeSystem();
        Auto("the Nano never comes, but the Elite does", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); f.Line("ON AIR: 1 0 0"); Thread.Sleep(700); }, "wake play stop official", "idle\tReady", "official");
        foreach (string on in new[] { "ON AIR: 0 0 0", "ON AIR: 1 0 0" })
        {
            f = new FakeSystem();
            var c = new Engine(f);
            c.Command("nano on"); Settle(c, f, "wake play"); f.Line(on); c.Command("nano auto");
            Is("changing to automatic without a Nano goes back at once, " + on, Settle(c, f, "wake play stop official") && c.Status == "idle\tReady" && c.NanoMode == "auto");
        }
        f = new FakeSystem();
        Auto("Nano mode keeps failing", f, delegate(Engine e) { f.FailPlay = 9; e.NanoSeen(); for (int i = 0; i < 30; i++) { Thread.Sleep(20); e.Tick(); } e.NanoSeen(); }, "wake play play play official", "failed\tNano mode stopped", "official");

        f = new FakeSystem { Caller = "nano" };
        Auto("Sleep now, the Nano wakes it", f, delegate(Engine e) { e.Command("sleep"); }, "wake listen screen ask", ready, "nano");
        f = new FakeSystem { Caller = "nano", CallerMs = 0 };
        Auto("Sleep now, the Nano answers at once", f, delegate(Engine e) { e.Command("sleep"); }, "wake listen screen ask", ready, "nano");
        f = new FakeSystem { Caller = "nano" };
        Auto("the radio fails once after the wake-up", f, delegate(Engine e) { f.FailPlay = 1; e.Command("sleep"); Wait(e, f, "wake listen screen ask"); }, "wake listen screen ask ask", ready, "nano");
        f = new FakeSystem { Caller = "other", CallerMs = 300 };
        Auto("changed to always on while asking", f, delegate(Engine e) { e.Command("sleep"); Wait(e, f, "wake listen screen ask"); e.Command("nano on"); Thread.Sleep(400); e.PlayTick(); Is("always on stays on", f.Wake && e.NanoMode == "on"); e.Command("nano auto"); }, "wake listen screen ask stop official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "other" };
        Auto("Sleep now, the Elite wakes it", f, delegate(Engine e) { e.Command("sleep"); }, "wake listen screen ask stop official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "other", NoNanoYet = true };
        Auto("Sleep now, no Nano was ever used", f, delegate(Engine e) { e.Command("sleep"); }, "wake listen screen official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "other", NoNanoYet = true };
        Auto("normal sleep, no Nano was ever used", f, delegate(Engine e) { e.PowerEvent(4); e.PowerEvent(18); }, "alarm20 alarm0 wake quiet screen official", "idle\tReady", "official");
        f = new FakeSystem { NoNanoYet = true };
        Auto("the first Nano ever wakes it", f, delegate(Engine e) { e.Command("sleep"); Wait(e, f, "wake listen screen official"); e.NanoSeen(); }, "wake listen screen official wake play", ready, "nano");
        f = new FakeSystem { Caller = "other" };
        Auto("Nano in use, then the Elite wakes it", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.Command("sleep"); }, "wake play stop listen screen ask stop official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "none" };
        Auto("Nano in use, then the keyboard wakes it", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.Command("sleep"); }, "wake play stop listen screen ask stop official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "nano" };
        Auto("normal sleep, the Nano wakes it", f, delegate(Engine e) { e.PowerEvent(4); e.PowerEvent(18); }, "alarm20 alarm0 wake quiet screen ask", ready, "nano");
        f = new FakeSystem { Caller = "nano", ListenError = Listener.ButtonPressed };
        Auto("the Nano is pressed while preparing", f, delegate(Engine e) { e.PowerEvent(4); e.PowerEvent(18); }, "alarm20 alarm0 wake quiet screen play", ready, "nano");
        f = new FakeSystem { Caller = "other" };
        Auto("Nano in use, normal sleep, the Elite wakes it", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); f.Ended(null); e.PowerEvent(18); }, "wake play alarm20 alarm0 quiet screen ask stop official", "idle\tReady", "official");

        // The adapter reports that it listens, so there is no timer
        const string hears = "LISTENING while the PC goes to sleep, adapter ";
        f = new FakeSystem { Caller = "nano" };
        Auto("listening from the start, the Nano wakes it", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); f.Line(hears + "D2, after 170 ms"); e.PlayTick(); e.PowerEvent(18); e.PowerEvent(7); }, "wake play alarm20 alarm0 stop ask", ready, "nano");
        f = new FakeSystem { Caller = "other" };
        Auto("listening from the start, the Elite wakes it", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); f.Line(hears + "D2, after 170 ms"); e.PowerEvent(18); }, "wake play alarm20 alarm0 stop ask stop official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "nano" };
        Auto("not really listening, so the timer stays", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); f.Line(hears + "D0, after 1600 ms"); e.PowerEvent(18); }, "wake play alarm20 alarm0 stop quiet screen ask", ready, "nano");
        f = new FakeSystem { Caller = "nano" };
        Auto("two sleeps, the second without listening", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); f.Line(hears + "D2, after 170 ms"); e.PowerEvent(18); Wait(e, f, "wake play alarm20 alarm0 stop ask"); e.PowerEvent(4); e.PowerEvent(18); }, "wake play alarm20 alarm0 stop ask alarm20 alarm0 stop quiet screen ask", ready, "nano");

        // The controller program listens during the sleep, so it is still there afterwards
        f = new FakeSystem { Caller = "nano", Person = true };
        Auto("Nano in use, it wakes the PC before the timer", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); e.PlayTick(); e.PowerEvent(18); e.PowerEvent(7); }, "wake play alarm20 alarm0 stop ask", ready, "nano");
        f = new FakeSystem { Caller = "other", Person = true };
        Auto("Nano in use, the Elite wakes the PC before the timer", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); e.PowerEvent(18); }, "wake play alarm20 alarm0 stop ask stop official", "idle\tReady", "official");
        f = new FakeSystem { Caller = "nano" };
        Auto("Nano in use, nobody presses before the timer", f, delegate(Engine e) { e.NanoSeen(); Wait(e, f, "wake play"); e.PowerEvent(4); e.PowerEvent(18); }, "wake play alarm20 alarm0 stop quiet screen ask", ready, "nano");

        f = new FakeSystem { Wake = true };
        var x = new Engine(f) { NanoMode = "auto" };
        x.Tick();
        Is("Automatic starts with Microsoft's driver", Settle(x, f, "official") && !f.Wake);
        f = new FakeSystem();
        x = new Engine(f);
        x.Command("nano on"); Settle(x, f, "wake play"); f.Line("ON AIR: 1 1 0"); x.Command("nano auto"); x.PlayTick();
        Is("changing to automatic doesn't interrupt a Nano", Settle(x, f, "wake play"));
        x.Command("nano off");
        Is("changing to off does", Settle(x, f, "wake play stop official"));
    }

    static void NanoChecks()
    {
        const string ready = "idle\tNano mode: ready";
        FakeSystem f = new FakeSystem();
        Nano("controller connects", f, delegate { f.Line("IN GAMES: 1"); }, "", "idle\tNano mode: controller connected");
        f = new FakeSystem();
        Nano("two controllers", f, delegate { f.Line("IN GAMES: 1"); f.Line("IN GAMES: 2"); }, "", "idle\tNano mode: 2 controllers connected");
        f = new FakeSystem();
        Nano("one of two goes off", f, delegate { f.Line("IN GAMES: 2"); f.Line("IN GAMES: 1"); }, "", "idle\tNano mode: controller connected");
        f = new FakeSystem();
        Nano("controller goes off", f, delegate { f.Line("IN GAMES: 1"); f.Line("IN GAMES: 0"); }, "", ready);
        Nano("nothing to repair", new FakeSystem(), delegate(Engine e) { e.Tick(); e.PlayTick(); }, "", ready);
        Nano("sleep now", new FakeSystem(), delegate(Engine e) { e.Command("sleep"); }, "stop listen screen play", ready);
        Nano("switched off", new FakeSystem(), delegate(Engine e) { e.Command("nano off"); }, "stop official", "idle\tReady");
        f = new FakeSystem { WaitForCancel = true };
        Nano("switched off while going to sleep", f, delegate(Engine e) { e.Command("sleep"); while (!f.Did.Contains("listen")) Thread.Sleep(5); e.Command("nano off"); e.Command("cancel"); }, "stop listen official", "idle\tCancelled");
        Nano("the service stops", new FakeSystem(), delegate(Engine e) { e.Stop(5000, true); e.Tick(); }, "stop official", "idle");
        Nano("Windows shuts down", new FakeSystem(), delegate(Engine e) { e.Stop(5000, false); }, "stop", "idle");

        f = new FakeSystem { Person = true };
        Nano("the button wakes the PC before the timer", f, delegate(Engine e) { e.PowerEvent(4); e.PlayTick(); e.PowerEvent(18); e.PowerEvent(7); }, "alarm20 alarm0 stop play", ready);
        f = new FakeSystem();
        Nano("nobody presses before the timer", f, delegate(Engine e) { e.PowerEvent(4); e.PowerEvent(18); }, "alarm20 alarm0 stop quiet screen play", ready);
        f = new FakeSystem();
        Nano("normal sleep not wanted, the program ends after it", f, delegate(Engine e) { e.AfterNormalSleep = false; e.PowerEvent(4); e.PowerEvent(18); f.Ended(null); }, "play", ready);

        f = new FakeSystem();
        Nano("listening from the start, no timer", f, delegate(Engine e) { e.PowerEvent(4); f.Line("LISTENING while the PC goes to sleep, adapter D2, after 170 ms"); e.PowerEvent(18); e.PowerEvent(7); }, "alarm20 alarm0 stop play", ready);

        // Or the controller program has ended by itself
        f = new FakeSystem();
        Nano("normal sleep, then the timer", f, delegate(Engine e) { e.PowerEvent(4); f.Ended(null); e.PlayTick(); e.PowerEvent(18); e.PowerEvent(7); }, "alarm20 alarm0 quiet screen play", ready);
        f = new FakeSystem { Person = true };
        Nano("normal sleep, woken by a person", f, delegate(Engine e) { e.PowerEvent(4); f.Ended(null); e.PowerEvent(18); }, "alarm20 alarm0 play", ready);
        f = new FakeSystem { ListenError = Listener.ButtonPressed };
        Nano("button pressed while preparing", f, delegate(Engine e) { e.PowerEvent(4); f.Ended(null); e.PowerEvent(18); }, "alarm20 alarm0 quiet screen play", ready);
        f = new FakeSystem { ListenError = "x" };
        Nano("listening fails, then a person", f, delegate(Engine e) { e.PowerEvent(4); f.Ended(null); e.PowerEvent(18); Thread.Sleep(300); f.Person = true; e.PlayTick(); e.PowerEvent(4); e.PowerEvent(18); },
            "alarm20 alarm0 quiet alarm120 sleep alarm20 alarm0 play", ready);
        f = new FakeSystem();
        Nano("only Sleep now is used", f, delegate(Engine e) { e.AfterNormalSleep = false; e.PowerEvent(4); f.Ended(null); e.PowerEvent(18); }, "play", ready);

        f = new FakeSystem();
        Nano("one crash", f, delegate(Engine e) { f.Ended("crash"); }, "play", ready);
        f = new FakeSystem();
        Nano("keeps failing", f, delegate(Engine e) { f.FailPlay = 9; f.Ended("crash"); for (int i = 0; i < 30; i++) { Thread.Sleep(20); e.Tick(); } }, "play play official", "failed\tNano mode stopped");
        f = new FakeSystem();
        Nano("keeps failing while the service looks in", f, delegate(Engine e) { f.FailPlay = 9; f.PauseMs = 100; new Thread(delegate() { f.Ended("crash"); }) { IsBackground = true }.Start(); for (int i = 0; i < 30; i++) { Thread.Sleep(20); e.Tick(); } }, "play play official", "failed\tNano mode stopped");
        f = new FakeSystem();
        Nano("the controller isn't reached once", f, delegate(Engine e) { f.Ended(ControllerLink.Unreached); }, "reset play", ready);
        f = new FakeSystem();
        Nano("writing to the adapter fails once", f, delegate(Engine e) { f.Ended("bulk write failed, error 121"); }, "reset play", ready);
        f = new FakeSystem { FailWith = ControllerLink.Unreached };
        Nano("the controller is reached on the fifth try", f, delegate(Engine e) { f.FailPlay = 3; f.Ended(ControllerLink.Unreached); for (int i = 0; i < 30; i++) { Thread.Sleep(20); e.Tick(); } }, "reset play reset play reset play reset play", ready);
        f = new FakeSystem { FailWith = ControllerLink.Unreached };
        Nano("the controller is never reached", f, delegate(Engine e) { f.FailPlay = 99; f.Ended(ControllerLink.Unreached); for (int i = 0; i < 40; i++) { Thread.Sleep(20); e.Tick(); } }, "reset play reset play reset play reset play reset play official", "failed\tNano mode stopped");
        f = new FakeSystem();
        Nano("adapter unplugged", f, delegate(Engine e) { f.Unplugged = true; f.Ended("gone"); Thread.Sleep(200); }, "", "idle\tNano mode: the Xbox adapter is not");
        f = new FakeSystem();
        Nano("adapter back on Microsoft's driver", f, delegate(Engine e) { f.Unplugged = true; f.Ended("gone"); Thread.Sleep(200); f.Unplugged = false; f.Wake = false; e.PlayTick(); }, "wake play", ready);

        f = new FakeSystem { Missing = "no ViGEmBus" };
        var x = new Engine(f);
        Is("Nano mode is refused without ViGEmBus", x.Command("nano on") == "no ViGEmBus" && x.Command("nano") == "off" && f.Did.Count == 0);
        // A new installation starts in Automatic, with or without that driver
        f = new FakeSystem { Missing = "no ViGEmBus" };
        x = new Engine(f) { NanoMode = "auto" };
        x.NanoSeen(); x.PlayTick(); x.Tick();
        Is("Automatic without ViGEmBus leaves a Nano alone", Settle(x, f, "") && x.Status == "idle\tReady" && x.NanoMode == "auto");
        x.Command("sleep");
        Is("Automatic without ViGEmBus, Sleep now", Settle(x, f, "wake listen screen official") && x.Status == "idle\tReady");
        f.Did.Clear(); x.PowerEvent(4); x.PowerEvent(18);
        bool asleep = Settle(x, f, "alarm20 alarm0 wake quiet screen official");
        for (int i = 0; i < 5; i++) { Thread.Sleep(20); x.PlayTick(); x.Tick(); }
        Is("Automatic without ViGEmBus, normal sleep", asleep && Settle(x, f, "alarm20 alarm0 wake quiet screen official") && x.Status == "idle\tReady" && !f.Wake);
        f.Missing = null; f.Did.Clear(); x.NanoSeen();
        Is("Automatic starts to work once ViGEmBus is there", Settle(x, f, "wake play") && x.NanoMode == "auto");
        f = new FakeSystem { Wake = true };
        x = new Engine(f) { NanoMode = "on" };
        x.Tick();
        Is("Nano mode starts with Windows", Settle(x, f, "play"));
        f = new FakeSystem { ControllerPolls = 99999 };
        string saved = null;
        x = new Engine(f) { SaveNano = delegate(string m) { saved = m; } };
        x.Command("nano on"); Thread.Sleep(20); x.Command("cancel");
        Is("Cancel while starting switches it off", Settle(x, f, "") && saved == "off" && x.Status == "idle\tReady");
    }

    public static int Run(string picture)
    {
        XBwakeProgram.OpenLog("check");
        string at;
        const string found = "[{\"tag_name\": \"v0.9.0-build100\"},{\"tag_name\":\"v0.10.0-build112\"},{\"tag_name\":\"v0.9.1-build104\"},{\"tag_name\":\"nightly\"}]";
        Is("a newer build is found", Updates.Compare(found, 104, out at).StartsWith("XBwake 0.10.0 (build 112) is available") && at.EndsWith("/releases/tag/v0.10.0-build112"));
        Is("the newest build is up to date", Updates.Compare(found, 112, out at).StartsWith("XBwake is up to date") && at == null);
        Is("no releases yet", Updates.Compare("[]", 100, out at).StartsWith("No release") && at == null);
        Is("a strange tag is not used", Updates.Compare("[{\"tag_name\":\"v1.0.0-build999-other\"}]", 100, out at).StartsWith("No release") && at == null);

        Case("normal cycle", new FakeSystem(), "idle\tReady", "wake listen screen official");
        Case("controller turned off in time", new FakeSystem { ControllerPolls = 5 }, "idle\tReady", "wake listen screen official");
        Case("controller stays on", new FakeSystem { ControllerPolls = 9999 }, "failed\tThe controller", "");
        Case("adapter missing", new FakeSystem { Trouble = "not plugged in" }, "failed\tnot plugged in", "");
        Case("switch to wake fails", new FakeSystem { FailWake = 1 }, "failed\tswitch failed", "wake official");
        Case("listening fails", new FakeSystem { ListenError = "no answer" }, "failed\tno answer", "wake listen official");
        Case("switch back needs three tries", new FakeSystem { FailOfficial = 2 }, "idle\tReady", "wake listen screen official official official");
        Case("switch back never works", new FakeSystem { FailOfficial = 99 }, "failed\tMicrosoft's driver", "wake listen screen official official official official official");

        var f = new FakeSystem { WaitForCancel = true };
        var e = new Engine(f);
        e.Command("sleep");
        while (!f.Did.Contains("listen")) Thread.Sleep(5);
        Is("second request is refused while busy", e.Command("sleep") == "already busy");
        e.Command("cancel");
        for (int i = 0; i < 300 && e.Status.StartsWith(Engine.Busy); i++) Thread.Sleep(10);
        Is("cancel restores the driver -> " + e.Status.Replace("\t", ": "), e.Status == "idle\tCancelled" && !f.Wake);

        f = new FakeSystem { Wake = true };
        e = new Engine(f);
        e.Tick();
        for (int i = 0; i < 300 && e.Status.StartsWith(Engine.Busy); i++) Thread.Sleep(10);
        Is("an interrupted cycle is repaired at start", !f.Wake && e.Status == "idle\tReady");

        f = new FakeSystem();
        e = new Engine(f);
        e.Command("rehearse");
        for (int i = 0; i < 300 && e.Status.StartsWith(Engine.Busy); i++) Thread.Sleep(10);
        Is("rehearsal never sleeps", string.Join(" ", f.Did.ToArray()) == "wake rehearse official");

        NanoChecks();
        AutoChecks();
        ConsoleChecks.Run(Is);

        // Normal sleep. 4 going to sleep, 18 awake, 7 someone is there
        Normal("normal sleep, then the timer", new FakeSystem(), new uint[] { 4, 18, 7 }, "alarm20 alarm0 wake quiet screen official");
        Normal("button pressed while preparing", new FakeSystem { ListenError = Listener.ButtonPressed }, new uint[] { 4, 18, 0, 7 }, "alarm20 alarm0 wake quiet screen official");
        Normal("normal sleep, woken by a person", new FakeSystem { Person = true }, new uint[] { 4, 18, 7 }, "alarm20 alarm0");
        Normal("controller connects after the timer", new FakeSystem { ControllerPolls = 9999 }, new uint[] { 4, 18, 0, 7 }, "alarm20 alarm0 screen");
        Normal("normal sleep, listening fails", new FakeSystem { ListenError = "no answer" }, new uint[] { 4, 18, 7 }, "alarm20 alarm0 wake quiet official alarm120 sleep");
        Normal("person arrives while preparing", new FakeSystem { WaitForCancel = true }, new uint[] { 4, 18, 0, 7 }, "alarm20 alarm0 wake quiet official");
        Normal("three failures end in plain sleep", new FakeSystem { ListenError = "x" }, new uint[] { 4, 18, 0, 18, 0, 18 },
            "alarm20 alarm0 wake quiet official alarm120 sleep alarm0 wake quiet official alarm300 sleep alarm0 wake quiet official sleep");
        f = new FakeSystem();
        e = new Engine(f) { AfterNormalSleep = false };
        e.PowerEvent(4); e.PowerEvent(18); Thread.Sleep(100);
        Is("switched off: normal sleep is left alone", f.Did.Count == 0);
        f = new FakeSystem { Stuck = true };
        e = new Engine(f);
        for (int i = 0; i < 4; i++) { e.Tick(); Thread.Sleep(50); }
        Is("a stuck adapter is repaired once", string.Join(" ", f.Did.ToArray()) == "official" && !f.Stuck);
        f = new FakeSystem { Stuck = true, Unplugged = true };
        e = new Engine(f);
        for (int i = 0; i < 4; i++) { e.Tick(); Thread.Sleep(20); }
        Is("an unplugged adapter is left alone", f.Did.Count == 0);
        Is("addresses are read back", Frames.Mac(RealSystem.ParseAddress("62:45:bd:01:02:03")) == "62:45:bd:01:02:03");
        // A request to connect counts only when it is sent to this adapter, whichever controller sends it
        byte[] own = RealSystem.ParseAddress("62:45:bd:01:02:03"), next = RealSystem.ParseAddress("62:45:bd:0a:0b:0c");
        var frame = new byte[72];
        own.CopyTo(frame, 40);
        Is("a request to this adapter is a button press", Frames.ConnectRequest(0x84, frame, own));
        Is("a request to another adapter is not", !Frames.ConnectRequest(0x84, frame, next));
        frame[36] = 0x40;
        Is("a controller that only searches is not", !Frames.ConnectRequest(0x84, frame, own));
        try { uint port; string hub = RealSystem.Port(out port); Is("USB port found: " + port + " on " + hub, true); }
        catch (Exception ex) { Is("USB port found: " + ex.Message, false); }
        List<string[]> wakes = RealSystem.Wakes();
        foreach (string[] x in wakes) Log.Write("info  wake " + string.Join(", ", x));
        Is("Windows' wake records can be read, " + wakes.Count + " found", wakes.Count == 0 || wakes[0][1] != "");
        Exception alarmError = null;
        try { new RealSystem().WakeIn(3600); new RealSystem().WakeIn(0); } catch (Exception ex) { alarmError = ex; }
        Is("Windows accepts a timed wake-up" + (alarmError == null ? "" : ": " + alarmError.Message), alarmError == null);

        string name = "XBwake-check-" + Process.GetCurrentProcess().Id;
        e = new Engine(new FakeSystem());
        Pipe.Serve(name, e.Command);
        Thread.Sleep(300);
        Is("tray and service can talk", Pipe.Ask(name, "status") == "idle\tReady" && Pipe.Ask(name, "nonsense") == "unknown command");
        bool all = true;
        for (int i = 0; i < 30; i++) all &= Pipe.Ask(name, "status") != null;
        Is("30 questions in a row are answered", all);
        Is("no service gives no answer", Pipe.Ask(name + "-none", "status") == null);

        // The tray has to follow the service through two whole cycles
        name += "-tray";
        e = new Engine(new FakeSystem { ListenMs = 2500 });
        Pipe.Serve(name, e.Command);
        Thread.Sleep(300);
        var seen = new List<string>();
        using (var tray = new Tray(name, false))
        {
            Stopwatch w = Stopwatch.StartNew();
            int sent = 0;
            var watch = new System.Windows.Forms.Timer { Interval = 50 };
            watch.Tick += delegate
            {
                string x = tray.Text.Replace("XBwake: ", "").Split('.')[0];
                if (seen.Count == 0 || seen[seen.Count - 1] != x) seen.Add(x);
                if (sent < 2 && w.Elapsed.TotalSeconds > 2 + sent * 9) { sent++; tray.Send("sleep"); }
                if (w.Elapsed.TotalSeconds > 18) tray.ExitThread();
            };
            watch.Start();
            Application.Run(tray);
            watch.Dispose();
        }
        string path = string.Join(" > ", seen.ToArray());
        string[] part = path.Split(new[] { "Going to sleep" }, StringSplitOptions.None);
        Is("the tray follows two cycles: " + path, part.Length == 3 && part[1].Contains("Ready") && part[2].EndsWith("Ready"));

        var pc = new RealSystem();
        // About this PC, not about the program: only when XBwake is installed on it
        bool installed = false;
        foreach (System.ServiceProcess.ServiceController s in System.ServiceProcess.ServiceController.GetServices()) if (s.ServiceName == "XBwake") installed = true;
        if (installed)
        {
            string trouble = pc.Problem();
            Is("this PC is ready for a cycle: " + (trouble ?? "yes"), trouble == null);
            bool nanoOn = (Pipe.Ask(Pipe.Name, "status") ?? "").Contains("Nano mode: ");
            Is("the adapter is on the right driver, Nano mode " + (nanoOn ? "on" : "off"), nanoOn ? pc.OnWakeDriver() : pc.OnOfficialDriver() && !pc.OnWakeDriver());
        }
        else Log.Write("SKIPPED  XBwake is not installed here, so this PC's own driver state was not checked");
        Log.Write("info  controller connected to the adapter: " + pc.ControllerOn());

        if (picture != null)
            using (var b = new Bitmap(420, 140))
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.FromArgb(32, 32, 32));
                Color[] c = { Color.FromArgb(40, 167, 69), Color.FromArgb(230, 145, 20), Color.FromArgb(130, 130, 130) };
                for (int i = 0; i < 3; i++) using (Bitmap p = Tray.Picture(c[i], 96)) g.DrawImage(p, 25 + i * 135, 22);
                b.Save(picture);
            }
        Log.Write(bad == 0 ? "ALL CHECKS PASSED" : bad + " CHECKS FAILED");
        return bad == 0 ? 0 : 1;
    }
}
