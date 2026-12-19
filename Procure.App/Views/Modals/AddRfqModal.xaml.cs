using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Procure.Models;
using Procure.PageModels;

namespace Procure.App.Views.Modals;

public sealed partial class AddRfqModal : UserControl
{
    public AddRfqModal()
    {
        InitializeComponent();
        Procure.App.Platform.VendorSuggest.Wire(VendorBox, (vm, vendor) => vm.ApplyRfqVendor(vendor));
        Loaded += (_, _) => Procure.App.Platform.FocusOnOpen.Apply(FirstField);   // x:Load builds this modal on every open
    }

    private void LineTaxMenu_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu || menu.Target?.DataContext is not RfqItem line || DataContext is not PrListPageModel vm) return;
        LineTaxMenu.Fill(menu, line.Currency, line.VatType, vm.NewRfqCurrency, vm.NewRfqVatType, vm.AvailableCurrencies,
            c => line.Currency = c, v => line.VatType = v);
    }

    private void ChargeTaxMenu_Opening(object sender, object e)
    {
        if (DataContext is PrListPageModel vm) LineTaxMenu.FillCharge(sender, vm.AvailableCurrencies);
    }

    private void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RfqItem item && DataContext is PrListPageModel vm)
            vm.RemoveEditingRfqItemCommand.Execute(item);
    }
}
