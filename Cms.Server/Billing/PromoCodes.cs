using System.Text.RegularExpressions;
using Cms.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Billing;

/// <summary>What a promo code gives (PromoCodeEntity.Kind).</summary>
public static class PromoKinds
{
    /// <summary>Percent discount on the PC time of the session (start price, extensions, post-paid time at the end).</summary>
    public const string Percent = "percent";
    /// <summary>Money onto the bonus balance (bonus pays only for PC time).</summary>
    public const string BonusMoney = "bonus_money";
    /// <summary>Minutes onto the bonus balance, as money: the list price of the minutes in the zone tariff of the PC, from now.</summary>
    public const string BonusMinutes = "bonus_minutes";

    public static readonly string[] All = { Percent, BonusMoney, BonusMinutes };
}

public static class PromoErrors
{
    private const int Conflict = StatusCodes.Status409Conflict;
    public static readonly BillingError BadPromo = new("bad_promo", "Wrong promo code values: {0}");
    public static readonly BillingError CodeExists = new("promo_code_exists", "A promo code with this text already exists.", Conflict);
    public static readonly BillingError NotFound = new("promo_not_found", "This promo code does not exist.", Conflict);
    public static readonly BillingError Disabled = new("promo_disabled", "This promo code is turned off.", Conflict);
    public static readonly BillingError NotStarted = new("promo_not_started", "This promo code is valid from {0}.", Conflict);
    public static readonly BillingError Expired = new("promo_expired", "This promo code was valid until {0}.", Conflict);
    public static readonly BillingError UsedUp = new("promo_used_up", "This promo code is used up.", Conflict);
    public static readonly BillingError AlreadyUsed = new("promo_already_used", "This player account used this promo code already.", Conflict);
    public static readonly BillingError OtherZone = new("promo_other_zone", "This promo code is valid only in the zone {0}.", Conflict);
    public static readonly BillingError NeedsPlayer = new("promo_needs_player", "A promo code needs a player account.");
    public static readonly BillingError NotForFreeTime = new("promo_free_time", "A promo code does not apply to free time.");
    public static readonly BillingError NotBetter = new("promo_not_better", "The loyalty discount of the player ({0}%) is the same or higher.", Conflict);
    public static readonly BillingError NoTariff = new("promo_no_tariff", "The zone of this PC has no tariff to price the bonus minutes.", Conflict);
}

/// <summary>Values of a new promo code (club days; Code is normalized).</summary>
public sealed record PromoCodeInput(string? Code, string? Kind, decimal Value, DateOnly? ValidFrom = null, DateOnly? ValidTo = null,
    int? MaxUses = null, Guid? ZoneId = null, bool Enabled = true, string? Note = null);

/// <summary>What staff may change after the creation (the code, the kind and the value stay: uses point to them).</summary>
public sealed record PromoCodeChange(bool Enabled, DateOnly? ValidFrom, DateOnly? ValidTo, int? MaxUses, Guid? ZoneId, string? Note);

/// <summary>
/// Promo codes (spec area 2). A cashier applies a code at the session start of a player account
/// (SessionService.StartAsync, StartSessionRequest.PromoCode). The use is ONE transaction with the session: the
/// conditional UPDATE of UsedCount (never above MaxUses; on PostgreSQL it locks the code row, so uses of one code run
/// one after the other), the redemption row (unique per code and account), the bonus credit, a ledger row of type
/// promo_use and the audit row promo.redeemed. A refused start changes nothing.
/// </summary>
public static partial class PromoCodes
{
    public const decimal MaxBonusMoney = 10_000m;
    public const int MaxBonusMinutes = 24 * 60;
    public const int MaxUsesLimit = 1_000_000;

    [GeneratedRegex("^[A-Z0-9_-]{3,32}$")]
    private static partial Regex CodePattern();

    /// <summary>Upper case without spaces around it; null for an empty value.</summary>
    public static string? Normalize(string? code)
    {
        var c = code?.Trim().ToUpperInvariant();
        return string.IsNullOrEmpty(c) ? null : c;
    }

    private static string? Check(string kind, decimal value, DateOnly? from, DateOnly? to, int? maxUses, string? note)
    {
        switch (kind)
        {
            case PromoKinds.Percent when value is < 1 or > 100 || value != Math.Round(value, 2):
                return "the percent is 1 to 100";
            case PromoKinds.BonusMoney when value is <= 0 or > MaxBonusMoney || value != TariffCalculator.Round(value):
                return $"the bonus is 0.01 to {MaxBonusMoney:0}";
            case PromoKinds.BonusMinutes when value is < 1 or > MaxBonusMinutes || value != Math.Floor(value):
                return $"the minutes are 1 to {MaxBonusMinutes}";
        }
        if (from.HasValue && to.HasValue && to < from) return "the last day is before the first day";
        if (maxUses is < 1 or > MaxUsesLimit) return "the most uses are 1 or more";
        if (note is { Length: > 200 }) return "the note has at most 200 characters";
        return null;
    }

    public static async Task<BillingResult<PromoCodeEntity>> CreateAsync(CmsDbContext db, PromoCodeInput input, string? actor, DateTimeOffset now,
        CancellationToken ct = default)
    {
        var code = Normalize(input.Code);
        if (code == null || !CodePattern().IsMatch(code)) return PromoErrors.BadPromo.With("the code has 3 to 32 characters A-Z, 0-9, - or _");
        var kind = input.Kind?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!PromoKinds.All.Contains(kind)) return PromoErrors.BadPromo.With("the kind is percent, bonus_money or bonus_minutes");
        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (Check(kind, input.Value, input.ValidFrom, input.ValidTo, input.MaxUses, note) is { } problem) return PromoErrors.BadPromo.With(problem);
        if (input.ZoneId is { } zoneId && !await db.Zones.AnyAsync(z => z.Id == zoneId, ct)) return PromoErrors.BadPromo.With("the zone does not exist");
        if (await db.PromoCodes.AnyAsync(p => p.Code == code, ct)) return PromoErrors.CodeExists;

        var entity = new PromoCodeEntity
        {
            Code = code, Kind = kind, Value = input.Value, ValidFrom = input.ValidFrom, ValidTo = input.ValidTo, MaxUses = input.MaxUses,
            ZoneId = input.ZoneId, Enabled = input.Enabled, Note = note, CreatedUtc = now, CreatedBy = actor
        };
        db.PromoCodes.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return PromoErrors.CodeExists; // the same code created at the same moment
        }
        return BillingResult<PromoCodeEntity>.Success(entity);
    }

    public static async Task<BillingResult<PromoCodeEntity>> UpdateAsync(CmsDbContext db, long id, PromoCodeChange change, CancellationToken ct = default)
    {
        var entity = await db.PromoCodes.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (entity == null) return new BillingError("promo_not_found", "Promo code not found", StatusCodes.Status404NotFound);
        var note = string.IsNullOrWhiteSpace(change.Note) ? null : change.Note.Trim();
        if (Check(entity.Kind, entity.Value, change.ValidFrom, change.ValidTo, change.MaxUses, note) is { } problem) return PromoErrors.BadPromo.With(problem);
        if (change.ZoneId is { } zoneId && !await db.Zones.AnyAsync(z => z.Id == zoneId, ct)) return PromoErrors.BadPromo.With("the zone does not exist");
        entity.Enabled = change.Enabled;
        entity.ValidFrom = change.ValidFrom;
        entity.ValidTo = change.ValidTo;
        entity.MaxUses = change.MaxUses;
        entity.ZoneId = change.ZoneId;
        entity.Note = note;
        await db.SaveChangesAsync(ct);
        return BillingResult<PromoCodeEntity>.Success(entity);
    }

    /// <summary>
    /// Checks a code for a player account and the zone of the PC on the club day <paramref name="today"/> (read only).
    /// The claim in the transaction checks the use count and the one use per account again.
    /// </summary>
    public static async Task<BillingResult<PromoCodeEntity>> CheckAsync(CmsDbContext db, string? text, Guid userId, Guid? zoneId, DateOnly today,
        CancellationToken ct = default)
    {
        var code = Normalize(text);
        var entity = code == null ? null : await db.PromoCodes.AsNoTracking().FirstOrDefaultAsync(p => p.Code == code, ct);
        if (entity == null) return PromoErrors.NotFound;
        if (!entity.Enabled) return PromoErrors.Disabled;
        if (entity.ValidFrom is { } from && today < from) return PromoErrors.NotStarted.With(from.ToString("yyyy-MM-dd"));
        if (entity.ValidTo is { } to && today > to) return PromoErrors.Expired.With(to.ToString("yyyy-MM-dd"));
        if (entity.MaxUses is { } max && entity.UsedCount >= max) return PromoErrors.UsedUp;
        if (entity.ZoneId is { } only && only != zoneId)
            return PromoErrors.OtherZone.With(await db.Zones.AsNoTracking().Where(z => z.Id == only).Select(z => z.Name).FirstOrDefaultAsync(ct) ?? "?");
        if (await db.PromoRedemptions.AnyAsync(r => r.PromoCodeId == entity.Id && r.UserId == userId, ct)) return PromoErrors.AlreadyUsed;
        return BillingResult<PromoCodeEntity>.Success(entity);
    }

    /// <summary>
    /// Counts one use inside the transaction of the session start: a conditional UPDATE (enabled, below MaxUses), then
    /// the one use per account. Null when the use is counted; else the error (the caller rolls the transaction back).
    /// </summary>
    public static async Task<BillingError?> ClaimAsync(CmsDbContext db, PromoCodeEntity code, Guid userId, CancellationToken ct = default)
    {
        var claimed = await db.PromoCodes
            .Where(p => p.Id == code.Id && p.Enabled && (p.MaxUses == null || p.UsedCount < p.MaxUses))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.UsedCount, p => p.UsedCount + 1), ct);
        if (claimed != 1)
            return await db.PromoCodes.AsNoTracking().AnyAsync(p => p.Id == code.Id && !p.Enabled, ct) ? PromoErrors.Disabled : PromoErrors.UsedUp;
        // The code row is locked now (PostgreSQL), so a use of the same account in another transaction is visible here
        if (await db.PromoRedemptions.AnyAsync(r => r.PromoCodeId == code.Id && r.UserId == userId, ct)) return PromoErrors.AlreadyUsed;
        return null;
    }

    /// <summary>
    /// One use of a code inside the caller's transaction (the session start; the demo seed without a session): the claim
    /// (use count, one use per account), the bonus onto the bonus balance, the ledger row promo_use, the redemption row and
    /// the audit row promo.redeemed. Null = done; else the error (the caller rolls the transaction back).
    /// </summary>
    public static async Task<BillingError?> RedeemAsync(CmsDbContext db, Cms.Server.Auth.AuditLogger? audit, StaffActor? actor, PromoCodeEntity promo,
        UserEntity user, Guid? sessionId, Guid? deviceId, string? hostname, decimal bonus, decimal discount, DateTimeOffset now, string cur,
        StaffUserEntity? auditActor = null, CancellationToken ct = default)
    {
        var refused = await ClaimAsync(db, promo, user.Id, ct);
        if (refused != null) return refused;
        if (bonus > 0) await Wallet.CreditAsync(db, user.Id, 0m, bonus, ct);
        var where = hostname != null ? $" ({hostname})" : "";
        var description = promo.Kind switch
        {
            PromoKinds.Percent => $"Промокод {promo.Code}: знижка {promo.Value:0.##}% на час ПК{where}" + (discount > 0 ? $" -{MoneyText.Of(discount)} {cur}" : ""),
            PromoKinds.BonusMinutes => $"Промокод {promo.Code}: {promo.Value:0} хв бонусом (+{MoneyText.Of(bonus)} {cur})",
            _ => $"Промокод {promo.Code}: +{MoneyText.Of(bonus)} {cur} бонусу"
        };
        var row = await Ledger.AppendAsync(db, new LedgerEntryEntity
        {
            UserId = user.Id, Type = LedgerTypes.PromoUse, Method = PaymentMethods.None, Amount = bonus > 0 ? bonus : discount,
            BonusDelta = bonus, SessionId = sessionId, DeviceId = deviceId, Description = description,
            ActorId = auditActor?.Id, ActorUsername = auditActor?.Username
        }.Say(Cms.Server.Auth.LedgerMessages.Promo(promo.Kind, promo.Code, promo.Value, hostname, bonus, discount)), actor, now, ct);
        db.PromoRedemptions.Add(new PromoRedemptionEntity
        {
            PromoCodeId = promo.Id, UserId = user.Id, SessionId = sessionId, LedgerEntryId = row.Id, Kind = promo.Kind, Value = promo.Value,
            Bonus = bonus, Discount = discount, CreatedUtc = now, ActorId = actor?.Id ?? auditActor?.Id, ActorUsername = actor?.Username ?? auditActor?.Username
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return PromoErrors.AlreadyUsed; // the unique index: one use per account
        }
        if (audit != null)
            await audit.WriteAsync(Cms.Server.Auth.AuditActions.PromoRedeemed, "promo_code", promo.Id,
                $"Promo code {promo.Code} used for @{user.Username}" + (hostname != null ? $" at the session start on {hostname}" : "") + $": {Describe(promo, cur)}" +
                (bonus > 0 && promo.Kind == PromoKinds.BonusMinutes ? $" (+{MoneyText.Of(bonus)} {cur})" : "") +
                (discount > 0 ? $" (-{MoneyText.Of(discount)} {cur})" : ""),
                new { code = promo.Code, kind = promo.Kind, value = promo.Value, bonus, discount, sessionId, player = user.Username, device = hostname },
                auditActor, ct);
        return null;
    }

    /// <summary>"20%", "+50.00 ₴ bonus", "60 min bonus" (audit text, English).</summary>
    public static string Describe(PromoCodeEntity code, string currency) => code.Kind switch
    {
        PromoKinds.Percent => $"-{code.Value:0.##}% on PC time",
        PromoKinds.BonusMoney => $"+{MoneyText.Of(code.Value)} {currency} bonus",
        _ => $"{code.Value:0} min bonus"
    };
}
