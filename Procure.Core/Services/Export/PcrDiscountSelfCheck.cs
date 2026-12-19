using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Procure.Models;
using Procure.Utilities;

namespace Procure.Services.Export;

/// <summary>
/// The runnable check behind the discount display in the PCR exports: a discounted unit price
/// prints the struck list price, the price paid under it, and - for a foreign currency with the
/// local-equivalent switch on - the local amount of the price PAID, never of the list price.
///
/// Builds everything in memory and reads the generated spreadsheet and PDF back. Run it by
/// launching a Debug build with PROCURE_SELFCHECK=1. No database is touched.
/// </summary>
internal static class PcrDiscountSelfCheck
{
    // The grey the PDF draws the struck list price in (0x6B / 255), as the content stream prints it.
    private const string StruckFill = "0.420 0.420 0.420 rg";
    private const string StruckStroke = "0.420 0.420 0.420 RG";

    public static void Run()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;   // the sheet formats numbers with the current culture
        try
        {
            LineDiscountMaths();
            ExcelShowsListPriceStruckAndConvertsThePricePaid();
            ExcelWithoutConversion();
            NothingChangesWithoutDiscounts();
            PdfShowsListPriceStruckAndConvertsThePricePaid();
            PdfSurvivesEveryLayout();
            TotalsRows();
            TotalsRowsSurviveEveryLayout();
            HistoricalPriceWithoutACurrencyIsAed();
            LongTermsWrapInsteadOfOverflowing();
            LongItemNamesShowInFull();
            LinesInTheirOwnCurrency();
            ChargesInTheirOwnCurrency();
            LocalLineUsesQuoteRate();
            PrintedFiguresAddUp();
            LinesInTheirOwnCurrencySheet();
            ChargesInTheirOwnCurrencySheet();
            PrintedFiguresAddUpSheet();
            Debug.WriteLine("PCR DISCOUNT SELF-CHECKS PASSED");
            CrashLog.Write("PCR DISCOUNT SELF-CHECKS PASSED");
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PCR DISCOUNT SELF-CHECKS FAILED: " + ex);
            CrashLog.Write("PCR DISCOUNT SELF-CHECKS FAILED", ex);
            throw;
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    // ---- the maths ------------------------------------------------------------------------------

    private static void LineDiscountMaths()
    {
        // (price, discount, quoted) -> is there a list price to strike?
        var cases = new (decimal? Price, decimal? Disc, bool Quoted, bool Has)[]
        {
            (100m, 10m,   true,  true),    // the ordinary case
            (100m, null,  true,  false),   // no discount typed
            (100m, 0m,    true,  false),   // typed zero
            (100m, -5m,   true,  false),   // a negative number is not a discount
            (100m, 100m,  true,  false),   // wipes the price out: prints the dash, nothing to strike
            (100m, 150m,  true,  false),   // more than the price only ever removes the price
            (100m, 99.99m, true, true),    // one cent left is still a price
            (null, 10m,   true,  false),   // a discount on a line with no price
            (0m,   10m,   true,  false),   // price typed as zero
            (100m, 10m,   false, false),   // a line the vendor did not quote
        };
        foreach (var c in cases)
        {
            var item = new RfqItem { Quantity = 3, IsQuoted = c.Quoted, QuotedUnitPrice = c.Price, Discount = c.Disc };
            Assert(item.HasLineDiscount == c.Has, $"HasLineDiscount for price {c.Price} discount {c.Disc} quoted {c.Quoted}; got {item.HasLineDiscount}");
        }
    }

    // ---- the spreadsheet -------------------------------------------------------------------------

    private static void ExcelShowsListPriceStruckAndConvertsThePricePaid()
    {
        var (pr, rfqs) = Mixed();
        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), rfqs, "remarks", null, AedAt(4m)));

        Assert(Count(sheet, "<strike/>") == 2, $"two lines are discounted, so two list prices are struck; got {Count(sheet, "<strike/>")}");
        Assert(sheet.Contains(">EUR 120.00<"), "the struck list price is printed");
        Assert(sheet.Contains("EUR 110.00\n~ AED 440.00"), "the price paid is printed with the AED equivalent of 110, not 120");
        Assert(!sheet.Contains("480.00"), "the list price is never converted");
        Assert(sheet.Contains(">AED 100.00<") && sheet.Contains("AED 80.00"), "a local-currency vendor gets struck list and price paid, with no conversion");
        Assert(!sheet.Contains("Item Discounts"), "the summary rows are unchanged: no extra discount row");
        Assert(sheet.Contains("~ AED 180.00"), "an undiscounted foreign price still converts as before");
        AssertWellFormed(sheet);
    }

    private static void ExcelWithoutConversion()
    {
        var (pr, rfqs) = Mixed();
        foreach (var conv in new PcrCurrencyConversionOptions?[] { null, AedAt(4m, show: false) })
        {
            var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), rfqs, "remarks", null, conv));
            Assert(Count(sheet, "<strike/>") == 2, "list prices are struck with the switch off");
            Assert(sheet.Contains("EUR 110.00") && !sheet.Contains("~ AED"), "and nothing is converted");
            Assert(sheet.Contains(">45<"), "an undiscounted price is still a plain number");
            AssertWellFormed(sheet);
        }

        // Discount that wipes the price out, and one larger than the price: nothing to strike, no throw.
        var p2 = NewPr(("A", 2m));
        var wipe = Rfq(p2, "Wipe", "EUR", Line(p2.Items[0], 5m, 5m));
        var over = Rfq(p2, "Over", "EUR", Line(p2.Items[0], 5m, 8m));
        var sheet2 = ReadSheetXml(PcrExcelExporter.GenerateExcel(p2, Pcr(p2), new[] { wipe, over }, "x", null, AedAt(4m)));
        Assert(Count(sheet2, "<strike/>") == 0, "a fully discounted price has no list price to strike");
        AssertWellFormed(sheet2);
    }

    private static void NothingChangesWithoutDiscounts()
    {
        var pr = NewPr(("A", 10m), ("B", 4m));
        var rfqs = new List<RequestForQuotation>
        {
            Rfq(pr, "Plain", "EUR", Line(pr.Items[0], 120m, null), Line(pr.Items[1], 45m, 0m)),
        };
        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), rfqs, "x", null, AedAt(4m)));
        Assert(Count(sheet, "<strike/>") == 0, "a sheet with no discounts has nothing struck");

        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x", null, null, AedAt(4m)));
        Assert(!pdf.Contains(StruckFill) && !pdf.Contains(StruckStroke), "and neither does the PDF");
    }

    // ---- the PDF ---------------------------------------------------------------------------------

    private static void PdfShowsListPriceStruckAndConvertsThePricePaid()
    {
        var (pr, rfqs) = Mixed();
        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x", null, null, AedAt(4m)));
        Assert(pdf.Contains(StruckFill), "the list price is drawn in grey");
        Assert(pdf.Contains(StruckStroke), "and has a line through it");
        Assert(pdf.Contains("(120.00) Tj") && pdf.Contains("(110.00) Tj"), "list price and price paid are both printed");
        Assert(pdf.Contains("(440.00) Tj"), "the AED equivalent is of the price paid");
        Assert(!pdf.Contains("(480.00) Tj"), "and the list price is never converted");
        Assert(!pdf.Contains("Item Discounts"), "the summary rows are unchanged: no extra discount row");

        var off = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x", null, null, AedAt(4m, show: false)));
        Assert(off.Contains(StruckFill) && !off.Contains("(440.00) Tj"), "with the switch off the list price still shows, and nothing converts");

        // The discounted row is one line taller than it would be, never shorter.
        var plain = NewPr(("A", 10m), ("B", 4m));
        var noDisc = new List<RequestForQuotation> { Rfq(plain, "Alpha", "EUR", Line(plain.Items[0], 110m, null), Line(plain.Items[1], 45m, null)) };
        var withDisc = new List<RequestForQuotation> { Rfq(plain, "Alpha", "EUR", Line(plain.Items[0], 120m, 10m), Line(plain.Items[1], 45m, null)) };
        var flat = Latin1(PcrPdfExporter.GeneratePdf(plain, Pcr(plain), noDisc, "x"));
        var tall = Latin1(PcrPdfExporter.GeneratePdf(plain, Pcr(plain), withDisc, "x"));
        Assert(tall.Length > flat.Length, "the discounted sheet carries the extra line");
    }

    private static void PdfSurvivesEveryLayout()
    {
        var (pr, rfqs) = Mixed();

        // Small paper, scaled down.
        var a6 = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x",
            new PcrPdfOptions { PaperSize = PdfPaperSize.A6, Orientation = PdfOrientation.Portrait }, null, AedAt(4m)));
        Assert(a6.Contains(StruckFill), "A6 portrait still prints the struck list price");

        // Fit to one page, with and without a long item list.
        var fit = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x",
            new PcrPdfOptions { LayoutMode = PdfLayoutMode.ShrinkToFit }, null, AedAt(4m)));
        Assert(fit.Contains(StruckFill), "fit-to-one-page still prints the struck list price");

        // Seven vendors: the currency moves into the heading and the figure is centred in its cell.
        var many = NewPr(("A", 10m), ("B", 4m));
        var seven = Enumerable.Range(0, 7)
            .Select(i => Rfq(many, $"Vendor {i}", i % 2 == 0 ? "EUR" : "AED",
                Line(many.Items[0], 120m + i, 10m), Line(many.Items[1], 45m, i % 3 == 0 ? 5m : null)))
            .ToList();
        var wide = Latin1(PcrPdfExporter.GeneratePdf(many, Pcr(many), seven, "x", null, null, AedAt(4m)));
        Assert(wide.Contains(StruckFill) && wide.Contains(StruckStroke), "seven vendors still print the struck list price");

        // Eighty discounted lines are too long to shrink onto one page, so they paginate without
        // throwing, and every row still gets its line.
        var longPr = NewPr(Enumerable.Range(1, 80).Select(i => ($"ITEM {i}", 3m)).ToArray());
        var longRfq = Rfq(longPr, "Long", "EUR", longPr.Items.Select(p => Line(p, 50m, 5m)).ToArray());
        var longPdf = Latin1(PcrPdfExporter.GeneratePdf(longPr, Pcr(longPr), new[] { longRfq }, "x", null, null, AedAt(4m)));
        Assert(Count(longPdf, "/Type /Page ") > 1, "eighty discounted rows run onto more than one page");
        Assert(Count(longPdf, StruckStroke) >= 80, "every discounted row has its line");

        // A price too wide for its column and a wide currency code: shrinks, never overflows or throws.
        var big = NewPr(("A", 1000m));
        var bigRfq = Rfq(big, "Big", "KWD", Line(big.Items[0], 98765432.10m, 1234567.89m));
        var bigPdf = Latin1(PcrPdfExporter.GeneratePdf(big, Pcr(big), new[] { bigRfq }, "x", null, null, AedAt(11.9m)));
        Assert(bigPdf.Contains(StruckFill), "very large figures still print the struck list price");

        // Nothing quoted at all.
        var empty = NewPr(("A", 1m));
        var none = Rfq(empty, "None", "EUR");
        var nonePdf = Latin1(PcrPdfExporter.GeneratePdf(empty, Pcr(empty), new[] { none }, "x", null, null, AedAt(4m)));
        Assert(!nonePdf.Contains(StruckFill), "a vendor with no quote has nothing struck");
    }

    // ---- the totals: Taxable Amount row and the VAT cell -----------------------------------------

    private static void TotalsRows()
    {
        // Items 1,200 - discount 100 + freight 50 + other 30 = 1,180 taxable; 5% VAT = 59; total 1,239.
        var (pr, rfqs) = Charged("AED");
        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), rfqs, "x"));
        int At(string s) => sheet.IndexOf(s, StringComparison.Ordinal);
        Assert(At(">Other Charges<") > 0 && At(">Other Charges<") < At(">Taxable Amount<")
               && At(">Taxable Amount<") < At(">VAT<") && At(">VAT<") < At(">Total Price Incl. VAT<"),
            "the spreadsheet runs Other Charges, Taxable Amount, VAT, Total Incl. VAT");
        Assert(sheet.Contains("<v>1180"), "the taxable amount is 1,180");
        Assert(sheet.Contains(">5%<") && sheet.Contains("<v>59"), "the VAT cell has the rate and the amount of 59");
        Assert(sheet.Contains("<v>1239"), "and the total is unchanged");
        AssertWellFormed(sheet);

        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x"));
        Assert(pdf.IndexOf("(Other Charges) Tj", StringComparison.Ordinal) < pdf.IndexOf("(Taxable Amount) Tj", StringComparison.Ordinal)
               && pdf.IndexOf("(Taxable Amount) Tj", StringComparison.Ordinal) < pdf.IndexOf("(VAT) Tj", StringComparison.Ordinal)
               && pdf.IndexOf("(VAT) Tj", StringComparison.Ordinal) < pdf.IndexOf("(Total Price Incl. VAT) Tj", StringComparison.Ordinal),
            "the PDF runs Other Charges, Taxable Amount, VAT, Total Incl. VAT");
        Assert(pdf.Contains("(1,180.00) Tj") && pdf.Contains("(59.00) Tj") && pdf.Contains("(5%) Tj") && pdf.Contains("(1,239.00) Tj"),
            "the PDF prints the taxable amount, the rate and amount of VAT in one cell, and the unchanged total");

        // A foreign vendor with AED equivalents on: taxable and VAT each get the local line.
        var (prE, rfqsE) = Charged("EUR");
        var conv = Latin1(PcrPdfExporter.GeneratePdf(prE, Pcr(prE), rfqsE, "x", null, null, AedAt(4m)));
        Assert(conv.Contains("(4,720.00) Tj") && conv.Contains("(236.00) Tj"), "taxable and VAT convert to AED");
        var convSheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(prE, Pcr(prE), rfqsE, "x", null, AedAt(4m)));
        Assert(convSheet.Contains("EUR 1,180.00\n~ AED 4,720.00") && convSheet.Contains("EUR 59.00\n~ AED 236.00"),
            "and so do the spreadsheet's");
        AssertWellFormed(convSheet);

        // No freight or other charges: the taxable row would repeat the row above, so it is left out;
        // the VAT cell still carries its amount.
        var (pm, rm) = Mixed();
        var plainSheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pm, Pcr(pm), rm, "x"));
        Assert(!plainSheet.Contains("Taxable Amount"), "no charges, no Taxable Amount row in the spreadsheet");
        Assert(plainSheet.Contains("<v>64") && plainSheet.Contains("<v>266"), "but the VAT cells hold 64 and 266");
        var plainPdf = Latin1(PcrPdfExporter.GeneratePdf(pm, Pcr(pm), rm, "x"));
        Assert(!plainPdf.Contains("Taxable Amount") && plainPdf.Contains("(64.00) Tj") && plainPdf.Contains("(266.00) Tj"),
            "and in the PDF");

        // Reverse charge: the VAT is worked out and shown in brackets, but never added - the total
        // is the taxable amount, exactly as before.
        var (prR, rfqsR) = Charged("AED", vat: "RC");
        var rc = ReadSheetXml(PcrExcelExporter.GenerateExcel(prR, Pcr(prR), rfqsR, "x"));
        Assert(rc.Contains(">RC<") && rc.Contains(">(59.00)<") && !rc.Contains(">5%<") && !rc.Contains("<v>59"),
            "a reverse-charge quote shows RC and its VAT in brackets");
        Assert(rc.Contains("<v>1180") && !rc.Contains("<v>1239"), "and the total stays at the taxable amount");
        var rcPdf = Latin1(PcrPdfExporter.GeneratePdf(prR, Pcr(prR), rfqsR, "x"));
        Assert(rcPdf.Contains("(RC) Tj") && rcPdf.Contains("(\\(59.00\\)) Tj") && rcPdf.Contains("(1,180.00) Tj") && !rcPdf.Contains("(1,239.00) Tj"),
            "and so does the PDF");
        AssertWellFormed(rc);

        var (prRE, rfqsRE) = Charged("EUR", vat: "RC");
        var rcConv = Latin1(PcrPdfExporter.GeneratePdf(prRE, Pcr(prRE), rfqsRE, "x", null, null, AedAt(4m)));
        Assert(rcConv.Contains("(\\(59.00\\)) Tj") && rcConv.Contains("(\\(236.00\\)) Tj"), "the reverse-charge VAT converts to AED, in brackets");
        var rcConvSheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(prRE, Pcr(prRE), rfqsRE, "x", null, AedAt(4m)));
        Assert(rcConvSheet.Contains("(59.00)\n~ AED (236.00)"), "and so does the spreadsheet's");
        AssertWellFormed(rcConvSheet);

        // Zero-rated: no VAT to show or report, the text stands alone.
        var (prZ, rfqsZ) = Charged("AED", vat: "V0");
        var zero = ReadSheetXml(PcrExcelExporter.GenerateExcel(prZ, Pcr(prZ), rfqsZ, "x"));
        Assert(zero.Contains(">V0<") && !zero.Contains("(59.00)") && !zero.Contains("<v>59"), "a zero-rated quote shows V0 and no VAT amount");
        var zeroPdf = Latin1(PcrPdfExporter.GeneratePdf(prZ, Pcr(prZ), rfqsZ, "x"));
        Assert(zeroPdf.Contains("(V0) Tj") && !zeroPdf.Contains("(59.00)"), "and so does the PDF");

        // A vendor who has not quoted: dashes in the money rows, the rate text in the VAT row.
        var prN = NewPr(("A", 10m));
        var quoted = Rfq(prN, "Quoted", "AED", Line(prN.Items[0], 100m, null));
        quoted.Freight = 50m;
        var silent = new RequestForQuotation { Id = Guid.NewGuid(), PrId = prN.Id, RfqNo = "RFQ-DSC-Silent", Vendor = "Silent", Currency = "AED", VatType = "5%", Freight = 123m };
        Assert(!silent.IsQuoteReceived, "the fixture vendor really has not quoted");
        var both = new List<RequestForQuotation> { quoted, silent };
        var mixSheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(prN, Pcr(prN), both, "x"));
        // ">5%<" twice: the quoted vendor's rate and the silent vendor's text (Historical is blank, as on the PDF).
        Assert(Count(mixSheet, ">5%<") == 2 && mixSheet.Contains("<v>52.5"),
            "the unquoted vendor shows the rate text only; the quoted one shows 5% and 52.50");
        Assert(Count(mixSheet, "<v>123") == 1 && !mixSheet.Contains("<v>6.15"),
            "the unquoted vendor's freight shows once and no taxable amount or VAT is worked out for it");
        // The silent vendor's rate sits in the Qty column with a dash in the price column - not
        // merged and centred - so the rates stay in one column.
        var vatRow = System.Text.RegularExpressions.Regex.Match(mixSheet, "<c r=\"F(\\d+)\" s=\"10\" t=\"inlineStr\"><is><t>5%</t>");
        Assert(vatRow.Success, "the silent vendor's VAT rate is in its Qty column");
        var vr = vatRow.Groups[1].Value;
        Assert(!mixSheet.Contains($"<mergeCell ref=\"F{vr}:G{vr}\"/>") && mixSheet.Contains($"<c r=\"G{vr}\" s=\"9\" t=\"inlineStr\"><is><t>-</t>"),
            "with a dash where the amount would be, and no merge");
        AssertWellFormed(mixSheet);
        var mixPdf = Latin1(PcrPdfExporter.GeneratePdf(prN, Pcr(prN), both, "x"));
        Assert(Count(mixPdf, "(5%) Tj") == 2 && mixPdf.Contains("(1,050.00) Tj") && Count(mixPdf, "(123.00) Tj") == 1 && !mixPdf.Contains("(6.15) Tj"),
            "and in the PDF the unquoted vendor's taxable amount is a dash, not a figure");
    }

    private static void TotalsRowsSurviveEveryLayout()
    {
        var (pr, rfqs) = Charged("EUR");
        string[] label = { "(Taxable Amount) Tj" };

        var a6 = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x",
            new PcrPdfOptions { PaperSize = PdfPaperSize.A6, Orientation = PdfOrientation.Portrait }, null, AedAt(4m)));
        Assert(a6.Contains(label[0]), "A6 portrait keeps the taxable row");

        var fit = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x",
            new PcrPdfOptions { LayoutMode = PdfLayoutMode.ShrinkToFit }, null, AedAt(4m)));
        Assert(fit.Contains(label[0]), "fit-to-one-page keeps it");

        // Seven vendors: the currency moves into the headings, but the VAT cell still leads with its rate.
        var many = NewPr(("A", 10m), ("B", 4m));
        var seven = Enumerable.Range(0, 7).Select(i =>
        {
            var r = Rfq(many, $"Vendor {i}", i % 2 == 0 ? "EUR" : "AED", Line(many.Items[0], 100m, null), Line(many.Items[1], 50m, null));
            r.Freight = 50m; r.Discount = 100m; r.VatType = i == 3 ? "RC" : "5%";
            return r;
        }).ToList();
        var wide = Latin1(PcrPdfExporter.GeneratePdf(many, Pcr(many), seven, "x", null, null, AedAt(4m)));
        Assert(wide.Contains(label[0]) && wide.Contains("(5%) Tj") && wide.Contains("(RC) Tj"), "seven vendors keep the taxable row and the VAT cells");

        // Eighty rows paginate; the summary still lands, taller, on the last page.
        var longPr = NewPr(Enumerable.Range(1, 80).Select(i => ($"ITEM {i}", 3m)).ToArray());
        var longRfq = Rfq(longPr, "Long", "EUR", longPr.Items.Select(p => Line(p, 50m, null)).ToArray());
        longRfq.Freight = 25m; longRfq.OtherCharges = 5m;
        var longPdf = Latin1(PcrPdfExporter.GeneratePdf(longPr, Pcr(longPr), new[] { longRfq }, "x", null, null, AedAt(4m)));
        Assert(Count(longPdf, "/Type /Page ") > 1 && longPdf.Contains(label[0]), "a long list paginates and still ends with the taxable row");

        // Charges only on the second of two vendors: the first shows dashes in that row.
        var two = NewPr(("A", 2m));
        var plain = Rfq(two, "Plain", "AED", Line(two.Items[0], 10m, null));
        var charged = Rfq(two, "Charged", "AED", Line(two.Items[0], 10m, null)); charged.OtherCharges = 7m;
        var twoSheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(two, Pcr(two), new[] { plain, charged }, "x"));
        Assert(Count(twoSheet, ">Taxable Amount<") == 1 && twoSheet.Contains("<v>27"),
            "charges on one vendor add one row, and the charged vendor's taxable amount is 27");
        AssertWellFormed(twoSheet);
    }

    // ---- fixtures --------------------------------------------------------------------------------

    /// <summary>One vendor: items 1,200 (10 x 100 + 4 x 50), discount 100, freight 50, other 30.</summary>
    private static (PurchaseRequisition, List<RequestForQuotation>) Charged(string currency, string vat = "5%")
    {
        var pr = NewPr(("A", 10m), ("B", 4m));
        var rfq = Rfq(pr, "Gamma", currency, Line(pr.Items[0], 100m, null), Line(pr.Items[1], 50m, null));
        rfq.Discount = 100m; rfq.Freight = 50m; rfq.OtherCharges = 30m; rfq.VatType = vat;
        return (pr, new List<RequestForQuotation> { rfq });
    }

    /// <summary>Alpha (EUR) discounts line A by 10 a unit (10 NOS: 100 off); Beta (AED) discounts line B
    /// by 20 a unit (4 NOS: 80 off). Rate EUR to AED is 4 in every check.</summary>
    // ---- a historical price with no currency saved -------------------------------------------------

    /// <summary>No currency saved on a historical price means AED - on screen, in Excel and in the PDF. The
    /// PDF used to print it in the first selected quote's currency, so a EUR quote turned the same figure
    /// into "EUR 86.75" while Excel and the board said AED.</summary>
    private static void HistoricalPriceWithoutACurrencyIsAed()
    {
        var pr = NewPr(("A", 2m), ("B", 3m));
        pr.Items[0].EstimatedUnitPrice = 86.75m;            // the requisition's own historical price, no currency
        var eur = Rfq(pr, "Eur Vendor", "EUR", Line(pr.Items[0], 100m, null), Line(pr.Items[1], 200m, null));
        eur.Items[1].LastPrice = 70m;                       // a quote line's last price, no currency
        var rfqs = new List<RequestForQuotation> { eur };

        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), rfqs, "x", null, null));
        Assert(sheet.Contains("86.75 AED") && sheet.Contains("70.00 AED"), "Excel prints both historical prices in AED");
        Assert(!sheet.Contains("86.75 EUR") && !sheet.Contains("70.00 EUR"), "and never in the quote's currency");

        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x"));
        Assert(pdf.Contains("(86.75) Tj") && pdf.Contains("(70.00) Tj"), "the PDF prints both historical figures");
        Assert(pdf.Contains("(AED) Tj"), "and in AED, like Excel");

        // a price that does carry its currency keeps it
        pr.Items[0].EstimatedCurrency = "USD";
        var usd = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x"));
        Assert(usd.Contains("(USD) Tj"), "a historical price with its own currency prints that currency");
    }

    /// <summary>A quote whose lines differ in currency and VAT: each line prints in its own currency, the
    /// totals in the quote's, and the VAT row says "Mixed". Gulf (AED, 5%, 1 USD = 3.6725 AED): A 10 x 850,
    /// B 2 x USD 1,240 reverse charge, C 1 x 300 zero-rated: base 17,907.80, VAT 425.00, total 18,332.80.</summary>
    private static void LinesInTheirOwnCurrency()
    {
        var pr = NewPr(("A", 10m), ("B", 2m), ("C", 1m));
        var gulf = Rfq(pr, "Gulf", "AED", Line(pr.Items[0], 850m, null), Line(pr.Items[1], 1240m, null), Line(pr.Items[2], 300m, null));
        gulf.Rates = "USD=3.6725";
        gulf.Items[1].Currency = "USD"; gulf.Items[1].VatType = "RC";
        gulf.Items[2].VatType = "V0";
        var rival = Rfq(pr, "Rival", "AED", Line(pr.Items[0], 880m, null), Line(pr.Items[1], 4700m, null), Line(pr.Items[2], 250m, null));
        var rfqs = new List<RequestForQuotation> { gulf, rival };
        Assert(gulf.DisplayTotalAmount == 18332.80m, $"the sample quote totals 18,332.80; got {gulf.DisplayTotalAmount}");

        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x"));
        Assert(pdf.Contains("(USD) Tj") && pdf.Contains("(1,240.00) Tj"), "the PDF prints the USD line as USD 1,240.00");
        Assert(!pdf.Contains("(Mixed) Tj") && pdf.Contains("(5%) Tj") && pdf.Contains("(425.00) Tj"), "the PDF's VAT row reads 5% with the VAT charged");
        Assert(pdf.Contains("(Reverse Charge VAT) Tj") && pdf.Contains("(\\(455.39\\)) Tj"), "and the reverse charge (USD 124 at 3.6725 = AED 455.39) on a row of its own");
        Assert(pdf.Contains("(17,907.80) Tj") && pdf.Contains("(18,332.80) Tj"), "and the totals are in AED at the quote's rate");

        // Past six suppliers the currency moves to the column heading; a line in another currency still says so.
        var many = new List<RequestForQuotation> { gulf };
        for (var i = 0; i < 6; i++) many.Add(Rfq(pr, "Rival " + i, "AED", Line(pr.Items[0], 880m, null), Line(pr.Items[1], 4700m, null), Line(pr.Items[2], 250m, null)));
        var wide = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), many, "x"));
        Assert(wide.Contains("(USD) Tj"), "with the currency in the heading, the USD line still prints USD");

    }

    private static void LinesInTheirOwnCurrencySheet()
    {
        var pr = NewPr(("A", 10m), ("B", 2m), ("C", 1m));
        var gulf = Rfq(pr, "Gulf", "AED", Line(pr.Items[0], 850m, null), Line(pr.Items[1], 1240m, null), Line(pr.Items[2], 300m, null));
        gulf.Rates = "USD=3.6725";
        gulf.Items[1].Currency = "USD"; gulf.Items[1].VatType = "RC";
        gulf.Items[2].VatType = "V0";
        var rival = Rfq(pr, "Rival", "AED", Line(pr.Items[0], 880m, null), Line(pr.Items[1], 4700m, null), Line(pr.Items[2], 250m, null));
        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), new List<RequestForQuotation> { gulf, rival }, "x"));
        Assert(sheet.Contains("USD 1,240.00"), "the spreadsheet's USD line carries its currency");
        Assert(!sheet.Contains(">Mixed<") && sheet.Contains(">5%<") && sheet.Contains("<v>425"), "the spreadsheet's VAT row reads 5% with 425");
        Assert(sheet.Contains(">Reverse Charge VAT<") && sheet.Contains("<v>455.39"), "and the reverse charge has its own row");
        Assert(sheet.Contains("<v>18332.8"), "and the total is 18,332.80");
        AssertWellFormed(sheet);
    }

    /// <summary>The design's worked example. Gulf Valves (AED, 5%, 1 USD = 3.6725 AED): valve 10 x 850, gasket
    /// 20 x 45, actuator 2 x USD 1,240 RC, certificate 1 x 300 at 0%; discount AED 400; freight USD 200 RC;
    /// other charges 150 at 0%. Base 18,807.80, after discount 18,407.80, taxable 19,292.30, VAT 450.00,
    /// RC (492.12), total 19,742.30, paid as AED 9,900.00 + USD 2,680.00. Plain Co beside it: AED, 5%, nothing
    /// of its own: 19,050.00 + 952.50 = 20,002.50.</summary>
    private static (PurchaseRequisition Pr, RequestForQuotation Gulf, RequestForQuotation Plain) WorkedExample(string usdRate = "3.6725")
    {
        var pr = NewPr(("Valve", 10m), ("Gasket", 20m), ("Actuator", 2m), ("Certificate", 1m));
        var gulf = Rfq(pr, "Gulf Valves", "AED", Line(pr.Items[0], 850m, null), Line(pr.Items[1], 45m, null), Line(pr.Items[2], 1240m, null), Line(pr.Items[3], 300m, null));
        gulf.Rates = "USD=" + usdRate;
        gulf.Items[2].Currency = "USD"; gulf.Items[2].VatType = "RC";
        gulf.Items[3].VatType = "V0";
        gulf.Discount = 400m;
        gulf.Freight = 200m; gulf.FreightCurrency = "USD"; gulf.FreightVatType = "RC";
        gulf.OtherCharges = 150m; gulf.OtherChargesVatType = "V0";
        var plain = Rfq(pr, "Plain Co", "AED", Line(pr.Items[0], 900m, null), Line(pr.Items[1], 40m, null), Line(pr.Items[2], 4500m, null), Line(pr.Items[3], 250m, null));
        return (pr, gulf, plain);
    }

    /// <summary>Lines and charges in their own currency and VAT print as they were typed, with what they are in
    /// the quote's currency under them; the VAT row is the VAT charged, and the reverse charge, the rate and
    /// the currencies paid in each get a row - only when a quote on the sheet needs it.</summary>
    private static void ChargesInTheirOwnCurrency()
    {
        var (pr, gulf, plain) = WorkedExample();
        Assert(gulf.DisplayTotalAmount == 19742.30m && plain.DisplayTotalAmount == 20002.50m,
            $"the example totals 19,742.30 and 20,002.50; got {gulf.DisplayTotalAmount} / {plain.DisplayTotalAmount}");
        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), new List<RequestForQuotation> { gulf, plain }, "x"));
        Assert(pdf.Contains("(USD) Tj") && pdf.Contains("(1,240.00) Tj") && pdf.Contains("(VAT RC) Tj") && pdf.Contains("(~ AED) Tj") && pdf.Contains("(4,553.90) Tj"),
            "the actuator prints USD 1,240.00, then ~ AED 4,553.90 at the quote's rate, then VAT RC");
        Assert(pdf.Contains("(VAT 0%) Tj"), "the zero-rated certificate and other charges say VAT 0%");
        // The "~ AED" figure under the price, the VAT on the line under that, both at the cell's left edge.
        var tag = TextAt(pdf, "VAT RC");
        var conv = TextAt(pdf, "~ AED", pdf.LastIndexOf("(~ AED) Tj", pdf.IndexOf("(VAT RC) Tj", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert(Math.Abs(tag.X - conv.X) < 0.01 && Math.Abs(conv.Y - tag.Y - 8.5) < 0.01,
            $"the VAT sits on its own line below ~ AED; got VAT at {tag.X},{tag.Y} and ~ AED at {conv.X},{conv.Y}");
        Assert(pdf.Contains("(200.00) Tj") && pdf.Contains("(734.50) Tj") && pdf.Contains("(150.00) Tj") && pdf.Contains("(400.00) Tj"),
            "freight USD 200.00 ~ AED 734.50; other charges 150.00; discount 400.00");
        Assert(pdf.Contains("(18,407.80) Tj") && pdf.Contains("(19,292.30) Tj"), "after discount 18,407.80; taxable 19,292.30");
        Assert(!pdf.Contains("(Mixed) Tj") && pdf.Contains("(5%) Tj") && pdf.Contains("(450.00) Tj"), "the VAT row is 5% and the VAT charged, 450.00");
        Assert(pdf.Contains("(Reverse Charge VAT) Tj") && pdf.Contains("(\\(492.12\\)) Tj"), "the reverse charge row, in brackets: (492.12)");
        Assert(pdf.Contains("(Exchange Rate) Tj") && pdf.Contains("(1 USD = 3.6725 AED) Tj"), "the rate the quote used");
        Assert(pdf.Contains("(Payable in) Tj") && pdf.Contains("(AED 9,900.00 + USD 2,680.00) Tj"), "and what it is paid in");
        Assert(pdf.Contains("(19,742.30) Tj") && pdf.Contains("(952.50) Tj") && pdf.Contains("(20,002.50) Tj"), "both totals, and the plain vendor's VAT as ever");
        Assert(!pdf.Contains("~ AED 19") && !pdf.Contains("\u2248"), "totals stay in the quote's currency with nothing in front");

        // A sheet where no quote needs them has none of the new rows.
        var plainOnly = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), new List<RequestForQuotation> { plain }, "x"));
        Assert(!plainOnly.Contains("Reverse Charge VAT") && !plainOnly.Contains("Exchange Rate") && !plainOnly.Contains("Payable in") && !plainOnly.Contains("(~ AED) Tj"),
            "a plain quote's sheet has no rate, reverse-charge or payable rows and no notes");

        // A wholly reverse-charge quote beside the mixed one: "RC -" in the VAT row, its amount in the RC row.
        var (prR, rfqsR) = Charged("AED", vat: "RC");
        var mixed = WorkedExample().Gulf;
        foreach (var line in mixed.Items) line.PrItemId = null;
        var withRc = Latin1(PcrPdfExporter.GeneratePdf(prR, Pcr(prR), new List<RequestForQuotation> { rfqsR[0], mixed }, "x"));
        Assert(withRc.Contains("(Reverse Charge VAT) Tj") && withRc.Contains("(\\(59.00\\)) Tj"), "the wholly-RC quote's (59.00) moves to the RC row");

        // A charge in a currency the quote has no rate for prints as typed, and says nothing it cannot work out.
        gulf.OtherChargesCurrency = "EUR";
        var noRate = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), new List<RequestForQuotation> { gulf }, "x"));
        Assert(noRate.Contains("(EUR) Tj") && noRate.Contains("(150.00) Tj"), "a EUR charge with no rate still prints EUR 150.00");
    }

    /// <summary>"Show local equivalent" on: a line in another currency converts at the quote's own saved rate,
    /// never Settings' - else the sheet disagrees with its own totals. A quote-currency figure uses the quote's
    /// rate for the local currency whenever it has one.</summary>
    private static void LocalLineUsesQuoteRate()
    {
        var (pr, gulf, _) = WorkedExample("3.70");
        var conv = new PcrCurrencyConversionOptions(true, "AED", new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["USD"] = 3.6725m });
        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), new List<RequestForQuotation> { gulf }, "x", null, null, conv));
        Assert(pdf.Contains("(4,588.00) Tj") && !pdf.Contains("(4,553.90) Tj"), "the actuator converts at the quote's 3.70 (4,588.00), not Settings' 3.6725");
        Assert(pdf.Contains("(740.00) Tj") && pdf.Contains("(1 USD = 3.7 AED) Tj"), "and so does the freight (740.00), at the printed rate");

        // EUR quote with an AED line, 1 AED = 0.25 EUR: total EUR 1,081.50 is AED 4,326.00 at the quote's rate.
        var (pe, re) = Charged("EUR");
        re[0].Items[1].Currency = "AED";
        re[0].Rates = "AED=0.25";
        Assert(re[0].DisplayTotalAmount == 1081.50m, $"the EUR quote totals 1,081.50; got {re[0].DisplayTotalAmount}");
        var eur = Latin1(PcrPdfExporter.GeneratePdf(pe, Pcr(pe), re, "x", null, null, AedAt(4.2m)));
        Assert(eur.Contains("(4,326.00) Tj") && !eur.Contains("(4,542.30) Tj"), "its total converts at the quote's own rate, not Settings' 4.2");
        Assert(eur.Contains("(~ EUR) Tj") && eur.Contains("(12.50) Tj"), "the AED line says what it is in EUR (12.50), and is not converted twice");
    }

    /// <summary>The worked example's sheet read back: the printed lines at the printed rate make the printed
    /// Total Excl. VAT, and every row below follows from the ones above it.</summary>
    private static void PrintedFiguresAddUp()
    {
        var (pr, gulf, _) = WorkedExample();
        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), new List<RequestForQuotation> { gulf }, "x"));
        var tokens = System.Text.RegularExpressions.Regex.Matches(pdf, @"\(((?:[^()\\]|\\.)*)\) Tj")
            .Select(m => m.Groups[1].Value.Replace("\\(", "(").Replace("\\)", ")")).ToList();
        static decimal? Money(string t) => System.Text.RegularExpressions.Regex.IsMatch(t, @"^\(?[\d,]+\.\d\d\)?$")
            ? decimal.Parse(t.Trim('(', ')'), NumberStyles.Number, CultureInfo.InvariantCulture) : null;
        var rateText = tokens.Single(t => t.StartsWith("1 USD = ", StringComparison.Ordinal));
        var rate = decimal.Parse(rateText["1 USD = ".Length..].Replace(" AED", ""), CultureInfo.InvariantCulture);

        var labels = new[] { "Total Price Excl. VAT", "Discount", "Total Price Excl. VAT After Discount", "Freight/Shipping Charges",
            "Other Charges", "Taxable Amount", "VAT", "Reverse Charge VAT", "Total Price Incl. VAT", "Payable in", "Exchange Rate", "Payment Terms" };
        var start = tokens.IndexOf(labels[0]);
        Assert(start > 0, "the summary rows print");
        var at = labels.Select(l => tokens.IndexOf(l, start)).ToArray();
        Assert(at.All(i => i >= start) && at.Zip(at.Skip(1)).All(p => p.First < p.Second), "every summary row prints, in order: " + string.Join(",", at));
        // A row's figure in the quote's currency: the "~ AED" one when the row prints its own currency first.
        decimal Row(string label)
        {
            var k = Array.IndexOf(labels, label);
            var cells = tokens.GetRange(at[k] + 1, at[k + 1] - at[k] - 1);
            var approx = cells.IndexOf("~ AED");
            return cells.Skip(approx + 1).Select(Money).First(m => m.HasValue)!.Value;
        }

        decimal lines = 0m, qty = 0m;
        for (var i = 0; i < pr.Items.Count; i++)
        {
            var name = tokens.IndexOf(pr.Items[i].ItemName);
            var end = i + 1 < pr.Items.Count ? tokens.IndexOf(pr.Items[i + 1].ItemName) : start;
            var cells = tokens.GetRange(name + 1, end - name - 1);
            var price = cells.Select(Money).First(m => m.HasValue)!.Value;
            var inUsd = cells.IndexOf("USD") is var u && u >= 0 && u < cells.FindIndex(c => Money(c) == price);
            lines += pr.Items[i].Quantity * price * (inUsd ? rate : 1m);
            qty += pr.Items[i].Quantity;
        }
        var excl = Row("Total Price Excl. VAT");
        Assert(Math.Abs(lines - excl) <= 0.005m * qty, $"the printed lines at the printed rate make Total Excl. VAT; {lines} vs {excl}");
        Assert(excl - Row("Discount") == Row("Total Price Excl. VAT After Discount"), "less the discount is the After Discount row");
        Assert(Row("Total Price Excl. VAT After Discount") + Row("Freight/Shipping Charges") + Row("Other Charges") == Row("Taxable Amount"),
            $"plus freight (~ AED) and other charges is the Taxable row; {Row("Freight/Shipping Charges")} + {Row("Other Charges")} -> {Row("Taxable Amount")}");
        Assert(Row("Taxable Amount") + Row("VAT") == Row("Total Price Incl. VAT"), "plus VAT is the total");
    }

    /// <summary>The spreadsheet's side of <see cref="ChargesInTheirOwnCurrency"/>: the same notes as the cell's
    /// second line, and the same three rows.</summary>
    private static void ChargesInTheirOwnCurrencySheet()
    {
        var (pr, gulf, plain) = WorkedExample();
        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), new List<RequestForQuotation> { gulf, plain }, "x"));
        Assert(sheet.Contains("USD 1,240.00\n~ AED 4,553.90\nVAT RC"), "the actuator: USD 1,240.00, then ~ AED 4,553.90, then VAT RC");
        Assert(sheet.Contains("AED 300.00\nVAT 0%"), "the certificate says VAT 0%");
        Assert(sheet.Contains("USD 200.00\n~ AED 734.50\nVAT RC") && sheet.Contains("AED 150.00\nVAT 0%"), "freight and other charges print in their own currency and VAT");
        // A three-line cell's row is one line taller than a two-line one.
        double Ht(string text) => double.Parse(System.Text.RegularExpressions.Regex.Match(sheet,
            $@"<row r=""\d+"" ht=""([\d.]+)""[^>]*>(?:(?!</row>).)*{System.Text.RegularExpressions.Regex.Escape(text)}",
            System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value, CultureInfo.InvariantCulture);
        Assert(Ht("Actuator") - Ht("Certificate") == 16 && Ht("Freight/Shipping Charges") - Ht("Other Charges") == 16,
            $"rows grow by a line for the VAT line; got {Ht("Actuator")} vs {Ht("Certificate")}, {Ht("Freight/Shipping Charges")} vs {Ht("Other Charges")}");
        Assert(sheet.Contains("<v>18407.8") && sheet.Contains("<v>19292.3") && sheet.Contains("<v>450") && sheet.Contains("<v>19742.3"),
            "after discount, taxable, VAT and total are numbers in AED");
        Assert(!sheet.Contains(">Mixed<") && sheet.Contains(">Reverse Charge VAT<") && sheet.Contains("<v>492.115"), "the reverse charge has its own row");
        Assert(sheet.Contains(">Exchange Rate<") && sheet.Contains("1 USD = 3.6725 AED"), "the rate row");
        Assert(sheet.Contains(">Payable in<") && sheet.Contains("AED 9,900.00 + USD 2,680.00"), "the payable row");
        Assert(sheet.Contains("<v>20002.5") && sheet.Contains("<v>952.5"), "the plain vendor's VAT and total as ever");
        foreach (var label in new[] { "Reverse Charge VAT", "Payable in", "Exchange Rate" })
        {
            var row = System.Text.RegularExpressions.Regex.Match(sheet, $@"<row [^>]*>(?:(?!</row>).)*>{label}<(?:(?!</row>).)*</row>",
                System.Text.RegularExpressions.RegexOptions.Singleline).Value;
            Assert(System.Text.RegularExpressions.Regex.Matches(row, @"<t[^>]*>-</t>").Count == 1, $"the plain vendor shows - in the {label} row");
        }
        AssertWellFormed(sheet);

        var plainOnly = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), new List<RequestForQuotation> { plain }, "x"));
        Assert(!plainOnly.Contains("Reverse Charge VAT") && !plainOnly.Contains("Exchange Rate") && !plainOnly.Contains("Payable in") && !plainOnly.Contains("~ "),
            "a plain quote's sheet has none of it");

        var (pr2, gulf2, _) = WorkedExample("3.70");
        var conv = new PcrCurrencyConversionOptions(true, "AED", new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["USD"] = 3.6725m });
        var local = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr2, Pcr(pr2), new List<RequestForQuotation> { gulf2 }, "x", null, conv));
        Assert(local.Contains("~ AED 4,588.00") && !local.Contains("~ AED 4,553.90"), "with local on, the actuator converts at the quote's 3.70");
        AssertWellFormed(local);
    }

    /// <summary><see cref="PrintedFiguresAddUp"/> on the spreadsheet's values.</summary>
    private static void PrintedFiguresAddUpSheet()
    {
        var (pr, gulf, _) = WorkedExample();
        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), new List<RequestForQuotation> { gulf }, "x"));
        var rows = System.Text.RegularExpressions.Regex.Matches(sheet, @"<row r=""(\d+)""[^>]*>(.*?)</row>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => m.Groups[2].Value).ToList();
        string Label(string row) => System.Text.RegularExpressions.Regex.Match(row, @"<c r=""B\d+""[^>]*><is><t[^>]*>([^<]*)</t>").Groups[1].Value;
        string Cell(string row, string style) => System.Text.RegularExpressions.Regex.Match(row,
            $@"<c r=""[A-Z]+\d+"" s=""{style}""(?: t=""inlineStr"")?>(?:<v>([^<]*)</v>|<is><t[^>]*>([^<]*)</t>)").Groups is var g && g[1].Success ? g[1].Value : g[2].Value;
        static decimal Figure(string cell)
        {
            if (decimal.TryParse(cell, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) return n;
            var at = cell.IndexOf("~ AED ", StringComparison.Ordinal);
            var m = System.Text.RegularExpressions.Regex.Match(at >= 0 ? cell[(at + 6)..] : cell, @"[\d,]+\.\d\d");
            return decimal.Parse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture);
        }
        string Row(string label) => rows.Single(r => Label(r) == label);
        var rateCell = Cell(Row("Exchange Rate"), "10");
        var rate = decimal.Parse(rateCell["1 USD = ".Length..].Replace(" AED", ""), CultureInfo.InvariantCulture);

        decimal lines = 0m, qty = 0m;
        foreach (var item in pr.Items)
        {
            var price = Cell(Row(item.ItemName), "7");
            var usd = price.StartsWith("USD ", StringComparison.Ordinal);
            var amount = usd ? decimal.Parse(System.Text.RegularExpressions.Regex.Match(price, @"[\d,]+\.\d\d").Value, NumberStyles.Number, CultureInfo.InvariantCulture) : Figure(price);
            lines += item.Quantity * amount * (usd ? rate : 1m);
            qty += item.Quantity;
        }
        decimal Sum(string label) => Figure(Cell(Row(label), "9"));
        Assert(Math.Abs(lines - Sum("Total Price Excl. VAT")) <= 0.005m * qty, $"the sheet's lines at its rate make Total Excl. VAT; {lines} vs {Sum("Total Price Excl. VAT")}");
        Assert(Sum("Total Price Excl. VAT") - Sum("Discount") == Sum("Total Price Excl. VAT After Discount"), "less the discount is After Discount");
        Assert(Sum("Total Price Excl. VAT After Discount") + Sum("Freight/Shipping Charges") + Sum("Other Charges") == Sum("Taxable Amount"), "plus the charges is Taxable");
        Assert(Sum("Taxable Amount") + Sum("VAT") == Sum("Total Price Incl. VAT"), "plus VAT is the total");
    }

    private static (PurchaseRequisition, List<RequestForQuotation>) Mixed()
    {
        var pr = NewPr(("A", 10m), ("B", 4m));
        var alpha = Rfq(pr, "Alpha", "EUR", Line(pr.Items[0], 120m, 10m), Line(pr.Items[1], 45m, null));
        var beta = Rfq(pr, "Beta", "AED", Line(pr.Items[0], 500m, null), Line(pr.Items[1], 100m, 20m));
        return (pr, new List<RequestForQuotation> { alpha, beta });
    }

    private static PcrCurrencyConversionOptions AedAt(decimal eurRate, bool show = true) =>
        new(show, "AED", new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["EUR"] = eurRate,
            ["KWD"] = eurRate,
        });

    // A payment term / warranty too long for the vendor's column wraps onto more lines in both
    // exports - never shrunk to nothing, never run across into the next vendor.
    private static void LongTermsWrapInsteadOfOverflowing()
    {
        var pr = NewPr(("A", 1m));
        var a = Rfq(pr, "Alpha", "AED", Line(pr.Items[0], 10m, null));
        var b = Rfq(pr, "Beta", "AED", Line(pr.Items[0], 12m, null));
        a.Warranty = new string('e', 300);
        b.PaymentTerms = string.Join(" ", Enumerable.Repeat("30% advance, 60% on delivery,", 8));
        var rfqs = new List<RequestForQuotation> { a, b };

        var pdf = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), rfqs, "x"));
        var runs = System.Text.RegularExpressions.Regex.Matches(pdf, @"\((e{10,})\) Tj").Select(m => m.Groups[1].Length).ToList();
        Assert(runs.Count >= 2 && runs.Sum() == 300, $"the 300-character warranty is split over several lines with nothing lost; got {string.Join("+", runs)}");
        Assert(runs.Max() < 150, $"no line of the warranty is wider than the column; longest has {runs.Max()} characters");
        Assert(pdf.Contains("30% advance"), "a long payment term still prints");

        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), rfqs, "x"));
        Assert(sheet.Contains($"-{pr.PrType.ToUpperInvariant().Replace("&", "&amp;")}</t>") && pdf.Contains($"-{pr.PrType.ToUpperInvariant()})"),
            "both titles end in the PR type, in capitals");
        Assert(System.Text.RegularExpressions.Regex.IsMatch(sheet, @"<col min=""2"" max=""2"" width=""\d+"""),
            "the Item Description column has a real width (an unfilled placeholder hides it in Excel)");
        var rows =System.Text.RegularExpressions.Regex.Matches(sheet, @"<row r=""\d+"" ht=""(\d+)""[^>]*>(?:(?!</row>).)*?>(Payment Terms|Warranty)<", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert(rows.Count == 2 && rows.All(m => int.Parse(m.Groups[1].Value) > 20), "both rows are taller than one line in the spreadsheet");

        // Room to spare (two vendors): a long but ordinary warranty widens its own column and
        // prints on one line. Five vendors share the page with nothing spare: it wraps instead.
        const string warranty = "Twelve months from commissioning against manufacturing defects";
        List<RequestForQuotation> Vendors(int n)
        {
            var list = Enumerable.Range(0, n).Select(k => Rfq(pr, "V" + k, "AED", Line(pr.Items[0], 10m + k, null))).ToList();
            list[0].Warranty = warranty;
            return list;
        }
        var few = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), Vendors(2), "x"));
        var many = Latin1(PcrPdfExporter.GeneratePdf(pr, Pcr(pr), Vendors(5), "x"));
        Assert(few.Contains("(" + warranty + ") Tj"), "with two vendors the warranty column widens and the text stays on one line");
        Assert(!many.Contains("(" + warranty + ") Tj") && many.Contains("(Twelve months"), "with five vendors it wraps instead of widening");
        var fewSheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), Vendors(2), "x"));
        var manySheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(pr, Pcr(pr), Vendors(5), "x"));
        Assert(System.Text.RegularExpressions.Regex.Matches(fewSheet, @"<col min=""5"" max=""5"" width=""(\d+)""").Single().Groups[1].Value != "18", "the spreadsheet widens that vendor's column with two vendors");
        Assert(System.Text.RegularExpressions.Regex.Matches(manySheet, @"<col min=""5"" max=""5"" width=""(\d+)""").Single().Groups[1].Value == "18", "and keeps it standard with five");
    }

    // An item name prints in full in both exports - the row grows to fit. Only a name taller than a
    // whole page (PDF) or Excel's own row limit is cut, and the PDF says so with " ..".
    private static void LongItemNamesShowInFull()
    {
        string Spec(int lines) => string.Join("\n", Enumerable.Range(0, lines).Select(k => "SPEC LINE " + k));
        List<RequestForQuotation> Quotes(PurchaseRequisition p) => new() { Rfq(p, "Alpha", "AED", Line(p.Items[0], 10m, null)) };

        var tall = NewPr((Spec(30), 1m), ("SHORT", 1m));
        var pdf = Latin1(PcrPdfExporter.GeneratePdf(tall, Pcr(tall), Quotes(tall), "x"));
        Assert(Enumerable.Range(0, 30).All(k => pdf.Contains("(SPEC LINE " + k + ") Tj")), "all 30 lines of a tall item name print in the PDF");
        Assert(!pdf.Contains(" ..) Tj"), "and none of them is cut with an ellipsis");

        var sheet = ReadSheetXml(PcrExcelExporter.GenerateExcel(tall, Pcr(tall), Quotes(tall), "x"));
        Assert(sheet.Contains("SPEC LINE 29"), "the spreadsheet cell carries every line");
        var row = System.Text.RegularExpressions.Regex.Match(sheet, @"<row r=""\d+"" ht=""(\d+)""[^>]*>(?:(?!</row>).)*?SPEC LINE 0", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert(row.Success && int.Parse(row.Groups[1].Value) is > 300 and <= 409, $"its row is tall, but never past Excel's 409 pt limit; got {(row.Success ? row.Groups[1].Value : "none")}");

        // Longer than any page can hold: still builds, and says it was cut.
        var huge = NewPr((Spec(400), 1m));
        var hugePdf = Latin1(PcrPdfExporter.GeneratePdf(huge, Pcr(huge), Quotes(huge), "x"));
        Assert(hugePdf.Contains(" ..) Tj") && hugePdf.Contains("(SPEC LINE 0) Tj"), "a name taller than a page ends in an ellipsis instead of running off it");
        Assert(PcrPdfExporter.GeneratePdf(huge, Pcr(huge), Quotes(huge), "x", new PcrPdfOptions { LayoutMode = PdfLayoutMode.ShrinkToFit }, null, null).Length > 1000,
            "and fit-to-one-page copes with it too");

        // A part number with no break point is split across lines, not cut.
        var wide = NewPr((new string('x', 400), 1m));
        var widePdf = Latin1(PcrPdfExporter.GeneratePdf(wide, Pcr(wide), Quotes(wide), "x"));
        var runs = System.Text.RegularExpressions.Regex.Matches(widePdf, @"\((x{10,})\) Tj").Select(m => m.Groups[1].Length).ToList();
        Assert(runs.Sum() == 400 && runs.Count >= 2, $"an unbroken 400-character name is split with nothing lost; got {string.Join("+", runs)}");
    }
    private static PurchaseRequisition NewPr(params (string Name, decimal Qty)[] items)
    {
        var pr = new PurchaseRequisition { Id = Guid.NewGuid(), PrNo = "PR-DISCOUNT-CHECK", Description = "discount check", Requestor = "check" };
        var sort = 0;
        foreach (var (name, qty) in items)
            pr.Items.Add(new PrItem { Id = Guid.NewGuid(), PrId = pr.Id, ItemName = name, Quantity = qty, Unit = "NOS", SortOrder = sort++ });
        return pr;
    }

    private static PriceComparisonRequest Pcr(PurchaseRequisition pr) =>
        new() { Id = Guid.NewGuid(), PrId = pr.Id, PcrNo = "PCR-DISCOUNT-CHECK", CreatedAt = DateTime.Now };

    private static RequestForQuotation Rfq(PurchaseRequisition pr, string vendor, string currency, params RfqItem[] lines)
    {
        var rfq = new RequestForQuotation
        {
            Id = Guid.NewGuid(), PrId = pr.Id, RfqNo = "RFQ-DSC-" + vendor.Replace(' ', '-'), Vendor = vendor,
            Currency = currency, VatType = "5%", Status = RfqStatus.QuoteReceived, QuoteReceivedDate = DateTime.Today
        };
        foreach (var line in lines) rfq.Items.Add(line);
        return rfq;
    }

    private static RfqItem Line(PrItem item, decimal? price, decimal? discount, bool quoted = true) => new()
    {
        Id = Guid.NewGuid(), PrItemId = item.Id, ItemName = item.ItemName, Quantity = item.Quantity, Unit = item.Unit,
        IsQuoted = quoted, QuotedUnitPrice = price, Discount = discount
    };

    private static string ReadSheetXml(byte[] xlsx)
    {
        using var ms = new MemoryStream(xlsx);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }

    // Excel refuses a file it cannot parse, so well-formed XML is the floor for every sheet.
    private static void AssertWellFormed(string xml)
    {
        try { System.Xml.Linq.XDocument.Parse(xml); }
        catch (Exception ex) { throw new InvalidOperationException("PCR DISCOUNT: the worksheet is not well-formed XML: " + ex.Message); }
    }

    private static string Latin1(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    /// <summary>Where the PDF draws <paramref name="text"/> (the first time after <paramref name="from"/>).</summary>
    private static (double X, double Y) TextAt(string pdf, string text, int from = 0)
    {
        var at = pdf.IndexOf($"({text}) Tj", Math.Max(0, from), StringComparison.Ordinal);
        if (at < 0) return (double.NaN, double.NaN);
        var td = pdf.LastIndexOf(" Td", at, StringComparison.Ordinal);
        var start = pdf.LastIndexOf('\n', td) + 1;
        var xy = pdf[start..td].Trim().Split(' ');
        return (double.Parse(xy[0], CultureInfo.InvariantCulture), double.Parse(xy[1], CultureInfo.InvariantCulture));
    }

    private static int Count(string haystack, string needle)
    {
        int count = 0, at = 0;
        while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { count++; at += needle.Length; }
        return count;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("PCR DISCOUNT: " + message);
    }
}
