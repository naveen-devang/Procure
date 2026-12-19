using CommunityToolkit.Mvvm.ComponentModel;
using Procure.Utilities;

namespace Procure.Models
{
    /// <summary>Freight's, other charges' or the discount's own currency and VAT in a quote or PO window, behind
    /// the same "CUR · VAT" button a line has. Null follows the window's own (<see cref="MainCurrency"/>,
    /// <see cref="MainVat"/>); a value equal to them is stored as null.</summary>
    public partial class ChargeTag : ObservableModel
    {
        public string Name { get; init; } = "Freight";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(Label))]
        public partial string MainCurrency { get; set; } = "AED";

        [ObservableProperty]
        public partial string MainVat { get; set; } = "5%";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TagText), nameof(HasOverride), nameof(Label))]
        public partial string? Currency { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TagText), nameof(HasOverride))]
        public partial string? VatType { get; set; }

        public string TagText => QuoteMath.Tag(Currency, VatType);

        public bool HasOverride => TagText.Length > 0;

        /// <summary>"Freight (USD)": the box's heading, in the currency the amount is typed in.</summary>
        public string Label => $"{Name} ({QuoteMath.Cur(string.IsNullOrWhiteSpace(Currency) ? MainCurrency : Currency)})";

        /// <summary>Called at once when <see cref="Currency"/> or <see cref="VatType"/> changes, on the thread that
        /// changed it. PropertyChanged is posted to the UI thread when raised off it, too late for a re-total.</summary>
        public System.Action? Changed { get; set; }

        partial void OnCurrencyChanged(string? value)
        {
            var kept = QuoteMath.Override(value, MainCurrency);
            if (kept != value) { Currency = kept; return; }   // the nested set reports it
            Changed?.Invoke();
        }

        partial void OnVatTypeChanged(string? value)
        {
            var kept = QuoteMath.Override(value, MainVat, isVat: true);
            if (kept != value) { VatType = kept; return; }
            Changed?.Invoke();
        }

        /// <summary>A saved charge, the window's own currency and VAT first so nothing collapses against stale ones.</summary>
        public void Load(string? mainCurrency, string? mainVat, string? currency, string? vatType)
        {
            MainCurrency = QuoteMath.Cur(mainCurrency);
            MainVat = QuoteMath.Vat(mainVat);
            Currency = QuoteMath.Override(currency, MainCurrency);
            VatType = QuoteMath.Override(vatType, MainVat, isVat: true);
        }

        /// <summary>The window's currency or VAT changed: an override that now equals it follows it.</summary>
        public void Follow(string? mainCurrency, string? mainVat) =>
            Load(mainCurrency, mainVat, Currency, VatType);
    }
}
