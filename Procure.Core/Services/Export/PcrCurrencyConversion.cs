using System;
using System.Collections.Generic;
using System.Linq;

namespace Procure.Services.Export;

public sealed class PcrCurrencyConversionOptions
{
    public static PcrCurrencyConversionOptions Disabled { get; } = new(false, "AED", null);

    private static readonly IReadOnlyDictionary<string, decimal> DefaultAedRates =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["AED"] = 1m,
            ["USD"] = 3.6725m,
            ["EUR"] = 4.218135220192789m,
            ["GBP"] = 4.918560297428186m,
            ["SAR"] = 0.9793333333333333m,
            ["QAR"] = 1.0089285714285714m,
            ["OMR"] = 9.54369909973609m,
            ["KWD"] = 11.912623089647477m,
            ["BHD"] = 9.767287234042552m,
            ["INR"] = 0.03823946249339288m,
            ["SGD"] = 2.8783138356102413m,
            ["CAD"] = 2.6263930434043594m,
            ["AUD"] = 2.616861551228928m,
            ["JPY"] = 0.02340579376776456m,
            ["CNY"] = 0.5483274544140043m
        };

    public bool ShowLocalEquivalent { get; }
    public string LocalCurrency { get; }
    public IReadOnlyDictionary<string, decimal> Rates { get; }

    public static IReadOnlyDictionary<string, decimal> DefaultRatesFor(string? localCurrency)
    {
        var local = Normalize(localCurrency);
        var localAedRate = DefaultAedRates.TryGetValue(local, out var rate) ? rate : 1m;
        return DefaultAedRates.ToDictionary(x => x.Key, x => x.Value / localAedRate,
            StringComparer.OrdinalIgnoreCase);
    }

    public PcrCurrencyConversionOptions(
        bool showLocalEquivalent,
        string? localCurrency,
        IReadOnlyDictionary<string, decimal>? rates)
    {
        ShowLocalEquivalent = showLocalEquivalent;
        LocalCurrency = Normalize(localCurrency);
        Rates = rates ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    }

    public bool HasConversion(string? sourceCurrency)
    {
        var source = Normalize(sourceCurrency);
        return ShowLocalEquivalent
            && !string.Equals(source, LocalCurrency, StringComparison.OrdinalIgnoreCase)
            && Rates.TryGetValue(source, out var rate)
            && rate > 0m;
    }

    public bool TryConvert(string? sourceCurrency, decimal amount, out decimal localAmount)
    {
        localAmount = 0m;
        if (!HasConversion(sourceCurrency)) return false;

        localAmount = amount * Rates[Normalize(sourceCurrency)];
        return true;
    }

    public static string Normalize(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? "AED" : currency.Trim().ToUpperInvariant();
}

public static class PcrCurrencyConversion
{
    public static bool RowNeedsTwoLines(
        PcrCurrencyConversionOptions options,
        IEnumerable<string?> sourceCurrencies) =>
        options.ShowLocalEquivalent && sourceCurrencies.Any(options.HasConversion);
}

/// <summary>What a PCR money cell prints under its figure, a line each: "~ CUR amount" - what it is in its quote's
/// currency when it is in another, else the local equivalent - then its own VAT ("VAT RC", "VAT 0%").</summary>
public readonly record struct PcrCellNote(string? Tag, string? Label, decimal Amount)
{
    /// <summary>How many lines the note adds under the figure: 1 or 2.</summary>
    public int Lines => (Tag is null ? 0 : 1) + (Label is null ? 0 : 1);

    /// <summary>"~ AED 4,553.90\nVAT RC", "VAT 0%", "~ AED 440.00": the note as the spreadsheet's lines.</summary>
    public string Text(bool parens = false)
    {
        var amount = Amount.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
        var money = Label is null ? null : $"{Label} {(parens ? "(" + amount + ")" : amount)}";
        return string.Join("\n", new[] { money, Tag }.Where(x => x is not null));
    }
}

/// <summary>The PCR's rules for lines and charges in their own currency and VAT, shared by the PDF and the
/// spreadsheet. Every conversion uses the quote's own saved rate, so the sheet agrees with its own totals.</summary>
public static class PcrNotes
{
    private static string QuoteCurrency(Procure.Models.RequestForQuotation rf) => Procure.Utilities.QuoteMath.Cur(rf.Currency);

    /// <summary>The note for <paramref name="amount"/> in <paramref name="sourceCurrency"/> with its own VAT, or
    /// null when the cell prints nothing under its figure. No quote (a historical price): the local equivalent only.</summary>
    public static PcrCellNote? For(Procure.Models.RequestForQuotation? rf, string? sourceCurrency, string? ownVat, decimal amount,
        PcrCurrencyConversionOptions conversion)
    {
        var src = PcrCurrencyConversionOptions.Normalize(sourceCurrency);
        var vat = rf is null ? null : Procure.Utilities.QuoteMath.Override(ownVat, rf.VatType, isVat: true);
        var tag = vat is null ? null : "VAT " + Procure.Utilities.QuoteMath.VatLabel(vat);
        if (rf is not null && src != QuoteCurrency(rf))
        {
            // In another currency than its quote: what it is in the quote's, at the quote's rate - never
            // converted a second time.
            var main = Procure.Utilities.QuoteMath.ToMain(amount, src, rf.Currency, Procure.Utilities.QuoteMath.ParseRates(rf.Rates));
            if (main is { } m) return new PcrCellNote(tag, "~ " + QuoteCurrency(rf), m);
            return tag is null ? null : new PcrCellNote(tag, null, 0m);
        }
        if (TryLocal(rf, src, amount, conversion, out var local)) return new PcrCellNote(tag, "~ " + conversion.LocalCurrency, local);
        return tag is null ? null : new PcrCellNote(tag, null, 0m);
    }

    /// <summary>The local equivalent, when "show local" is on: at the quote's own rate for the local currency
    /// when it has one (1 local = r of the quote's), else Settings'.</summary>
    public static bool TryLocal(Procure.Models.RequestForQuotation? rf, string? sourceCurrency, decimal amount,
        PcrCurrencyConversionOptions conversion, out decimal local)
    {
        local = 0m;
        var src = PcrCurrencyConversionOptions.Normalize(sourceCurrency);
        if (!conversion.ShowLocalEquivalent || src == conversion.LocalCurrency) return false;
        if (rf is not null && src == QuoteCurrency(rf)
            && Procure.Utilities.QuoteMath.ParseRates(rf.Rates).TryGetValue(conversion.LocalCurrency, out var r) && r > 0m)
        {
            local = amount / r;
            return true;
        }
        return conversion.TryConvert(src, amount, out local);
    }

    /// <summary>A charge in the quote's currency, at the quote's rate (0 when the rate is missing, as its totals have it).</summary>
    public static decimal InQuote(Procure.Models.RequestForQuotation rf, decimal? amount, string? currency) =>
        Procure.Utilities.QuoteMath.ToMain(amount ?? 0m, currency, rf.Currency, Procure.Utilities.QuoteMath.ParseRates(rf.Rates)) ?? 0m;

    public static bool HasQuote(Procure.Models.RequestForQuotation rf) => rf.IsQuoteReceived || rf.PricedItemsCount > 0;

    /// <summary>The reverse charge gets a row of its own when a quote on the sheet has it beside other VAT.</summary>
    public static bool ShowsRcRow(IEnumerable<Procure.Models.RequestForQuotation> rfqs) =>
        rfqs.Any(rf => HasQuote(rf) && rf.Totals.HasMixedVat && rf.ReverseChargeVatAmount > 0m);

    /// <summary>"1 USD = 3.6725 AED", one a line; null when the quote converts nothing.</summary>
    public static string? RatesText(Procure.Models.RequestForQuotation rf)
    {
        var rates = Procure.Utilities.QuoteMath.ParseRates(rf.Rates);
        if (rates.Count == 0) return null;
        return string.Join("\n", rates.OrderBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => $"1 {r.Key} = {r.Value.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture)} {QuoteCurrency(rf)}"));
    }

    /// <summary>"AED 9,900.00 + USD 2,680.00" when the quote is paid in more than one currency; null otherwise.</summary>
    public static string? PayText(Procure.Models.RequestForQuotation rf) =>
        HasQuote(rf) && rf.PayText.Length > 0 ? rf.PayText : null;
}
