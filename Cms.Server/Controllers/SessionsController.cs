using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Controllers;

/// <summary>
/// Sessions: start (tariff or package), end, extend, pause / resume, transfer to another PC.
/// The rules and the money handling are in Billing/SessionService.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = Policies.FrontDesk)]
public class SessionsController : ControllerBase
{
    private readonly CmsDbContext _db;
    private readonly IDeviceRepository _devices;
    private readonly AuditLogger? _audit;
    private readonly ClubClock _clock;

    public SessionsController(CmsDbContext db, IDeviceRepository devices, AuditLogger? audit = null, ClubClock? clock = null)
    {
        _db = db;
        _devices = devices;
        _audit = audit;
        _clock = clock ?? ClubClock.System();
    }

    private SessionService Service => new(_db, _devices, _clock, _audit, StaffActor.From(HttpContext?.User))
    {
        CanGiveFreeTime = HttpContext?.User is { } u && (u.IsInRole(StaffRoles.Owner) || u.IsInRole(StaffRoles.Manager)),
        CanOverrideReservation = HttpContext?.User is { } m && (m.IsInRole(StaffRoles.Owner) || m.IsInRole(StaffRoles.Manager))
    };

    /// <summary>
    /// Start a session:
    ///  - packageId: a package of the PC's zone (fixed price; ends after its duration or at its cut-off);
    ///  - durationMinutes: prepaid tariff time (price per time-of-day rule, taken now);
    ///  - neither: open-ended, billed at the end.
    /// paymentMethod: balance (default for players; bonus first unless useBonus = false), cash or card
    /// (at the desk; walk-in guests always pay at the desk, default cash).
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<SessionDetailView>> Start([FromBody] StartSessionRequest req)
    {
        var result = await Service.StartAsync(req);
        if (!result.Ok) return result.Error!.ToActionResult();
        return Ok((await ViewsAsync(new[] { result.Value! })).Single());
    }

    /// <summary>
    /// The price of a start before the start, by the same rules (tariff or package of the zone, happy hour, loyalty
    /// discount or promo code, payment split, balances after); changes nothing. Errors as for the start (409
    /// session_into_reservation gives the latest end and the most minutes).
    /// </summary>
    [HttpPost("quote")]
    public async Task<ActionResult<StartQuote>> Quote([FromBody] StartSessionRequest req)
    {
        var result = await Service.QuoteStartAsync(req);
        return result.Ok ? Ok(result.Value) : result.Error!.ToActionResult();
    }

    /// <summary>
    /// End a session. Open-ended sessions are billed now per segment and time-of-day rule, taken from
    /// the player balances (never below zero); the rest is due at the desk (AmountDue), paid with
    /// deskMethod cash (default) or card, or recorded as the player's debt with deskMethod debt
    /// (DebtRecorded); paymentMethod cash | card puts everything at the desk.
    /// Ending the same session twice at once charges once.
    /// </summary>
    [HttpPost("{id:guid}/end")]
    public async Task<ActionResult<SessionDetailView>> End(Guid id, [FromBody] EndSessionRequest? req = null)
    {
        var result = await Service.EndAsync(id, req);
        if (!result.Ok) return result.Error!.ToActionResult();
        var view = (await ViewsAsync(new[] { result.Value!.Session })).Single();
        return Ok(view with
        {
            AmountDue = result.Value.AmountDue,
            PaidFromBalance = result.Value.FromBalances.FromBalance,
            PaidFromBonus = result.Value.FromBalances.FromBonus,
            DebtRecorded = result.Value.Debt
        });
    }

    /// <summary>Extend a prepaid or package session by N minutes at its tariff (never past a package cut-off).</summary>
    [HttpPost("{id:guid}/extend")]
    public async Task<ActionResult<SessionDetailView>> Extend(Guid id, [FromBody] ExtendSessionRequest req)
    {
        var result = await Service.ExtendAsync(id, req);
        if (!result.Ok) return result.Error!.ToActionResult();
        return Ok((await ViewsAsync(new[] { result.Value! })).Single());
    }

    /// <summary>Pause: the time stops and the PC locks.</summary>
    [HttpPost("{id:guid}/pause")]
    public async Task<ActionResult<SessionDetailView>> Pause(Guid id)
    {
        var result = await Service.PauseAsync(id);
        if (!result.Ok) return result.Error!.ToActionResult();
        return Ok((await ViewsAsync(new[] { result.Value! })).Single());
    }

    /// <summary>
    /// Resume: the time runs again; the end moves by the paused time (never past a cut-off). 409 session_into_reservation
    /// when the moved end runs into the hold of a later reservation (the body may carry the override of a manager).
    /// </summary>
    [HttpPost("{id:guid}/resume")]
    public async Task<ActionResult<SessionDetailView>> Resume(Guid id, [FromBody] ResumeSessionRequest? req = null)
    {
        var result = await Service.ResumeAsync(id, req);
        if (!result.Ok) return result.Error!.ToActionResult();
        return Ok((await ViewsAsync(new[] { result.Value! })).Single());
    }

    /// <summary>
    /// Price difference of a move to another PC, without changing anything. overrideReservation=true: the price of a move
    /// that the owner or a manager overrides (pc_reserved, pc_event, session_into_reservation); no reason is needed here.
    /// </summary>
    [HttpGet("{id:guid}/transfer-quote")]
    public async Task<ActionResult<TransferQuote>> TransferQuote(Guid id, [FromQuery] Guid targetDeviceId, [FromQuery] bool overrideReservation = false)
    {
        var result = await Service.QuoteTransferAsync(id, targetDeviceId, overrideReservation);
        if (!result.Ok) return result.Error!.ToActionResult();
        return Ok(result.Value);
    }

    /// <summary>Move an active session to a free PC (same zone, or another zone with the price difference).</summary>
    [HttpPost("{id:guid}/transfer")]
    public async Task<ActionResult<SessionDetailView>> Transfer(Guid id, [FromBody] TransferSessionRequest req)
    {
        var result = await Service.TransferAsync(id, req);
        if (!result.Ok) return result.Error!.ToActionResult();
        var view = (await ViewsAsync(new[] { result.Value.Session })).Single();
        return Ok(view with { Surcharge = result.Value.Quote.Surcharge });
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<SessionDetailView>>> List([FromQuery] string? status)
    {
        var q = _db.Sessions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
            q = q.Where(s => s.Status == status);

        // SQLite cannot ORDER BY DateTimeOffset — sort in memory
        var sessions = (await q.ToListAsync()).OrderByDescending(s => s.StartUtc).Take(200).ToList();
        return Ok(await ViewsAsync(sessions));
    }

    /// <summary>
    /// The sessions tab: newest first, one page (pageSize 1-100) and the total. Filters: status (active, ended), player
    /// (nickname or name contains), pc (PC name contains), from and to (club dates yyyy-MM-dd of the start, both inclusive).
    /// </summary>
    [HttpGet("search")]
    public async Task<ActionResult<SessionPage>> Search([FromQuery] string? status = null, [FromQuery] string? player = null, [FromQuery] string? pc = null,
        [FromQuery] string? from = null, [FromQuery] string? to = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        var range = ClubDates.Range(from, to, _clock, 3660);
        if (range == null) return BillingErrors.BadRange.ToActionResult();
        var (fromUtc, toUtc) = range.Value;
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);
        var q = _db.Sessions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(s => s.Status == status.Trim().ToLower());
        if (!string.IsNullOrWhiteSpace(player)) q = await PlayerSearch.SessionsOfAsync(_db, q, player);
        if (!string.IsNullOrWhiteSpace(pc))
        {
            var text = pc.Trim().ToLowerInvariant();
            var ids = (await _db.Devices.AsNoTracking().Select(d => new { d.Id, d.Hostname }).ToListAsync())
                .Where(d => d.Hostname.ToLowerInvariant().Contains(text)).Select(d => d.Id).ToList();
            q = q.Where(s => ids.Contains(s.DeviceId));
        }
        int total;
        List<SessionEntity> rows;
        if (_db.Database.IsNpgsql())
        {
            if (fromUtc.HasValue) q = q.Where(s => s.StartUtc >= fromUtc.Value);
            if (toUtc.HasValue) q = q.Where(s => s.StartUtc < toUtc.Value);
            total = await q.CountAsync();
            rows = await q.OrderByDescending(s => s.StartUtc).ThenByDescending(s => s.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        }
        else
        {
            // SQLite cannot compare or order DateTimeOffset values: the dates and the order are done in memory
            var all = (await q.ToListAsync())
                .Where(s => (fromUtc == null || s.StartUtc >= fromUtc) && (toUtc == null || s.StartUtc < toUtc))
                .OrderByDescending(s => s.StartUtc).ThenByDescending(s => s.Id).ToList();
            total = all.Count;
            rows = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        }
        return Ok(new SessionPage(await ViewsAsync(rows), total, page, pageSize));
    }

    [HttpGet("active")]
    public async Task<ActionResult<IEnumerable<SessionDetailView>>> Active()
    {
        // SQLite cannot ORDER BY DateTimeOffset — sort in memory
        var sessions = (await _db.Sessions.AsNoTracking()
            .Where(s => s.Status == "active")
            .ToListAsync())
            .OrderByDescending(s => s.StartUtc).ToList();
        return Ok(await ViewsAsync(sessions));
    }

    /// <summary>
    /// Revenue (PC time + bar net, from the ledger) of today, the last 7 and the last 30 club days: the
    /// same numbers as the analytics (GET /api/analytics). Until phase 4 it was the cost of the ended
    /// sessions per UTC day, week and calendar month.
    /// </summary>
    [HttpGet("revenue")]
    [Authorize(Policy = Policies.Management)]
    public async Task<ActionResult<RevenueSummary>> Revenue()
    {
        var (today, week, month) = await Cms.Server.Analytics.AnalyticsService.RevenueAsync(_db, _clock, HttpContext?.RequestAborted ?? CancellationToken.None);
        return Ok(new RevenueSummary(today, week, month, await _db.CurrencySymbolAsync()));
    }

    /// <summary>Views with names; active open-ended sessions get their cost so far.</summary>
    private async Task<List<SessionDetailView>> ViewsAsync(IReadOnlyList<SessionEntity> sessions)
    {
        var tariffIds = sessions.Where(s => s.TariffId.HasValue).Select(s => s.TariffId!.Value).Distinct().ToList();
        var tariffs = await _db.Tariffs.AsNoTracking().Where(t => tariffIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id);
        var userIds = sessions.Where(s => s.UserId.HasValue).Select(s => s.UserId!.Value).Distinct().ToList();
        var users = await _db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id);
        var deviceIds = sessions.Select(s => s.DeviceId).Distinct().ToList();
        var devices = await _db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id);
        var packageIds = sessions.Where(s => s.PackageId.HasValue).Select(s => s.PackageId!.Value).Distinct().ToList();
        var packages = await _db.Packages.AsNoTracking().Where(p => packageIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id);

        var now = _clock.UtcNow;
        var service = new SessionService(_db, _devices, _clock);
        var views = new List<SessionDetailView>(sessions.Count);
        foreach (var s in sessions)
        {
            var tariff = s.TariffId.HasValue && tariffs.TryGetValue(s.TariffId.Value, out var t) ? t : null;
            decimal? currentCost = null;
            if (s.Status == "active" && !s.IsPrepaid)
                currentCost = (await service.QuotePlayedAsync(s, null, s.PausedUtc ?? now))?.Total is { } total ? Loyalty.Apply(total, s.DiscountPercent) : null;
            views.Add(new SessionDetailView(
                s.Id, s.DeviceId, devices.TryGetValue(s.DeviceId, out var d) ? d.Hostname : null,
                s.TariffId, tariff?.Name, tariff?.PricePerHour,
                s.UserId, s.UserId.HasValue && users.TryGetValue(s.UserId.Value, out var u) ? u.Username : null,
                s.StartUtc, s.EndUtc, s.Status, s.TotalCost, s.IsPrepaid)
            {
                PackageId = s.PackageId,
                PackageName = s.PackageId.HasValue && packages.TryGetValue(s.PackageId.Value, out var p) ? p.Name : null,
                PausedUtc = s.PausedUtc,
                CutoffUtc = s.CutoffUtc,
                PaymentMethod = s.PaymentMethod,
                PaidMinutes = s.PaidMinutes,
                CurrentCost = currentCost,
                LimitToBalance = s.LimitToBalance,
                BalanceEndUtc = s.BalanceEndUtc
            });
        }
        return views;
    }
}

/// <summary>
/// DurationMinutes: prepaid tariff minutes (null/0 = open-ended); PackageId: a package instead of a tariff.
/// PaymentMethod: balance | cash | card (default: balance for players, cash for guests), or free
/// (Owner, Manager; prepaid only; Reason required; audited as session.free_time).
/// UseBonus: spend the bonus balance first (PC time only).
/// </summary>
/// LimitToBalance: an open-ended session of a player that ends when the balances are used up (player login).
/// OverrideReservation: start on a PC held for a reservation of someone else, or run into the hold of a later reservation
/// of the PC (Owner, Manager; audited); the second needs OverrideReason (at least 3 characters).
public record StartSessionRequest(Guid DeviceId, Guid? TariffId, Guid? UserId, int? DurationMinutes,
    Guid? PackageId = null, string? PaymentMethod = null, bool UseBonus = true, string? Reason = null, bool LimitToBalance = false,
    bool OverrideReservation = false, string? PromoCode = null, string? OverrideReason = null);
/// <summary>
/// PaymentMethod as for the start; free needs Owner or Manager and a Reason. OverrideReservation with OverrideReason:
/// the extension may run into the hold of a later reservation of the PC (Owner, Manager; audited).
/// </summary>
public record ExtendSessionRequest(int Minutes, string? PaymentMethod = null, bool UseBonus = true, string? Reason = null,
    bool OverrideReservation = false, string? OverrideReason = null);
/// <summary>
/// Open-ended sessions: PaymentMethod balance (default for players: bonus first unless UseBonus = false,
/// then the real balance; the rest at the desk with DeskMethod cash | card, default cash, or with
/// DeskMethod debt on the player account) or cash | card (all at the desk; guests always).
/// </summary>
public record EndSessionRequest(string? PaymentMethod = null, bool UseBonus = true, string? DeskMethod = null);
/// <summary>OverrideReservation with OverrideReason: the resumed session may run into the hold of a later reservation of the PC (Owner, Manager; audited).</summary>
public record ResumeSessionRequest(bool OverrideReservation = false, string? OverrideReason = null);
/// <summary>
/// OverrideReservation: move to a PC held for a reservation of someone else, or run into the hold of a later reservation
/// of the target PC (Owner, Manager; audited); the second needs OverrideReason (at least 3 characters).
/// </summary>
public record TransferSessionRequest(Guid TargetDeviceId, string? PaymentMethod = null, bool UseBonus = true, bool OverrideReservation = false,
    string? OverrideReason = null);

public record SessionDetailView(
    Guid Id, Guid DeviceId, string? DeviceHostname,
    Guid? TariffId, string? TariffName, decimal? PricePerHour,
    Guid? UserId, string? Username,
    DateTimeOffset StartUtc, DateTimeOffset? EndUtc, string Status,
    decimal TotalCost, bool IsPrepaid,
    decimal AmountDue = 0) // End: part of the cost that the balance did not cover (pay at the desk)
{
    public Guid? PackageId { get; init; }
    public string? PackageName { get; init; }
    /// <summary>Set while paused (the time stands still; remaining = EndUtc - PausedUtc).</summary>
    public DateTimeOffset? PausedUtc { get; init; }
    /// <summary>Hard end of a package window (night pack).</summary>
    public DateTimeOffset? CutoffUtc { get; init; }
    public string? PaymentMethod { get; init; }
    public int? PaidMinutes { get; init; }
    /// <summary>Active open-ended sessions: price of the time played so far.</summary>
    public decimal? CurrentCost { get; init; }
    /// <summary>Open-ended session that ends when the balances are used up, and when that is at the current prices.</summary>
    public bool LimitToBalance { get; init; }
    public DateTimeOffset? BalanceEndUtc { get; init; }
    public decimal PaidFromBalance { get; init; }
    public decimal PaidFromBonus { get; init; }
    /// <summary>Transfer: price difference paid for the move.</summary>
    public decimal Surcharge { get; init; }
    /// <summary>End with deskMethod debt: the part recorded on the player account.</summary>
    public decimal DebtRecorded { get; init; }
}

/// <summary>One page of the sessions tab (newest first) and the number of all sessions that match the filters.</summary>
public record SessionPage(IReadOnlyList<SessionDetailView> Items, int Total, int Page, int PageSize);

/// <summary>Today, Week = the last 7 club days, Month = the last 30 club days; Currency = the symbol.</summary>
public record RevenueSummary(decimal Today, decimal Week, decimal Month, string Currency);
