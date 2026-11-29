using System.Collections.Concurrent;
using Cms.Server.Controllers;

namespace Cms.Server.Devices;

/// <summary>
/// Requests of the admin UI that wait for the answer of a PC ("processes", "kill"). The acknowledgement of the agent completes the
/// wait in memory (EfDeviceRepository.AckCommand), so a process list never goes to the database. An answer that comes before its
/// request waits is kept for it; entries older than two minutes are removed. One server process (like DeviceRuntimeState).
/// </summary>
public sealed class CommandWaits
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(2);

    private sealed record Entry(TaskCompletionSource<AckCommandRequest> Answer, DateTimeOffset CreatedUtc);

    private readonly ConcurrentDictionary<Guid, Entry> _waits = new();
    private readonly ConcurrentDictionary<Guid, byte> _listing = new();

    private Entry Get(Guid commandId)
    {
        Prune();
        return _waits.GetOrAdd(commandId, _ => new Entry(new TaskCompletionSource<AckCommandRequest>(TaskCreationOptions.RunContinuationsAsynchronously),
            DateTimeOffset.UtcNow));
    }

    /// <summary>The acknowledgement of the command, when it comes.</summary>
    public Task<AckCommandRequest> Wait(Guid commandId) => Get(commandId).Answer.Task;

    /// <summary>The agent acknowledged the command (the first acknowledgement counts).</summary>
    public void Complete(Guid commandId, AckCommandRequest ack) => Get(commandId).Answer.TrySetResult(ack);

    /// <summary>The request does not wait any more (answered or timed out).</summary>
    public void Forget(Guid commandId) => _waits.TryRemove(commandId, out _);

    /// <summary>At most one list request per PC at a time (the lock screen samples the processes for 1 s).</summary>
    public bool TryBeginList(Guid deviceId) => _listing.TryAdd(deviceId, 0);

    public void EndList(Guid deviceId) => _listing.TryRemove(deviceId, out _);

    public int Count => _waits.Count;

    private void Prune()
    {
        var old = DateTimeOffset.UtcNow - KeepFor;
        foreach (var (id, entry) in _waits)
            if (entry.CreatedUtc < old) _waits.TryRemove(id, out _);
    }
}

/// <summary>RemoteProcesses:WaitSeconds (12, 1-60): how long the server waits for the answer of the PC.</summary>
public sealed class RemoteProcessOptions
{
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(12);

    public static RemoteProcessOptions FromConfiguration(IConfiguration config) => new()
    {
        Wait = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("RemoteProcesses:WaitSeconds", 12.0), 1, 60))
    };
}
