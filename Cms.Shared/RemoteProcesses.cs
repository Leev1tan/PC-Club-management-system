using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cms.Shared;

/// <summary>The kind of a row of the remote process list.</summary>
public static class ProcessKinds
{
    /// <summary>A program in the player's Windows session: staff may end it.</summary>
    public const string App = "app";
    /// <summary>A program of the club system (the agent, the lock screen): protected, shown.</summary>
    public const string Club = "club";
    /// <summary>Windows, session 0 or another Windows session: protected, hidden in the admin UI until staff show them.</summary>
    public const string System = "system";
}

/// <summary>The outcome of a "kill" (KillResult.Outcome).</summary>
public static class KillOutcomes
{
    public const string Killed = "killed";
    /// <summary>The process ended already ("exited"), or its id belongs to another process now ("replaced").</summary>
    public const string NotFound = "not_found";
    /// <summary>A Windows or club process (reason "system" or "club"): never ended.</summary>
    public const string Protected = "protected";
    /// <summary>The PC could not end it; Reason is the text of Windows (for example "Access is denied.").</summary>
    public const string Failed = "failed";
}

/// <summary>Errors of the PC in the acknowledgement of "processes" or "kill" (status "failed", Result {"error": code}).</summary>
public static class RemoteProcessErrors
{
    /// <summary>The lock screen in the player's Windows session did not answer in time (or nobody is signed in to Windows).</summary>
    public const string LockScreenUnavailable = "lock_screen_unavailable";
    /// <summary>The payload of the command is not valid.</summary>
    public const string BadRequest = "bad_request";
    /// <summary>The lock screen sent an answer that does not fit the job.</summary>
    public const string BadAnswer = "bad_answer";
    /// <summary>Too many process jobs run on the PC at once.</summary>
    public const string Busy = "busy";
}

/// <summary>What the lock screen does for the agent (ProcessJob.Kind).</summary>
public static class ProcessJobKinds
{
    public const string List = "list";
    public const string Kill = "kill";
    /// <summary>Show a staff message (ProcessJob.Text, Cms.Shared.StaffMessages); the answer is StaffMessages.Shown.</summary>
    public const string Message = "message";
}

/// <summary>
/// A process as the PC reads it, before the rules: StartedUtc and CpuTime are null when Windows refuses the access (a process of
/// another user); WindowTitle only for a program with a main window in the player's session.
/// </summary>
public sealed record ProcessSample(int Pid, string Name, int SessionId, long WorkingSetBytes, DateTimeOffset? StartedUtc, TimeSpan? CpuTime,
    string? WindowTitle = null);

/// <summary>One row of the process list. MemoryMb: the working set. CpuPercent: share of all processors over about 1 s.</summary>
public sealed record RemoteProcess(int Pid, string Name, int SessionId, double MemoryMb, DateTimeOffset? StartedUtc, double? CpuPercent,
    string? WindowTitle, bool Protected, string Kind);

/// <summary>The answer to "processes". SessionId: the player's Windows session. Total: the processes before the cap.</summary>
public sealed record RemoteProcessList(DateTimeOffset TakenUtc, int SessionId, int Total, bool Truncated, IReadOnlyList<RemoteProcess> Processes)
{
    /// <summary>Demo mode: a simulated list.</summary>
    public bool Simulated { get; init; }
}

/// <summary>The payload of "kill": the process as the list showed it (the PC checks pid, name and start time against PID reuse).</summary>
public sealed record KillTarget(int Pid, string Name, DateTimeOffset? StartedUtc);

/// <summary>The answer to "kill" (KillOutcomes). Reason: why not found, protected or failed; "children_left" when killed but a child stayed.</summary>
public sealed record KillResult(string Outcome, int Pid, string Name, string? Reason = null)
{
    /// <summary>Demo mode: a simulated kill.</summary>
    public bool Simulated { get; init; }
}

/// <summary>
/// A job of the agent for the lock screen, in state.json. The agent runs as LocalService in session 0: it cannot read the window
/// titles of the player's session, end the player's processes or show a window there. The lock screen runs as the player in that
/// session; it does the job (a process list, a kill, a staff message) and sends the result back through the pipe
/// (Cms.Client.PipeOps.ProcessResult).
/// </summary>
public sealed class ProcessJob
{
    /// <summary>The id of the command.</summary>
    public Guid Id { get; init; }
    public string Kind { get; init; } = ProcessJobKinds.List;
    public KillTarget? Target { get; init; }
    /// <summary>The text of a staff message (ProcessJobKinds.Message), cleaned by StaffMessages.Clean.</summary>
    public string? Text { get; init; }
    public DateTimeOffset RequestedUtc { get; init; }
}

/// <summary>
/// The rules of the remote process list and the kill, used by the lock screen (the real list), the agent and the server (protected
/// names, defence in depth) and the demo (the simulated list). No Windows calls here: Cms.Client.ProcessProbe reads the processes.
/// </summary>
public static class RemoteProcesses
{
    public const int MaxRows = 400;
    public const int MaxNameLength = 64;
    public const int MaxTitleLength = 120;
    /// <summary>A kill target name longer than this is not valid.</summary>
    public const int MaxTargetNameLength = 260;
    /// <summary>The start time of the target and of the running process may differ by this much (JSON and clock rounding).</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(1);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>
    /// Windows itself, its shell and the security programs: never ended, hidden as "system". The shell of Windows 10 and 11 runs
    /// in the player's session too (Windows test 2026-11-30, LOW 2: ShellHost and CrossDeviceResume of Windows 11 had an End
    /// button), so the session alone does not protect it.
    /// </summary>
    public static readonly IReadOnlySet<string> WindowsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Secure System", "Registry", "Memory Compression", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "LsaIso",
        "svchost", "dwm", "fontdrvhost", "spoolsv", "MsMpEng", "MsMpEngCP", "NisSrv", "MpDefenderCoreService", "MpCmdRun", "SecurityHealthService",
        "SecurityHealthSystray", "SecHealthUI", "SgrmBroker", "smartscreen", "audiodg", "WmiPrvSE", "WUDFHost", "dasHost", "conhost", "dllhost",
        "LogonUI", "consent", "userinit", "explorer", "sihost", "ctfmon", "taskhostw", "RuntimeBroker", "ShellExperienceHost", "ShellHost",
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "SearchIndexer", "SearchProtocolHost", "SearchFilterHost", "TextInputHost",
        "TabTip", "WindowsInternal.ComposableShell.Experiences.TextInput.InputApp", "LockApp", "ApplicationFrameHost", "SystemSettings",
        "SystemSettingsBroker", "UserOOBEBroker", "backgroundTaskHost", "DataExchangeHost", "CompPkgSrv", "PickerHost", "CrossDeviceResume",
        "LocationNotificationWindows", "Widgets", "WidgetService", "TrustedInstaller", "TiWorker", "MoUsoCoreWorker", "MusNotification",
        "MusNotifyIcon", "wlanext", "unsecapp", "AggregatorHost",
    };

    /// <summary>The programs of the club system (agent, lock screen and its watchdog, server): never ended, shown as "club".</summary>
    public static readonly IReadOnlySet<string> ClubNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Cms.Agent.Service", "Cms.Launcher", "Cms.Client", "Cms.Server", "ClubAgent", "ClubLauncher",
    };

    /// <summary>The name without ".exe" and spaces at the ends ("" for null).</summary>
    public static string PlainName(string? name)
    {
        var n = (name ?? string.Empty).Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4].TrimEnd() : n;
    }

    /// <summary>A Windows or club name (the check of the server and the agent, which do not know the session of the process).</summary>
    public static bool IsProtectedName(string? name) => ProtectedKind(name) != null;

    /// <summary>"club" or "system" for a protected name, else null.</summary>
    public static string? ProtectedKind(string? name)
    {
        var plain = PlainName(name);
        if (plain.Length == 0) return null;
        if (ClubNames.Contains(plain)) return ProcessKinds.Club;
        return WindowsNames.Contains(plain) ? ProcessKinds.System : null;
    }

    /// <summary>
    /// Protected = a club program, session 0, another Windows session than the player's, or a Windows name. Only a program in the
    /// player's session (interactiveSessionId) with another name may be ended.
    /// </summary>
    public static (bool Protected, string Kind) Classify(string name, int sessionId, int interactiveSessionId)
    {
        var plain = PlainName(name);
        if (ClubNames.Contains(plain)) return (true, ProcessKinds.Club);
        if (sessionId == 0 || sessionId != interactiveSessionId || WindowsNames.Contains(plain) || plain.Length == 0) return (true, ProcessKinds.System);
        return (false, ProcessKinds.App);
    }

    /// <summary>CPU use between two samples as a share of all processors (0-100, one decimal); null when unknown.</summary>
    public static double? CpuPercent(TimeSpan? before, TimeSpan? after, TimeSpan elapsed, int processors)
    {
        if (before is not { } b || after is not { } a || a < b || elapsed <= TimeSpan.Zero || processors <= 0) return null;
        var percent = (a - b).TotalMilliseconds / (elapsed.TotalMilliseconds * processors) * 100;
        return Math.Round(Math.Clamp(percent, 0, 100), 1);
    }

    /// <summary>The text cut to max characters (null and empty stay null).</summary>
    public static string? Cut(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        return t.Length <= max ? t : t[..max];
    }

    private static bool SameStart(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } x && b is { } y ? (x - y).Duration() <= StartTolerance : a == null && b == null;

    /// <summary>
    /// The list from two samples about 1 s apart: the second sample gives the rows, the first one the CPU time before (the same
    /// pid and start time). Pid 0 (the idle counter of Windows) is left out. Biggest memory first; over MaxRows, the programs of
    /// the player and the club stay and the smallest system processes go.
    /// </summary>
    public static RemoteProcessList BuildList(IReadOnlyList<ProcessSample> first, IReadOnlyList<ProcessSample> second, TimeSpan elapsed,
        int processors, int interactiveSessionId, DateTimeOffset takenUtc)
    {
        var before = first.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.ToList());
        var rows = second.Where(p => p.Pid > 0).GroupBy(p => p.Pid).Select(g => g.First()).Select(p =>
        {
            var (isProtected, kind) = Classify(p.Name, p.SessionId, interactiveSessionId);
            var earlier = before.TryGetValue(p.Pid, out var list) ? list.FirstOrDefault(e => SameStart(e.StartedUtc, p.StartedUtc)) : null;
            var title = p.SessionId == interactiveSessionId && p.SessionId != 0 ? Cut(p.WindowTitle, MaxTitleLength) : null;
            return new RemoteProcess(p.Pid, Cut(PlainName(p.Name), MaxNameLength) ?? "?", p.SessionId, Math.Round(p.WorkingSetBytes / 1048576.0, 1),
                p.StartedUtc, CpuPercent(earlier?.CpuTime, p.CpuTime, elapsed, processors), title, isProtected, kind);
        }).ToList();

        var kept = rows.Count <= MaxRows ? rows
            : rows.OrderBy(r => r.Kind == ProcessKinds.System ? 1 : 0).ThenByDescending(r => r.MemoryMb).Take(MaxRows).ToList();
        return new RemoteProcessList(takenUtc, interactiveSessionId, rows.Count, rows.Count > MaxRows,
            kept.OrderByDescending(r => r.MemoryMb).ThenBy(r => r.Pid).ToList());
    }

    /// <summary>True when the running process is the target: the same pid, name and start time (both unknown also counts).</summary>
    public static bool Matches(ProcessSample current, KillTarget target) =>
        current.Pid == target.Pid && string.Equals(PlainName(current.Name), PlainName(target.Name), StringComparison.OrdinalIgnoreCase)
                                  && SameStart(current.StartedUtc, target.StartedUtc);

    /// <summary>
    /// The check before a kill: not found (exited, or the pid belongs to another process now), protected, or null = end it.
    /// </summary>
    public static KillResult? Decide(IReadOnlyList<ProcessSample> running, KillTarget target, int interactiveSessionId)
    {
        var name = PlainName(target.Name);
        var current = running.FirstOrDefault(p => p.Pid == target.Pid);
        if (current == null) return new KillResult(KillOutcomes.NotFound, target.Pid, name, "exited");
        if (!Matches(current, target)) return new KillResult(KillOutcomes.NotFound, target.Pid, name, "replaced");
        var (isProtected, kind) = Classify(current.Name, current.SessionId, interactiveSessionId);
        return isProtected ? new KillResult(KillOutcomes.Protected, target.Pid, name, kind) : null;
    }

    /// <summary>The payload of "kill" (a JsonElement from the command queue, or its JSON text); null when it is not valid.</summary>
    public static KillTarget? ParseTarget(object? payload)
    {
        try
        {
            using var doc = payload switch
            {
                JsonElement e => JsonDocument.Parse(e.GetRawText()),
                string text when !string.IsNullOrWhiteSpace(text) => JsonDocument.Parse(text),
                _ => null
            };
            if (doc?.RootElement is not { ValueKind: JsonValueKind.Object } root) return null;
            if (Property(root, "pid") is not { ValueKind: JsonValueKind.Number } pidElement || !pidElement.TryGetInt32(out var pid) || pid <= 0) return null;
            var name = Property(root, "name") is { ValueKind: JsonValueKind.String } n ? PlainName(n.GetString()) : string.Empty;
            if (name.Length is 0 or > MaxTargetNameLength) return null;
            DateTimeOffset? started = Property(root, "startedUtc") is { ValueKind: JsonValueKind.String } s && s.TryGetDateTimeOffset(out var at) ? at : null;
            return new KillTarget(pid, name, started);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A property by name in any letter case (the payload may come with PascalCase or camelCase names).</summary>
    private static JsonElement? Property(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    public static string Serialize(RemoteProcessList list) => JsonSerializer.Serialize(list, Json);
    public static string Serialize(KillResult result) => JsonSerializer.Serialize(result, Json);
    /// <summary>The Result of a failed job: {"error": code}.</summary>
    public static string Error(string code) => JsonSerializer.Serialize(new { error = code }, Json);

    /// <summary>The list from an acknowledgement; null for anything else (an error, not JSON).</summary>
    public static RemoteProcessList? ParseList(string? json) =>
        Parse<RemoteProcessList>(json, root => root.TryGetProperty("processes", out var p) && p.ValueKind == JsonValueKind.Array);

    /// <summary>The kill result from an acknowledgement; null for anything else.</summary>
    public static KillResult? ParseKill(string? json) =>
        Parse<KillResult>(json, root => root.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String);

    /// <summary>The error code of a failed job ({"error": code}); null for anything else.</summary>
    public static string? ParseError(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static T? Parse<T>(string? json, Func<JsonElement, bool> shape) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && shape(doc.RootElement) ? doc.RootElement.Deserialize<T>(Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
