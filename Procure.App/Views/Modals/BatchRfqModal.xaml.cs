using Microsoft.UI.Xaml.Controls;
using Procure.Models;
using Procure.PageModels;

namespace Procure.App.Views.Modals;

public sealed partial class BatchRfqModal : UserControl
{
    public BatchRfqModal()
    {
        InitializeComponent();
        Procure.App.Platform.VendorSuggest.Wire(VendorBox, (vm, vendor) => vm.ApplyBatchRfqVendor(vendor));
    }

    private void LineTaxMenu_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu || menu.Target?.DataContext is not RfqItem line || DataContext is not PrListPageModel vm) return;
        LineTaxMenu.Fill(menu, line.Currency, line.VatType, vm.BatchRfqCurrency, vm.BatchRfqVatType, vm.AvailableCurrencies,
            c => line.Currency = c, v => line.VatType = v);
    }

    private void ChargeTaxMenu_Opening(object sender, object e)
    {
        if (DataContext is PrListPageModel vm) LineTaxMenu.FillCharge(sender, vm.AvailableCurrencies);
    }
}
