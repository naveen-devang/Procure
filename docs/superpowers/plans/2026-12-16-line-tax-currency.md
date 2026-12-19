# Per-line currency and VAT Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let any quote/PO line carry its own currency and VAT (Idea A), with one calculator for every total.

**Architecture:** A pure `QuoteMath` calculator groups lines by (currency, VAT) and converts to the
quote's main currency with rates saved on the quote. `RequestForQuotation`, the Add Quote window's
page model and the PO wizard's `PoRfqSelection` all call it instead of their three copies of the
old formula. Line overrides are nullable columns (NULL = follow the quote); rates are one text column.

**Tech Stack:** .NET 10, WinUI 3 (stock controls), CommunityToolkit.Mvvm, SQLite (schema v29 → v30).

**Spec:** `docs/superpowers/specs/2026-12-16-line-tax-currency-design.md`

## Global Constraints

- An all-one-currency, all-default-VAT quote/PO must compute, display and save exactly as before.
- Stock WinUI controls only (DropDownButton, MenuFlyout, RadioMenuFlyoutItem, TextBox); no custom chips.
- Test on the throwaway 20k copy (`scratchpad\flowdb`), never the real DB. Build for 1M rows: no per-row queries.
- VAT codes stay "5%", "RC", "V0"; "V0" displays as "0%".
- No commits unless the user asks (standing rule) — tasks end with a ledger line, not a commit.
- Self-check commands: `pwsh -NoProfile -ExecutionPolicy Bypass -File .superpowers/sdd/2026-12-16-line-tax-currency/selfcheck.ps1 quick|flow` (copy of the reorder plan's script).

## Review Focus

1. A quote whose main currency is switched after lines were overridden: following lines move, overridden lines keep theirs; an override equal to the new main currency collapses to "follow".
2. A foreign line with no rate (exotic currency not in Settings): save blocked with a message naming the currency; totals never silently treat it as rate 1 or 0.
3. Header-only (board) reads of a mixed quote: nothing crashes and nothing saves wrong; the detail panel shows correct totals once hydrated.
4. Discount larger than the main/default group: clamps that group at 0, other groups untouched.
5. Restructure (merge/split PR), batch RFQ, PR sync and PO edit-mode paths copy a line's currency/VAT instead of dropping them.

---

### Task 1: QuoteMath calculator

**Files:** Create `Procure.Core/Utilities/QuoteMath.cs` (calculator + `QuoteMathSelfCheck`); Modify `Procure.Core/Data/SelfCheckSuite.cs`.

**Interfaces — Produces:**
- `readonly record struct MoneyLine(decimal Amount, string? Currency, string? VatType)`
- `sealed record QuoteTotals(decimal Base, decimal Taxable, decimal Vat, decimal RcVat, decimal Total, bool HasForeignLines, bool HasMixedVat, IReadOnlyList<(string Currency, decimal Amount)> Pay, IReadOnlyList<string> MissingRates)` with `bool IsMixed => HasForeignLines || HasMixedVat`, `string PayText` ("AED 10,800.00 + USD 2,480.00", main first; empty when one currency).
- `static QuoteTotals QuoteMath.Compute(string? mainCurrency, string? defaultVat, IEnumerable<MoneyLine> lines, decimal freight, decimal other, decimal discount, IReadOnlyDictionary<string, decimal>? rates)`
- `static string QuoteMath.Cur(string? c)` (blank → "AED", upper), `static string QuoteMath.Vat(string? v)` (blank → "5%")
- `static string? QuoteMath.Override(string? value, string? quoteValue)` → null when blank or equal to the quote's value.
- `static Dictionary<string, decimal> QuoteMath.ParseRates(string? text)`, `static string QuoteMath.FormatRates(IReadOnlyDictionary<string, decimal>)` (invariant, sorted, `"EUR=4.0123;USD=3.6725"`, empty dict → "").
- `static decimal? QuoteMath.DefaultRate(string foreign, string main, string local, IReadOnlyDictionary<string, decimal> toLocal)` = toLocal[foreign]/toLocal[main] (local's own rate is 1); null when either is missing.
- `static string QuoteMath.VatLabel(string? v)` ("V0" → "0%").

- [ ] **Step 1: Write `QuoteMathSelfCheck.Run()`** (throws `InvalidOperationException` on failure) with:
  - sample: lines (8500,null,null),(900,null,null),(2480,"USD","RC"),(300,null,"V0"); freight 600; main AED, default 5%, rates {USD:3.6725} → Taxable 19407.80, Vat 500.00, RcVat 455.39 (rounded 2dp), Total 19907.80, Pay [(AED,10800),(USD,2480)], PayText "AED 10,800.00 + USD 2,480.00", IsMixed.
  - plain: lines (100),(50) freight 10 discount 20, VAT "5%" → Taxable 140, Vat 7, Total 147, !IsMixed, PayText "".
  - RC plain: same lines, "RC" → Vat 0, RcVat 7, Total 140.
  - discount clamp: (100,null,null),(50,null,"V0") discount 500 → Taxable 50, Vat 0, Total 50.
  - missing rate: (10,"JPY",null) with rates {} → MissingRates ["JPY"], JPY excluded from Base.
  - override: `Override("usd","USD")` null; `Override("USD","AED")` "USD"; `Override(" ","AED")` null.
  - rates: `FormatRates(ParseRates("usd=3.6725;EUR=4"))` == "EUR=4;USD=3.6725"; `ParseRates("junk")` empty.
  - DefaultRate("USD","AED","AED",{USD:3.6725}) 3.6725; ("AED","USD","AED",…) 1/3.6725; ("EUR","USD","AED",{USD:3.6725,EUR:4.2}) 4.2/3.6725; ("JPY",…) null.
- [ ] **Step 2:** Call it from `SelfCheckSuite` before the update-coordinator checks; run quick → Expected: FAIL (type missing → build error counts as RED).
- [ ] **Step 3:** Implement `QuoteMath`. Rounding: none inside; callers display N2. RcVat in self-check compared after `Math.Round(x,2)`.
- [ ] **Step 4:** quick → Expected: PASS quick self-checks.

### Task 2: Schema v30, models, storage, price history

**Files:** `DatabaseConstants.cs` (SchemaVersion 30, CREATE TABLE columns, price-sync triggers, `SqlLastPaidPriceTemplate`, `SqlStaleItemPriceCount`, backfill), `SqliteDatabase.cs` (EnsureColumnExists ×6), `Models/RfqItem.cs`, `Models/PurchaseOrderItem.cs`, `Models/PoRfqSelection.cs` (PoRfqItemSelection fields), `Models/RequestForQuotation.cs`, `Models/PurchaseOrder.cs` (`Rates`), `PurchaseRequisitionRepository.cs` (reads), `.Writes.cs` (RFQ/RfqItem/PO/PoItem upserts), `.Restructure.cs` (4 copies + inserts), `SupplierRepository.cs:435` (PO line currency), every clone site listed in Task 2 Step 4, `ProcurementFlowSelfCheck.cs` (phase 09g).

**Interfaces — Produces:** `RfqItem.Currency`, `RfqItem.VatType`, `PurchaseOrderItem.Currency`, `PurchaseOrderItem.VatType`, `PoRfqItemSelection.Currency`, `PoRfqItemSelection.VatType` (all `string?`, observable, NULL = follow); `RequestForQuotation.Rates`, `PurchaseOrder.Rates` (`string`, default ""). Columns: `RfqItem.Currency/VatType TEXT`, `PurchaseOrderItem.Currency/VatType TEXT`, `RequestForQuotation.Rates TEXT`, `PurchaseOrder.Rates TEXT`.

- [ ] **Step 1: Write phase 09g `MixedLinesRoundTripAsync`** in the flow self-check: on a fresh PR, save a quote (main AED, 5%) with lines A (follow), B ("USD","RC"), C (null,"V0"), Rates "USD=3.6725"; reload →
  B.Currency "USD", B.VatType "RC", C.VatType "V0", A both null, Rates "USD=3.6725";
  `SELECT QuoteCurrency FROM RfqItem WHERE Id=B` = "USD", A = "AED"; change the RFQ's Currency to "EUR" and save → A's QuoteCurrency "EUR", B's still "USD";
  save a PO with a line copying B (UnitPrice 1240, Currency "USD") → last paid price for B's item name has currency "USD";
  `SqlStaleItemPriceCount` = 0.
- [ ] **Step 2:** flow → Expected: FAIL at 09g (build error / missing members).
- [ ] **Step 3:** Implement: columns + migration; triggers use `COALESCE(NULLIF(trim(<line>.Currency),''), <RFQ currency expr>)` for QuoteCurrency (insert, move, new `TR_RfqItem_Currency AFTER UPDATE OF Currency ON RfqItem`, and `TR_Rfq_Date_ToItems` keeps a line's own currency); stale count and backfill use the same expression; last paid price selects `COALESCE(NULLIF(trim(i.Currency),''), po.Currency)`. Reads/writes carry the new columns (DBNull for null).
- [ ] **Step 4:** Copy `Currency`/`VatType` at every clone site: `PrListPageModel.Rfq.cs:542, 629`, `Restructure.cs:179, 407, 607` (+ their INSERT column lists and RFQ/PO header `Rates`), `PoRfqSelection.cs:659, 769, 857`, `PrListPageModel.Po.cs:806`; `Rates` copied wherever an RFQ/PO header is copied (Restructure inserts at 138/365/574) and in the Add Quote save (`NewRfqRates` arrives in Task 4 — for now copy `EditingRfq.Rates` through).
- [ ] **Step 5:** flow → Expected: PASS (09g included), all phases.

### Task 3: Totals through QuoteMath (quote, PO wizard, PO)

**Files:** `Models/RequestForQuotation.cs`, `Models/PoRfqSelection.cs`, `Models/PurchaseOrder.cs`, `PageModels/PrListPageModel.Po.cs` (`ApplySelectionToPo`), `QuoteMath.cs` (self-check additions).

**Interfaces — Consumes:** Task 1 `QuoteMath.Compute`, Task 2 fields. **Produces:** `RequestForQuotation.Totals` (`QuoteTotals`), `RequestForQuotation.IsMixed`, `RequestForQuotation.PayText`; `PoRfqSelection.Totals`, `PoRfqSelection.IsMixed`, `PoRfqSelection.PayText`, `PoRfqSelection.IsBaseEditable` (= !IsMixed); `PurchaseOrder.IsMixedCurrency` (= Rates != "").

- [ ] **Step 1: Extend `QuoteMathSelfCheck`** with model checks: an RFQ built from the sample lines (RfqItem quantities/prices giving those totals) → `BaseAmount` 18807.80, `NetTaxableAmount` 19407.80, `EffectiveVatAmount` 500, `TotalLandedCost` 19907.80, `ReverseChargeVatAmount` 455.39 (2dp), `FormattedDisplayAmount` "≈ AED 19,907.80", `VatBadgeText` "Mixed VAT", `PayText` as above; a plain RFQ (2 lines, freight, discount, "5%") → identical to the old formula; `new PoRfqSelection(sampleRfq)` → `DisplayTotalAmount` 19907.80, items carry B's "USD"/"RC", `IsBaseEditable` false; header-only RFQ (`ItemsLoaded=false`, QuoteAmount 100, "5%") → total 105.
- [ ] **Step 2:** quick → Expected: FAIL on the first new assertion.
- [ ] **Step 3:** Implement. RFQ: lines = quoted priced items as `MoneyLine(LineTotal, Currency, VatType)`, else one line `QuoteAmount` (lump sum / header-only); all money properties read `Totals` (computed per get — no caching, matches today). Formatted amounts prefix "≈ " when `HasForeignLines`; `FinancialBreakdownSummary` appends "Pay: {PayText}" when PayText is not empty; `VatBadgeText` "Mixed VAT" when HasMixedVat. Raise the derived properties when an item's Currency/VatType changes (same place items' price changes are raised today). PoRfqSelection: same, with selected items; when `IsMixed`, `BaseAmount` ignores `CustomBaseAmount`; `OnItemSelectionOrPriceChanged` also fires on Currency/VatType change. `ApplySelectionToPo` copies `Rates` from the linked RFQ and each item's Currency/VatType.
- [ ] **Step 4:** quick → PASS; flow → PASS.

### Task 4: Add Quote window

**Files:** `PageModels/PrListPageModel.Rfq.cs`, `Models/RfqItem.cs` (typing "1240 usd"; `TagText`, `HasOverride`), `Models/QuoteRateRow.cs` (new: `Currency`, `MainCurrency`, `Rate` decimal?, `Label` "1 USD ="), `Views/Modals/AddRfqModal.xaml` + `.xaml.cs`.

**Interfaces — Produces:** `PrListPageModel.EditingRfqRates` (`ObservableCollection<QuoteRateRow>`), `HasEditingRfqRates`, `RfqLedgerRc` / `HasRfqLedgerRc`, `RfqLedgerPay` / `HasRfqLedgerPay`, `SetRfqLineCurrency(RfqItem, string?)`, `SetRfqLineVat(RfqItem, string?)`.

- [ ] **Step 1: Self-check** (pure parts, in `QuoteMathSelfCheck`): `RfqItem.QuotedUnitPriceText = "1240 usd"` → price 1240, Currency "USD"; `= "Regret"` → note, Currency unchanged; `= "850"` → Currency unchanged; `TagText` for (USD,RC) "USD · RC", (null,"V0") "0%", (null,null) "".
- [ ] **Step 2:** quick → FAIL.
- [ ] **Step 3:** Implement model bits, then page model: `RecalculateRfqTotals` uses `QuoteMath.Compute` with `EditingRfqItems` and the rate rows; keeps rate rows in step with the foreign currencies on the lines (new row prefilled with `DefaultRate` from Settings; rows for unused currencies removed; all rows re-filled when the main currency changes); ledger: base/taxable/VAT in main currency, VAT label "VAT (mixed)" when HasMixedVat, RC line in brackets when RcVat > 0 and mixed, pay line when PayText not empty, grand total prefixed "≈ " when HasForeignLines. Item Currency/VatType changes trigger the recalc. Save: collapse overrides via `QuoteMath.Override` against the final main currency/VAT; block with `"Enter the exchange rate for {cur}."` (same error path the save already uses for validation) when any rate is missing or ≤ 0; write `EditingRfq.Rates = FormatRates(rows used)`. Open (edit): rows from `ParseRates(rfq.Rates)`.
- [ ] **Step 4:** XAML: a new 74 px column after UNIT RATE headed "CUR · VAT" holding a `DropDownButton` (content `TagText`, or the quote's "AED · 5%" in `AppTextTertiary` when following; accent foreground when overridden) whose `MenuFlyout` is filled in `Opening` from code-behind: currency `RadioMenuFlyoutItem`s (main first, then `AvailableCurrencies`), separator, VAT radios (5%, RC, 0%), separator, "Back to quote default (AED, 5%)". Header card: an `ItemsControl` of rate rows ("1 USD =" TextBox "AED"), visible when `HasEditingRfqRates`. Ledger: RC row, pay line, unchanged otherwise.
- [ ] **Step 5:** quick → PASS. Build, launch on the 20k copy, enter the canvas sample via real input; screenshot light + dark; reopen and confirm everything round-trips; confirm an all-AED quote looks as before.

### Task 5: PO window

**Files:** `Views/Modals/AddPoModal.xaml` + `.xaml.cs`, `Models/PoRfqSelection.cs` (`TagText` on item selection), `Procure.App/Views/Modals/LineTaxMenu.cs` (new, shared with Tasks 4 and 7: `static void Fill(MenuFlyout menu, string? lineCur, string? lineVat, string mainCur, string defVat, IReadOnlyList<string> currencies, Action<string?> setCur, Action<string?> setVat)`), `PrListPageModel.Po.cs` (PO rates).

- [ ] **Step 1:** Each PO line gets the same CUR · VAT `DropDownButton` as the quote (filled by `LineTaxMenu.Fill`); the line's tag shows when overridden; changing it re-totals the card. Rates: the card carries the linked quote's rates (`PoRfqSelection.Rates`), refilled from Settings for a currency the quote had no rate for, shown as "1 USD = [ ] AED" rows when the card has foreign lines; save blocked while one is missing. Base TextBox `IsReadOnly` while `IsMixed` (tooltip "Worked out from the lines while they differ in currency or VAT"); pay line under the total when `PayText` is not empty.
- [ ] **Step 2:** Build, launch, raise a PO from the sample quote; confirm total ≈ AED 19,907.80, PO card shows "≈ AED 19,907.80", reopen the PO and confirm lines keep USD/RC; change one PO line to 0% and confirm the total; flow → PASS.

### Task 6: PCR (PDF + Excel)

**Files:** `Services/Export/PcrPdfExporter.cs`, `Services/Export/PcrExcelExporter.cs`, `Services/Export/PcrDiscountSelfCheck.cs` (new check).

- [ ] **Step 1: Self-check:** export the sample quote beside an all-AED quote: PDF text contains "USD" and "1,240.00" on the actuator row and "Mixed" in the VAT row; Excel's actuator cell for Gulf Valves carries USD; totals 19,907.80 and 20,254.50.
- [ ] **Step 2:** quick → FAIL.
- [ ] **Step 3:** Line cells use the line's effective currency (`QuoteMath.Cur(item.Currency ?? rfq.Currency)`) for the figure, its width measurement and the local-equivalent conversion; in currency-in-header mode a line whose currency differs from the column's prints its currency in the cell. VAT row text "Mixed" when `HasMixedVat`. Excel: same rule for the number format/currency of line cells.
- [ ] **Step 4:** quick → PASS; open the exported PDF/Excel from the app and look at them.

### Task 7: Batch quote window (one vendor quote across several PRs)

**Files:** `PageModels/PrListPageModel.BatchRfqPo.cs`, `Views/Modals/BatchRfqModal.xaml` + `.xaml.cs`.

- [ ] **Step 1:** Same as Task 4 for `BatchEditingRfqItems`: CUR · VAT column via `LineTaxMenu`, rate rows, totals through `QuoteMath`, pay line, save collapses overrides and writes `Rates` on every RFQ it creates, blocked on a missing rate; each created quote's lines keep their currency/VAT.
- [ ] **Step 2:** Build, launch, batch-quote two PRs with one USD line; open each created quote and confirm the line and rate.

### Task 8: End-to-end flow check

**Files:** `ProcurementFlowSelfCheck.cs` (phase 09h `MixedQuoteEndToEndAsync`).

- [ ] **Step 1:** One phase walking the whole path on a fresh PR with the canvas sample: save the mixed quote and an all-AED rival (Emirates Flow: 8,800 / 840 / 9,400 / 250, 5%) → reload → totals 19,907.80 and 20,254.50; PCR PDF + Excel export of both succeed and the PDF text carries "USD" on the actuator row; raise a PO from the mixed quote through `PoRfqSelection` + the PO save path → PO Value 19,907.80, Rates "USD=3.6725", the actuator line USD/RC; reload the PO → same; last paid price for the actuator is USD 1,240; Suppliers & Items price history row for the actuator is in USD; merge-restructure path is covered by Task 2's copies (assert the copied quote keeps B's USD/RC if the phase can call the split cheaply, else ledger a ruling).
- [ ] **Step 2:** flow on a fresh 20k copy → PASS all phases.

### Final

Whole-branch review (fresh reviewer, most capable model) against the working-tree diff since `c60ae4c` limited to this plan's files; one fix pass; flow + quick on a fresh 20k copy; rebuild and launch on the real DB; report as an artifact (Before/Now).
