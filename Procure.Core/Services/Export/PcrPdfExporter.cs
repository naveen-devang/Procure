using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Procure.Models;
using Procure.Utilities;

namespace Procure.Services.Export
{
    public static class PcrPdfExporter
    {
        private class PdfPage
        {
            public StringBuilder Stream { get; } = new();

            // NaN means "not yet recorded" - auto-scale lets curY run well below zero for a long
            // sheet (the whole point is drawing past where a normal page would have broken), so a
            // plain "> 0" unset-check was silently skipping every column line once that happened.
            public double TableTopY { get; set; } = double.NaN;
            public double TableBottomY { get; set; } = double.NaN;

            // The band this page's Qty|Unit Price divider spans: from the top of the "Qty / Unit
            // Price" sub-header row (NOT TableTopY, which is the top of the merged vendor-name row
            // above it) down to where the item rows end. Past that bottom a vendor's total sits in
            // a visually undivided span, the same merged look Excel's totals row gets from a real
            // cell merge. Both are per-page: every page draws its own header, and every page that
            // carries item rows draws the divider through them - recording only the last page's
            // bottom left page 1 with no divider at all while page 2 drew one straight through its
            // vendor names.
            public double MinorDividerTopY { get; set; } = double.NaN;
            public double ItemRowsBottomY { get; set; } = double.NaN;
        }

        // 3pt left inset + 4pt right inset + a 6pt gap so the currency and the amount never end up
        // shoulder to shoulder. Shared by the width budget and the draw-time fit check, which have
        // to agree or a column sized to the exact figure still triggers a shrink.
        private const double MoneyCellPad = 13;

        // The list price a discount was taken off: grey, with a line through it.
        private const string StruckInkHex = "6B6B6B";

        /// <summary>The narrowest a vendor's Qty + Unit Price pair can be before a quantity and a price
        /// collide. A4 portrait with five suppliers lays its pairs out at ~42.6 pt, which is cramped but
        /// does not overlap, so it is deliberately just under that: every sheet that prints cleanly today
        /// prints exactly as it did.</summary>
        internal const double MinVendorPairWidth = 40;

        /// <summary>The widest a vendor's Qty + Unit Price pair is laid out, before any value that
        /// genuinely needs more borrows it. Without a cap the whole leftover page width was split
        /// between however many vendors were picked, so a one-quote sheet drew a single vendor about
        /// 400 pt wide. With it a vendor looks the same with one quote as with five, and the table
        /// simply ends further left; the header and signature boxes stay full page width.</summary>
        internal const double MaxVendorPairWidth = 130;

        /// <summary>
        /// How much the whole sheet has to shrink for its table to fit this content width, as a factor
        /// of 1.0 or less.
        ///
        /// The column budget below has hard floors - the description never narrower than 170 pt, the
        /// fixed columns 140 pt between them - and on small portrait paper those floors alone are wider
        /// than the page. A6 portrait has 226 pt of content width; with five suppliers the space left
        /// for vendor columns came out at MINUS 84 pt, so each vendor's columns had a negative width and
        /// were drawn on top of each other: prices, terms and lead times overprinted into unreadable
        /// text. A5 portrait left 7.6 pt a vendor, which is positive and just as unreadable.
        ///
        /// When a pair would fall below <see cref="MinVendorPairWidth"/>, the sheet is laid out on a
        /// virtual page wide enough for a normal table - the same widths A4 landscape uses - and scaled
        /// down uniformly. Everything stays in proportion and nothing overlaps; the cost is that the
        /// text gets small, which the preview says out loud rather than leaving the user to discover it
        /// on paper.
        /// </summary>
        public static double HorizontalFitScale(double contentWidth, int supplierCount)
        {
            if (supplierCount <= 0 || contentWidth <= 0) return 1.0;

            const double fixedColumns = 30 + 45 + 65;   // Sl No, PR Quantity, Historical Price
            const double descFloor = 170;
            const double comfortablePair = 95;         // the layout's own vendorPairWidthFloor

            var pairIfUnscaled = (contentWidth - fixedColumns - descFloor) / supplierCount;
            if (pairIfUnscaled >= MinVendorPairWidth) return 1.0;

            var wanted = fixedColumns + descFloor + supplierCount * comfortablePair;
            return Math.Min(1.0, contentWidth / wanted);
        }

        /// <summary>The paper in points and the margin, for these options. One definition, used by the
        /// layout and by <see cref="FitScaleFor"/>, so the preview's warning can never disagree with the
        /// sheet it describes.</summary>
        private static (double Width, double Height, double Margin) PageGeometry(PcrPdfOptions options)
        {
            // Base size is always expressed landscape (width > height); portrait swaps the two.
            // ISO sizes converted from mm at 72/25.4 pt/mm; US sizes from inches at 72 pt/in.
            var (baseWidth, baseHeight) = options.PaperSize switch
            {
                PdfPaperSize.A0 => (3370.0, 2384.0),
                PdfPaperSize.A1 => (2384.0, 1684.0),
                PdfPaperSize.A2 => (1684.0, 1191.0),
                PdfPaperSize.A3 => (1191.0, 842.0),
                PdfPaperSize.A5 => (595.0, 420.0),
                PdfPaperSize.A6 => (420.0, 298.0),
                PdfPaperSize.Letter => (792.0, 612.0),
                PdfPaperSize.Legal => (1008.0, 612.0),
                PdfPaperSize.Tabloid => (1224.0, 792.0),
                PdfPaperSize.Executive => (756.0, 522.0),
                _ => (842.0, 595.0) // A4
            };
            bool portrait = options.Orientation == PdfOrientation.Portrait;

            double margin = options.MarginPreset switch
            {
                PdfMarginPreset.Narrow => 18,
                PdfMarginPreset.Wide => 54,
                _ => 36 // Normal
            };

            return (portrait ? baseHeight : baseWidth, portrait ? baseWidth : baseHeight, margin);
        }

        /// <summary>The scale a sheet with these options and this many suppliers will be printed at.
        /// 1.0 means full size.</summary>
        public static double FitScaleFor(PcrPdfOptions options, int supplierCount)
        {
            var (width, _, margin) = PageGeometry(options);
            return HorizontalFitScale(width - 2 * margin, supplierCount);
        }

        /// <summary>Up to this many suppliers the sheet is laid out exactly as it always was. Past it,
        /// every vendor is fitted across the page: the sheet is laid out as wide as its columns need
        /// and shrunk uniformly onto the paper (the way Acrobat's "shrink to fit" does), so all
        /// vendors stay on every page and a long item list simply runs onto more pages.</summary>
        internal const int FullSizeSupplierLimit = 5;

        /// <summary>Past this many suppliers "AED" is printed once in each vendor's column heading
        /// ("Price (AED)") instead of in every money cell - the widest saving there is, and the
        /// difference between readable and not on A4.</summary>
        internal const int CurrencyInCellsSupplierLimit = 6;

        // The narrowest a fitted vendor pair is laid out at, however short its figures: below this a
        // wrapped vendor name runs four lines deep.
        private const double CompactVendorPairWidth = 60;

        // 3pt left inset + 4pt right inset, as the cells draw.
        private const double CellPad = 7;

        /// <summary>What each column's own content needs, measured once and shared by the fit scale,
        /// the column layout and the borrow pass - so the preview's "prints at N pt" can never
        /// disagree with the sheet.</summary>
        private sealed record ColumnNeeds(double[] Qty, double[] Price, double[] Pair, double PrQty, double Hist, double[] Text);

        /// <summary>"PRICE COMPARISON-RW01-STORES&amp;SPARES": plant, then the PR type in capitals when the
        /// PR has one. Shared with the Excel sheet so both titles read the same.</summary>
        internal static string Title(PurchaseRequisition pr)
        {
            var plant = string.IsNullOrWhiteSpace(pr.Plant) ? "-" : pr.Plant.Trim();
            var type = string.IsNullOrWhiteSpace(pr.PrType) ? "" : "-" + pr.PrType.Trim().ToUpperInvariant();
            return $"PRICE COMPARISON-{plant}{type}";
        }

        private static string CurrencyOf(RequestForQuotation rf) =>
            string.IsNullOrWhiteSpace(rf.Currency) ? "AED" : rf.Currency.Trim();

        /// <summary>The currency a quote line is priced in: its own, else its quote's (see QuoteMath).</summary>
        internal static string LineCurrencyOf(RfqItem line, RequestForQuotation rf) =>
            string.IsNullOrWhiteSpace(line.Currency) ? CurrencyOf(rf) : QuoteMath.Cur(line.Currency);

        /// <summary>What the VAT row prints for a quote: its type; lines in several VAT types print the VAT
        /// charged as "5%" (the reverse charge has its own row), or what they all are when none is charged.</summary>
        internal static string VatLabelOf(RequestForQuotation rf) =>
            !rf.Totals.HasMixedVat ? (rf.VatType ?? string.Empty).Trim()
            : rf.EffectiveVatAmount > 0m ? "5%" : rf.ReverseChargeVatAmount > 0m ? "RC" : "0%";

        /// <summary>A historical (last) price with no currency saved is AED - what the Edit PR box, the board
        /// and the Excel export all say. It used to take the first selected quote's currency here, so the
        /// same line printed as AED in Excel and as that quote's currency in the PDF.</summary>
        private const string HistoricalFallbackCurrency = "AED";

        private static string DefaultCurrencyOf(IReadOnlyList<RequestForQuotation> rfqs) =>
            rfqs.Count == 0 ? "AED" : CurrencyOf(rfqs[0]);

        // The currency sits hard left and the amount hard right, so budgeting only the insets sizes
        // the column to where they touch - "AED1,102,500.00". MoneyCellPad adds the gap.
        private static double MoneyWidth(string cur, decimal amount, string font, double size)
            => MoneyCellPad + MeasureTextWidth(cur, font, size)
               + MeasureTextWidth(amount.ToString("N2", CultureInfo.InvariantCulture), font, size);

        private static double MoneyWidthWithConversion(
            PcrCurrencyConversionOptions conversion,
            string sourceCurrency,
            decimal amount,
            string font,
            double size,
            bool currencyInHeader)
        {
            var width = MoneyWidth(currencyInHeader ? string.Empty : sourceCurrency, amount, font, size);
            if (conversion.TryConvert(sourceCurrency, amount, out var localAmount))
                width = Math.Max(width, MoneyWidth($"~ {conversion.LocalCurrency}", localAmount, font, size));
            return width;
        }

        /// <summary>How wide a money cell's note lines are (see <see cref="PcrNotes.For"/>): the VAT line and the
        /// "~ CUR" line, each on its own.</summary>
        private static double NoteWidth(PcrCellNote? note, string font, double size)
        {
            if (note is not { } n) return 0;
            var tag = n.Tag is null ? 0 : MeasureTextWidth(n.Tag, font, size) + MoneyCellPad;
            return Math.Max(tag, n.Label is null ? 0 : MoneyWidth(n.Label, n.Amount, font, size));
        }

        /// <summary>A money cell's width need: the figure in the currency it prints, and the note under it.</summary>
        private static double MoneyNeed(RequestForQuotation? rf, string printedCurrency, string sourceCurrency, string? ownVat, decimal amount,
            PcrCurrencyConversionOptions conversion, string font, double size) =>
            Math.Max(MoneyWidth(printedCurrency, amount, font, size), NoteWidth(PcrNotes.For(rf, sourceCurrency, ownVat, amount, conversion), font, size));

        /// <summary>Which RfqItem backs each (item, vendor) cell. Saved link wins, unlinked lines are
        /// handed out one-to-one. Picking the first name match per PR line printed one vendor's single
        /// price against two same-named PR lines and left the second line's real quote off the sheet.</summary>
        private static RfqItem?[,] MatchRfqItems(List<PrItem> prItems, IReadOnlyList<RequestForQuotation> rfqs)
        {
            var matched = new RfqItem?[Math.Max(prItems.Count, 1), Math.Max(rfqs.Count, 1)];
            for (int i = 0; i < rfqs.Count; i++)
            {
                var byLine = Procure.Utilities.PrLineMatcher.Map(rfqs[i].Items, prItems)
                    .GroupBy(kv => kv.Value.Id)
                    .ToDictionary(g => g.Key, g => g.First().Key);
                for (int p = 0; p < prItems.Count; p++)
                    matched[p, i] = byLine.TryGetValue(prItems[p].Id, out var hit) ? hit : null;
            }
            return matched;
        }

        private static ColumnNeeds MeasureColumnNeeds(List<PrItem> prItems, IReadOnlyList<RequestForQuotation> rfqs,
            RfqItem?[,] matched, string defaultCurrency, bool fitVendors, bool currencyInHeader,
            PcrCurrencyConversionOptions conversion)
        {
            int n = rfqs.Count;
            var qty = new double[n];
            var price = new double[n];
            var pair = new double[n];
            var textWidth = new double[n];
            string Cell(string cur) => currencyInHeader ? string.Empty : cur;

            double prqNeed = 0, histNeed = 0;
            for (int p = 0; p < prItems.Count; p++)
            {
                var item = prItems[p];
                prqNeed = Math.Max(prqNeed, CellPad + MeasureTextWidth(
                    $"{item.Quantity.ToString("G29", CultureInfo.InvariantCulture)} {item.Unit}", "F1", 7.5));

                decimal rowLast = item.EstimatedUnitPrice ?? 0m;
                for (int i = 0; i < n; i++)
                {
                    var ri = matched[p, i];
                    if (ri?.LastPrice > 0) { rowLast = ri.LastPrice.Value; break; }
                }
                if (rowLast > 0)
                {
                    var rowLastCurrency = string.IsNullOrWhiteSpace(item.EstimatedCurrency) ? HistoricalFallbackCurrency : item.EstimatedCurrency.Trim();
                    for (int i = 0; i < n; i++)
                    {
                        var ri = matched[p, i];
                        if (ri?.LastPrice > 0)
                        {
                            rowLastCurrency = string.IsNullOrWhiteSpace(ri.LastPriceCurrency) ? HistoricalFallbackCurrency : ri.LastPriceCurrency.Trim();
                            break;
                        }
                    }
                    histNeed = Math.Max(histNeed, MoneyWidthWithConversion(conversion, rowLastCurrency, rowLast, "F1", 7.5, currencyInHeader: false));
                }
            }

            for (int i = 0; i < n; i++)
            {
                var rf = rfqs[i];
                var cur = CurrencyOf(rf);
                double qtyNeed = 0, priceNeed = 0;

                for (int p = 0; p < prItems.Count; p++)
                {
                    var ri = matched[p, i];
                    if (ri?.QuotedUnitPrice is not > 0)
                    {
                        // A line with words instead of a price still has to fit the column, or the
                        // note prints shrunk to nothing.
                        if (ri is { HasPriceNote: true })
                            priceNeed = Math.Max(priceNeed, CellPad + MeasureTextWidth(ri.PriceNote.Trim(), "F1", 7));
                        continue;
                    }
                    qtyNeed = Math.Max(qtyNeed, CellPad + MeasureTextWidth(ri.FormattedQuantity, "F1", 7));
                    var net = Math.Max(0m, ri.QuotedUnitPrice.Value - (ri.Discount ?? 0m));
                    // A line in another currency than its quote prints that currency even when the
                    // heading carries the quote's.
                    var lineCur = LineCurrencyOf(ri, rf);
                    var lineInHeader = currencyInHeader && string.Equals(lineCur, cur, StringComparison.OrdinalIgnoreCase);
                    priceNeed = Math.Max(priceNeed, MoneyNeed(rf, lineInHeader ? string.Empty : lineCur, lineCur, ri.VatType, net, conversion, "F1", 7.5));
                    // The struck list price prints above it and is the wider of the two.
                    if (ri.HasLineDiscount)
                        priceNeed = Math.Max(priceNeed, MoneyWidth(lineInHeader ? string.Empty : lineCur, ri.QuotedUnitPrice.Value, "F1", 7.5));
                }

                // The summary rows draw across the vendor's whole pair, so they constrain the pair
                // rather than either half.
                var baseAmt = rf.BaseAmount > 0 ? rf.BaseAmount : (rf.QuoteAmount ?? 0m);
                double pairNeed = 0, textNeed = 0;
                foreach (var amt in new[] { baseAmt, baseAmt - PcrNotes.InQuote(rf, rf.Discount, rf.DiscountCurrency),
                                            rf.NetTaxableAmount, rf.EffectiveVatAmount, rf.ReverseChargeVatAmount, rf.TotalLandedCost })
                {
                    pairNeed = Math.Max(pairNeed, MoneyNeed(rf, currencyInHeader ? string.Empty : cur, cur, null, amt, conversion, "F2", 7.5));
                }
                // Discount, freight and other charges print in their own currency, with what they are in the quote's.
                foreach (var (amt, chargeCur, chargeVat) in new[] { (rf.Discount ?? 0m, rf.DiscountCurrency, rf.DiscountVatType),
                    (rf.Freight ?? 0m, rf.FreightCurrency, rf.FreightVatType), (rf.OtherCharges ?? 0m, rf.OtherChargesCurrency, rf.OtherChargesVatType) })
                {
                    var c = string.IsNullOrWhiteSpace(chargeCur) ? cur : QuoteMath.Cur(chargeCur);
                    var printed = currencyInHeader && string.Equals(c, cur, StringComparison.OrdinalIgnoreCase) ? string.Empty : c;
                    pairNeed = Math.Max(pairNeed, MoneyNeed(rf, printed, c, chargeVat, amt, conversion, "F2", 7.5));
                }
                foreach (var text in new[] {
                    string.IsNullOrWhiteSpace(rf.VatType) ? "-" : VatLabelOf(rf),
                    PcrNotes.RatesText(rf) ?? "-", PcrNotes.PayText(rf) ?? "-",
                    string.IsNullOrWhiteSpace(rf.PaymentTerms) ? "-" : rf.PaymentTerms,
                    string.IsNullOrWhiteSpace(rf.Incoterms) ? "-" : rf.Incoterms,
                    string.IsNullOrWhiteSpace(rf.DeliveryLeadTime) ? "-" : rf.DeliveryLeadTime,
                    string.IsNullOrWhiteSpace(rf.Warranty) ? "-" : rf.Warranty,
                    string.IsNullOrWhiteSpace(rf.TechnicalApproval) ? "-" : rf.TechnicalApproval })
                {
                    // The widest line the text would print on, uncapped: only spare width may satisfy
                    // it (see the text-growth pass). The pair itself is only ever asked for up to the
                    // standard maximum, so long text wraps instead of widening it at the description's
                    // expense.
                    var wanted = CellPad + text.Replace("\r\n", "\n").Split('\n').Max(l => MeasureTextWidth(l.Trim(), "F1", 7.5));
                    textNeed = Math.Max(textNeed, wanted);
                    pairNeed = Math.Max(pairNeed, Math.Min(wanted, MaxVendorPairWidth));
                }

                // A fitted sheet sizes each vendor to its own content, so its headings count too: the
                // sub-headings, and the vendor name's longest word (the name itself wraps).
                if (fitVendors)
                {
                    qtyNeed = Math.Max(qtyNeed, CellPad + MeasureTextWidth("Qty", "F2", 7));
                    priceNeed = Math.Max(priceNeed, CellPad + MeasureTextWidth(currencyInHeader ? $"Price ({cur})" : "Unit Price", "F2", 7));
                    var longestWord = (rf.Vendor ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(w => MeasureTextWidth(w, "F2", 7.5)).DefaultIfEmpty(0).Max();
                    // Capped: a name that is one long word ("InternationalTradingCompanyLLC") is broken
                    // across the heading's lines instead of being handed width it would squeeze out of
                    // the description column.
                    pairNeed = Math.Max(pairNeed, Math.Min(longestWord + 6, MaxVendorPairWidth));
                }

                qty[i] = qtyNeed;
                price[i] = priceNeed;
                pair[i] = pairNeed;
                textWidth[i] = textNeed;
            }

            if (fitVendors)
                histNeed = Math.Max(histNeed, CellPad + MeasureTextWidth(currencyInHeader ? $"Price ({defaultCurrency})" : "Unit Price", "F2", 7));

            return new ColumnNeeds(qty, price, pair, prqNeed, histNeed, textWidth);
        }

        private static double NaturalPairWidth(ColumnNeeds needs, int i) =>
            Math.Clamp(Math.Max(needs.Qty[i] + needs.Price[i], needs.Pair[i]), CompactVendorPairWidth, MaxVendorPairWidth);

        private static double PageScaleFor(double contentWidth, int supplierCount, ColumnNeeds needs)
        {
            if (supplierCount <= FullSizeSupplierLimit) return HorizontalFitScale(contentWidth, supplierCount);

            // Sl No + PR Quantity + description at its floor + every vendor at its own width + Historical.
            double wanted = 30 + Math.Max(45, needs.PrQty) + 170
                            + Enumerable.Range(0, supplierCount).Sum(i => NaturalPairWidth(needs, i))
                            + Math.Max(65, needs.Hist);
            return contentWidth <= 0 ? 1.0 : Math.Min(1.0, contentWidth / wanted);
        }

        /// <summary>The scale this PR's sheet prints at with these suppliers and options - 1.0 is full
        /// size. The same calculation <see cref="GeneratePdf"/> lays the sheet out with.</summary>
        public static double PrintScaleFor(PurchaseRequisition pr, IReadOnlyList<RequestForQuotation> rfqs, PcrPdfOptions options,
            PcrCurrencyConversionOptions? conversion = null)
        {
            var (width, _, margin) = PageGeometry(options);
            if (rfqs.Count <= FullSizeSupplierLimit) return HorizontalFitScale(width - 2 * margin, rfqs.Count);

            var items = pr.Items?.ToList() ?? new List<PrItem>();
            var needs = MeasureColumnNeeds(items, rfqs, MatchRfqItems(items, rfqs), DefaultCurrencyOf(rfqs),
                fitVendors: true, currencyInHeader: rfqs.Count > CurrencyInCellsSupplierLimit,
                conversion ?? PcrCurrencyConversionOptions.Disabled);
            return PageScaleFor(width - 2 * margin, rfqs.Count, needs);
        }

        /// <summary>A generated sheet and how much its text was shrunk overall - the fit-every-vendor
        /// scale times the fit-to-one-page scale, 1.0 at full size. Body text prints at 7.5 pt x this.</summary>
        public sealed record PcrPdfDocument(byte[] Bytes, double TextScale);

        public static byte[] GeneratePdf(
            PurchaseRequisition pr,
            PriceComparisonRequest pcr,
            IReadOnlyList<RequestForQuotation> selectedRfqs,
            string remarks,
            PcrPdfOptions? options = null,
            IReadOnlyList<PrItem>? selectedItems = null,
            PcrCurrencyConversionOptions? conversion = null)
            => GeneratePdfDocument(pr, pcr, selectedRfqs, remarks, options, selectedItems, conversion).Bytes;

        public static PcrPdfDocument GeneratePdfDocument(
            PurchaseRequisition pr,
            PriceComparisonRequest pcr,
            IReadOnlyList<RequestForQuotation> selectedRfqs,
            string remarks,
            PcrPdfOptions? options = null,
            IReadOnlyList<PrItem>? selectedItems = null,
            PcrCurrencyConversionOptions? conversion = null)
        {
            options ??= new PcrPdfOptions();
            conversion ??= PcrCurrencyConversionOptions.Disabled;
            // "Fit sheet to one page" never changes the layout itself - the sheet is always built at
            // one natural, full size (same row heights, gaps and font sizes either way), then - if
            // requested and it doesn't already fit - scaled down as a single whole-page transform at
            // the very end (see useAutoScale below). That's how Acrobat/Word's own "shrink to fit"
            // works: it shrinks a finished page, it never re-lays-out a smaller one. Doing it any other
            // way means every row, header and signature box needs its own centering math re-solved at
            // a second size, which is exactly what used to drift off-center here.
            bool fitToOnePage = options.LayoutMode == PdfLayoutMode.ShrinkToFit;

            var (pageWidth, pageHeight, margin) = PageGeometry(options);

            // The paper as it really is - the MediaBox is written from these, whatever the layout does.
            double realPageWidth = pageWidth;
            double realPageHeight = pageHeight;

            // Too narrow to hold the columns at all? Then lay the sheet out on a larger virtual page of
            // the same shape and scale every page down to the real paper at the end - text, rules and
            // boxes together, so nothing can land on top of anything else. See HorizontalFitScale.
            int supplierCount = selectedRfqs.Count;
            bool fitVendors = supplierCount > FullSizeSupplierLimit;
            bool currencyInHeader = supplierCount > CurrencyInCellsSupplierLimit;
            var prItems = (selectedItems ?? pr.Items)?.ToList() ?? new List<PrItem>();
            var defaultCurrency = DefaultCurrencyOf(selectedRfqs);
            var matchedRfqItems = MatchRfqItems(prItems, selectedRfqs);
            var needs = MeasureColumnNeeds(prItems, selectedRfqs, matchedRfqItems, defaultCurrency, fitVendors, currencyInHeader, conversion);

            // Also the "fit every vendor across the page" scale past FullSizeSupplierLimit suppliers.
            double pageScale = PageScaleFor(pageWidth - 2 * margin, supplierCount, needs);
            if (pageScale < 1.0)
            {
                pageWidth /= pageScale;
                pageHeight /= pageScale;
                margin /= pageScale;
            }

            double marginLeft = margin;
            double marginRight = margin;
            double marginTop = margin;
            double contentWidth = pageWidth - marginLeft - marginRight;
            double bottomLimit = margin;

            // Always the natural, full size - "Fit sheet to one page" scales the finished page down
            // uniformly instead (see useAutoScale below), so these never need a second, smaller set.
            double titleGap = 22;
            double metaLineGap = 14;
            double metaGapAfter = 18;
            double continuationHeaderGap = 16;
            double tableHeaderRowH1 = 20;
            double tableHeaderRowH2 = 14;
            double itemRowH = 20;
            double summaryRowH = 13.5;
            double afterTableGap = 14;
            double remarksGap = 18;
            double signatureBoxHeight = 75;

            const double slNoWidth = 30;

            // Not const any more: both can be widened below out of the description column's slack
            // when their own content genuinely doesn't fit (see the borrow pass).
            double qtyWidth = 45;

            // The description column only grows as wide as its own longest item name actually needs
            // - not simply however much space fewer vendor columns leave spare, which used to hand
            // "GYPSUM" the same oversized column as a genuinely long description. Still bounded both
            // ways: never smaller than the old fixed 170pt, and never wide enough to crowd vendor/
            // price columns below a readable floor - a long vendor name forced into a too-narrow
            // column would wrap 5-6 lines deep, which is worse than a slightly-under-ideal
            // description column.
            const double descWidthFloor = 170;
            const double descWidthCap = 300;
            const double vendorPairWidthFloor = 95; // floor for one vendor's Qty+Price pair together
            const double descPadding = 16;

            // Historical Price never carries a Qty column - there's no vendor's own quantity for it to
            // show, just the same one reference number every row already had - so it's fixed narrower
            // than a vendor's pair instead of scaling with supplier count the way it used to.
            double historicalWidth = 65;

            double availableForDescAndVendors = contentWidth - slNoWidth - qtyWidth - historicalWidth;
            double maxDescWidthByVendorFloor = availableForDescAndVendors - (supplierCount * vendorPairWidthFloor);
            // A fitted sheet was scaled for every vendor at its own width, so description only gets
            // what is left after them.
            double naturalPairsTotal = fitVendors ? Enumerable.Range(0, supplierCount).Sum(i => NaturalPairWidth(needs, i)) : 0;
            if (fitVendors) maxDescWidthByVendorFloor = availableForDescAndVendors - naturalPairsTotal;

            // The widest single LINE of any item name - never the whole multi-line string - so a
            // tall spec grows the row down without ever widening this column.
            double widestItemTextWidth = prItems
                .SelectMany(item => HardLines(item.ItemName, int.MaxValue))
                .Select(line => MeasureTextWidth(line, "F1", 7.5))
                .DefaultIfEmpty(0)
                .Max();
            double idealDescWidth = widestItemTextWidth + descPadding;
            double effectiveDescCap = Math.Max(descWidthFloor, Math.Min(descWidthCap, maxDescWidthByVendorFloor));
            double descWidth = Math.Clamp(idealDescWidth, descWidthFloor, effectiveDescCap);

            double remainingWidth = availableForDescAndVendors - descWidth;
            // A vendor's own quoted quantity ("2800 MT") is always shorter than its money amount
            // ("AED 1,102,500.00"), so the pair splits unevenly - same proportions the Excel version
            // uses (10-wide Qty column against an 18-wide Unit Price column there).
            double basePairWidth = supplierCount > 0 ? remainingWidth / supplierCount : remainingWidth;
            // Capped (see MaxVendorPairWidth). What the cap leaves over is not handed to anyone: the
            // table just gets narrower, except that the borrow pass below spends it first when a value
            // does not fit, before it squeezes the description.
            double spareWidth = 0;
            if (!fitVendors && supplierCount > 0 && basePairWidth > MaxVendorPairWidth)
            {
                spareWidth = (basePairWidth - MaxVendorPairWidth) * supplierCount;
                basePairWidth = MaxVendorPairWidth;
            }

            // Per-vendor from here on, not one shared figure: the borrow pass below widens only the
            // columns whose own values don't fit, and leaves every other vendor exactly as it was.
            var vendorQtyW = new double[supplierCount];
            var vendorPriceW = new double[supplierCount];
            for (int i = 0; i < supplierCount; i++)
            {
                if (!fitVendors)
                {
                    vendorQtyW[i] = basePairWidth * 0.4;
                    vendorPriceW[i] = basePairWidth * 0.6;
                    continue;
                }

                // Fitted: each vendor gets its own measured width, stretched evenly to fill the row
                // (and capped like any vendor, the excess becoming spare), split between Qty and Price
                // in the proportion their contents need.
                double pairW = naturalPairsTotal > 0 ? NaturalPairWidth(needs, i) * remainingWidth / naturalPairsTotal : basePairWidth;
                if (pairW > MaxVendorPairWidth) { spareWidth += pairW - MaxVendorPairWidth; pairW = MaxVendorPairWidth; }
                double qNeed = Math.Max(needs.Qty[i], 1), pNeed = Math.Max(needs.Price[i], 1);
                double qShare = Math.Clamp(qNeed / (qNeed + pNeed), 0.3, 0.5);
                vendorQtyW[i] = pairW * qShare;
                vendorPriceW[i] = pairW - vendorQtyW[i];
            }
            double VendorPairW(int i) => vendorQtyW[i] + vendorPriceW[i];

            int VendorQtyColIdx(int i) => 3 + (i * 2);
            int VendorPriceColIdx(int i) => 3 + (i * 2) + 1;
            int HistoricalColIdx() => 3 + (supplierCount * 2);

            double spareUsed = 0;
            // ---- Borrow pass -------------------------------------------------------------------
            // Every column is a fixed slice decided before a single value is measured, so a value
            // wider than its slice used to just overflow: a money cell pins the currency to its left
            // edge and the amount to its right, so a long amount collided with "AED" in the middle,
            // and an over-wide quantity spilled into the next column. Description is the only column
            // with real slack (it wraps to two lines), so it donates - exactly the shortfall, only to
            // the columns actually short, and only when there is one. On roomier paper (A3 and up)
            // nothing is ever short, so this pass computes a zero deficit and changes nothing.
            {
                // What each column needs was measured up front (MeasureColumnNeeds); here it is only
                // compared with what the layout handed out.
                var dQty = new double[supplierCount];
                var dPrice = new double[supplierCount];
                double dPrq = Math.Max(0, needs.PrQty - qtyWidth);
                double dHist = Math.Max(0, needs.Hist - historicalWidth);

                for (int i = 0; i < supplierCount; i++)
                {
                    dQty[i] = Math.Max(0, needs.Qty[i] - vendorQtyW[i]);
                    dPrice[i] = Math.Max(0, needs.Price[i] - vendorPriceW[i]);
                    var pairHave = vendorQtyW[i] + dQty[i] + vendorPriceW[i] + dPrice[i];
                    if (needs.Pair[i] > pairHave) dPrice[i] += needs.Pair[i] - pairHave;
                }

                double totalDeficit = dQty.Sum() + dPrice.Sum() + dPrq + dHist;
                if (totalDeficit > 0)
                {
                    // How far description can be squeezed. Not an arbitrary number: the summary row
                    // labels are drawn inside this column unclipped, so crushing it past the widest
                    // one ("Total Price Excl. VAT After Discount") pushes that label out into the PR
                    // Quantity column.
                    double labelFloor = 8 + new[]
                    {
                        "Total Price Excl. VAT", "Discount", "Total Price Excl. VAT After Discount",
                        "Freight/Shipping Charges", "Other Charges", "VAT", "Total Price Incl. VAT",
                        "Payment Terms", "Delivery Terms", "Lead Time (Days)", "Warranty",
                        "Technical Approval"
                    }.Max(l => MeasureTextWidth(l, "F2", 7.5));

                    double take = Math.Min(totalDeficit, spareWidth + Math.Max(0, descWidth - labelFloor));
                    if (take > 0)
                    {
                        // Enough to go round: everyone short gets exactly their shortfall. Not
                        // enough: everyone gets the same fraction of it, and the leftover falls to
                        // the per-cell shrink at draw time.
                        double f = take / totalDeficit;
                        double granted = 0;
                        for (int i = 0; i < supplierCount; i++)
                        {
                            vendorQtyW[i] += dQty[i] * f; granted += dQty[i] * f;
                            vendorPriceW[i] += dPrice[i] * f; granted += dPrice[i] * f;
                        }
                        qtyWidth += dPrq * f; granted += dPrq * f;
                        historicalWidth += dHist * f; granted += dHist * f;
                        // The cap's spare width goes first; only the rest comes out of description.
                        descWidth -= Math.Max(0, granted - spareWidth);
                        spareUsed = Math.Min(granted, spareWidth);
                    }
                }
            }

            // ---- Text growth pass --------------------------------------------------------------
            // Long payment terms / warranty / etc. would rather print on fewer lines. A vendor's
            // column grows toward the widest line its text has - but ONLY out of width nobody else
            // needed (what the vendor cap left over, after the borrow pass), never out of the
            // description, and only up to a limit that shrinks as vendors are added: with five or
            // more the sheet is as tight as it ever was and the text simply wraps taller.
            {
                double textPairCap = supplierCount <= 2 ? 260 : supplierCount == 3 ? 200 : supplierCount == 4 ? 160 : MaxVendorPairWidth;
                var want = new double[supplierCount];
                for (int i = 0; i < supplierCount; i++)
                    want[i] = Math.Max(0, Math.Min(needs.Text[i], textPairCap) - VendorPairW(i));
                double wantTotal = want.Sum(), spareLeft = spareWidth - spareUsed;
                if (wantTotal > 0 && spareLeft > 0)
                {
                    double f = Math.Min(1.0, spareLeft / wantTotal);
                    for (int i = 0; i < supplierCount; i++) vendorPriceW[i] += want[i] * f;
                }
            }

            // colX[3] IS vendor 0's Qty column start already (the last entry of the literal above) -
            // each loop pass below only needs to append the TWO boundaries after that: this vendor's
            // Price start, then the next vendor's Qty start (or Historical's start, on the last pass).
            // Appending a third "Qty start" up front here once duplicated colX[3], which pushed every
            // later boundary one index past what VendorQtyColIdx/VendorPriceColIdx/HistoricalColIdx
            // expect - the actual cause of the garbled, overlapping export, not a width/tightness bug.
            var colX = new List<double> { marginLeft, marginLeft + slNoWidth, marginLeft + slNoWidth + descWidth, marginLeft + slNoWidth + descWidth + qtyWidth };
            {
                double x = colX[3];
                for (int i = 0; i < supplierCount; i++)
                {
                    colX.Add(x + vendorQtyW[i]);        // this vendor's Unit Price column start
                    x += VendorPairW(i);
                    colX.Add(x);                        // next vendor's Qty start, or Historical's start after the last vendor
                }
                colX.Add(x + historicalWidth);          // right edge
            }
            // Where the table ends. Narrower than the page when the vendor cap applies; the grid is
            // drawn to here, left-aligned, while the title, header lines, remarks and signature boxes
            // keep using the full contentWidth.
            double tableWidth = colX[^1] - marginLeft;

            var title = Title(pr);
            var cleanRfqList = selectedRfqs
                .Select(rf => rf.RfqNo.Replace("RFQ-", "").Trim())
                .Where(num => !string.IsNullOrWhiteSpace(num))
                .ToList();
            var rfqNumsDisplay = cleanRfqList.Count > 0 ? string.Join("/", cleanRfqList) : "-";
            var collectiveNo = string.IsNullOrWhiteSpace(pcr.PcrNo) ? "-" : pcr.PcrNo;
            var dateStr = DateTime.Today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

            var pages = new List<PdfPage>();
            PdfPage currentPage = null!;
            double curY = 0;

            void DrawLine(double x1, double y1, double x2, double y2, double width = 0.5, string strokeHex = "000000")
            {
                var (r, g, b) = HexToRgb(strokeHex);
                currentPage.Stream.AppendLine($"{r:F3} {g:F3} {b:F3} RG");
                currentPage.Stream.AppendLine($"{width:F2} w");
                currentPage.Stream.AppendLine($"{x1:F2} {y1:F2} m {x2:F2} {y2:F2} l S");
            }

            void DrawRect(double x, double y, double w, double h, double lineWidth = 0.5, string? fillHex = null, string strokeHex = "000000")
            {
                if (fillHex != null)
                {
                    var (fr, fg, fb) = HexToRgb(fillHex);
                    currentPage.Stream.AppendLine($"{fr:F3} {fg:F3} {fb:F3} rg");
                }
                var (sr, sg, sb) = HexToRgb(strokeHex);
                currentPage.Stream.AppendLine($"{sr:F3} {sg:F3} {sb:F3} RG");
                currentPage.Stream.AppendLine($"{lineWidth:F2} w");
                currentPage.Stream.AppendLine($"{x:F2} {y:F2} {w:F2} {h:F2} re {(fillHex != null ? "B" : "S")}");
            }

            void DrawText(string text, double x, double y, string font = "F1", double fontSize = 9, string align = "left", double width = 0, string colorHex = "000000")
            {
                if (string.IsNullOrEmpty(text)) return;
                var (r, g, b) = HexToRgb(colorHex);
                var safeText = EscapePdfText(text);

                double approxWidth = MeasureTextWidth(text, font, fontSize);

                double finalX = x;
                if (align == "center" && width > 0)
                {
                    finalX = x + Math.Max(0, (width - approxWidth) / 2.0);
                }
                else if (align == "right" && width > 0)
                {
                    finalX = x + Math.Max(0, width - approxWidth - 4);
                }

                currentPage.Stream.AppendLine("BT");
                currentPage.Stream.AppendLine($"/{font} {fontSize:F1} Tf");
                currentPage.Stream.AppendLine($"{r:F3} {g:F3} {b:F3} rg");
                currentPage.Stream.AppendLine($"{finalX:F2} {y:F2} Td");
                currentPage.Stream.AppendLine($"({safeText}) Tj");
                currentPage.Stream.AppendLine("ET");
            }

            void DrawFittedText(string text, double x, double y, string font = "F1", double baseFontSize = 8.5, string align = "left", double maxWidth = 350, string colorHex = "000000", double minFontSize = 6.5)
            {
                if (string.IsNullOrEmpty(text)) return;
                double approxWidth = MeasureTextWidth(text, font, baseFontSize);

                double finalFontSize = baseFontSize;
                if (approxWidth > maxWidth && maxWidth > 0)
                {
                    finalFontSize = Math.Max(minFontSize, baseFontSize * (maxWidth / approxWidth));
                }

                DrawText(text, x, y, font: font, fontSize: finalFontSize, align: align, width: maxWidth, colorHex: colorHex);
            }

            // Greedy wrap against the column's real width (via the exporter's own
            // MeasureTextWidth), capped at maxLines. Breaks after a space OR after ; , : - so a
            // compound token with no spaces at all (e.g. "TUBE;PN:153032,M:QS-6,PBT,6MM,6MM") still
            // has real places to wrap, the way Word treats punctuation as a line-break opportunity
            // even without whitespace - rather than one bare word landing alone on a line while
            // everything else piles onto the next. A chunk with no break point at all (rare: truly
            // no spaces or punctuation) still renders whole on its own line - never split mid-word.
            List<string> WrapText(string text, string font, double fontSize, double maxWidth, int maxLines, bool truncate = true, bool splitLongWords = false)
            {
                if (string.IsNullOrEmpty(text)) return new List<string> { string.Empty };

                // '/' breaks too, so a run of RFQ numbers ("999-0/999-1/...") wraps between numbers.
                var chunks = System.Text.RegularExpressions.Regex.Matches(text, @"[^\s;,:/\-]*[\s;,:/\-]+|[^\s;,:/\-]+$")
                    .Select(m => m.Value)
                    .Where(c => c.Length > 0)
                    .ToList();

                // A heading has no room to let one word run wider than its column, and cutting it off
                // with ".." loses the vendor's name - so a word that alone is too wide is split across
                // lines at whatever character fills the line.
                if (splitLongWords)
                {
                    var split = new List<string>();
                    foreach (var chunk in chunks)
                    {
                        var rest = chunk;
                        while (rest.Length > 1 && MeasureTextWidth(rest.TrimEnd(), font, fontSize) > maxWidth)
                        {
                            int cut = rest.Length - 1;
                            while (cut > 1 && MeasureTextWidth(rest[..cut], font, fontSize) > maxWidth) cut--;
                            split.Add(rest[..cut] + " ");
                            rest = rest[cut..];
                        }
                        split.Add(rest);
                    }
                    chunks = split;
                }

                var lines = new List<string>();
                var current = string.Empty;

                foreach (var chunk in chunks)
                {
                    var candidate = current + chunk;
                    if (current.Length == 0 || MeasureTextWidth(candidate.TrimEnd(), font, fontSize) <= maxWidth)
                    {
                        current = candidate;
                    }
                    else
                    {
                        lines.Add(current.TrimEnd());
                        current = chunk;
                    }
                }
                if (current.Length > 0) lines.Add(current.TrimEnd());
                if (lines.Count == 0) lines.Add(string.Empty);

                // Non-truncating mode (long free text like remarks): keep every line, and hard-split
                // any single line still wider than the column - a run with no space or punctuation
                // (e.g. "aaaaaaaa...") has no break opportunity, so it must break mid-run or overrun.
                if (!truncate)
                {
                    var wrapped = new List<string>();
                    foreach (var raw in lines)
                    {
                        var rem = raw;
                        while (MeasureTextWidth(rem, font, fontSize) > maxWidth && rem.Length > 1)
                        {
                            int cut = rem.Length;
                            while (cut > 1 && MeasureTextWidth(rem[..cut], font, fontSize) > maxWidth) cut--;
                            wrapped.Add(rem[..cut]);
                            rem = rem[cut..];
                        }
                        wrapped.Add(rem);
                    }
                    return wrapped;
                }

                // Wrapping the whole string needed more lines than the cap allows, or the single
                // word left on the capped line is itself still wider than the column - either way
                // content got cut, so the last visible line needs an ellipsis.
                var needsEllipsis = lines.Count > maxLines
                    || MeasureTextWidth(lines[Math.Min(lines.Count, maxLines) - 1], font, fontSize) > maxWidth;

                if (lines.Count > maxLines) lines = lines.Take(maxLines).ToList();

                if (needsEllipsis)
                {
                    var last = lines[^1];
                    while (last.Length > 0 && MeasureTextWidth(last + "..", font, fontSize) > maxWidth)
                    {
                        last = last[..^1];
                    }
                    lines[^1] = last.TrimEnd() + "..";
                }

                return lines;
            }

            // Draws a small block of already-wrapped lines vertically centered within a row band
            // that runs from y (top) down by rowHeight - so a 1-line neighbor in the same header
            // row still reads as centered once the row grows to fit someone else's 2-line name.
            void DrawCenteredBlock(List<string> lines, double x, double topY, double rowHeight, double lineHeight, string font, double fontSize, double width, string align = "center")
            {
                var blockHeight = lines.Count * lineHeight;
                var firstBaselineY = topY - ((rowHeight - blockHeight) / 2.0) - (lineHeight * 0.75);
                for (int i = 0; i < lines.Count; i++)
                {
                    DrawText(lines[i], x, firstBaselineY - (i * lineHeight), font: font, fontSize: fontSize, align: align, width: width);
                }
            }

            // One line of currency + figure. `strike` greys it and draws a line through it: the list
            // price a discount was taken off.
            void DrawMoneyLine(double cellX, double cellWidth, double textY, string currency, decimal? amount,
                bool isBold = false, double fontSize = 7.5, bool showZeroAsDash = false, bool strike = false, bool parens = false)
            {
                if (amount.HasValue && (!showZeroAsDash || amount.Value > 0))
                {
                    var font = isBold ? "F2" : "F1";
                    var ink = strike ? StruckInkHex : "000000";
                    var amtStr = amount.Value.ToString("N2", CultureInfo.InvariantCulture);
                    // Reverse-charge VAT: reported, not paid - the brackets say so.
                    if (parens) amtStr = "(" + amtStr + ")";

                    // Currency is pinned left and the amount right, so a pair too wide for the cell
                    // used to collide in the middle. The borrow pass above already widened this
                    // column as far as the description could fund; whatever is still missing comes
                    // off the type size here, and past the floor the currency label is dropped
                    // rather than allowed to overlap the figure it belongs to.
                    var textW = MeasureTextWidth(currency, font, fontSize) + MeasureTextWidth(amtStr, font, fontSize);
                    var showCurrency = true;
                    if (MoneyCellPad + textW > cellWidth && cellWidth > MoneyCellPad)
                    {
                        // Solve for the size that fits rather than scaling by width/needed: the
                        // padding is fixed and doesn't shrink with the type, so the naive ratio
                        // always lands slightly over and the cell drops its currency for nothing.
                        fontSize = Math.Max(5.5, fontSize * (cellWidth - MoneyCellPad) / textW);
                        // Epsilon, not a bare ">": a cell sized to exactly this figure comes back a
                        // rounding step over its own width and drops the currency for nothing.
                        if (MoneyCellPad + MeasureTextWidth(currency, font, fontSize) + MeasureTextWidth(amtStr, font, fontSize) > cellWidth + 0.05)
                        {
                            // Floored and still over: better to lose the currency label, which the
                            // column heading and every other row still carry, than to print it on
                            // top of the figure.
                            showCurrency = false;
                        }
                    }

                    if (showCurrency) DrawText(currency, cellX + 3, textY, font: font, fontSize: fontSize, align: "left", colorHex: ink);
                    // No currency in the cell (it is in the column heading past CurrencyInCellsSupplierLimit
                    // suppliers): nothing sits on the left to balance a right-aligned figure, so a short
                    // amount is centred instead of leaving the left of the cell empty.
                    DrawFittedText(amtStr, cellX, textY, font: font, baseFontSize: fontSize,
                        align: currency.Length == 0 ? "center" : "right", maxWidth: cellWidth, colorHex: ink, minFontSize: 5.0);

                    if (strike)
                    {
                        // Where DrawFittedText put the figure: shrunk to the cell if too wide, then
                        // centred or pushed right with its 4 pt inset. The line runs from the currency
                        // (or the figure, when there is none) to the end of the figure.
                        var amtSize = fontSize;
                        var amtW = MeasureTextWidth(amtStr, font, amtSize);
                        if (cellWidth > 0 && amtW > cellWidth)
                        {
                            amtSize = Math.Max(5.0, fontSize * (cellWidth / amtW));
                            amtW = MeasureTextWidth(amtStr, font, amtSize);
                        }
                        var amtX = currency.Length == 0
                            ? cellX + Math.Max(0, (cellWidth - amtW) / 2.0)
                            : cellX + Math.Max(0, cellWidth - amtW - 4);
                        var fromX = showCurrency && currency.Length > 0 ? cellX + 3 : amtX;
                        var lineY = textY + (amtSize * 0.3);
                        DrawLine(fromX, lineY, amtX + amtW, lineY, width: 0.5, strokeHex: ink);
                    }
                }
                else
                {
                    DrawText("-", cellX, textY, font: isBold ? "F2" : "F1", fontSize: fontSize, align: "center", width: cellWidth);
                }
            }

            // A money cell is one to three stacked lines: the struck list price (only where a
            // discount was taken off), the price, and its local-currency equivalent (only for a
            // foreign currency with the switch on). The equivalent is always worked out from the
            // price actually paid, never the list price. Each cell centres its own lines in the
            // row, so a neighbour with fewer lines still sits in the middle of a taller row.
            void DrawMoneyCell(double cellX, double cellWidth, double textY, string currency, decimal? amount,
                bool isBold = false, double fontSize = 7.5, bool showZeroAsDash = false,
                bool rowTwoLines = false, double rowTop = 0, double rowHeight = 0, string? sourceCurrency = null,
                decimal? listAmount = null, bool parens = false, RequestForQuotation? quote = null, string? ownVat = null)
            {
                var conversionCurrency = sourceCurrency ?? currency;
                var shown = amount.HasValue && (!showZeroAsDash || amount.Value > 0);
                // Its own VAT, what it is in its quote's currency, or its local equivalent (see PcrNotes.For).
                var note = rowTwoLines && shown ? PcrNotes.For(quote, conversionCurrency, ownVat, amount!.Value, conversion) : null;
                var hasList = shown && listAmount.HasValue && listAmount.Value > amount!.Value;

                var lineCount = 1 + (note?.Lines ?? 0) + (hasList ? 1 : 0);
                if (lineCount == 1)
                {
                    DrawMoneyLine(cellX, cellWidth, textY, currency, amount, isBold, fontSize, showZeroAsDash, parens: parens);
                    return;
                }

                const double lineHeight = 8.5;
                var y = rowTop - ((rowHeight - (lineHeight * lineCount)) / 2.0) - (lineHeight * 0.75);
                if (hasList)
                {
                    DrawMoneyLine(cellX, cellWidth, y, currency, listAmount, false, fontSize, false, strike: true);
                    y -= lineHeight;
                }
                DrawMoneyLine(cellX, cellWidth, y, currency, amount, isBold, fontSize, showZeroAsDash, parens: parens);
                if (note is { } n)
                {
                    // The "~ CUR" figure under the price, then its VAT on the line under that.
                    if (n.Label is not null)
                    {
                        y -= lineHeight;
                        DrawMoneyLine(cellX, cellWidth, y, n.Label, n.Amount, isBold, fontSize, false, parens: parens);
                    }
                    if (n.Tag is not null)
                        DrawText(n.Tag, cellX + 3, y - lineHeight, font: isBold ? "F2" : "F1", fontSize: fontSize, align: "left");
                }
            }

            void CloseCurrentPageTable()
            {
                if (currentPage != null && !double.IsNaN(currentPage.TableTopY) && !double.IsNaN(currentPage.TableBottomY))
                {
                    // The line between a vendor's own Qty and Unit Price columns (the "minor" divider
                    // inside one pair) only runs through the item rows - past that, a vendor's total
                    // spans its whole pair with nothing drawn through it. Every other line (pair
                    // boundaries, Historical, the outer edges) runs the full table height as before.
                    var minorDividerCols = new HashSet<int>();
                    for (int i = 0; i < supplierCount; i++) minorDividerCols.Add(VendorPriceColIdx(i));

                    var minorTop = double.IsNaN(currentPage.MinorDividerTopY) ? currentPage.TableTopY : currentPage.MinorDividerTopY;
                    var minorBottom = double.IsNaN(currentPage.ItemRowsBottomY) ? minorTop : currentPage.ItemRowsBottomY;

                    for (int i = 1; i < colX.Count; i++)
                    {
                        var isMinor = minorDividerCols.Contains(i);
                        var top = isMinor ? minorTop : currentPage.TableTopY;
                        var bottom = isMinor ? minorBottom : currentPage.TableBottomY;
                        if (bottom < top)
                        {
                            DrawLine(colX[i], bottom, colX[i], top, width: 0.5);
                        }
                    }
                }
            }

            // Vendor/Historical header wrap - measured against each column's real width, so the
            // header row only grows when a name genuinely needs a second line; everyone else's
            // single line still ends up centered once DrawCenteredBlock sees the taller row.
            // No "(Partial)" marker here - an unquoted item already prints "-" in that vendor's
            // own price cell, so flagging it again on the header would be redundant.
            const double vendorHeaderLineHeight = 9.0;
            var vendorHeaderLines = new List<List<string>>();
            // Past CurrencyInCellsSupplierLimit the money cells carry just the figure; the currency is
            // in each column's heading instead.
            string CellCur(string cur) => currencyInHeader ? string.Empty : cur;
            for (int i = 0; i < supplierCount; i++)
            {
                // Vendor name spans the whole pair (Qty + Unit Price), same as the merged header
                // cell the Excel version already draws. "Name (USD)" as on the Excel sheet, unless the
                // sub-heading already says "Price (USD)".
                var vendorName = string.IsNullOrWhiteSpace(selectedRfqs[i].Vendor) ? $"Supplier {i + 1}" : selectedRfqs[i].Vendor;
                var vendorHeading = currencyInHeader ? vendorName : $"{vendorName} ({CurrencyOf(selectedRfqs[i])})";
                vendorHeaderLines.Add(WrapText(vendorHeading, "F2", 7.5, VendorPairW(i) - 6, maxLines: fitVendors ? 3 : 2, splitLongWords: true));
            }
            var historicalHeaderLines = WrapText("Historical Price", "F2", 7.5, historicalWidth - 6, maxLines: 2);

            var maxHeaderLines = Math.Max(
                vendorHeaderLines.Select(l => l.Count).DefaultIfEmpty(1).Max(),
                historicalHeaderLines.Count);
            if (maxHeaderLines > 1)
            {
                tableHeaderRowH1 += (maxHeaderLines - 1) * vendorHeaderLineHeight;
            }

            // The first page's metadata block. Proportional to contentWidth (calibrated against A4's
            // 770pt content area) rather than the fixed 460/490pt this used to be - those were tuned for
            // A4 and, on a wider page (A3, Wide margins, ...), left the right-hand block anchored well
            // short of the table's right edge, reading as "shifted toward center".
            const double referenceContentWidth = 770.0;
            double metaLeftWidth = contentWidth * (460.0 / referenceContentWidth);
            double metaRightX = marginLeft + (contentWidth * (490.0 / referenceContentWidth));
            double metaRightWidth = (marginLeft + contentWidth) - metaRightX;

            // PR and RFQ numbers can be long lists (a consolidated PR; a dozen RFQs). They used to be
            // shrunk onto one line, stopping at 6.5 pt and then running off the right edge of the page.
            // Now they wrap onto up to three lines at full size, and the block grows to fit.
            const int MaxMetaLines = 3;
            var prNumberLines = WrapText($"PR Number : {FormatPrNumbers(pr)}", "F2", 8.5, metaLeftWidth, MaxMetaLines);
            var rfqNumberLines = WrapText($"RFQ Number : {FormatRfqNumbers(selectedRfqs)}", "F2", 8.5, metaRightWidth, MaxMetaLines);
            int numberRowLines = Math.Max(prNumberLines.Count, rfqNumberLines.Count);

            void StartNewPage(bool isFirstPage)
            {
                CloseCurrentPageTable();

                currentPage = new PdfPage();
                pages.Add(currentPage);
                int pageIdx = pages.Count;

                // Top-right corner page number placeholder
                DrawText($"##PAGE_{pageIdx}_PLACEHOLDER##", marginLeft + contentWidth - 120, pageHeight - 25, font: "F1", fontSize: 8.5, align: "right", width: 120);

                // Bottom center P.T.O. placeholder for continuation pages (bold subtle muted gray)
                DrawText($"##PTO_{pageIdx}_PLACEHOLDER##", marginLeft, 20, font: "F2", fontSize: 8, align: "center", width: contentWidth, colorHex: "888888");

                if (isFirstPage)
                {
                    curY = pageHeight - marginTop;

                    // Title
                    DrawText(title, marginLeft, curY, font: "F2", fontSize: 13, align: "center", width: contentWidth);
                    curY -= titleGap;

                    double rightColX = metaRightX;
                    double rightColWidth = metaRightWidth;

                    // Row 1: Date (Left) & Collective Number (Right)
                    DrawText($"Date : {dateStr}", marginLeft, curY, font: "F2", fontSize: 8.5);
                    DrawFittedText($"Collective Number : {collectiveNo}", rightColX, curY, font: "F2", baseFontSize: 8.5, align: "left", maxWidth: rightColWidth);
                    curY -= metaLineGap;

                    // Row 2: Requested By (Left) & Requested For (Right)
                    DrawText($"Requested By : {(string.IsNullOrWhiteSpace(pr.Requestor) ? "-" : pr.Requestor.Trim())}", marginLeft, curY, font: "F2", fontSize: 8.5);
                    var reqFor = string.IsNullOrWhiteSpace(pr.RequestedFor) ? "-" : pr.RequestedFor.Trim();
                    DrawFittedText($"Requested For : {reqFor}", rightColX, curY, font: "F2", baseFontSize: 8.5, align: "left", maxWidth: rightColWidth);
                    curY -= metaLineGap;

                    // Row 3: PR Number (Left) & RFQ Number (Right), each wrapped (see numberRowLines)
                    for (int line = 0; line < numberRowLines; line++)
                    {
                        if (line < prNumberLines.Count) DrawText(prNumberLines[line], marginLeft, curY, font: "F2", fontSize: 8.5);
                        if (line < rfqNumberLines.Count) DrawText(rfqNumberLines[line], rightColX, curY, font: "F2", fontSize: 8.5);
                        if (line < numberRowLines - 1) curY -= metaLineGap;
                    }
                    curY -= metaGapAfter;
                }
                else
                {
                    curY = pageHeight - (marginTop - 4);

                    // Running Header on continuation pages (ASCII hyphen to avoid font substitution)
                    var runningHeader = $"{title} - Requisition {pr.PrNo}";
                    DrawText(runningHeader, marginLeft, curY, font: "F2", fontSize: 9.5);
                    curY -= continuationHeaderGap;
                }

                // Table Header
                double rowH1 = tableHeaderRowH1;
                double rowH2 = tableHeaderRowH2;
                currentPage.TableTopY = curY;

                DrawRect(marginLeft, curY - rowH1 - rowH2, tableWidth, rowH1 + rowH2, lineWidth: 0.5, fillHex: "F2F4F7");

                // Every header cell is centered within its own row band via DrawCenteredBlock, whose
                // formula scales with rowH1/rowH2 - hand-placed baseline offsets tuned only for the
                // unshrunk row heights used to drift off-center once "Fit sheet to one page" shrank them.
                DrawCenteredBlock(new List<string> { "Sl No." }, colX[0], curY, rowH1, vendorHeaderLineHeight, "F2", 8, slNoWidth);
                DrawCenteredBlock(new List<string> { "Item Description" }, colX[1], curY, rowH1, vendorHeaderLineHeight, "F2", 8, descWidth);
                // Two lines at full header size instead of one line shrunk to fit - same size as
                // every other header on the sheet, just wrapped like a long vendor name already is.
                DrawCenteredBlock(new List<string> { "PR", "Quantity" }, colX[2], curY, rowH1, vendorHeaderLineHeight, "F2", 8, qtyWidth);

                for (int i = 0; i < supplierCount; i++)
                {
                    // Vendor name centered across the pair's full width, no divider drawn through it -
                    // reads the same as Excel's merged header cell.
                    DrawCenteredBlock(vendorHeaderLines[i], colX[VendorQtyColIdx(i)], curY, rowH1, vendorHeaderLineHeight, "F2", 7.5, VendorPairW(i));
                    DrawCenteredBlock(new List<string> { "Qty" }, colX[VendorQtyColIdx(i)], curY - rowH1, rowH2, vendorHeaderLineHeight, "F2", 7, vendorQtyW[i]);
                    DrawCenteredBlock(new List<string> { currencyInHeader ? $"Price ({CurrencyOf(selectedRfqs[i])})" : "Unit Price" }, colX[VendorPriceColIdx(i)], curY - rowH1, rowH2, vendorHeaderLineHeight, "F2", 7, vendorPriceW[i]);
                }

                DrawCenteredBlock(historicalHeaderLines, colX[HistoricalColIdx()], curY, rowH1, vendorHeaderLineHeight, "F2", 7.5, historicalWidth);
                // Never "Price (CUR)" here, even when currencyInHeader collapses every vendor
                // column that way - this figure's own currency can differ row to row, so it always
                // prints in the cell itself (see DrawMoneyCell above) instead of being claimed once
                // for the whole column.
                DrawCenteredBlock(new List<string> { "Unit Price" }, colX[HistoricalColIdx()], curY - rowH1, rowH2, vendorHeaderLineHeight, "F2", 7, historicalWidth);

                DrawLine(colX[3], curY - rowH1, marginLeft + tableWidth, curY - rowH1, width: 0.5);

                // The Qty|Unit Price divider starts under the merged vendor-name row, so the name
                // stays uncut - the sub-header cells below it are real separate cells and do get it.
                currentPage.MinorDividerTopY = curY - rowH1;
                // Sub-header row alone to start with - a page whose item rows never arrive (an
                // all-summary continuation page) still divides its own Qty|Unit Price headings.
                currentPage.ItemRowsBottomY = curY - rowH1 - rowH2;

                curY -= (rowH1 + rowH2);
            }

            // Start Page 1
            StartNewPage(isFirstPage: true);

            var defaultCur = defaultCurrency;

            // RENDER LINE ITEMS (prItems fetched earlier, alongside the description-column sizing)
            int itemIndex = 1;

            // Per-item description wrap - measured against the actual description column width, so
            // only a row whose own item name genuinely needs more lines grows; every other row
            // keeps its normal single-line height. A name pasted from one Excel cell can carry its
            // own hard line breaks (HardLines); each of those is then soft-wrapped to the column.
            const double itemDescLineHeight = 9.0;

            // No fixed cap: a name prints in full, the row growing to fit. The only limit is what one
            // page can physically hold - a row is never split across pages, so one taller than a
            // continuation page's table area (less a line of slack for a struck or converted price)
            // would run off the bottom. Past that, and only then, the name ends in " ..".
            int maxItemNameLines = Math.Max(8, (int)Math.Floor(
                (pageHeight - marginTop + 4 - continuationHeaderGap - tableHeaderRowH1 - tableHeaderRowH2
                    - bottomLimit - 10 - itemRowH - 17) / itemDescLineHeight) + 1);

            List<string> WrapItemName(string? name)
            {
                var outLines = new List<string>();
                foreach (var hard in HardLines(name, int.MaxValue))
                {
                    if (hard.Length == 0) { outLines.Add(string.Empty); continue; }
                    // Non-truncating: a run with no break point (a long part number) is split across
                    // lines at the column width instead of being cut off.
                    outLines.AddRange(WrapText(hard, "F1", 7.5, descWidth - 8, int.MaxValue, truncate: false));
                    if (outLines.Count > maxItemNameLines) break;
                }
                if (outLines.Count == 0) outLines.Add(string.Empty);
                if (outLines.Count > maxItemNameLines)
                {
                    outLines = outLines.Take(maxItemNameLines).ToList();
                    var last = outLines[^1];
                    while (last.Length > 0 && MeasureTextWidth(last + " ..", "F1", 7.5) > descWidth - 8) last = last[..^1];
                    outLines[^1] = last.TrimEnd() + " ..";
                }
                return outLines;
            }

            var itemDescLines = prItems
                .Select(item => WrapItemName(item.ItemName))
                .ToList();
            // How many note lines the row's tallest cell adds: 0, 1 or 2 (its VAT, then "~ CUR").
            int ItemRowNoteLines(int itemPos)
            {
                var lines = 0;
                var item = prItems[itemPos];
                var currencies = new List<string?>();
                for (int i = 0; i < supplierCount; i++)
                {
                    var rfq = selectedRfqs[i];
                    var rfqItem = matchedRfqItems[itemPos, i];
                    if (rfqItem?.QuotedUnitPrice is > 0)
                    {
                        // Its own currency or VAT, or its local equivalent: see PcrNotes.For.
                        var net = Math.Max(0m, rfqItem.QuotedUnitPrice.Value - (rfqItem.Discount ?? 0m));
                        if (net > 0m && PcrNotes.For(rfq, LineCurrencyOf(rfqItem, rfq), rfqItem.VatType, net, conversion) is { } note)
                            lines = Math.Max(lines, note.Lines);
                    }
                    else if (rfq.BaseAmount > 0 && prItems.Count == 1)
                        currencies.Add(CurrencyOf(rfq));
                    if (rfqItem?.LastPrice is > 0)
                        currencies.Add(string.IsNullOrWhiteSpace(rfqItem.LastPriceCurrency) ? HistoricalFallbackCurrency : rfqItem.LastPriceCurrency);
                }

                if (item.EstimatedUnitPrice is > 0)
                    currencies.Add(string.IsNullOrWhiteSpace(item.EstimatedCurrency) ? HistoricalFallbackCurrency : item.EstimatedCurrency);

                return Math.Max(lines, PcrCurrencyConversion.RowNeedsTwoLines(conversion, currencies) ? 1 : 0);
            }

            var itemRowNoteLines = Enumerable.Range(0, prItems.Count)
                .Select(ItemRowNoteLines)
                .ToList();
            const double conversionLineHeight = 8.5;
            // A row grows by one line when any vendor's price on it has a discount struck above it.
            var itemRowHasDiscount = Enumerable.Range(0, prItems.Count)
                .Select(p => Enumerable.Range(0, supplierCount).Any(i => matchedRfqItems[p, i]?.HasLineDiscount == true))
                .ToList();
            var itemRowHeights = itemDescLines
                .Select((lines, index) => itemRowH + Math.Max(0, lines.Count - 1) * itemDescLineHeight
                    + itemRowNoteLines[index] * conversionLineHeight
                    + (itemRowHasDiscount[index] ? conversionLineHeight : 0))
                .ToList();

            // Remarks are free text and can run long - wrap over the full content width with no
            // truncation, and let the real line count feed the footer budget below so the block
            // either scales or paginates rather than clipping at the page edge.
            double remarksLineH = 11.0;
            var remarksBody = string.IsNullOrWhiteSpace(remarks) ? "None" : remarks.Trim();
            // Preserve the user's own line breaks (paragraphs, manual newlines) before soft-wrapping
            // each of them to contentWidth - otherwise \n is just whitespace to the wrapper and the
            // whole remarks blob gets reflowed into one continuous paragraph.
            var remarksHardLines = HardLines(remarksBody, int.MaxValue);
            var remarksLines = new List<string>();
            remarksLines.AddRange(WrapText($"Remarks : {remarksHardLines[0]}", "F2", 8.5, contentWidth, int.MaxValue, truncate: false));
            foreach (var hard in remarksHardLines.Skip(1))
                remarksLines.AddRange(WrapText(hard, "F2", 8.5, contentWidth, int.MaxValue, truncate: false));
            double remarksBlockH = remarksLines.Count * remarksLineH;

            // The text summary rows (payment terms, warranty...) wrap inside each vendor's column pair
            // - never shrunk, never cut - so the more vendors share the page the taller they grow.
            // Each row is as tall as its busiest vendor; the extra lines feed the footer budget.
            List<string> SummaryTextLines(string text, int vendor) =>
                HardLines(text, int.MaxValue)
                    .SelectMany(hard => WrapText(hard, "F1", 7.5, VendorPairW(vendor) - 6, int.MaxValue, truncate: false))
                    .ToList();
            string Dash(string? s) => string.IsNullOrWhiteSpace(s) ? "-" : s;
            var summaryTextSelectors = new Func<RequestForQuotation, string>[]
            {
                rf => Dash(rf.PaymentTerms), rf => Dash(rf.Incoterms), rf => Dash(rf.DeliveryLeadTime),
                rf => Dash(rf.Warranty), rf => Dash(rf.TechnicalApproval),
            };
            int SummaryTextRowLines(Func<RequestForQuotation, string> valFunc) =>
                Enumerable.Range(0, supplierCount).Select(i => SummaryTextLines(valFunc(selectedRfqs[i]), i).Count).DefaultIfEmpty(1).Max();
            // The rows only a quote in several currencies or VAT types brings: the reverse charge, what it is
            // paid in, and the rates it used (one a line).
            var showRcRow = PcrNotes.ShowsRcRow(selectedRfqs);
            var showPayRow = selectedRfqs.Any(rf => PcrNotes.PayText(rf) is not null);
            var showRateRow = selectedRfqs.Any(rf => PcrNotes.RatesText(rf) is not null);
            if (showPayRow) summaryTextSelectors = summaryTextSelectors.Append(rf => PcrNotes.PayText(rf) ?? "-").ToArray();
            if (showRateRow) summaryTextSelectors = summaryTextSelectors.Append(rf => PcrNotes.RatesText(rf) ?? "-").ToArray();
            var extraSummaryRows = (showRcRow ? 1 : 0) + (showPayRow ? 1 : 0) + (showRateRow ? 1 : 0);
            // A charge in its own currency or VAT prints its note lines under it (its VAT, then "~ CUR"): each
            // charge row grows by its tallest cell's.
            var chargeNoteLines = new (Func<RequestForQuotation, decimal?> Amount, Func<RequestForQuotation, (string? Cur, string? Vat)> Own)[]
            {
                (rf => rf.Discount, rf => (rf.DiscountCurrency, rf.DiscountVatType)),
                (rf => rf.Freight, rf => (rf.FreightCurrency, rf.FreightVatType)),
                (rf => rf.OtherCharges, rf => (rf.OtherChargesCurrency, rf.OtherChargesVatType)),
            }.Select(c => selectedRfqs.Select(rf => c.Amount(rf) is decimal a && a > 0m
                    && PcrNotes.For(rf, string.IsNullOrWhiteSpace(c.Own(rf).Cur) ? CurrencyOf(rf) : c.Own(rf).Cur, c.Own(rf).Vat, a, conversion) is { } n
                    ? n.Lines : 0).DefaultIfEmpty(0).Max())
             .ToList();
            var chargeNoteRows = chargeNoteLines.Sum() + (showRcRow ? 1 : 0);
            double summaryTextExtra = summaryTextSelectors.Sum(sel => (SummaryTextRowLines(sel) - 1) * vendorHeaderLineHeight);

            const int summaryRowsCount = 12;
            // "Taxable Amount" - what VAT is charged on - only earns a row when freight or other
            // charges make it differ from the discounted total above it; otherwise the sheet is
            // exactly as long as it always was.
            var showTaxableRow = selectedRfqs.Any(rfq => rfq.HasFreight || rfq.HasOtherCharges);
            // Money rows that can carry a local-currency line: the original 6, the VAT row (now an
            // amount too), and the taxable row when present. The original budget was 7.
            var summaryConversionExtra = conversion.ShowLocalEquivalent
                && selectedRfqs.Any(rfq => conversion.HasConversion(CurrencyOf(rfq)))
                ? (8 + (showTaxableRow ? 1 : 0)) * conversionLineHeight
                : 0;
            if (summaryConversionExtra == 0) summaryConversionExtra = chargeNoteRows * conversionLineHeight;
            else summaryConversionExtra += ((showRcRow ? 1 : 0) + chargeNoteLines.Sum(l => Math.Max(0, l - 1))) * conversionLineHeight;
            double footerBlockNeeded = ((summaryRowsCount + extraSummaryRows + (showTaxableRow ? 1 : 0)) * summaryRowH) + summaryConversionExtra + summaryTextExtra + afterTableGap + remarksBlockH + remarksGap
                + (options.IncludeSignatureBoxes ? signatureBoxHeight : 0);

            // "Fit sheet to one page": work out how much the WHOLE natural-size page needs to shrink to
            // land on one page, then apply that as a single uniform PDF transform at the end - the same
            // "shrink the whole sheet" effect as a photocopier or Word/Acrobat's own Fit-to-Page. Every
            // element (rows, headers, signature boxes) scales together by construction, so nothing needs
            // its own centering math re-solved at a smaller size.
            bool useAutoScale = false;
            double autoScale = 1.0;
            if (fitToOnePage && prItems.Count > 0)
            {
                double headerBlockHeight = titleGap + ((2 + numberRowLines - 1) * metaLineGap) + metaGapAfter + tableHeaderRowH1 + tableHeaderRowH2;
                double neededHeight = headerBlockHeight + itemRowHeights.Sum() + footerBlockNeeded;
                double availableForOnePage = pageHeight - marginTop - bottomLimit;

                if (neededHeight > availableForOnePage)
                {
                    var candidate = availableForOnePage / neededHeight;
                    // Below this the text stops being worth reading - a sheet this long paginates
                    // instead, exactly like it did before shrink-to-fit existed.
                    if (candidate >= 0.4)
                    {
                        autoScale = candidate;
                        useAutoScale = true;
                    }
                }
            }

            if (prItems.Count == 0)
            {
                var fallbackDescLines = WrapItemName(pr.Description);
                var fallbackNeedsConversion = PcrCurrencyConversion.RowNeedsTwoLines(
                    conversion,
                    selectedRfqs.Select(rf => rf.BaseAmount > 0 || rf.QuoteAmount > 0 ? CurrencyOf(rf) : null));
                double rowH = Math.Max(18, 18 + (fallbackDescLines.Count - 1) * itemDescLineHeight
                    + (fallbackNeedsConversion ? conversionLineHeight : 0));
                DrawRect(marginLeft, curY - rowH, tableWidth, rowH, lineWidth: 0.5);
                double fbCenterY = curY - ((rowH - itemDescLineHeight) / 2.0) - (itemDescLineHeight * 0.75);
                DrawText("1", colX[0], fbCenterY, font: "F1", fontSize: 8, align: "center", width: slNoWidth);
                DrawCenteredBlock(fallbackDescLines, colX[1] + 4, curY, rowH, itemDescLineHeight, "F1", 8, descWidth - 4, align: "left");
                DrawText(pr.ItemsCount.ToString(), colX[2], fbCenterY, font: "F1", fontSize: 8, align: "center", width: qtyWidth);

                for (int i = 0; i < supplierCount; i++)
                {
                    var rfq = selectedRfqs[i];
                    var cur = string.IsNullOrWhiteSpace(rfq.Currency) ? "AED" : rfq.Currency.Trim();
                    var amt = rfq.BaseAmount > 0 ? rfq.BaseAmount : (rfq.QuoteAmount ?? 0m);
                    // No PrItem row exists in this fallback, so there's no matched RfqItem to read a
                    // quantity from.
                    DrawText("-", colX[VendorQtyColIdx(i)], fbCenterY, font: "F1", fontSize: 8, align: "center", width: vendorQtyW[i]);
                    DrawMoneyCell(colX[VendorPriceColIdx(i)], vendorPriceW[i], fbCenterY, CellCur(cur), amt, fontSize: 8,
                        rowTwoLines: fallbackNeedsConversion, rowTop: curY, rowHeight: rowH, sourceCurrency: cur, quote: rfq);
                }
                DrawMoneyCell(colX[HistoricalColIdx()], historicalWidth, fbCenterY, CellCur(defaultCur), 0.00m, fontSize: 8);
                curY -= rowH;
            }
            else
            {
                for (int itemPos = 0; itemPos < prItems.Count; itemPos++)
                {
                    var item = prItems[itemPos];
                    double rowH = itemRowHeights[itemPos];

                    // Check if current row exceeds printable space - skipped under auto-scale, which
                    // guarantees everything fits on the one page already started.
                    if (!useAutoScale && curY - rowH < bottomLimit + 10)
                    {
                        // This page's item rows run all the way to its table bottom - record it
                        // before the page closes, or its Qty|Unit Price divider never gets drawn.
                        currentPage.TableBottomY = curY;
                        currentPage.ItemRowsBottomY = curY;
                        StartNewPage(isFirstPage: false);
                    }

                    DrawRect(marginLeft, curY - rowH, tableWidth, rowH, lineWidth: 0.5);

                    // Same single-line vertical center DrawCenteredBlock computes for a 1-line
                    // block - shared here so the price cells line up with a wrapped 2-line
                    // description instead of sitting fixed near the top of a taller row.
                    double singleLineCenterY = curY - ((rowH - itemDescLineHeight) / 2.0) - (itemDescLineHeight * 0.75);

                    DrawCenteredBlock(new List<string> { itemIndex.ToString() }, colX[0], curY, rowH, itemDescLineHeight, "F1", 8, slNoWidth);
                    DrawCenteredBlock(itemDescLines[itemPos], colX[1] + 4, curY, rowH, itemDescLineHeight, "F1", 7.5, descWidth - 4, align: "left");

                    var qtyStr = $"{item.Quantity.ToString("G29", CultureInfo.InvariantCulture)} {item.Unit}";
                    DrawFittedText(qtyStr, colX[2] + 3, singleLineCenterY, font: "F1", baseFontSize: 7.5, align: "center", maxWidth: qtyWidth - 6, minFontSize: 5.0);

                    decimal rowLastPrice = item.EstimatedUnitPrice ?? 0m;
                    string? rowLastPriceCurrency = item.EstimatedCurrency;
                    bool rowLastPriceFromQuote = false;

                    for (int i = 0; i < supplierCount; i++)
                    {
                        var rfq = selectedRfqs[i];
                        var cur = string.IsNullOrWhiteSpace(rfq.Currency) ? "AED" : rfq.Currency.Trim();
                        // Matched once up front, for the width pass and this loop both.
                        var rfqItem = matchedRfqItems[itemPos, i];
                        if (rfqItem?.QuotedUnitPrice != null && rfqItem.QuotedUnitPrice.Value > 0)
                        {
                            // Net of per-unit discount so qty x price reconciles with the totals.
                            var netUnitPrice = Math.Max(0m, rfqItem.QuotedUnitPrice.Value - (rfqItem.Discount ?? 0m));
                            // The vendor's OWN quoted quantity - independently editable per RfqItem,
                            // not necessarily the PR Quantity column two cells to the left - in its
                            // own real column now, not stacked into the price cell.
                            DrawFittedText(rfqItem.FormattedQuantity, colX[VendorQtyColIdx(i)] + 3, singleLineCenterY, font: "F1", baseFontSize: 7, align: "center", maxWidth: vendorQtyW[i] - 6, minFontSize: 5.0);
                            var lineCur = LineCurrencyOf(rfqItem, rfq);
                            var cellCur = string.Equals(lineCur, cur, StringComparison.OrdinalIgnoreCase) ? CellCur(cur) : lineCur;
                            DrawMoneyCell(colX[VendorPriceColIdx(i)], vendorPriceW[i], singleLineCenterY, cellCur, netUnitPrice,
                                fontSize: 7.5, showZeroAsDash: true, rowTwoLines: itemRowNoteLines[itemPos] > 0,
                                rowTop: curY, rowHeight: rowH, sourceCurrency: lineCur,
                                listAmount: rfqItem.HasLineDiscount ? rfqItem.QuotedUnitPrice : null, quote: rfq, ownVat: rfqItem.VatType);
                        }
                        else
                        {
                            DrawText("-", colX[VendorQtyColIdx(i)], singleLineCenterY, font: "F1", fontSize: 8, align: "center", width: vendorQtyW[i]);

                            // What the vendor said instead of a price ("Regret") where they said
                            // anything; the dash otherwise. Never a number, so no total changes.
                            if (rfqItem is { HasPriceNote: true })
                            {
                                DrawFittedText(rfqItem.PriceNote.Trim(), colX[VendorPriceColIdx(i)] + 3, singleLineCenterY,
                                    font: "F1", baseFontSize: 7, align: "center", maxWidth: vendorPriceW[i] - 6, minFontSize: 5.0);
                            }
                            else
                            {
                                DrawText("-", colX[VendorPriceColIdx(i)], singleLineCenterY, font: "F1", fontSize: 8, align: "center", width: vendorPriceW[i]);
                            }
                        }

                        // First supplier in fixed order wins; last-wins made the printed
                        // historical baseline depend on supplier position.
                        if (!rowLastPriceFromQuote && rfqItem?.LastPrice != null && rfqItem.LastPrice.Value > 0)
                        {
                            rowLastPrice = rfqItem.LastPrice.Value;
                            rowLastPriceCurrency = rfqItem.LastPriceCurrency;
                            rowLastPriceFromQuote = true;
                        }
                    }

                    if (rowLastPrice > 0)
                    {
                        // Always carries its own currency in the cell, never the column heading -
                        // unlike a vendor's quote, this figure's currency can differ row to row (the
                        // PR's estimate or a past purchase, not this RFQ's own quote currency).
                        var rowCur = string.IsNullOrWhiteSpace(rowLastPriceCurrency) ? HistoricalFallbackCurrency : rowLastPriceCurrency;
                        DrawMoneyCell(colX[HistoricalColIdx()], historicalWidth, singleLineCenterY, rowCur, rowLastPrice,
                            fontSize: 7.5, showZeroAsDash: true, rowTwoLines: itemRowNoteLines[itemPos] > 0,
                            rowTop: curY, rowHeight: rowH);
                    }
                    else
                    {
                        DrawText("-", colX[HistoricalColIdx()], singleLineCenterY, font: "F1", fontSize: 8, align: "center", width: historicalWidth);
                    }

                    curY -= rowH;
                    itemIndex++;
                }
            }

            // Marks where the item-rows portion of the table ends on this page - the Qty/Unit Price
            // divider inside each vendor's pair stops here; see CloseCurrentPageTable.
            currentPage.ItemRowsBottomY = curY;

            // CHECK SPACE FOR SUMMARY ROWS + REMARKS + SIGNATURE BOXES (footerBlockNeeded computed
            // above, alongside the auto-scale decision that already accounts for it)
            if (!useAutoScale && curY - footerBlockNeeded < bottomLimit)
            {
                currentPage.TableBottomY = curY;
                StartNewPage(isFirstPage: false);
            }

            // SUMMARY & FINANCIAL TERMS ROWS
            // Historical Price prints nothing at all from here down - it's a per-item reference
            // price, not a real quote carried through the same discount/VAT/total math as an actual
            // vendor, so neither helper takes a value for it any more.
            // Vertically centers the row's single line of text within rowH - scales with shrink,
            // unlike a hand-placed "curY - 9.5" baseline that only ever fit the unshrunk row height.
            double SummaryTextY(double rowH) => curY - ((rowH - vendorHeaderLineHeight) / 2.0) - (vendorHeaderLineHeight * 0.75);

            // chargeOf: a charge's own currency and VAT; the row then prints each in its own currency.
            void DrawSummaryMoneyRow(string label, Func<RequestForQuotation, (decimal? amount, bool showZeroAsDash)> valFunc, bool isBold = false,
                Func<RequestForQuotation, (string? Currency, string? Vat)>? chargeOf = null, bool parens = false)
            {
                var values = selectedRfqs.Select(valFunc).ToList();
                (string Cur, string? Vat) Own(int i)
                {
                    var q = CurrencyOf(selectedRfqs[i]);
                    if (chargeOf is null) return (q, null);
                    var (c, v) = chargeOf(selectedRfqs[i]);
                    return (string.IsNullOrWhiteSpace(c) ? q : QuoteMath.Cur(c), v);
                }
                var noteLines = Enumerable.Range(0, supplierCount).Select(i => values[i].amount is { } a
                    && PcrNotes.For(selectedRfqs[i], Own(i).Cur, Own(i).Vat, a, conversion) is { } n
                    && (n.Label is not null || !values[i].showZeroAsDash || a > 0) ? n.Lines : 0).DefaultIfEmpty(0).Max();
                var rowTwoLines = noteLines > 0;
                double rowH = summaryRowH + noteLines * conversionLineHeight;
                DrawRect(marginLeft, curY - rowH, tableWidth, rowH, lineWidth: 0.5);
                var textY = SummaryTextY(rowH);

                DrawText(label, colX[1] + 4, textY, font: isBold ? "F2" : "F1", fontSize: 7.5);

                for (int i = 0; i < supplierCount; i++)
                {
                    var rfq = selectedRfqs[i];
                    var cur = string.IsNullOrWhiteSpace(rfq.Currency) ? "AED" : rfq.Currency.Trim();
                    var (amt, showDash) = values[i];
                    var (ownCur, ownVat) = Own(i);
                    var printed = string.Equals(ownCur, cur, StringComparison.OrdinalIgnoreCase) ? CellCur(cur) : ownCur;
                    // Spans the vendor's whole Qty+Price pair - no divider drawn through this band
                    // (see CloseCurrentPageTable), so the total reads as one merged figure.
                    DrawMoneyCell(colX[VendorQtyColIdx(i)], VendorPairW(i), textY, printed, amt,
                        isBold: isBold, fontSize: 7.5, showZeroAsDash: showDash,
                        rowTwoLines: rowTwoLines, rowTop: curY, rowHeight: rowH, sourceCurrency: ownCur,
                        parens: parens, quote: rfq, ownVat: ownVat);
                }

                curY -= rowH;
            }

            void DrawSummaryTextRow(string label, Func<RequestForQuotation, string> valFunc, bool isBold = false)
            {
                var cellLines = Enumerable.Range(0, supplierCount).Select(i => SummaryTextLines(valFunc(selectedRfqs[i]), i)).ToList();
                double rowH = summaryRowH + (cellLines.Select(l => l.Count).DefaultIfEmpty(1).Max() - 1) * vendorHeaderLineHeight;
                DrawRect(marginLeft, curY - rowH, tableWidth, rowH, lineWidth: 0.5);
                var textY = SummaryTextY(rowH);

                DrawText(label, colX[1] + 4, textY, font: isBold ? "F2" : "F1", fontSize: 7.5);

                for (int i = 0; i < supplierCount; i++)
                    DrawCenteredBlock(cellLines[i], colX[VendorQtyColIdx(i)] + 3, curY, rowH, vendorHeaderLineHeight, isBold ? "F2" : "F1", 7.5, VendorPairW(i) - 6);

                curY -= rowH;
            }

            // VAT: a vendor charging VAT shows the rate on the left and the amount on the right, in
            // one cell and one row. Anything else ("RC", "V0", no VAT, no quote yet) keeps the
            // plain text it always printed.
            void DrawVatRow()
            {
                // 5%: the VAT charged. RC: the VAT reported, in brackets (see ReverseChargeVatAmount).
                // With the reverse charge on its own row, this row is the VAT charged only.
                decimal VatShown(RequestForQuotation rf) =>
                    rf.EffectiveVatAmount > 0 || showRcRow ? rf.EffectiveVatAmount : rf.ReverseChargeVatAmount;
                bool ShowsAmount(RequestForQuotation rf) =>
                    (rf.IsQuoteReceived || rf.PricedItemsCount > 0) && VatShown(rf) > 0;

                var rowTwoLines = selectedRfqs.Any(rf => ShowsAmount(rf) && PcrNotes.For(rf, CurrencyOf(rf), null, VatShown(rf), conversion) is not null);
                double rowH = summaryRowH + (rowTwoLines ? conversionLineHeight : 0);
                DrawRect(marginLeft, curY - rowH, tableWidth, rowH, lineWidth: 0.5);
                var textY = SummaryTextY(rowH);

                DrawText("VAT", colX[1] + 4, textY, font: "F1", fontSize: 7.5);

                for (int i = 0; i < supplierCount; i++)
                {
                    var rf = selectedRfqs[i];
                    if (ShowsAmount(rf))
                    {
                        DrawMoneyCell(colX[VendorQtyColIdx(i)], VendorPairW(i), textY, VatLabelOf(rf), VatShown(rf),
                            fontSize: 7.5, rowTwoLines: rowTwoLines, rowTop: curY, rowHeight: rowH, sourceCurrency: CurrencyOf(rf),
                            parens: rf.EffectiveVatAmount <= 0, quote: rf);
                    }
                    else if (string.IsNullOrWhiteSpace(rf.VatType))
                    {
                        DrawFittedText("-", colX[VendorQtyColIdx(i)] + 3, textY, font: "F1", baseFontSize: 7.5, align: "center", maxWidth: VendorPairW(i) - 6, minFontSize: 5.0);
                    }
                    else
                    {
                        // The type on the left and a dash where the amount would be, so the column of
                        // rates stays straight down the sheet whether or not a vendor has an amount.
                        DrawText(VatLabelOf(rf), colX[VendorQtyColIdx(i)] + 3, textY, font: "F1", fontSize: 7.5, align: "left");
                        DrawText("-", colX[VendorQtyColIdx(i)], textY, font: "F1", fontSize: 7.5, align: "right", width: VendorPairW(i));
                    }
                }

                curY -= rowH;
            }

            // Unquoted vendors print "-" instead of a 0.00 that reads as a zero quote. Gated on
            // quote PRESENCE (null for no quote) with showZeroAsDash off, so a genuine zero or
            // negative figure from a quoted vendor still prints — matching the Excel exporter.
            static bool HasQuote(RequestForQuotation rf) => rf.IsQuoteReceived || rf.PricedItemsCount > 0;

            // Plain, not bold: it is only the items total, and the bold rows below are the ones that matter.
            DrawSummaryMoneyRow("Total Price Excl. VAT",
                rf => (HasQuote(rf) ? (rf.BaseAmount > 0 ? rf.BaseAmount : (rf.QuoteAmount ?? 0m)) : (decimal?)null, false));

            // Discount, freight and other charges print in their own currency and VAT, with what they are in
            // the quote's currency under them; the rows that add them up use that.
            DrawSummaryMoneyRow("Discount",
                rf => (rf.Discount, true), chargeOf: rf => (rf.DiscountCurrency, rf.DiscountVatType));

            // Unclamped — the model clamps only the final NetTaxable; the early clamp made the
            // printed breakdown fail arithmetic checks in the discount-exceeds-base edge case.
            DrawSummaryMoneyRow("Total Price Excl. VAT After Discount",
                rf => (HasQuote(rf)
                    ? ((rf.BaseAmount > 0 ? rf.BaseAmount : (rf.QuoteAmount ?? 0m)) - PcrNotes.InQuote(rf, rf.Discount, rf.DiscountCurrency))
                    : (decimal?)null, false),
                isBold: true);

            DrawSummaryMoneyRow("Freight/Shipping Charges",
                rf => (rf.Freight, true), chargeOf: rf => (rf.FreightCurrency, rf.FreightVatType));

            DrawSummaryMoneyRow("Other Charges",
                rf => (rf.OtherCharges, true), chargeOf: rf => (rf.OtherChargesCurrency, rf.OtherChargesVatType));

            // Discounted total + freight + other charges: the figure VAT is worked out on.
            if (showTaxableRow)
                DrawSummaryMoneyRow("Taxable Amount",
                    rf => (HasQuote(rf) ? rf.NetTaxableAmount : (decimal?)null, false),
                    isBold: true);

            DrawVatRow();

            // Reported, not paid: in brackets, and only when a quote has it beside other VAT.
            if (showRcRow)
                DrawSummaryMoneyRow("Reverse Charge VAT",
                    rf => (HasQuote(rf) && rf.ReverseChargeVatAmount > 0 ? rf.ReverseChargeVatAmount : (decimal?)null, false), parens: true);

            DrawSummaryMoneyRow("Total Price Incl. VAT",
                rf => (HasQuote(rf) ? rf.TotalLandedCost : (decimal?)null, false),
                isBold: true);

            if (showPayRow)
                DrawSummaryTextRow("Payable in", rf => PcrNotes.PayText(rf) ?? "-");

            if (showRateRow)
                DrawSummaryTextRow("Exchange Rate", rf => PcrNotes.RatesText(rf) ?? "-");

            DrawSummaryTextRow("Payment Terms",
                rf => (string.IsNullOrWhiteSpace(rf.PaymentTerms) ? "-" : rf.PaymentTerms));

            DrawSummaryTextRow("Delivery Terms",
                rf => (string.IsNullOrWhiteSpace(rf.Incoterms) ? "-" : rf.Incoterms));

            DrawSummaryTextRow("Lead Time (Days)",
                rf => (string.IsNullOrWhiteSpace(rf.DeliveryLeadTime) ? "-" : rf.DeliveryLeadTime));

            DrawSummaryTextRow("Warranty",
                rf => (string.IsNullOrWhiteSpace(rf.Warranty) ? "-" : rf.Warranty));

            // Blank means "not recorded" — substituting "Approved" fabricated approval status.
            DrawSummaryTextRow("Technical Approval",
                rf => (string.IsNullOrWhiteSpace(rf.TechnicalApproval) ? "-" : rf.TechnicalApproval));

            currentPage.TableBottomY = curY;
            CloseCurrentPageTable();

            curY -= afterTableGap;

            // REMARKS SECTION — wrapped over the full width (computed above). Each line drops to the
            // next; if it runs past the page under pagination it continues on a fresh page.
            foreach (var remarksLine in remarksLines)
            {
                if (!useAutoScale && curY - remarksLineH < bottomLimit)
                {
                    currentPage.TableBottomY = curY;
                    StartNewPage(isFirstPage: false);
                }
                DrawText(remarksLine, marginLeft, curY, font: "F2", fontSize: 8.5);
                curY -= remarksLineH;
            }
            curY -= (remarksGap - remarksLineH);

            // BOTTOM SIGNATURE / APPROVER BOXES — omitted entirely when the export is a quick
            // internal proof that isn't going for wet-ink signoff yet.
            if (options.IncludeSignatureBoxes)
            {
                // A long remark can end near the page bottom; keep the box row whole on the next page.
                if (!useAutoScale && curY - signatureBoxHeight - 6 < bottomLimit)
                {
                    currentPage.TableBottomY = curY;
                    StartNewPage(isFirstPage: false);
                }

                var approverRoles = new List<string> { "Buyer" };
                if (pcr.Approvals != null && pcr.Approvals.Count > 0)
                {
                    foreach (var app in pcr.Approvals)
                    {
                        var roleName = app.RoleDisplayName;
                        if (!approverRoles.Contains(roleName, StringComparer.OrdinalIgnoreCase))
                        {
                            approverRoles.Add(roleName);
                        }
                    }
                }
                else
                {
                    approverRoles.Add("Procurement Manager");
                    approverRoles.Add("Finance Controller");
                    approverRoles.Add("CFO");
                    approverRoles.Add("CEO");
                }

                int boxCount = approverRoles.Count;
                double boxGap = 10;
                double totalBoxWidth = contentWidth - ((boxCount - 1) * boxGap);
                double boxWidth = totalBoxWidth / boxCount;
                double boxHeight = signatureBoxHeight;
                double boxTitleH = 17;

                for (int b = 0; b < boxCount; b++)
                {
                    double bx = marginLeft + (b * (boxWidth + boxGap));
                    double by = curY - boxHeight;

                    DrawRect(bx, by, boxWidth, boxHeight, lineWidth: 0.8, fillHex: "FFFFFF");
                    DrawRect(bx, by + boxHeight - boxTitleH, boxWidth, boxTitleH, lineWidth: 0.5, fillHex: "F2F4F7");
                    DrawText(approverRoles[b], bx, by + boxHeight - 12, font: "F2", fontSize: 8, align: "center", width: boxWidth);
                }
            }

            // Apply the auto-scale computed before the item loop: a uniform PDF transform ahead of
            // every drawing operator on this (guaranteed single) page, so everything drawn afterward
            // renders smaller and stays anchored to the top-left content corner instead of spilling
            // past the bottom margin.
            if (useAutoScale)
            {
                double topY = pageHeight - marginTop;
                double tx = marginLeft * (1 - autoScale);
                double ty = topY * (1 - autoScale);
                pages[0].Stream.Insert(0, $"{autoScale:F4} 0 0 {autoScale:F4} {tx:F2} {ty:F2} cm\n");
            }

            // The horizontal fit. Inserted after the fit-to-one-page transform above, so it ends up
            // FIRST in the stream: that one is expressed in the virtual page's coordinates, so it has
            // to be applied inside this scale, not outside it.
            if (pageScale < 1.0)
            {
                foreach (var page in pages)
                    page.Stream.Insert(0, $"{pageScale.ToString("F4", CultureInfo.InvariantCulture)} 0 0 {pageScale.ToString("F4", CultureInfo.InvariantCulture)} 0 0 cm\n");
            }

            // MULTI-PAGE PDF BINARY COMPILATION
            // Labels ("Page N of M", P.T.O.) come from the laid-out document; which pages are written
            // out is a separate, later decision (PagesToEmit), so a subset keeps its original numbering.
            int laidOutPages = pages.Count;
            var emit = options.PagesToEmit is { Count: > 0 }
                ? options.PagesToEmit.Where(i => i >= 0 && i < laidOutPages).Distinct().OrderBy(i => i).ToList()
                : Enumerable.Range(0, laidOutPages).ToList();
            if (emit.Count == 0) emit = Enumerable.Range(0, laidOutPages).ToList();
            int totalPages = emit.Count;
            var pageStreamBytes = new List<byte[]>();

            foreach (var pIdx in emit)
            {
                var text = pages[pIdx].Stream.ToString();
                // Replace page placeholder with final page count in top-right corner
                var pageNumberText = $"Page {pIdx + 1} of {laidOutPages}";
                text = text.Replace($"##PAGE_{pIdx + 1}_PLACEHOLDER##", pageNumberText);

                // Replace P.T.O. placeholder (show on all pages except the last page)
                var ptoText = (pIdx < laidOutPages - 1) ? "P.T.O." : "";
                text = text.Replace($"##PTO_{pIdx + 1}_PLACEHOLDER##", ptoText);

                pageStreamBytes.Add(EncodeWinAnsi(text));
            }

            using var pdfMs = new MemoryStream();
            using var pdfWriter = new StreamWriter(pdfMs, Encoding.ASCII);
            var offsets = new List<long>();

            // Header
            pdfWriter.WriteLine("%PDF-1.4");
            pdfWriter.WriteLine("%\xE2\xE3\xCF\xD3");
            pdfWriter.Flush();

            // Object 1: Catalog
            offsets.Add(pdfMs.Position);
            pdfWriter.WriteLine("1 0 obj");
            pdfWriter.WriteLine("<< /Type /Catalog /Pages 2 0 R >>");
            pdfWriter.WriteLine("endobj");
            pdfWriter.Flush();

            // Object 2: Pages Collection
            var kidsStr = string.Join(" ", Enumerable.Range(3, totalPages).Select(id => $"{id} 0 R"));
            offsets.Add(pdfMs.Position);
            pdfWriter.WriteLine("2 0 obj");
            pdfWriter.WriteLine($"<< /Type /Pages /Kids [{kidsStr}] /Count {totalPages} >>");
            pdfWriter.WriteLine("endobj");
            pdfWriter.Flush();

            int font1ObjId = 3 + totalPages;
            int font2ObjId = 4 + totalPages;
            int firstStreamObjId = 5 + totalPages;

            // Page Objects (IDs 3 to 2 + totalPages)
            for (int p = 0; p < totalPages; p++)
            {
                int pageObjId = 3 + p;
                int streamObjId = firstStreamObjId + p;

                offsets.Add(pdfMs.Position);
                pdfWriter.WriteLine($"{pageObjId} 0 obj");
                pdfWriter.WriteLine($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {realPageWidth:F0} {realPageHeight:F0}] /Resources << /Font << /F1 {font1ObjId} 0 R /F2 {font2ObjId} 0 R >> >> /Contents {streamObjId} 0 R >>");
                pdfWriter.WriteLine("endobj");
                pdfWriter.Flush();
            }

            // Object font1 (Helvetica)
            offsets.Add(pdfMs.Position);
            pdfWriter.WriteLine($"{font1ObjId} 0 obj");
            pdfWriter.WriteLine("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
            pdfWriter.WriteLine("endobj");
            pdfWriter.Flush();

            // Object font2 (Helvetica-Bold)
            offsets.Add(pdfMs.Position);
            pdfWriter.WriteLine($"{font2ObjId} 0 obj");
            pdfWriter.WriteLine("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
            pdfWriter.WriteLine("endobj");
            pdfWriter.Flush();

            // Stream Objects for each page
            for (int p = 0; p < totalPages; p++)
            {
                int streamObjId = firstStreamObjId + p;
                var bytes = pageStreamBytes[p];

                offsets.Add(pdfMs.Position);
                pdfWriter.WriteLine($"{streamObjId} 0 obj");
                pdfWriter.WriteLine($"<< /Length {bytes.Length} >>");
                pdfWriter.WriteLine("stream");
                pdfWriter.Flush();

                pdfMs.Write(bytes, 0, bytes.Length);
                pdfMs.Flush();

                pdfWriter.WriteLine();
                pdfWriter.WriteLine("endstream");
                pdfWriter.WriteLine("endobj");
                pdfWriter.Flush();
            }

            // XRef Table
            long startXref = pdfMs.Position;
            int totalObjects = 4 + (2 * totalPages);
            pdfWriter.WriteLine("xref");
            pdfWriter.WriteLine($"0 {totalObjects + 1}");
            pdfWriter.WriteLine("0000000000 65535 f ");
            foreach (var offset in offsets)
            {
                pdfWriter.WriteLine($"{offset:D10} 00000 n ");
            }

            // Trailer
            pdfWriter.WriteLine("trailer");
            pdfWriter.WriteLine($"<< /Size {totalObjects + 1} /Root 1 0 R >>");
            pdfWriter.WriteLine("startxref");
            pdfWriter.WriteLine(startXref);
            pdfWriter.WriteLine("%%EOF");
            pdfWriter.Flush();

            return new PcrPdfDocument(pdfMs.ToArray(), pageScale * (useAutoScale ? autoScale : 1.0));
        }

        // Adobe Core-14 AFM glyph widths (1/1000 em), ASCII 32-126 - real per-character widths instead
        // of the flat "fontSize * 0.52 per character" estimate this replaced. The flat estimate was
        // eyeballed against A4's narrower columns; the accumulated per-character error it carries
        // doesn't scale with column width, so it stayed a fixed few points off while the columns grew
        // on wider paper/margins, reading as "not centered" once there was more surrounding space to
        // judge the offset against.
        private static readonly short[] HelveticaWidths =
        {
            278,278,355,556,556,889,667,191,333,333,389,584,278,333,278,278,
            556,556,556,556,556,556,556,556,556,556,
            278,278,584,584,584,556,1015,
            667,667,722,722,667,611,778,722,278,500,667,556,833,722,778,667,778,722,667,611,722,667,944,667,667,611,
            278,278,278,469,556,333,
            556,556,500,556,556,278,556,556,222,222,500,222,833,556,556,556,556,333,500,278,556,500,722,500,500,500,
            334,260,334,584
        };

        private static readonly short[] HelveticaBoldWidths =
        {
            278,333,474,556,556,889,722,238,333,333,389,584,278,333,278,278,
            556,556,556,556,556,556,556,556,556,556,
            333,333,584,584,584,611,975,
            722,722,722,722,667,611,778,722,278,556,722,611,833,722,778,667,778,722,667,611,722,667,944,667,667,611,
            333,278,333,584,556,333,
            556,611,556,611,556,333,611,611,278,278,556,278,889,611,611,611,611,389,556,333,611,556,778,556,556,500,
            389,280,389,584
        };

        private static double MeasureTextWidth(string text, string font, double fontSize)
        {
            var table = font == "F2" ? HelveticaBoldWidths : HelveticaWidths;
            double units = 0;
            foreach (var ch in text)
            {
                var idx = ch - 32;
                units += (idx >= 0 && idx < table.Length) ? table[idx] : 556; // outside the table: a mid-width guess
            }
            return units * fontSize / 1000.0;
        }

        private static (double r, double g, double b) HexToRgb(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return (0, 0, 0);
            hex = hex.TrimStart('#');
            if (hex.Length == 6)
            {
                int r = int.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                int g = int.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                int b = int.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                return (r / 255.0, g / 255.0, b / 255.0);
            }
            return (0, 0, 0);
        }

        // Encodes page-stream text as WinAnsi (cp1252) — the font objects declare
        // /WinAnsiEncoding to match — so accented and typographic characters survive instead of
        // degrading to '?' the way Encoding.ASCII rendered them. Characters outside cp1252
        // (e.g. Arabic, which the base-14 Helvetica cannot render anyway) still fall back to '?'.
        private static byte[] EncodeWinAnsi(string text)
        {
            var bytes = new byte[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                byte b;
                if (c < 0x80 || (c >= 0xA0 && c <= 0xFF))
                {
                    b = (byte)c;
                }
                else
                {
                    b = c switch
                    {
                        '€' => 0x80, // €
                        '‚' => 0x82,
                        'ƒ' => 0x83,
                        '„' => 0x84,
                        '…' => 0x85, // …
                        '†' => 0x86,
                        '‡' => 0x87,
                        'ˆ' => 0x88,
                        '‰' => 0x89,
                        'Š' => 0x8A,
                        '‹' => 0x8B,
                        'Œ' => 0x8C,
                        'Ž' => 0x8E,
                        '‘' => 0x91, // '
                        '’' => 0x92, // '
                        '“' => 0x93, // "
                        '”' => 0x94, // "
                        '•' => 0x95, // •
                        '–' => 0x96, // –
                        '—' => 0x97, // —
                        '˜' => 0x98,
                        '™' => 0x99, // ™
                        'š' => 0x9A,
                        '›' => 0x9B,
                        'œ' => 0x9C,
                        'ž' => 0x9E,
                        'Ÿ' => 0x9F,
                        _ => (byte)'?'
                    };
                }
                bytes[i] = b;
            }
            return bytes;
        }

        private static string EscapePdfText(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text
                .Replace("\\", "\\\\")
                .Replace("(", "\\(")
                .Replace(")", "\\)");
        }

        /// <summary>The explicit lines of an item name / spec pasted from one Excel cell: CRLF
        /// normalised, other control chars dropped, each line trimmed, leading/trailing blank
        /// lines removed, at most one interior blank kept, and the whole thing capped at
        /// <paramref name="maxLines"/> (the last kept line gets a trailing ellipsis if any were
        /// dropped). Each returned line is then soft-wrapped by the caller against the column width -
        /// so a long name grows the row DOWN, never widens the column.</summary>
        internal static List<string> HardLines(string? name, int maxLines)
        {
            if (string.IsNullOrWhiteSpace(name)) return new List<string> { string.Empty };

            var normalised = name.Replace("\r\n", "\n").Replace('\r', '\n');
            var raw = normalised.Split('\n');

            var lines = new List<string>();
            bool lastWasBlank = false;
            foreach (var r in raw)
            {
                // Strip tabs and other C0 control chars a stray paste can carry; keep the text.
                var cleaned = new string(r.Where(c => c >= ' ' || c == '\t').ToArray())
                    .Replace('\t', ' ')
                    .Trim();

                bool blank = cleaned.Length == 0;
                if (blank && (lines.Count == 0 || lastWasBlank)) continue; // no leading / double blanks
                lines.Add(cleaned);
                lastWasBlank = blank;
            }
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1); // trailing blank
            if (lines.Count == 0) return new List<string> { string.Empty };

            if (maxLines > 0 && lines.Count > maxLines)
            {
                lines = lines.Take(maxLines).ToList();
                lines[^1] = (lines[^1].TrimEnd() + " ..").Trim();
            }
            return lines;
        }

        public static string FormatRfqNumbers(IReadOnlyList<RequestForQuotation> selectedRfqs)
        {
            var rawList = selectedRfqs
                .Select(rf => rf.RfqNo.Replace("RFQ-", "").Trim())
                .Where(num => !string.IsNullOrWhiteSpace(num))
                .ToList();

            if (rawList.Count == 0) return "-";
            if (rawList.Count == 1) return rawList[0];

            // Find longest common prefix across all RFQ numbers
            string prefix = rawList[0];
            foreach (var s in rawList.Skip(1))
            {
                int j = 0;
                while (j < prefix.Length && j < s.Length && prefix[j] == s[j])
                {
                    j++;
                }
                prefix = prefix.Substring(0, j);
                if (string.IsNullOrEmpty(prefix)) break;
            }

            if (prefix.Length >= 4)
            {
                var suffixes = rawList.Select(s => s.Substring(prefix.Length)).ToList();
                return $"{prefix}{string.Join("/", suffixes)}";
            }

            return string.Join("/", rawList);
        }

        public static string FormatPrNumbers(PurchaseRequisition pr)
        {
            if (!string.IsNullOrWhiteSpace(pr.ConsolidatedFrom))
            {
                var prs = pr.ConsolidatedFrom.Split(new[] { ',', ';', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Trim().Replace("PR-", ""))
                    .Distinct()
                    .ToList();
                if (prs.Count > 0)
                {
                    return string.Join(" / ", prs);
                }
            }
            return string.IsNullOrWhiteSpace(pr.PrNo) ? "-" : pr.PrNo.Replace("PR-", "");
        }
    }
}
