using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// Test fixture for the overlay's game-target resolver and close/freeze paths.
// Roles: launcher (forks game), game (window or spawns a window child), windowchild, other.
static class Fixture
{
    private static string role = "";
    private static string logFile = "";
    private static readonly object logLock = new object();
    private static System.Threading.Timer heartbeatTimer;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0) return 2;
        role = args[0].ToLowerInvariant();
        var opts = Parse(args, 1);
        logFile = Opt(opts, "log", "");
        StartHeartbeat(Opt(opts, "heartbeat", ""));
        Log("started");

        if (role == "launcher") return RunLauncher(opts);
        if (role == "game" || role == "windowchild") return RunGame(opts);
        if (role == "other") return RunOther(opts);
        Log("unknown role");
        return 2;
    }

    private static Dictionary<string, string> Parse(string[] args, int start)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = start; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) continue;
            string key = args[i].Substring(2);
            string val = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "1";
            d[key] = val;
        }
        return d;
    }

    private static string Opt(Dictionary<string, string> o, string key, string fallback)
    {
        string v;
        return o.TryGetValue(key, out v) ? v : fallback;
    }

    private static bool Has(Dictionary<string, string> o, string key) { return o.ContainsKey(key); }

    private static int IntOpt(Dictionary<string, string> o, string key, int fallback)
    {
        int n;
        return int.TryParse(Opt(o, key, ""), out n) ? n : fallback;
    }

    private static string Q(string s)
    {
        return "\"" + (s ?? "").Replace("\"", "\\\"") + "\"";
    }

    private static void Log(string message)
    {
        if (string.IsNullOrEmpty(logFile)) return;
        try
        {
            lock (logLock)
            {
                File.AppendAllText(logFile, DateTime.UtcNow.Ticks + " " + role + " pid=" + Process.GetCurrentProcess().Id + " " + message + "\r\n");
            }
        }
        catch (Exception) { }
    }

    private static void StartHeartbeat(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        heartbeatTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                byte[] bytes = Encoding.ASCII.GetBytes(DateTime.UtcNow.Ticks.ToString());
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    fs.Write(bytes, 0, bytes.Length);
            }
            catch (Exception) { }
        }, null, 0, 100);
    }

    private static void WriteCloseMarker(string path, string what)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            lock (logLock)
            {
                File.AppendAllText(path, DateTime.UtcNow.Ticks + " " + role + " pid=" + Process.GetCurrentProcess().Id + " " + what + "\r\n");
            }
        }
        catch (Exception) { }
    }

    private static void SpawnGame(Dictionary<string, string> opts, string game)
    {
        if (string.IsNullOrEmpty(game)) return;
        var args = new StringBuilder("game");
        args.Append(" --heartbeat ").Append(Q(Opt(opts, "game-heartbeat", "")));
        args.Append(" --log ").Append(Q(Opt(opts, "game-log", "")));
        args.Append(" --close-marker ").Append(Q(Opt(opts, "game-close-marker", "")));
        args.Append(" --window ").Append(Q(Opt(opts, "game-window", "fullscreen")));
        args.Append(" --title ").Append(Q(Opt(opts, "game-title", "Fixture Game")));
        if (Has(opts, "game-stubborn")) args.Append(" --stubborn");
        if (Has(opts, "game-spawn-window-child")) args.Append(" --spawn-window-child");
        if (Has(opts, "game-wait-child")) args.Append(" --wait-child");
        var psi = new ProcessStartInfo(game, args.ToString())
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(game)
        };
        Process child = Process.Start(psi);
        Log("spawned " + child.Id);
    }

    private static int RunLauncher(Dictionary<string, string> opts)
    {
        int delay = IntOpt(opts, "spawn-delay-ms", 0);
        int stay = IntOpt(opts, "stay-ms", 0);
        string window = Opt(opts, "window", "none");
        string game = Opt(opts, "game", "");

        if (stay <= 0)
        {
            if (delay > 0) Thread.Sleep(delay);
            SpawnGame(opts, game);
            return 0;
        }
        if (window == "none")
        {
            if (delay > 0) Thread.Sleep(delay);
            SpawnGame(opts, game);
            Thread.Sleep(stay);
            return 0;
        }

        var form = new Form
        {
            Text = Opt(opts, "title", "Fixture Launcher"),
            StartPosition = FormStartPosition.Manual,
            Location = new Point(40, 40),
            Size = new Size(360, 220),
            ShowInTaskbar = true
        };
        if (window == "shown") form.Show();
        else { IntPtr h = form.Handle; }   // creates the window, but it stays hidden
        Application.DoEvents();

        bool spawned = false;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < stay)
        {
            Application.DoEvents();
            if (!spawned && sw.ElapsedMilliseconds >= delay)
            {
                spawned = true;
                SpawnGame(opts, game);
            }
            Thread.Sleep(20);
        }
        if (!spawned) SpawnGame(opts, game);
        try { form.Close(); } catch (Exception) { }
        try { form.Dispose(); } catch (Exception) { }
        return 0;
    }

    private static Form MakeGameWindow(Dictionary<string, string> opts, string defaultTitle)
    {
        bool stubborn = Has(opts, "stubborn");
        string closeMarker = Opt(opts, "close-marker", "");
        string window = Opt(opts, "window", "fullscreen");
        bool fullscreen = window == "fullscreen";
        var form = new Form
        {
            Text = Opt(opts, "title", defaultTitle),
            StartPosition = FormStartPosition.Manual
        };
        if (fullscreen)
        {
            form.FormBorderStyle = FormBorderStyle.None;
            form.Bounds = Screen.PrimaryScreen.Bounds;
        }
        else
        {
            form.FormBorderStyle = FormBorderStyle.FixedSingle;
            form.Location = new Point(90, 90);
            form.Size = new Size(430, 300);
        }
        form.Shown += (s, e) =>
        {
            try
            {
                form.Activate();
                form.BringToFront();
                SetForegroundWindow(form.Handle);
            }
            catch (Exception) { }
        };
        form.FormClosing += (s, e) =>
        {
            if (stubborn)
            {
                e.Cancel = true;
                WriteCloseMarker(closeMarker, "ignored");
                return;
            }
            WriteCloseMarker(closeMarker, "wm_close");
        };
        return form;
    }

    private static int RunGame(Dictionary<string, string> opts)
    {
        string title = Opt(opts, "title", role == "windowchild" ? "Fixture Window Child" : "Fixture Game");
        if (role == "game" && Has(opts, "spawn-window-child"))
        {
            string hb = Opt(opts, "heartbeat", "");
            string log = Opt(opts, "log", "");
            string cm = Opt(opts, "close-marker", "");
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            var args = new StringBuilder("windowchild");
            args.Append(" --heartbeat ").Append(Q(hb + ".child"));
            args.Append(" --log ").Append(Q(log + ".child"));
            args.Append(" --close-marker ").Append(Q(cm + ".child"));
            args.Append(" --window fullscreen --title ").Append(Q(title + " child"));
            if (Has(opts, "stubborn")) args.Append(" --stubborn");
            var psi = new ProcessStartInfo(exe, args.ToString())
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)
            };
            Process child = Process.Start(psi);
            Log("spawned " + child.Id);
            if (Has(opts, "wait-child"))
            {
                var t = new Thread(() =>
                {
                    try
                    {
                        child.WaitForExit();
                        Log("child exited");
                        Environment.Exit(0);
                    }
                    catch (Exception ex) { Log("wait child failed: " + ex.Message); }
                });
                t.IsBackground = true;
                t.Start();
            }
        }
        if (Opt(opts, "window", "fullscreen") == "none")
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        var form = MakeGameWindow(opts, title);
        Application.Run(form);
        return 0;
    }

    private static int RunOther(Dictionary<string, string> opts)
    {
        var form = new Form
        {
            Text = Opt(opts, "title", "Fixture Other"),
            StartPosition = FormStartPosition.Manual,
            Location = new Point(140, 140),
            Size = new Size(360, 240)
        };
        form.Shown += (s, e) =>
        {
            try
            {
                form.Activate();
                form.BringToFront();
                SetForegroundWindow(form.Handle);
            }
            catch (Exception) { }
        };
        Application.Run(form);
        return 0;
    }
}
