using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace KippixOverlay
{
    /// <summary>One held game: what's held, and how long for.</summary>
    internal class PausedGame
    {
        public Guid GameId;
        public string Name = "";
        /// <summary>The game's own process.</summary>
        public uint MainPid;
        /// <summary>Everything suspended with it (children first, the game itself last).</summary>
        public List<uint> Pids = new List<uint>();
        /// <summary>The game's program: the pid is only trusted while it's still this one.</summary>
        public string Exe = "";
        /// <summary>When the game was last suspended (MinValue between pauses: it's been going since).</summary>
        public DateTime PausedAt = DateTime.MinValue;
        /// <summary>Closed spans so far (the open one comes on top of this).</summary>
        public double PausedSec;
        /// <summary>
        /// Playnite is counting this game's play time (it started it in this run of Playnite), so held seconds are
        /// charged against it. A game found still held after a restart isn't owned: no one is counting it.
        /// </summary>
        public bool Owned;
    }

    /// <summary>
    /// (Suspend game) The overlay's Suspend game: the game's process tree is held the way Nyrna holds it (Windows' own
    /// suspend, on the game and everything it started), and stays that way - across the overlay closing, across
    /// Playnite closing and starting again (a note says which games are suspended; the suspension itself is the OS's,
    /// so nothing about it is redone). A suspended game's tile says SUSPENDED instead of the RUNNING pill, and every
    /// way back into it (the overlay's Resume game, Play on the tile or the game page, the Running now row) carries
    /// it on. Suspended seconds don't count as play time: the session display stands still while the game is held,
    /// and Playnite's own total is put right after the game stops (HelperPlugin.FinishStopped). In here the state
    /// words say held; the identifiers keep the pause family (IsPaused, PausedSec) from when this feature started
    /// out as "Pause game" - the menu and the pill say Suspend.
    /// </summary>
    internal static class GamePause
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly object gate = new object();
        private static readonly List<PausedGame> paused = new List<PausedGame>();
        /// <summary>The games Playnite started in this run of it (OnGameStarted): the ones whose play time it counts.</summary>
        private static readonly HashSet<Guid> sessionOwned = new HashSet<Guid>();
        private static string notePath;
        private static Timer watch;

        /// <summary>Raised (any thread) when a game is held or carried on, or found again at start-up: the theme's
        /// badge and its Running now row follow along (ThemeApi.InitHomeRows).</summary>
        public static event Action Changed;

        private static void RaiseChanged()
        {
            var h = Changed;
            if (h == null) return;
            try { h(); } catch (Exception) { }
        }

        public static bool IsPaused(Guid gameId)
        {
            lock (gate)
            {
                var e = paused.FirstOrDefault(x => x.GameId == gameId);
                return e != null && e.PausedAt != DateTime.MinValue;
            }
        }

        /// <summary>Is one of this game's processes held (so the overlay's own freeze keeps out of its way).</summary>
        public static bool IsPausedPid(uint pid)
        {
            if (pid == 0) return false;
            lock (gate) return paused.Any(x => x.PausedAt != DateTime.MinValue && (x.MainPid == pid || x.Pids.Contains(pid)));
        }

        /// <summary>The seconds the game has been held for so far (the open span included) - for the session display.</summary>
        public static double PausedSeconds(Guid gameId)
        {
            lock (gate)
            {
                var e = paused.FirstOrDefault(x => x.GameId == gameId);
                if (e == null) return 0;
                double sec = e.PausedSec;
                if (e.PausedAt != DateTime.MinValue) sec += Math.Max(0, (DateTime.Now - e.PausedAt).TotalSeconds);
                return sec;
            }
        }

        /// <summary>Playnite started this game (OnGameStarted): it counts the game's play time, so held seconds are charged against it.</summary>
        public static void MarkSession(Guid gameId)
        {
            if (gameId == Guid.Empty) return;
            lock (gate) sessionOwned.Add(gameId);
        }

        /// <summary>The game is gone from Playnite's side (OnGameStopped): its bookkeeping goes too (the seconds were
        /// already given back by <see cref="Finalize"/>). Safe any time.</summary>
        public static void Forget(Guid gameId)
        {
            if (gameId == Guid.Empty) return;
            lock (gate)
            {
                sessionOwned.Remove(gameId);
                if (paused.RemoveAll(x => x.GameId == gameId) == 0) return;
            }
            SaveNote();
        }

        /// <summary>
        /// From the game's stop path: the seconds the game was held for that Playnite counted, 0 when Playnite wasn't
        /// the one counting it (a held game found again after a restart). One-shot: a stop held back for a
        /// launcher's hand-over can't be charged twice.
        /// </summary>
        public static ulong Finalize(Guid gameId)
        {
            if (gameId == Guid.Empty) return 0;
            ulong sec = 0;
            string name = null;
            lock (gate)
            {
                sessionOwned.Remove(gameId);
                var e = paused.FirstOrDefault(x => x.GameId == gameId);
                if (e == null) return 0;
                if (e.PausedAt != DateTime.MinValue)
                {
                    e.PausedSec += Math.Max(0, (DateTime.Now - e.PausedAt).TotalSeconds);
                    e.PausedAt = DateTime.MinValue;
                }
                paused.Remove(e);
                if (e.Owned && e.PausedSec > 0) { sec = (ulong)Math.Round(e.PausedSec); name = e.Name; }
            }
            SaveNote();
            if (sec > 0) logger.Info("Kippix overlay: " + name + " was suspended for " + sec + " s: not counted as play time");
            return sec;
        }

        // =====================================================================
        // Holding and carrying on
        // =====================================================================

        [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr handle);
        [DllImport("ntdll.dll")] private static extern int NtResumeProcess(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        private const uint PROCESS_SUSPEND_RESUME = 0x0800;

        /// <summary>
        /// Holds the game (Nyrna's way): itself and everything it started. The overlay then closes and Playnite comes
        /// forward (the caller's doing), and the game's processes stay held whatever else happens, until something
        /// carries it on. When the overlay's own freeze already holds the game, its hold becomes the suspend's - the game
        /// isn't suspended again (a thread held twice over needs two resumes, and one would leave it frozen).
        /// </summary>
        public static bool Pause(Game game, uint pid, uint ownPid)
        {
            if (game == null || pid == 0 || pid == ownPid) return false;
            var held = new List<uint>();
            try
            {
                string exe = ProcessName(pid);
                if (string.IsNullOrEmpty(exe)) return false;
                string l = exe.ToLowerInvariant();
                if (l == "explorer" || l == "playnite.fullscreenapp" || l == "playnite.desktopapp" || l == "discord") return false;
                // (Suspend game) never take another held game's processes for this one's - the caller's window can be
                // a stale one from before (the held game's window never comes to the front, so it can linger there)
                lock (gate)
                {
                    var clash = paused.FirstOrDefault(x => x.PausedAt != DateTime.MinValue && x.Pids.Contains(pid));
                    if (clash != null)
                    {
                        logger.Warn("Kippix overlay: process " + pid + " is " + clash.Name + "'s, held already: not held again");
                        return false;
                    }
                }
                List<uint> pids = TreePids(pid);   // children first, the game last
                bool freezeHeld = GameFreeze.Holds(pid);   // (Freeze the game while the overlay is open: already held)
                bool all = true;
                for (int i = 0; i < pids.Count - 1; i++)
                {
                    // (a helper that won't be held - an anti-cheat, an elevated tool - doesn't stop the hold)
                    if (SuspendPid(pids[i])) held.Add(pids[i]);
                    else all = false;
                }
                if (!freezeHeld)
                {
                    if (!SuspendPid(pids[pids.Count - 1]))
                    {
                        foreach (uint h in held) ResumePid(h);   // (put back what was held)
                        logger.Info("Kippix overlay: couldn't suspend " + exe + " (it runs as administrator?)");
                        return false;
                    }
                    held.Add(pids[pids.Count - 1]);
                }
                var e = new PausedGame { GameId = game.Id, Name = game.Name ?? "", MainPid = pid, Exe = exe, Pids = pids, PausedAt = DateTime.Now };
                lock (gate)
                {
                    var old = paused.FirstOrDefault(x => x.GameId == game.Id);
                    if (old != null) { e.PausedSec = old.PausedSec; e.Owned = old.Owned; }   // (held again before the game stopped: what was already charged counts)
                    if (sessionOwned.Contains(game.Id)) e.Owned = true;
                    paused.RemoveAll(x => x.GameId == game.Id);
                    paused.Add(e);
                }
                // only now does the freeze let go, without carrying the game on: its hold is the suspend's, so the
                // overlay closing doesn't resume it
                GameFreeze.HandOver(pid);
                SaveNote();
                logger.Info("Kippix overlay: " + e.Name + " suspended (process " + pid + ", " + pids.Count + " held" + (all ? "" : ", some not held") + (freezeHeld ? ", the freeze's hold taken over" : "") + ")");
                RaiseChanged();
                return true;
            }
            catch (Exception ex)
            {
                foreach (uint h in held) ResumePid(h);   // (nothing half-held: a failed suspend leaves the game as it was)
                logger.Warn("Kippix overlay: suspend: " + ex.Message);
                return false;
            }
        }

        /// <summary>The game carries on (safe any time: nothing held, or already going, it just returns).</summary>
        public static bool Unpause(Guid gameId)
        {
            PausedGame e;
            lock (gate)
            {
                e = paused.FirstOrDefault(x => x.GameId == gameId);
                if (e == null) return false;
                if (e.PausedAt == DateTime.MinValue) return true;
                e.PausedSec += Math.Max(0, (DateTime.Now - e.PausedAt).TotalSeconds);
                e.PausedAt = DateTime.MinValue;
            }
            foreach (uint pid in e.Pids.ToList()) ResumePid(pid);   // (a process that has gone is simply skipped)
            // (a game can end up held twice over - the overlay's own freeze used to add its hold to Suspend game's - so
            // it's checked, and resumed again while it's still held: Nyrna's own way of telling, its IsProcessSuspended)
            for (int tries = 0; tries < 2 && StillHeld(e.MainPid); tries++) ResumePid(e.MainPid);
            SaveNote();
            logger.Info("Kippix overlay: " + e.Name + " carries on (held for " + (int)e.PausedSec + " s so far)");
            RaiseChanged();
            return true;
        }

        /// <summary>Something is about to be done to a process (its windows asked to close): let it go first if it's a held game's.</summary>
        public static void UnpauseIf(uint pid)
        {
            if (pid == 0) return;
            Guid id;
            lock (gate)
            {
                var e = paused.FirstOrDefault(x => x.PausedAt != DateTime.MinValue && (x.MainPid == pid || x.Pids.Contains(pid)));
                if (e == null) return;
                id = e.GameId;
            }
            Unpause(id);
        }

        private static bool SuspendPid(uint pid)
        {
            if (pid == 0) return false;
            try
            {
                IntPtr h = OpenProcess(PROCESS_SUSPEND_RESUME, false, pid);
                if (h == IntPtr.Zero) return false;
                try { return NtSuspendProcess(h) == 0; } finally { CloseHandle(h); }
            }
            catch (Exception) { return false; }
        }

        private static void ResumePid(uint pid)
        {
            if (pid == 0) return;
            try
            {
                IntPtr h = OpenProcess(PROCESS_SUSPEND_RESUME, false, pid);
                if (h == IntPtr.Zero) return;
                try { NtResumeProcess(h); } finally { CloseHandle(h); }
            }
            catch (Exception) { }
        }

        /// <summary>Is the process still held: any thread of its waiting, suspended - Nyrna's own way of telling
        /// (its IsProcessSuspended). False when it has gone, or can't be looked into.</summary>
        private static bool StillHeld(uint pid)
        {
            if (pid == 0) return false;
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                    foreach (ProcessThread t in p.Threads)
                        // (System.Threading has a ThreadState too: this one is the debugger's)
                        if (t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended) return true;
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>The game's own pid and every process it started, children first and the game itself last (nothing
        /// can start anything new once the ones above it are held). Falls back to the game alone when the process
        /// list can't be read.</summary>
        private static List<uint> TreePids(uint pid)
        {
            var pids = new List<uint> { pid };
            try
            {
                var parents = KippixHelper.Running.ProcessParents();
                if (parents.Count == 0) return pids;
                var kids = new Dictionary<uint, List<uint>>();
                foreach (var kv in parents)
                {
                    List<uint> l;
                    if (!kids.TryGetValue(kv.Value, out l)) { l = new List<uint>(); kids[kv.Value] = l; }
                    l.Add(kv.Key);
                }
                var seen = new HashSet<uint> { pid };
                var todo = new Queue<uint>();
                todo.Enqueue(pid);
                while (todo.Count > 0 && pids.Count < 2000)
                {
                    List<uint> l2;
                    if (!kids.TryGetValue(todo.Dequeue(), out l2)) continue;
                    foreach (uint k in l2)
                        if (k != 0 && seen.Add(k)) { pids.Add(k); todo.Enqueue(k); }
                }
                pids.Reverse();   // (children first, the game last)
            }
            catch (Exception) { }
            return pids;
        }

        // =====================================================================
        // Found again after a restart
        // =====================================================================

        /// <summary>
        /// Called once Playnite is up (a couple of seconds in, so the theme is listening): the games that were still
        /// held when Playnite closed are found again - still held, nothing about it redone - and shown as held (their
        /// tile says SUSPENDED, the Running now row), with Play picking them up. A game whose process has gone is dropped.
        /// </summary>
        public static void Init(OverlayPlugin owner, string dataDir)
        {
            try { notePath = Path.Combine(dataDir, "paused-games.json"); } catch (Exception) { notePath = null; }
            List<Dictionary<string, object>> saved = LoadNote();
            if (saved == null) return;
            int found = 0;
            Game lastGame = null;
            KippixHelper.RunningEntry lastEntry = null;
            foreach (var s in saved)
            {
                try
                {
                    object o;
                    Guid id;
                    uint pid;
                    if (!s.TryGetValue("Id", out o) || !GuidTry(Convert.ToString(o), out id) || id == Guid.Empty) continue;
                    if (!s.TryGetValue("Pid", out o) || !uint.TryParse(Convert.ToString(o), out pid) || pid == 0) continue;
                    string exe = s.TryGetValue("Exe", out o) ? Convert.ToString(o) : "";
                    if (!PidAlive(pid, exe))
                    {
                        logger.Info("Kippix overlay: a game held when Playnite closed (process " + pid + ") has gone: dropped");
                        continue;
                    }
                    var game = owner.PlayniteApi.Database.Games.Get(id);
                    if (game == null) continue;   // (taken out of the library since)
                    var e = new PausedGame { GameId = id, Name = game.Name ?? "", MainPid = pid, Exe = exe, PausedAt = DateTime.Now };
                    var kids = new List<uint>();
                    var arr = s.TryGetValue("Pids", out o) ? o as object[] : null;
                    if (arr != null)
                        foreach (var k in arr)
                        {
                            uint p;
                            if (uint.TryParse(Convert.ToString(k), out p) && p != 0 && !kids.Contains(p)) kids.Add(p);
                        }
                    e.Pids = kids.Count > 0 ? kids : new List<uint> { pid };
                    lock (gate) { paused.RemoveAll(x => x.GameId == id); paused.Add(e); }
                    // the theme's list of what runs (KippixHelper.Running): it shows as running - the SUSPENDED badge, the
                    // Running now row - and Play on it is taken over instead of running it twice
                    string dir = game.InstallDirectory ?? "";
                    try { dir = owner.PlayniteApi.ExpandGameVariables(game, dir); } catch (Exception) { }
                    KippixHelper.Running.Add(game, (int)pid, dir);
                    found++;
                    lastGame = game;
                    lastEntry = KippixHelper.Running.Get(id);
                }
                catch (Exception ex) { logger.Warn("Kippix overlay: held games note: " + ex.Message); }
            }
            SaveNote();   // (the ones found again, alone)
            if (found > 0)
            {
                WatchOn();
                if (lastGame != null && lastEntry != null) owner.AdoptPaused(lastGame, lastEntry);
                logger.Info("Kippix overlay: " + found + " game(s) still held from last time: Play picks them up");
                RaiseChanged();
            }
        }

        private static bool GuidTry(string text, out Guid id)
        {
            try { id = new Guid(text); return true; }
            catch (Exception) { id = Guid.Empty; return false; }
        }

        /// <summary>
        /// Every few seconds. First: a game held on our books that's going in reality - something carried it on
        /// behind our back (Nyrna, Task Manager's Resume) - has its books put right, so the badge and the play time
        /// follow the truth. Then: a held game Playnite didn't start (found again after a restart) has gone - nothing
        /// else will ever say it stopped, so its entry is cleared (the ones Playnite started are cleared by the
        /// game's own stop, which is on its way).
        /// </summary>
        private static void WatchOn()
        {
            if (watch != null) return;
            lock (gate) { if (watch == null) watch = new Timer(_ => Watch(), null, 5000, 5000); }
        }

        private static void Watch()
        {
            try
            {
                List<PausedGame> all;
                lock (gate) all = paused.ToList();
                foreach (var e in all)
                {
                    if (e.PausedAt == DateTime.MinValue || !PidAlive(e.MainPid, e.Exe) || StillHeld(e.MainPid)) continue;
                    lock (gate)
                    {
                        if (!paused.Contains(e) || e.PausedAt == DateTime.MinValue) continue;
                        e.PausedSec += Math.Max(0, (DateTime.Now - e.PausedAt).TotalSeconds);
                        e.PausedAt = DateTime.MinValue;
                    }
                    SaveNote();
                    RaiseChanged();
                    logger.Info("Kippix overlay: " + e.Name + " is going again (carried on outside of Kippix): shown as running");
                }
                List<PausedGame> look;
                lock (gate) look = paused.Where(x => !x.Owned).ToList();
                foreach (var e in look)
                {
                    if (PidAlive(e.MainPid, e.Exe)) continue;
                    lock (gate) { if (!paused.Contains(e)) continue; paused.Remove(e); }
                    KippixHelper.Running.Remove(e.GameId);
                    SaveNote();
                    RaiseChanged();
                    logger.Info("Kippix overlay: " + e.Name + " (held) has gone: cleared");
                }
            }
            catch (Exception ex) { logger.Warn("Kippix overlay: held games: " + ex.Message); }
        }

        private static bool PidAlive(uint pid, string exe)
        {
            if (pid == 0) return false;
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                    return string.IsNullOrEmpty(exe) || string.Equals(p.ProcessName, exe, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }   // (ArgumentException: the process is gone)
        }

        private static string ProcessName(uint pid)
        {
            try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; }
            catch (Exception) { return null; }
        }

        // =====================================================================
        // The note: which games are held, so they're found again after a restart
        // =====================================================================

        private static void SaveNote()
        {
            try
            {
                if (notePath == null) return;
                var js = new JavaScriptSerializer();
                List<object> list;
                lock (gate)
                    list = paused.Where(x => x.PausedAt != DateTime.MinValue).Select(x => (object)new Dictionary<string, object>
                    {
                        { "Id", x.GameId.ToString("D") },
                        { "Name", x.Name },
                        { "Pid", x.MainPid.ToString() },
                        { "Exe", x.Exe },
                        { "Pids", x.Pids.Select(p => (object)p.ToString()).ToArray() }
                    }).ToList();
                if (list.Count == 0) { if (File.Exists(notePath)) File.Delete(notePath); return; }
                string tmp = notePath + ".tmp";
                File.WriteAllText(tmp, js.Serialize(list));
                if (File.Exists(notePath)) File.Replace(tmp, notePath, null); else File.Move(tmp, notePath);
            }
            catch (Exception ex) { logger.Warn("Kippix overlay: held games note: " + ex.Message); }
        }

        private static List<Dictionary<string, object>> LoadNote()
        {
            try
            {
                if (notePath == null || !File.Exists(notePath)) return null;
                var js = new JavaScriptSerializer();
                var list = js.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(notePath));
                return list ?? null;
            }
            catch (Exception ex)
            {
                logger.Warn("Kippix overlay: held games note: " + ex.Message);
                try { if (notePath != null) { File.Copy(notePath, notePath + ".unreadable", true); File.Delete(notePath); } } catch (Exception) { }
                return null;
            }
        }
    }
}
