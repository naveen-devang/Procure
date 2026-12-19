using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Procure.Models;

namespace Procure.Services.Export
{
    public static class PcrExcelExporter
    {
        public static byte[] GenerateExcel(
            PurchaseRequisition pr,
            PriceComparisonRequest pcr,
            IReadOnlyList<RequestForQuotation> selectedRfqs,
            string remarks,
            IReadOnlyList<PrItem>? selectedItems = null,
            PcrCurrencyConversionOptions? conversion = null)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                // 1. [Content_Types].xml
                AddContentTypes(archive);

                // 2. _rels/.rels
                AddRootRels(archive);

                // 3. xl/_rels/workbook.xml.rels
                AddWorkbookRels(archive);

                // 4. xl/styles.xml
                AddStyles(archive);

                // 5. xl/worksheets/sheet1.xml - first, because the workbook names its heading rows
                // as print titles and only the sheet knows which rows those are.
                var headingRow = AddWorksheet(archive, pr, pcr, selectedRfqs, remarks, selectedItems, conversion);

                // 6. xl/workbook.xml
                AddWorkbook(archive, selectedRfqs.Count > PcrPdfExporter.FullSizeSupplierLimit ? headingRow : 0);
            }

            return ms.ToArray();
        }

        private static void AddContentTypes(ZipArchive archive)
        {
            var entry = archive.CreateEntry("[Content_Types].xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Types xmlns=""http://schemas.openxmlformats.org/package/2006/content-types"">
    <Default Extension=""rels"" ContentType=""application/vnd.openxmlformats-package.relationships+xml""/>
    <Default Extension=""xml"" ContentType=""application/xml""/>
    <Override PartName=""/xl/workbook.xml"" ContentType=""application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml""/>
    <Override PartName=""/xl/worksheets/sheet1.xml"" ContentType=""application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml""/>
    <Override PartName=""/xl/styles.xml"" ContentType=""application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml""/>
</Types>");
        }

        private static void AddRootRels(ZipArchive archive)
        {
            var entry = archive.CreateEntry("_rels/.rels");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
    <Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"" Target=""xl/workbook.xml""/>
</Relationships>");
        }

        private static void AddWorkbookRels(ZipArchive archive)
        {
            var entry = archive.CreateEntry("xl/_rels/workbook.xml.rels");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
    <Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"" Target=""worksheets/sheet1.xml""/>
    <Relationship Id=""rId2"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"" Target=""styles.xml""/>
</Relationships>");
        }

        /// <param name="printTitleRow">The first of the two table heading rows to repeat at the top of
        /// every printed page, or 0 for none.</param>
        private static void AddWorkbook(ZipArchive archive, int printTitleRow)
        {
            var entry = archive.CreateEntry("xl/workbook.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            var titles = printTitleRow > 0
                ? $@"
    <definedNames>
        <definedName name=""_xlnm.Print_Titles"" localSheetId=""0"">'Price Comparison'!${printTitleRow}:${printTitleRow + 1}</definedName>
    </definedNames>"
                : string.Empty;
            writer.Write($@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<workbook xmlns=""http://schemas.openxmlformats.org/spreadsheetml/2006/main"" xmlns:r=""http://schemas.openxmlformats.org/officeDocument/2006/relationships"">
    <sheets>
        <sheet name=""Price Comparison"" sheetId=""1"" r:id=""rId1""/>
    </sheets>{titles}
</workbook>");
        }

        private static void AddStyles(ZipArchive archive)
        {
            var entry = archive.CreateEntry("xl/styles.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<styleSheet xmlns=""http://schemas.openxmlformats.org/spreadsheetml/2006/main"">
    <numFmts count=""1"">
        <numFmt numFmtId=""164"" formatCode=""#,##0.00""/>
    </numFmts>
    <fonts count=""6"">
        <font><name val=""Calibri""/><sz val=""10""/></font>
        <font><b/><name val=""Calibri""/><sz val=""10""/></font>
        <font><b/><name val=""Calibri""/><sz val=""15""/></font>
        <font><b/><name val=""Calibri""/><sz val=""11""/></font>
        <font><b/><name val=""Calibri""/><sz val=""9.5""/></font>
        <font><i/><name val=""Calibri""/><sz val=""10""/></font>
    </fonts>
    <fills count=""4"">
        <fill><patternFill patternType=""none""/></fill>
        <fill><patternFill patternType=""gray125""/></fill>
        <fill><patternFill patternType=""solid""><fgColor rgb=""FFF2F4F7""/></patternFill></fill>
        <fill><patternFill patternType=""solid""><fgColor rgb=""FFE8EDF5""/></patternFill></fill>
    </fills>
    <borders count=""2"">
        <border>
            <left/><right/><top/><bottom/><diagonal/>
        </border>
        <border>
            <left style=""thin""><color rgb=""FF000000""/></left>
            <right style=""thin""><color rgb=""FF000000""/></right>
            <top style=""thin""><color rgb=""FF000000""/></top>
            <bottom style=""thin""><color rgb=""FF000000""/></bottom>
            <diagonal/>
        </border>
    </borders>
    <cellStyleXfs count=""1"">
        <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""0""/>
    </cellStyleXfs>
    <cellXfs count=""14"">
        <!-- 0: Default Normal -->
        <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""0"" xfId=""0""/>
        <!-- 1: Document Title Bold 15pt -->
        <xf numFmtId=""0"" fontId=""2"" fillId=""0"" borderId=""0"" xfId=""0""><alignment horizontal=""center"" vertical=""center""/></xf>
        <!-- 2: Meta Header Bold -->
        <xf numFmtId=""0"" fontId=""1"" fillId=""0"" borderId=""0"" xfId=""0""><alignment vertical=""center""/></xf>
        <!-- 3: Table Header Supplier Name (Bold 11pt, Light Fill, Border, Center) -->
        <xf numFmtId=""0"" fontId=""3"" fillId=""2"" borderId=""1"" xfId=""0"" applyFont=""1"" applyFill=""1"" applyBorder=""1""><alignment horizontal=""center"" vertical=""center"" wrapText=""1""/></xf>
        <!-- 4: Table Subheader (Bold 9.5pt, Light Fill, Border, Center) -->
        <xf numFmtId=""0"" fontId=""4"" fillId=""2"" borderId=""1"" xfId=""0"" applyFont=""1"" applyFill=""1"" applyBorder=""1""><alignment horizontal=""center"" vertical=""center""/></xf>
        <!-- 5: Table Text Cell (Regular, Border, Left) -->
        <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""1"" xfId=""0"" applyBorder=""1""><alignment horizontal=""left"" vertical=""center"" wrapText=""1""/></xf>
        <!-- 6: Table Center Cell (Regular, Border, Center) -->
        <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""1"" xfId=""0"" applyBorder=""1""><alignment horizontal=""center"" vertical=""center"" wrapText=""1""/></xf>
        <!-- 7: Table Currency / Number Cell (Regular, Border, Right, #,##0.00) -->
        <xf numFmtId=""164"" fontId=""0"" fillId=""0"" borderId=""1"" xfId=""0"" applyNumberFormat=""1"" applyBorder=""1""><alignment horizontal=""right"" vertical=""center"" wrapText=""1""/></xf>
        <!-- 8: Summary Row Label (Bold 10pt, Border, Left) -->
        <xf numFmtId=""0"" fontId=""1"" fillId=""0"" borderId=""1"" xfId=""0"" applyFont=""1"" applyBorder=""1""><alignment horizontal=""left"" vertical=""center""/></xf>
        <!-- 9: Summary Row Value (Bold 10pt, Border, Right, #,##0.00) -->
        <xf numFmtId=""164"" fontId=""1"" fillId=""0"" borderId=""1"" xfId=""0"" applyNumberFormat=""1"" applyFont=""1"" applyBorder=""1""><alignment horizontal=""right"" vertical=""center"" wrapText=""1""/></xf>
        <!-- 10: Summary Row Center Value (Bold 10pt, Border, Center) -->
        <xf numFmtId=""0"" fontId=""1"" fillId=""0"" borderId=""1"" xfId=""0"" applyFont=""1"" applyBorder=""1""><alignment horizontal=""center"" vertical=""center"" wrapText=""1""/></xf>
        <!-- 11: Signature Box Title (Bold 10pt, Fill, Border, Center) -->
        <xf numFmtId=""0"" fontId=""1"" fillId=""3"" borderId=""1"" xfId=""0"" applyFont=""1"" applyFill=""1"" applyBorder=""1""><alignment horizontal=""center"" vertical=""center""/></xf>
        <!-- 12: Signature Box Space (Border, Center) -->
        <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""1"" xfId=""0"" applyBorder=""1""><alignment horizontal=""center"" vertical=""center""/></xf>
        <!-- 13: Remarks Cell (Font 1, Left) -->
        <xf numFmtId=""0"" fontId=""1"" fillId=""0"" borderId=""0"" xfId=""0""><alignment horizontal=""left"" vertical=""top"" wrapText=""1""/></xf>
    </cellXfs>
</styleSheet>");
        }

        // Excel's maximum row height in points.
        private const int MaxExcelRowHeight = 409;

        // No live text measurement is available in this hand-written OOXML writer, so wrapping is
        // estimated from character count against the column's own fixed width (set in <cols>
        // above) rather than measured pixel-for-pixel - close enough to size the row, since Excel's
        // own wrapText does the real wrapping once the row is tall enough to show it. Hard line
        // breaks in the text (a spec pasted from one Excel cell) each start a fresh line before the
        // soft-wrap estimate runs, so a multi-line name grows the row DOWN, not the column across.
        private static int EstimateWrappedLineCount(string text, int charsPerLine, int maxLines)
        {
            if (string.IsNullOrEmpty(text)) return 1;
            var hard = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int total = 0;
            foreach (var seg in hard)
            {
                total += Math.Max(1, (int)Math.Ceiling(seg.Length / (double)Math.Max(1, charsPerLine)));
            }
            return Math.Clamp(total, 1, maxLines);
        }

        // The item name goes into an inlineStr cell that has wrapText on: normalise CRLF so Excel
        // shows the hard breaks, turn tabs into spaces, drop other control chars, and trim - with
        // xml:space="preserve" on the <t> so a leading/trailing space is not eaten either.
        private static string NormalizeCellText(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var normalised = value.Replace("\r\n", "\n").Replace('\r', '\n');
            var sb = new StringBuilder(normalised.Length);
            foreach (var c in normalised)
            {
                if (c == '\n' || c >= ' ') sb.Append(c);
                else if (c == '\t') sb.Append(' ');
                // other C0 control chars: dropped
            }
            return sb.ToString().Trim();
        }

        // Longest single line of a possibly multi-line name - drives the description column width so
        // a tall spec never widens the column.
        private static int LongestLineLength(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            return value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Max(l => l.Length);
        }

        /// <returns>The first table heading row (1-based).</returns>
        private static int AddWorksheet(
            ZipArchive archive,
            PurchaseRequisition pr,
            PriceComparisonRequest pcr,
            IReadOnlyList<RequestForQuotation> selectedRfqs,
            string remarks,
            IReadOnlyList<PrItem>? selectedItems,
            PcrCurrencyConversionOptions? conversion)
        {
            conversion ??= PcrCurrencyConversionOptions.Disabled;
            var entry = archive.CreateEntry("xl/worksheets/sheet1.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);

            int supplierCount = selectedRfqs.Count;
            // Columns: A (Sl No), B (Item Description), C (PR Quantity), then a Qty + Unit Price pair
            // per supplier (that vendor's own quoted quantity can differ from the PR's - it's a real,
            // independently-editable RfqItem field, not just a copy of column C), then Last Price.
            int totalCols = 3 + (supplierCount * 2) + 1; // e.g. 3 + 10 + 1 = 14 cols (A through N)
            string lastColLetter = GetColumnLetter(totalCols);
            int VendorQtyCol(int i) => 4 + (i * 2);
            int VendorPriceCol(int i) => 4 + (i * 2) + 1;

            // Description column only widens as far as its own longest item name actually needs -
            // not simply however many (or few) vendor columns there are, which used to hand a short
            // name like "GYPSUM" the same oversized column as a genuinely long description. No live
            // text measurement is available in this hand-written writer, so character count against
            // the column's own width (set below) stands in for it - same idea as EstimateWrappedLineCount.
            // Still bounded both ways: never narrower than the old fixed 42, never so wide it crowds
            // vendor/price columns below a floor that would force a long vendor name into 5-6 wrapped lines.
            const int descColWidthFloor = 42;
            const int descColWidthCap = 70;
            const int vendorQtyColWidth = 10;
            const int vendorPriceColWidth = 18;
            var exportItems = (selectedItems ?? pr.Items)?.ToList() ?? new List<PrItem>();
            string MoneyText(string? currency, decimal amount)
            {
                var source = PcrCurrencyConversionOptions.Normalize(currency);
                var text = $"{source} {amount:N2}";
                return conversion.TryConvert(source, amount, out var local)
                    ? $"{text}\n~ {conversion.LocalCurrency} {local:N2}"
                    : text;
            }
            // quote/ownVat: the cell's second line (PcrNotes.For) - its own VAT, what it is in its quote's
            // currency, or its local equivalent at the quote's own rate.
            string MoneyCell(string column, int row, string? currency, decimal amount, bool rowTwoLines, int style = 7,
                decimal? listAmount = null, bool bracket = false, bool showCurrency = false,
                RequestForQuotation? quote = null, string? ownVat = null)
            {
                var note = rowTwoLines ? PcrNotes.For(quote, currency, ownVat, amount, conversion) : null;
                // Reverse-charge VAT: reported, not paid - the brackets say so, which makes it text.
                if (bracket)
                {
                    var text = $"({amount:N2})";
                    if (note is { Label: not null } vatNote)
                        text += "\n" + vatNote.Text(parens: true);
                    return $@"
            <c r=""{column}{row}"" s=""{style}"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(text)}</t></is></c>";
                }

                // A discounted price: the list price struck through on the first line, the price
                // paid under it, then the local equivalent of the price paid (MoneyText).
                if (listAmount.HasValue && listAmount.Value > amount)
                {
                    var listLine = $"{PcrCurrencyConversionOptions.Normalize(currency)} {listAmount.Value:N2}";
                    var paidLines = $"{PcrCurrencyConversionOptions.Normalize(currency)} {amount:N2}" + (note is { } paidNote ? "\n" + paidNote.Text() : string.Empty);
                    return $@"
            <c r=""{column}{row}"" s=""{style}"" t=""inlineStr""><is><r><rPr><strike/><sz val=""10""/><color rgb=""FF7A7A7A""/><rFont val=""Calibri""/></rPr><t xml:space=""preserve"">{EscapeXml(listLine)}</t></r><r><t xml:space=""preserve"">{EscapeXml("\n" + paidLines)}</t></r></is></c>";
                }

                var moneyText = $"{PcrCurrencyConversionOptions.Normalize(currency)} {amount:N2}";
                if (note is null && !(conversion.ShowLocalEquivalent && rowTwoLines))
                {
                    // A line priced in another currency than its column's heading says so in the cell.
                    if (showCurrency)
                        return $@"
            <c r=""{column}{row}"" s=""{style}"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(moneyText)}</t></is></c>";
                    return $@"
            <c r=""{column}{row}"" s=""{style}""><v>{amount.ToString(CultureInfo.InvariantCulture)}</v></c>";
                }

                return $@"
            <c r=""{column}{row}"" s=""{style}"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(moneyText + (note is { } n ? "\n" + n.Text() : string.Empty))}</t></is></c>";
            }
            bool RowNeedsConversion(IEnumerable<string?> currencies) =>
                PcrCurrencyConversion.RowNeedsTwoLines(conversion, currencies);
            var widestItemNameLength = exportItems.Count > 0 ? exportItems.Max(i => LongestLineLength(i.ItemName)) : 0;
            int descColWidth = Math.Clamp(widestItemNameLength + 4, descColWidthFloor, descColWidthCap);

            // A vendor whose payment terms / warranty / etc. run long widens its own Unit Price
            // column - but only while few vendors share the sheet (few vendors = room to spare); with
            // five or more every column keeps its width and the text wraps taller instead.
            int pairCharCap = supplierCount <= 2 ? 60 : supplierCount == 3 ? 45 : supplierCount == 4 ? 35
                : vendorQtyColWidth + vendorPriceColWidth;
            var vendorPriceColWidths = selectedRfqs.Select(rf => Math.Max(vendorPriceColWidth,
                Math.Min(new[] { rf.PaymentTerms, rf.Incoterms, rf.DeliveryLeadTime, rf.Warranty, rf.TechnicalApproval }
                    .Max(LongestLineLength) + 4, pairCharCap) - vendorQtyColWidth)).ToArray();

            var sb = new StringBuilder();
            sb.Append($@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<worksheet xmlns=""http://schemas.openxmlformats.org/spreadsheetml/2006/main"">
    <sheetViews>
        <sheetView tabSelected=""1"" workbookViewId=""0""/>
    </sheetViews>
    <sheetFormatPr defaultRowHeight=""18""/>
    <cols>
        <col min=""1"" max=""1"" width=""8"" customWidth=""1""/>
        <col min=""2"" max=""2"" width=""{descColWidth}"" customWidth=""1""/>
        <col min=""3"" max=""3"" width=""12"" customWidth=""1""/>");

            for (int i = 0; i < supplierCount; i++)
            {
                sb.Append($@"
        <col min=""{VendorQtyCol(i)}"" max=""{VendorQtyCol(i)}"" width=""{vendorQtyColWidth}"" customWidth=""1""/>
        <col min=""{VendorPriceCol(i)}"" max=""{VendorPriceCol(i)}"" width=""{vendorPriceColWidths[i]}"" customWidth=""1""/>");
            }
            sb.Append($@"
        <col min=""{totalCols}"" max=""{totalCols}"" width=""{vendorPriceColWidth}"" customWidth=""1""/>");

            sb.Append(@"
    </cols>
    <sheetData>");

            int r = 2; // Start row
            var merges = new List<string>();

            // 1. Title: PRICE COMPARISON-{Plant}-{PR TYPE}
            var title = PcrPdfExporter.Title(pr);
            sb.Append($@"
        <row r=""{r}"" ht=""28"">
            <c r=""B{r}"" s=""1"" t=""inlineStr""><is><t>{EscapeXml(title)}</t></is></c>
        </row>");
            merges.Add($"B{r}:{lastColLetter}{r}");
            r += 2;

            // 2. Metadata Header Rows (3 structured rows matching PDF layout)
            var collectiveNo = string.IsNullOrWhiteSpace(pcr.PcrNo) ? "-" : pcr.PcrNo;
            var dateStr = DateTime.Today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            // Raw string here — EscapeXml at the point of use escapes it exactly once.
            var reqFor = string.IsNullOrWhiteSpace(pr.RequestedFor) ? "-" : pr.RequestedFor.Trim();
            var prDisplay = PcrPdfExporter.FormatPrNumbers(pr);
            var rfqDisplay = PcrPdfExporter.FormatRfqNumbers(selectedRfqs);

            int rightCol = Math.Max(4, totalCols - 1);
            string rightColLetter = GetColumnLetter(rightCol);

            // Row 1: Date & Collective Number
            sb.Append($@"
        <row r=""{r}"" ht=""20"">
            <c r=""A{r}"" s=""2"" t=""inlineStr""><is><t>Date : {dateStr}</t></is></c>
            <c r=""{rightColLetter}{r}"" s=""2"" t=""inlineStr""><is><t>Collective Number : {EscapeXml(collectiveNo)}</t></is></c>
        </row>");
            if (totalCols > rightCol) merges.Add($"{rightColLetter}{r}:{lastColLetter}{r}");
            r++;

            // Row 2: Requested By & Requested For
            sb.Append($@"
        <row r=""{r}"" ht=""20"">
            <c r=""A{r}"" s=""2"" t=""inlineStr""><is><t>Requested By : {EscapeXml(string.IsNullOrWhiteSpace(pr.Requestor) ? "-" : pr.Requestor.Trim())}</t></is></c>
            <c r=""{rightColLetter}{r}"" s=""2"" t=""inlineStr""><is><t>Requested For : {EscapeXml(reqFor)}</t></is></c>
        </row>");
            if (totalCols > rightCol) merges.Add($"{rightColLetter}{r}:{lastColLetter}{r}");
            r++;

            // Row 3: PR Number & RFQ Number
            sb.Append($@"
        <row r=""{r}"" ht=""20"">
            <c r=""A{r}"" s=""2"" t=""inlineStr""><is><t>PR Number : {EscapeXml(prDisplay)}</t></is></c>
            <c r=""{rightColLetter}{r}"" s=""2"" t=""inlineStr""><is><t>RFQ Number : {EscapeXml(rfqDisplay)}</t></is></c>
        </row>");
            if (totalCols > rightCol) merges.Add($"{rightColLetter}{r}:{lastColLetter}{r}");
            r += 2;

            // 4. Table Main Header Row (Row r): Sl No, Item Description, Quantity, Supplier Names..., Last Price
            int tableHeaderRow1 = r;

            // Header texts are built up front so the row's own height can be sized to whichever
            // vendor's name is longest, before the <row> tag is written - the cell style already
            // has wrapText+vertical-center on, so once the row is tall enough, a short name centers
            // in it for free and only the long one actually needs the second line.
            var vendorHeaderTexts = new string[supplierCount];
            for (int i = 0; i < supplierCount; i++)
            {
                var rfqHeader = selectedRfqs[i];
                var vendorName = string.IsNullOrWhiteSpace(rfqHeader.Vendor) ? $"Supplier {i + 1}" : rfqHeader.Vendor;
                // The sheet's money cells are bare numbers, so the currency must ride on the column
                // header or mixed-currency quotes compare as equals. No partial-quote marker here -
                // an unquoted item already prints "-" in that vendor's own price cell.
                var vendorCur = string.IsNullOrWhiteSpace(rfqHeader.Currency) ? "AED" : rfqHeader.Currency;
                vendorHeaderTexts[i] = $"{vendorName} ({vendorCur})";
            }

            const int headerCharsPerLine = 16; // vendor columns are fixed at width="18"
            var headerLines = vendorHeaderTexts
                .Select(t => EstimateWrappedLineCount(t, headerCharsPerLine, maxLines: 2))
                .DefaultIfEmpty(1)
                .Max();
            var headerRowHeight = headerLines > 1 ? 44 : 28;

            sb.Append($@"
        <row r=""{r}"" ht=""{headerRowHeight}"">
            <c r=""A{r}"" s=""3"" t=""inlineStr""><is><t>Sl No.</t></is></c>
            <c r=""B{r}"" s=""3"" t=""inlineStr""><is><t>Item Description</t></is></c>
            <c r=""C{r}"" s=""3"" t=""inlineStr""><is><t>PR Quantity</t></is></c>");

            for (int i = 0; i < supplierCount; i++)
            {
                string qtyColLetter = GetColumnLetter(VendorQtyCol(i));
                string priceColLetter = GetColumnLetter(VendorPriceCol(i));
                // Vendor name spans both of that vendor's columns - same merged-header treatment
                // the title row already uses, just narrower.
                sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""3"" t=""inlineStr""><is><t>{EscapeXml(vendorHeaderTexts[i])}</t></is></c>
            <c r=""{priceColLetter}{r}"" s=""3"" t=""inlineStr""><is><t></t></is></c>");
                merges.Add($"{qtyColLetter}{r}:{priceColLetter}{r}");
            }

            string lastPriceColLetter = GetColumnLetter(totalCols);
            sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""3"" t=""inlineStr""><is><t>Historical Price</t></is></c>
        </row>");
            r++;

            // 5. Table Sub-Header Row (Row r): Unit Price sub-headers
            int tableHeaderRow2 = r;
            sb.Append($@"
        <row r=""{r}"" ht=""20"">
            <c r=""A{r}"" s=""4"" t=""inlineStr""><is><t></t></is></c>
            <c r=""B{r}"" s=""4"" t=""inlineStr""><is><t></t></is></c>
            <c r=""C{r}"" s=""4"" t=""inlineStr""><is><t></t></is></c>");

            for (int i = 0; i < supplierCount; i++)
            {
                string qtyColLetter = GetColumnLetter(VendorQtyCol(i));
                string priceColLetter = GetColumnLetter(VendorPriceCol(i));
                sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""4"" t=""inlineStr""><is><t>Qty</t></is></c>
            <c r=""{priceColLetter}{r}"" s=""4"" t=""inlineStr""><is><t>Unit Price</t></is></c>");
            }

            sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""4"" t=""inlineStr""><is><t>Unit Price</t></is></c>
        </row>");
            merges.Add($"A{tableHeaderRow1}:A{tableHeaderRow2}");
            merges.Add($"B{tableHeaderRow1}:B{tableHeaderRow2}");
            merges.Add($"C{tableHeaderRow1}:C{tableHeaderRow2}");
            r++;

            // 6. Line Item Rows
            var prItems = exportItems;
            int itemIndex = 1;

            if (prItems.Count == 0)
            {
                // Fallback for PRs with no item rows
                var fallbackDescLines = EstimateWrappedLineCount(pr.Description, descColWidth - 2, int.MaxValue);
                var fallbackCurrencies = selectedRfqs
                    .Where(rf => rf.BaseAmount > 0 || rf.QuoteAmount > 0)
                    .Select(rf => rf.Currency)
                    .ToList();
                var fallbackTwoLines = RowNeedsConversion(fallbackCurrencies);
                var fallbackRowHeight = Math.Clamp(20 + fallbackDescLines * 16 + (fallbackTwoLines ? 16 : 0), 22, MaxExcelRowHeight);
                sb.Append($@"
        <row r=""{r}"" ht=""{fallbackRowHeight}"">
            <c r=""A{r}"" s=""6"" t=""inlineStr""><is><t>1</t></is></c>
            <c r=""B{r}"" s=""5"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(NormalizeCellText(pr.Description))}</t></is></c>
            <c r=""C{r}"" s=""6"" t=""inlineStr""><is><t>{pr.ItemsCount}</t></is></c>");

                for (int i = 0; i < supplierCount; i++)
                {
                    string qtyColLetter = GetColumnLetter(VendorQtyCol(i));
                    string priceColLetter = GetColumnLetter(VendorPriceCol(i));
                    var rfq = selectedRfqs[i];
                    var quoteAmt = rfq.BaseAmount > 0 ? rfq.BaseAmount : (rfq.QuoteAmount ?? 0);
                    // No PrItem row exists in this fallback, so there's no matched RfqItem to read a
                    // quantity from - nothing invented here, just "-".
                    sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>-</t></is></c>");
                    sb.Append(MoneyCell(priceColLetter, r, rfq.Currency, quoteAmt, fallbackTwoLines, quote: rfq));
                }

                sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""7""><v>0.00</v></c>
        </row>");
                r++;
            }
            else
            {
                var descCharsPerLine = descColWidth - 2; // tracks the column's own (now variable) width

                // One resolution pass per vendor, keyed by PR line. Saved link wins, unlinked lines
                // are handed out one-to-one - taking the first name match printed one vendor price
                // against two same-named PR lines and dropped the second line's real quote.
                var quoteByVendorAndLine = selectedRfqs
                    .Select(rq => Procure.Utilities.PrLineMatcher.Map(rq.Items, prItems)
                        .GroupBy(kv => kv.Value.Id)
                        .ToDictionary(g => g.Key, g => g.First().Key))
                    .ToList();

                // How many note lines the row's tallest cell adds: 0, 1 or 2 (its VAT, then "~ CUR").
                int ItemRowNoteLines(PrItem item)
                {
                    var lines = 0;
                    var currencies = new List<string?>();
                    for (int i = 0; i < supplierCount; i++)
                    {
                        var rfq = selectedRfqs[i];
                        var rfqItem = quoteByVendorAndLine[i].TryGetValue(item.Id, out var matched) ? matched : null;
                        if (rfqItem?.QuotedUnitPrice is > 0)
                        {
                            var net = Math.Max(0m, rfqItem.QuotedUnitPrice.Value - (rfqItem.Discount ?? 0m));
                            if (net > 0m && PcrNotes.For(rfq, PcrPdfExporter.LineCurrencyOf(rfqItem, rfq), rfqItem.VatType, net, conversion) is { } note)
                                lines = Math.Max(lines, note.Lines);
                        }
                        else if (rfq.BaseAmount > 0 && prItems.Count == 1)
                            currencies.Add(rfq.Currency);
                        if (rfqItem?.LastPrice is > 0)
                            currencies.Add(rfqItem.LastPriceCurrency);
                    }
                    if (item.EstimatedUnitPrice is > 0)
                        currencies.Add(item.EstimatedCurrency);
                    return Math.Max(lines, RowNeedsConversion(currencies) ? 1 : 0);
                }

                foreach (var item in prItems)
                {
                    // Sized per-row from this item's own name only, not uniformly across every
                    // item row - a five-word item three rows down growing its own row shouldn't
                    // change the height of every short one-word row around it.
                    var descLines = EstimateWrappedLineCount(item.ItemName, descCharsPerLine, int.MaxValue);
                    var itemNoteLines = ItemRowNoteLines(item);
                    var itemTwoLines = itemNoteLines > 0;
                    var itemHasDiscount = Enumerable.Range(0, supplierCount).Any(i =>
                        quoteByVendorAndLine[i].TryGetValue(item.Id, out var q) && q.HasLineDiscount);
                    var itemRowHeight = Math.Min(MaxExcelRowHeight, 20 + (descLines * 16) + (itemNoteLines * 16) + (itemHasDiscount ? 16 : 0));

                    sb.Append($@"
        <row r=""{r}"" ht=""{itemRowHeight}"">
            <c r=""A{r}"" s=""6"" t=""inlineStr""><is><t>{itemIndex++}</t></is></c>
            <c r=""B{r}"" s=""5"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(NormalizeCellText(item.ItemName))}</t></is></c>
            <c r=""C{r}"" s=""6"" t=""inlineStr""><is><t>{item.Quantity.ToString("G29", CultureInfo.InvariantCulture)} {EscapeXml(item.Unit)}</t></is></c>");

                    decimal rowLastPrice = item.EstimatedUnitPrice ?? 0m;
                    string? rowLastPriceCurrency = item.EstimatedCurrency;
                    bool rowLastPriceFromQuote = false;

                    for (int i = 0; i < supplierCount; i++)
                    {
                        string qtyColLetter = GetColumnLetter(VendorQtyCol(i));
                        string priceColLetter = GetColumnLetter(VendorPriceCol(i));
                        var rfq = selectedRfqs[i];
                        var rfqItem = quoteByVendorAndLine[i].TryGetValue(item.Id, out var matched) ? matched : null;

                        if (rfqItem?.QuotedUnitPrice != null && rfqItem.QuotedUnitPrice.Value > 0)
                        {
                            // Net of the per-unit discount, so qty x printed price reconciles with
                            // the Total Price Excl. VAT row (which sums discounted line totals).
                            var netUnitPrice = Math.Max(0m, rfqItem.QuotedUnitPrice.Value - (rfqItem.Discount ?? 0m));
                            sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>{EscapeXml(rfqItem.FormattedQuantity)}</t></is></c>");
                            var lineCur = PcrPdfExporter.LineCurrencyOf(rfqItem, rfq);
                            sb.Append(MoneyCell(priceColLetter, r, lineCur, netUnitPrice, itemTwoLines,
                                listAmount: rfqItem.HasLineDiscount ? rfqItem.QuotedUnitPrice : null,
                                showCurrency: !string.Equals(lineCur, PcrCurrencyConversionOptions.Normalize(rfq.Currency), StringComparison.OrdinalIgnoreCase),
                                quote: rfq, ownVat: rfqItem.VatType));
                        }
                        else if (rfq.BaseAmount > 0 && prItems.Count == 1)
                        {
                            // Single-item PR, vendor's total covers this one line but no per-item
                            // quantity was ever recorded against it - the matched RfqItem's own
                            // quantity if there is one, else assume it was quoted against the PR's
                            // own quantity rather than inventing a number.
                            var qtyStr = rfqItem?.FormattedQuantity ?? $"{item.Quantity.ToString("G29", CultureInfo.InvariantCulture)} {item.Unit}";
                            sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>{EscapeXml(qtyStr)}</t></is></c>");
                            sb.Append(MoneyCell(priceColLetter, r, rfq.Currency, rfq.BaseAmount, itemTwoLines, quote: rfq));
                        }
                        else
                        {
                            // The vendor's words where they gave them ("Regret"), the dash otherwise.
                            // Written as text, never a number, so no sum on the sheet picks it up.
                            var priceCell = rfqItem is { HasPriceNote: true } ? rfqItem.PriceNote.Trim() : "-";
                            sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>-</t></is></c>
            <c r=""{priceColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>{EscapeXml(priceCell)}</t></is></c>");
                        }

                        // First supplier (in fixed pr.Rfqs order) with a historical price wins;
                        // last-wins made the printed baseline depend on which vendor sat last.
                        if (!rowLastPriceFromQuote && rfqItem?.LastPrice != null && rfqItem.LastPrice.Value > 0)
                        {
                            rowLastPrice = rfqItem.LastPrice.Value;
                            rowLastPriceCurrency = rfqItem.LastPriceCurrency;
                            rowLastPriceFromQuote = true;
                        }
                    }

                    if (rowLastPrice > 0)
                    {
                        // Printed as its own currency, not a bare number under one column-wide
                        // guess - the row this price came from (the PR's own estimate, or whichever
                        // vendor's quote carried the historical figure) may not share this RFQ's
                        // currency at all.
                        var cur = string.IsNullOrWhiteSpace(rowLastPriceCurrency) ? "AED" : rowLastPriceCurrency;
                        if (conversion.ShowLocalEquivalent && itemTwoLines)
                            sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""7"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(MoneyText(cur, rowLastPrice))}</t></is></c>");
                        else
                            sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>{rowLastPrice.ToString("N2", CultureInfo.InvariantCulture)} {EscapeXml(cur)}</t></is></c>");
                    }
                    else
                    {
                        sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""6"" t=""inlineStr""><is><t>-</t></is></c>");
                    }

                    sb.Append(@"
        </row>");
                    r++;
                }
            }

            // 7. Financial Summary Rows
            // Helper for summary rows
            // Historical Price is left empty from here down, as on the PDF: it's a per-item reference
            // price, not a quote carried through the discount/VAT/total math.
            // chargeOf: a charge's own currency and VAT; the row then prints each in its own currency.
            void AddSummaryRow(string label, Func<RequestForQuotation, (bool isNum, decimal numVal, string strVal)> valSelector,
                Func<RequestForQuotation, (string? Currency, string? Vat)>? chargeOf = null)
            {
                (string? Cur, string? Vat) Own(RequestForQuotation rf)
                {
                    if (chargeOf is null) return (rf.Currency, null);
                    var (c, v) = chargeOf(rf);
                    return (string.IsNullOrWhiteSpace(c) ? rf.Currency : c, v);
                }
                var summaryNoteLines = selectedRfqs.Select(rf => valSelector(rf) is { isNum: true } val
                    && PcrNotes.For(rf, Own(rf).Cur, Own(rf).Vat, val.numVal, conversion) is { } n ? n.Lines : 0).DefaultIfEmpty(0).Max();
                var summaryTwoLines = summaryNoteLines > 0;
                // Text values (payment terms, warranty...) sit merged across the vendor's Qty+Price
                // columns, which Excel never auto-heights - so size the row to the vendor with the
                // most lines. Bold 10pt runs ~4 chars narrower than the columns' nominal width.
                var textLines = selectedRfqs
                    .Select((rf, i) => (val: valSelector(rf), width: vendorQtyColWidth + vendorPriceColWidths[i] - 4))
                    .Where(v => !v.val.isNum)
                    .Select(v => EstimateWrappedLineCount(NormalizeCellText(v.val.strVal), v.width, int.MaxValue))
                    .DefaultIfEmpty(1).Max();
                var rowHeight = Math.Min(MaxExcelRowHeight, Math.Max(20 + summaryNoteLines * 16, textLines * 13 + 6));
                // customHeight: without it Excel re-fits the row on open, skips the merged value cells,
                // and shrinks the row back to one line - hiding the local-currency line.
                sb.Append($@"
        <row r=""{r}"" ht=""{rowHeight}"" customHeight=""1"">
            <c r=""A{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>
            <c r=""B{r}"" s=""8"" t=""inlineStr""><is><t>{EscapeXml(label)}</t></is></c>
            <c r=""C{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>");
                merges.Add($"B{r}:C{r}");

                for (int i = 0; i < supplierCount; i++)
                {
                    string qtyColLetter = GetColumnLetter(VendorQtyCol(i));
                    string priceColLetter = GetColumnLetter(VendorPriceCol(i));
                    // Totals aren't split by quantity - they already come straight off the RFQ's own
                    // stored amount fields, independent of any one line's quantity. The value sits
                    // merged across both of the vendor's columns, same width as the header above it.
                    merges.Add($"{qtyColLetter}{r}:{priceColLetter}{r}");
                    var val = valSelector(selectedRfqs[i]);
                    if (val.isNum)
                    {
                        sb.Append(MoneyCell(qtyColLetter, r, Own(selectedRfqs[i]).Cur, val.numVal, summaryTwoLines, 9,
                            quote: selectedRfqs[i], ownVat: Own(selectedRfqs[i]).Vat));
                        sb.Append($@"
            <c r=""{priceColLetter}{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>");
                    }
                    else
                    {
                        sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""10"" t=""inlineStr""><is><t xml:space=""preserve"">{EscapeXml(NormalizeCellText(val.strVal))}</t></is></c>
            <c r=""{priceColLetter}{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>");
                    }
                }

                sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>");

                sb.Append(@"
        </row>");
                r++;
            }

            // An unquoted vendor prints "-" in the money rows — a numeric 0.00 read as a zero
            // quote. Gated on quote PRESENCE, not amount, so a genuine zero-net quote (e.g. fully
            // discounted lines) still prints its numbers.
            static (bool isNum, decimal numVal, string strVal) MoneyOrDash(RequestForQuotation rf, decimal value) =>
                (rf.IsQuoteReceived || rf.PricedItemsCount > 0) ? (true, value, "") : (false, 0m, "-");

            // Row 1: Total Price Excl. VAT
            AddSummaryRow("Total Price Excl. VAT",
                rf => MoneyOrDash(rf, rf.BaseAmount > 0 ? rf.BaseAmount : (rf.QuoteAmount ?? 0m)));

            // Row 2: Discount
            AddSummaryRow("Discount",
                rf => (rf.Discount.HasValue && rf.Discount.Value > 0) ? (true, rf.Discount.Value, "") : (false, 0m, "-"),
                chargeOf: rf => (rf.DiscountCurrency, rf.DiscountVatType));

            // Row 3: Total Price Excl. VAT After Discount (unclamped — the model clamps only the
            // final NetTaxable, and an early clamp made the printed rows fail arithmetic checks)
            AddSummaryRow("Total Price Excl. VAT After Discount",
                rf => MoneyOrDash(rf, (rf.BaseAmount > 0 ? rf.BaseAmount : (rf.QuoteAmount ?? 0m)) - PcrNotes.InQuote(rf, rf.Discount, rf.DiscountCurrency)));

            // Row 4: Freight/Shipping Charges
            AddSummaryRow("Freight/Shipping Charges",
                rf => (rf.Freight.HasValue && rf.Freight.Value > 0) ? (true, rf.Freight.Value, "") : (false, 0m, "-"),
                chargeOf: rf => (rf.FreightCurrency, rf.FreightVatType));

            // Row 5: Other Charges
            AddSummaryRow("Other Charges",
                rf => (rf.OtherCharges.HasValue && rf.OtherCharges.Value > 0) ? (true, rf.OtherCharges.Value, "") : (false, 0m, "-"),
                chargeOf: rf => (rf.OtherChargesCurrency, rf.OtherChargesVatType));

            // Discounted total + freight + other charges: the figure VAT is worked out on. Only when
            // some vendor has freight or other charges; otherwise it would repeat the row above.
            if (selectedRfqs.Any(rf => rf.HasFreight || rf.HasOtherCharges))
                AddSummaryRow("Taxable Amount",
                    rf => MoneyOrDash(rf, rf.NetTaxableAmount));

            var showRcRow = PcrNotes.ShowsRcRow(selectedRfqs);

            // Row 6: VAT. A vendor charging VAT shows the rate in the Qty column and the amount in
            // the price column (so the money stays a number); anything else ("RC", "V0", no quote
            // yet) keeps the merged text it always printed.
            {
                // 5%: the VAT charged. RC: the VAT reported, in brackets (see ReverseChargeVatAmount).
                // With the reverse charge on its own row, this row is the VAT charged only.
                decimal VatShown(RequestForQuotation rf) =>
                    rf.EffectiveVatAmount > 0 || showRcRow ? rf.EffectiveVatAmount : rf.ReverseChargeVatAmount;
                bool ShowsVatAmount(RequestForQuotation rf) =>
                    (rf.IsQuoteReceived || rf.PricedItemsCount > 0) && VatShown(rf) > 0;

                var vatTwoLines = selectedRfqs.Any(rf => ShowsVatAmount(rf) && PcrNotes.For(rf, rf.Currency, null, VatShown(rf), conversion) is not null);
                sb.Append($@"
        <row r=""{r}"" ht=""{(vatTwoLines ? 36 : 20)}"" customHeight=""1"">
            <c r=""A{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>
            <c r=""B{r}"" s=""8"" t=""inlineStr""><is><t>VAT</t></is></c>
            <c r=""C{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>");
                merges.Add($"B{r}:C{r}");

                for (int i = 0; i < supplierCount; i++)
                {
                    string qtyColLetter = GetColumnLetter(VendorQtyCol(i));
                    string priceColLetter = GetColumnLetter(VendorPriceCol(i));
                    var rfq = selectedRfqs[i];
                    if (ShowsVatAmount(rfq))
                    {
                        sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""10"" t=""inlineStr""><is><t>{EscapeXml(PcrPdfExporter.VatLabelOf(rfq))}</t></is></c>");
                        sb.Append(MoneyCell(priceColLetter, r, rfq.Currency, VatShown(rfq), vatTwoLines, 9,
                            bracket: rfq.EffectiveVatAmount <= 0, quote: rfq));
                    }
                    else if (string.IsNullOrWhiteSpace(rfq.VatType))
                    {
                        merges.Add($"{qtyColLetter}{r}:{priceColLetter}{r}");
                        sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""10"" t=""inlineStr""><is><t>-</t></is></c>
            <c r=""{priceColLetter}{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>");
                    }
                    else
                    {
                        // The type in the Qty column and a dash where the amount would be, so the
                        // rates stay in one column whether or not a vendor has an amount.
                        sb.Append($@"
            <c r=""{qtyColLetter}{r}"" s=""10"" t=""inlineStr""><is><t>{EscapeXml(PcrPdfExporter.VatLabelOf(rfq))}</t></is></c>
            <c r=""{priceColLetter}{r}"" s=""9"" t=""inlineStr""><is><t>-</t></is></c>");
                    }
                }

                sb.Append($@"
            <c r=""{lastPriceColLetter}{r}"" s=""8"" t=""inlineStr""><is><t></t></is></c>
        </row>");
                r++;
            }

            // Reported, not paid; only when a quote has it beside other VAT.
            if (showRcRow)
                AddSummaryRow("Reverse Charge VAT",
                    rf => PcrNotes.HasQuote(rf) && rf.ReverseChargeVatAmount > 0 ? (true, rf.ReverseChargeVatAmount, "") : (false, 0m, "-"));

            // Row 7: Total Price Incl. VAT
            AddSummaryRow("Total Price Incl. VAT",
                rf => MoneyOrDash(rf, rf.TotalLandedCost));

            if (selectedRfqs.Any(rf => PcrNotes.PayText(rf) is not null))
                AddSummaryRow("Payable in", rf => (false, 0m, PcrNotes.PayText(rf) ?? "-"));

            if (selectedRfqs.Any(rf => PcrNotes.RatesText(rf) is not null))
                AddSummaryRow("Exchange Rate", rf => (false, 0m, PcrNotes.RatesText(rf) ?? "-"));

            // Row 8: Payment Terms
            AddSummaryRow("Payment Terms",
                rf => (false, 0m, string.IsNullOrWhiteSpace(rf.PaymentTerms) ? "-" : rf.PaymentTerms));

            // Row 9: Delivery Terms
            AddSummaryRow("Delivery Terms",
                rf => (false, 0m, string.IsNullOrWhiteSpace(rf.Incoterms) ? "-" : rf.Incoterms));

            // Row 10: Lead Time (Days)
            AddSummaryRow("Lead Time (Days)",
                rf => (false, 0m, string.IsNullOrWhiteSpace(rf.DeliveryLeadTime) ? "-" : rf.DeliveryLeadTime));

            // Row 11: Warranty
            AddSummaryRow("Warranty",
                rf => (false, 0m, string.IsNullOrWhiteSpace(rf.Warranty) ? "-" : rf.Warranty));

            // Row 12: Technical Approval — blank means "not recorded"; substituting "Approved"
            // fabricated approval status on a signature document.
            AddSummaryRow("Technical Approval",
                rf => (false, 0m, string.IsNullOrWhiteSpace(rf.TechnicalApproval) ? "-" : rf.TechnicalApproval));

            r += 1; // Gap before remarks

            // 8. Remarks Section
            var remarksDisplay = string.IsNullOrWhiteSpace(remarks) ? "None" : remarks.Trim();
            sb.Append($@"
        <row r=""{r}"" ht=""28"">
            <c r=""A{r}"" s=""13"" t=""inlineStr""><is><t>Remarks : {EscapeXml(remarksDisplay)}</t></is></c>
        </row>");
            merges.Add($"A{r}:{lastColLetter}{r}");
            r += 2; // Gap before signature boxes

            // 9. Bottom Signature Boxes: Buyer first, then active Approvers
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

            int sigBoxTopRow = r;
            sb.Append($@"
        <row r=""{sigBoxTopRow}"" ht=""22"">");

            int boxCount = approverRoles.Count;
            // Distribute columns evenly across totalCols (from col A (1) to totalCols)
            // For example if 5 boxes and 9 cols: each box gets 1-2 columns
            int colsPerBox = Math.Max(1, totalCols / boxCount);

            for (int b = 0; b < boxCount; b++)
            {
                int startCol = 1 + (b * colsPerBox);
                int endCol = (b == boxCount - 1) ? totalCols : Math.Min(totalCols, startCol + colsPerBox - 1);
                string startColLet = GetColumnLetter(startCol);
                string endColLet = GetColumnLetter(endCol);

                sb.Append($@"
            <c r=""{startColLet}{sigBoxTopRow}"" s=""11"" t=""inlineStr""><is><t>{EscapeXml(approverRoles[b])}</t></is></c>");

                if (endCol > startCol)
                {
                    for (int c = startCol + 1; c <= endCol; c++)
                    {
                        string cLet = GetColumnLetter(c);
                        sb.Append($@"
            <c r=""{cLet}{sigBoxTopRow}"" s=""11""/>");
                    }
                    merges.Add($"{startColLet}{sigBoxTopRow}:{endColLet}{sigBoxTopRow}");
                }
            }

            sb.Append(@"
        </row>");

            // 4 rows of empty space for physical/digital signature
            for (int sRow = 1; sRow <= 4; sRow++)
            {
                int currRow = sigBoxTopRow + sRow;
                sb.Append($@"
        <row r=""{currRow}"" ht=""20"">");

                for (int b = 0; b < boxCount; b++)
                {
                    int startCol = 1 + (b * colsPerBox);
                    int endCol = (b == boxCount - 1) ? totalCols : Math.Min(totalCols, startCol + colsPerBox - 1);
                    for (int c = startCol; c <= endCol; c++)
                    {
                        string cLet = GetColumnLetter(c);
                        sb.Append($@"
            <c r=""{cLet}{currRow}"" s=""12""/>");
                    }
                    if (endCol > startCol)
                    {
                        merges.Add($"{GetColumnLetter(startCol)}{currRow}:{GetColumnLetter(endCol)}{currRow}");
                    }
                }

                sb.Append(@"
        </row>");
            }

            sb.Append(@"
    </sheetData>");

            // Merged cells list
            if (merges.Count > 0)
            {
                sb.Append($@"
    <mergeCells count=""{merges.Count}"">");
                foreach (var m in merges)
                {
                    sb.Append($@"
        <mergeCell ref=""{m}""/>");
                }
                sb.Append(@"
    </mergeCells>");
            }

            // Past five suppliers the sheet prints the way the PDF does: landscape, every vendor column
            // fitted onto one page wide, as many pages tall as the items need, with the table headings
            // repeated on each page (the print titles in workbook.xml).
            bool fitVendors = supplierCount > PcrPdfExporter.FullSizeSupplierLimit;
            if (fitVendors)
            {
                sb.Append(@"
    <pageMargins left=""0.4"" right=""0.4"" top=""0.5"" bottom=""0.5"" header=""0.3"" footer=""0.3""/>
    <pageSetup orientation=""landscape"" fitToWidth=""1"" fitToHeight=""0""/>");
                sb.Replace("<sheetViews>", @"<sheetPr><pageSetUpPr fitToPage=""1""/></sheetPr>
    <sheetViews>");
            }

            sb.Append(@"
</worksheet>");

            writer.Write(sb.ToString());
            return tableHeaderRow1;
        }

        private static string GetColumnLetter(int colIndex)
        {
            int div = colIndex;
            string colLetter = string.Empty;
            while (div > 0)
            {
                int mod = (div - 1) % 26;
                colLetter = (char)(65 + mod) + colLetter;
                div = (div - mod) / 26;
            }
            return colLetter;
        }

        private static string EscapeXml(string? input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            return input
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }
    }
}
