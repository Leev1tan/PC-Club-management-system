using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Controllers;

/// <summary>
/// Promo codes (spec area 2): the Owner and the Manager create them, turn them on or off and see their uses
/// (audited). A cashier applies a code at the start of a player session (POST /api/sessions, promoCode). A code
/// is never deleted: the uses point to it.
/// </summary>
[ApiController]
[Route("api/promo-codes")]
[Authorize(Policy = Policies.Management)]
public class PromoCodesController : ControllerBase
{
    private readonly CmsDbContext _db;
    private readonly AuditLogger _audit;
    private readonly ClubClock _clock;

    public PromoCodesController(CmsDbContext db, AuditLogger audit, ClubClock? clock = null)
    {
        _db = db;
        _audit = audit;
        _clock = clock ?? ClubClock.System();
    }

    private DateOnly Today => DateOnly.FromDateTime(_clock.ToLocal(_clock.UtcNow).DateTime);

    [HttpGet]
    public async Task<ActionResult<IEnumerable<PromoCodeView>>> List()
    {
        var codes = await _db.PromoCodes.AsNoTracking().OrderByDescending(p => p.Id).ToListAsync();
        var zones = await _db.Zones.AsNoTracking().ToDictionaryAsync(z => z.Id, z => z.Name);
        var today = Today;
        return Ok(codes.Select(c => View(c, zones, today)));
    }

    [HttpPost]
    public async Task<ActionResult<PromoCodeView>> Create([FromBody] PromoCodeInput req)
    {
        var result = await PromoCodes.CreateAsync(_db, req, User.Identity?.Name, _clock.UtcNow);
        if (!result.Ok) return result.Error!.ToActionResult();
        var c = result.Value!;
        var cur = await _db.CurrencySymbolAsync();
        await _audit.WriteAsync(AuditActions.PromoCreated, "promo_code", c.Id,
            $"Promo code {c.Code} created: {PromoCodes.Describe(c, cur)}" + Limits(c),
            new { c.Code, c.Kind, c.Value, c.ValidFrom, c.ValidTo, c.MaxUses, c.ZoneId, c.Enabled });
        return Ok(View(c, await _db.Zones.AsNoTracking().ToDictionaryAsync(z => z.Id, z => z.Name), Today));
    }

    [HttpPut("{id:long}")]
    public async Task<ActionResult<PromoCodeView>> Update(long id, [FromBody] PromoCodeChange req)
    {
        var before = await _db.PromoCodes.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        var result = await PromoCodes.UpdateAsync(_db, id, req);
        if (!result.Ok) return result.Error!.ToActionResult();
        var c = result.Value!;
        await _audit.WriteAsync(AuditActions.PromoUpdated, "promo_code", c.Id,
            $"Promo code {c.Code} changed: {(c.Enabled ? "on" : "off")}" + Limits(c),
            new
            {
                c.Code,
                before = before == null ? null : new { before.Enabled, before.ValidFrom, before.ValidTo, before.MaxUses, before.ZoneId },
                after = new { c.Enabled, c.ValidFrom, c.ValidTo, c.MaxUses, c.ZoneId }
            });
        return Ok(View(c, await _db.Zones.AsNoTracking().ToDictionaryAsync(z => z.Id, z => z.Name), Today));
    }

    /// <summary>The uses of a code, newest first (at most 200).</summary>
    [HttpGet("{id:long}/uses")]
    public async Task<ActionResult<IEnumerable<PromoUseView>>> Uses(long id)
    {
        if (!await _db.PromoCodes.AnyAsync(p => p.Id == id)) return NotFound();
        var uses = await _db.PromoRedemptions.AsNoTracking().Where(r => r.PromoCodeId == id).OrderByDescending(r => r.Id).Take(200).ToListAsync();
        var ids = uses.Select(u => u.UserId).Distinct().ToList();
        var names = await _db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Username);
        return Ok(uses.Select(u => new PromoUseView(u.Id, u.UserId, names.GetValueOrDefault(u.UserId) ?? "?", u.SessionId, u.Bonus, u.Discount,
            u.CreatedUtc, u.ActorUsername)));
    }

    private static string Limits(PromoCodeEntity c) =>
        (c.ValidFrom.HasValue || c.ValidTo.HasValue ? $", days {c.ValidFrom?.ToString("yyyy-MM-dd") ?? "…"} to {c.ValidTo?.ToString("yyyy-MM-dd") ?? "…"}" : "") +
        (c.MaxUses.HasValue ? $", at most {c.MaxUses} uses" : "") +
        (c.ZoneId.HasValue ? ", one zone only" : "");

    /// <summary>active | disabled | not_started | expired | used_up on the club day today.</summary>
    public static string StateOf(PromoCodeEntity c, DateOnly today) =>
        !c.Enabled ? "disabled"
        : c.ValidFrom is { } from && today < from ? "not_started"
        : c.ValidTo is { } to && today > to ? "expired"
        : c.MaxUses is { } max && c.UsedCount >= max ? "used_up"
        : "active";

    private static PromoCodeView View(PromoCodeEntity c, IReadOnlyDictionary<Guid, string> zones, DateOnly today) => new(
        c.Id, c.Code, c.Kind, c.Value, c.ValidFrom, c.ValidTo, c.MaxUses, c.UsedCount, c.ZoneId,
        c.ZoneId is { } z ? zones.GetValueOrDefault(z) : null, c.Enabled, StateOf(c, today), c.Note, c.CreatedUtc, c.CreatedBy);
}

public record PromoCodeView(long Id, string Code, string Kind, decimal Value, DateOnly? ValidFrom, DateOnly? ValidTo, int? MaxUses, int UsedCount,
    Guid? ZoneId, string? ZoneName, bool Enabled, string State, string? Note, DateTimeOffset CreatedUtc, string? CreatedBy);

public record PromoUseView(long Id, Guid UserId, string Username, Guid? SessionId, decimal Bonus, decimal Discount, DateTimeOffset CreatedUtc,
    string? ActorUsername);
