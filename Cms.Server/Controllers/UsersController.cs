using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Server.Devices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = Policies.FrontDesk)]
public class UsersController : ControllerBase
{
    private readonly CmsDbContext _db;
    private readonly PlayerLoginLimiter _limiter;
    private readonly AuditLogger _audit;
    private readonly ClubClock _clock;

    public UsersController(CmsDbContext db, PlayerLoginLimiter limiter, AuditLogger audit, ClubClock? clock = null)
    {
        _db = db;
        _limiter = limiter;
        _audit = audit;
        _clock = clock ?? ClubClock.System();
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<UserView>>> List()
    {
        // SQLite cannot ORDER BY DateTimeOffset — sort in memory
        var users = (await _db.Users.AsNoTracking().ToListAsync()).OrderByDescending(u => u.CreatedUtc).ToList();
        // The loyalty tier of every player (spend of the period from one query)
        var loyalty = await Loyalty.LoadAsync(_db);
        var spend = loyalty.Enabled ? await Loyalty.SpendByPlayerAsync(_db, Now, loyalty.PeriodDays) : new Dictionary<Guid, decimal>();
        return Ok(users.Select(u => new UserView(u.Id, u.Username, u.DisplayName, u.Balance, u.BonusPoints, u.CreatedUtc, u.Debt)
        {
            Tier = loyalty.Enabled ? Loyalty.TierFor(loyalty, spend.GetValueOrDefault(u.Id)).Tier?.Name : null
        }));
    }

    /// <summary>
    /// The player search of the dialogs (front desk): at least 2 characters; at most 20 players whose nickname or name
    /// contains the text in any case. Nicknames that start with the text come first, then names that start with it.
    /// Players have no phone number or card number, so the search does not look for them.
    /// </summary>
    [HttpGet("search")]
    public async Task<ActionResult<IEnumerable<UserView>>> Search([FromQuery] string? q, [FromQuery] int take = PlayerSearch.MaxResults)
    {
        var text = (q ?? string.Empty).Trim();
        if (text.Length < PlayerSearch.MinLength)
            return BadRequest(new { error = $"Type at least {PlayerSearch.MinLength} characters.", code = "search_too_short", args = new[] { PlayerSearch.MinLength.ToString() } });
        var ids = await PlayerSearch.FindAsync(_db, text, Math.Clamp(take, 1, PlayerSearch.MaxResults));
        var users = await _db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id);
        return Ok(ids.Where(users.ContainsKey).Select(id => users[id])
            .Select(u => new UserView(u.Id, u.Username, u.DisplayName, u.Balance, u.BonusPoints, u.CreatedUtc, u.Debt)));
    }

    /// <summary>The loyalty tier of a player now: spend of the period, the tier, the next tier and how much is missing.</summary>
    [HttpGet("{id:guid}/loyalty")]
    public async Task<ActionResult<PlayerLoyaltyView>> LoyaltyOf(Guid id)
    {
        if (!await _db.Users.AnyAsync(u => u.Id == id)) return NotFound();
        var settings = await Loyalty.LoadAsync(_db);
        var tier = await Loyalty.OfPlayerAsync(_db, id, Now, settings);
        return Ok(new PlayerLoyaltyView(settings.Enabled, settings.PeriodDays, tier?.Spend ?? 0m, tier?.Tier, tier?.Next, tier?.ToNext ?? 0m));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<UserView>> Get(Guid id)
    {
        var u = await _db.Users.FindAsync(id);
        if (u == null) return NotFound();
        return Ok(new UserView(u.Id, u.Username, u.DisplayName, u.Balance, u.BonusPoints, u.CreatedUtc, u.Debt));
    }

    /// <summary>Staff create a player account. A password or PIN is required for the lock-screen login.</summary>
    [HttpPost("register")]
    public async Task<ActionResult<UserView>> Register([FromBody] RegisterUserRequest req)
    {
        var username = (req.Username ?? string.Empty).Trim().ToLowerInvariant();
        if (username.Length is 0 or > 100)
            return BadRequest("Username is required (at most 100 characters)");
        var passwordError = Passwords.ValidatePlayerPassword(req.Password);
        if (passwordError != null) return BadRequest(passwordError);

        if (await _db.Users.AnyAsync(u => u.Username == username))
            return Conflict("Username already exists");

        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            Username = username,
            DisplayName = string.IsNullOrWhiteSpace(req.DisplayName) ? username : req.DisplayName.Trim(),
            PasswordHash = Passwords.Hash(req.Password!),
            Balance = 0,
            BonusPoints = 0,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(AuditActions.PlayerRegistered, "player", user.Id, $"Player @{user.Username} registered", new { user.Username });
        return Ok(new UserView(user.Id, user.Username, user.DisplayName, user.Balance, user.BonusPoints, user.CreatedUtc, user.Debt));
    }

    /// <summary>
    /// Player login on the lock screen. A password or PIN is always required: an account without one
    /// cannot log in until staff set it (POST /api/users/{id}/password). Old unsalted SHA-256 hashes
    /// are replaced by a salted hash at the first successful login.
    /// The limits and the counters of the player page (PlayerPortalController.Login): per client IP, per name (a lockout of
    /// the lock screens also counts; failures here never lock the club PCs) and all failures per minute.
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous] // player login on the lock screen (Cms.Launcher)
    [EnableRateLimiting(PlayerAuth.LoginRateLimitPolicy)]
    public async Task<ActionResult<UserView>> Login([FromBody] LoginRequest req)
    {
        var username = PlayerLoginLimiter.AccountKey(req.Username);
        var now = Now;
        if ((_limiter.WebBusyFor(now) ?? _limiter.LockedForAccount(username, now)) is { } wait)
            return StatusCode(StatusCodes.Status429TooManyRequests, $"Too many failed attempts. Try again in {(int)Math.Ceiling(wait.TotalMinutes)} min.");

        var user = username.Length == 0 ? null : await _db.Users.FirstOrDefaultAsync(u => u.Username == username);
        var check = PasswordCheck.Failed;
        if (user?.PasswordHash != null)
            check = Passwords.Verify(user.PasswordHash, req.Password);
        else
            Passwords.VerifyDummy(req.Password); // same time for unknown users and users without a password

        if (check == PasswordCheck.Failed)
        {
            _limiter.RecordAccountFailure(username, now);
            return Unauthorized("Invalid credentials");
        }

        _limiter.RecordAccountSuccess(username);
        if (check == PasswordCheck.SuccessRehashNeeded)
        {
            user!.PasswordHash = Passwords.Hash(req.Password!);
            await _db.SaveChangesAsync();
        }
        return Ok(new UserView(user!.Id, user.Username, user.DisplayName, user.Balance, user.BonusPoints, user.CreatedUtc, user.Debt));
    }

    /// <summary>Set or reset the password / PIN of a player (front desk).</summary>
    [HttpPost("{id:guid}/password")]
    public async Task<IActionResult> SetPassword(Guid id, [FromBody] SetPlayerPasswordRequest req)
    {
        var error = Passwords.ValidatePlayerPassword(req.Password);
        if (error != null) return BadRequest(error);
        var user = await _db.Users.FindAsync(id);
        if (user == null) return NotFound();
        user.PasswordHash = Passwords.Hash(req.Password!);
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(AuditActions.PlayerPasswordSet, "player", user.Id, $"Password / PIN of @{user.Username} set by staff");
        return NoContent();
    }

    private DateTimeOffset Now => _clock.UtcNow;
    private StaffActor? Actor => StaffActor.From(HttpContext?.User);

    private async Task<UserView> ViewAsync(Guid id)
    {
        var u = await _db.Users.AsNoTracking().FirstAsync(x => x.Id == id);
        return new UserView(u.Id, u.Username, u.DisplayName, u.Balance, u.BonusPoints, u.CreatedUtc, u.Debt);
    }

    /// <summary>
    /// Top-up at the desk in cash or by card (front desk). Cashback tiers (billing settings) add bonus
    /// in the same transaction; both are ledger rows.
    /// </summary>
    [HttpPost("{id:guid}/topup")]
    public async Task<ActionResult<UserView>> TopUp(Guid id, [FromBody] TopUpRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        if (req.Amount <= 0 || req.Amount > 100_000 || req.Amount != TariffCalculator.Round(req.Amount))
            return BillingErrors.BadAmount.ToActionResult();
        var method = PaymentMethods.Normalize(req.Method) ?? PaymentMethods.Cash;
        if (!PaymentMethods.IsDesk(method)) return BillingErrors.BadPaymentMethod.ToActionResult();
        var tiers = await BonusRules.LoadAsync(_db);
        var bonus = BonusRules.CashbackFor(tiers, req.Amount);
        var now = Now;
        // Loyalty: the tier of the player adds its bonus percent of the top-up (a row of its own)
        var tier = (await Loyalty.OfPlayerAsync(_db, id, now))?.Tier;
        var tierBonus = Loyalty.BonusFor(req.Amount, tier?.TopUpBonusPercent ?? 0m);

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            if (!await Wallet.CreditAsync(_db, id, req.Amount)) return NotFound();
            var description = string.IsNullOrWhiteSpace(req.Description) ? $"Поповнення балансу +{MoneyText.Of(req.Amount)} {cur}" : req.Description.Trim();
            await Ledger.AppendAsync(_db, new LedgerEntryEntity
            {
                UserId = id, Type = LedgerTypes.TopUp, Method = method, Amount = req.Amount,
                BalanceDelta = req.Amount, DeskAmount = req.Amount, Description = description
            }.Say(string.IsNullOrWhiteSpace(req.Description) ? LedgerMessages.TopUp(req.Amount) : null), Actor, now);
            if (bonus > 0)
            {
                await Wallet.CreditAsync(_db, id, 0m, bonus);
                var cashback = BonusRules.TierFor(tiers, req.Amount)!;
                await Ledger.AppendAsync(_db, new LedgerEntryEntity
                {
                    UserId = id, Type = LedgerTypes.BonusAccrual, Method = PaymentMethods.None, Amount = bonus, BonusDelta = bonus,
                    Description = $"Кешбек {cashback.Percent:0.##}% за поповнення {MoneyText.Of(req.Amount)} {cur}"
                }.Say(LedgerMessages.Cashback(cashback.Percent, req.Amount)), Actor, now);
            }
            if (tierBonus > 0)
            {
                await Wallet.CreditAsync(_db, id, 0m, tierBonus);
                await Ledger.AppendAsync(_db, new LedgerEntryEntity
                {
                    UserId = id, Type = LedgerTypes.BonusAccrual, Method = PaymentMethods.None, Amount = tierBonus, BonusDelta = tierBonus,
                    Description = $"Бонус рівня {tier!.Name} {tier.TopUpBonusPercent:0.##}% за поповнення {MoneyText.Of(req.Amount)} {cur}"
                }.Say(LedgerMessages.TierBonus(tier.Name, tier.TopUpBonusPercent, req.Amount)), Actor, now);
            }
            await _audit.WriteAsync(AuditActions.PlayerTopUp, "player", id,
                $"Balance top-up +{MoneyText.Of(req.Amount)} {cur} ({method})" + (bonus > 0 ? $", cashback +{MoneyText.Of(bonus)} {cur} bonus" : "") +
                (tierBonus > 0 ? $", tier {tier!.Name} +{MoneyText.Of(tierBonus)} {cur} bonus" : ""),
                new { amount = req.Amount, method, bonus, tier = tier?.Name, tierBonus, req.Description });
            await tx.CommitAsync();
        }
        return Ok(await ViewAsync(id));
    }

    /// <summary>
    /// Refund from the real balance in cash or by card (Owner, Manager), with a reason. Bonus is never
    /// paid out; the cashback of the refunded amount is taken back (at most the bonus left).
    /// </summary>
    [HttpPost("{id:guid}/refund")]
    [Authorize(Policy = Policies.Management)]
    public async Task<ActionResult<UserView>> Refund(Guid id, [FromBody] RefundRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        if (req.Amount <= 0 || req.Amount > 100_000 || req.Amount != TariffCalculator.Round(req.Amount))
            return BillingErrors.BadAmount.ToActionResult();
        var reason = CleanReason(req.Reason);
        if (reason == null) return BillingErrors.ReasonRequired.ToActionResult();
        var method = PaymentMethods.Normalize(req.Method) ?? PaymentMethods.Cash;
        if (!PaymentMethods.IsDesk(method)) return BillingErrors.BadPaymentMethod.ToActionResult();
        var now = Now;
        // The cashback and the tier bonus of the refunded amount are taken back (at most the bonus left)
        var refundTier = (await Loyalty.OfPlayerAsync(_db, id, now))?.Tier;
        var reversal = BonusRules.CashbackFor(await BonusRules.LoadAsync(_db), req.Amount) + Loyalty.BonusFor(req.Amount, refundTier?.TopUpBonusPercent ?? 0m);

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            if (!await Wallet.TryTakeAsync(_db, id, req.Amount, 0m))
            {
                if (!await _db.Users.AnyAsync(u => u.Id == id)) return NotFound();
                return BillingErrors.BalanceTooLow.ToActionResult();
            }
            await Ledger.AppendAsync(_db, new LedgerEntryEntity
            {
                UserId = id, Type = LedgerTypes.Refund, Method = method, Amount = req.Amount,
                BalanceDelta = -req.Amount, DeskAmount = -req.Amount, Reason = reason,
                Description = $"Повернення {MoneyText.Of(req.Amount)} {cur} ({(method == PaymentMethods.Card ? "на картку" : "готівкою")}): {reason}"
            }.Say(LedgerMessages.Refund(req.Amount, method, reason)), Actor, now);
            var taken = reversal > 0 ? await Wallet.TakeBonusUpToAsync(_db, id, reversal) : 0m;
            if (taken > 0)
            {
                await Ledger.AppendAsync(_db, new LedgerEntryEntity
                {
                    UserId = id, Type = LedgerTypes.BonusReversal, Method = PaymentMethods.None, Amount = taken, BonusDelta = -taken,
                    Reason = reason, Description = $"Скасування кешбеку за повернені {MoneyText.Of(req.Amount)} {cur}"
                }.Say(LedgerMessages.CashbackReversal(req.Amount)), Actor, now);
            }
            await _audit.WriteAsync(AuditActions.PlayerRefund, "player", id,
                $"Refund {MoneyText.Of(req.Amount)} {cur} ({method}): {reason}" + (taken > 0 ? $"; cashback -{MoneyText.Of(taken)} {cur} bonus" : ""),
                new { amount = req.Amount, method, reason, bonusReversed = taken });
            await tx.CommitAsync();
        }
        return Ok(await ViewAsync(id));
    }

    /// <summary>
    /// Correction with a mandatory reason (Owner, Manager): positive or negative, of the real balance
    /// (default) or of the bonus balance (target = bonus). It cannot take a balance below zero.
    /// </summary>
    [HttpPost("{id:guid}/adjust")]
    [Authorize(Policy = Policies.Management)]
    public async Task<ActionResult<UserView>> Adjust(Guid id, [FromBody] AdjustBalanceRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        if (req.Amount == 0 || Math.Abs(req.Amount) > 100_000 || req.Amount != TariffCalculator.Round(req.Amount))
            return BadRequest(new { error = "Amount must not be 0 (at most 100000)", code = "bad_amount" });
        var reason = CleanReason(req.Reason);
        if (reason == null) return BillingErrors.ReasonRequired.ToActionResult();
        var bonus = string.Equals(req.Target?.Trim(), "bonus", StringComparison.OrdinalIgnoreCase);
        if (!bonus && !string.IsNullOrWhiteSpace(req.Target) && !string.Equals(req.Target.Trim(), "balance", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Target must be balance or bonus", code = "bad_target" });
        var amount = Math.Abs(req.Amount);
        var now = Now;

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            var ok = req.Amount > 0
                ? await Wallet.CreditAsync(_db, id, bonus ? 0m : amount, bonus ? amount : 0m)
                : await Wallet.TryTakeAsync(_db, id, bonus ? 0m : amount, bonus ? amount : 0m);
            if (!ok)
            {
                if (!await _db.Users.AnyAsync(u => u.Id == id)) return NotFound();
                return BillingErrors.BalanceTooLow.ToActionResult();
            }
            await Ledger.AppendAsync(_db, new LedgerEntryEntity
            {
                UserId = id, Type = LedgerTypes.Adjustment, Method = PaymentMethods.None, Amount = amount,
                BalanceDelta = bonus ? 0m : req.Amount, BonusDelta = bonus ? req.Amount : 0m, Reason = reason,
                Description = $"Коригування {(bonus ? "бонусів" : "балансу")} {MoneyText.Signed(req.Amount)} {cur}: {reason}"
            }.Say(LedgerMessages.Adjust(bonus, req.Amount, reason)), Actor, now);
            await _audit.WriteAsync(bonus ? AuditActions.PlayerBonusAdjusted : AuditActions.PlayerBalanceAdjusted, "player", id,
                $"{(bonus ? "Bonus" : "Balance")} correction {MoneyText.Signed(req.Amount)} {cur}: {reason}", new { amount = req.Amount, target = bonus ? "bonus" : "balance", reason });
            await tx.CommitAsync();
        }
        return Ok(await ViewAsync(id));
    }

    /// <summary>
    /// The player pays off (part of) the debt: cash or card at the desk (needs an open shift) or from
    /// the real balance. Never more than the debt.
    /// </summary>
    [HttpPost("{id:guid}/debt/pay")]
    public async Task<ActionResult<UserView>> PayDebt(Guid id, [FromBody] DebtPaymentRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        if (req.Amount <= 0 || req.Amount > 100_000 || req.Amount != TariffCalculator.Round(req.Amount))
            return BillingErrors.BadAmount.ToActionResult();
        var method = PaymentMethods.Normalize(req.Method) ?? PaymentMethods.Cash;
        if (method == string.Empty) return BillingErrors.BadPaymentMethod.ToActionResult();
        var fromBalance = method == PaymentMethods.Balance;
        var now = Now;

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            if (!await Wallet.TryReduceDebtAsync(_db, id, req.Amount, fromBalance))
            {
                var have = await Wallet.GetAccountsAsync(_db, id);
                if (have == null) return NotFound();
                return (have.Debt < req.Amount ? BillingErrors.DebtTooHigh.With(have.Debt) : BillingErrors.BalanceTooLow).ToActionResult();
            }
            await Ledger.AppendAsync(_db, new LedgerEntryEntity
            {
                UserId = id, Type = LedgerTypes.DebtPayment, Method = method, Amount = req.Amount, DebtDelta = -req.Amount,
                BalanceDelta = fromBalance ? -req.Amount : 0m, DeskAmount = fromBalance ? 0m : req.Amount,
                Description = $"Сплата боргу {MoneyText.Of(req.Amount)} {cur} ({(fromBalance ? "з балансу" : method == PaymentMethods.Card ? "карткою" : "готівкою")})"
            }.Say(LedgerMessages.DebtPay(req.Amount, fromBalance ? PaymentMethods.Balance : method ?? PaymentMethods.Cash)), Actor, now);
            var left = await Wallet.GetAccountsAsync(_db, id);
            await _audit.WriteAsync(AuditActions.PlayerDebtPaid, "player", id, $"Debt paid: {MoneyText.Of(req.Amount)} {cur} ({method}), {MoneyText.Of(left?.Debt)} {cur} left",
                new { amount = req.Amount, method, debtLeft = left?.Debt });
            await tx.CommitAsync();
        }
        return Ok(await ViewAsync(id));
    }

    /// <summary>Writes off (part of) the debt without money (Owner, Manager), with a reason.</summary>
    [HttpPost("{id:guid}/debt/writeoff")]
    [Authorize(Policy = Policies.Management)]
    public async Task<ActionResult<UserView>> WriteOffDebt(Guid id, [FromBody] DebtWriteOffRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        if (req.Amount <= 0 || req.Amount > 100_000 || req.Amount != TariffCalculator.Round(req.Amount))
            return BillingErrors.BadAmount.ToActionResult();
        var reason = CleanReason(req.Reason);
        if (reason == null) return BillingErrors.ReasonRequired.ToActionResult();
        var now = Now;

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            if (!await Wallet.TryReduceDebtAsync(_db, id, req.Amount, fromBalance: false))
            {
                var have = await Wallet.GetAccountsAsync(_db, id);
                if (have == null) return NotFound();
                return BillingErrors.DebtTooHigh.With(have.Debt).ToActionResult();
            }
            await Ledger.AppendAsync(_db, new LedgerEntryEntity
            {
                UserId = id, Type = LedgerTypes.DebtWriteOff, Method = PaymentMethods.None, Amount = req.Amount, DebtDelta = -req.Amount,
                Reason = reason, Description = $"Списання боргу {MoneyText.Of(req.Amount)} {cur}: {reason}"
            }.Say(LedgerMessages.DebtWriteOff(req.Amount, reason)), Actor, now);
            await _audit.WriteAsync(AuditActions.PlayerDebtWrittenOff, "player", id, $"Debt written off: {MoneyText.Of(req.Amount)} {cur}: {reason}",
                new { amount = req.Amount, reason });
            await tx.CommitAsync();
        }
        return Ok(await ViewAsync(id));
    }

    private static string? CleanReason(string? reason)
    {
        var r = reason?.Trim();
        if (string.IsNullOrEmpty(r) || r.Length < 3) return null;
        return r.Length > 300 ? r[..300] : r;
    }

    /// <summary>Ledger rows of a player, newest first (front desk: player card).</summary>
    [HttpGet("{id:guid}/ledger")]
    public async Task<ActionResult<IEnumerable<LedgerEntryView>>> LedgerHistory(Guid id, [FromQuery] int take = 100, [FromQuery] long? beforeId = null)
    {
        if (!await _db.Users.AnyAsync(u => u.Id == id)) return NotFound();
        var rows = await _db.Ledger.AsNoTracking()
            .Where(l => l.UserId == id && (beforeId == null || l.Id < beforeId))
            .OrderByDescending(l => l.Id)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync();
        return Ok(rows.Select(LedgerEntryView.From));
    }

    /// <summary>Cached balances against the sum of the player's ledger rows.</summary>
    [HttpGet("{id:guid}/ledger/check")]
    public async Task<ActionResult<LedgerCheckView>> LedgerCheck(Guid id)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        if (user == null) return NotFound();
        var mismatch = (await Ledger.ReconcileAsync(_db, id)).SingleOrDefault();
        var broken = await Ledger.CheckChainAsync(_db, id);
        return Ok(new LedgerCheckView(user.Balance, mismatch?.LedgerBalance ?? user.Balance,
            user.BonusPoints, mismatch?.LedgerBonus ?? user.BonusPoints, mismatch == null && broken == null, broken)
        {
            Debt = user.Debt,
            LedgerDebt = mismatch?.LedgerDebt ?? user.Debt
        });
    }

    /// <summary>Balance history in the format of earlier versions (now read from the ledger).</summary>
    [HttpGet("{id:guid}/transactions")]
    public async Task<ActionResult<IEnumerable<TransactionView>>> Transactions(Guid id)
    {
        var rows = await _db.Ledger.AsNoTracking()
            .Where(l => l.UserId == id)
            .OrderByDescending(l => l.Id)
            .Take(100)
            .ToListAsync();
        return Ok(rows.Select(t => new TransactionView(Guid.Empty, id, t.BalanceDelta + t.BonusDelta, t.Type, t.Description, t.CreatedUtc)));
    }
}

public record RegisterUserRequest(string? Username, string? Password, string? DisplayName);
public record LoginRequest(string? Username, string? Password);
public record SetPlayerPasswordRequest(string? Password);
/// <summary>Method: cash (default) or card.</summary>
public record TopUpRequest(decimal Amount, string? Description, string? Method = null);
/// <summary>Target: balance (default) or bonus.</summary>
public record AdjustBalanceRequest(decimal Amount, string? Reason, string? Target = null);
/// <summary>Method: cash (default) or card.</summary>
public record RefundRequest(decimal Amount, string? Method, string? Reason);
/// <summary>Ok: cached balances (and debt) equal the ledger sums and every BalanceAfter follows from the previous row (else BrokenRowId).</summary>
public record LedgerCheckView(decimal Balance, decimal LedgerBalance, decimal Bonus, decimal LedgerBonus, bool Ok, long? BrokenRowId = null)
{
    public decimal Debt { get; init; }
    public decimal LedgerDebt { get; init; }
}
/// <summary>Method: cash (default), card or balance (the player's real balance).</summary>
public record DebtPaymentRequest(decimal Amount, string? Method = null);
public record DebtWriteOffRequest(decimal Amount, string? Reason);

public record LedgerEntryView(
    long Id, DateTimeOffset CreatedUtc, Guid? UserId, string Type, string Method, decimal Amount,
    decimal BalanceDelta, decimal BonusDelta, decimal DeskAmount, decimal? BalanceAfter, decimal? BonusAfter,
    Guid? SessionId, Guid? PackageId, Guid? DeviceId, string? Description, string? Reason, string? ActorUsername)
{
    /// <summary>Shift that was open when the row was written.</summary>
    public long? ShiftId { get; init; }
    /// <summary>Change of the player's debt (+ recorded, - paid or written off) and the debt after the row.</summary>
    public decimal DebtDelta { get; init; }
    public decimal? DebtAfter { get; init; }
    /// <summary>Bar receipt of a bar sale or refund.</summary>
    public long? SaleId { get; init; }
    /// <summary>The description as a key and arguments for the admin UI (null in older rows: show Description).</summary>
    public string? MessageKey { get; init; }
    public string? MessageArgs { get; init; }

    public static LedgerEntryView From(LedgerEntryEntity l) => new(
        l.Id, l.CreatedUtc, l.UserId, l.Type, l.Method, l.Amount, l.BalanceDelta, l.BonusDelta, l.DeskAmount,
        l.BalanceAfter, l.BonusAfter, l.SessionId, l.PackageId, l.DeviceId, l.Description, l.Reason, l.ActorUsername)
    {
        ShiftId = l.ShiftId,
        SaleId = l.SaleId,
        DebtDelta = l.DebtDelta,
        DebtAfter = l.DebtAfter,
        MessageKey = l.MessageKey,
        MessageArgs = l.MessageArgs
    };
}
/// <summary>Debt: unpaid post-paid time on the player account (0 = none).</summary>
public record UserView(Guid Id, string Username, string DisplayName, decimal Balance, decimal BonusPoints, DateTimeOffset CreatedUtc, decimal Debt = 0)
{
    /// <summary>Name of the loyalty tier now (list only; null when loyalty is off or the player is below the lowest tier).</summary>
    public string? Tier { get; init; }
}
/// <summary>Enabled: the club uses tiers; Spend: real money spent in the last PeriodDays; ToNext: still to spend for Next.</summary>
public record PlayerLoyaltyView(bool Enabled, int PeriodDays, decimal Spend, LoyaltyTier? Tier, LoyaltyTier? Next, decimal ToNext);
public record TransactionView(Guid Id, Guid UserId, decimal Amount, string Type, string? Description, DateTimeOffset CreatedUtc);

/// <summary>
/// Players whose nickname or name contains a text, in any case (Cyrillic too), with no limit on the number of players that
/// match (review phase 23). PostgreSQL: ILIKE, the order and the page in the database. SQLite (single-PC installs) compares
/// in memory, because its LIKE and lower() fold only ASCII letters; it reads only the id, the nickname and the name.
/// </summary>
public static class PlayerSearch
{
    public const int MinLength = 2;
    public const int MaxResults = 20;

    /// <summary>Ids of at most <paramref name="take"/> matching players: nicknames that start with the text first, then names, then the rest.</summary>
    public static async Task<List<Guid>> FindAsync(CmsDbContext db, string text, int take, CancellationToken ct = default)
    {
        var lower = text.Trim().ToLowerInvariant();
        if (db.Database.IsNpgsql())
        {
            var starts = Escape(lower) + "%";
            return await Matching(db, lower)
                .OrderBy(u => EF.Functions.ILike(u.Username, starts, "\\") ? 0 : EF.Functions.ILike(u.DisplayName, starts, "\\") ? 1 : 2)
                .ThenBy(u => EF.Functions.Collate(u.Username, "C")) // the ordinal order, as in memory
                .Take(take).Select(u => u.Id).ToListAsync(ct);
        }
        return (await InMemoryAsync(db, lower, ct))
            .OrderBy(u => u.Username.ToLowerInvariant().StartsWith(lower, StringComparison.Ordinal) ? 0 : u.DisplayName.ToLowerInvariant().StartsWith(lower, StringComparison.Ordinal) ? 1 : 2)
            .ThenBy(u => u.Username, StringComparer.Ordinal)
            .Take(take).Select(u => u.Id).ToList();
    }

    /// <summary>The sessions of every player that matches: the filter of the sessions tab (PostgreSQL: a subquery).</summary>
    public static async Task<IQueryable<SessionEntity>> SessionsOfAsync(CmsDbContext db, IQueryable<SessionEntity> sessions, string text, CancellationToken ct = default)
    {
        var lower = text.Trim().ToLowerInvariant();
        if (db.Database.IsNpgsql())
        {
            var players = Matching(db, lower).Select(u => u.Id);
            return sessions.Where(s => s.UserId != null && players.Contains(s.UserId.Value));
        }
        var ids = (await InMemoryAsync(db, lower, ct)).Select(u => u.Id).ToList();
        return sessions.Where(s => s.UserId != null && ids.Contains(s.UserId.Value));
    }

    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static IQueryable<UserEntity> Matching(CmsDbContext db, string lower)
    {
        var pattern = "%" + Escape(lower) + "%";
        return db.Users.AsNoTracking().Where(u => EF.Functions.ILike(u.Username, pattern, "\\") || EF.Functions.ILike(u.DisplayName, pattern, "\\"));
    }

    private static async Task<List<(Guid Id, string Username, string DisplayName)>> InMemoryAsync(CmsDbContext db, string lower, CancellationToken ct) =>
        (await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username, u.DisplayName }).ToListAsync(ct))
            .Where(u => u.Username.ToLowerInvariant().Contains(lower) || u.DisplayName.ToLowerInvariant().Contains(lower))
            .Select(u => (u.Id, u.Username, u.DisplayName)).ToList();
}
