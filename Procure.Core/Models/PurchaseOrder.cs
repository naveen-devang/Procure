using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Procure.Models
{
    public partial class PurchaseOrder : ObservableModel
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid PrId { get; set; }

        [ObservableProperty]
        public partial string PoNo { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string Vendor { get; set; } = string.Empty;

        [ObservableProperty]
        public partial Guid? LinkedRfqId { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedValue))]
        public partial decimal Value { get; set; }

        [ObservableProperty]
        public partial string Status { get; set; } = PoStatus.Raised;

        [ObservableProperty]
        public partial DateTime? Date { get; set; } = DateTime.Today;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedValue))]
        public partial string Currency { get; set; } = "AED";

        [ObservableProperty]
        public partial string CombinedPrs { get; set; } = string.Empty;

        /// <summary>Same as <see cref="RequestForQuotation.Rates"/>: copied from the quote the PO was raised
        /// from; empty when every line is in the PO's currency.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedValue))]
        public partial string Rates { get; set; } = string.Empty;

        [ObservableProperty]
        public partial decimal? BaseAmount { get; set; }

        [ObservableProperty]
        public partial decimal? Freight { get; set; }

        [ObservableProperty]
        public partial decimal? OtherCharges { get; set; }

        [ObservableProperty]
        public partial decimal? Discount { get; set; }

        [ObservableProperty]
        public partial string VatType { get; set; } = "5%";

        // Each charge's own currency and VAT, as on the quote; null follows the PO's.
        [ObservableProperty] public partial string? FreightCurrency { get; set; }
        [ObservableProperty] public partial string? FreightVatType { get; set; }
        [ObservableProperty] public partial string? OtherChargesCurrency { get; set; }
        [ObservableProperty] public partial string? OtherChargesVatType { get; set; }
        [ObservableProperty] public partial string? DiscountCurrency { get; set; }
        [ObservableProperty] public partial string? DiscountVatType { get; set; }

        public System.Collections.Generic.IReadOnlyList<Procure.Utilities.MoneyLine> MoneyCharges() => Procure.Utilities.QuoteMath.Charges(
            Freight ?? 0m, FreightCurrency, FreightVatType, OtherCharges ?? 0m, OtherChargesCurrency, OtherChargesVatType,
            Discount ?? 0m, DiscountCurrency, DiscountVatType);

        // Transport details, Raw Material POs only. Deliberately never folded into Value/BaseAmount -
        // haulage is tracked here so it shows next to the PO, not inside its total.
        [ObservableProperty]
        public partial string? TransportContractNumber { get; set; }

        [ObservableProperty]
        public partial string? TransporterName { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedTransportRatePerUnit))]
        public partial decimal? TransportRatePerUnit { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FormattedTransportTotal))]
        public partial decimal? TransportTotal { get; set; }

        /// <summary>"Order" - one contract for the whole PO, in the four properties above, which is
        /// how every order worked before v17 and still the default. "Line" - each line carries its
        /// own, in PurchaseOrderItem.Transports, and the properties above are not used.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsLineTransport))]
        public partial string TransportMode { get; set; } = TransportModes.Order;

        public bool IsLineTransport => TransportMode == TransportModes.Line;

        [ObservableProperty]
        public partial ObservableCollection<PurchaseOrderItem> Items { get; set; } = new();

        /// <summary>False on an order from the board's header-only read, whose Items are not fetched
        /// yet. See <see cref="RequestForQuotation.ItemsLoaded"/>.</summary>
        public bool ItemsLoaded { get; set; } = true;

        public bool IsCombinedPo => !string.IsNullOrWhiteSpace(CombinedPrs);
        public bool HasItems => Items != null && Items.Count > 0;
        public int ItemsCount => Items?.Count ?? 0;

        public bool HasTransportDetails => TransportRatePerUnit.HasValue || TransportTotal.HasValue
            || !string.IsNullOrWhiteSpace(TransportContractNumber) || !string.IsNullOrWhiteSpace(TransporterName);

        /// <summary>"≈ " in front when some lines are in another currency: Value is then their total converted
        /// at the saved rates.</summary>
        public string FormattedValue => (string.IsNullOrEmpty(Rates) ? string.Empty : "≈ ") + Procure.Utilities.MoneyFormat.Format(Currency, Value);

        /// <summary>Re-raises the computed labels on this order. The scalar fields notify themselves,
        /// but the ones derived from Items do not - so a PR edit that changed the order's lines left
        /// the card showing the old item count until the board was rebuilt.</summary>
        public void NotifyCalculationsChanged()
        {
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(ItemsCount));
            OnPropertyChanged(nameof(FormattedValue));
            OnPropertyChanged(nameof(IsCombinedPo));
            OnPropertyChanged(nameof(HasTransportDetails));
            OnPropertyChanged(nameof(FormattedTransportRatePerUnit));
            OnPropertyChanged(nameof(FormattedTransportTotal));
        }
        public string FormattedTransportRatePerUnit => TransportRatePerUnit.HasValue
            ? Procure.Utilities.MoneyFormat.Format(Currency, TransportRatePerUnit.Value) : string.Empty;
        public string FormattedTransportTotal => TransportTotal.HasValue
            ? Procure.Utilities.MoneyFormat.Format(Currency, TransportTotal.Value) : string.Empty;
    }
}
