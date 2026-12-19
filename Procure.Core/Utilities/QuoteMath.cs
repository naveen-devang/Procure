using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Procure.Utilities
{
    /// <summary>One priced line: its amount in its own currency, and its own currency and VAT, or null
    /// for "the quote's".</summary>
    public readonly record struct MoneyLine(decimal Amount, string? Currency, string? VatType);

    /// <summary>A quote's or PO's money, in its main currency. <see cref="Pay"/> is what the vendor is
    /// actually paid in each currency, main currency first.</summary>
    public sealed record QuoteTotals(
        decimal Base, decimal Taxable, decimal Vat, decimal RcVat, decimal Total,
        bool HasForeignLines, bool HasMixedVat,
        IReadOnlyList<(string Currency, decimal Amount)> Pay,
        IReadOnlyList<string> MissingRates,
        decimal UnusedDiscount = 0m)
    {
        public bool IsMixed => HasForeignLines || HasMixedVat;

        /// <summary>"AED 10,800.00 + USD 2,480.00"; empty when everything is paid in one currency.</summary>
        public string PayText => Pay.Count < 2 ? string.Empty : string.Join(" + ", Pay.Select(p => $"{p.Currency} {p.Amount:N2}"));
    }

    /// <summary>The money rule for quotes and POs whose lines may carry their own currency and VAT.
    ///
    /// Lines are grouped by (currency, VAT). Freight and other charges add to, and the overall discount
    /// comes off, the group of their own currency and VAT - the (main currency, default VAT) group when
    /// they follow the quote; each group's taxable amount is clamped at 0 and what a discount could not
    /// take off is reported as <see cref="QuoteTotals.UnusedDiscount"/>.
    /// 5% charges VAT, RC reports it without charging, V0 has none. Main-currency figures convert each
    /// group at the quote's saved rate. A quote whose lines all follow it is one group, which is the
    /// formula the app always used.</summary>
    public static class QuoteMath
    {
        private const decimal VatRate = 0.05m;

        public static string Cur(string? currency) =>
            string.IsNullOrWhiteSpace(currency) ? "AED" : currency.Trim().ToUpperInvariant();

        public static string Vat(string? vatType) =>
            string.IsNullOrWhiteSpace(vatType) ? "5%" : vatType.Trim().ToUpperInvariant();

        public static string VatLabel(string? vatType) => Vat(vatType) == "V0" ? "0%" : Vat(vatType);

        /// <summary>What a line shows where it differs from its quote: "USD · RC", "0%", or "".</summary>
        public static string Tag(string? currency, string? vatType) => string.Join(" · ", new[]
        {
            string.IsNullOrWhiteSpace(currency) ? null : Cur(currency),
            string.IsNullOrWhiteSpace(vatType) ? null : VatLabel(vatType),
        }.Where(x => x is not null));

        /// <summary>What a line stores: null when it says nothing or the same as the quote.</summary>
        public static string? Override(string? value, string? quoteValue, bool isVat = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var v = isVat || IsVatCode(value) ? Vat(value) : Cur(value);
            var q = isVat || IsVatCode(value) ? Vat(quoteValue) : Cur(quoteValue);
            return v == q ? null : v;
        }

        private static bool IsVatCode(string value) => Vat(value) is "5%" or "RC" or "V0";

        /// <summary>Every charge following the quote: the formula before charges had their own currency.</summary>
        public static QuoteTotals Compute(string? mainCurrency, string? defaultVat, IEnumerable<MoneyLine> lines,
            decimal freight, decimal other, decimal discount, IReadOnlyDictionary<string, decimal>? rates) =>
            Compute(mainCurrency, defaultVat, lines, Charges(freight, null, null, other, null, null, discount, null, null), rates);

        /// <summary>Freight, other charges and discount as signed amounts (the discount negative), each with
        /// its own currency and VAT or null for the quote's.</summary>
        public static IReadOnlyList<MoneyLine> Charges(decimal freight, string? freightCurrency, string? freightVat,
            decimal other, string? otherCurrency, string? otherVat, decimal discount, string? discountCurrency, string? discountVat) => new[]
        {
            new MoneyLine(freight, freightCurrency, freightVat),
            new MoneyLine(other, otherCurrency, otherVat),
            new MoneyLine(-discount, discountCurrency, discountVat),
        };

        /// <summary>The currencies besides <paramref name="mainCurrency"/> that lines and charges are in, lines first:
        /// each needs a rate.</summary>
        public static IReadOnlyList<string> UsedCurrencies(string? mainCurrency, IEnumerable<MoneyLine> lines, IEnumerable<MoneyLine> charges)
        {
            var main = Cur(mainCurrency);
            return lines.Concat(charges).Where(l => !string.IsNullOrWhiteSpace(l.Currency)).Select(l => Cur(l.Currency))
                .Where(c => c != main).Distinct().ToList();
        }

        /// <summary>The lines in one (currency, VAT) group, in that currency: what a pinned discount's % is of.</summary>
        public static decimal GroupLines(IEnumerable<MoneyLine> lines, string? currency, string? vatType, string? mainCurrency, string? defaultVat)
        {
            var cur = string.IsNullOrWhiteSpace(currency) ? Cur(mainCurrency) : Cur(currency);
            var vat = string.IsNullOrWhiteSpace(vatType) ? Vat(defaultVat) : Vat(vatType);
            return lines.Where(l => (string.IsNullOrWhiteSpace(l.Currency) ? Cur(mainCurrency) : Cur(l.Currency)) == cur
                                    && (string.IsNullOrWhiteSpace(l.VatType) ? Vat(defaultVat) : Vat(l.VatType)) == vat)
                .Sum(l => l.Amount);
        }

        /// <summary>An amount in <paramref name="currency"/> (null: the main one) in the main currency; null with no rate.</summary>
        public static decimal? ToMain(decimal amount, string? currency, string? mainCurrency, IReadOnlyDictionary<string, decimal>? rates)
        {
            if (string.IsNullOrWhiteSpace(currency) || Cur(currency) == Cur(mainCurrency)) return amount;
            return rates != null && rates.TryGetValue(Cur(currency), out var r) && r > 0m ? amount * r : null;
        }

        public static QuoteTotals Compute(string? mainCurrency, string? defaultVat, IEnumerable<MoneyLine> lines,
            IEnumerable<MoneyLine> charges, IReadOnlyDictionary<string, decimal>? rates)
        {
            var main = Cur(mainCurrency);
            var def = Vat(defaultVat);

            // Insertion-ordered groups so Pay lists currencies in the order the lines use them. Lines makes
            // the base; Adjust is the charges (discount negative) that only move the taxable amount.
            var groups = new List<(string Cur, string Vat, decimal Lines, decimal Adjust)>();
            void Add(MoneyLine m, bool isCharge)
            {
                var cur = string.IsNullOrWhiteSpace(m.Currency) ? main : Cur(m.Currency);
                var vat = string.IsNullOrWhiteSpace(m.VatType) ? def : Vat(m.VatType);
                var i = groups.FindIndex(g => g.Cur == cur && g.Vat == vat);
                if (i < 0) { groups.Add((cur, vat, 0m, 0m)); i = groups.Count - 1; }
                var g = groups[i];
                groups[i] = isCharge ? (g.Cur, g.Vat, g.Lines, g.Adjust + m.Amount) : (g.Cur, g.Vat, g.Lines + m.Amount, g.Adjust);
            }

            Add(new MoneyLine(0m, null, null), false);
            foreach (var line in lines) Add(line, false);
            foreach (var charge in charges) Add(charge, true);
            static bool Holds((string Cur, string Vat, decimal Lines, decimal Adjust) g) => g.Lines != 0m || g.Adjust != 0m;

            decimal baseSum = 0m, taxable = 0m, vat = 0m, rc = 0m, unused = 0m;
            var missing = new List<string>();
            var pay = new List<(string Currency, decimal Amount)>();
            foreach (var g in groups)
            {
                decimal rate;
                if (g.Cur == main) rate = 1m;
                else if (rates != null && rates.TryGetValue(g.Cur, out var r) && r > 0m) rate = r;
                else
                {
                    if (Holds(g) && !missing.Contains(g.Cur)) missing.Add(g.Cur);
                    continue;
                }

                var raw = g.Lines + g.Adjust;
                var groupTaxable = Math.Max(0m, raw);
                var groupVat = g.Vat == "5%" ? groupTaxable * VatRate : 0m;
                var groupRc = g.Vat == "RC" ? groupTaxable * VatRate : 0m;

                baseSum += g.Lines * rate;
                taxable += groupTaxable * rate;
                vat += groupVat * rate;
                rc += groupRc * rate;
                if (raw < 0m) unused += -raw * rate;

                var due = groupTaxable + groupVat;
                var p = pay.FindIndex(x => x.Currency == g.Cur);
                if (p < 0) { if (due != 0m || g.Cur == main) pay.Add((g.Cur, due)); }
                else pay[p] = (g.Cur, pay[p].Amount + due);
            }

            // Only groups that actually hold something make a quote mixed.
            var held = groups.Where(Holds).ToList();
            var foreign = held.Any(g => g.Cur != main);
            var mixedVat = held.Any(g => g.Vat != def) || held.Select(g => g.Vat).Distinct().Count() > 1;
            pay.RemoveAll(x => x.Currency != main && x.Amount == 0m);

            return new QuoteTotals(baseSum, taxable, vat, rc, taxable + vat, foreign, mixedVat, pay, missing, unused);
        }

        /// <summary>"EUR=4.0123;USD=3.6725" → each currency's value in the quote's main currency.
        /// Anything unreadable or not positive is dropped.</summary>
        public static Dictionary<string, decimal> ParseRates(string? text)
        {
            var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(text)) return result;
            foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                if (decimal.TryParse(part[(eq + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) && rate > 0m)
                    result[Cur(part[..eq])] = rate;
            }
            return result;
        }

        public static string FormatRates(IReadOnlyDictionary<string, decimal> rates) =>
            string.Join(";", rates.Where(r => r.Value > 0m).OrderBy(r => Cur(r.Key), StringComparer.Ordinal)
                .Select(r => $"{Cur(r.Key)}={r.Value.ToString("0.##########", CultureInfo.InvariantCulture)}"));

        /// <summary>Keeps one rate row per currency the lines use other than <paramref name="mainCurrency"/>.
        /// A new row, or every row when the main currency changed, is filled from Settings.</summary>
        public static void SyncRateRows(IList<Procure.Models.QuoteRateRow> rows, string? mainCurrency, IEnumerable<string?> lineCurrencies,
            string? localCurrency, IReadOnlyDictionary<string, decimal> settingsToLocal, IReadOnlyDictionary<string, decimal>? saved = null)
        {
            var main = Cur(mainCurrency);
            var used = lineCurrencies.Where(c => !string.IsNullOrWhiteSpace(c)).Select(Cur).Where(c => c != main).Distinct().ToList();
            for (var i = rows.Count - 1; i >= 0; i--)
                if (!used.Contains(rows[i].Currency)) rows.RemoveAt(i);
            foreach (var c in used)
            {
                var row = rows.FirstOrDefault(r => r.Currency == c);
                if (row is null)
                {
                    var rate = saved is not null && saved.TryGetValue(c, out var kept) && kept > 0m ? kept : DefaultRate(c, main, Cur(localCurrency), settingsToLocal);
                    // Neither the quote nor Settings knows this rate: the window shows a box for it. It stays
                    // true once typed in, so the box doesn't vanish mid-entry.
                    rows.Add(new Procure.Models.QuoteRateRow { Currency = c, MainCurrency = main, Rate = rate, NeedsEntry = rate is null });
                }
                else if (row.MainCurrency != main)
                {
                    row.MainCurrency = main;
                    row.Rate = DefaultRate(c, main, Cur(localCurrency), settingsToLocal);
                    if (row.Rate is null) row.NeedsEntry = true;
                }
            }
        }

        /// <summary><paramref name="value"/> to <paramref name="figures"/> significant figures: 4.9185602974 → 4.91856.</summary>
        internal static decimal Figures(decimal value, int figures)
        {
            if (value <= 0m) return value;
            var magnitude = (int)Math.Floor(Math.Log10((double)value));
            return Math.Round(value, Math.Clamp(figures - 1 - magnitude, 0, 28));
        }

        public static Dictionary<string, decimal> RateTable(IEnumerable<Procure.Models.QuoteRateRow> rows) =>
            rows.Where(r => r.Rate is > 0m).ToDictionary(r => Cur(r.Currency), r => r.Rate!.Value, StringComparer.OrdinalIgnoreCase);

        /// <summary>How much one <paramref name="foreign"/> is worth in <paramref name="main"/>, from
        /// Settings' rates (each currency's value in <paramref name="local"/>). Null when one is missing.</summary>
        public static decimal? DefaultRate(string foreign, string main, string local,
            IReadOnlyDictionary<string, decimal> toLocal)
        {
            decimal? ToLocal(string c) => Cur(c) == Cur(local) ? 1m
                : toLocal.TryGetValue(Cur(c), out var r) && r > 0m ? r : null;
            var f = ToLocal(foreign);
            var m = ToLocal(main);
            return f is null || m is null ? null : Figures(f.Value / m.Value, 6);
        }
    }
}
