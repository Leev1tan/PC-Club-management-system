using System.Text.Json;
using System.Text.RegularExpressions;
using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Cms.Server.Tests.BillingTestKit;

namespace Cms.Server.Tests;

/// <summary>
/// New ledger and audit rows store a message key and its arguments, which the admin UI translates (UX review open 5).
/// Old rows keep their text and their hash; the hash of a new audit row covers the key and the arguments.
/// </summary>
public sealed class MessageKeyTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 10)); // Monday 10:00: Standard 45/h
    private readonly Guid _pc;

    public MessageKeyTests()
    {
        using var db = _testDb.NewContext();
        var zone = Guid.NewGuid();
        db.Zones.Add(new ZoneEntity { Id = zone, Name = "Standard" });
        var std = Standard(zone);
        std.Tariff.IsDefault = true;
        db.Tariffs.Add(std.Tariff);
        db.TariffRules.AddRange(std.Rules);
        _pc = Guid.NewGuid();
        db.Devices.Add(new DeviceEntity { Id = _pc, Hostname = "STD-01", DeviceKey = "k", Status = "approved", ZoneId = zone });
        db.SaveChanges();
    }

    public void Dispose() => _testDb.Dispose();

    [Fact]
    public async Task A_session_writes_keys_and_arguments_into_the_ledger_and_the_audit_log()
    {
        await using var db = _testDb.NewContext();
        var user = new UserEntity { Id = Guid.NewGuid(), Username = "taras", DisplayName = "Тарас" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await Wallet.CreditAsync(db, user.Id, 100m);
        await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = user.Id, Type = LedgerTypes.TopUp, Method = PaymentMethods.None, Amount = 100m, BalanceDelta = 100m },
            null, _clock.UtcNow);
        // A row of an older version: no key (canonical v1, its hash never changes)
        await AuditChain.AppendAsync(db, new AuditLogEntity { CreatedUtc = _clock.UtcNow, Action = "auth.login", Summary = "old row" });

        var audit = new AuditLogger(db, new HttpContextAccessor());
        var started = await new SessionService(db, new EfDeviceRepository(db), _clock, audit).StartAsync(new StartSessionRequest(_pc, null, user.Id, 60));
        Assert.True(started.Ok, started.Error?.Message);
        await audit.WriteAsync(AuditActions.DeviceCommand, "device", _pc, "Command lock sent to STD-01", new { device = "STD-01", type = "lock" });

        var charge = await db.Ledger.AsNoTracking().SingleAsync(l => l.Type == LedgerTypes.SessionCharge);
        Assert.Equal("l.session", charge.MessageKey);
        var args = JsonDocument.Parse(charge.MessageArgs!).RootElement;
        Assert.Equal(("STD-01", 60, 45m), (args.GetProperty("host").GetString(), args.GetProperty("minutes").GetInt32(), args.GetProperty("amount").GetDecimal()));
        Assert.StartsWith("Сесія на STD-01", charge.Description); // the text in the club language stays

        var rows = await db.AuditLog.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        Assert.Null(rows[0].MessageKey);
        Assert.StartsWith("[\"v1\"", AuditChain.Canonical(rows[0]));
        var start = rows.Single(a => a.Action == AuditActions.SessionStarted);
        Assert.Equal("a.session.started+a.p.paid", start.MessageKey);
        Assert.Equal("balance", JsonDocument.Parse(start.MessageArgs!).RootElement.GetProperty("method").GetString());
        var command = rows.Single(a => a.Action == AuditActions.DeviceCommand);
        Assert.Equal(("a.device.command", null), (command.MessageKey, command.MessageArgs)); // the UI takes the details as the arguments
        Assert.True((await AuditChain.VerifyAsync(db)).Ok);

        // The hash covers the key and the arguments: a change of either, or a removed key, breaks it
        Assert.StartsWith("[\"v2\"", AuditChain.Canonical(start));
        Assert.Equal(start.Hash, AuditChain.Compute(start.PrevHash!, start));
        var changedArgs = Copy(start, a => a.MessageArgs = a.MessageArgs!.Replace("balance", "cash"));
        var changedKey = Copy(start, a => a.MessageKey = "a.session.started");
        var noKey = Copy(start, a => { a.MessageKey = null; a.MessageArgs = null; });
        Assert.All(new[] { changedArgs, changedKey, noKey }, a => Assert.NotEqual(start.Hash, AuditChain.Compute(start.PrevHash!, a)));
    }

    private static AuditLogEntity Copy(AuditLogEntity e, Action<AuditLogEntity> change)
    {
        var copy = new AuditLogEntity
        {
            Id = e.Id, CreatedUtc = e.CreatedUtc, ActorId = e.ActorId, ActorUsername = e.ActorUsername, ActorRole = e.ActorRole, Action = e.Action,
            TargetType = e.TargetType, TargetId = e.TargetId, Summary = e.Summary, DetailsJson = e.DetailsJson, Ip = e.Ip, PrevHash = e.PrevHash, Hash = e.Hash,
            MessageKey = e.MessageKey, MessageArgs = e.MessageArgs
        };
        change(copy);
        return copy;
    }

    [Fact]
    public void Every_message_key_of_the_server_has_a_text_in_both_languages_of_the_admin_ui()
    {
        var source = File.ReadAllText(RepoFile("admin-ui/app/i18n.ts"));
        var en = source.IndexOf("export const en", StringComparison.Ordinal);
        Assert.True(en > 0);
        var (uk, english) = (source[..en], source[en..]);
        foreach (var key in LedgerMessages.Keys.Concat(AuditMessages.Keys))
        {
            var pattern = new Regex("['\"]" + Regex.Escape(key) + "['\"]\\s*:");
            Assert.True(pattern.IsMatch(uk), $"uk text missing: {key}");
            Assert.True(pattern.IsMatch(english), $"en text missing: {key}");
        }
    }

    internal static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ClubManagementSystem.sln"))) return Path.Combine(dir.FullName, relative);
        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
