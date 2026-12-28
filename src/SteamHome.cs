// SPDX-License-Identifier: GPL-2.0-or-later
// Steam as the home of Windows' full screen mode. Windows only accepts an app that is registered as a
// gaming home, and Steam isn't one. XBwakeHome.exe is: Windows starts it, it brings Steam's Big Picture to
// the front and ends. Windows starts it again whenever someone goes "home".
//
// How such an app has to behave, and how to recognise the Big Picture window, was learned from
// Mujina (github.com/Tokahiro/mujina, MIT or Apache-2.0). The code is our own.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

// What to do next, without touching anything, so that it can be tested
class SteamSteps
{
    public enum Do { Wait, Start, Switch, Focus, GiveUp }
    public const double Again = 15, Limit = 90;     // seconds
    int asked;
    double last;

    // Another copy may be busy with the same: then this one only brings the window to the front
    public Do Next(double seconds, bool running, bool window, bool first)
    {
        if (window) return Do.Focus;
        if (seconds >= Limit) return Do.GiveUp;
        if (!first || asked >= 3 || (asked > 0 && seconds - last < Again)) return Do.Wait;
        asked++;
        last = seconds;
        return running ? Do.Switch : Do.Start;
    }
}

static class SteamHome
{
    public const string Package = "XBwake.SteamHome", Title = "Steam Big Picture (by XBwake)";

    delegate bool WindowCallback(IntPtr h, IntPtr p);
    [StructLayout(LayoutKind.Sequential)]
    struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback f, IntPtr p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Box b);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int how);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();

    // Steam's own note of where it is, or null
    public static string Exe
    {
        get
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                string s = k == null ? null : k.GetValue("SteamExe") as string;
                if (string.IsNullOrEmpty(s)) return null;
                s = s.Replace('/', '\\');
                return File.Exists(s) ? s : null;
            }
        }
    }

    public static bool Running
    {
        get
        {
            int here = Process.GetCurrentProcess().SessionId;
            bool found = false;
            foreach (Process p in Process.GetProcessesByName("steam")) using (p) found |= p.SessionId == here;
            return found;
        }
    }

    // Steam draws all its windows alike. Big Picture is the one that can't be resized and fills the screen.
    public static bool LooksLikeBigPicture(string windowClass, bool resizable, Rectangle window, Rectangle screen)
    {
        return windowClass == "SDL_app" && !resizable && window.Width >= screen.Width && window.Height >= screen.Height;
    }

    public static IntPtr BigPicture()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr p)
        {
            if (!IsWindowVisible(h)) return true;
            var name = new StringBuilder(64);
            GetClassNameW(h, name, name.Capacity);
            if (name.ToString() != "SDL_app") return true;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            try { using (Process q = Process.GetProcessById((int)pid)) if (q.ProcessName != "steamwebhelper") return true; }
            catch (ArgumentException) { return true; }          // just ended
            if ((GetWindowLongW(h, -16) & 0x00040000) != 0) return true;       // the normal Steam window
            if (IsIconic(h)) ShowWindow(h, 9);                  // its size only counts once it is restored
            Box b;
            GetWindowRect(h, out b);
            if (!LooksLikeBigPicture("SDL_app", false, Rectangle.FromLTRB(b.Left, b.Top, b.Right, b.Bottom), Screen.FromHandle(h).Bounds)) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    public static bool Front(IntPtr h) { SetForegroundWindow(h); return GetForegroundWindow() == h; }

    public static void Ask(bool running)
    {
        using (Process.Start(new ProcessStartInfo(Exe, running ? "steam://open/bigpicture" : "-gamepadui") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Exe) })) { }
    }

    // ------------------------------------------------------------------ adding it to Windows
    static string Files { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "home"); } }
    static string Manifest { get { return Path.Combine(Files, "AppxManifest.xml"); } }

    // Windows uses the files where they are, and adds a folder of its own with the user's rights. That is
    // refused under Program Files, so each user gets a copy.
    static string Mine { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"XBwake\home"); } }

    // Copies what is missing or different. Returns how many files that was.
    public static int Copy(string from, string to)
    {
        int n = 0;
        foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            string t = Path.Combine(to, f.Substring(from.TrimEnd('\\').Length + 1));
            if (File.Exists(t) && Convert.ToBase64String(File.ReadAllBytes(f)) == Convert.ToBase64String(File.ReadAllBytes(t))) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(t));
            File.Copy(f, t, true);
            n++;
        }
        return n;
    }

    // After an update of XBwake the user's copy is still the old one
    public static void Refresh()
    {
        try { if (Offered && File.Exists(Path.Combine(Mine, "AppxManifest.xml"))) Copy(Files, Mine); }
        catch (IOException) { }                     // in use just now: the next start does it
        catch (UnauthorizedAccessException) { }
    }

    // Only from the installed copy, so that a trial build never adds itself
    public static bool Offered
    {
        get
        {
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "XBwake");
            return string.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'), installed, StringComparison.OrdinalIgnoreCase) && File.Exists(Manifest) && Exe != null;
        }
    }

    public static bool DeveloperMode
    {
        get
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock"))
            {
                object v = k == null ? null : k.GetValue("AllowDevelopmentWithoutDevLicense");
                return v is int && (int)v != 0;
            }
        }
    }

    public static bool IsOurs(string id) { return id != null && id.StartsWith(Package + "_", StringComparison.OrdinalIgnoreCase); }

    // For the signed-in user. Null: done. Otherwise what went wrong.
    public static string Register()
    {
        Copy(Files, Mine);
        string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string run = "$ProgressPreference='SilentlyContinue'; try { Add-AppxPackage -Register '" + Path.Combine(Mine, "AppxManifest.xml").Replace("'", "''") + "' -ErrorAction Stop } catch { [Console]::Out.Write($_.Exception.Message); exit 1 }";
        var how = new ProcessStartInfo(ps, "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(run))) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory };
        using (Process p = Process.Start(how))
        {
            string said = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if (p.ExitCode == 0) return null;
            return said.Length > 600 ? said.Substring(0, 600) + "..." : said.Length == 0 ? "code " + p.ExitCode : said;
        }
    }

    public static void Checks(Action<string, bool> Is)
    {
        var s = new SteamSteps();
        Is("Steam home: started when it isn't running", s.Next(0, false, false, true) == SteamSteps.Do.Start);
        Is("Steam home: waits", s.Next(5, true, false, true) == SteamSteps.Do.Wait);
        Is("Steam home: asks again after a while", s.Next(16, true, false, true) == SteamSteps.Do.Switch);
        Is("Steam home: to the front", s.Next(20, true, true, true) == SteamSteps.Do.Focus);
        s = new SteamSteps();
        Is("Steam home: running Steam is switched", s.Next(0, true, false, true) == SteamSteps.Do.Switch);
        int n = 1;
        for (double t = 1; t < SteamSteps.Limit; t++) if (s.Next(t, true, false, true) == SteamSteps.Do.Switch) n++;
        Is("Steam home: asks three times at most", n == 3 && s.Next(SteamSteps.Limit, true, false, true) == SteamSteps.Do.GiveUp);
        s = new SteamSteps();
        Is("Steam home: a second copy only waits", s.Next(0, false, false, false) == SteamSteps.Do.Wait && s.Next(1, true, true, false) == SteamSteps.Do.Focus);
        var screen = new Rectangle(0, 0, 3840, 2160);
        Is("Steam home: recognises Big Picture", LooksLikeBigPicture("SDL_app", false, screen, screen));
        Is("Steam home: not the sign-in window, nor the normal one", !LooksLikeBigPicture("SDL_app", false, new Rectangle(1500, 800, 700, 440), screen) && !LooksLikeBigPicture("SDL_app", true, screen, screen));
        Is("Steam home: knows its own entry", IsOurs(Package + "_abc!App") && !IsOurs("Microsoft.GamingApp_x!App") && !IsOurs(null));
        if (File.Exists(Manifest))
        {
            Is("Steam home: its manifest declares a home app", FullScreen.HomeAppIn(File.ReadAllText(Manifest)) == "App");
            string t = Path.Combine(Path.GetTempPath(), "XBwake-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                int all = Directory.GetFiles(Files, "*", SearchOption.AllDirectories).Length;
                Is("Steam home: the user's copy is complete", Copy(Files, t) == all && File.Exists(Path.Combine(t, @"Public\about.txt")) && Copy(Files, t) == 0);
                File.WriteAllText(Path.Combine(t, "XBwakeHome.exe"), "old");
                Is("Steam home: an old copy is refreshed", Copy(Files, t) == 1 && Copy(Files, t) == 0);
            }
            finally { if (Directory.Exists(t)) Directory.Delete(t, true); }
        }
        Log.Write("this PC: Steam " + (Exe == null ? "not found" : "found, running: " + Running) + ", Developer Mode: " + DeveloperMode);
    }
}
