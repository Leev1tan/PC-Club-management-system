namespace Cms.Server.Billing;

/// <summary>A happy hour of a tariff now or next: the rule name, its club-local window, its price and the price after it.</summary>
public sealed record HappyHourInfo(bool Active, string Name, string Start, string End, decimal PricePerHour, decimal NormalPricePerHour,
    DateTimeOffset FromUtc, DateTimeOffset UntilUtc);

/// <summary>
/// Happy hours (spec area 2). A happy hour is a time-of-day rule of a tariff with the flag IsHappyHour: the tariff rules
/// already price it (first matching rule wins), so there is no second price engine. This class only finds the happy
/// hour of now (or the next one within a day) for the PC map and the lock screen, and the happy-hour part of a charge
/// for the analytics (LedgerEntryEntity.HappyHourAmount).
/// </summary>
public static class HappyHours
{
    /// <summary>
    /// The part of a charged amount that happy-hour slices priced: amount x (list price of the happy slices / list price of
    /// all slices), rounded to 0.01, never above the amount. A discount or a minimum charge scales with the amount.
    /// </summary>
    public static decimal Part(PriceQuote? quote, decimal amount)
    {
        if (quote == null || amount <= 0) return 0m;
        var all = quote.Slices.Sum(s => s.Amount);
        var happy = quote.Slices.Where(s => s.HappyHour).Sum(s => s.Amount);
        if (all <= 0 || happy <= 0) return 0m;
        return Math.Min(amount, TariffCalculator.Round(amount * happy / all));
    }

    /// <summary>Null when the part is 0 (the column stays empty on rows without a happy hour).</summary>
    public static decimal? PartOrNull(PriceQuote? quote, decimal amount) => Part(quote, amount) is > 0 and var p ? p : null;

    /// <summary>The happy hour that runs now, else the next one that starts within 24 hours; null when there is none.</summary>
    public static HappyHourInfo? Find(TariffPricing tariff, DateTimeOffset utcNow, TimeZoneInfo zone)
    {
        if (!tariff.Rules.Any(r => r.HappyHour)) return null;
        var start = new DateTimeOffset(utcNow.UtcTicks - utcNow.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var slices = TariffCalculator.Slice(tariff, start, start.AddHours(48), zone);
        var index = slices.FindIndex(s => s.HappyHour && s.StartUtc <= start.AddHours(24));
        if (index < 0) return null;
        var first = slices[index];
        // A window can be cut into slices at midnight or a DST change: join the happy slices of the same rule
        var last = index;
        while (last + 1 < slices.Count && slices[last + 1].HappyHour && slices[last + 1].RuleName == first.RuleName) last++;
        var until = slices[last].EndUtc;
        var after = last + 1 < slices.Count ? slices[last + 1].PricePerHour : tariff.BasePricePerHour;
        var rule = tariff.Rules.First(r => r.HappyHour && r.Name == first.RuleName);
        return new HappyHourInfo(first.StartUtc <= utcNow, rule.Name, TariffCalculator.MinuteText(rule.StartMinute), TariffCalculator.MinuteText(rule.EndMinute),
            first.PricePerHour, after, first.StartUtc, until);
    }
}
