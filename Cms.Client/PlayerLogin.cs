using Cms.Shared;

namespace Cms.Client;

/// <summary>What a player can buy on this PC (the answer of GET /api/devices/{id}/login-offers).</summary>
public sealed class LoginOffers
{
    public string Currency { get; init; } = ClientCurrencies.Default;
    public string CurrencySymbol { get; init; } = "₴";
    public TariffOffer? Tariff { get; init; }
    public IReadOnlyList<MinutesOffer> Minutes { get; init; } = Array.Empty<MinutesOffer>();
    public IReadOnlyList<PackageOffer> Packages { get; init; } = Array.Empty<PackageOffer>();
}

public sealed record TariffOffer(Guid Id, string Name, decimal PricePerHourNow, string? RuleNow)
{
    /// <summary>The happy hour of the zone tariff now (Active) or the next one within 24 hours; null = none. Older servers send none.</summary>
    public HappyHourOffer? HappyHour { get; init; }
}

/// <summary>A happy hour of the login offers: the rule name, its club-local window "HH:mm", its price and the price after it.</summary>
public sealed record HappyHourOffer(bool Active, string Name, string Start, string End, decimal PricePerHour, decimal NormalPricePerHour,
    DateTimeOffset FromUtc, DateTimeOffset UntilUtc);
public sealed record MinutesOffer(int Minutes, decimal Price);
public sealed record PackageOffer(Guid Id, string Name, decimal Price, DateTimeOffset EndsAtUtc, int Minutes);

/// <summary>Answer of a successful player login.</summary>
public sealed record LoginResult(Guid SessionId, string Username, string DisplayName, decimal Balance, decimal Bonus, DateTimeOffset? EndUtc, bool FromBalance, string Offer);

/// <summary>Texts of the lock screen for the answers of the agent and the server.</summary>
public static class LoginMessages
{
    public static string For(PipeResponse r, LauncherTexts t)
    {
        var code = r.Code;
        if (r.Status == 401 || code == "login_failed") return t.WrongLogin;
        if (code == "login_locked") return LauncherTexts.Format(t.LoginLocked, r.FirstArg ?? "15");
        return code switch
        {
            "insufficient_balance" or "balance_too_low" => t.InsufficientBalance,
            "player_has_debt" => t.PlayerHasDebt,
            "player_busy" => LauncherTexts.Format(t.PlayerBusy, r.FirstArg ?? "?"),
            "pc_reserved" => LauncherTexts.Format(t.PcReserved, ReservationNotice.CleanName(r.Arg(0)), r.Arg(1) ?? "?"),
            "session_into_reservation" => LauncherTexts.Format(t.PcReservedLater, r.Arg(1) ?? "?", r.Arg(3) ?? "0"),
            "pc_event" => LauncherTexts.Format(t.PcEvent, EventNotice.CleanName(r.Arg(0)), r.Arg(1) ?? "?"),
            "session_into_event" => LauncherTexts.Format(t.PcEventLater, EventNotice.CleanName(r.Arg(0)), r.Arg(1) ?? "?", r.Arg(3) ?? "0"),
            "device_busy" => t.DeviceBusy,
            "no_tariff" => t.NoTariff,
            "bad_offer" or "package_not_found" or "package_inactive" or "package_other_zone" or "package_outside_window"
                or "package_not_today" or "package_window_ends" or "package_invalid" => t.PackageUnavailable,
            "agent_unavailable" or "agent_untrusted" or "agent_not_ready" or "agent_error" => t.AgentUnavailable,
            "server_unreachable" => t.NoConnection,
            "session_not_found" or "session_ended" or "session_no_player" => t.SessionGone,
            "order_already_open" => t.OrderOneOpen,
            "insufficient_balance_bar" or "order_balance_needs_player" => t.OrderBalanceLow,
            "orders_disabled" or "order_needs_session" or "order_not_found" or "order_not_open" or "order_preparing" => t.OrderNotAvailable,
            "out_of_stock" or "product_inactive" or "product_not_found" or "order_bad_lines" => t.OrderSoldOut,
            "order_too_much" => LauncherTexts.Format(t.OrderMax, r.FirstArg ?? "?"),
            _ => t.ServerError // a code the lock screen does not know: never shown raw (Windows test 2026-11-27, defect 9)
        };
    }
}

/// <summary>
/// Warnings before the end of the session: at 10, 5 and 1 minute left, each once. When the end moves
/// (an extension, a top-up for a session from the balance), the thresholds that lie behind are not
/// announced again; those ahead are announced when they come.
/// </summary>
public sealed class LowTimeWarnings
{
    public static readonly IReadOnlyList<int> Minutes = new[] { 10, 5, 1 };

    private DateTimeOffset? _end;
    private int _done = int.MaxValue;

    /// <summary>The threshold (minutes) to announce now, or null.</summary>
    public int? Check(DateTimeOffset? endUtc, DateTimeOffset now)
    {
        if (endUtc != _end)
        {
            _end = endUtc;
            _done = int.MaxValue;
            if (endUtc is { } changed)
            {
                var leftNow = changed - now;
                foreach (var m in Minutes.Where(m => leftNow <= TimeSpan.FromMinutes(m))) _done = Math.Min(_done, m);
            }
            return null;
        }
        if (endUtc is not { } end) return null;
        var left = end - now;
        if (left <= TimeSpan.Zero) return null;
        var due = Minutes.Where(m => left <= TimeSpan.FromMinutes(m)).DefaultIfEmpty(int.MaxValue).Min();
        if (due == int.MaxValue || due >= _done) return null;
        _done = due;
        return due;
    }
}

/// <summary>The line of the lock screen while the PC is held for a reservation ("Reserved for Taras at 18:00").</summary>
public static class ReservationNotice
{
    public const int MaxName = 20;

    /// <summary>The text, or null when the PC is not held. An event booking gives the event line (EventNotice).</summary>
    public static string? LockLine(ClientReservationInfo? info, LauncherTexts t, DateTimeOffset? now = null)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.StartLocal)) return null;
        if (info.IsEvent) return EventNotice.LockLine(info, now ?? DateTimeOffset.UtcNow, t);
        return LauncherTexts.Format(t.ReservedFor, CleanName(info.Name), info.StartLocal.Trim());
    }

    /// <summary>A short name for the screen: no control characters, at most 20 characters, "?" when empty.</summary>
    public static string CleanName(string? name)
    {
        var clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) return "?";
        return clean.Length > MaxName ? clean[..MaxName] : clean;
    }
}

/// <summary>
/// Events (tournaments) on the lock screen: before the start "EVENT «Name» AT 18:00", while it runs "EVENT «Name»: 01:23:45
/// LEFT" (the common end), and in the session panel of a player "Event: Name". The name comes from the staff, so it is
/// cleaned (no control characters, at most 40 characters).
/// </summary>
public static class EventNotice
{
    public const int MaxName = 40;

    public static string CleanName(string? name)
    {
        var clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) return "?";
        return clean.Length > MaxName ? clean[..MaxName] : clean;
    }

    /// <summary>The lock line of an event booking: the start before it, the time left while it runs (null when it is over).</summary>
    public static string? LockLine(ClientReservationInfo info, DateTimeOffset now, LauncherTexts t)
    {
        var name = CleanName(info.Name);
        if (now < info.StartUtc) return LauncherTexts.Format(t.EventAt, name, info.StartLocal.Trim());
        if (info.EndUtc is not { } end) return LauncherTexts.Format(t.EventAt, name, info.StartLocal.Trim());
        var left = (long)Math.Ceiling((end - now).TotalSeconds);
        return left <= 0 ? null : LauncherTexts.Format(t.EventRunning, name, LauncherFormat.Clock(left));
    }

    /// <summary>The line of the session panel for a session of an event, or null for a normal session.</summary>
    public static string? SessionLine(ClientSessionInfo? session, LauncherTexts t) =>
        session?.Event is { } e ? LauncherTexts.Format(t.EventLine, CleanName(e.Name)) : null;
}
