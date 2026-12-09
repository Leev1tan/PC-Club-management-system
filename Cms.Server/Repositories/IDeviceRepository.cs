namespace Cms.Server.Repositories;

using Cms.Server.Controllers;

public interface IDeviceRepository
{
    DeviceRegistrationResult Register(DeviceRegistrationRequest request);
    /// <summary>Records a heartbeat. Returns the device status, or null when the key is unknown or revoked.</summary>
    string? Heartbeat(string deviceKey, DeviceHeartbeatRequest request);
    IEnumerable<DeviceView> List();
    CommandView? EnqueueCommand(Guid deviceId, EnqueueCommandRequest request);
    IEnumerable<CommandView> PollCommands(Guid deviceId, int max);
    bool AckCommand(Guid deviceId, Guid commandId, AckCommandRequest request);

    // The agent endpoints use these: asynchronous database access, so 2000 PCs never block the thread pool.
    // The defaults call the methods above (InMemoryDeviceRepository).
    Task<DeviceRegistrationResult> RegisterAsync(DeviceRegistrationRequest request, CancellationToken ct = default) =>
        Task.FromResult(Register(request));

    /// <summary>A heartbeat of the PC that the device key check found (id and status from the key).</summary>
    Task<string?> HeartbeatAsync(string deviceKey, Guid deviceId, string status, DeviceHeartbeatRequest request, CancellationToken ct = default) =>
        Task.FromResult(Heartbeat(deviceKey, request));

    Task<IReadOnlyList<CommandView>> PollCommandsAsync(Guid deviceId, int max, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CommandView>>(PollCommands(deviceId, max).ToList());

    Task<bool> AckCommandAsync(Guid deviceId, Guid commandId, AckCommandRequest request, CancellationToken ct = default) =>
        Task.FromResult(AckCommand(deviceId, commandId, request));
}

