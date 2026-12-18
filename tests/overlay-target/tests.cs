using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Playnite.SDK.Models;

static class Tests
{
    private static string workDir, fixturePath;
    private static Assembly helper;
    private static Type runningType, freezeType, nativeType;
    private static MethodInfo addMethod, removeMethod, resolveMethod, targetOfMethod, freezeMethod, unfreezeMethod, initMethod, closeGracefullyMethod;
    private static FieldInfo frozenPidsField, frozenNamesField;
    private static readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;
    private static int passed, failed;
    private static readonly List<string> failures = new List<string>();

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private sealed class Scenario : IDisposable
    {
        public string Dir, LauncherDir, GameDir, LauncherExe, GameExe;
        public string LauncherLog, LauncherHb, GameLog, GameHb, GameClose;
        public Process Launcher;
        public uint LauncherPid, GamePid, ChildPid, WindowOwnerPid;
        public IntPtr LauncherWindow, GameWindow;
        public Game Game;
        public Guid GameId;
        public bool RunningAdded;
        public readonly List<uint> Pids = new List<uint>();
        public Process Other;
        public uint OtherPid;

        public void Dispose()
        {
            try { unfreezeMethod.Invoke(null, null); } catch (Exception) { }
            if (RunningAdded) { try { removeMethod.Invoke(null, new object[] { GameId }); } catch (Exception) { } }
            KillPid(OtherPid);
            KillPid(ChildPid);
            KillPid(GamePid);
            KillPid(LauncherPid);
            if (Launcher != null) { try { Launcher.Dispose(); } catch (Exception) { } }
            if (Other != null) { try { Other.Dispose(); } catch (Exception) { } }
        }
    }

    private static int Main(string[] args)
    {
        workDir = args.Length > 0 ? args[0] : AppDomain.CurrentDomain.BaseDirectory;
        fixturePath = Path.Combine(workDir, "OverlayFixture.exe");
        try { LoadHelper(); }
        catch (Exception ex)
        {
            Console.WriteLine("LOAD FAILED: " + ex);
            return 2;
        }

        Run("Resolve_GameForeground_OverLauncher_StaysAliveShown", Test_GameForeground_OverLauncherShown);
        Run("Resolve_LauncherHiddenWindow_StillChoosesGame", Test_LauncherHiddenWindow);
        Run("Resolve_LauncherExitsAfterFork_StillFindsGame", Test_LauncherExitsAfterFork);
        Run("Resolve_GrandchildWindow_TargetsGameRootNotLauncher", Test_GrandchildWindowTarget);
        Run("Resolve_UnrelatedForegroundKeepsGame", Test_UnrelatedForeground);
        Run("Resolve_BeforeGameWindow_FallsBackToLauncherThenSwitches", Test_LauncherFallbackThenGame);
        Run("Resolve_WindowedGame_StillRecognized", Test_WindowedGame);
        Run("Freeze_TargetsGameNotLauncher_AndResumes", Test_FreezeGameNotLauncher);
        Run("Freeze_RecoveryNote_ResumesGame", Test_FreezeRecoveryNote);
        Run("Freeze_EmulatorsOnly_SkipsGenericGame", Test_FreezeEmulatorsOnlySkips);
        Run("Freeze_EmulatorsOnly_FreezesEmulatorNamedGame", Test_FreezeEmulatorNamed);
        Run("Close_Graceful_ClosesGameKeepsLauncher", Test_CloseGraceful);
        Run("Close_Stubborn_ForcesGameAfterTimeout_KeepsLauncher", Test_CloseStubborn);
        Run("Close_Graceful_TreeClosesGameAndChild", Test_CloseGracefulTree);
        Run("Close_Stubborn_TreeForcesGameAndChild", Test_CloseStubbornTree);

        Console.WriteLine();
        Console.WriteLine("SUMMARY: passed=" + passed + " failed=" + failed);
        foreach (string f in failures) Console.WriteLine("FAIL: " + f);
        return failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        Console.Write(name + " ... ");
        try
        {
            test();
            passed++;
            Console.WriteLine("PASS");
        }
        catch (Exception ex)
        {
            failed++;
            failures.Add(name + ": " + ex.Message);
            Console.WriteLine("FAIL (" + ex.Message + ")");
        }
        finally
        {
            try { ResetFreezeState(); } catch (Exception) { }
        }
    }

    private static void LoadHelper()
    {
        helper = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KippixHelper.dll"));
        runningType = helper.GetType("KippixHelper.Running", true);
        freezeType = helper.GetType("KippixOverlay.GameFreeze", true);
        nativeType = helper.GetType("KippixOverlay.Native", true);
        const BindingFlags pub = BindingFlags.Public | BindingFlags.Static;
        addMethod = runningType.GetMethod("Add", pub);
        removeMethod = runningType.GetMethod("Remove", pub);
        resolveMethod = runningType.GetMethod("ResolveWindow", pub);
        targetOfMethod = runningType.GetMethod("TargetOf", pub);
        freezeMethod = freezeType.GetMethods(pub).First(m => m.Name == "Freeze" && m.GetParameters().Length == 6);
        unfreezeMethod = freezeType.GetMethod("Unfreeze", pub, null, Type.EmptyTypes, null);
        initMethod = freezeType.GetMethod("Init", pub);
        closeGracefullyMethod = nativeType.GetMethods(pub).First(m => m.Name == "CloseGracefully" && m.GetParameters().Length == 3 && m.GetParameters()[0].ParameterType != typeof(uint));
        frozenPidsField = freezeType.GetField("frozenPids", BindingFlags.NonPublic | BindingFlags.Static);
        frozenNamesField = freezeType.GetField("frozenNames", BindingFlags.NonPublic | BindingFlags.Static);
        if (addMethod == null || removeMethod == null || resolveMethod == null || targetOfMethod == null || freezeMethod == null || unfreezeMethod == null || initMethod == null || closeGracefullyMethod == null)
            throw new Exception("A helper method wasn't found");
    }

    private static Scenario StartScenario(string name, string launcherWindow, int launcherStayMs, int spawnDelayMs, string gameWindow, string gameExeName, bool stubborn, bool spawnChild, bool waitChild, bool waitForGame, bool addRunning)
    {
        var s = new Scenario();
        s.Dir = Path.Combine(workDir, "cases", name + "_" + DateTime.UtcNow.Ticks);
        s.LauncherDir = Path.Combine(s.Dir, "launcher");
        s.GameDir = Path.Combine(s.Dir, "game");
        Directory.CreateDirectory(s.LauncherDir);
        Directory.CreateDirectory(s.GameDir);
        s.LauncherExe = Path.Combine(s.LauncherDir, "OverlayFixture.exe");
        s.GameExe = Path.Combine(s.GameDir, gameExeName);
        File.Copy(fixturePath, s.LauncherExe, true);
        File.Copy(fixturePath, s.GameExe, true);
        s.LauncherLog = Path.Combine(s.Dir, "launcher.log");
        s.LauncherHb = Path.Combine(s.Dir, "launcher.hb");
        s.GameLog = Path.Combine(s.Dir, "game.log");
        s.GameHb = Path.Combine(s.Dir, "game.hb");
        s.GameClose = Path.Combine(s.Dir, "game.close");

        string args = "launcher --log " + Q(s.LauncherLog) + " --heartbeat " + Q(s.LauncherHb)
            + " --window " + launcherWindow + " --stay-ms " + launcherStayMs + " --title \"Fixture Launcher\"";
        if (spawnDelayMs > 0) args += " --spawn-delay-ms " + spawnDelayMs;
        args += " --game " + Q(s.GameExe);
        args += " --game-log " + Q(s.GameLog) + " --game-heartbeat " + Q(s.GameHb) + " --game-close-marker " + Q(s.GameClose)
            + " --game-window " + gameWindow + " --game-title \"Fixture Game\"";
        if (stubborn) args += " --game-stubborn";
        if (spawnChild) args += " --game-spawn-window-child";
        if (waitChild) args += " --game-wait-child";

        s.Launcher = StartFixture(s.LauncherExe, args);
        s.LauncherPid = (uint)s.Launcher.Id;
        s.Pids.Add(s.LauncherPid);
        WaitForFileText(s.LauncherLog, "started", 5000);
        if (launcherWindow == "shown" || launcherWindow == "hidden") s.LauncherWindow = WaitForWindow(s.LauncherPid, launcherWindow == "shown", 5000);
        if (addRunning) AddRunning(s);
        if (waitForGame)
        {
            WaitForGame(s, spawnChild, gameWindow);
        }
        return s;
    }

    private static Scenario StartScenario(string name, string launcherWindow, string gameWindow)
    {
        return StartScenario(name, launcherWindow, 30000, 0, gameWindow, "OverlayFixture.exe", false, false, false, true, true);
    }

    private static void AddRunning(Scenario s)
    {
        s.Game = new Game("Fixture Game");
        s.Game.Id = Guid.NewGuid();
        s.GameId = s.Game.Id;
        s.Game.InstallDirectory = s.LauncherDir;   // deliberately the launcher folder, not the game's
        addMethod.Invoke(null, new object[] { s.Game, (int)s.LauncherPid, s.LauncherDir });
        s.RunningAdded = true;
    }

    private static void WaitForGame(Scenario s, bool spawnChild, string gameWindow)
    {
        int game = WaitForSpawnedPid(s.LauncherLog, 7000);
        s.GamePid = (uint)game;
        s.Pids.Add(s.GamePid);
        if (spawnChild)
        {
            WaitForFileText(s.GameLog, "started", 7000);
            int child = WaitForSpawnedPid(s.GameLog, 7000);
            s.ChildPid = (uint)child;
            s.Pids.Add(s.ChildPid);
            s.WindowOwnerPid = s.ChildPid;
        }
        else
        {
            s.WindowOwnerPid = s.GamePid;
        }
        if (gameWindow != "none" || spawnChild)
        {
            s.GameWindow = WaitForWindow(s.WindowOwnerPid, 8000);
            ForceForeground(s.GameWindow);
            Thread.Sleep(300);
        }
    }

    private static void Test_GameForeground_OverLauncherShown()
    {
        var s = StartScenario("Resolve_GameForeground_OverLauncher_StaysAliveShown", "shown", "fullscreen");
        try
        {
            IntPtr foreground = GetForegroundWindow();
            IntPtr h = Resolve(s, foreground);
            Check(h == s.GameWindow, "resolved game window, got 0x" + h.ToString("X") + " expected 0x" + s.GameWindow.ToString("X"));
            object target = Target(s, h);
            Check(TargetUint(target, "WindowPid") == s.GamePid, "window pid is game, got " + TargetUint(target, "WindowPid"));
            Check(TargetUint(target, "RootPid") == s.GamePid, "root is game not launcher, got " + TargetUint(target, "RootPid"));
            List<uint> pids = TargetPids(target);
            Check(pids.Contains(s.GamePid), "pids contain game");
            Check(!pids.Contains(s.LauncherPid), "pids exclude launcher");
            Check(IsAlive(s.LauncherPid), "launcher still alive");

            // Even if the launcher's own window is brought to the front, the game window wins.
            if (s.LauncherWindow != IntPtr.Zero)
            {
                ForceForeground(s.LauncherWindow);
                IntPtr h2 = Resolve(s, GetForegroundWindow());
                Check(h2 == s.GameWindow, "resolver keeps game when launcher window is in front");
            }
        }
        finally { s.Dispose(); }
    }

    private static void Test_LauncherHiddenWindow()
    {
        var s = StartScenario("Resolve_LauncherHiddenWindow", "hidden", 30000, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            IntPtr h = Resolve(s, GetForegroundWindow());
            Check(h == s.GameWindow, "resolved game window with hidden launcher, got 0x" + h.ToString("X"));
            Check(TargetUint(Target(s, h), "WindowPid") == s.GamePid, "window pid is game");
            Check(IsAlive(s.LauncherPid), "launcher still alive");
        }
        finally { s.Dispose(); }
    }

    private static void Test_LauncherExitsAfterFork()
    {
        var s = StartScenario("Resolve_LauncherExits", "none", 0, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            Check(WaitDead(s.LauncherPid, 5000), "launcher exited");
            IntPtr h = Resolve(s, GetForegroundWindow());
            Check(h == s.GameWindow, "resolved game after launcher exited, got 0x" + h.ToString("X"));
            Check(TargetUint(Target(s, h), "WindowPid") == s.GamePid, "window pid is game");
            Check(TargetUint(Target(s, h), "RootPid") == s.GamePid, "root is game");
        }
        finally { s.Dispose(); }
    }

    private static void Test_GrandchildWindowTarget()
    {
        var s = StartScenario("Resolve_Grandchild", "shown", 30000, 0, "none", "OverlayFixture.exe", false, true, true, true, true);
        try
        {
            Check(s.ChildPid != 0 && s.GamePid != 0, "game and child started");
            IntPtr h = Resolve(s, GetForegroundWindow());
            Check(h == s.GameWindow, "resolved grandchild window, got 0x" + h.ToString("X"));
            object target = Target(s, h);
            Check(TargetUint(target, "WindowPid") == s.ChildPid, "window pid is grandchild");
            Check(TargetUint(target, "RootPid") == s.GamePid, "root is game, not launcher or just child: " + TargetUint(target, "RootPid"));
            List<uint> pids = TargetPids(target);
            Check(pids.Contains(s.GamePid) && pids.Contains(s.ChildPid), "pids include game and child");
            Check(!pids.Contains(s.LauncherPid), "pids exclude launcher");
        }
        finally { s.Dispose(); }
    }

    private static void Test_UnrelatedForeground()
    {
        var s = StartScenario("Resolve_Unrelated", "shown", 30000, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        Process other = null;
        try
        {
            IntPtr first = Resolve(s, GetForegroundWindow());
            Check(first == s.GameWindow, "initial game resolved");
            string otherLog = Path.Combine(s.Dir, "other.log");
            other = StartFixture(s.LauncherExe, "other --log " + Q(otherLog));
            s.Other = other;
            s.OtherPid = (uint)other.Id;
            s.Pids.Add(s.OtherPid);
            WaitForFileText(otherLog, "started", 5000);
            IntPtr otherWin = WaitForWindow(s.OtherPid, 5000);
            ForceForeground(otherWin);
            IntPtr fg = GetForegroundWindow();
            Check(GetWindowProcessId(fg) == s.OtherPid, "unrelated fixture really is in front");
            IntPtr h = Resolve(s, fg);
            Check(h == s.GameWindow, "resolver keeps the game, not unrelated foreground");
        }
        finally
        {
            s.Dispose();
        }
    }

    private static void Test_LauncherFallbackThenGame()
    {
        var s = StartScenario("Resolve_LauncherFallback", "shown", 30000, 4000, "fullscreen", "OverlayFixture.exe", false, false, false, false, true);
        try
        {
            Check(s.LauncherWindow != IntPtr.Zero, "launcher has a window");
            ForceForeground(s.LauncherWindow);
            IntPtr h = Resolve(s, GetForegroundWindow());
            Check(h == s.LauncherWindow, "falls back to launcher before the game window exists (got 0x" + h.ToString("X") + " expected 0x" + s.LauncherWindow.ToString("X") + ", fg 0x" + GetForegroundWindow().ToString("X") + ")");
            object t = Target(s, h);
            Check(TargetBool(t, "LauncherFallback"), "marks launcher fallback");
            Check(TargetUint(t, "RootPid") == s.LauncherPid, "root is launcher while falling back");

            WaitForGame(s, false, "fullscreen");
            Check(IsAlive(s.LauncherPid), "launcher stayed alive");
            IntPtr h2 = Resolve(s, GetForegroundWindow());
            Check(h2 == s.GameWindow, "switches to the game window once it is up");
            object t2 = Target(s, h2);
            Check(!TargetBool(t2, "LauncherFallback"), "not launcher fallback once game is up");
            Check(TargetUint(t2, "RootPid") == s.GamePid, "root is game once it is up");
        }
        finally { s.Dispose(); }
    }

    private static void Test_WindowedGame()
    {
        var s = StartScenario("Resolve_Windowed", "shown", 30000, 0, "windowed", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            IntPtr h = Resolve(s, GetForegroundWindow());
            Check(h == s.GameWindow, "resolved windowed game window");
            Check(TargetUint(Target(s, h), "WindowPid") == s.GamePid, "window pid is game");
        }
        finally { s.Dispose(); }
    }

    private static void Test_FreezeGameNotLauncher()
    {
        var s = StartScenario("Freeze_GameNotLauncher", "shown", 30000, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            InitFreeze(s.Dir);
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            uint[] pids = TargetPids(target).ToArray();
            WaitHeartbeatMoving(s.GameHb);
            WaitHeartbeatMoving(s.LauncherHb);
            InvokeFreeze(2, s.Game, pids, TargetUint(target, "RootPid"));
            Thread.Sleep(350);
            Check(HeartbeatStops(s.GameHb, 500), "game heartbeat stopped while frozen");
            Check(HeartbeatMoves(s.LauncherHb, 500), "launcher heartbeat keeps moving");
            string notePath = Path.Combine(s.Dir, "frozen-game.txt");
            Check(File.Exists(notePath), "frozen-game.txt written");
            List<uint> notePids = ParsePids(File.ReadAllText(notePath));
            Check(notePids.Contains(s.GamePid), "note has game pid");
            Check(!notePids.Contains(s.LauncherPid), "note excludes launcher pid");
            InvokeUnfreeze();
            Check(WaitHeartbeatMoves(s.GameHb, 1500), "game heartbeat resumes after unfreeze");
            Check(!File.Exists(notePath), "note removed after unfreeze");
        }
        finally { s.Dispose(); }
    }

    private static void Test_FreezeRecoveryNote()
    {
        var s = StartScenario("Freeze_Recovery", "shown", 30000, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            InitFreeze(s.Dir);
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            uint[] pids = TargetPids(target).ToArray();
            WaitHeartbeatMoving(s.GameHb);
            InvokeFreeze(2, s.Game, pids, TargetUint(target, "RootPid"));
            Thread.Sleep(350);
            Check(HeartbeatStops(s.GameHb, 450), "game frozen before simulated restart");
            // Simulate a fresh process: forget the in-memory frozen set without resuming, then Init reads the note.
            frozenPidsField.SetValue(null, Activator.CreateInstance(frozenPidsField.FieldType));
            frozenNamesField.SetValue(null, "");
            InitFreeze(s.Dir);
            Check(WaitHeartbeatMoves(s.GameHb, 1800), "note recovered and game resumed");
            Check(!File.Exists(Path.Combine(s.Dir, "frozen-game.txt")), "note removed after recovery");
        }
        finally { s.Dispose(); }
    }

    private static void Test_FreezeEmulatorsOnlySkips()
    {
        var s = StartScenario("Freeze_EmuSkip", "shown", 30000, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            InitFreeze(s.Dir);
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            WaitHeartbeatMoving(s.GameHb);
            InvokeFreeze(1, s.Game, TargetPids(target).ToArray(), TargetUint(target, "RootPid"));
            Thread.Sleep(350);
            Check(HeartbeatMoves(s.GameHb, 500), "generic game not frozen in Emulators only mode");
            Check(!File.Exists(Path.Combine(s.Dir, "frozen-game.txt")), "no frozen note in Emulators only mode");
        }
        finally { s.Dispose(); }
    }

    private static void Test_FreezeEmulatorNamed()
    {
        var s = StartScenario("Freeze_EmuNamed", "shown", 30000, 0, "fullscreen", "dolphin-fixture.exe", false, false, false, true, true);
        try
        {
            InitFreeze(s.Dir);
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            WaitHeartbeatMoving(s.GameHb);
            InvokeFreeze(1, s.Game, TargetPids(target).ToArray(), TargetUint(target, "RootPid"));
            Thread.Sleep(350);
            Check(HeartbeatStops(s.GameHb, 450), "emulator-named game frozen in Emulators only mode");
            InvokeUnfreeze();
            Check(WaitHeartbeatMoves(s.GameHb, 1500), "emulator-named game resumes");
        }
        finally { s.Dispose(); }
    }

    private static void Test_CloseGraceful()
    {
        var s = StartScenario("Close_Graceful", "shown", 30000, 0, "fullscreen", "OverlayFixture.exe", false, false, false, true, true);
        try
        {
            WaitHeartbeatMoving(s.GameHb);
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            uint[] pids = TargetPids(target).ToArray();
            bool? gentle = CloseAndWait(pids, 5000, 7000);
            Check(gentle.HasValue, "close callback fired");
            Check(gentle.Value, "game closed gracefully");
            Check(WaitDead(s.GamePid, 1500), "game exited");
            Check(IsAlive(s.LauncherPid), "launcher stays alive");
            string close = TryRead(s.GameClose);
            Check(close.Contains("wm_close"), "game received WM_CLOSE");
            Check(!File.Exists(s.LauncherHb) || HeartbeatMoves(s.LauncherHb, 400), "launcher heartbeat still moving");
        }
        finally { s.Dispose(); }
    }

    private static void Test_CloseStubborn()
    {
        var s = StartScenario("Close_Stubborn", "shown", 30000, 0, "fullscreen", "OverlayFixture.exe", true, false, false, true, true);
        try
        {
            WaitHeartbeatMoving(s.GameHb);
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            uint[] pids = TargetPids(target).ToArray();
            bool? gentle = CloseAndWait(pids, 1000, 5000);
            Check(gentle.HasValue, "close callback fired");
            Check(!gentle.Value, "stubborn game reported as forced");
            Check(WaitDead(s.GamePid, 2000), "stubborn game force killed");
            Check(IsAlive(s.LauncherPid), "launcher stays alive after forced close");
            string close = TryRead(s.GameClose);
            Check(close.Contains("ignored"), "game ignored WM_CLOSE before being forced");
        }
        finally { s.Dispose(); }
    }

    private static void Test_CloseGracefulTree()
    {
        var s = StartScenario("Close_GracefulTree", "shown", 30000, 0, "none", "OverlayFixture.exe", false, true, true, true, true);
        try
        {
            WaitHeartbeatMoving(s.GameHb);
            WaitHeartbeatMoving(s.GameHb + ".child");
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            uint[] pids = TargetPids(target).ToArray();
            Check(pids.Contains(s.GamePid) && pids.Contains(s.ChildPid), "target tree includes game and child");
            bool? gentle = CloseAndWait(pids, 5000, 8000);
            Check(gentle.HasValue && gentle.Value, "tree closed gracefully");
            Check(WaitDead(s.ChildPid, 1500), "window child exited");
            Check(WaitDead(s.GamePid, 1500), "game exited after child");
            Check(IsAlive(s.LauncherPid), "launcher stays alive");
            Check(TryRead(s.GameClose + ".child").Contains("wm_close"), "child got WM_CLOSE");
        }
        finally { s.Dispose(); }
    }

    private static void Test_CloseStubbornTree()
    {
        var s = StartScenario("Close_StubbornTree", "shown", 30000, 0, "none", "OverlayFixture.exe", true, true, true, true, true);
        try
        {
            WaitHeartbeatMoving(s.GameHb);
            WaitHeartbeatMoving(s.GameHb + ".child");
            IntPtr h = Resolve(s, GetForegroundWindow());
            object target = Target(s, h);
            uint[] pids = TargetPids(target).ToArray();
            bool? gentle = CloseAndWait(pids, 1000, 6000);
            Check(gentle.HasValue && !gentle.Value, "stubborn tree reported as forced");
            Check(WaitDead(s.ChildPid, 2500), "window child force killed");
            Check(WaitDead(s.GamePid, 2500), "game force killed");
            Check(IsAlive(s.LauncherPid), "launcher stays alive");
        }
        finally { s.Dispose(); }
    }

    // ---------------- reflection helpers ----------------

    private static IntPtr Resolve(Scenario s, IntPtr foreground)
    {
        object entry = runningType.GetMethod("Get", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { s.GameId });
        if (entry == null) throw new Exception("Running entry not found");
        return (IntPtr)resolveMethod.Invoke(null, new object[] { entry, foreground });
    }

    private static object Target(Scenario s, IntPtr window)
    {
        object entry = runningType.GetMethod("Get", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { s.GameId });
        return targetOfMethod.Invoke(null, new object[] { entry, window });
    }

    private static uint TargetUint(object target, string field)
    {
        return (uint)target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);
    }

    private static bool TargetBool(object target, string field)
    {
        return (bool)target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);
    }

    private static List<uint> TargetPids(object target)
    {
        return (List<uint>)target.GetType().GetField("Pids", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);
    }

    private static void InitFreeze(string dir)
    {
        initMethod.Invoke(null, new object[] { dir });
    }

    private static void InvokeFreeze(int mode, Game game, uint[] pids, uint primary)
    {
        freezeMethod.Invoke(null, new object[] { mode, game, pids, primary, ownPid, "test" });
    }

    private static void InvokeUnfreeze()
    {
        unfreezeMethod.Invoke(null, null);
    }

    private static void ResetFreezeState()
    {
        if (frozenPidsField != null) frozenPidsField.SetValue(null, Activator.CreateInstance(frozenPidsField.FieldType));
        if (frozenNamesField != null) frozenNamesField.SetValue(null, "");
    }

    private static bool? CloseAndWait(uint[] pids, int waitMs, int timeoutMs)
    {
        bool? result = null;
        var ev = new ManualResetEvent(false);
        Action<bool> callback = gentle => { result = gentle; ev.Set(); };
        closeGracefullyMethod.Invoke(null, new object[] { pids, waitMs, callback });
        if (!ev.WaitOne(timeoutMs)) return null;
        return result;
    }

    // ---------------- fixture/process helpers ----------------

    private static List<uint> ParsePids(string text)
    {
        var list = new List<uint>();
        foreach (string part in (text ?? "").Split(new[] { ',', ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            uint p;
            if (uint.TryParse(part, out p)) list.Add(p);
        }
        return list;
    }

    private static string Q(string s) { return "\"" + (s ?? "").Replace("\"", "\\\"") + "\""; }

    private static Process StartFixture(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)
        };
        return Process.Start(psi);
    }

    private static void KillPid(uint pid)
    {
        if (pid == 0 || pid == ownPid) return;
        try
        {
            var p = Process.Start(new ProcessStartInfo("taskkill", "/PID " + pid + " /T /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p != null) { p.WaitForExit(3000); p.Dispose(); }
        }
        catch (Exception) { }
    }

    private static bool IsAlive(uint pid)
    {
        if (pid == 0) return false;
        try { using (var p = Process.GetProcessById((int)pid)) return !p.HasExited; }
        catch (Exception) { return false; }
    }

    private static bool WaitDead(uint pid, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!IsAlive(pid)) return true;
            Thread.Sleep(50);
        }
        return !IsAlive(pid);
    }

    private static string TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
                return sr.ReadToEnd();
        }
        catch (Exception) { return ""; }
    }

    private static void WaitForFileText(string path, string needle, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (TryRead(path).Contains(needle)) return;
            Thread.Sleep(50);
        }
        throw new Exception("Timed out waiting for '" + needle + "' in " + path + " (content: " + TryRead(path) + ")");
    }

    private static int WaitForSpawnedPid(string log, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            string text = TryRead(log);
            Match m = Regex.Match(text, @"spawned (\d+)");
            if (m.Success) return int.Parse(m.Groups[1].Value);
            Thread.Sleep(50);
        }
        throw new Exception("Timed out waiting for spawned pid in " + log + " (content: " + TryRead(log) + ")");
    }

    private static IntPtr FindWindow(uint pid, bool requireVisible)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            try
            {
                if (requireVisible && !IsWindowVisible(h)) return true;
                uint p;
                GetWindowThreadProcessId(h, out p);
                if (p != pid) return true;
                if (GetWindowTextLength(h) == 0) return true;
                found = h;
                return false;
            }
            catch (Exception) { return true; }
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr WaitForWindow(uint pid, int timeoutMs)
    {
        return WaitForWindow(pid, true, timeoutMs);
    }

    private static IntPtr WaitForWindow(uint pid, bool requireVisible, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            IntPtr h = FindWindow(pid, requireVisible);
            if (h != IntPtr.Zero) return h;
            Thread.Sleep(50);
        }
        throw new Exception("Timed out waiting for " + (requireVisible ? "visible " : "") + "window of process " + pid);
    }

    private static uint GetWindowProcessId(IntPtr h)
    {
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        return pid;
    }

    private static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
        uint dummy;
        IntPtr fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out dummy);
        uint cur = GetCurrentThreadId();
        bool attached = false;
        if (fgThread != 0 && fgThread != cur) attached = AttachThreadInput(cur, fgThread, true);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        if (attached) AttachThreadInput(cur, fgThread, false);
        if (GetForegroundWindow() != hwnd)
        {
            keybd_event(0xE8, 0, 0, UIntPtr.Zero);
            keybd_event(0xE8, 0, 2, UIntPtr.Zero);
            SetForegroundWindow(hwnd);
        }
        if (GetForegroundWindow() != hwnd)
        {
            keybd_event(0x12, 0, 1, UIntPtr.Zero);
            keybd_event(0x12, 0, 3, UIntPtr.Zero);
            SetForegroundWindow(hwnd);
        }
        Thread.Sleep(250);
    }

    private static long ReadHeartbeat(string path)
    {
        for (int i = 0; i < 80; i++)
        {
            try
            {
                string s = TryRead(path).Trim();
                long v;
                if (long.TryParse(s, out v)) return v;
            }
            catch (Exception) { }
            Thread.Sleep(25);
        }
        return 0;
    }

    private static void WaitHeartbeatMoving(string path)
    {
        long a = ReadHeartbeat(path);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000)
        {
            long b = ReadHeartbeat(path);
            if (a > 0 && b > a) return;
            Thread.Sleep(75);
        }
        throw new Exception("Heartbeat never started moving: " + path);
    }

    private static bool HeartbeatMoves(string path, int ms)
    {
        long a = ReadHeartbeat(path);
        Thread.Sleep(ms);
        long b = ReadHeartbeat(path);
        return a > 0 && b > a;
    }

    private static bool WaitHeartbeatMoves(string path, int timeoutMs)
    {
        long a = ReadHeartbeat(path);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            long b = ReadHeartbeat(path);
            if (a > 0 && b > a) return true;
            Thread.Sleep(75);
        }
        return false;
    }

    private static bool HeartbeatStops(string path, int ms)
    {
        Thread.Sleep(150);
        long a = ReadHeartbeat(path);
        Thread.Sleep(ms);
        long b = ReadHeartbeat(path);
        return a > 0 && b == a;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
