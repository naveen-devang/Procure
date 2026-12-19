# Freight, other charges and discount in their own currency and VAT — design

Follows `2026-12-16-line-tax-currency-design.md` (Idea A: each quote line can override the quote's currency and VAT). Requested 16 Dec 2026:

1. Exchange rates sit beside Warranty in the quote window, not on a line of their own.
2. Freight, other charges and the overall discount get their own currency and VAT, like lines.
3. The PCR (PDF and Excel) shows what was changed: each line's own VAT and converted amount, the rate used, and the reverse-charge amount.

"Covered edge to edge" means the quote window, the shared-quote window, the PO window, quote-to-PO updates, the combined PO, PR split/merge copies, the quote card, both PCR exports and one flow phase that walks all of it.

## Goals
- A charge behaves like a line: it has a **Cur · VAT** button reading "As quote" until changed, and it joins the money group of its currency and VAT.
- What the screen shows is what gets saved, printed and used: one money rule (`QuoteMath`) for every place.
- A PCR reader can follow the numbers: which lines and charges differ, what they are in the quote's currency, at what rate, and the VAT charged versus the VAT reverse-charged.

## Non-goals
- Quote edits still don't change an open PO's freight, other charges or discount (true today). The PO's charges are its own once raised. The PO's money is still re-totalled from its lines by the same rule.
- No spreading of one discount over several currencies or VAT types.
- No per-currency PO split (kept from last round).

## Anti-goals
- A quote with no overrides must total, save, print and export exactly as today.
- A rate is never invented: a currency in use with no rate blocks save, as it does for lines.

## Money rule (QuoteMath)
- Groups are (currency, VAT). Lines add to a group's **lines**. Freight and other charges add to, and the discount comes off, its **adjust**. A charge with no override sits in (quote currency, quote VAT), which is today's rule.
- Group taxable = max(0, lines + adjust). 5% charges VAT, RC reports it in brackets, 0% has none. Each group converts at the quote's rate.
- Base = sum of lines only, converted. Pay = what each currency's groups owe.
- A group holding only a charge still counts: it needs a rate, makes the quote mixed and appears in Pay.
- **Discount larger than its group**: the group clamps at 0 (as today). The ledger then says "The discount is more than the lines it comes off; X is not used". This is a note, not a block.
- **Discount typed as %**: following the quote, it is % of the whole base (today's rule). Pinned to another currency or VAT, it is % of the lines in that same currency and VAT.

## Data
Schema v31. These columns are NULL = "as quote", stored only when different (they collapse on save, like lines):
- `RequestForQuotation`: FreightCurrency, FreightVatType, OtherChargesCurrency, OtherChargesVatType, DiscountCurrency, DiscountVatType.
- `PurchaseOrder`: the same six.

The migration only adds columns, and the existing pre-migration backup runs first.

## Screens
- **Quote window**:
  - Header row: Currency | Payment Terms | Incoterms | Delivery | Warranty | Exchange rates. The rates column stacks one row per currency, so more currencies make the row taller, never wrap it under.
  - Rates seeded from Settings are rounded to 4 decimals (4.9185602974 → 4.9186). A typed rate is kept as typed.
  - The Overall Discount, Freight and Other Charges boxes each get the same Cur · VAT button as lines, and their label shows their own currency.
  - The ledger prints each charge in its own currency with "≈ main" beside it and its tag. It keeps the RC row and Pay line from last round and adds the discount-overflow note.
- **Changing the quote's currency or VAT** collapses any line or charge override that now equals it, at once. This was last round's deferred minor.
- **Shared quote window**: the same buttons, rates and ledger.
  - Freight and other charges split across PRs by base share (today), keeping their currency and VAT.
  - A pinned discount splits by each PR's share of the lines in its group, so no PR gets a discount it can't use.
  - Each PR's rates include its charges' currencies.
- **PO window**:
  - The rate rows move onto the PO Number line, so they don't take a line of their own.
  - Freight, other charges and discount get Cur · VAT buttons, filled from the quote.
  - The rate rows include charge currencies. Saving writes the six fields.
- **Quote edit → open PO**: the PO's re-total uses the PO's own charge currency and VAT. Without that, it would put them back in the main group.
- **Combined PO and PR split/merge copies** carry the six fields.
- **Quote card**: the freight and other charges badges and the breakdown use the charge's currency and tag ("+ USD 200 Freight · RC").

## PCR (PDF and Excel)
- **A line in another currency** prints its price in that currency. A second line in the cell reads "~ AED 4,553.90", converted at the quote's rate. The PCR prints "~" because its fonts have no "≈"; the existing local-equivalent line already uses "~".
- **A line with its own VAT** shows its tag ("RC", "0%") at the left of that second line. A line with only a VAT tag gets the tag alone.
- **Discount, freight and other charges** print in their own currency, with the same second line.
- **VAT row**: shows the VAT charged, labelled "5%".
- **Reverse charge row**: "Reverse Charge VAT" appears when any selected quote has RC alongside other VAT. It shows the RC amount in brackets. Wholly-RC quotes then show "RC -" in the VAT row and their amount here. When no quote is mixed, the sheet is exactly as today.
- **Exchange rate row**: appears when any selected quote has rates. It prints one rate per line, e.g. "1 USD = 3.6725 AED".
- **Payable in row**: appears when any selected quote pays in two or more currencies, e.g. "AED 9,900.00 + USD 2,680.00".
- **Totals** stay in the quote's currency, with no "≈": the rate row explains them.
- The PCR's own "local equivalent" option still applies to quote-currency figures. A cell already showing its "~ quote currency" line doesn't add a second conversion.
- **Rate fix (found 16 Dec).** Today, with "local equivalent" on, the "~ AED" under a USD line uses Settings' rate, not the quote's saved rate. A quote priced at 3.70 then prints a line value that disagrees with its own totals. Every converted figure on the sheet now uses the quote's saved rate. A quote-currency figure uses it too, whenever the quote has a rate for the local currency.
- **The printed figures add up.** A check reads the sheet back and redoes the sums:
  - (qty × unit) per line, converted at the printed rate, gives Total Excl. VAT;
  - minus the discount gives After Discount;
  - adding the charges gives Taxable;
  - adding VAT gives Total.
  
  Each line may be out by its rounding: 0.005 × qty, since the "~" unit price is shown to 2 decimals.

## Worked example (pinned in tests)
Gulf Valves, AED, 5%, 1 USD = 3.6725:
- Lines:
  - Valve: 10 × 850.
  - Gasket: 20 × 45.
  - Actuator: 2 × USD 1,240, RC.
  - Certificate: 1 × 300, 0%.
- Charges:
  - Discount: AED 400, as quote.
  - Freight: USD 200, RC.
  - Other: AED 150, 0%.

Results:
- Base ≈ 18,807.80. After discount 18,407.80.
- Taxable ≈ 19,292.30. VAT 450.00. RC (492.12).
- Total ≈ AED 19,742.30. Pay AED 9,900.00 + USD 2,680.00.
- PCR: actuator "~ AED 4,553.90"; freight "~ AED 734.50".

## Approaches
- **A (chosen): a charge carries its own currency and VAT, like a line.** One rule, one menu, the same storage shape as lines.
- **B: charges as extra quote lines.** Rejected: it changes what a "line" means for PR matching, price history and the PCR item rows.
- **C: spread the overall discount across all groups pro rata.** This is more exact for VAT on mixed quotes. Rejected for now: "as quote" would have to mean "spread", which can't be told apart from pinning it to the quote's own group. It's offered as a follow-up if wanted.

## Left to the builder
Exact pixel widths, message wording beyond the copy above, and test names.
