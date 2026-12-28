// SPDX-License-Identifier: GPL-2.0-or-later
// Settings for using the PC like a console: Windows' full screen mode (its home app and starting in it),
// signing in after sleep, and the lock screen.
//
// Full screen mode belongs to the signed-in user, so the tray program changes it directly. Signing in and
// the lock screen protect the whole PC: only an administrator can change those, in a separate run of this
// program that Windows asks about first. The service never does it, because anyone signed in can talk to it.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

// ---------------------------------------------------------------------- remembering
// Changes a registry value and remembers what was there, so that uninstalling can put it back.
// Notes for value N: "N.before" (missing = there was none) and "N.ours", what XBwake wrote last.
static class Remembered
{
    public static void Set(RegistryKey target, RegistryKey notes, string name, object value, RegistryValueKind kind)
    {
        object now = target.GetValue(name);
        if (Same(now, value)) return;
        // Someone else changed it since: then that is the state to go back to
        if (notes.GetValue(name + ".ours") == null || !Same(notes.GetValue(name + ".ours"), now))
        {
            if (now == null) notes.DeleteValue(name + ".before", false);
            else notes.SetValue(name + ".before", now, target.GetValueKind(name));
        }
        notes.SetValue(name + ".ours", value, kind);
        target.SetValue(name, value, kind);
    }

    // Leaves values alone that were changed by someone else in the meantime
    public static void Restore(RegistryKey target, RegistryKey notes, string name)
    {
        object ours = notes.GetValue(name + ".ours"), before = notes.GetValue(name + ".before");
        if (ours != null && Same(target.GetValue(name), ours))
        {
            if (before == null) target.DeleteValue(name, false);
            else target.SetValue(name, before, notes.GetValueKind(name + ".before"));
        }
        notes.DeleteValue(name + ".ours", false);
        notes.DeleteValue(name + ".before", false);
    }

    static bool Same(object a, object b) { return a == null ? b == null : b != null && a.ToString() == b.ToString(); }
}

// ---------------------------------------------------------------------- full screen mode
class HomeApp
{
    public string Id, Name;     // Id: package family, "!", application
    public override string ToString() { return Name; }
}

static class FullScreen
{
    public const string Key = @"Software\Microsoft\Windows\CurrentVersion\GamingConfiguration", Notes = @"Software\XBwake\Before";
    const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    [DllImport("api-ms-win-gaming-experience-l1-1-0.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsGamingFullScreenExperienceSupported();
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHLoadIndirectString(string source, StringBuilder text, int size, IntPtr reserved);

    public static bool? Pretend;            // for the self-tests: how the window looks on another PC

    // Whether Windows offers full screen mode on this PC at all
    public static bool Available
    {
        get
        {
            if (Pretend != null) return Pretend.Value;
            try { return IsGamingFullScreenExperienceSupported(); }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    // The installed apps that Windows accepts as the home of full screen mode
    public static List<HomeApp> Apps()
    {
        var found = new List<HomeApp>();
        using (RegistryKey all = Registry.CurrentUser.OpenSubKey(Packages))
        {
            if (all == null) return found;
            foreach (string full in all.GetSubKeyNames())
                try
                {
                    using (RegistryKey k = all.OpenSubKey(full))
                    {
                        string root = k.GetValue("PackageRootFolder") as string;
                        if (root == null) continue;
                        string file = Path.Combine(root, "AppxManifest.xml");
                        if (!File.Exists(file)) continue;
                        string app = HomeAppIn(File.ReadAllText(file));
                        if (app == null) continue;
                        found.Add(new HomeApp { Id = Family(full) + "!" + app, Name = Text(k.GetValue("DisplayName") as string) ?? full });
                    }
                }
                catch (IOException) { }                     // being updated just now
                catch (UnauthorizedAccessException) { }
        }
        found.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return found;
    }

    // The application inside a package that declares itself a gaming home, or null
    public static string HomeAppIn(string manifest)
    {
        if (!manifest.Contains("windows.gamingApp") || !manifest.Contains("Microsoft.appCategory.gamingHome_8wekyb3d8bbwe")) return null;
        foreach (Match a in Regex.Matches(manifest, "<Application\\s([^>]*)>(.*?)</Application>", RegexOptions.Singleline))
        {
            if (!Regex.IsMatch(a.Groups[2].Value, "AppExtension\\s[^>]*Name=\"windows\\.gamingApp\"")) continue;
            Match id = Regex.Match(a.Groups[1].Value, "\\bId=\"([^\"]+)\"");
            if (id.Success) return id.Groups[1].Value;
        }
        return null;
    }

    // Name_Version_Architecture_Resource_Publisher becomes Name_Publisher
    public static string Family(string full)
    {
        string[] p = full.Split('_');
        return p[0] + "_" + p[p.Length - 1];
    }

    static string Text(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s[0] != '@') return s;
        var b = new StringBuilder(512);
        return SHLoadIndirectString(s, b, b.Capacity, IntPtr.Zero) == 0 && b.Length > 0 ? b.ToString() : null;
    }

    public static string Home { get { return Read("GamingHomeApp") as string; } }
    public static bool AtStart { get { object v = Read("StartupToGamingHome"); return v is int && (int)v != 0; } }

    static object Read(string name)
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key)) return k == null ? null : k.GetValue(name);
    }

    // False: Windows did not keep the home app. It checks the value and puts the old one back at once.
    public static bool Save(string home, bool atStart)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
        using (RegistryKey n = Registry.CurrentUser.CreateSubKey(Notes))
        {
            if (home != null) Remembered.Set(k, n, "GamingHomeApp", home, RegistryValueKind.String);
            if (atStart != AtStart) Remembered.Set(k, n, "StartupToGamingHome", atStart ? 1 : 0, RegistryValueKind.DWord);
            if (home == null) return true;
            System.Threading.Thread.Sleep(700);
            if (string.Equals(Home, home, StringComparison.OrdinalIgnoreCase)) return true;
            Remembered.Restore(k, n, "GamingHomeApp");      // only forgets the note, as Windows has changed it back itself
            return false;
        }
    }
}

// In full screen mode Windows sends the Xbox button to Game Bar, unless this value says that the home app takes it.
// Microsoft doesn't document it. Windows reads it at every press.
static class XboxButton
{
    public const string Key = @"Software\Microsoft\GameBar", Name = "LegacyGamepadXboxGuideButtonEnabled";

    // Set once: someone who switches it off again meant that
    public static void Follow(RegistryKey target, RegistryKey notes, bool steam)
    {
        if (!steam) Remembered.Restore(target, notes, Name);
        else if (notes.GetValue(Name + ".ours") == null) Remembered.Set(target, notes, Name, 1, RegistryValueKind.DWord);
    }

    public static void Follow(bool steam)
    {
        if (!steam) using (RegistryKey n = Registry.CurrentUser.OpenSubKey(FullScreen.Notes)) if (n == null || n.GetValue(Name + ".ours") == null) return;
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
        using (RegistryKey n = Registry.CurrentUser.CreateSubKey(FullScreen.Notes)) Follow(k, n, steam);
    }

    // The home app can also be chosen in Windows' own settings
    public static void Follow() { Follow(SteamHome.IsOurs(FullScreen.Home)); }
}

// For PCs where Windows doesn't offer full screen mode. XBwake doesn't unlock it: it says what is missing, points to
// Windows Update, and only then to another project's tool, with that project's own warnings.
static class Unlock
{
    public const string Update = "ms-settings:windowsupdate", Tool = "https://github.com/8bit2qubit/XboxFullScreenExperienceTool";
    const int FirstRevision = 8328;     // of Windows 11 24H2 (26100) and 25H2 (26200), update of April 30, 2026

    public static bool TooOld(int build, int revision) { return build < 26100 || (build == 26100 || build == 26200) && revision < FirstRevision; }

    public static string Advice(int build, int revision)
    {
        string now = "Windows doesn't offer full screen mode (Xbox mode) on this PC yet. ";
        if (build == 0) return now + "Microsoft adds it through Windows Update.";
        if (build < 22000) return now + "It is part of Windows 11, and this PC has an older Windows.";
        if (TooOld(build, revision)) return now + "This Windows (" + build + "." + revision + ") is too old for it: install all updates first.";
        return now + "This Windows is new enough, but Microsoft switches it on bit by bit, and later in some regions. In Windows Update, turn on \"Get the latest updates as soon as they're available\", install everything and restart.";
    }

    public static string Here
    {
        get
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                int build, revision;
                int.TryParse(Convert.ToString(k == null ? null : k.GetValue("CurrentBuild")), out build);
                int.TryParse(Convert.ToString(k == null ? null : k.GetValue("UBR")), out revision);
                return Advice(build, revision);
            }
        }
    }

    public static void Open(IWin32Window owner)
    {
        if (MessageBox.Show(owner, "Try Windows Update first. That is the only way Microsoft supports.\n\nThe \"Xbox FullScreen Experience Tool\" by 8bit2qubit can switch the mode on earlier. It is not made by Microsoft or by XBwake, and nobody here has checked its code. It turns on hidden parts of Windows. Its author warns of instability, crashes, data loss and having to reinstall Windows, and says to make a backup first. A Windows update can break it.\n\nXBwake doesn't install it and can't undo what it does. To go back, use \"Disable & Restore\" in that tool.\n\nOpen its page anyway?", "XBwake", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { using (Process.Start(Tool)) { } }
        catch (Win32Exception ex) { MessageBox.Show(owner, "The page could not be opened: " + ex.Message + "\n" + Tool, "XBwake"); }
    }
}

// On an ordinary PC, Windows only takes the XBOX app as the home app and doesn't show the choice. On a gaming
// handheld it takes others too. It tells them apart by this value, which counts from the next start of the PC.
// Microsoft doesn't document it for this use. What XBwake didn't set, it doesn't take away.
static class Handheld
{
    public const string Key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\OEM", Name = "DeviceForm", Xbox = "Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App";
    const int Handy = 46;

    static object Read(string key, string name) { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(key)) return k == null ? null : k.GetValue(name); }
    static bool Is(object v) { return v is int && (int)v == Handy; }

    public static bool On { get { return Is(Read(Key, Name)); } }
    public static bool Ours { get { return Is(Read(SignIn.Notes, Name + ".ours")); } }

    public static void Set(RegistryKey target, RegistryKey notes, bool on)
    {
        if (on) Remembered.Set(target, notes, Name, Handy, RegistryValueKind.DWord);
        else Remembered.Restore(target, notes, Name);
    }
}

// ---------------------------------------------------------------------- signing in
static class SignIn
{
    public const string Notes = @"SOFTWARE\XBwake\Before";
    const string PolicyKey = LockPicture.PolicyKey;
    static Guid noGroup = new Guid("fea3413e-7e05-4911-9a71-700331f1c294"), consoleLock = new Guid("0e796bdb-100d-47d6-a2d5-f7d2daa51f51");

    [DllImport("powrprof.dll")]
    static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")]
    static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")]
    static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")]
    static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")]
    static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, uint value);
    [DllImport("powrprof.dll")]
    static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, uint value);
    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr p);

    static void Need(uint code) { if (code != 0) throw new Win32Exception((int)code); }

    static Guid Scheme()
    {
        IntPtr p;
        Need(PowerGetActiveScheme(IntPtr.Zero, out p));
        try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
        finally { LocalFree(p); }
    }

    static uint Read(Guid scheme, bool plugged)
    {
        uint v;
        Need(plugged ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref noGroup, ref consoleLock, out v) : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref noGroup, ref consoleLock, out v));
        return v;
    }

    static void Write(Guid scheme, bool plugged, uint value)
    {
        Need(plugged ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref noGroup, ref consoleLock, value) : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref noGroup, ref consoleLock, value));
    }

    // Whether Windows asks for a PIN or password after sleep, with the power plan and power source in use now
    public static bool AfterWaking { get { return Read(Scheme(), SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline) != 0; } }

    public static bool LockScreen
    {
        get
        {
            // Shown for the start of the PC only: that counts as hidden
            using (RegistryKey n = Registry.LocalMachine.OpenSubKey(Notes)) if (LockPicture.ForStart(n)) return false;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PolicyKey))
            {
                object v = k == null ? null : k.GetValue("NoLockScreen");
                return !(v is int && (int)v != 0);
            }
        }
    }

    // What the administrator run was asked to do. Null means leave it as it is. False for anything unexpected.
    public static bool Parse(string[] a, out bool? wake, out bool? screen, out bool? handy, out bool restore)
    {
        wake = screen = handy = null;
        restore = a.Length == 1 && a[0] == "restore";
        if (restore) return true;
        foreach (string s in a)
            if (s == "wake=on") wake = true;
            else if (s == "wake=off") wake = false;
            else if (s == "lock=on") screen = true;
            else if (s == "lock=off") screen = false;
            else if (s == "handheld=on") handy = true;
            else if (s == "handheld=off") handy = false;
            else return false;
        return wake != null || screen != null || handy != null;
    }

    // Runs as administrator
    public static int Run(string[] a)
    {
        bool? wake, screen, handy; bool restore;
        if (!Parse(a, out wake, out screen, out handy, out restore)) return 2;
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
        try
        {
            LockPicture.Change(false);
            if (restore) { Restore(); return 0; }
            using (RegistryKey n = Registry.LocalMachine.CreateSubKey(Notes))
            {
                if (wake != null) SetWake(n, wake.Value);
                if (screen != null)
                    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(PolicyKey)) Remembered.Set(k, n, "NoLockScreen", screen.Value ? 0 : 1, RegistryValueKind.DWord);
                if (handy != null)
                    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Handheld.Key)) Handheld.Set(k, n, handy.Value);
            }
            return (wake == null || AfterWaking == wake.Value) && (screen == null || LockScreen == screen.Value) && (handy == null || Handheld.On == handy.Value) ? 0 : 4;
        }
        catch (Exception ex) { if (!restore) MessageBox.Show("The settings could not be changed: " + ex.Message, "XBwake"); return 1; }
    }

    // Noted per power plan as "wake <plan> ac" and "wake <plan> dc": before, then what XBwake wrote
    static void SetWake(RegistryKey notes, bool ask)
    {
        Guid s = Scheme();
        uint want = ask ? 1u : 0u;
        foreach (bool plugged in new[] { true, false })
        {
            uint now = Read(s, plugged);
            if (now == want) continue;
            string name = "wake " + s + (plugged ? " ac" : " dc");
            uint before, ours;
            if (!Note(notes.GetValue(name) as string, out before, out ours) || ours != now) before = now;
            notes.SetValue(name, before + " " + want);
            Write(s, plugged, want);
        }
        Need(PowerSetActiveScheme(IntPtr.Zero, ref s));     // makes Windows use the new values now
    }

    public static bool Note(string s, out uint before, out uint ours)
    {
        before = ours = 0;
        string[] p = (s ?? "").Split(' ');
        return p.Length == 2 && uint.TryParse(p[0], out before) && uint.TryParse(p[1], out ours);
    }

    static void Restore()
    {
        using (RegistryKey n = Registry.LocalMachine.OpenSubKey(Notes, true))
        {
            if (n == null) return;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PolicyKey, true))
                if (k != null) Remembered.Restore(k, n, "NoLockScreen");
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Handheld.Key, true))
                if (k != null) Handheld.Set(k, n, false);
            foreach (string name in n.GetValueNames())
            {
                Match m = Regex.Match(name, "^wake (\\S+) (ac|dc)$");
                uint before, ours; Guid s;
                if (!m.Success || !Guid.TryParse(m.Groups[1].Value, out s) || !Note(n.GetValue(name) as string, out before, out ours)) continue;
                bool plugged = m.Groups[2].Value == "ac";
                try { if (Read(s, plugged) == ours) Write(s, plugged, before); }
                catch (Win32Exception) { }                  // that power plan is gone
            }
            Guid active = Scheme();
            Need(PowerSetActiveScheme(IntPtr.Zero, ref active));
        }
        Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\XBwake", false);
    }

    // Asks Windows for an administrator. Null: done. Otherwise what to tell the user.
    public static string Change(bool? wake, bool? screen, bool? handy)
    {
        string a = "signin" + (wake == null ? "" : wake.Value ? " wake=on" : " wake=off") + (screen == null ? "" : screen.Value ? " lock=on" : " lock=off") + (handy == null ? "" : handy.Value ? " handheld=on" : " handheld=off");
        try
        {
            using (Process p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, a) { Verb = "runas", UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory }))
            {
                p.WaitForExit();
                if (p.ExitCode == 0) return null;
                return p.ExitCode == 4 ? "Windows did not keep all of the new settings. Something else on this PC may control them." : "The settings were not changed (code " + p.ExitCode + ").";
            }
        }
        catch (Win32Exception ex)
        {
            return ex.NativeErrorCode == 1223 ? "The settings were not changed, because that was not allowed." : "The settings were not changed: " + ex.Message;
        }
    }
}

// ---------------------------------------------------------------------- signing in when the PC starts
// Done by Microsoft's own tool Autologon, which asks for the password itself. XBwake only says how things stand,
// opens the tool's page, and starts the tool if it is in the Downloads folder and really signed by Microsoft.
static class AutoSignIn
{
    public const string Page = "https://learn.microsoft.com/sysinternals/downloads/autologon";
    const string Key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    static Guid downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B"), embedded = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileInfoW { public int Size; public string Path; public IntPtr File, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    struct TrustData { public int Size; public IntPtr Policy, Sip; public int Ui, Revocation, Choice; public IntPtr File; public int Action; public IntPtr State, Url; public int Flags, Context; public IntPtr Settings; }
    [DllImport("wintrust.dll")]
    static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);

    static string Read(string name) { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key)) return k == null ? null : Convert.ToString(k.GetValue(name)); }

    public static string State { get { return Describe(Read("AutoAdminLogon"), Read("DefaultUserName")); } }

    public static string Describe(string on, string who)
    {
        return on == "1" ? "Automatic sign-in at startup is on" + (string.IsNullOrEmpty(who) ? "." : " for " + who + ".") : "Automatic sign-in at startup is not set up. An account without a password may be signed in by Windows anyway.";
    }

    // Whether the file is unchanged since Microsoft signed it
    public static bool Microsofts(string file)
    {
        var f = new FileInfoW { Path = file };
        f.Size = Marshal.SizeOf(f);
        IntPtr p = Marshal.AllocHGlobal(f.Size);
        Marshal.StructureToPtr(f, p, false);
        try
        {
            var d = new TrustData { Ui = 2, Choice = 1, File = p, Flags = 0x1000 };     // no windows, one file, nothing fetched from the internet
            d.Size = Marshal.SizeOf(d);
            if (WinVerifyTrust(new IntPtr(-1), ref embedded, ref d) != 0) return false;
            string who = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file).Subject;
            return who.Contains("O=Microsoft Corporation,");
        }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
        finally { Marshal.DestroyStructure(p, typeof(FileInfoW)); Marshal.FreeHGlobal(p); }
    }

    // The tool in a folder or the folders directly in it, or null. The 64-bit one first.
    public static string Find(string folder)
    {
        if (folder == null || !Directory.Exists(folder)) return null;
        var places = new List<string> { folder };
        try { places.AddRange(Directory.GetDirectories(folder, "*autologon*")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        foreach (string name in new[] { "Autologon64.exe", "Autologon.exe" })
            foreach (string place in places)
                if (File.Exists(Path.Combine(place, name))) return Path.Combine(place, name);
        return null;
    }

    static string Downloads
    {
        get
        {
            IntPtr p;
            if (SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out p) != 0) return null;
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }
    }

    public static void Open(IWin32Window owner)
    {
        string tool = Find(Downloads);
        bool safe = tool != null && Microsofts(tool);
        string text = "With automatic sign-in, anyone who switches this PC on gets into your account, your games and your files. Windows keeps the password on this PC, encrypted, but any administrator can read it.\n\nIt is set up with Autologon, a free tool by Microsoft. You type your account password into that tool (not a PIN). XBwake never sees it. Disable in the same tool switches it off again.\n\n";
        if (tool != null && !safe) text += "There is a file with that name in your Downloads folder, but Windows can't confirm that it is Microsoft's, so XBwake won't start it:\n" + tool + "\n\n";
        text += safe ? "Open Autologon now?\n" + tool : "Open Microsoft's page for it? Download Autologon there, extract the ZIP in your Downloads folder and come back here.";
        if (MessageBox.Show(owner, text, "XBwake", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { using (Process.Start(new ProcessStartInfo(safe ? tool : Page) { UseShellExecute = true })) { } }
        catch (Win32Exception ex) { if (ex.NativeErrorCode != 1223) MessageBox.Show(owner, "It could not be opened: " + ex.Message, "XBwake"); }
    }
}

// ---------------------------------------------------------------------- the window
class SettingsWindow : Form
{
    // Sizes for a normal screen, enlarged with the text: covers both screen scaling and larger text
    static int Px(int size) { return (int)(size * Math.Max(1f, SystemFonts.MessageBoxFont.Height / 16f)); }

    readonly ComboBox home = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(300) };
    readonly CheckBox atStart = new CheckBox { Text = "Start in full screen mode when I sign in", AutoSize = true };
    readonly CheckBox handy = new CheckBox { Text = "Allow other home apps than XBOX", AutoSize = true };
    readonly Label restart = Note("Restart the PC after saving this. After that you can choose the home app here.");
    readonly CheckBox wake = new CheckBox { Text = "Ask for my PIN or password after the PC wakes", AutoSize = true };
    readonly CheckBox screen = new CheckBox { Text = "Show the lock screen picture before signing in", AutoSize = true };
    readonly Label warning = Note("Anyone who can reach this PC or its controller can use it and your accounts after it wakes."), admin = Note("Windows will ask for an administrator when you save."), auto = Note("");
    readonly Button save = new Button { Text = "Save", AutoSize = true };
    bool wakeNow, screenNow, handyNow, loading;

    static Label Note(string text) { return new Label { Text = text, AutoSize = true, MaximumSize = new Size(Px(440), 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 3, 3, Px(6)) }; }

    static LinkLabel Link(string text, string page)
    {
        var l = new LinkLabel { Text = text, AutoSize = true, Margin = new Padding(3, 3, 3, 3) };
        l.LinkClicked += delegate { try { Process.Start(page); } catch (Exception ex) { MessageBox.Show("Windows could not open that page: " + ex.Message, "XBwake"); } };
        return l;
    }

    static GroupBox Group(string title, params Control[] rows)
    {
        var f = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Padding = new Padding(Px(6)) };
        f.Controls.AddRange(rows);
        var g = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(Px(470), 0), Margin = new Padding(3, 3, 3, 10) };
        g.Controls.Add(f);
        return g;
    }

    public SettingsWindow()
    {
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.None;
        Text = "XBwake settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(Px(10));

        bool available = FullScreen.Available;
        home.Enabled = atStart.Enabled = available;
        var close = new Button { Text = "Close", AutoSize = true };
        close.Click += delegate { Close(); };
        save.Click += delegate { Save(); };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { close, save });

        auto.Text = AutoSignIn.State;
        var setUp = new LinkLabel { Text = "Set up or switch off automatic sign-in at startup...", AutoSize = true };
        setUp.LinkClicked += delegate { AutoSignIn.Open(this); };
        Activated += delegate { auto.Text = AutoSignIn.State; };        // back from the tool

        var all = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        var other = new LinkLabel { Text = "It still doesn't appear...", AutoSize = true, Visible = !available };
        other.LinkClicked += delegate { Unlock.Open(this); };
        all.Controls.Add(Group("Full screen mode",
            new Label { Text = "Home app", AutoSize = true }, home, atStart, handy,
            Note(Handheld.On && !Handheld.Ours ? "Already allowed on this PC, but not by XBwake, so it can't be changed here." : "Makes Windows treat this PC as a gaming handheld. Games may notice, and a Windows update may undo it."), restart,
            Note(available ? "Used the next time full screen mode starts. Only apps made to be a home app are listed." : Unlock.Here),
            available ? Link("Open Windows' full screen settings", "ms-settings:gaming-fullscreen") : Link("Open Windows Update", Unlock.Update), other));
        all.Controls.Add(Group("Signing in", wake, warning, screen,
            Note("When hidden, it still shows for a moment while the PC starts, so that you can type your PIN with the controller. Hiding it may not work on every edition of Windows."),
            auto, setUp,
            Link("Add, change or remove a PIN in Windows", "ms-settings:signinoptions")));
        all.Controls.Add(admin);
        all.Controls.Add(buttons);
        Controls.Add(all);
        AcceptButton = save;
        CancelButton = close;

        EventHandler changed = delegate { if (!loading) Follow(); };
        home.SelectedIndexChanged += changed;
        atStart.CheckedChanged += changed;
        handy.CheckedChanged += changed;
        wake.CheckedChanged += changed;
        screen.CheckedChanged += changed;
        ReadAll();
    }

    void ReadAll()
    {
        loading = true;
        try
        {
            home.Items.Clear();
            string now = FullScreen.Home;
            foreach (HomeApp a in FullScreen.Apps())
            {
                home.Items.Add(a);
                if (string.Equals(a.Id, now, StringComparison.OrdinalIgnoreCase)) home.SelectedItem = a;
            }
            // Not added to Windows yet: that happens when it is chosen and saved
            bool added = false;
            foreach (HomeApp a in home.Items) added |= SteamHome.IsOurs(a.Id);
            if (!added && SteamHome.Offered) home.Items.Add(new HomeApp { Id = "", Name = SteamHome.Title });
            atStart.Checked = FullScreen.AtStart;
            handy.Checked = handyNow = Handheld.On;
            handy.Enabled = FullScreen.Available && (!handyNow || Handheld.Ours);
            wake.Checked = wakeNow = SignIn.AfterWaking;
            screen.Checked = screenNow = SignIn.LockScreen;
        }
        finally { loading = false; }
        Follow();
    }

    string Chosen { get { var a = home.SelectedItem as HomeApp; return a == null ? null : a.Id; } }
    bool HomeChanged { get { return Chosen != null && !string.Equals(Chosen, FullScreen.Home, StringComparison.OrdinalIgnoreCase); } }
    bool AdminChanged { get { return wake.Checked != wakeNow || screen.Checked != screenNow || handy.Checked != handyNow; } }

    public bool Untouched { get { return !save.Enabled; } }

    // The Save button and the warning follow what is chosen
    void Follow()
    {
        save.Enabled = HomeChanged || atStart.Checked != FullScreen.AtStart || AdminChanged;
        warning.ForeColor = Color.FromArgb(170, 80, 0);
        warning.Visible = !wake.Checked;
        restart.Visible = handy.Checked != handyNow;
        admin.Visible = AdminChanged;
    }

    // Adds the Steam home app to Windows. Returns its id, or null if it was not added.
    string AddSteam()
    {
        if (!SteamHome.DeveloperMode)
        {
            if (MessageBox.Show(this, "Windows only accepts XBwake's Steam home app while its Developer Mode is on. That mode lets apps be installed that nobody has checked or signed, so it makes this PC a little less protected.\n\nIf that is fine for you, switch Developer Mode on in Windows' settings and then save here again. Open that page now?", "XBwake", MessageBoxButtons.YesNo) == DialogResult.Yes)
                Process.Start("ms-settings:developers");
            return null;
        }
        if (MessageBox.Show(this, "XBwake now adds a small app to Windows, for your account only. Windows starts it as the home of full screen mode, and it opens Steam's Big Picture. Uninstalling XBwake removes it.\n\nAdd it?", "XBwake", MessageBoxButtons.YesNo) != DialogResult.Yes) return null;
        UseWaitCursor = true;
        string trouble;
        try { trouble = SteamHome.Register(); }
        catch (IOException ex) { trouble = ex.Message; }
        catch (UnauthorizedAccessException ex) { trouble = ex.Message; }
        finally { UseWaitCursor = false; }
        if (trouble == null)
            foreach (HomeApp a in FullScreen.Apps()) if (SteamHome.IsOurs(a.Id)) return a.Id;
        MessageBox.Show(this, "Windows did not accept the Steam home app" + (trouble == null ? "." : ": " + trouble), "XBwake");
        return null;
    }

    void Save()
    {
        string trouble = null;
        try
        {
            string id = HomeChanged ? Chosen : null;
            bool allow = handy.Checked && !handyNow, forbid = !handy.Checked && handyNow, start = atStart.Checked;
            bool homeSaved = forbid;
            // XBOX first: Windows must not be left with a home app that it no longer takes
            if (forbid) { id = null; if (FullScreen.Home != Handheld.Xbox) FullScreen.Save(Handheld.Xbox, start); }
            if (AdminChanged)
            {
                Enabled = false;
                trouble = SignIn.Change(wake.Checked != wakeNow ? wake.Checked : (bool?)null, screen.Checked != screenNow ? screen.Checked : (bool?)null, allow || forbid ? allow : (bool?)null);
                Enabled = true;
            }
            // Windows only takes another home app after a restart, so there is no point in trying now
            if (allow) { id = null; if (trouble == null) trouble = "Saved. Now restart the PC. After that, open these settings again and choose the home app."; }
            else if (forbid && trouble == null) trouble = "Saved. XBOX is the home app again. Restart the PC to finish.";
            if (id == "") id = AddSteam();
            // Before the home app, because Windows looks at it when that changes
            if (id != null) XboxButton.Follow(SteamHome.IsOurs(id));
            if ((id != null || start != FullScreen.AtStart) && !FullScreen.Save(id, start))
                trouble = "Windows did not accept this home app and kept the old one.\n\n" + (Handheld.On ? "If you haven't restarted the PC since you allowed other home apps, do that first and try again." : "On most PCs it only takes XBOX. Tick \"" + handy.Text + "\", save, restart the PC and choose the home app again.");
            else if (id != null && trouble == null) trouble = "Saved. Your new home app opens the next time full screen mode starts." + (SteamHome.IsOurs(id) ? "\n\nThe Xbox button is now for Steam in full screen mode, and no longer opens Game Bar there. Restart the PC to finish." : "");
            homeSaved |= id != null && string.Equals(FullScreen.Home, id, StringComparison.OrdinalIgnoreCase);
            if (homeSaved)
            {
                Enabled = false;
                string steam = SteamGuide.Offer(this, SteamHome.IsOurs(FullScreen.Home));
                if (steam != "") trouble = (trouble == null ? "" : trouble + "\n\n") + steam;
            }
        }
        catch (Exception ex) { trouble = "Not everything was saved: " + ex.Message; }
        try { XboxButton.Follow(); }           // also when Windows refused the home app
        catch (Exception ex) { if (trouble == null) trouble = "The Xbox button could not be changed: " + ex.Message; }
        Enabled = true;
        Activate();
        ReadAll();
        if (trouble != null) MessageBox.Show(this, trouble, "XBwake");
    }
}

// ---------------------------------------------------------------------- self-tests
// Uses a scratch key of its own and changes no setting of the PC
static class ConsoleChecks
{
    const string Scratch = @"Software\XBwakeSelfTest";

    public static void Run(Action<string, bool> Is)
    {
        try
        {
            using (RegistryKey t = Registry.CurrentUser.CreateSubKey(Scratch + @"\t"))
            using (RegistryKey n = Registry.CurrentUser.CreateSubKey(Scratch + @"\n"))
            {
                Remembered.Set(t, n, "a", 1, RegistryValueKind.DWord);
                Remembered.Set(t, n, "a", 0, RegistryValueKind.DWord);
                Is("settings: changed twice", (int)t.GetValue("a") == 0);
                Remembered.Restore(t, n, "a");
                Is("settings: a value that didn't exist is gone again", t.GetValue("a") == null && n.ValueCount == 0);

                t.SetValue("b", "old");
                Remembered.Set(t, n, "b", "new", RegistryValueKind.String);
                Remembered.Set(t, n, "b", "newer", RegistryValueKind.String);
                Remembered.Restore(t, n, "b");
                Is("settings: the first value comes back", (string)t.GetValue("b") == "old");

                Remembered.Set(t, n, "b", "new", RegistryValueKind.String);
                t.SetValue("b", "someone else's");
                Remembered.Restore(t, n, "b");
                Is("settings: someone else's change is left alone", (string)t.GetValue("b") == "someone else's" && n.ValueCount == 0);

                Remembered.Set(t, n, "b", "new", RegistryValueKind.String);
                t.SetValue("b", "theirs");
                Remembered.Set(t, n, "b", "new", RegistryValueKind.String);
                Remembered.Restore(t, n, "b");
                Is("settings: goes back to someone else's later value", (string)t.GetValue("b") == "theirs");

                t.SetValue("c", 1, RegistryValueKind.DWord);
                Remembered.Set(t, n, "c", 1, RegistryValueKind.DWord);
                Is("settings: nothing noted when nothing changes", n.ValueCount == 0);

                XboxButton.Follow(t, n, true);
                bool steam = (int)t.GetValue(XboxButton.Name) == 1;
                XboxButton.Follow(t, n, false);
                Is("Xbox button: for Steam, and back again", steam && t.GetValue(XboxButton.Name) == null && n.ValueCount == 0);
                XboxButton.Follow(t, n, true);
                t.SetValue(XboxButton.Name, 0, RegistryValueKind.DWord);
                XboxButton.Follow(t, n, true);
                XboxButton.Follow(t, n, false);
                Is("Xbox button: someone else's choice is left alone", (int)t.GetValue(XboxButton.Name) == 0 && n.ValueCount == 0);
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(Scratch, false); }

        const string cap = "<uap4:CustomCapability Name=\"Microsoft.appCategory.gamingHome_8wekyb3d8bbwe\" />";
        const string ext = "<uap3:AppExtension Name=\"windows.gamingApp\" Id=\"x\" />";
        Is("home app: found", FullScreen.HomeAppIn("<Application Executable=\"a.exe\" Id=\"One\"><b/></Application>\n<Application Id=\"Two\" Executable=\"b.exe\">" + ext + "</Application>" + cap) == "Two");
        Is("home app: needs the capability", FullScreen.HomeAppIn("<Application Id=\"Two\">" + ext + "</Application>") == null);
        Is("home app: ordinary app", FullScreen.HomeAppIn("<Application Id=\"App\"></Application>") == null);
        Is("home app: package family", FullScreen.Family("Some.App_1.2.3.4_x64__abc123") == "Some.App_abc123");

        using (RegistryKey t = Registry.CurrentUser.CreateSubKey(Scratch + @"\h"))
        using (RegistryKey n = Registry.CurrentUser.CreateSubKey(Scratch + @"\i"))
            try
            {
                Handheld.Set(t, n, true);
                bool on = (int)t.GetValue(Handheld.Name) == 46;
                Handheld.Set(t, n, false);
                Is("handheld: on, and gone again", on && t.ValueCount == 0 && n.ValueCount == 0);
                t.SetValue(Handheld.Name, 3, RegistryValueKind.DWord);
                Handheld.Set(t, n, true); Handheld.Set(t, n, false);
                Is("handheld: an earlier value comes back", (int)t.GetValue(Handheld.Name) == 3 && n.ValueCount == 0);
                t.SetValue(Handheld.Name, 46, RegistryValueKind.DWord);
                Handheld.Set(t, n, true); Handheld.Set(t, n, false);
                Is("handheld: a real one stays one", (int)t.GetValue(Handheld.Name) == 46 && n.ValueCount == 0);
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(Scratch, false); }

        bool? w, l, h; bool r;
        Is("sign-in: handheld", SignIn.Parse(new[] { "handheld=on" }, out w, out l, out h, out r) && h == true && w == null && l == null && !r);
        Is("sign-in: both", SignIn.Parse(new[] { "wake=off", "lock=on" }, out w, out l, out h, out r) && w == false && l == true && !r);
        Is("sign-in: one", SignIn.Parse(new[] { "lock=off" }, out w, out l, out h, out r) && w == null && l == false);
        Is("sign-in: restore", SignIn.Parse(new[] { "restore" }, out w, out l, out h, out r) && r);
        Is("sign-in: nothing", !SignIn.Parse(new string[0], out w, out l, out h, out r));
        Is("sign-in: anything else is refused", !SignIn.Parse(new[] { "wake=off", "x" }, out w, out l, out h, out r) && !SignIn.Parse(new[] { "restore", "wake=off" }, out w, out l, out h, out r));
        uint b, o;
        Is("sign-in: note", SignIn.Note("1 0", out b, out o) && b == 1 && o == 0 && !SignIn.Note(null, out b, out o) && !SignIn.Note("1", out b, out o));
        SteamHome.Checks(Is);
        LockChecks.Run(Is);
        SteamGuide.Checks(Is);

        Is("unlock help: what is too old", Unlock.TooOld(22631, 9999) && Unlock.TooOld(26100, 8327) && Unlock.TooOld(26200, 1) && !Unlock.TooOld(26100, 8328) && !Unlock.TooOld(26200, 9000) && !Unlock.TooOld(26300, 1));
        Is("unlock help: Windows 10", Unlock.Advice(19045, 1).Contains("part of Windows 11"));
        Is("unlock help: old, new and unknown", Unlock.Advice(26200, 1).Contains("(26200.1) is too old") && Unlock.Advice(26200, 9000).Contains("new enough") && Unlock.Advice(0, 0).EndsWith("Windows Update."));

        Is("automatic sign-in: described", AutoSignIn.Describe("1", "Pat").EndsWith("is on for Pat.") && AutoSignIn.Describe("1", null).EndsWith("is on.") && AutoSignIn.Describe("0", "Pat").Contains("not set up") && AutoSignIn.Describe(null, null).Contains("not set up"));
        string dir = Path.Combine(Path.GetTempPath(), "XBwake check " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "AutoLogon"));
        try
        {
            Is("automatic sign-in: tool not there", AutoSignIn.Find(dir) == null && AutoSignIn.Find(null) == null);
            string real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), copy = Path.Combine(dir, @"AutoLogon\Autologon.exe");
            File.Copy(real, copy);
            Is("automatic sign-in: tool found in its folder", AutoSignIn.Find(dir) == copy);
            Is("automatic sign-in: a file signed by Microsoft is taken", AutoSignIn.Microsofts(copy));
            using (var f = new FileStream(copy, FileMode.Open)) { f.Position = f.Length / 2; int x = f.ReadByte(); f.Position--; f.WriteByte((byte)(x ^ 1)); }
            Is("automatic sign-in: a changed file is refused", !AutoSignIn.Microsofts(copy));
            Is("automatic sign-in: an unsigned file is refused", !AutoSignIn.Microsofts(Application.ExecutablePath));
        }
        finally { Directory.Delete(dir, true); }
        bool now = SignIn.AfterWaking;
        Log.Write("this PC: full screen mode " + (FullScreen.Available ? "available" : "not available") + ", " + FullScreen.Apps().Count + " home app(s), starts in it: " + FullScreen.AtStart + ", asks after waking: " + now + ", lock screen: " + SignIn.LockScreen + ", handheld: " + Handheld.On);
        using (var f = new SettingsWindow()) Is("settings window opens with nothing to save", f.Untouched);
        FullScreen.Pretend = false;
        try { using (var f = new SettingsWindow()) Is("settings window opens on a PC without full screen mode", f.Untouched); }
        finally { FullScreen.Pretend = null; }
    }
}
