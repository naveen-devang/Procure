using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Procure.Models
{
    public partial class RfqItem : ObservableModel, Procure.Utilities.IPrLine
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid RfqId { get; set; }
        public Guid? PrItemId { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedDisplay))]
        public partial string ItemName { get; set; } = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedQuantity))]
        [NotifyPropertyChangedFor(nameof(LineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedLineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedListLineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplay))]
        public partial decimal Quantity { get; set; } = 1;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedQuantity))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplay))]
        public partial string Unit { get; set; } = "pcs";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedLineTotal))]
        [NotifyPropertyChangedFor(nameof(HasLineDiscount))]
        [NotifyPropertyChangedFor(nameof(FormattedListLineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplay))]
        public partial bool IsQuoted { get; set; } = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedQuotedUnitPrice))]
        [NotifyPropertyChangedFor(nameof(FormattedLineTotal))]
        [NotifyPropertyChangedFor(nameof(HasLineDiscount))]
        [NotifyPropertyChangedFor(nameof(FormattedListLineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplay))]
        public partial decimal? QuotedUnitPrice { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedDiscount))]
        [NotifyPropertyChangedFor(nameof(FormattedLineTotal))]
        [NotifyPropertyChangedFor(nameof(HasLineDiscount))]
        [NotifyPropertyChangedFor(nameof(FormattedListLineTotal))]
        [NotifyPropertyChangedFor(nameof(FormattedDisplay))]
        public partial decimal? Discount { get; set; }

        /// <summary>The Sl No. shown beside the line while editing (see Utilities.LineNumbers): the
        /// number it gets on the PCR / in Copy for email, or a dash. Display only, never saved.</summary>
        [ObservableProperty]
        public partial string LineNo { get; set; } = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedLastPrice))]
        public partial decimal? LastPrice { get; set; }

        /// <summary>What that last price was actually quoted in - may differ from this RFQ's own
        /// currency (a past purchase in USD compared against a fresh AED quote). Null means "not yet
        /// typed"; formatting falls back to "AED" the same way <see cref="Utilities.MoneyFormat"/>
        /// does everywhere else.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedLastPrice))]
        public partial string? LastPriceCurrency { get; set; }

        /// <summary>Set when Last price was filled in from a past PO: "PO 4500123 · Dell · 12 Aug 2026".
        /// Shown under the box, never saved; any change to the price or its currency clears it, since
        /// the figure is then no longer that PO's.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasLastPriceSource))]
        [NotifyPropertyChangedFor(nameof(LastPriceSourceShort))]
        public partial string LastPriceSource { get; set; } = string.Empty;

        public bool HasLastPriceSource => LastPriceSource.Length > 0;

        /// <summary>The part that fits under a 90 px box: "PO 4500123".</summary>
        public string LastPriceSourceShort
        {
            get
            {
                var cut = LastPriceSource.IndexOf("  ·  ", StringComparison.Ordinal);
                return cut < 0 ? LastPriceSource : LastPriceSource[..cut];
            }
        }

        /// <summary>What the vendor said instead of a price - "Regret", "No bid", "Item discontinued".
        /// Deliberately not a number and never part of any total: it prints where the dash would
        /// otherwise print, so a blank cell in the comparison says why it is blank.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedQuotedUnitPrice))]
        [NotifyPropertyChangedFor(nameof(HasPriceNote))]
        public partial string PriceNote { get; set; } = string.Empty;

        public bool HasPriceNote => !string.IsNullOrWhiteSpace(PriceNote);

        [ObservableProperty]
        public partial string Notes { get; set; } = string.Empty;

        /// <summary>This line's own currency and VAT ("5%", "RC", "V0"); null means "the quote's". An
        /// all-default quote has none, so it saves and totals exactly as before (see QuoteMath).</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TagText))]
        [NotifyPropertyChangedFor(nameof(HasOverride))]
        [NotifyPropertyChangedFor(nameof(FormattedLineTotal))]
        public partial string? Currency { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TagText))]
        [NotifyPropertyChangedFor(nameof(HasOverride))]
        public partial string? VatType { get; set; }

        /// <summary>"USD · RC" where this line differs from its quote; empty when it follows.</summary>
        public string TagText => Utilities.QuoteMath.Tag(Currency, VatType);

        public bool HasOverride => TagText.Length > 0;

        [ObservableProperty]
        public partial int SortOrder { get; set; }

        public decimal LineTotal => (IsQuoted && QuotedUnitPrice.HasValue && QuotedUnitPrice.Value > 0) 
            ? Quantity * Math.Max(0m, QuotedUnitPrice.Value - (Discount ?? 0m)) 
            : 0m;

        /// <summary>True when the printed unit price differs from the quoted one: a discount was
        /// taken off a real, still-positive price. A discount that wipes the price out prints the
        /// dash the sheet already uses for a zero, so there is nothing to strike.</summary>
        public bool HasLineDiscount => IsQuoted && QuotedUnitPrice is > 0
            && Discount is > 0 && QuotedUnitPrice.Value - Discount.Value > 0;

        public string FormattedQuantity
        {
            get
            {
                var unitStr = string.IsNullOrWhiteSpace(Unit) ? "pcs" : Unit;
                return $"{Quantity.ToString("G29", CultureInfo.InvariantCulture)} {unitStr}".Trim();
            }
        }

        public string FormattedQuotedUnitPrice
        {
            get
            {
                if (QuotedUnitPrice.HasValue && QuotedUnitPrice.Value > 0)
                {
                    return QuotedUnitPrice.Value.ToString("N2", CultureInfo.InvariantCulture);
                }
                return HasPriceNote ? PriceNote.Trim() : string.Empty;
            }
        }

        /// <summary>What the Unit Rate box reads and writes. A number is a price; anything else is
        /// kept verbatim as the note, with the price left empty so no total can pick it up.
        ///
        /// The setter does NOT raise its own change notification: the box would then be rewritten
        /// mid-word with the parsed value and the caret would jump to the end. Changes from
        /// elsewhere - a paste, a reload - do refresh it, through the two properties below.</summary>
        public string QuotedUnitPriceText
        {
            get => QuotedUnitPrice.HasValue
                ? QuotedUnitPrice.Value.ToString("0.####", CultureInfo.InvariantCulture)
                : (PriceNote ?? string.Empty);
            set
            {
                var text = (value ?? string.Empty).Trim();
                _suppressPriceTextEcho = true;
                try
                {
                    if (text.Length == 0)
                    {
                        QuotedUnitPrice = null;
                        PriceNote = string.Empty;
                    }
                    else if (decimal.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out var parsed)
                          || decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out parsed))
                    {
                        QuotedUnitPrice = parsed;
                        PriceNote = string.Empty;
                    }
                    else if (Utilities.SmartPriceParser.ParseWithDetectedCurrency(text) is { Amount: not null, Currency: { } typedCurrency }
                             && Utilities.SmartPriceParser.TryParse(text, typedCurrency, out var typedAmount, out _) && typedAmount.HasValue)
                    {
                        // "1240 usd", "$1,240": a price in that currency - the line now carries it.
                        QuotedUnitPrice = typedAmount;
                        PriceNote = string.Empty;
                        Currency = typedCurrency;
                    }
                    else
                    {
                        QuotedUnitPrice = null;
                        PriceNote = text;
                    }
                }
                finally
                {
                    _suppressPriceTextEcho = false;
                }
            }
        }

        private bool _suppressPriceTextEcho;

        partial void OnQuotedUnitPriceChanged(decimal? value) => RaisePriceTextChanged();
        partial void OnPriceNoteChanged(string value) => RaisePriceTextChanged();

        private void RaisePriceTextChanged()
        {
            if (_suppressPriceTextEcho) return;
            OnPropertyChanged(nameof(QuotedUnitPriceText));
        }

        public string FormattedDiscount
        {
            get
            {
                if (Discount.HasValue && Discount.Value > 0)
                {
                    return Discount.Value.ToString("N2", CultureInfo.InvariantCulture);
                }
                return string.Empty;
            }
        }

        public string FormattedLastPrice
        {
            get
            {
                if (LastPrice.HasValue && LastPrice.Value > 0)
                {
                    return Utilities.MoneyFormat.Format(LastPriceCurrency, LastPrice.Value);
                }
                return string.Empty;
            }
        }

        /// <summary>What the Last Price box reads and writes. Typing a currency alongside the number
        /// - "86.75 usd", "$86.75", "USD 86.75" - sets <see cref="LastPriceCurrency"/> too; a bare
        /// number leaves whatever currency the row already had. Mirrors
        /// <see cref="QuotedUnitPriceText"/>: no self-echo, so the caret never jumps mid-type.
        ///
        /// Always shows the currency, not just the number - reopening this row after months away
        /// with a bare "86.75" left no way to tell what it was actually priced in.</summary>
        public string LastPriceText
        {
            get => LastPrice.HasValue
                ? $"{LastPrice.Value.ToString("0.####", CultureInfo.InvariantCulture)} {(string.IsNullOrWhiteSpace(LastPriceCurrency) ? "AED" : LastPriceCurrency.ToUpperInvariant())}"
                : string.Empty;
            set
            {
                _suppressLastPriceTextEcho = true;
                try
                {
                    var (amount, currency) = Utilities.SmartPriceParser.Parse(value, LastPriceCurrency ?? "AED");
                    LastPrice = amount;
                    LastPriceCurrency = currency;
                }
                finally
                {
                    _suppressLastPriceTextEcho = false;
                }
            }
        }

        private bool _suppressLastPriceTextEcho;

        partial void OnLastPriceChanged(decimal? value) { RaiseLastPriceTextChanged(); LastPriceSource = string.Empty; }
        partial void OnLastPriceCurrencyChanged(string? value) { RaiseLastPriceTextChanged(); LastPriceSource = string.Empty; }

        /// <summary>Fills Last price from a past PO. The source is set last: setting the price and
        /// currency clears it.</summary>
        public void FillLastPrice(LastPaidPrice paid)
        {
            LastPrice = paid.Price;
            LastPriceCurrency = paid.Currency;
            LastPriceSource = paid.Source;
        }

        private void RaiseLastPriceTextChanged()
        {
            if (_suppressLastPriceTextEcho) return;
            OnPropertyChanged(nameof(LastPriceText));
        }

        public string FormattedLineTotal
        {
            get
            {
                if (IsQuoted && QuotedUnitPrice.HasValue && QuotedUnitPrice.Value > 0)
                {
                    // A line in its own currency says so; the others are in the quote's.
                    var total = LineTotal.ToString("N2", CultureInfo.InvariantCulture);
                    return string.IsNullOrWhiteSpace(Currency) ? total : $"{Utilities.QuoteMath.Cur(Currency)} {total}";
                }
                return "-";
            }
        }

        /// <summary>The line total before the per-unit discount, shown struck through above
        /// <see cref="FormattedLineTotal"/> when <see cref="HasLineDiscount"/>.</summary>
        public string FormattedListLineTotal =>
            HasLineDiscount ? (Quantity * QuotedUnitPrice!.Value).ToString("N2", CultureInfo.InvariantCulture) : string.Empty;

        public string FormattedDisplay
        {
            get
            {
                var name = string.IsNullOrWhiteSpace(ItemName) ? "Item" : ItemName;
                if (IsQuoted && QuotedUnitPrice.HasValue && QuotedUnitPrice.Value > 0)
                {
                    return $"{name} ({FormattedQuantity} @ {QuotedUnitPrice.Value:N2} = {LineTotal:N2})";
                }
                return $"{name} ({FormattedQuantity})";
            }
        }
    }
}
