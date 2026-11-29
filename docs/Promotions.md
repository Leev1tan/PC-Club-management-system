# Promo Codes and Happy Hours

Project authorship: created and maintained by Volodymyr Shabat.

This page tells how promo codes and happy hours work. Both make PC time cheaper for a short time or for some
players. Both write every effect to the ledger, so the balances, the Z-report and the analytics reconcile as before.

## Promo codes

A promo code is a short text that a cashier types when a player session starts. A code gives one of these:

| Kind | What the player gets |
| --- | --- |
| Discount, % (`percent`) | A percent discount on the PC time of this session: the start price, the extensions and the open-ended time at the end. |
| Bonus, money (`bonus_money`) | Money on the bonus balance. The bonus pays only for PC time, first by default. |
| Bonus, minutes (`bonus_minutes`) | Minutes as bonus money: the list price of the minutes in the tariff of the PC zone, from the start time. A tariff that the cashier picks at the start does not change this value. |

Every code has these limits:

- The first day and the last day (club days, both included). Without a day the code has no limit there.
- The most uses of all players together. Without a number the code has no limit.
- One use per player account. The database refuses a second use, also from two PCs at the same moment.
- An optional zone. In another zone the server refuses the code.
- On or off. A code is never deleted after a use: turn it off.

### Who may do what

| Action | Owner | Manager | Cashier | Tech |
| --- | --- | --- | --- | --- |
| Create a code, turn it on or off, change its days, uses or zone | yes | yes | no | no |
| See the codes and who used them | yes | yes | no | no |
| Apply a code at the start of a player session | yes | yes | yes | no |

### Create a code

1. Open the tab "Тарифи / Tariffs" and find the card "Промокоди / Promo codes".
2. Click "Новий промокод / New promo code".
3. Type the code: 3 to 32 characters, A-Z, 0-9, `-` or `_`. The server keeps it in upper case.
4. Choose the kind and type the value (1 to 100 %, 0.01 to 10000 of money, or 1 to 1440 minutes).
5. Set the days, the most uses and the zone if you need them.
6. Click "Створити / Create". The audit log records `promo.created`.

The code, the kind and the value do not change after the creation, because the uses point to them. To change
them, turn the code off and create a new one.

### Apply a code at the desk

1. Start a session for a player account (a guest cannot use a code).
2. Type the code in the field "Промокод / Promo code".
3. Start the session.

The server checks the code in the same transaction as the session start. If the code is off, out of its days, used
up, already used by this account, or for another zone, the server refuses the start and nothing changes. The UI
shows the reason in Ukrainian or English.

What the server writes for one use:

- the use count of the code goes up by one (a conditional `UPDATE`, never above the most uses);
- a row in `PromoRedemptions` (unique per code and player account);
- a ledger row of type `promo_use`: `+bonus` for the bonus kinds; no money change for a percent code (its amount is
  the discount of the start price, 0 for open-ended time);
- the audit row `promo.redeemed`, and the session start row says `promo CODE -20%` or `promo CODE +50.00 ₴ bonus`.

Important rules:

- A percent code and a loyalty tier do not add up. The session takes the percent of the code when it is higher. If
  the tier discount is the same or higher, the server refuses the code (`promo_not_better`), so the use is not lost.
- A promo code does not apply to free time or to the price of an event.
- The analytics count the promo bonus in the bonus issued, and show the uses and the bonus of the period.

### API

| Request | Role | Result |
| --- | --- | --- |
| `GET /api/promo-codes` | Owner, Manager | all codes with the use count and the state (`active`, `disabled`, `not_started`, `expired`, `used_up`) |
| `POST /api/promo-codes` | Owner, Manager | creates a code `{code, kind, value, validFrom, validTo, maxUses, zoneId, note}` (400 `bad_promo`, 409 `promo_code_exists`) |
| `PUT /api/promo-codes/{id}` | Owner, Manager | changes `{enabled, validFrom, validTo, maxUses, zoneId, note}` |
| `GET /api/promo-codes/{id}/uses` | Owner, Manager | the last 200 uses: player, session, bonus, discount, cashier |
| `POST /api/sessions` with `promoCode` | Owner, Manager, Cashier | starts the session with the code (409 `promo_*` when refused) |

## Happy hours

The tariff rules already give cheaper hours: a rule has days, a start, an end and a price, and the first matching
rule wins. A happy hour is such a rule with the flag "Щаслива година / Happy hour". So there is no second price
engine: the flag changes no price. It adds only the display and the split:

- The PC map shows one chip per zone: the happy hour that runs now (until when, the price, the price after it), or
  the next one that starts within a day.
- The lock screen data of the server (`GET /api/devices/{id}/login-offers`) carries the happy hour of the zone tariff
  (`tariff.happyHour`). The client library reads it; the lock screen of this version does not show it yet.
- Each PC time ledger row holds the part of its amount that happy-hour rules priced (`HappyHourAmount`). The
  analytics show this revenue, its share of the PC time and the happy-hour rules; the CSV has the line "Of it PC time
  in happy hours". Packages, events and the price difference of a transfer have no happy-hour part.

### Set a happy hour

Only the Owner and the Manager change tariffs.

1. Open the tab "Тарифи / Tariffs" and edit the tariff.
2. Add a rule with the days, the start, the end and the lower price, for example Mon–Fri 14:00–16:00, 30 ₴/h.
3. Mark the check box "Щаслива година / Happy hour".
4. Move the rule to the top of the list. The first matching rule gives the price.
5. Save. The audit row `tariff.updated` lists the rule with "(happy hour)".

## Demo mode

- Promo codes: `WELCOME50` (+50 ₴ bonus, 6 uses), `HAPPY20` (-20 %, valid this month), `VIP60` (60 min bonus, VIP
  only), `LAUNCH100` (used up), `NIGHT25` (expired) and `TEST50` (off). The demo player `demo` did not use any of
  them, so a visitor can try each code at a session start.
- Happy hours: every zone tariff has "Щаслива година (Пн–Пт 14–16)" at about two thirds of the weekday price
  (Standard 30 ₴/h, VIP 45 ₴/h, Bootcamp 65 ₴/h). The seeded history holds the happy-hour parts, so the analytics show
  the split.

## Limits

- A code applies only at the start of a session at the desk. The player login on the lock screen and the check-in of
  a reservation do not take a code.
- The happy-hour part of a post-paid session follows the list price of its slices. The rounding to the tariff step and
  the minimum charge are split in the same proportion.
