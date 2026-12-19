using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Procure.Models
{
    public partial class RequestForQuotation : ObservableModel
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid PrId { get; set; }

        /// <summary>Position in the PR's RFQ list (dragged by the user). Every list, the PCR export and
        /// the PO wizard show RFQs in this order. Saved only by ReorderRfqsAsync; a new RFQ goes last.</summary>
        public int SortOrder { get; set; }

        [ObservableProperty]
        public partial string RfqNo { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string Vendor { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string Status { get; set; } = RfqStatus.Sent;

        [ObservableProperty]
        public partial DateTime? SentDate { get; set; }

        [ObservableProperty]
        public partial DateTime? QuoteReceivedDate { get; set; }

        [ObservableProperty]
        public partial string Currency { get; set; } = "AED";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(BaseAmount))]
        [NotifyPropertyChangedFor(nameof(EffectiveVatAmount))]
        [NotifyPropertyChangedFor(nameof(DisplayTotalAmount))]
        [NotifyPropertyChangedFor(nameof(TotalLandedCost))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplayAmount))]
        [NotifyPropertyChangedFor(nameof(FormattedBaseAmount))]
        [NotifyPropertyChangedFor(nameof(FinancialBreakdownSummary))]
        public partial decimal? QuoteAmount { get; set; }

        [ObservableProperty]
        public partial string PaymentTerms { get; set; } = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(EffectiveVatAmount))]
        [NotifyPropertyChangedFor(nameof(DisplayTotalAmount))]
        [NotifyPropertyChangedFor(nameof(TotalLandedCost))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplayAmount))]
        [NotifyPropertyChangedFor(nameof(FormattedVatAmount))]
        [NotifyPropertyChangedFor(nameof(FinancialBreakdownSummary))]
        [NotifyPropertyChangedFor(nameof(VatBadgeText))]
        public partial string VatType { get; set; } = "5%"; // 5%, RC, V0

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FreightAmount))]
        [NotifyPropertyChangedFor(nameof(NetTaxableAmount))]
        [NotifyPropertyChangedFor(nameof(EffectiveVatAmount))]
        [NotifyPropertyChangedFor(nameof(DisplayTotalAmount))]
        [NotifyPropertyChangedFor(nameof(TotalLandedCost))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplayAmount))]
        [NotifyPropertyChangedFor(nameof(FormattedFreight))]
        [NotifyPropertyChangedFor(nameof(FinancialBreakdownSummary))]
        [NotifyPropertyChangedFor(nameof(FormattedFreightBadge))]
        [NotifyPropertyChangedFor(nameof(HasFreight))]
        public partial decimal? Freight { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(OtherChargesAmount))]
        [NotifyPropertyChangedFor(nameof(NetTaxableAmount))]
        [NotifyPropertyChangedFor(nameof(EffectiveVatAmount))]
        [NotifyPropertyChangedFor(nameof(DisplayTotalAmount))]
        [NotifyPropertyChangedFor(nameof(TotalLandedCost))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplayAmount))]
        [NotifyPropertyChangedFor(nameof(FormattedOtherCharges))]
        [NotifyPropertyChangedFor(nameof(FinancialBreakdownSummary))]
        [NotifyPropertyChangedFor(nameof(FormattedOtherChargesBadge))]
        [NotifyPropertyChangedFor(nameof(HasOtherCharges))]
        public partial decimal? OtherCharges { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DiscountAmount))]
        [NotifyPropertyChangedFor(nameof(NetTaxableAmount))]
        [NotifyPropertyChangedFor(nameof(EffectiveVatAmount))]
        [NotifyPropertyChangedFor(nameof(DisplayTotalAmount))]
        [NotifyPropertyChangedFor(nameof(TotalLandedCost))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplayAmount))]
        [NotifyPropertyChangedFor(nameof(FormattedDiscount))]
        [NotifyPropertyChangedFor(nameof(FinancialBreakdownSummary))]
        [NotifyPropertyChangedFor(nameof(HasDiscount))]
        public partial decimal? Discount { get; set; }

        [ObservableProperty]
        public partial string Incoterms { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string DeliveryLeadTime { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string Warranty { get; set; } = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasTechnicalApproval))]
        [NotifyPropertyChangedFor(nameof(IsTechnicallyApproved))]
        [NotifyPropertyChangedFor(nameof(IsTechnicallyNotApproved))]
        [NotifyPropertyChangedFor(nameof(IsTechnicallyCustom))]
        public partial string TechnicalApproval { get; set; } = string.Empty;

        public bool HasTechnicalApproval => !string.IsNullOrWhiteSpace(TechnicalApproval);

        public bool IsTechnicallyApproved => string.Equals(TechnicalApproval, "Approved", StringComparison.OrdinalIgnoreCase);

        public bool IsTechnicallyNotApproved => string.Equals(TechnicalApproval, "Not Approved", StringComparison.OrdinalIgnoreCase);

        /// <summary>Anything typed through "Custom…", e.g. "Only item 1 approved – item 2 failed the test".</summary>
        public bool IsTechnicallyCustom => HasTechnicalApproval && !IsTechnicallyApproved && !IsTechnicallyNotApproved;

        // A custom approval is one string ("what – reason") so the PCR prints it as-is and no column is added.
        public const string ApprovalReasonSeparator = " – ";

        public static string JoinApproval(string? what, string? reason)
        {
            what = what?.Trim() ?? string.Empty;
            reason = reason?.Trim() ?? string.Empty;
            return what.Length == 0 ? reason : reason.Length == 0 ? what : what + ApprovalReasonSeparator + reason;
        }

        public static (string What, string Reason) SplitApproval(string? text)
        {
            text = text?.Trim() ?? string.Empty;
            int i = text.IndexOf(ApprovalReasonSeparator, StringComparison.Ordinal);
            return i < 0 ? (text, string.Empty) : (text[..i], text[(i + ApprovalReasonSeparator.Length)..]);
        }

        internal static void ApprovalSelfCheck()
        {
            static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException("Technical approval: " + what); }
            Check(JoinApproval(" Only item 1 approved ", " item 2 failed ") == "Only item 1 approved – item 2 failed", "join both");
            Check(JoinApproval("Only item 1 approved", "") == "Only item 1 approved", "join what only");
            Check(JoinApproval("", "pending drawing") == "pending drawing", "join reason only");
            Check(JoinApproval(" ", null) == "", "join nothing");
            Check(SplitApproval("Only item 1 approved – item 2 failed – retest") == ("Only item 1 approved", "item 2 failed – retest"), "split at first");
            Check(SplitApproval("Old free text") == ("Old free text", ""), "split legacy");
            Check(new RequestForQuotation { TechnicalApproval = "Items 1, 3 approved" }.IsTechnicallyCustom, "custom flag");
            Check(!new RequestForQuotation { TechnicalApproval = "approved" }.IsTechnicallyCustom, "standard is not custom");
        }

        [ObservableProperty]
        public partial string SharedPrs { get; set; } = string.Empty;

        /// <summary>Exchange rates the quote was priced at, for the currencies its lines use other than
        /// its own: "USD=3.6725" is 1 USD = 3.6725 of <see cref="Currency"/>. Empty when every line is in
        /// the quote's currency. Saved with the quote so its totals never move when Settings changes.</summary>
        [ObservableProperty]
        public partial string Rates { get; set; } = string.Empty;

        // Each charge's own currency and VAT; null follows the quote (Currency / VatType), as a line's does.
        [ObservableProperty] public partial string? FreightCurrency { get; set; }
        [ObservableProperty] public partial string? FreightVatType { get; set; }
        [ObservableProperty] public partial string? OtherChargesCurrency { get; set; }
        [ObservableProperty] public partial string? OtherChargesVatType { get; set; }
        [ObservableProperty] public partial string? DiscountCurrency { get; set; }
        [ObservableProperty] public partial string? DiscountVatType { get; set; }
        partial void OnFreightCurrencyChanged(string? value) => NotifyCalculationsChanged();
        partial void OnFreightVatTypeChanged(string? value) => NotifyCalculationsChanged();
        partial void OnOtherChargesCurrencyChanged(string? value) => NotifyCalculationsChanged();
        partial void OnOtherChargesVatTypeChanged(string? value) => NotifyCalculationsChanged();
        partial void OnDiscountCurrencyChanged(string? value) => NotifyCalculationsChanged();
        partial void OnDiscountVatTypeChanged(string? value) => NotifyCalculationsChanged();

        /// <summary>Freight, other charges and discount for <see cref="Utilities.QuoteMath"/>, each in its own currency and VAT.</summary>
        public IReadOnlyList<Utilities.MoneyLine> MoneyCharges() => Utilities.QuoteMath.Charges(
            FreightAmount, FreightCurrency, FreightVatType, OtherChargesAmount, OtherChargesCurrency, OtherChargesVatType,
            DiscountAmount, DiscountCurrency, DiscountVatType);

        [ObservableProperty]
        public partial ObservableCollection<RfqItem> Items { get; set; } = new();

        /// <summary>False on a quote that came from the board's header-only read, whose Items are
        /// simply not fetched yet. "Not loaded" must never be mistaken for "the user deleted every
        /// line": a save that acts on that reading deletes the vendor's prices for good.</summary>
        public bool ItemsLoaded { get; set; } = true;

        public int PricedItemsCount => Items?.Count(i => i.IsQuoted && (i.QuotedUnitPrice.HasValue && i.QuotedUnitPrice.Value > 0 || i.LineTotal > 0)) ?? 0;
        public int QuotedItemsCount => Items?.Count(i => i.IsQuoted) ?? 0;
        public int TotalItemsCount => Items?.Count ?? 0;

        public bool HasLineItems => Items != null && Items.Count > 0;

        // ---- Coverage against the requisition ------------------------------------------------
        // Plain fields, not observable properties: they are recomputed in one pass by
        // PurchaseRequisition.RecalculateDerived() (an RFQ has no reference back to its PR, and
        // recomputing them per binding read would walk the PR's lines on every card repaint).
        // PrLineCount 0 means "never computed" - the badge then falls back to counting the quote
        // against itself, which is all a detached RFQ can honestly say.

        /// <summary>How many lines the parent PR has.</summary>
        public int PrLineCount { get; internal set; }

        /// <summary>How many of them this quote actually lists.</summary>
        public int PrLinesCovered { get; internal set; }

        /// <summary>How many of them this quote has put a price against.</summary>
        public int PrLinesPriced { get; internal set; }

        /// <summary>A PR line whose quantity has moved since this quote was priced. The quote keeps
        /// the number the vendor gave; this is the flag that says to go back and re-ask.</summary>
        public int PrLinesQuantityDrifted { get; internal set; }

        public bool HasQuantityDrift => PrLinesQuantityDrifted > 0;

        public string QuantityDriftBadge => PrLinesQuantityDrifted switch
        {
            0 => string.Empty,
            1 => "Qty changed since quote (1 item)",
            _ => $"Qty changed since quote ({PrLinesQuantityDrifted} items)"
        };

        public int PrLinesMissing => Math.Max(0, PrLineCount - PrLinesCovered);
        public bool HasMissingPrLines => PrLinesMissing > 0;

        public string MissingPrLinesBadge => PrLinesMissing switch
        {
            0 => string.Empty,
            1 => "Missing 1 item",
            _ => $"Missing {PrLinesMissing} items"
        };

        public bool IsFullQuote => PrLineCount > 0
            ? PrLinesPriced == PrLineCount
            : HasLineItems && TotalItemsCount > 0 && PricedItemsCount == TotalItemsCount;

        public bool IsPartialQuote => PrLineCount > 0
            ? PrLinesPriced > 0 && PrLinesPriced < PrLineCount
            : HasLineItems && PricedItemsCount > 0 && PricedItemsCount < TotalItemsCount;

        public bool HasQuoteCompletenessBadge => HasLineItems && IsQuoteReceived && PricedItemsCount > 0;

        public string QuoteCompletenessBadge
        {
            get
            {
                if (!HasLineItems || !IsQuoteReceived || PricedItemsCount == 0) return string.Empty;
                // Against the requisition where we know it. The old text compared the quote with
                // itself, so a quote covering one of two PR items still read "Full Quote (1 items)".
                if (PrLineCount > 0)
                {
                    return IsFullQuote
                        ? $"Full Quote ({PrLinesPriced} of {PrLineCount})"
                        : $"Partial ({PrLinesPriced} of {PrLineCount})";
                }
                if (IsPartialQuote) return $"Partial ({PricedItemsCount}/{TotalItemsCount} items)";
                return $"Full Quote ({PricedItemsCount} items)";
            }
        }

        public bool IsSharedRfq => !string.IsNullOrWhiteSpace(SharedPrs);

        public bool IsQuoteReceived => Status == RfqStatus.QuoteReceived || QuoteReceivedDate.HasValue || (QuoteAmount.HasValue && QuoteAmount.Value > 0) || (HasLineItems && PricedItemsCount > 0 && BaseAmount > 0);

        public bool HasFreight => Freight.HasValue && Freight.Value > 0;

        public bool HasOtherCharges => OtherCharges.HasValue && OtherCharges.Value > 0;

        public bool HasDiscount => Discount.HasValue && Discount.Value > 0;

        /// <summary>Every money figure on this quote, in its main currency, from the one rule in
        /// <see cref="Utilities.QuoteMath"/>. Lines that carry their own currency or VAT are grouped and
        /// converted at <see cref="Rates"/>; a quote whose lines all follow it gives today's figures.
        /// Worked out on every read, as the item sums always were.</summary>
        public Utilities.QuoteTotals Totals => Utilities.QuoteMath.Compute(Currency, VatType, MoneyLines(), MoneyCharges(),
            string.IsNullOrEmpty(Rates) ? null : Utilities.QuoteMath.ParseRates(Rates));

        private IEnumerable<Utilities.MoneyLine> MoneyLines()
        {
            // Priced lines when there are any; otherwise the lump sum (also what a board-only read,
            // whose lines are not loaded, has - QuoteAmount is the saved base).
            if (HasLineItems && (PricedItemsCount > 0 || Items.Any(i => i.IsQuoted && i.LineTotal > 0)))
                return Items.Where(i => i.IsQuoted).Select(i => new Utilities.MoneyLine(i.LineTotal, i.Currency, i.VatType));
            return new[] { new Utilities.MoneyLine(QuoteAmount ?? 0m, null, null) };
        }

        public bool IsMixed => Totals.IsMixed;

        /// <summary>Lines in another currency than the quote's - its figures are then conversions. A board-only
        /// read cannot see its lines; a saved rate means it has some.</summary>
        public bool HasForeignLines => ItemsLoaded ? Totals.HasForeignLines : !string.IsNullOrEmpty(Rates);

        /// <summary>"AED 10,800.00 + USD 2,480.00" when the vendor is paid in more than one currency.</summary>
        public string PayText => Totals.PayText;

        public decimal BaseAmount => Totals.Base;

        public decimal FreightAmount => Freight ?? 0m;

        public decimal OtherChargesAmount => OtherCharges ?? 0m;

        public decimal DiscountAmount => Discount ?? 0m;

        public decimal NetTaxableAmount => Totals.Taxable;

        public decimal EffectiveVatAmount => Totals.Vat;

        /// <summary>Reverse charge: the buyer works out 5% VAT on the taxable amount and reports it,
        /// but pays the supplier only the taxable amount. Shown on the PCR sheet, never part of
        /// <see cref="EffectiveVatAmount"/> or any total. With mixed lines, only the RC lines'.</summary>
        public decimal ReverseChargeVatAmount => Totals.RcVat;

        public decimal DisplayTotalAmount => Totals.Total;

        public decimal TotalLandedCost => DisplayTotalAmount;

        /// <summary>A figure in the quote's currency, "≈ " in front when foreign lines were converted into it.</summary>
        private string Money(decimal amount) =>
            (HasForeignLines ? "≈ " : string.Empty) + Utilities.MoneyFormat.Format(Currency, amount);

        public string FormattedDisplayAmount => Money(DisplayTotalAmount);

        public string FormattedBaseAmount => Money(BaseAmount);

        /// <summary>A charge in its own currency, its VAT after it when that differs: "USD 200.00 · RC".</summary>
        private string Charge(decimal amount, string? currency, string? vatType) =>
            Utilities.MoneyFormat.Format(string.IsNullOrWhiteSpace(currency) ? Currency : Utilities.QuoteMath.Cur(currency), amount) + VatSuffix(vatType);

        private static string VatSuffix(string? vatType) =>
            string.IsNullOrWhiteSpace(vatType) ? string.Empty : " · " + Utilities.QuoteMath.VatLabel(vatType);

        public string FormattedFreight => Charge(FreightAmount, FreightCurrency, FreightVatType);

        public string FormattedOtherCharges => Charge(OtherChargesAmount, OtherChargesCurrency, OtherChargesVatType);

        public string FormattedDiscount => Charge(DiscountAmount, DiscountCurrency, DiscountVatType);

        public string FormattedVatAmount => Money(EffectiveVatAmount);

        public string FinancialBreakdownSummary
        {
            get
            {
                var t = Totals;
                if (t.Base <= 0)
                    return "Quote pending from vendor";

                string Fmt(decimal x) => Utilities.MoneyFormat.Format(Currency, x);
                var parts = new List<string> { $"Base: {(t.HasForeignLines ? "≈ " : "")}{Fmt(t.Base)}" };
                if (HasFreight) parts.Add($"Freight: {FormattedFreight}");
                if (HasOtherCharges) parts.Add($"Other: {FormattedOtherCharges}");
                if (HasDiscount) parts.Add($"Discount: -{FormattedDiscount}");

                if (t.HasMixedVat)
                {
                    parts.Add($"VAT: {Fmt(t.Vat)}");
                    if (t.RcVat > 0) parts.Add($"Reverse charge: ({Fmt(t.RcVat)})");
                }
                else if (VatType == "5%")
                    parts.Add($"5% VAT: {Fmt(t.Vat)}");
                else if (VatType == "RC")
                    parts.Add("Reverse Charge (0% Tax)");
                else
                    parts.Add("Zero-Rated (0% Tax)");

                if (t.PayText.Length > 0) parts.Add("Pay: " + t.PayText);
                return string.Join("  •  ", parts);
            }
        }

        public bool HasPaymentTerms => !string.IsNullOrWhiteSpace(PaymentTerms);

        public bool HasDeliveryLeadTime => !string.IsNullOrWhiteSpace(DeliveryLeadTime);

        public bool HasIncoterms => !string.IsNullOrWhiteSpace(Incoterms);

        public bool HasVatBreakdown => (Totals.HasMixedVat ? EffectiveVatAmount > 0 : VatType == "5%") && BaseAmount > 0;

        public string VatBadgeText => Totals.HasMixedVat ? "Mixed VAT" : VatType switch
        {
            "5%" => "5% VAT",
            "RC" => "VAT: RC",
            "V0" => "Zero VAT",
            _ => string.IsNullOrWhiteSpace(VatType) ? "5% VAT" : $"VAT: {VatType}"
        };

        public string FormattedFreightBadge => HasFreight
            ? $"+ {Utilities.QuoteMath.Cur(string.IsNullOrWhiteSpace(FreightCurrency) ? Currency : FreightCurrency)} {FreightAmount:N0} Freight{VatSuffix(FreightVatType)}"
            : string.Empty;

        public string FormattedOtherChargesBadge => HasOtherCharges
            ? $"+ {Utilities.QuoteMath.Cur(string.IsNullOrWhiteSpace(OtherChargesCurrency) ? Currency : OtherChargesCurrency)} {OtherChargesAmount:N0} Other{VatSuffix(OtherChargesVatType)}"
            : string.Empty;

        public string FormattedLeadTimeBadge => HasDeliveryLeadTime
            ? $"Lead: {DeliveryLeadTime.Trim()}"
            : string.Empty;

        public string FormattedPaymentTermsBadge => HasPaymentTerms
            ? $"Terms: {PaymentTerms.Trim()}"
            : string.Empty;

        public string FormattedVatBreakdownInline
        {
            get
            {
                if (!HasVatBreakdown) return string.Empty;
                var cur = string.IsNullOrWhiteSpace(Currency) ? "AED" : Currency;
                var approx = HasForeignLines ? "≈ " : string.Empty;
                return $"(Base: {approx}{cur} {BaseAmount:N0} + VAT: {cur} {EffectiveVatAmount:N0})";
            }
        }

        public bool HasCommercialDetails => HasPaymentTerms ||
                                            HasIncoterms ||
                                            HasDeliveryLeadTime ||
                                            !string.IsNullOrWhiteSpace(VatType) ||
                                            HasFreight ||
                                            HasOtherCharges;

        // The vendor's most recent USABLE quote: RFQs that actually carry quote data outrank
        // newer ones that were merely (re-)sent — otherwise a re-sent, still-unquoted RFQ would
        // zero the vendor's numbers in every consumer that wants "the latest quote".
        public static RequestForQuotation? LatestQuoteForVendor(IEnumerable<RequestForQuotation>? rfqs, string? vendor)
        {
            if (rfqs == null) return null;
            var matches = rfqs
                .Where(r => string.IsNullOrWhiteSpace(vendor)
                    || string.Equals(r.Vendor?.Trim(), vendor.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            var quoted = matches.Where(r => r.IsQuoteReceived || r.TotalLandedCost > 0).ToList();
            var pool = quoted.Count > 0 ? quoted : matches;
            return pool.OrderBy(r => r.QuoteReceivedDate ?? r.SentDate ?? DateTime.MinValue).LastOrDefault();
        }

        public void NotifyCalculationsChanged()
        {
            OnPropertyChanged(nameof(BaseAmount));
            OnPropertyChanged(nameof(FreightAmount));
            OnPropertyChanged(nameof(OtherChargesAmount));
            OnPropertyChanged(nameof(DiscountAmount));
            OnPropertyChanged(nameof(NetTaxableAmount));
            OnPropertyChanged(nameof(EffectiveVatAmount));
            OnPropertyChanged(nameof(DisplayTotalAmount));
            OnPropertyChanged(nameof(TotalLandedCost));
            OnPropertyChanged(nameof(FormattedDisplayAmount));
            OnPropertyChanged(nameof(FormattedBaseAmount));
            OnPropertyChanged(nameof(FormattedFreight));
            OnPropertyChanged(nameof(FormattedOtherCharges));
            OnPropertyChanged(nameof(FormattedDiscount));
            OnPropertyChanged(nameof(FormattedVatAmount));
            OnPropertyChanged(nameof(FinancialBreakdownSummary));
            OnPropertyChanged(nameof(ReverseChargeVatAmount));
            OnPropertyChanged(nameof(IsMixed));
            OnPropertyChanged(nameof(HasForeignLines));
            OnPropertyChanged(nameof(PayText));
            OnPropertyChanged(nameof(VatBadgeText));
            OnPropertyChanged(nameof(HasVatBreakdown));
            OnPropertyChanged(nameof(FormattedVatBreakdownInline));
            OnPropertyChanged(nameof(HasFreight));
            OnPropertyChanged(nameof(HasOtherCharges));
            OnPropertyChanged(nameof(HasDiscount));
            OnPropertyChanged(nameof(FormattedFreightBadge));
            OnPropertyChanged(nameof(FormattedOtherChargesBadge));
            OnPropertyChanged(nameof(QuotedItemsCount));
            OnPropertyChanged(nameof(TotalItemsCount));
            OnPropertyChanged(nameof(IsPartialQuote));
            OnPropertyChanged(nameof(IsFullQuote));
            OnPropertyChanged(nameof(QuoteCompletenessBadge));
            OnPropertyChanged(nameof(HasQuoteCompletenessBadge));
            OnPropertyChanged(nameof(PrLinesMissing));
            OnPropertyChanged(nameof(HasMissingPrLines));
            OnPropertyChanged(nameof(MissingPrLinesBadge));
            OnPropertyChanged(nameof(HasQuantityDrift));
            OnPropertyChanged(nameof(QuantityDriftBadge));
            OnPropertyChanged(nameof(IsQuoteReceived));
            OnPropertyChanged(nameof(Warranty));
            OnPropertyChanged(nameof(TechnicalApproval));
            OnPropertyChanged(nameof(HasTechnicalApproval));
            OnPropertyChanged(nameof(IsTechnicallyApproved));
            OnPropertyChanged(nameof(IsTechnicallyNotApproved));
            OnPropertyChanged(nameof(IsTechnicallyCustom));
            // Chip visibility/text in the expanded panel; without these an RFQ edit leaves the
            // shared/payment-terms/lead-time chips showing pre-edit values until a full rebuild.
            OnPropertyChanged(nameof(IsSharedRfq));
            OnPropertyChanged(nameof(HasPaymentTerms));
            OnPropertyChanged(nameof(FormattedPaymentTermsBadge));
            OnPropertyChanged(nameof(HasDeliveryLeadTime));
            OnPropertyChanged(nameof(FormattedLeadTimeBadge));
            OnPropertyChanged(nameof(HasIncoterms));
            OnPropertyChanged(nameof(HasCommercialDetails));
        }
    }
}
