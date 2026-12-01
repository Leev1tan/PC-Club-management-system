using System.Security.Claims;
using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cms.Server.Controllers;

/// <summary>
/// Club settings (Owner only). The staff / emergency PIN of the lock screen is stored only as a
/// PBKDF2 hash; agents receive the hash with their heartbeat and the launcher verifies it offline.
/// The club currency changes only the display of money (amounts are never converted).
/// </summary>
[ApiController]
[Route("api/settings")]
[Authorize(Policy = Policies.OwnerOnly)]
public class SettingsController : ControllerBase
{
    private readonly CmsDbContext _db;
    private readonly DeviceEnrollmentOptions _enrollment;
    private readonly AuditLogger _audit;

    private readonly ClubClock _clock;

    public SettingsController(CmsDbContext db, DeviceEnrollmentOptions enrollment, AuditLogger audit, ClubClock? clock = null)
    {
        _db = db;
        _enrollment = enrollment;
        _audit = audit;
        _clock = clock ?? ClubClock.System();
    }

    [HttpGet]
    public async Task<ActionResult<SettingsView>> Get()
    {
        var pin = await _db.ClubSettings.FindAsync(KioskSettings.StaffPinHashKey);
        return Ok(new SettingsView(
            pin?.Value != null,
            pin?.Value != null ? pin.UpdatedUtc : null,
            _enrollment.TokenConfigured,
            _enrollment.AllowPendingRegistration)
        {
            Currency = CurrencyView.From(await _db.CurrencyAsync()),
            Currencies = ClubCurrency.All.Select(CurrencyView.From).ToList(),
            Language = await Cms.Server.Devices.ClubLanguage.LoadAsync(_db),
            Languages = ClientLanguages.All,
            RefundOwnerAfterDays = (await Cms.Server.Pos.RefundSettings.LoadAsync(_db)).OwnerAfterDays
        });
    }

    /// <summary>A receipt older than this many days (1-3650, default 30) needs the owner for a refund. Audited.</summary>
    [HttpPut("refunds")]
    public async Task<ActionResult<Cms.Server.Pos.RefundSettings>> SetRefunds([FromBody] Cms.Server.Pos.RefundSettings req)
    {
        if (req.Validate() is { } problem) return BadRequest(new { error = problem, code = "bad_refund_days" });
        var before = await Cms.Server.Pos.RefundSettings.SaveAsync(_db, req, User.Identity?.Name, _clock.UtcNow);
        if (before.OwnerAfterDays != req.OwnerAfterDays)
            await _audit.WriteAsync(AuditActions.RefundSettingsChanged, "setting", ClubSettingKeys.Refunds,
                $"Receipt refunds: the owner refunds receipts older than {before.OwnerAfterDays} -> {req.OwnerAfterDays} days",
                new { before = before.OwnerAfterDays, after = req.OwnerAfterDays });
        return Ok(req);
    }

    /// <summary>
    /// Language of the lock screens on the club PCs: uk or en. The PCs get it with the next heartbeat
    /// (within 5 s); a PC that never reached the server shows Ukrainian. Audited.
    /// </summary>
    [HttpPut("language")]
    public async Task<ActionResult<LanguageView>> SetLanguage([FromBody] SetLanguageRequest req)
    {
        var language = ClientLanguages.Find(req.Code);
        if (language == null)
            return BadRequest(new { error = "Language must be uk or en.", code = "bad_language" });
        var before = await Cms.Server.Devices.ClubLanguage.SaveAsync(_db, language, User.Identity?.Name, _clock.UtcNow);
        if (before != language)
            await _audit.WriteAsync(AuditActions.LanguageChanged, "setting", ClubSettingKeys.Language,
                $"Lock screen language changed: {before} -> {language}", new { before, after = language });
        return Ok(new LanguageView(language));
    }

    /// <summary>
    /// Club currency: UAH, EUR, USD or PLN. Changes only how money is shown and the CSV headers; the
    /// amounts in the database stay as they are (no conversion). Audited with the old and new currency.
    /// </summary>
    [HttpPut("currency")]
    public async Task<ActionResult<CurrencyView>> SetCurrency([FromBody] SetCurrencyRequest req)
    {
        var currency = ClubCurrency.Find(req.Code);
        if (currency == null)
            return BadRequest(new { error = "Currency must be UAH, EUR, USD or PLN.", code = "bad_currency" });
        var before = await ClubCurrency.SaveAsync(_db, currency, User.Identity?.Name, _clock.UtcNow);
        if (before.Code != currency.Code)
            await _audit.WriteAsync(AuditActions.CurrencyChanged, "setting", ClubSettingKeys.Currency,
                $"Club currency changed: {before.Code} ({before.Symbol}) -> {currency.Code} ({currency.Symbol}); amounts are not converted",
                new { before = before.Code, after = currency.Code });
        return Ok(CurrencyView.From(currency));
    }

    [HttpPut("staff-pin")]
    public async Task<IActionResult> SetStaffPin([FromBody] SetStaffPinRequest req)
    {
        var error = StaffPinHash.Validate(req.Pin);
        if (error != null) return BadRequest(new { error });

        var setting = await _db.ClubSettings.FindAsync(KioskSettings.StaffPinHashKey);
        if (setting == null)
        {
            setting = new ClubSettingEntity { Key = KioskSettings.StaffPinHashKey };
            _db.ClubSettings.Add(setting);
        }
        setting.Value = StaffPinHash.Create(req.Pin!);
        setting.UpdatedUtc = DateTimeOffset.UtcNow;
        setting.UpdatedBy = User.Identity?.Name;
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(AuditActions.StaffPinChanged, "setting", KioskSettings.StaffPinHashKey, "Staff PIN of the lock screens changed");
        return NoContent();
    }

    /// <summary>Remove the PIN: the lock screens then have no emergency unlock.</summary>
    [HttpDelete("staff-pin")]
    public async Task<IActionResult> DeleteStaffPin()
    {
        var setting = await _db.ClubSettings.FindAsync(KioskSettings.StaffPinHashKey);
        if (setting != null)
        {
            _db.ClubSettings.Remove(setting);
            await _db.SaveChangesAsync();
            await _audit.WriteAsync(AuditActions.StaffPinRemoved, "setting", KioskSettings.StaffPinHashKey, "Staff PIN removed: no emergency unlock");
        }
        return NoContent();
    }
}

public static class KioskSettings
{
    public const string StaffPinHashKey = "kiosk.staff_pin_hash";

    public static async Task<string?> GetStaffPinHashAsync(CmsDbContext db) =>
        (await db.ClubSettings.FindAsync(StaffPinHashKey))?.Value;
}

public record SetStaffPinRequest(string? Pin);
public record SetCurrencyRequest(string? Code);
public record SetLanguageRequest(string? Code);
public record LanguageView(string Code);
public record SettingsView(bool StaffPinConfigured, DateTimeOffset? StaffPinUpdatedUtc, bool EnrollmentTokenConfigured, bool AllowPendingRegistration)
{
    public CurrencyView? Currency { get; init; }
    public IReadOnlyList<CurrencyView> Currencies { get; init; } = Array.Empty<CurrencyView>();
    /// <summary>Lock screen language of the club PCs: uk or en.</summary>
    public string Language { get; init; } = ClientLanguages.Ukrainian;
    public IReadOnlyList<string> Languages { get; init; } = Array.Empty<string>();
    /// <summary>A receipt older than this many days needs the owner for a refund (Pos/RefundSettings).</summary>
    public int RefundOwnerAfterDays { get; init; } = 30;
}
