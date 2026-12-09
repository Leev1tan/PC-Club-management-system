using Cms.Server.Data;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Devices;

public static class PlayerSessions
{
    /// <summary>The active session of a PC for its lock screen (heartbeat response); null when there is none.</summary>
    public static async Task<ClientSessionInfo?> InfoAsync(CmsDbContext db, Guid deviceId, CancellationToken ct = default)
    {
        // Every heartbeat of a PC in use asks this (2000 PCs: hundreds a second). One query reads the session, the names of
        // its tariff and package, and whether it has a bar order, an event or an open game play; the queries of these
        // details run only when there is one.
        var row = await db.Sessions.AsNoTracking()
            .Where(x => x.DeviceId == deviceId && x.Status == "active")
            .Select(x => new
            {
                Session = x,
                Tariff = db.Tariffs.Where(t => t.Id == x.TariffId).Select(t => t.Name).FirstOrDefault(),
                Package = db.Packages.Where(p => p.Id == x.PackageId).Select(p => p.Name).FirstOrDefault(),
                HasOrder = db.BarOrders.Any(o => o.DeviceId == deviceId && o.SessionId == x.Id),
                HasEvent = db.EventPlayers.Where(p => p.SessionId == x.Id).Join(db.Events, p => p.EventId, e => e.Id, (p, e) => e.Id).Any(),
                HasGame = db.GamePlays.Any(p => p.DeviceId == deviceId && p.SessionId == x.Id && p.EndUtc == null)
            })
            .FirstOrDefaultAsync(ct);
        if (row == null) return null;
        var s = row.Session;
        var tariff = row.Tariff;
        var package = row.Package;
        var user = s.UserId.HasValue ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == s.UserId, ct) : null;
        // The bar order of the session: open, or the last one closed in the last 15 minutes
        var orders = row.HasOrder
            ? await db.BarOrders.AsNoTracking().Where(o => o.DeviceId == deviceId && o.SessionId == s.Id).OrderByDescending(o => o.Id).Take(1).ToListAsync(ct)
            : new List<BarOrderEntity>();
        var order = orders.FirstOrDefault(o => o.Status is BarOrderStatuses.New or BarOrderStatuses.Preparing ||
                                               DateTimeOffset.UtcNow - o.UpdatedUtc < TimeSpan.FromMinutes(15));
        var lines = order == null ? 0 : await db.BarOrderItems.AsNoTracking().Where(i => i.OrderId == order.Id).SumAsync(i => i.Quantity, ct);
        // The session of a player of an event: the lock screen shows the event and the common end
        var ev = row.HasEvent
            ? await db.EventPlayers.AsNoTracking().Where(p => p.SessionId == s.Id)
                .Join(db.Events.AsNoTracking(), p => p.EventId, e => e.Id, (p, e) => new { e.Id, e.Name, e.EndUtc }).FirstOrDefaultAsync(ct)
            : null;
        // The open game play of this session: a lock screen that started again shows "Now: <game>" and follows it
        // (sorted in memory: SQLite cannot order by DateTimeOffset)
        var game = row.HasGame
            ? (await db.GamePlays.AsNoTracking().Where(p => p.DeviceId == deviceId && p.SessionId == s.Id && p.EndUtc == null)
                    .Join(db.Games.AsNoTracking(), p => p.GameId, g => g.Id, (p, g) => new { g.Id, g.Name, p.StartUtc }).ToListAsync(ct))
                .OrderByDescending(p => p.StartUtc).FirstOrDefault()
            : null;
        return new ClientSessionInfo
        {
            Id = s.Id, StartUtc = s.StartUtc, EndUtc = s.EndUtc ?? s.BalanceEndUtc, Paused = s.PausedUtc.HasValue, Prepaid = s.IsPrepaid,
            FromBalance = s.LimitToBalance, Tariff = tariff, Package = package,
            Username = user?.Username, DisplayName = user?.DisplayName, Balance = user?.Balance, Bonus = user?.BonusPoints,
            Order = order == null ? null : new ClientOrderInfo { Id = order.Id, Status = order.Status, Payment = order.Payment, Total = order.Total, Items = lines },
            Event = ev == null ? null : new ClientEventInfo { Id = ev.Id, Name = ev.Name, EndUtc = ev.EndUtc },
            Game = game == null ? null : new ClientGameInfo { Id = game.Id, Name = game.Name }
        };
    }
}
