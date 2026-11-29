using Cms.Shared;

namespace Cms.Server.Demo;

/// <summary>The game that runs on a demo PC: its catalog id, name, process name, whether Steam starts it, and its start.</summary>
public sealed record DemoGameRun(Guid GameId, string Name, string? ProcessName, bool ViaSteam, DateTimeOffset StartUtc);

/// <summary>What a demo PC does now: the active session (null = free) and its game.</summary>
public sealed record DemoPcActivity(Guid? SessionId, DateTimeOffset? SessionStartUtc, DemoGameRun? Game);

/// <summary>
/// The process lists of the simulated demo PCs (no real agent): Windows and club processes, and during a session Steam, the game of
/// the session, Discord and a browser, with invented window titles. Pids and start times stay the same between two lists; the
/// memory and the CPU use change a little. A kill goes through the same rules as on a real PC (Cms.Shared.RemoteProcesses: pid, name
/// and start time, protected processes) and removes the process and its child processes from the list of that PC until the session
/// changes. Nothing on any real computer is touched. Not thread-safe: the simulator loop only.
/// </summary>
public sealed class DemoProcesses
{
    /// <summary>The Windows session of the player on the demo PCs (session 0 = services).</summary>
    public const int PlayerSession = 1;

    private sealed record Proc(int Pid, int ParentPid, string Name, int Session, double MemoryMb, DateTimeOffset? StartedUtc, string? Title,
        double CpuLow, double CpuHigh, bool IsGame = false);

    private sealed class PcState
    {
        public Guid? SessionId;
        public readonly HashSet<int> Killed = new();
    }

    private readonly Dictionary<Guid, PcState> _pcs = new();
    private readonly Random _rng;

    public DemoProcesses(Random? rng = null) => _rng = rng ?? new Random();

    public void Clear() => _pcs.Clear();

    private PcState StateOf(Guid deviceId, Guid? sessionId)
    {
        if (!_pcs.TryGetValue(deviceId, out var state)) _pcs[deviceId] = state = new PcState { SessionId = sessionId };
        if (state.SessionId != sessionId)
        {
            // Another player (or none): the programs of the last one are gone, the next ones are new
            state.SessionId = sessionId;
            state.Killed.Clear();
        }
        return state;
    }

    // Pids from stable seeds (the same PC, session and slot give the same pid), multiples of 4 like Windows, in three ranges that
    // never overlap: so every pid on a PC is unique
    private static int Pid(int pc, int slot) => 600 + (int)((uint)pc % 1000u) * 4 + slot * 52;
    private static int SessionPid(int session, int slot) => 20000 + (int)((uint)session % 2000u) * 4 + slot * 36;
    private static int GamePid(int game) => 40000 + (int)((uint)game % 5000u) * 4;

    private static int Seed(Guid id) => id.GetHashCode();

    private IReadOnlyList<Proc> Running(Guid deviceId, DateTimeOffset bootedUtc, DemoPcActivity activity)
    {
        var pc = Seed(deviceId);
        var list = new List<Proc>
        {
            // Session 0 and SYSTEM processes: the lock screen of the player cannot read their start time or CPU time
            new(4, 0, "System", 0, 0.1, null, null, 0, 0),
            new(Pid(pc, 1), 4, "Registry", 0, 42, null, null, 0, 0),
            new(Pid(pc, 2), 4, "smss", 0, 1.2, null, null, 0, 0),
            new(Pid(pc, 3), 0, "Memory Compression", 0, 310, null, null, 0, 0),
            new(Pid(pc, 4), 0, "csrss", 0, 5.8, null, null, 0, 0),
            new(Pid(pc, 5), 0, "wininit", 0, 6.9, null, null, 0, 0),
            new(Pid(pc, 6), Pid(pc, 5), "services", 0, 11, null, null, 0, 0),
            new(Pid(pc, 7), Pid(pc, 5), "lsass", 0, 24, null, null, 0, 0),
            new(Pid(pc, 8), Pid(pc, 6), "MsMpEng", 0, 210, null, null, 0, 0),
            new(Pid(pc, 9), Pid(pc, 6), "spoolsv", 0, 9, null, null, 0, 0),
            new(Pid(pc, 10), Pid(pc, 6), "SearchIndexer", 0, 38, null, null, 0, 0),
            new(Pid(pc, 11), Pid(pc, 6), "Cms.Agent.Service", 0, 64, null, null, 0, 0),
            new(Pid(pc, 12), 0, "csrss", PlayerSession, 7.1, null, null, 0, 0),
            new(Pid(pc, 13), 0, "winlogon", PlayerSession, 11, null, null, 0, 0),
            new(Pid(pc, 14), Pid(pc, 13), "dwm", PlayerSession, 95, null, null, 0, 0),
            new(Pid(pc, 15), Pid(pc, 13), "fontdrvhost", PlayerSession, 4.4, null, null, 0, 0),
        };
        for (var i = 0; i < 9; i++)
            list.Add(new(Pid(pc, 20 + i), Pid(pc, 6), "svchost", 0, 8 + (i * 7 % 40), null, null, 0, 0));

        // The kiosk user: the shell, the watchdog and the lock screen (ours), started at the sign-in after the boot
        var signIn = bootedUtc.AddSeconds(25);
        list.Add(new(Pid(pc, 40), Pid(pc, 13), "explorer", PlayerSession, 118, signIn, null, 0, 1.5));
        list.Add(new(Pid(pc, 41), Pid(pc, 6), "sihost", PlayerSession, 22, signIn, null, 0, 0.2));
        list.Add(new(Pid(pc, 42), Pid(pc, 6), "ctfmon", PlayerSession, 14, signIn.AddSeconds(1), null, 0, 0.1));
        list.Add(new(Pid(pc, 43), Pid(pc, 6), "RuntimeBroker", PlayerSession, 19, signIn.AddSeconds(4), null, 0, 0.1));
        list.Add(new(Pid(pc, 44), Pid(pc, 40), "Cms.Launcher", PlayerSession, 36, signIn.AddSeconds(2), null, 0, 0.2));
        list.Add(new(Pid(pc, 45), Pid(pc, 44), "Cms.Launcher", PlayerSession, 148, signIn.AddSeconds(3), "Club lock screen", 0.2, 2.5));

        if (activity.SessionId is { } sessionId && activity.SessionStartUtc is { } start)
        {
            var s = HashCode.Combine(pc, sessionId);
            var launcher = Pid(pc, 45);
            var steam = SessionPid(s, 1);
            list.Add(new(steam, launcher, "steam", PlayerSession, 160, start.AddSeconds(20), "Steam", 0.2, 3));
            for (var i = 0; i < 3; i++)
                list.Add(new(SessionPid(s, 2 + i), steam, "steamwebhelper", PlayerSession, 70 + i * 45, start.AddSeconds(24 + i), null, 0, 1.2));
            var discord = SessionPid(s, 6);
            list.Add(new(discord, launcher, "Discord", PlayerSession, 240, start.AddMinutes(2), "#general | Club community - Discord", 0.3, 4));
            list.Add(new(SessionPid(s, 7), discord, "Discord", PlayerSession, 130, start.AddMinutes(2).AddSeconds(2), null, 0, 1));
            var chrome = SessionPid(s, 8);
            list.Add(new(chrome, launcher, "chrome", PlayerSession, 310, start.AddMinutes(4), "Patch notes - Google Chrome", 0.2, 6));
            for (var i = 0; i < 3; i++)
                list.Add(new(SessionPid(s, 9 + i), chrome, "chrome", PlayerSession, 90 + i * 60, start.AddMinutes(4).AddSeconds(1 + i), null, 0, 2));

            if (activity.Game is { } game)
            {
                var g = HashCode.Combine(s, game.GameId, game.StartUtc.UtcTicks);
                var name = string.IsNullOrWhiteSpace(game.ProcessName) ? "game" : game.ProcessName;
                var memory = 2500 + (uint)g % 4500;
                list.Add(new(GamePid(g), game.ViaSteam ? steam : launcher, name, PlayerSession, memory, game.StartUtc.AddSeconds(3), game.Name, 25, 70, IsGame: true));
            }
        }
        return list;
    }

    private IReadOnlyList<Proc> Visible(Guid deviceId, DateTimeOffset bootedUtc, DemoPcActivity activity)
    {
        var killed = StateOf(deviceId, activity.SessionId).Killed;
        return Running(deviceId, bootedUtc, activity).Where(p => !killed.Contains(p.Pid)).ToList();
    }

    private static ProcessSample Sample(Proc p, double cpuSeconds) =>
        new(p.Pid, p.Name, p.Session, (long)(p.MemoryMb * 1048576), p.StartedUtc, p.StartedUtc == null ? null : TimeSpan.FromSeconds(cpuSeconds), p.Title);

    /// <summary>The list as the lock screen of a real PC would send it (two samples 1 s apart, 8 processors), marked simulated.</summary>
    public RemoteProcessList List(Guid deviceId, DateTimeOffset bootedUtc, DemoPcActivity activity, DateTimeOffset now)
    {
        var running = Visible(deviceId, bootedUtc, activity);
        const int processors = 8;
        var first = running.Select(p => Sample(p, 100)).ToList();
        var second = running.Select(p =>
        {
            var percent = p.CpuLow + _rng.NextDouble() * (p.CpuHigh - p.CpuLow);
            var jitter = p.MemoryMb > 50 ? 1 + (_rng.NextDouble() - 0.5) * 0.04 : 1;
            return Sample(p with { MemoryMb = Math.Round(p.MemoryMb * jitter, 1) }, 100 + percent / 100 * processors);
        }).ToList();
        return RemoteProcesses.BuildList(first, second, TimeSpan.FromSeconds(1), processors, PlayerSession, now) with { Simulated = true };
    }

    /// <summary>
    /// A simulated kill: not found, protected, or killed (the process and its child processes leave the list). GameKilled: the game of
    /// the session ended (the simulator stops its play, like the lock screen reports a game that ends).
    /// </summary>
    public KillResult Kill(Guid deviceId, DateTimeOffset bootedUtc, DemoPcActivity activity, KillTarget target, out bool gameKilled)
    {
        gameKilled = false;
        var running = Visible(deviceId, bootedUtc, activity);
        var verdict = RemoteProcesses.Decide(running.Select(p => Sample(p, 100)).ToList(), target, PlayerSession);
        if (verdict != null) return verdict with { Simulated = true };

        var gone = new HashSet<int> { target.Pid };
        bool added;
        do
        {
            added = false;
            foreach (var p in running.Where(p => gone.Contains(p.ParentPid) && !RemoteProcesses.Classify(p.Name, p.Session, PlayerSession).Protected))
                added |= gone.Add(p.Pid);
        } while (added);
        var killed = StateOf(deviceId, activity.SessionId).Killed;
        foreach (var pid in gone) killed.Add(pid);
        gameKilled = running.Any(p => p.IsGame && gone.Contains(p.Pid));
        return new KillResult(KillOutcomes.Killed, target.Pid, RemoteProcesses.PlainName(target.Name)) { Simulated = true };
    }
}
