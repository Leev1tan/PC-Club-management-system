using Cms.Client;
using Xunit;

namespace Cms.Client.Tests;

/// <summary>The lock screen data of a happy hour: the login offers of the server carry it, and older answers without it still read.</summary>
public class HappyHourOfferTests
{
    [Fact]
    public void The_login_offers_carry_the_happy_hour_of_the_zone_tariff()
    {
        const string json = """
            {"currency":"UAH","currencySymbol":"₴","tariff":{"id":"6f1c2a1e-0c7e-4a43-9f43-0f3b9c1f2a10","name":"Стандарт","pricePerHourNow":30,
             "ruleNow":"Щаслива година","happyHour":{"active":true,"name":"Щаслива година","start":"14:00","end":"16:00","pricePerHour":30,
             "normalPricePerHour":50,"fromUtc":"2026-11-30T12:00:00+00:00","untilUtc":"2026-11-30T14:00:00+00:00"}},"minutes":[],"packages":[]}
            """;
        var offers = new PipeResponse(200, json).As<LoginOffers>();

        var happy = offers?.Tariff?.HappyHour;
        Assert.NotNull(happy);
        Assert.True(happy!.Active);
        Assert.Equal(("Щаслива година", "14:00", "16:00", 30m, 50m), (happy.Name, happy.Start, happy.End, happy.PricePerHour, happy.NormalPricePerHour));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero), happy.UntilUtc);
    }

    [Fact]
    public void Login_offers_of_an_older_server_have_no_happy_hour()
    {
        const string json = """{"currency":"UAH","currencySymbol":"₴","tariff":{"id":"6f1c2a1e-0c7e-4a43-9f43-0f3b9c1f2a10","name":"Std","pricePerHourNow":50,"ruleNow":null}}""";
        var offers = new PipeResponse(200, json).As<LoginOffers>();
        Assert.NotNull(offers?.Tariff);
        Assert.Null(offers!.Tariff!.HappyHour);
    }
}
