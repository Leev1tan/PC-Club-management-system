using System.Text.Json;
using Cms.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Pos;

/// <summary>
/// Club setting of the receipt refunds (Owner; ClubSettings key pos.refunds, JSON):
///   OwnerAfterDays (30) - a receipt older than this many days needs the owner for a refund (a manager refunds the younger ones)
/// </summary>
public sealed record RefundSettings
{
    public const int MaxDays = 3650;
    public int OwnerAfterDays { get; init; } = 30;

    public static readonly RefundSettings Default = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string? Validate() => OwnerAfterDays is < 1 or > MaxDays ? $"The days must be 1 to {MaxDays}." : null;

    public static async Task<RefundSettings> LoadAsync(CmsDbContext db, CancellationToken ct = default)
    {
        var json = await db.ClubSettings.AsNoTracking().Where(s => s.Key == ClubSettingKeys.Refunds).Select(s => s.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            var settings = JsonSerializer.Deserialize<RefundSettings>(json, Json) ?? Default;
            return settings.Validate() == null ? settings : Default;
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>Stores the settings (the caller audits). Returns the settings that were stored before.</summary>
    public static async Task<RefundSettings> SaveAsync(CmsDbContext db, RefundSettings settings, string? by, DateTimeOffset now, CancellationToken ct = default)
    {
        var before = await LoadAsync(db, ct);
        var row = await db.ClubSettings.FirstOrDefaultAsync(s => s.Key == ClubSettingKeys.Refunds, ct);
        if (row == null)
        {
            row = new ClubSettingEntity { Key = ClubSettingKeys.Refunds };
            db.ClubSettings.Add(row);
        }
        row.Value = JsonSerializer.Serialize(settings, Json);
        row.UpdatedUtc = now;
        row.UpdatedBy = by;
        await db.SaveChangesAsync(ct);
        return before;
    }
}
