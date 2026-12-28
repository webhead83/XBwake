// SPDX-License-Identifier: GPL-2.0-or-later
// The lock screen picture while the PC starts.
//
// With the picture hidden, Windows shows the PIN screen before the controller has connected, and then
// doesn't offer to type the PIN with it. So a picture that XBwake hides is shown while the PC starts, and
// put away again once the controller is there. XBwake presses one key for that, as any key does.
// It never sees or types a PIN, and Windows still asks for it.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// ---------------------------------------------------------------------- the setting
static class LockPicture
{
    public const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\Personalization", Name = "NoLockScreen";
    const string Starting = "NoLockScreen.starting";    // a note: shown for the start only, hidden otherwise

    static bool Is(object v, int n) { return v is int && (int)v == n; }

    public static bool ForStart(RegistryKey notes) { return notes != null && notes.GetValue(Starting) != null; }

    // Only a picture that XBwake hides. The note comes first, so that a power cut in between does no harm.
    public static bool Show(RegistryKey target, RegistryKey notes)
    {
        if (ForStart(notes)) return true;
        if (!Is(notes.GetValue(Name + ".ours"), 1) || !Is(target.GetValue(Name), 1)) return false;
        notes.SetValue(Starting, 1, RegistryValueKind.DWord);
        target.SetValue(Name, 0, RegistryValueKind.DWord);
        return true;
    }

    // Leaves the value alone if someone else changed it in the meantime
    public static void Hide(RegistryKey target, RegistryKey notes)
    {
        if (!ForStart(notes)) return;
        if (Is(target.GetValue(Name), 0)) target.SetValue(Name, 1, RegistryValueKind.DWord);
        notes.DeleteValue(Starting, false);
    }

    // For the whole PC, as administrator or service. True: the picture is now shown for the start.
    public static bool Change(bool show)
    {
        using (RegistryKey n = Registry.LocalMachine.OpenSubKey(SignIn.Notes, true))
        {
            if (n == null) return false;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PolicyKey, true))
            {
                if (k == null) return false;
                if (show) return Show(k, n);
                Hide(k, n);
                return false;
            }
        }
    }
}

// ---------------------------------------------------------------------- in the service
// Follows one start of the PC, one Step every quarter of a second. Knows nothing about Windows, so it can be tested.
class StartPicture
{
    readonly Action dismiss, hide;
    int calm, near, settle;
    bool asked;

    // settle: steps to wait first. After signing out the controller is still on, but the picture isn't there yet.
    public StartPicture(Action dismiss, Action hide, int settle) { this.dismiss = dismiss; this.hide = hide; this.settle = settle; }

    // waiting: nobody has signed in yet, or the session is locked. True: done.
    public bool Step(bool waiting, bool controller)
    {
        if (!waiting)
        {
            // Windows signs the user in and locks the PC a moment later, so wait whether it stays unlocked
            if (++calm < 12) return false;
            hide();
            return true;
        }
        calm = 0;
        if (settle > 0) { settle--; return false; }
        if (asked) return false;
        // Twice in a row, then at once: people press a button as soon as the controller lights up
        if (!controller) near = 0;
        else if (++near >= 2) { asked = true; dismiss(); }
        return false;
    }
}

class LockWatch
{
    readonly Func<bool> controller;
    readonly object gate = new object();
    readonly System.Threading.Timer timer;
    StartPicture now;
    bool ended;

    public LockWatch(Func<bool> controller)
    {
        this.controller = controller;
        timer = new System.Threading.Timer(delegate { Step(); });
    }

    // At the start of the service. Normally the picture was switched on when the PC was shut down;
    // after a crash or power cut this may just be early enough.
    public void Start()
    {
        bool someone, locked;
        ConsoleUser.Read(out someone, out locked);
        bool on;
        using (RegistryKey n = Registry.LocalMachine.OpenSubKey(SignIn.Notes)) on = LockPicture.ForStart(n);
        if (on || !someone) Begin(on ? "already on" : "switched on now", 0);
    }

    // The user signed out, or the PC is shutting down or restarting
    public void SignedOut() { Begin("switched on for the next sign-in", 20); }

    void Begin(string how, int settle)
    {
        lock (gate)
            try
            {
                if (ended || !LockPicture.Change(true)) return;
                Log.Write("lock screen picture: " + how);
                now = new StartPicture(Dismiss, delegate { LockPicture.Change(false); Log.Write("lock screen picture: hidden again"); }, settle);
                timer.Change(250, 250);
            }
            catch (Exception ex) { Log.Write("lock screen picture: " + ex.Message); }
    }

    // Shutting down: the picture stays on for the next start
    public void ShutDown() { SignedOut(); End(); }
    public void End() { lock (gate) { ended = true; now = null; timer.Change(Timeout.Infinite, Timeout.Infinite); } }

    void Step()
    {
        if (!Monitor.TryEnter(gate)) return;
        try
        {
            if (now == null) return;
            bool someone, locked;
            ConsoleUser.Read(out someone, out locked);
            bool waiting = !someone || locked;
            if (now.Step(waiting, waiting && controller())) { now = null; timer.Change(Timeout.Infinite, Timeout.Infinite); }
        }
        catch (Exception ex) { Log.Write("lock screen picture: " + ex.Message); }
        finally { Monitor.Exit(gate); }
    }

    static void Dismiss()
    {
        Log.Write("lock screen picture: the controller is there, putting the picture away");
        try { ConsoleUser.RunAsSystem("curtain"); }
        catch (Exception ex) { Log.Write("lock screen picture: " + ex.Message); }
    }
}

// ---------------------------------------------------------------------- the session at the screen
static class ConsoleUser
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

    [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WTSQuerySessionInformationW(IntPtr server, uint session, int what, out IntPtr data, out int size);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr security, int level, int type, out IntPtr copy);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int what, ref uint value, int size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(IntPtr token, string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string dir, ref StartupInfo si, out ProcessInfo pi);

    // Whether someone is signed in at the screen, and whether that session is locked
    public static void Read(out bool someone, out bool locked)
    {
        IntPtr p; int size;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, WTSGetActiveConsoleSessionId(), 25, out p, out size)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            // WTSINFOEXW: level, padding, then session, state, flags (0 locked, 1 unlocked), station[33], user[21]
            if (size < 128) throw new LabException("unexpected session information");
            someone = Marshal.ReadInt16(p, 20 + 33 * 2) != 0;
            locked = Marshal.ReadInt32(p, 16) == 0;
        }
        finally { WTSFreeMemory(p); }
    }

    // Runs this program at the screen with the service's own rights: only those reach the lock screen
    public static void RunAsSystem(string argument)
    {
        IntPtr own, copy = IntPtr.Zero;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0002 | 0x0008, out own)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!DuplicateTokenEx(own, 0x02000000, IntPtr.Zero, 2, 1, out copy)) throw new Win32Exception(Marshal.GetLastWin32Error());
            uint session = WTSGetActiveConsoleSessionId();
            if (!SetTokenInformation(copy, 12, ref session, 4)) throw new Win32Exception(Marshal.GetLastWin32Error());
            string exe = Application.ExecutablePath;
            var si = new StartupInfo { desktop = @"winsta0\winlogon" };
            si.cb = Marshal.SizeOf(typeof(StartupInfo));
            ProcessInfo pi;
            if (!CreateProcessAsUserW(copy, exe, new StringBuilder("\"" + exe + "\" " + argument), IntPtr.Zero, IntPtr.Zero, false,
                0x08000000, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi)) throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(pi.process);
            CloseHandle(pi.thread);
        }
        finally { CloseHandle(own); if (copy != IntPtr.Zero) CloseHandle(copy); }
    }
}

// ---------------------------------------------------------------------- the key press
// "XBwake.exe curtain", started by the service at the screen
static class Curtain
{
    [StructLayout(LayoutKind.Sequential)]
    struct Key { public uint type; public uint pad; public ushort vk, scan; public uint flags, time; public IntPtr extra; public long rest; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetUserObjectInformationW(IntPtr h, int what, StringBuilder text, int size, out int need);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, Key[] keys, int size);

    public static int Size { get { return Marshal.SizeOf(typeof(Key)); } }

    static string Front()
    {
        uint pid;
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return "nothing";
        GetWindowThreadProcessId(h, out pid);
        try { using (Process p = Process.GetProcessById((int)pid)) return p.ProcessName; } catch (ArgumentException) { return "unknown"; }
    }

    // Presses a key (0: none) on whichever desktop gets the input now. Returns the name of that desktop.
    // Each time in a new thread, because a thread can only change desktops before it has done anything there.
    static string Press(ushort vk)
    {
        string name = null;
        var t = new Thread(delegate()
        {
            IntPtr d = OpenInputDesktop(0, false, 0x02000000);
            if (d == IntPtr.Zero) { Log.Write("the screen's desktop could not be opened, error " + Marshal.GetLastWin32Error()); return; }
            var b = new StringBuilder(128);
            int need;
            if (GetUserObjectInformationW(d, 2, b, b.Capacity * 2, out need)) name = b.ToString();
            if (!SetThreadDesktop(d)) Log.Write("the desktop could not be used, error " + Marshal.GetLastWin32Error());
            else
            {
                string sent = "";
                if (vk != 0)
                {
                    uint n = SendInput(2, new[] { new Key { type = 1, vk = vk }, new Key { type = 1, vk = vk, flags = 2 } }, Size);
                    sent = ", key " + vk.ToString("X2") + (n == 2 ? " sent" : " refused, error " + Marshal.GetLastWin32Error());
                }
                Log.Write("desktop " + name + ", in front: " + Front() + sent);
            }
        });
        t.IsBackground = true;
        t.Start();
        if (!t.Join(5000)) Log.Write("the screen did not answer");
        return name;
    }

    // Ctrl types nothing, so it is harmless if the PIN screen is open already
    public static int Run()
    {
        XBwakeProgram.OpenLog("curtain");
        string before = Press(0x11);
        Thread.Sleep(1500);
        string after = Press(0);
        bool someone, locked;
        ConsoleUser.Read(out someone, out locked);
        // The PIN screen is on the desktop "Winlogon", and there the space bar would type. Never do that.
        if (before == "Default" && after == "Default" && someone && locked)
        {
            Press(0x20);
            Thread.Sleep(1500);
            Press(0);
        }
        return 0;
    }
}

static class LockChecks
{
    const string Scratch = @"Software\XBwakeSelfTest";

    static int? Value(RegistryKey k) { return (int?)k.GetValue(LockPicture.Name); }

    public static void Run(Action<string, bool> Is)
    {
        using (RegistryKey t = Registry.CurrentUser.CreateSubKey(Scratch + @"\p"))
        using (RegistryKey n = Registry.CurrentUser.CreateSubKey(Scratch + @"\q"))
            try
            {
                Is("lock picture: nothing to do when it isn't hidden", !LockPicture.Show(t, n) && t.ValueCount == 0 && n.ValueCount == 0);
                t.SetValue(LockPicture.Name, 1, RegistryValueKind.DWord);
                Is("lock picture: hidden by someone else stays hidden", !LockPicture.Show(t, n) && Value(t) == 1);
                t.DeleteValue(LockPicture.Name);
                Remembered.Set(t, n, LockPicture.Name, 1, RegistryValueKind.DWord);
                bool on = LockPicture.Show(t, n) && Value(t) == 0 && LockPicture.Show(t, n);
                LockPicture.Hide(t, n);
                Is("lock picture: shown for the start, then hidden", on && Value(t) == 1 && !LockPicture.ForStart(n));
                Remembered.Restore(t, n, LockPicture.Name);
                Is("lock picture: uninstalling still goes back to the original", Value(t) == null && n.ValueCount == 0);
                Remembered.Set(t, n, LockPicture.Name, 1, RegistryValueKind.DWord);
                LockPicture.Show(t, n);
                t.DeleteValue(LockPicture.Name);
                LockPicture.Hide(t, n);
                Is("lock picture: someone else's change is left alone", Value(t) == null && !LockPicture.ForStart(n));
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(Scratch, false); }

        int gone = 0, hidden = 0;
        var s = new StartPicture(delegate { gone++; }, delegate { hidden++; }, 0);
        s.Step(false, false);                                       // signed in by Windows, locked a moment later
        for (int i = 0; i < 20; i++) s.Step(true, false);
        Is("lock picture: waits for the controller", gone == 0 && hidden == 0);
        s.Step(true, true); s.Step(true, false);
        s.Step(true, true);
        bool early = gone > 0;
        for (int i = 0; i < 20; i++) s.Step(true, true);
        Is("lock picture: put away once, soon after the controller connects", !early && gone == 1 && hidden == 0);
        bool done = false;
        for (int i = 0; i < 11; i++) done |= s.Step(false, false);
        Is("lock picture: waits whether it stays unlocked", !done && hidden == 0);
        done = s.Step(false, false);
        Is("lock picture: hidden again after signing in", done && hidden == 1 && gone == 1);

        gone = 0;
        s = new StartPicture(delegate { gone++; }, delegate { hidden++; }, 20);
        for (int i = 0; i < 21; i++) s.Step(true, true);
        early = gone > 0;
        s.Step(true, true);
        Is("lock picture: after signing out, not before the picture can be there", !early && gone == 1);

        bool someone, locked;
        ConsoleUser.Read(out someone, out locked);
        Is("lock picture: someone is signed in and the screen isn't locked", someone && !locked);
        Is("lock picture: size of a key press", Curtain.Size == 40);
    }
}
