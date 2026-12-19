using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Controls;
using Procure.Utilities;

namespace Procure.App.Views.Modals;

/// <summary>The menu behind a line's "CUR · VAT" button, in every window that prices lines (quote,
/// batch quote, PO). First choice in each half is "as the quote"; picking it clears the override.
/// Built when the menu opens, so a long list of lines builds nothing until one is clicked.</summary>
internal static class LineTaxMenu
{
    private static readonly string[] VatTypes = { "5%", "RC", "V0" };

    public static void Fill(MenuFlyout menu, string? lineCurrency, string? lineVat, string? mainCurrency, string? defaultVat,
                            IEnumerable<string> currencies, Action<string?> setCurrency, Action<string?> setVat)
    {
        menu.Items.Clear();
        var main = QuoteMath.Cur(mainCurrency);
        var defVat = QuoteMath.Vat(defaultVat);
        var cur = string.IsNullOrWhiteSpace(lineCurrency) ? null : QuoteMath.Cur(lineCurrency);
        var vat = string.IsNullOrWhiteSpace(lineVat) ? null : QuoteMath.Vat(lineVat);

        menu.Items.Add(Radio($"Quote currency ({main})", "cur", cur is null || cur == main, () => setCurrency(null)));
        foreach (var c in currencies)
            if (QuoteMath.Cur(c) != main)
                menu.Items.Add(Radio(c, "cur", cur == QuoteMath.Cur(c), () => setCurrency(QuoteMath.Cur(c))));

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Radio($"Quote VAT ({QuoteMath.VatLabel(defVat)})", "vat", vat is null || vat == defVat, () => setVat(null)));
        foreach (var v in VatTypes)
            if (v != defVat)
                menu.Items.Add(Radio(v == "RC" ? "RC (reverse charge)" : QuoteMath.VatLabel(v), "vat", vat == v, () => setVat(v)));
    }

    /// <summary>The menu behind a charge's button (freight, other charges, discount); the button's Tag is its
    /// <see cref="Procure.Models.ChargeTag"/>.</summary>
    public static void FillCharge(object sender, IEnumerable<string> currencies)
    {
        if (sender is not MenuFlyout menu || (menu.Target as Microsoft.UI.Xaml.FrameworkElement)?.Tag is not Procure.Models.ChargeTag tag) return;
        Fill(menu, tag.Currency, tag.VatType, tag.MainCurrency, tag.MainVat, currencies, c => tag.Currency = c, v => tag.VatType = v);
    }

    private static RadioMenuFlyoutItem Radio(string text, string group, bool isChecked, Action pick)
    {
        var item = new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = isChecked };
        item.Click += (_, _) => pick();
        return item;
    }
}
