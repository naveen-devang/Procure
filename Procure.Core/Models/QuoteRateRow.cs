using CommunityToolkit.Mvvm.ComponentModel;

namespace Procure.Models
{
    /// <summary>One exchange rate on a quote or PO window: "1 USD = [3.6725] AED". There is a row for each
    /// currency the lines use other than the window's own (see QuoteMath.SyncRateRows).</summary>
    public partial class QuoteRateRow : ObservableModel
    {
        public string Currency { get; init; } = "USD";

        [ObservableProperty]
        public partial string MainCurrency { get; set; } = "AED";

        [ObservableProperty]
        public partial decimal? Rate { get; set; }

        /// <summary>Settings had no rate for it, so the window shows a box to type one. Stays true once set,
        /// so the box doesn't vanish while the rate is typed in.</summary>
        [ObservableProperty]
        public partial bool NeedsEntry { get; set; }

        public string Label => $"1 {Currency} =";
    }
}
