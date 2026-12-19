# Charges in their own currency and VAT — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Freight, other charges and the overall discount can each carry their own currency and VAT. The exchange rates sit beside Warranty. The PCR shows each line's own VAT, converted amounts, the rate used and the reverse charge.

**Architecture:** `QuoteMath.Compute` gains charges as signed `MoneyLine`s that join their (currency, VAT) group's adjust. Six nullable columns are added on quotes and POs (schema v31). Every screen and export reads totals through the one rule.

**Tech Stack:** WinUI 3, .NET 10, CommunityToolkit.Mvvm, SQLite, the hand-written PDF and OOXML exporters, and the in-app self-checks (`quick.sh`, flow on the 20k copy).

**Spec:** `docs/superpowers/specs/2026-12-16-charges-currency-vat-design.md`

## Global Constraints
- A quote with no overrides gives the same totals, PCR and Excel output as today.
- NULL = "as quote". An override equal to the quote's value collapses to NULL on save.
- Use stock WinUI controls; reuse `LineTaxMenu.Fill` for every charge button.
- Seeded rates are rounded to 4 dp; typed rates are kept as typed.
- Test on the 20k DB copy, never the real DB. Run `quick.sh` (which builds first) and the flow on a fresh `flowdb` copy.
- Release-note wording stays user-only. Commit only when asked.

## Review Focus
1. **A charge's currency used by no line.** For example, freight in USD on an all-AED quote. It still gets a rate row, blocks save without a rate, appears in Pay and survives into the PO and the shared-quote copies. Test: QuoteMath `ChargeOnlyCurrency`, flow 09i.
2. **A pinned discount bigger than its group.** It clamps at 0, and the ledger note shows the unused amount. Test: QuoteMath `DiscountOverflow`.
3. **Changing the quote's currency to one a line or charge already uses.** That override collapses at once, and its rate row goes. Test: flow 09i step 3.
4. **A shared quote with a pinned USD discount where one PR has no USD lines.** That PR gets no discount share. Test: flow 09i step 8.
5. **A PCR with one mixed vendor and one plain vendor.** The plain vendor's cells are unchanged. The reverse charge, exchange rate and payable rows show "-" for the plain vendor. Test: PcrDiscountSelfCheck `ChargesInTheirOwnCurrency`.

---

### Task 1: The money rule takes charges
**Files:** Modify `Procure.Core/Utilities/QuoteMath.cs`. Test: `Procure.Core/Utilities/QuoteMathSelfCheck.cs`.

**Interfaces (produces):**
- `QuoteTotals Compute(string? main, string? defVat, IEnumerable<MoneyLine> lines, IEnumerable<MoneyLine> charges, IReadOnlyDictionary<string,decimal>? rates)`. Charges are signed: the discount is negative.
- The old overload `Compute(main, defVat, lines, freight, other, discount, rates)` stays, as a wrapper that passes the three amounts as main-group charges.
- `QuoteTotals` gains `decimal UnusedDiscount`, which is the main-currency total of every group whose lines plus adjust fell below 0.
- `IReadOnlyList<MoneyLine> Charges(decimal freight, string? fCur, string? fVat, decimal other, string? oCur, string? oVat, decimal discount, string? dCur, string? dVat)`.
- `IReadOnlyList<string> UsedCurrencies(string? main, IEnumerable<MoneyLine> lines, IEnumerable<MoneyLine> charges)`.
- `decimal? ToMain(decimal amount, string? currency, string? main, IReadOnlyDictionary<string,decimal>? rates)`.
- `decimal GroupLines(IEnumerable<MoneyLine> lines, string? currency, string? vat, string? main, string? defVat)`.
- `SyncRateRows` now takes `IEnumerable<string?> usedCurrencies`, the same parameter as before. Callers pass `UsedCurrencies`. `DefaultRate` results are rounded to 4 dp.

- [ ] **Step 1: Failing checks** in QuoteMathSelfCheck:
  - `ChargesWorkedExample`: the spec's worked example. Check Base 18,807.80, Taxable 19,292.30, Vat 450, RcVat 492.115, Total 19,742.30, Pay `[("AED",9900),("USD",2680)]`, IsMixed.
  - `ChargeOnlyCurrency`: all-AED lines plus freight USD 100 with no rate. MissingRates is ["USD"]; with 3.6725, Pay includes USD 100 and HasForeignLines is true.
  - `DiscountOverflow`: USD lines 300, discount USD 500, 5%, rate 3.6725. UnusedDiscount = 200×3.6725 = 734.50 and the USD group taxable is 0.
  - `NoOverridesUnchanged`: the old overload and the new one give equal totals on a plain quote.
  - `SeededRateRounded`: `DefaultRate("GBP","AED","AED", DefaultRatesFor("AED"))` = 4.9186.
- [ ] **Step 2:** `sh .superpowers/sdd/2026-12-16-charges-currency-vat/quick.sh task-1-red.log` → build error or FAIL on the new checks.
- [ ] **Step 3:** Implement. Each group keeps `Lines` and `Adjust`. A group is "used" when Lines ≠ 0 or Adjust ≠ 0. A missing rate counts for any used group.
- [ ] **Step 4:** Run quick → PASS.

### Task 2: Store it (schema v31)
**Files:**
- `DatabaseConstants.cs`: SchemaVersion 31, and the six columns in both CREATE scripts.
- `SqliteDatabase.cs`: `EnsureColumnExistsAsync` × 12.
- `Models/RequestForQuotation.cs` and `Models/PurchaseOrder.cs`: six `[ObservableProperty] string?` each.
- `PurchaseRequisitionRepository.cs`: the reads.
- `.Writes.cs`: insert and update for quotes and POs.
- `.Restructure.cs`: the PR split/merge copy at line 124, the combined PO at line 363 and the batch at line 577.
- Test: `ProcurementFlowSelfCheck.cs`.

**Interfaces (produces):**
- `RequestForQuotation.MoneyCharges()` and `PurchaseOrder.MoneyCharges()`, which return `QuoteMath.Charges(...)`.
- `RequestForQuotation.Totals` uses the new `Compute`.
- `FormattedFreightBadge`, `FormattedOtherChargesBadge` and the breakdown use each charge's currency and `QuoteMath.Tag`.

- [ ] **Step 1: Failing flow check, 09i step 1 (round trip).** Save a quote with freight USD/RC, other V0 and discount EUR. On reload all six fields are there. A charge saved equal to the quote's currency reads back NULL.
- [ ] **Step 2:** Run flow → FAIL. **Step 3:** Implement. **Step 4:** Run flow → PASS for 09i step 1. Also check the backup file `pre-v31` exists on the flowdb copy.

### Task 3: Quote window
**Files:**
- `Views/Modals/AddRfqModal.xaml` and `.cs`.
- `PageModels/PrListPageModel.Rfq.cs` and `.LineTax.cs`.
- Test: flow 09i.

**Interfaces (produces):**
- On the page model: `NewRfqFreightCurrency`, `NewRfqFreightVatType`, `NewRfqOtherCurrency`, `NewRfqOtherVatType`, `NewRfqDiscountCurrency` and `NewRfqDiscountVatType` (string?), plus their `…Tag` and `Has…Override` companions.
- `RfqDiscountPercentBase` (decimal) for `MoneyBox.PercentOf`.
- `RfqLedgerFreight`, `RfqLedgerOther` and `RfqLedgerDiscount` now read like "USD 200.00 · RC  ≈ 734.50".
- `RfqLedgerUnusedDiscount` and `HasRfqLedgerUnusedDiscount`.
- `CollapseOverridesToQuote()` runs on `NewRfqCurrency` or `NewRfqVatType` change and on save.

Layout:
- Add a 6th header column (Auto) after Warranty holding "Exchange rates". Its ItemsPanel becomes a vertical StackPanel. Warranty gets `MinWidth="140"`.
- Remove the old rates StackPanel.
- Each charge box becomes a Grid of TextBox plus an 88 px DropDownButton. The button uses the same template as the line column: the accent tag, or "As quote".
- `LineTaxMenu_Opening` gets a charge variant that writes to the page-model properties.

- [ ] **Step 1: Failing flow 09i steps 2–4:**
  - Step 2: drive the worked example through `OpenAddRfqModalAsync`. The ledger strings and total are "≈ AED 19,742.30". The pay line is "AED 9,900.00 + USD 2,680.00". The rate rows are [USD].
  - Step 3: set `NewRfqCurrency = "USD"`. The actuator and freight currency overrides are NULL at once (lines that followed AED now follow USD), and there are no rate rows. Set it back.
  - Step 4: set the discount to USD, VAT RC, and type "10%". The discount becomes 10% of USD·RC lines = 248.00. The unused-discount note stays hidden. Then set 3,000 USD: the note shows.
- [ ] **Step 2:** Run flow → FAIL. **Step 3:** Implement. **Step 4:** Run flow → PASS.
- [ ] **Step 5:** On screen, only when the user is idle: the header fits on one row with one and with two rates, in light and dark.

### Task 4: Shared-quote window
**Files:** `Views/Modals/BatchRfqModal.xaml` and `.cs`, `PageModels/PrListPageModel.BatchRfqPo.cs`, and `.Restructure.cs` (`CreateBatchRfqCoreAsync`).

**Interfaces:** the same six properties, prefixed `BatchRfq…`. In `ApportionAcrossPrs(whole, weightOf)`, a pinned discount weights by `QuoteMath.GroupLines` of each PR's lines. Freight and other charges keep the base weight. Per-PR `Rates` come from `UsedCurrencies` of that PR's lines and charges.

- [ ] **Step 1: Failing flow 09i step 8.** A shared quote over 2 PRs, with PR B having no USD lines. The discount is USD 100 (pinned) and the freight is EUR 60. PR A gets discount 100 and PR B none. Freight splits by base share and both copies carry EUR. Each PR's Rates include EUR, and only PR A's include USD.
- [ ] **Step 2:** Run → FAIL. **Step 3:** Implement. **Step 4:** Run → PASS.

### Task 5: PO window, quote-to-PO updates, combined PO
**Files:** `Views/Modals/AddPoModal.xaml` and `.cs`, `Models/PoRfqSelection.cs`, `PageModels/PrListPageModel.Po.cs`, `.PrSync.cs`, and `.Restructure.cs` (the combined PO).

**Interfaces:**
- `PoRfqSelection` gains the six properties, filled from the quote.
- `LineTotals` and `RateRows` use charges.
- `ApplySelectionToPo` collapses the charge overrides against the PO and writes them.
- In PrSync, the PO re-total passes `po.MoneyCharges()`, and its rate filter uses `UsedCurrencies`.

Layout:
- The rate rows move into the PO Number grid's third column. The hint text shows only when there are no rates.
- The charge boxes get the 82 px button.

- [ ] **Step 1: Failing flow 09i steps 5–7:**
  - Step 5: the PO card from the worked example. The value is 19,742.30, the Rates "USD=3.6725", and the freight is USD/RC on the saved PO.
  - Step 6: editing a quote line price re-totals the open PO. The freight stays USD/RC, and the total moves by the line change only.
  - Step 7: the combined PO across 2 PRs carries the freight currency and VAT, and its value is computed by QuoteMath.
- [ ] **Step 2:** Run → FAIL. **Step 3:** Implement. **Step 4:** Run → PASS.

### Task 6: PCR PDF
**Files:** `Services/Export/PcrPdfExporter.cs`. Test: `Services/Export/PcrDiscountSelfCheck.cs`.

**Interfaces:**
- `internal static string? LineNote(RfqItem, RequestForQuotation)` returns, for example, "RC  ~ AED 4,553.90", "0%", or null.
- `internal static string? ChargeNote(decimal amount, string? cur, string? vat, RequestForQuotation)`.
- The summary rows "Reverse Charge VAT", "Exchange Rate" and "Payable in" are printed only under the conditions in the spec.

Rows that need a note get the existing second-line height (`conversionLineHeight`).

- [ ] **Step 1: Failing `ChargesInTheirOwnCurrency`.** Two vendors: the worked example and a plain one. The PDF text contains:
  - "(RC) Tj", "(~ AED) Tj", "(4,553.90) Tj" and "(0%) Tj";
  - the freight "(USD) Tj" plus "(734.50) Tj";
  - "(Reverse Charge VAT) Tj" and "((492.12)) Tj";
  - "(1 USD = 3.6725 AED) Tj";
  - "(AED 9,900.00 + USD 2,680.00) Tj";
  - VAT "(5%) Tj" "(450.00) Tj", and the total "(19,742.30) Tj".
  
  A separate plain-only PCR is byte-identical in its text stream to today's output for the same data.
  - `LocalLineUsesQuoteRate`: the quote is saved at USD=3.70, Settings has 3.6725, and "show local" is on. The actuator's note is "~ AED 4,588.00", not 4,553.90.
  - `PrintedFiguresAddUp`: from the printed text of the worked example, the lines × rate give Total Excl. VAT within 0.005 × qty. Then − discount = After Discount, + freight ~ + other = Taxable, + VAT = Total, each exact to 0.01. The same check runs on the Excel values.
- [ ] **Step 2:** Run quick → FAIL. **Step 3:** Implement. **Step 4:** Run quick → PASS. Write `flow-charges-pcr.pdf` from 09i and look at it.

### Task 7: PCR Excel
**Files:** `Services/Export/PcrExcelExporter.cs`. Test: the same self-check.

- [ ] **Step 1: Failing checks.** The cells hold "USD 1,240.00\nRC · ~ AED 4,553.90", "AED 300.00\n0%" and "USD 200.00\nRC · ~ AED 734.50". There are rows "Reverse Charge VAT" (with `<v>492.12`), "Exchange Rate" and "Payable in". The plain-vendor cells are unchanged.
- [ ] **Step 2:** Run → FAIL. **Step 3:** Implement. **Step 4:** Run → PASS.

### Task 8: End-to-end flow phase and the copies
**Files:** `ProcurementFlowSelfCheck.cs`, phase "09i charges in their own currency, end to end". Steps 1–8 are added by Tasks 2–5. This task adds:
- Step 9: PR split and merge copies carry the six charge fields and the line overrides. This closes last round's ruling.
- Step 10: the quote card's `FormattedFreightBadge` is "+ USD 200 Freight · RC", and its breakdown holds "Freight: USD 200.00 · RC".

- [ ] **Step 1:** Add steps 9–10 → FAIL where the copies miss fields. **Step 2:** Fix. **Step 3:** Flow on a fresh 20k copy → PASS, all phases.

### Final
Whole-branch review. Then one fix pass, with RED→GREEN for each finding. Then quick and flow on a fresh 20k copy. Rebuild and launch on the real DB (v30→v31, with a backup). Then the Before/Now artifact report. The on-screen checks of the quote, shared-quote and PO windows, in light and dark, are done only when the user is idle or says so.
