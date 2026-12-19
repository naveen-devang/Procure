using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Procure.Models;
using Procure.Services.Export;
using Procure.Utilities;

namespace Procure.PageModels
{
    /// <summary>Per-line currency and VAT in the quote windows: the exchange-rate rows, the extra ledger
    /// lines, and the save rules. The money itself is QuoteMath's.</summary>
    public partial class PrListPageModel
    {
        /// <summary>"1 USD = [3.6725] AED" - one row per currency the quote's lines use besides its own.</summary>
        public ObservableCollection<QuoteRateRow> EditingRfqRates { get; } = new();

        [ObservableProperty]
        public partial bool ShowEditingRfqRates { get; set; }

        /// <summary>Reverse-charge VAT on the RC lines of a mixed quote, in brackets: reported, never paid.</summary>
        [ObservableProperty]
        public partial string RfqLedgerRc { get; set; } = string.Empty;

        [ObservableProperty]
        public partial bool HasRfqLedgerRc { get; set; }

        /// <summary>"Pay the vendor AED 10,800.00 + USD 2,480.00" when more than one currency is involved.</summary>
        [ObservableProperty]
        public partial string RfqLedgerPay { get; set; } = string.Empty;

        [ObservableProperty]
        public partial bool HasRfqLedgerPay { get; set; }

        /// <summary>Freight, other charges and the overall discount's own currency and VAT in the quote window.</summary>
        public ChargeTag RfqFreightTag { get; } = new() { Name = "Freight" };
        public ChargeTag RfqOtherTag { get; } = new() { Name = "Other Charges" };
        public ChargeTag RfqDiscountTag { get; } = new() { Name = "Overall Discount" };
        private IEnumerable<ChargeTag> RfqChargeTags => new[] { RfqFreightTag, RfqOtherTag, RfqDiscountTag };

        /// <summary>What a "%" typed in the discount box is a % of: the whole base while the discount follows
        /// the quote, else the lines in its own currency and VAT.</summary>
        [ObservableProperty]
        public partial decimal RfqDiscountPercentBase { get; set; }

        /// <summary>A charge in its own currency or VAT, as typed: "USD 200.00 · RC", "0%"; empty when it follows the quote.</summary>
        [ObservableProperty] public partial string RfqLedgerFreightDetail { get; set; } = string.Empty;
        [ObservableProperty] public partial string RfqLedgerOtherDetail { get; set; } = string.Empty;
        [ObservableProperty] public partial string RfqLedgerDiscountDetail { get; set; } = string.Empty;

        /// <summary>A discount bigger than the lines it comes off: how much of it does nothing.</summary>
        [ObservableProperty] public partial string RfqLedgerUnusedDiscount { get; set; } = string.Empty;
        [ObservableProperty] public partial bool HasRfqLedgerUnusedDiscount { get; set; }

        /// <summary>The window's charge tags, wired to re-total and loaded with a quote's (or none).</summary>
        private void LoadRfqChargeTags(RequestForQuotation? rfq)
        {
            RfqFreightTag.Load(NewRfqCurrency, NewRfqVatType, rfq?.FreightCurrency, rfq?.FreightVatType);
            RfqOtherTag.Load(NewRfqCurrency, NewRfqVatType, rfq?.OtherChargesCurrency, rfq?.OtherChargesVatType);
            RfqDiscountTag.Load(NewRfqCurrency, NewRfqVatType, rfq?.DiscountCurrency, rfq?.DiscountVatType);
        }

        // Closed, the window's charges go back to following the quote, as a fresh form's do: the board,
        // vendor picks and checks that use the window's figures without opening it must not see the last quote's.
        partial void OnIsAddRfqModalVisibleChanged(bool value)
        {
            if (!value) LoadRfqChargeTags(null);
        }

        /// <summary>The quote's currency or VAT changed with the window open: lines and charges whose own value
        /// now equals it follow it at once. Not while opening - the lines then are the last quote's, which
        /// the save handed to that quote.</summary>
        private void FollowRfqDefaults()
        {
            if (!IsAddRfqModalVisible) return;
            CollapseLineOverrides(EditingRfqItems, NewRfqCurrency, NewRfqVatType);
            foreach (var tag in RfqChargeTags) tag.Follow(NewRfqCurrency, NewRfqVatType);
        }

        private IReadOnlyList<MoneyLine> RfqCharges() => QuoteMath.Charges(
            NewRfqFreight ?? 0m, RfqFreightTag.Currency, RfqFreightTag.VatType,
            NewRfqOtherCharges ?? 0m, RfqOtherTag.Currency, RfqOtherTag.VatType,
            NewRfqDiscount ?? 0m, RfqDiscountTag.Currency, RfqDiscountTag.VatType);

        /// <summary>"USD 200.00 · RC" / "0%" for a charge that differs from the quote; empty otherwise.</summary>
        private static string ChargeDetail(ChargeTag tag, decimal amount)
        {
            if (!tag.HasOverride || amount == 0m) return string.Empty;
            var vat = string.IsNullOrWhiteSpace(tag.VatType) ? string.Empty : QuoteMath.VatLabel(tag.VatType);
            if (string.IsNullOrWhiteSpace(tag.Currency)) return vat;
            return $"{QuoteMath.Cur(tag.Currency)} {amount:N2}" + (vat.Length > 0 ? " · " + vat : string.Empty);
        }

        /// <summary>A charge in the quote's currency, signed; "rate needed" while its currency has none.</summary>
        private static string ChargeFigure(decimal amount, ChargeTag tag, string mainCurrency, IReadOnlyDictionary<string, decimal> rates, int sign) =>
            QuoteMath.ToMain(amount, tag.Currency, mainCurrency, rates) is { } m ? SignedAmount(sign * m) : "rate needed";

        private static string UnusedDiscountText(QuoteTotals t, string currency) =>
            $"The discount is more than the lines it comes off: {QuoteMath.Cur(currency)} {t.UnusedDiscount:N2} of it is not used.";

        /// <summary>Settings' rates into the local currency, the built-in table filling any currency
        /// Settings has none for - the same table the PCR's local equivalents use.</summary>
        internal IReadOnlyDictionary<string, decimal> SettingsRatesToLocal()
        {
            var table = new Dictionary<string, decimal>(PcrCurrencyConversionOptions.DefaultRatesFor(_settingsService.LocalCurrency), StringComparer.OrdinalIgnoreCase);
            foreach (var r in _settingsService.CurrencyRates)
                if (r.Value > 0m) table[r.Key] = r.Value;
            return table;
        }

        private void SyncRfqRates(IEnumerable<MoneyLine> lines, IEnumerable<MoneyLine> charges)
        {
            SyncRates(EditingRfqRates, NewRfqCurrency, QuoteMath.UsedCurrencies(NewRfqCurrency, lines, charges), OnRfqRateRowChanged);
            ShowEditingRfqRates = EditingRfqRates.Any(r => r.NeedsEntry);
        }

        private void OnRfqRateRowChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(QuoteRateRow.Rate)) RecalculateRfqTotals();
        }

        /// <summary>The batch quote window's rate rows: the same rule as the quote window's.</summary>
        public ObservableCollection<QuoteRateRow> BatchRfqRates { get; } = new();

        [ObservableProperty]
        public partial bool ShowBatchRfqRates { get; set; }

        [ObservableProperty]
        public partial string BatchRfqPay { get; set; } = string.Empty;

        [ObservableProperty]
        public partial bool HasBatchRfqPay { get; set; }

        /// <summary>"VAT: 425.00", or with the reverse charge reported beside it.</summary>
        [ObservableProperty]
        public partial string BatchRfqVatText { get; set; } = string.Empty;

        /// <summary>The shared-quote window's charges, as the quote window's (<see cref="RfqFreightTag"/>).</summary>
        public ChargeTag BatchRfqFreightTag { get; } = new() { Name = "Freight" };
        public ChargeTag BatchRfqOtherTag { get; } = new() { Name = "Other Charges" };
        public ChargeTag BatchRfqDiscountTag { get; } = new() { Name = "Total Discount" };
        private IEnumerable<ChargeTag> BatchRfqChargeTags => new[] { BatchRfqFreightTag, BatchRfqOtherTag, BatchRfqDiscountTag };

        [ObservableProperty] public partial decimal BatchRfqDiscountPercentBase { get; set; }
        [ObservableProperty] public partial string BatchRfqUnusedDiscount { get; set; } = string.Empty;
        [ObservableProperty] public partial bool HasBatchRfqUnusedDiscount { get; set; }

        private void LoadBatchRfqChargeTags()
        {
            foreach (var tag in BatchRfqChargeTags) tag.Load(BatchRfqCurrency, BatchRfqVatType, null, null);
        }

        // Closed, the shared window's charges go back to following the quote (see the quote window's).
        partial void OnIsBatchRfqModalVisibleChanged(bool value)
        {
            if (!value) LoadBatchRfqChargeTags();
        }

        private void FollowBatchRfqDefaults()
        {
            if (!IsBatchRfqModalVisible) return;
            CollapseLineOverrides(BatchEditingRfqItems, BatchRfqCurrency, BatchRfqVatType);
            foreach (var tag in BatchRfqChargeTags) tag.Follow(BatchRfqCurrency, BatchRfqVatType);
        }

        private IReadOnlyList<MoneyLine> BatchRfqCharges() => QuoteMath.Charges(
            BatchRfqFreight ?? 0m, BatchRfqFreightTag.Currency, BatchRfqFreightTag.VatType,
            BatchRfqOtherCharges ?? 0m, BatchRfqOtherTag.Currency, BatchRfqOtherTag.VatType,
            BatchRfqDiscount ?? 0m, BatchRfqDiscountTag.Currency, BatchRfqDiscountTag.VatType);

        private void SyncBatchRfqRates(IEnumerable<MoneyLine> lines, IEnumerable<MoneyLine> charges)
        {
            SyncRates(BatchRfqRates, BatchRfqCurrency, QuoteMath.UsedCurrencies(BatchRfqCurrency, lines, charges), OnBatchRfqRateRowChanged);
            ShowBatchRfqRates = BatchRfqRates.Any(r => r.NeedsEntry);
        }

        private void OnBatchRfqRateRowChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(QuoteRateRow.Rate)) RecalculateBatchRfqTotals();
        }

        /// <summary>The quoted lines as money, each in its own currency and VAT.</summary>
        private static List<MoneyLine> QuotedMoney(IEnumerable<RfqItem>? items) =>
            (items ?? Enumerable.Empty<RfqItem>()).Where(i => i.IsQuoted).Select(i => new MoneyLine(i.LineTotal, i.Currency, i.VatType)).ToList();

        private void SyncRates(ObservableCollection<QuoteRateRow> rows, string? mainCurrency, IEnumerable<string> usedCurrencies, PropertyChangedEventHandler onRateChanged)
        {
            QuoteMath.SyncRateRows(rows, mainCurrency, usedCurrencies, _settingsService.LocalCurrency, SettingsRatesToLocal());
            foreach (var row in rows)
            {
                row.PropertyChanged -= onRateChanged;
                row.PropertyChanged += onRateChanged;
            }
        }

        /// <summary>The rows a saved quote was priced at, before the first recalculation, so opening it
        /// keeps its rates instead of taking today's from Settings.</summary>
        private static void LoadRateRows(ObservableCollection<QuoteRateRow> rows, string? rates, string? mainCurrency)
        {
            rows.Clear();
            foreach (var r in QuoteMath.ParseRates(rates))
                rows.Add(new QuoteRateRow { Currency = r.Key, MainCurrency = QuoteMath.Cur(mainCurrency), Rate = r.Value });
        }

        /// <summary>Null when every row has a positive rate; otherwise what to tell the user.</summary>
        internal static string? MissingRateMessage(IEnumerable<QuoteRateRow> rows)
        {
            var missing = rows.FirstOrDefault(r => r.Rate is not > 0m);
            return missing is null ? null
                : $"Enter the exchange rate for {missing.Currency}: how many {missing.MainCurrency} is 1 {missing.Currency}.";
        }

        /// <summary>A line whose currency or VAT is the same as its quote's saves as "follow the quote",
        /// so changing the quote later moves it too.</summary>
        internal static void CollapseLineOverrides(IEnumerable<RfqItem> lines, string? currency, string? vatType)
        {
            foreach (var line in lines)
            {
                line.Currency = QuoteMath.Override(line.Currency, currency);
                line.VatType = QuoteMath.Override(line.VatType, vatType, isVat: true);
            }
        }

        /// <summary>The ledger lines every quote window shows from one set of totals.</summary>
        private void ApplyRfqLedger(QuoteTotals t, string currency, string vatType)
        {
            var approx = t.HasForeignLines ? "≈ " : string.Empty;
            FormattedCalculatedRfqGrandTotal = $"{approx}{currency} {t.Total:N2}";
            RfqLedgerBase = $"{approx}{t.Base:N2}";
            RfqLedgerTaxable = $"{t.Taxable:N2}";
            // The title follows the type: "VAT 5%", "VAT RC", "VAT V0". Under reverse charge the
            // buyer works out the 5% and reports it but pays the supplier only the taxable amount,
            // so the amount is shown in brackets and never added to the total. Mixed lines: the VAT
            // charged, with the reverse charge on a line of its own.
            RfqLedgerVatLabel = t.HasMixedVat ? "VAT charged" : $"VAT {vatType}";
            RfqLedgerVat = !t.HasMixedVat && vatType == "RC" ? $"({t.RcVat:N2})" : $"{t.Vat:N2}";
            HasRfqLedgerRc = t.HasMixedVat && t.RcVat > 0m;
            RfqLedgerRc = $"({t.RcVat:N2})";
            RfqLedgerPay = t.PayText.Length > 0 ? "Pay the vendor " + t.PayText : string.Empty;
            HasRfqLedgerPay = t.PayText.Length > 0;
        }
    }
}
