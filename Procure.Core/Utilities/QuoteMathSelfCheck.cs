using System;
using System.Collections.Generic;
using System.Linq;

namespace Procure.Utilities
{
    /// <summary>Per-line currency and VAT: the money rule, checked with the sample quote from the design
    /// canvas (local valves in AED at 5%, an imported actuator in USD under reverse charge, a 0% line).</summary>
    internal static class QuoteMathSelfCheck
    {
        private static void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException("Quote math: " + what);
        }

        private static bool Near(decimal a, decimal b) => Math.Abs(a - b) < 0.005m;

        public static void Run()
        {
            var usd = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["USD"] = 3.6725m };

            // The canvas sample.
            var t = QuoteMath.Compute("AED", "5%", new[]
            {
                new MoneyLine(8500m, null, null),
                new MoneyLine(900m, null, null),
                new MoneyLine(2480m, "USD", "RC"),
                new MoneyLine(300m, null, "V0"),
            }, freight: 600m, other: 0m, discount: 0m, usd);
            Check(Near(t.Base, 18807.80m), $"sample base 18807.80, got {t.Base}");
            Check(Near(t.Taxable, 19407.80m), $"sample taxable 19407.80, got {t.Taxable}");
            Check(Near(t.Vat, 500m), $"sample VAT 500, got {t.Vat}");
            Check(Math.Round(t.RcVat, 2) == 455.39m, $"sample RC VAT 455.39, got {t.RcVat}");
            Check(Near(t.Total, 19907.80m), $"sample total 19907.80, got {t.Total}");
            Check(t.Pay.Count == 2 && t.Pay[0] == ("AED", 10800m) && t.Pay[1] == ("USD", 2480m),
                "sample pays AED 10,800 then USD 2,480: " + string.Join(", ", t.Pay));
            Check(t.PayText == "AED 10,800.00 + USD 2,480.00", "sample pay text, got " + t.PayText);
            Check(t.IsMixed && t.HasForeignLines && t.HasMixedVat && t.MissingRates.Count == 0, "sample is mixed with every rate");

            // A plain quote is today's formula exactly.
            var plain = new[] { new MoneyLine(100m, null, null), new MoneyLine(50m, "aed", "5%") };
            t = QuoteMath.Compute("AED", "5%", plain, 10m, 0m, 20m, null);
            Check(t.Taxable == 140m && t.Vat == 7m && t.Total == 147m && t.RcVat == 0m, $"plain 5%: 140/7/147, got {t.Taxable}/{t.Vat}/{t.Total}");
            Check(!t.IsMixed && t.PayText.Length == 0, "an override equal to the quote's value is not a mix");
            t = QuoteMath.Compute("AED", "RC", new[] { new MoneyLine(100m, null, null), new MoneyLine(50m, null, null) }, 10m, 0m, 20m, null);
            Check(t.Vat == 0m && t.RcVat == 7m && t.Total == 140m, $"plain RC: VAT 0, RC 7, total 140, got {t.Vat}/{t.RcVat}/{t.Total}");
            t = QuoteMath.Compute(null, null, plain, 0m, 0m, 0m, null);
            Check(t.Vat == 7.5m && t.Pay.Single() == ("AED", 157.5m), "blank currency and VAT mean AED and 5%");

            // The discount comes off the main/default group only, which clamps at zero.
            t = QuoteMath.Compute("AED", "5%", new[] { new MoneyLine(100m, null, null), new MoneyLine(50m, null, "V0") }, 0m, 0m, 500m, null);
            Check(t.Taxable == 50m && t.Vat == 0m && t.Total == 50m, $"discount clamp: 50/0/50, got {t.Taxable}/{t.Vat}/{t.Total}");

            // A currency with no rate is reported, never priced at 1 or 0.
            t = QuoteMath.Compute("AED", "5%", new[] { new MoneyLine(10m, null, null), new MoneyLine(1000m, "JPY", null) }, 0m, 0m, 0m, usd);
            Check(t.MissingRates.SequenceEqual(new[] { "JPY" }), "JPY reported missing");
            Check(t.Base == 10m, $"JPY kept out of the base, got {t.Base}");

            // Overrides collapse to "follow the quote".
            Check(QuoteMath.Override("usd", "USD") is null, "same currency collapses");
            Check(QuoteMath.Override("USD", "AED") == "USD", "a different currency stays");
            Check(QuoteMath.Override(" ", "AED") is null, "blank collapses");
            Check(QuoteMath.Override("5%", null) is null, "5% against a blank default collapses");

            // Rates text.
            Check(QuoteMath.FormatRates(QuoteMath.ParseRates("usd=3.6725;EUR=4")) == "EUR=4;USD=3.6725", "rates round-trip sorted");
            Check(QuoteMath.ParseRates("junk").Count == 0 && QuoteMath.ParseRates(null).Count == 0, "bad rates text is empty");
            Check(QuoteMath.ParseRates("USD=0;EUR=-1").Count == 0, "non-positive rates dropped");
            Check(QuoteMath.FormatRates(new Dictionary<string, decimal>()) == "", "no rates, empty text");

            // Default rates from Settings (each currency's value in the local currency).
            var settings = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["USD"] = 3.6725m, ["EUR"] = 4.2m };
            Check(QuoteMath.DefaultRate("USD", "AED", "AED", settings) == 3.6725m, "USD into AED");
            // Seeded rates keep 6 significant figures: 1/3.6725 = 0.27229407... shows as 0.272294.
            Check(QuoteMath.DefaultRate("AED", "USD", "AED", settings) == 0.272294m, "AED into USD, 6 figures");
            Check(QuoteMath.DefaultRate("EUR", "USD", "AED", settings) == 1.14364m, "EUR into USD through AED, 6 figures");
            Check(QuoteMath.DefaultRate("GBP", "AED", "AED", Procure.Services.Export.PcrCurrencyConversionOptions.DefaultRatesFor("AED")) == 4.91856m,
                "the built-in GBP rate 4.9185602974 seeds as 4.91856");
            Check(QuoteMath.DefaultRate("JPY", "AED", "AED", settings) is null, "no JPY rate");

            // Rate rows follow the lines' currencies.
            var rows = new List<Procure.Models.QuoteRateRow>();
            QuoteMath.SyncRateRows(rows, "AED", new[] { null, "usd", "USD" }, "AED", settings);
            Check(rows.Count == 1 && rows[0].Currency == "USD" && rows[0].Rate == 3.6725m && !rows[0].NeedsEntry, "one USD row from Settings, with no box to fill");
            var jpy = new List<Procure.Models.QuoteRateRow>();
            QuoteMath.SyncRateRows(jpy, "AED", new[] { "JPY" }, "AED", settings);
            Check(jpy.Single() is { Rate: null, NeedsEntry: true }, "a currency Settings has no rate for asks for one");
            jpy[0].Rate = 0.0245m;
            QuoteMath.SyncRateRows(jpy, "AED", new[] { "JPY" }, "AED", settings);
            Check(jpy.Single() is { Rate: 0.0245m, NeedsEntry: true }, "and its box stays once typed in");
            var savedJpy = new List<Procure.Models.QuoteRateRow>();
            QuoteMath.SyncRateRows(savedJpy, "AED", new[] { "JPY" }, "AED", settings,
                new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["JPY"] = 0.0245m });
            Check(savedJpy.Single() is { Rate: 0.0245m, NeedsEntry: false }, "a rate kept with the quote needs no box when reopened");
            rows[0].Rate = 3.7m;
            QuoteMath.SyncRateRows(rows, "AED", new[] { "USD", "EUR" }, "AED", settings);
            Check(rows.Count == 2 && rows[0].Rate == 3.7m && rows[1].Rate == 4.2m, "a typed rate is kept; EUR added");
            QuoteMath.SyncRateRows(rows, "USD", new[] { "USD", "EUR" }, "AED", settings);
            Check(rows.Count == 1 && rows[0].Currency == "EUR" && rows[0].Rate == 1.14364m && rows[0].Label == "1 EUR =",
                "switching the quote to USD drops USD and re-prices EUR in USD");
            QuoteMath.SyncRateRows(rows, "USD", new string?[] { null }, "AED", settings);
            Check(rows.Count == 0, "no foreign line, no rows");

            ChargeChecks(usd);

            Check(QuoteMath.VatLabel("V0") == "0%" && QuoteMath.VatLabel("RC") == "RC" && QuoteMath.VatLabel(null) == "5%", "VAT labels");

            ModelChecks();

            CrashLog.Write("QUOTE MATH SELF-CHECKS PASSED");
        }

        /// <summary>Freight, other charges and discount with their own currency and VAT: the design's worked
        /// example plus the edges (a charge-only currency, a discount bigger than its lines).</summary>
        private static void ChargeChecks(IReadOnlyDictionary<string, decimal> usd)
        {
            var lines = new[]
            {
                new MoneyLine(8500m, null, null), new MoneyLine(900m, null, null),
                new MoneyLine(2480m, "USD", "RC"), new MoneyLine(300m, null, "V0"),
            };
            var t = QuoteMath.Compute("AED", "5%", lines, QuoteMath.Charges(200m, "USD", "RC", 150m, null, "V0", 400m, null, null), usd);
            Check(Near(t.Base, 18807.80m) && Near(t.Taxable, 19292.30m) && Near(t.Vat, 450m) && t.RcVat == 492.115m && Near(t.Total, 19742.30m),
                $"charges example: 18807.80/19292.30/450/492.115/19742.30, got {t.Base}/{t.Taxable}/{t.Vat}/{t.RcVat}/{t.Total}");
            Check(t.PayText == "AED 9,900.00 + USD 2,680.00", "charges example pays AED 9,900 + USD 2,680, got " + t.PayText);
            Check(t.UnusedDiscount == 0m && t.IsMixed && t.MissingRates.Count == 0, "charges example: nothing unused, mixed, every rate");

            // The old overload is the new one with every charge following the quote.
            var plain = new[] { new MoneyLine(100m, null, null), new MoneyLine(50m, null, null) };
            var a = QuoteMath.Compute("AED", "5%", plain, 10m, 5m, 20m, null);
            var b = QuoteMath.Compute("AED", "5%", plain, QuoteMath.Charges(10m, null, null, 5m, null, null, 20m, null, null), null);
            Check(a.Base == b.Base && a.Taxable == b.Taxable && a.Vat == b.Vat && a.Total == b.Total && b.Total == 145m * 1.05m && !b.IsMixed,
                $"charges that follow the quote are today's formula, got {b.Taxable}/{b.Total}");

            // A charge in a currency no line uses still needs a rate, makes the quote foreign and is paid in it.
            var usdFreight = QuoteMath.Charges(100m, "usd", null, 0m, null, null, 0m, null, null);
            t = QuoteMath.Compute("AED", "5%", plain, usdFreight, null);
            Check(t.MissingRates.SequenceEqual(new[] { "USD" }), "USD freight with no rate is reported");
            t = QuoteMath.Compute("AED", "5%", plain, usdFreight, usd);
            Check(t.HasForeignLines && t.Pay.Contains(("USD", 105m)) && Near(t.Total, 150m * 1.05m + 105m * 3.6725m),
                "USD freight at 5% is paid as USD 105 and converted into the total: " + string.Join(", ", t.Pay));
            Check(QuoteMath.UsedCurrencies("AED", plain, usdFreight).SequenceEqual(new[] { "USD" }), "a charge's currency is a used currency");
            Check(QuoteMath.UsedCurrencies("AED", lines, QuoteMath.Charges(0m, "EUR", null, 0m, "aed", null, 0m, null, null)).SequenceEqual(new[] { "USD", "EUR" }),
                "lines' currencies first, then charges'; the quote's own currency is never a used currency");

            // A charge set to 0% on an otherwise plain quote makes its VAT mixed.
            t = QuoteMath.Compute("AED", "5%", plain, QuoteMath.Charges(40m, null, "V0", 0m, null, null, 0m, null, null), null);
            Check(t.HasMixedVat && t.Vat == 7.5m && t.Total == 197.5m, $"0% freight: VAT only on the lines, got {t.Vat}/{t.Total}");

            // A pinned discount bigger than the lines it comes off: that group stops at 0, the rest is reported.
            t = QuoteMath.Compute("AED", "5%", new[] { new MoneyLine(1000m, null, null), new MoneyLine(300m, "USD", null) },
                QuoteMath.Charges(0m, null, null, 0m, null, null, 500m, "USD", null), usd);
            Check(t.UnusedDiscount == 200m * 3.6725m && t.Taxable == 1000m, $"USD discount 500 on USD 300: 734.50 unused, taxable 1000, got {t.UnusedDiscount}/{t.Taxable}");
            t = QuoteMath.Compute("AED", "5%", plain, QuoteMath.Charges(0m, null, null, 0m, null, null, 50m, "EUR", null), usd);
            Check(t.MissingRates.SequenceEqual(new[] { "EUR" }), "a EUR discount with no EUR rate is reported");

            // The % base of a pinned discount is the lines with the same currency and VAT.
            Check(QuoteMath.GroupLines(lines, "USD", "RC", "AED", "5%") == 2480m, "USD RC lines: 2480");
            Check(QuoteMath.GroupLines(lines, null, null, "AED", "5%") == 9400m && QuoteMath.GroupLines(lines, "aed", "5%", "AED", "5%") == 9400m,
                "the quote's own group: 9400, however it is spelled");

            Check(QuoteMath.ToMain(200m, "USD", "AED", usd) == 734.50m && QuoteMath.ToMain(5m, null, "AED", null) == 5m
                  && QuoteMath.ToMain(5m, "EUR", "AED", usd) is null, "ToMain converts at the quote's rate, null without one");
        }

        private static Procure.Models.RfqItem Line(string name, decimal qty, decimal price, string? cur = null, string? vat = null) => new()
        {
            Id = Guid.NewGuid(), ItemName = name, Quantity = qty, IsQuoted = true, QuotedUnitPrice = price, Currency = cur, VatType = vat
        };

        internal static Procure.Models.RequestForQuotation SampleQuote() => new()
        {
            Vendor = "Gulf Valves Trading LLC", Currency = "AED", VatType = "5%", Freight = 600m, Rates = "USD=3.6725",
            Items = new System.Collections.ObjectModel.ObservableCollection<Procure.Models.RfqItem>
            {
                Line("Gate valve 4in PN16", 10m, 850m),
                Line("Gasket kit DN100", 20m, 45m),
                Line("Electric actuator (imported)", 2m, 1240m, "USD", "RC"),
                Line("Calibration certificate", 1m, 300m, null, "V0"),
            }
        };

        /// <summary>The quote, the PO wizard card and a board-only read all total through QuoteMath.</summary>
        private static void ModelChecks()
        {
            var q = SampleQuote();
            Check(Near(q.BaseAmount, 18807.80m), $"quote base 18807.80, got {q.BaseAmount}");
            Check(Near(q.NetTaxableAmount, 19407.80m), $"quote taxable 19407.80, got {q.NetTaxableAmount}");
            Check(Near(q.EffectiveVatAmount, 500m), $"quote VAT 500, got {q.EffectiveVatAmount}");
            Check(Near(q.TotalLandedCost, 19907.80m), $"quote total 19907.80, got {q.TotalLandedCost}");
            Check(Math.Round(q.ReverseChargeVatAmount, 2) == 455.39m, $"quote RC 455.39, got {q.ReverseChargeVatAmount}");
            Check(q.FormattedDisplayAmount == "≈ AED 19,907.80", "quote shows ≈ AED 19,907.80, got " + q.FormattedDisplayAmount);
            Check(q.VatBadgeText == "Mixed VAT", "quote badge Mixed VAT, got " + q.VatBadgeText);
            Check(q.PayText == "AED 10,800.00 + USD 2,480.00", "quote pay text, got " + q.PayText);
            Check(q.FinancialBreakdownSummary.Contains("Pay: AED 10,800.00 + USD 2,480.00"), "summary names what is paid: " + q.FinancialBreakdownSummary);

            var plain = new Procure.Models.RequestForQuotation
            {
                Currency = "AED", VatType = "5%", Freight = 5m, Discount = 10m,
                Items = new System.Collections.ObjectModel.ObservableCollection<Procure.Models.RfqItem> { Line("a", 2m, 10m), Line("b", 3m, 20m) }
            };
            Check(plain.BaseAmount == 80m && plain.NetTaxableAmount == 75m && plain.EffectiveVatAmount == 3.75m && plain.TotalLandedCost == 78.75m,
                $"plain quote 80/75/3.75/78.75, got {plain.BaseAmount}/{plain.NetTaxableAmount}/{plain.EffectiveVatAmount}/{plain.TotalLandedCost}");
            Check(plain.FormattedDisplayAmount == "AED 78.75" && plain.VatBadgeText == "5% VAT" && plain.PayText.Length == 0 && !plain.IsMixed,
                "plain quote reads as before: " + plain.FormattedDisplayAmount);

            var headerOnly = new Procure.Models.RequestForQuotation { Currency = "AED", VatType = "5%", QuoteAmount = 100m, ItemsLoaded = false };
            Check(headerOnly.TotalLandedCost == 105m, $"board-only read totals from QuoteAmount, got {headerOnly.TotalLandedCost}");

            var card = new Procure.Models.PoRfqSelection(SampleQuote());
            Check(Near(card.DisplayTotalAmount, 19907.80m), $"PO card total 19907.80, got {card.DisplayTotalAmount}");
            Check(card.Items.Single(i => i.ItemName.StartsWith("Electric")) is { Currency: "USD", VatType: "RC" }, "PO card line keeps USD/RC");
            Check(card.IsMixed && !card.IsBaseEditable, "PO card base is worked out from mixed lines");
            Check(card.PayText == "AED 10,800.00 + USD 2,480.00", "PO card pay text, got " + card.PayText);
            Check(card.UsedRatesText == "USD=3.6725", "PO card keeps the USD rate, got " + card.UsedRatesText);
            card.Items.Single(i => i.ItemName.StartsWith("Electric")).IsSelected = false;
            Check(card.UsedRatesText == "" && !card.HasForeignLines, "a PO without the USD line carries no rate");
            Check(Near(card.DisplayTotalAmount, 10800m), $"PO card without the actuator 10,800, got {card.DisplayTotalAmount}");

            // The PO window: rate rows seeded from the quote first, Settings second; a cleared rate blocks.
            var poSettings = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["USD"] = 3.60m, ["EUR"] = 4.2m };
            var quote37 = SampleQuote(); quote37.Rates = "USD=3.70";
            var card2 = new Procure.Models.PoRfqSelection(quote37);
            card2.UseSettingsRates("AED", poSettings);
            Check(card2.RateRows.Count == 1 && card2.RateRows[0].Currency == "USD" && card2.RateRows[0].Rate == 3.70m && !card2.ShowRateBoxes,
                "PO rate row takes the quote's 3.70 over Settings' 3.60, with no box to show");
            var card3 = new Procure.Models.PoRfqSelection(SampleQuote());
            card3.UseSettingsRates("AED", poSettings);
            card3.Items.Single(i => i.ItemName.StartsWith("Gasket")).Currency = "JPY";
            Check(card3.ShowRateBoxes && card3.RateRows.Single(r => r.Currency == "JPY").NeedsEntry && !card3.RateRows.Single(r => r.Currency == "USD").NeedsEntry,
                "a PO line in JPY, which Settings has no rate for, shows just that box");
            var gasket = card2.Items.Single(i => i.ItemName.StartsWith("Gasket"));
            gasket.Currency = "EUR";
            Check(card2.RateRows.Count == 2 && card2.RateRows[1].Rate == 4.2m, "a line moved to EUR adds an EUR row from Settings");
            Check(Near(card2.BaseAmount, 8500m + 900m * 4.2m + 2480m * 3.70m + 300m), $"base converts EUR at 4.2 and USD at 3.70: 21,756, got {card2.BaseAmount}");
            card2.RateRows[1].Rate = null;
            Check(card2.Totals.MissingRates.Contains("EUR") && !card2.UsedRatesText.Contains("EUR"), "a cleared EUR rate is missing, not saved");
            card2.RateRows[1].Rate = 4.0m;
            Check(card2.UsedRatesText == "EUR=4;USD=3.7", "the typed EUR rate is saved, got " + card2.UsedRatesText);
            var poLine = card2.Items.Single(i => i.ItemName.StartsWith("Electric"));
            Check(poLine.TagText == "USD · RC" && poLine.FormattedLineTotal == "USD 2,480.00", $"PO line tag and total, got {poLine.TagText} / {poLine.FormattedLineTotal}");

            // Pasting prices from a spreadsheet: a currency in the cell goes with the price.
            var pasted = ClipboardItemParser.ParseRfqPricingData("1240 USD\n850", RfqPricingColumn.UnitPrice);
            Check(pasted.Count == 2 && pasted[0].UnitPrice == 1240m && pasted[0].UnitPriceCurrency == "USD"
                  && pasted[1].UnitPrice == 850m && pasted[1].UnitPriceCurrency is null, "a pasted '1240 USD' carries USD; a bare 850 none");

            // Typing a currency with the price sets the line's currency, as PR prices do.
            var typed = new Procure.Models.RfqItem { ItemName = "t", Quantity = 1m };
            typed.QuotedUnitPriceText = "1240 usd";
            Check(typed.QuotedUnitPrice == 1240m && typed.Currency == "USD" && typed.PriceNote.Length == 0, $"'1240 usd' is USD 1240, got {typed.Currency} {typed.QuotedUnitPrice}");
            typed.QuotedUnitPriceText = "850";
            Check(typed.QuotedUnitPrice == 850m && typed.Currency == "USD", "a bare number keeps the line's currency");
            typed.QuotedUnitPriceText = "Regret";
            Check(typed.QuotedUnitPrice is null && typed.PriceNote == "Regret" && typed.Currency == "USD", "words stay a note and leave the currency alone");
            Check(Line("x", 1m, 1m, "USD", "RC").TagText == "USD · RC", "tag USD · RC");
            Check(Line("x", 2m, 1240m, "USD").FormattedLineTotal == "USD 2,480.00" && Line("x", 2m, 5m).FormattedLineTotal == "10.00",
                "a USD line's total names its currency");
            Check(Line("x", 1m, 1m, null, "V0").TagText == "0%", "tag 0%");
            Check(Line("x", 1m, 1m).TagText == "" && !Line("x", 1m, 1m).HasOverride, "a following line has no tag");

            var plainCard = new Procure.Models.PoRfqSelection(plain);
            Check(plainCard.DisplayTotalAmount == 78.75m && plainCard.IsBaseEditable, $"plain PO card as before, got {plainCard.DisplayTotalAmount}");
        }
    }
}
