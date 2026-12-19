# Per-line currency and VAT (Idea A) — design

Approved 16 Dec 2026: "go with A as you mentioned". Canvas: https://claude.ai/artifact/E9trj28bKoegdXovhu6T7H

## Why

Real vendor quotes mix: local valves in AED at 5% VAT next to an imported actuator in USD under
reverse charge, plus the odd 0% line. Today a quote and a PO carry one currency and one VAT for
everything, so a mixed quote is entered wrong or split by hand.

## What the user gets

- A quote keeps its **main currency** and **default VAT** exactly as today. Every line follows them.
- Any line can be given its own currency and/or VAT from a small menu on the line (stock
  `DropDownButton` + `MenuFlyout`): currency list, VAT 5% / RC / 0%, "Back to quote default".
  Typing a currency with the price ("1240 usd") sets the line's currency too, as PR prices do.
- A line that differs shows its difference in the accent colour (e.g. "USD · RC"); a following line
  shows the quote's values in grey. An all-AED quote looks and saves exactly as now.
- When a line is in another currency, the header shows a rate per foreign currency:
  "1 USD = [3.6725] AED". Filled from Settings, editable, saved on the quote. Old quotes never move
  when Settings changes. Save is blocked until every foreign currency has a positive rate.
- Totals: base, taxable, VAT and total are in the main currency (foreign lines converted at the
  saved rate; the total gets "≈" when any line is foreign). Under the total: "Pay the vendor
  AED 10,800.00 + USD 2,480.00" when more than one currency is involved. Reverse-charge VAT on RC
  lines shows in brackets as today and is never added to the total.
- The PO raised from the quote keeps each line's currency and VAT and the quote's rates: one PO,
  totals as above (option 1 on the canvas). PO lines have the same menu, so a PO can be changed or
  built mixed too. The PO's base box is read-only while its lines are mixed.
- The batch quote window (one vendor, several PRs) gets the same line menu, rates and totals.
- Covered end to end (user, 16 Dec): quote → PCR → PO → price history, checked by one flow phase.
- The PCR prints each line price in the line's own currency; subtotal/VAT/total stay in the quote's
  main currency; the VAT row reads "Mixed" when lines differ.
- Price history (Suppliers & Items, "last price" fill) records a foreign line in its own currency.

## The money rule (one calculator, used everywhere)

Group the priced lines by (currency, VAT). Freight and other charges add to, and the overall discount
comes off, the (main currency, default VAT) group. Each group's taxable amount is clamped at 0.
VAT per group: 5% → 5% of taxable, charged; RC → 5% of taxable, reported only; 0% → none. Pay per
currency = sum of its groups' taxable + charged VAT. Main-currency figures convert each group at
its saved rate (1 for the main currency). A quote with no differing line has one group, so every
figure equals today's formula.

Sample (canvas): AED 5% lines 8,500 + 900, freight 600; AED 0% line 300; USD RC line 2,480 at
1 USD = 3.6725 AED → taxable 19,407.80, VAT 500.00, RC 455.39, total 19,907.80,
pay AED 10,800.00 + USD 2,480.00.

## Decisions

- Line overrides are stored as NULL = "follow the quote"; an override equal to the quote's value is
  saved as NULL, so changing the quote's main currency moves every following line.
- Rates are stored per quote, relative to the quote's main currency, only for currencies the lines
  use: `"USD=3.6725;EUR=4.0123"`. Default = Settings rate(foreign→local) / rate(main→local).
- Freight, other charges and overall discount stay in the main currency at the default VAT.
  (The canvas said "each changeable like a line"; deferred — see Non-goals.)
- Tax choices stay 5% / RC / V0 (shown "0%").
- PR estimates get no VAT.

## Non-goals

- Separate currency/VAT for freight, other charges and discount.
- One PO per currency.
- Supplier spend totals per line currency (a mixed PO's spend counts in its main currency).
- Named tax codes.
