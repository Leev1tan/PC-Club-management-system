# Player Page

Project authorship: created and maintained by Volodymyr Shabat.

The player page `/player` lets a player read the own account on a phone. The player signs in with the same user
name and PIN (or password) as on the lock screen of the club PCs. The page is read only: the player changes nothing.

## What the player sees

- the real balance, the bonus balance, the debt (when there is one) and the loyalty tier;
- the running sessions and packages: the PC, the package or the tariff, the end time, a pause, a discount;
- the own reservations of the last 30 days and later (at most 20): the time, the PC or the zone, the state, the deposit;
- the last 50 ledger rows of the own account: the type, the change of the balance, the bonus and the debt, the
  balance after the row and the text of the row.

Texts that staff typed (the reasons of corrections, refunds and write-offs) stay out of the page.
The page shows the history texts in its language (UA or EN): new ledger rows store a message key and its arguments.
Rows of versions before 1.0.0-rc.3 show the text that the server stored.

## Turn the page on

The page is off by default. While it is off, the sign-in answers 404 and the page says that it is off.

| Setting | Default | Meaning |
| --- | --- | --- |
| `PlayerPortal__Enabled` | `false` (`true` with `DEMO_MODE=true`) | Turns the page on. |
| `PlayerPortal__SessionMinutes` | `30` | Lifetime of a sign-in, 5 to 240 minutes. It does not grow with use. |
| `PlayerPortal__LoginsPerIpPerMinute` | `10` | Sign-in attempts per client IP and minute (also for `POST /api/users/login`). |

Before you turn the page on for the internet, put the server behind HTTPS and set `Auth__CookieSecure=always`.

## Security

- **Own cookie.** The page has its own login cookie `ccms_player`: HttpOnly, SameSite=Strict, Secure over HTTPS,
  path `/api/player`. A staff cookie is never valid for a player endpoint, and a player cookie is never valid for a
  staff endpoint (two schemes with their own keys; the tests send each cookie under the name of the other).
- **Own data only.** The server takes the player id from the cookie only. No request takes an account id, so a
  player can read only the own account (tested with two players).
- **Lockout.** The page has its own lockout per user name: 5 failed sign-ins in 15 minutes lock the name for 15
  minutes on the page only. Failures on the page never lock the name on the club PCs, so nobody on the internet can
  lock a player out of the club. A lockout of the lock screens also locks the page. A manager or the owner clears
  both in the admin UI.
- **Rate limit.** At most `PlayerPortal__LoginsPerIpPerMinute` sign-in attempts per client IP and minute.
- **Cap for the whole page.** If the page gets 30 failed sign-ins in one minute (all names and IPs together), the
  page refuses all sign-ins for 1 minute with 429 `login_busy`. This stops one PIN tried on many names from many
  IPs. The lock screens go on.
- **Trade-off of the cap.** An attacker with a few IPs can keep the page paused. The page does not check a PIN
  while it is paused: if it did, the guesses would go on and the cap would protect nothing. The pause stops only
  this page; the lock screens, the PCs and the staff admin UI are not affected. If an attack goes on, turn the page
  off (`PlayerPortal__Enabled=false`). The balances of the players are worth more than the page.
- **The older player login.** `POST /api/users/login` (older launchers; it checks a PIN and starts nothing) has the
  same three limits and shares their counters with the page, also while the page is off. Its answers stay: 401, and
  429 with a text.
- **CSRF.** The sign-in and the sign-out need the header `X-CCMS-CSRF: 1` from the same origin, like every
  state-changing call.
- **New PIN.** When staff set a new PIN or password, every sign-in of the page for this account ends at once.
- **Audit log.** A sign-in writes `player.portal_login`. A failure writes `player.login_failed` (target
  `player_portal`); for a name that is no account the row holds nothing derived from the name, because players type
  their PIN into the name field by mistake.

## API

| Request | Who | Result |
| --- | --- | --- |
| `GET /api/player/status` | public | on or off, the sign-in lifetime, the currency; in the demo the demo player name and PIN |
| `POST /api/player/login` `{username, pin}` | public, rate limited | 200 and the cookie; 401 `login_failed`; 429 `login_locked` or `login_busy`; 404 while off |
| `POST /api/player/logout` | public | removes the cookie |
| `GET /api/player/me` | the signed-in player | the account data above |

## Demo mode

The page is on. The banner shows the demo player `demo` with the PIN `demo`. The demo player has a ledger history,
a bonus, a tier and one booking in two days.

## Limits

- The page shows no payment and no booking form; the player still pays and books at the desk or on `/book`.
- The lockout counters live in memory, like the lockout of the lock screens: a server restart clears them.
