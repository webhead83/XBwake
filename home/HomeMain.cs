// SPDX-License-Identifier: GPL-2.0-or-later
// XBwakeHome.exe, the app that Windows starts as the home of full screen mode. See src\SteamHome.cs.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// The shared code logs through this name. Here it is one small file per user, started over when it gets long.
static class Log
{
    static readonly string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XBwake");
    public static void Write(string s)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var f = new FileInfo(Path.Combine(dir, "steam-home.log"));
            if (f.Exists && f.Length > 100000) f.Delete();
            File.AppendAllText(f.FullName, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff  ") + s + "\r\n");
        }
        catch (IOException) { }                     // two copies at once: not worth failing for
        catch (UnauthorizedAccessException) { }
    }
}

static class FullScreen { public static string HomeAppIn(string s) { return null; } }

static class HomeMain
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main()
    {
        SetProcessDPIAware();
        if (SteamHome.Exe == null)
        {
            Log.Write("Steam not found");
            MessageBox.Show("Steam was not found on this PC. Install it, or choose another home app in XBwake's settings.", "XBwake");
            return 1;
        }
        bool first;
        using (var one = new Mutex(true, @"Local\XBwakeSteamHome", out first))
        // Windows keeps its welcome screen up until the home app has a window, so there is one that can't be seen
        using (var f = new Form { FormBorderStyle = FormBorderStyle.None, WindowState = FormWindowState.Maximized, Opacity = 0.01, BackColor = Color.Black, ShowInTaskbar = false, Text = SteamHome.Title })
        using (var t = new System.Windows.Forms.Timer { Interval = 100 })
        {
            var steps = new SteamSteps();
            Stopwatch w = Stopwatch.StartNew();
            double front = -1;
            int result = 1;
            Log.Write("home, Steam running: " + SteamHome.Running + (first ? "" : ", another copy is busy"));
            t.Tick += delegate
            {
                try
                {
                    IntPtr h = SteamHome.BigPicture();
                    SteamSteps.Do d = steps.Next(w.Elapsed.TotalSeconds, SteamHome.Running, h != IntPtr.Zero, first);
                    if (d == SteamSteps.Do.Start || d == SteamSteps.Do.Switch) { Log.Write(d == SteamSteps.Do.Start ? "starting Steam" : "asking Steam for Big Picture"); SteamHome.Ask(d == SteamSteps.Do.Switch); }
                    if (d == SteamSteps.Do.Focus)
                    {
                        if (front < 0) front = w.Elapsed.TotalSeconds;
                        bool done = SteamHome.Front(h);
                        if (!done && w.Elapsed.TotalSeconds - front < 3) return;
                        Log.Write("Big Picture is " + (done ? "in front" : "open, but Windows didn't put it in front") + " after " + w.Elapsed.TotalSeconds.ToString("0.0") + " s");
                        result = 0;
                        f.Close();
                    }
                    if (d == SteamSteps.Do.GiveUp) { Log.Write("Big Picture didn't open. Steam may be waiting for a sign-in or an update."); f.Close(); }
                }
                catch (Exception ex) { t.Stop(); Log.Write("ERROR: " + ex.Message); f.Close(); }
            };
            f.Shown += delegate { t.Start(); };
            Application.Run(f);
            if (first) one.ReleaseMutex();
            return result;
        }
    }
}
