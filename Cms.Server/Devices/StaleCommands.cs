using System.Text.Json;
using Cms.Server.Data;
using Cms.Shared;

namespace Cms.Server.Devices;

/// <summary>
/// The lock state of a PC comes from its newest commands, not from every command that waited in the queue (Windows test
/// 2026-12-03, LOW 8: a PC that came back after 22 minutes offline ran "session end", "unlock", "session end", "lock" of
/// a session that had moved to another PC, and was unlocked for 23 ms). Before the queue of one PC is delivered
/// (EfDeviceRepository.PollCommands), these commands get the status "superseded" and never reach the agent:
///  1. every "unlock" except the newest "lock" or "unlock" of the PC. A "lock" of the same time counts as the newer one
///     (when in doubt, the PC stays locked). A "lock" is never dropped.
///  2. the newest "unlock" for a session (no "staff" reason) while no session runs on the PC: the session ended or
///     moved away. The agent also locks then at its next heartbeat; this rule keeps it from unlocking first.
///  3. every "session_set" except the newest one and the newest one before a kept "unlock" (the end of that session).
/// A staff unlock without a session ({"reason":"staff"}) is an unlock that staff asked for: rule 1 applies, rule 2 not.
/// The server decides this at delivery, so every agent version gets it. Other commands do not change.
/// </summary>
public static class StaleCommands
{
    public const string Superseded = "superseded";
    public const string NewerLockOrUnlock = "Not run: a newer lock or unlock of this PC replaced it";
    public const string NoSession = "Not run: no session runs on this PC any more";
    public const string NewerSessionEnd = "Not run: a newer session end of this PC replaced it";

    /// <summary>The order of delivery: the time of the queue; a "lock" after an "unlock" of the same time.</summary>
    public static IOrderedEnumerable<CommandEntity> InOrder(IEnumerable<CommandEntity> commands) =>
        commands.OrderBy(c => c.CreatedUtc).ThenBy(c => Is(c, CommandTypes.Lock) ? 1 : 0);

    /// <summary>
    /// Marks the stale commands of the queue of one PC (pending or delivered, not expired) "superseded" and returns how
    /// many. hasActiveSession is called only when the newest lock or unlock is an unlock for a session.
    /// </summary>
    public static int Supersede(IEnumerable<CommandEntity> queued, Func<bool> hasActiveSession)
    {
        var ordered = InOrder(queued).ToList();
        var count = 0;
        void Drop(CommandEntity command, string why)
        {
            command.Status = Superseded;
            command.Result = why;
            count++;
        }

        var newest = ordered.LastOrDefault(c => Is(c, CommandTypes.Lock) || Is(c, CommandTypes.Unlock));
        foreach (var unlock in ordered.Where(c => Is(c, CommandTypes.Unlock) && !ReferenceEquals(c, newest)))
            Drop(unlock, NewerLockOrUnlock);
        if (newest != null && Is(newest, CommandTypes.Unlock) && !IsStaffUnlock(newest) && !hasActiveSession())
            Drop(newest, NoSession);

        var newerEnd = false;
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var command = ordered[i];
            if (command.Status == Superseded) continue;
            if (Is(command, CommandTypes.Unlock))
                newerEnd = false; // the end before a kept unlock is the end of its session
            else if (Is(command, CommandTypes.SessionSet))
            {
                if (newerEnd) Drop(command, NewerSessionEnd);
                newerEnd = true;
            }
        }
        return count;
    }

    private static bool Is(CommandEntity command, string type) => string.Equals(command.Type, type, StringComparison.OrdinalIgnoreCase);

    /// <summary>{"reason":"staff"} (Cms.Shared.UnlockReasons). Anything else, also a payload that is not JSON, is an unlock for a session, as in the agent.</summary>
    private static bool IsStaffUnlock(CommandEntity command)
    {
        if (string.IsNullOrWhiteSpace(command.PayloadJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(command.PayloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("reason", out var reason) &&
                   reason.ValueKind == JsonValueKind.String && string.Equals(reason.GetString(), UnlockReasons.Staff, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
