// SPDX-License-Identifier: GPL-2.0-or-later
// Steam's own setting "Guide button focuses Steam". Without it Steam ignores the Xbox button.
//
// Steam has no official way to change it from outside. It is a line in a settings file per Steam account,
// which Steam reads when it starts and writes while it runs. So: only while Steam is closed, only with the
// user's permission, only that one line, and only if the file looks exactly as expected. Everything else in
// it stays as it is, byte for byte, and a copy of the old file is kept.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class SteamGuide
{
    const string Root = "UserLocalConfigStore", Line = "Controller_CheckGuideButton", Notes = @"Software\XBwake\SteamGuide";
    // One character per byte, so that nothing else in the file can change
    static readonly Encoding Bytes = Encoding.GetEncoding(28591);

    // ------------------------------------------------------------------ the text
    class Found
    {
        public int From, To;        // the value between its quotes, or where a new line would go
        public int LineFrom, LineTo;
        public string Value;        // null: the setting isn't there
    }

    // Null if the text isn't what we know: one block with that name, in balance, with the setting at most once in it
    static Found Look(string t)
    {
        int depth = 0, i = 0;
        string key = null;
        Found f = null;
        bool closed = false;
        while (i < t.Length)
        {
            char c = t[i];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { i++; continue; }
            if (closed) return null;
            if (c == '"')
            {
                int from = ++i;
                while (i < t.Length && t[i] != '"') i += t[i] == '\\' ? 2 : 1;
                if (i >= t.Length) return null;
                string s = t.Substring(from, i - from);
                if (key == null)
                {
                    key = s;
                    if (depth == 0 && s != Root) return null;
                }
                else
                {
                    if (depth == 0) return null;
                    if (depth == 1 && key.Equals(Line, StringComparison.OrdinalIgnoreCase))
                    {
                        if (f != null) return null;
                        int start = t.LastIndexOf('\n', from) + 1, end = t.IndexOf('\n', i);
                        if (end < 0 || t.Substring(start, end - start).Trim() != "\"" + key + "\"\t\t\"" + s + "\"") return null;
                        f = new Found { From = from, To = i, Value = s, LineFrom = start, LineTo = end + 1 };
                    }
                    key = null;
                }
                i++;
            }
            else if (c == '{') { if (key == null) return null; key = null; depth++; i++; }
            else if (c == '}')
            {
                if (key != null || depth == 0) return null;
                if (--depth == 0)
                {
                    closed = true;
                    int start = t.LastIndexOf('\n', i) + 1;
                    if (f == null && t.Substring(start, i - start).Length > 0) return null;      // the last brace stands on a line of its own
                    f = f ?? new Found { From = start, To = start };
                }
                i++;
            }
            else return null;
        }
        return closed ? f : null;
    }

    // The value in the text, "" if it isn't there. Null: not a file we know.
    public static string Value(string text)
    {
        Found f = Look(text);
        return f == null ? null : f.Value ?? "";
    }

    // The text with that value, "" to take the line out. Null: not a file we know.
    public static string With(string text, string value)
    {
        Found f = Look(text);
        if (f == null) return null;
        if (f.Value == null)
        {
            if (value == "") return text;
            string end = text.Contains("\r\n") ? "\r\n" : "\n";
            return text.Insert(f.From, "\t\"" + Line + "\"\t\t\"" + value + "\"" + end);
        }
        if (value == "") return text.Remove(f.LineFrom, f.LineTo - f.LineFrom);
        return text.Substring(0, f.From) + value + text.Substring(f.To);
    }

    // ------------------------------------------------------------------ the files
    // One for each Steam account that was used on this PC. The key is the account's number.
    static Dictionary<string, string> Files(string steam)
    {
        var l = new Dictionary<string, string>();
        string users = Path.Combine(steam, "userdata");
        if (!Directory.Exists(users)) return l;
        foreach (string d in Directory.GetDirectories(users))
        {
            string f = Path.Combine(d, @"config\localconfig.vdf");
            if (File.Exists(f)) l[Path.GetFileName(d)] = f;
        }
        return l;
    }

    static string Read(string file) { return Bytes.GetString(File.ReadAllBytes(file)); }

    static void Write(string file, string text, string copies, string account)
    {
        Directory.CreateDirectory(copies);
        string temp = file + ".xbwake";
        File.WriteAllBytes(temp, Bytes.GetBytes(text));
        try { File.Copy(file, Path.Combine(copies, account + ".vdf"), true); File.Replace(temp, file, null); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public class Result { public int Changed, Already, Unknown; }

    // Switches it on, and notes per account what was there. steamRuns is asked again before every change.
    public static Result On(string steam, string copies, RegistryKey notes, Func<bool> steamRuns)
    {
        var r = new Result();
        foreach (KeyValuePair<string, string> f in Files(steam))
        {
            string t = Read(f.Value), was = Value(t);
            if (was == null) { r.Unknown++; continue; }
            if (was == "1") { r.Already++; continue; }
            if (steamRuns()) throw new IOException("Steam is running.");
            string old = notes.GetValue(f.Key) as string;
            notes.SetValue(f.Key, was);         // first, so that a crash in between can still be undone
            try { Write(f.Value, With(t, "1"), copies, f.Key); }
            catch { if (old == null) notes.DeleteValue(f.Key, false); else notes.SetValue(f.Key, old); throw; }
            r.Changed++;
        }
        return r;
    }

    // Puts it back where XBwake changed it, unless it was changed again since
    public static void Back(string steam, string copies, RegistryKey notes, Func<bool> steamRuns)
    {
        Dictionary<string, string> files = Files(steam);
        foreach (string account in notes.GetValueNames())
        {
            string file;
            if (files.TryGetValue(account, out file))
            {
                string t = Read(file);
                if (Value(t) == "1")
                {
                    if (steamRuns()) throw new IOException("Steam is running.");
                    Write(file, With(t, notes.GetValue(account) as string ?? ""), copies, account);
                }
            }
            notes.DeleteValue(account, false);
        }
    }

    // ------------------------------------------------------------------ this PC
    static string Steam { get { return SteamHome.Exe == null ? null : Path.GetDirectoryName(SteamHome.Exe); } }
    static string Copies { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"XBwake\steam-backup"); } }

    // Of any user: the files are shared
    static bool Runs() { Process[] p = Process.GetProcessesByName("steam"); foreach (Process x in p) x.Dispose(); return p.Length > 0; }

    static bool Noted { get { using (RegistryKey n = Registry.CurrentUser.OpenSubKey(Notes)) return n != null && n.ValueCount > 0; } }

    // Whether the setting is on for every account. Null: at least one file can't be read by us, or there is none.
    static bool? State()
    {
        if (Steam == null) return null;
        Dictionary<string, string> files = Files(Steam);
        bool on = true;
        foreach (string f in files.Values)
        {
            string v = Value(Read(f));
            if (v == null) return null;
            on &= v == "1";
        }
        return files.Count == 0 ? (bool?)null : on;
    }

    static bool Close(Form owner)
    {
        if (!Runs()) return true;
        using (Process.Start(new ProcessStartInfo(SteamHome.Exe, "-shutdown") { UseShellExecute = false })) { }
        Stopwatch w = Stopwatch.StartNew();
        while (Runs() && w.Elapsed.TotalSeconds < 40) { Application.DoEvents(); Thread.Sleep(100); }
        if (Runs()) return false;
        Thread.Sleep(500);
        return true;
    }

    const string ByHand = "Turn on \"Guide button focuses Steam\" in Steam's controller settings, or the Xbox button won't open Steam.";

    // After saving in the settings window. Returns what to tell the user, or "".
    public static string Offer(Form owner, bool steamIsHome)
    {
        if (steamIsHome ? State() == true : !Noted) return "";
        if (steamIsHome && State() == null) return ByHand;
        if (Steam == null) return "";
        bool runs = Runs();
        string ask = steamIsHome
            ? "For the Xbox button to open Steam, Steam's setting \"Guide button focuses Steam\" has to be on. XBwake can switch it on for you, for the Steam accounts used on this PC.\n\nSteam has no official way to do this, so XBwake changes that one line in Steam's settings file. It keeps a copy of the file, and puts the setting back when you choose another home app or uninstall XBwake."
            : "XBwake switched on Steam's setting \"Guide button focuses Steam\". Put it back to what it was?";
        if (runs) ask += "\n\nSteam has to be closed for this. XBwake closes it and opens it again. If a game is running, save and close it first.";
        if (steamIsHome) ask += "\n\nSwitch it on now?";
        if (MessageBox.Show(owner, ask, "XBwake", MessageBoxButtons.YesNo) != DialogResult.Yes) return steamIsHome ? ByHand : "";
        try
        {
            owner.UseWaitCursor = true;
            if (!Close(owner)) return "Steam didn't close, so its setting was not changed. " + (steamIsHome ? ByHand : "Close Steam and choose the home app again, or change it in Steam.");
            using (RegistryKey n = Registry.CurrentUser.CreateSubKey(Notes))
                if (steamIsHome)
                {
                    Result r = On(Steam, Copies, n, Runs);
                    return r.Unknown > 0 ? ByHand : "Steam's \"Guide button focuses Steam\" is on.";
                }
                else { Back(Steam, Copies, n, Runs); return "Steam's guide button setting is back to what it was."; }
        }
        catch (Exception ex) { return "Steam's setting could not be changed: " + ex.Message + (steamIsHome ? " " + ByHand : ""); }
        finally
        {
            owner.UseWaitCursor = false;
            if (runs && !Runs()) try { using (Process.Start(new ProcessStartInfo(SteamHome.Exe) { UseShellExecute = false })) { } } catch (Exception) { }
        }
    }

    // For the uninstaller: 0 done or nothing to do, 3 Steam is running, 1 failed
    public static int Restore()
    {
        try
        {
            if (!Noted || Steam == null) return 0;
            if (Runs()) return 3;
            using (RegistryKey n = Registry.CurrentUser.OpenSubKey(Notes, true)) Back(Steam, Copies, n, Runs);
            return 0;
        }
        catch (Exception) { return 1; }
    }

    // ------------------------------------------------------------------ self-tests, on files of their own
    public static void Checks(Action<string, bool> Is)
    {
        const string head = "\"UserLocalConfigStore\"\n{\n\t\"friends\"\n\t{\n\t\t\"name\"\t\t\"a \\\" } b\"\n\t\t\"Controller_CheckGuideButton\"\t\t\"7\"\n\t}\n", tail = "\t\"last\"\t\t\"x\"\n}\n";
        string off = head + "\t\"Controller_CheckGuideButton\"\t\t\"0\"\n" + tail, on = off.Replace("Button\"\t\t\"0\"", "Button\"\t\t\"1\""), none = head + tail;
        Is("Steam setting: read", Value(off) == "0" && Value(on) == "1" && Value(none) == "");
        Is("Steam setting: only its own value changes", With(off, "1") == on && With(on, "0") == off);
        string added = With(none, "1");
        Is("Steam setting: added at the end, and taken out again", added == head + "\t\"last\"\t\t\"x\"\n\t\"Controller_CheckGuideButton\"\t\t\"1\"\n}\n" && With(added, "") == none);
        bool refused = true;
        foreach (string bad in new[] { "", "{}", off.Substring(0, off.Length - 3), off + "\"more\"", off.Replace("UserLocal", "Other"), off.Replace(tail, "\t\"Controller_CheckGuideButton\"\t\t\"0\"\n" + tail), off.Replace("\"last\"", "last"), off + "}" }) refused &= Value(bad) == null && With(bad, "1") == null;
        Is("Steam setting: anything unexpected is refused", refused);

        const string scratch = @"Software\XBwakeSelfTest";
        string dir = Path.Combine(Path.GetTempPath(), "XBwake check " + Guid.NewGuid().ToString("N")), copies = Path.Combine(dir, "copies");
        try
        {
            string[] text = { off, on, none, "something else" };
            Func<int, string> file = i => Path.Combine(dir, @"userdata\" + (100 + i) + @"\config\localconfig.vdf");
            for (int i = 0; i < text.Length; i++) { Directory.CreateDirectory(Path.GetDirectoryName(file(i))); File.WriteAllBytes(file(i), Bytes.GetBytes(text[i].Replace("last", "l\u00e4\u0080st"))); }
            Func<int, string> now = i => Read(file(i)).Replace("l\u00e4\u0080st", "last");
            using (RegistryKey n = Registry.CurrentUser.CreateSubKey(scratch))
            {
                bool stopped = false;
                try { On(dir, copies, n, () => true); } catch (IOException) { stopped = true; }
                Is("Steam setting: nothing is touched while Steam runs", stopped && now(0) == off && n.ValueCount == 0);
                Result r = On(dir, copies, n, () => false);
                Is("Steam setting: switched on for every known account", r.Changed == 2 && r.Already == 1 && r.Unknown == 1 && now(0) == on && now(1) == on && now(2) == added && now(3) == text[3]);
                Is("Steam setting: copies are kept", Directory.GetFiles(copies).Length == 2 && Read(Path.Combine(copies, "100.vdf")).Replace("l\u00e4\u0080st", "last") == off && Directory.GetFiles(Path.GetDirectoryName(file(0))).Length == 1);
                Back(dir, copies, n, () => false);
                Is("Steam setting: put back where it was changed", now(0) == off && now(1) == on && now(2) == none && n.ValueCount == 0);
                On(dir, copies, n, () => false);
                File.WriteAllBytes(file(0), Bytes.GetBytes(off));
                Back(dir, copies, n, () => false);
                Is("Steam setting: the user's own change is left alone", Read(file(0)) == off && now(2) == none && n.ValueCount == 0);
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(scratch, false); if (Directory.Exists(dir)) Directory.Delete(dir, true); }

        // Only read here, never written
        if (Steam != null)
            foreach (string f in Files(Steam).Values)
            {
                string t = Read(f), v = Value(t);
                Is("Steam setting: this PC's own file is understood", v != null && With(With(t, "0"), v) == t && With(t, "0").Length <= t.Length + 40);
                Log.Write("this PC: guide button setting of a Steam account: " + (v == "1" ? "on" : v == "" ? "not set" : "off"));
            }
    }
}
