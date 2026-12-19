using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Procure.Models;

namespace Procure.Data.Repositories
{
    // Multi-PR restructuring: merge, bulk RFQ/PO creation, and the split/unmerge family.
    public partial class PurchaseRequisitionRepository
    {
        // Like the Writes partial: SQLite work is synchronous under the async surface, so every
        // public restructure op hops to the thread pool once via Task.Run.
        public Task MergePrsAsync(List<PurchaseRequisition> sourcePrs, PurchaseRequisition masterPr, bool copyRfqs) => Task.Run(() => MergePrsCoreAsync(sourcePrs, masterPr, copyRfqs));

        private async Task MergePrsCoreAsync(List<PurchaseRequisition> sourcePrs, PurchaseRequisition masterPr, bool copyRfqs)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            masterPr.UpdatedAt = DateTime.Now;

            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            // 1. Save master PR
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO PurchaseRequisition (Id, PrNo, Description, Requestor, Plant, Priority, Status, Notes, CreatedAt, UpdatedAt, ParentPrId, ConsolidatedFrom, PrType, RequestedFor)
VALUES (@Id, @PrNo, @Description, @Requestor, @Plant, @Priority, @Status, @Notes, @CreatedAt, @UpdatedAt, @ParentPrId, @ConsolidatedFrom, @PrType, @RequestedFor);";

                cmd.Parameters.AddWithValue("@Id", masterPr.Id.ToString());
                cmd.Parameters.AddWithValue("@PrNo", masterPr.PrNo);
                cmd.Parameters.AddWithValue("@Description", masterPr.Description);
                cmd.Parameters.AddWithValue("@Requestor", masterPr.Requestor);
                cmd.Parameters.AddWithValue("@RequestedFor", masterPr.RequestedFor ?? string.Empty);
                cmd.Parameters.AddWithValue("@Plant", masterPr.Plant ?? "RW01");
                cmd.Parameters.AddWithValue("@PrType", masterPr.PrType ?? "Stores&Spares");
                cmd.Parameters.AddWithValue("@Priority", masterPr.Priority);
                cmd.Parameters.AddWithValue("@Status", masterPr.Status);
                cmd.Parameters.AddWithValue("@Notes", masterPr.Notes);
                cmd.Parameters.AddWithValue("@CreatedAt", masterPr.CreatedAt.ToString("o"));
                cmd.Parameters.AddWithValue("@UpdatedAt", masterPr.UpdatedAt.ToString("o"));
                cmd.Parameters.AddWithValue("@ParentPrId", DBNull.Value);
                cmd.Parameters.AddWithValue("@ConsolidatedFrom", masterPr.ConsolidatedFrom ?? string.Empty);

                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // 1b. Consolidate line items from source PRs into master PR
            //
            // Every source line becomes a NEW master line with a new Id, so the quote lines copied in
            // step 2 have to be re-pointed at those new Ids. Skipping that (this insert was the only
            // RfqItem write in the app that left PrItemId out) orphaned every quote line on every
            // merged PR, after which the PO wizard could only match them by name - and a merged PR is
            // exactly where two lines share a name.
            var masterItemIdBySourceItemId = new Dictionary<Guid, Guid>();
            int itemSort = 0;
            foreach (var sourcePr in sourcePrs)
            {
                if (sourcePr.Items != null)
                {
                    foreach (var srcItem in sourcePr.Items)
                    {
                        var masterItem = new PrItem
                        {
                            Id = Guid.NewGuid(),
                            PrId = masterPr.Id,
                            ItemName = srcItem.ItemName,
                            Quantity = srcItem.Quantity,
                            Unit = srcItem.Unit,
                            EstimatedUnitPrice = srcItem.EstimatedUnitPrice,
                            EstimatedCurrency = srcItem.EstimatedCurrency,
                            Notes = string.IsNullOrWhiteSpace(srcItem.Notes) ? $"From {sourcePr.PrNo}" : $"{srcItem.Notes} (From {sourcePr.PrNo})",
                            SortOrder = itemSort++
                        };
                        masterPr.Items.Add(masterItem);
                        masterItemIdBySourceItemId[srcItem.Id] = masterItem.Id;

                        using var itemCmd = connection.CreateCommand();
                        itemCmd.Transaction = tx;
                        itemCmd.CommandText = @"
INSERT INTO PrItem (Id, PrId, ItemName, Quantity, Unit, EstimatedUnitPrice, Notes, SortOrder, EstimatedCurrency)
VALUES (@Id, @PrId, @ItemName, @Quantity, @Unit, @EstimatedUnitPrice, @Notes, @SortOrder, @EstimatedCurrency);";

                        itemCmd.Parameters.AddWithValue("@Id", masterItem.Id.ToString());
                        itemCmd.Parameters.AddWithValue("@PrId", masterItem.PrId.ToString());
                        itemCmd.Parameters.AddWithValue("@ItemName", masterItem.ItemName.Trim());
                        itemCmd.Parameters.AddWithValue("@Quantity", (double)masterItem.Quantity);
                        itemCmd.Parameters.AddWithValue("@Unit", string.IsNullOrWhiteSpace(masterItem.Unit) ? "pcs" : masterItem.Unit.Trim());
                        itemCmd.Parameters.AddWithValue("@EstimatedUnitPrice", masterItem.EstimatedUnitPrice.HasValue ? (double)masterItem.EstimatedUnitPrice.Value : (object)DBNull.Value);
                        itemCmd.Parameters.AddWithValue("@Notes", masterItem.Notes ?? string.Empty);
                        itemCmd.Parameters.AddWithValue("@SortOrder", masterItem.SortOrder);
                        itemCmd.Parameters.AddWithValue("@EstimatedCurrency", (object?)masterItem.EstimatedCurrency ?? DBNull.Value);

                        await itemCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }
            }

            // 2. Optionally copy RFQs from source PRs to master PR
            if (copyRfqs)
            {
                foreach (var sourcePr in sourcePrs)
                {
                    foreach (var rfq in sourcePr.Rfqs)
                    {
                        var vendorClean = string.IsNullOrWhiteSpace(rfq.Vendor) ? "VEND" : rfq.Vendor.Replace(" ", "");
                        var vendorSuffix = vendorClean.Substring(0, Math.Min(4, vendorClean.Length)).ToUpper();
                        var newRfq = new RequestForQuotation
                        {
                            Id = Guid.NewGuid(),
                            PrId = masterPr.Id,
                            RfqNo = $"RFQ-{masterPr.PrNo.Replace("PR-", "")}-{vendorSuffix}",
                            Vendor = rfq.Vendor,
                            Status = rfq.Status,
                            SentDate = rfq.SentDate,
                            QuoteReceivedDate = rfq.QuoteReceivedDate,
                            QuoteAmount = rfq.QuoteAmount,
                            PaymentTerms = rfq.PaymentTerms,
                            VatType = rfq.VatType,
                            Freight = rfq.Freight,
                            OtherCharges = rfq.OtherCharges,
                            Discount = rfq.Discount,
                            Incoterms = rfq.Incoterms,
                            DeliveryLeadTime = rfq.DeliveryLeadTime,
                            Warranty = rfq.Warranty,
                            TechnicalApproval = rfq.TechnicalApproval,
                            Currency = rfq.Currency,
                            Rates = rfq.Rates,
                            FreightCurrency = rfq.FreightCurrency, FreightVatType = rfq.FreightVatType,
                            OtherChargesCurrency = rfq.OtherChargesCurrency, OtherChargesVatType = rfq.OtherChargesVatType,
                            DiscountCurrency = rfq.DiscountCurrency, DiscountVatType = rfq.DiscountVatType
                        };
                        masterPr.Rfqs.Add(newRfq);

                        using var rfqCmd = connection.CreateCommand();
                        rfqCmd.Transaction = tx;
                        rfqCmd.CommandText = @"
INSERT INTO RequestForQuotation (Id, PrId, RfqNo, Vendor, Status, SentDate, QuoteReceivedDate, QuoteAmount, PaymentTerms, VatType, Freight, OtherCharges, Discount, Incoterms, DeliveryLeadTime, Currency, Warranty, TechnicalApproval, Rates, " + ChargeColumns + @", SortOrder)
VALUES (@Id, @PrId, @RfqNo, @Vendor, @Status, @SentDate, @QuoteReceivedDate, @QuoteAmount, @PaymentTerms, @VatType, @Freight, @OtherCharges, @Discount, @Incoterms, @DeliveryLeadTime, @Currency, @Warranty, @TechnicalApproval, @Rates, " + ChargeValues + ", " + DatabaseConstants.SqlNextRfqSortOrder + @");";

                        rfqCmd.Parameters.AddWithValue("@Id", newRfq.Id.ToString());
                        rfqCmd.Parameters.AddWithValue("@PrId", masterPr.Id.ToString());
                        rfqCmd.Parameters.AddWithValue("@RfqNo", newRfq.RfqNo);
                        rfqCmd.Parameters.AddWithValue("@Vendor", newRfq.Vendor);
                        rfqCmd.Parameters.AddWithValue("@Status", newRfq.Status);
                        rfqCmd.Parameters.AddWithValue("@SentDate", newRfq.SentDate.HasValue ? newRfq.SentDate.Value.ToString("o") : (object)DBNull.Value);
                        rfqCmd.Parameters.AddWithValue("@QuoteReceivedDate", newRfq.QuoteReceivedDate.HasValue ? newRfq.QuoteReceivedDate.Value.ToString("o") : (object)DBNull.Value);
                        rfqCmd.Parameters.AddWithValue("@QuoteAmount", newRfq.BaseAmount > 0 ? (object)newRfq.BaseAmount : (newRfq.QuoteAmount.HasValue ? newRfq.QuoteAmount.Value : (object)DBNull.Value));
                        rfqCmd.Parameters.AddWithValue("@PaymentTerms", newRfq.PaymentTerms ?? string.Empty);
                        rfqCmd.Parameters.AddWithValue("@VatType", newRfq.VatType ?? "5%");
                        rfqCmd.Parameters.AddWithValue("@Freight", newRfq.Freight.HasValue ? newRfq.Freight.Value : (object)DBNull.Value);
                        rfqCmd.Parameters.AddWithValue("@OtherCharges", newRfq.OtherCharges.HasValue ? newRfq.OtherCharges.Value : (object)DBNull.Value);
                        rfqCmd.Parameters.AddWithValue("@Discount", newRfq.Discount.HasValue ? newRfq.Discount.Value : (object)DBNull.Value);
                        rfqCmd.Parameters.AddWithValue("@Incoterms", newRfq.Incoterms ?? string.Empty);
                        rfqCmd.Parameters.AddWithValue("@DeliveryLeadTime", newRfq.DeliveryLeadTime ?? string.Empty);
                        rfqCmd.Parameters.AddWithValue("@Warranty", newRfq.Warranty ?? string.Empty);
                        rfqCmd.Parameters.AddWithValue("@TechnicalApproval", newRfq.TechnicalApproval ?? string.Empty);
                        rfqCmd.Parameters.AddWithValue("@Rates", newRfq.Rates ?? string.Empty);
                        AddChargeParameters(rfqCmd, newRfq);
                        rfqCmd.Parameters.AddWithValue("@Currency", newRfq.Currency ?? "AED");

                        await rfqCmd.ExecuteNonQueryAsync().ConfigureAwait(false);

                        if (rfq.Items != null)
                        {
                            // Resolve each quote line against its OWN PR's lines first (saved link
                            // wins, names handed out one-to-one), then translate to the master line
                            // the merge just created for it.
                            var srcLineFor = Procure.Utilities.PrLineMatcher.Map(rfq.Items, sourcePr.Items);

                            int rfqItemSort = 0;
                            foreach (var srcRfqItem in rfq.Items)
                            {
                                Guid? masterPrItemId = null;
                                if (srcLineFor.TryGetValue(srcRfqItem, out var srcPrItem)
                                    && masterItemIdBySourceItemId.TryGetValue(srcPrItem.Id, out var mappedId))
                                {
                                    masterPrItemId = mappedId;
                                }

                                var newRfqItem = new RfqItem
                                {
                                    Id = Guid.NewGuid(),
                                    RfqId = newRfq.Id,
                                    PrItemId = masterPrItemId,
                                    ItemName = srcRfqItem.ItemName,
                                    Quantity = srcRfqItem.Quantity,
                                    Unit = srcRfqItem.Unit,
                                    IsQuoted = srcRfqItem.IsQuoted,
                                    QuotedUnitPrice = srcRfqItem.QuotedUnitPrice,
                                    Discount = srcRfqItem.Discount,
                                    LastPrice = srcRfqItem.LastPrice,
                                    LastPriceCurrency = srcRfqItem.LastPriceCurrency,
                                    Currency = srcRfqItem.Currency,
                                    VatType = srcRfqItem.VatType,
                                    PriceNote = srcRfqItem.PriceNote,
                                    Notes = srcRfqItem.Notes,
                                    SortOrder = rfqItemSort++
                                };
                                newRfq.Items.Add(newRfqItem);

                                using var rfqItemCmd = connection.CreateCommand();
                                rfqItemCmd.Transaction = tx;
                                rfqItemCmd.CommandText = @"
INSERT INTO RfqItem (Id, RfqId, PrItemId, ItemName, Quantity, Unit, IsQuoted, QuotedUnitPrice, Discount, LastPrice, PriceNote, Notes, SortOrder, LastPriceCurrency, Currency, VatType)
VALUES (@Id, @RfqId, @PrItemId, @ItemName, @Quantity, @Unit, @IsQuoted, @QuotedUnitPrice, @Discount, @LastPrice, @PriceNote, @Notes, @SortOrder, @LastPriceCurrency, @Currency, @VatType);";

                                rfqItemCmd.Parameters.AddWithValue("@Id", newRfqItem.Id.ToString());
                                rfqItemCmd.Parameters.AddWithValue("@RfqId", newRfq.Id.ToString());
                                rfqItemCmd.Parameters.AddWithValue("@PrItemId", newRfqItem.PrItemId.HasValue ? newRfqItem.PrItemId.Value.ToString() : (object)DBNull.Value);
                                rfqItemCmd.Parameters.AddWithValue("@ItemName", newRfqItem.ItemName);
                                rfqItemCmd.Parameters.AddWithValue("@Quantity", (double)newRfqItem.Quantity);
                                rfqItemCmd.Parameters.AddWithValue("@Unit", newRfqItem.Unit ?? "pcs");
                                rfqItemCmd.Parameters.AddWithValue("@IsQuoted", newRfqItem.IsQuoted ? 1 : 0);
                                rfqItemCmd.Parameters.AddWithValue("@QuotedUnitPrice", newRfqItem.QuotedUnitPrice.HasValue ? (double)newRfqItem.QuotedUnitPrice.Value : (object)DBNull.Value);
                                rfqItemCmd.Parameters.AddWithValue("@Discount", newRfqItem.Discount.HasValue ? (double)newRfqItem.Discount.Value : (object)DBNull.Value);
                                rfqItemCmd.Parameters.AddWithValue("@LastPrice", newRfqItem.LastPrice.HasValue ? (double)newRfqItem.LastPrice.Value : (object)DBNull.Value);
                                rfqItemCmd.Parameters.AddWithValue("@PriceNote", newRfqItem.PriceNote ?? string.Empty);
                                rfqItemCmd.Parameters.AddWithValue("@Notes", newRfqItem.Notes ?? string.Empty);
                                rfqItemCmd.Parameters.AddWithValue("@SortOrder", newRfqItem.SortOrder);
                                rfqItemCmd.Parameters.AddWithValue("@LastPriceCurrency", (object?)newRfqItem.LastPriceCurrency ?? DBNull.Value);
                                rfqItemCmd.Parameters.AddWithValue("@Currency", (object?)newRfqItem.Currency ?? DBNull.Value);
                                rfqItemCmd.Parameters.AddWithValue("@VatType", (object?)newRfqItem.VatType ?? DBNull.Value);

                                await rfqItemCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
            }

            // 3. Update source PRs: status = Merged, ParentPrId = masterPr.Id, Notes updated
            foreach (var src in sourcePrs)
            {
                src.Status = ProcurementStatus.Merged;
                src.ParentPrId = masterPr.Id;
                src.UpdatedAt = DateTime.Now;
                if (!src.Notes.Contains($"Merged into {masterPr.PrNo}"))
                {
                    src.Notes = string.IsNullOrWhiteSpace(src.Notes)
                        ? $"Merged into {masterPr.PrNo}"
                        : $"{src.Notes}\nMerged into {masterPr.PrNo}";
                }

                using var srcCmd = connection.CreateCommand();
                srcCmd.Transaction = tx;
                srcCmd.CommandText = @"
UPDATE PurchaseRequisition
SET Status = @Status, ParentPrId = @ParentPrId, Notes = @Notes, UpdatedAt = @UpdatedAt
WHERE Id = @Id;";

                srcCmd.Parameters.AddWithValue("@Id", src.Id.ToString());
                srcCmd.Parameters.AddWithValue("@Status", src.Status);
                srcCmd.Parameters.AddWithValue("@ParentPrId", masterPr.Id.ToString());
                srcCmd.Parameters.AddWithValue("@Notes", src.Notes);
                srcCmd.Parameters.AddWithValue("@UpdatedAt", src.UpdatedAt.ToString("o"));

                await srcCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);

            // These move rows between several PRs at once, so rebuild every PR's search text rather
            // than each operation maintaining its own list of which ones it touched.
            await RebuildAllDerivedDataAsync(connection).ConfigureAwait(false);
        }

        public Task CreateBatchPoAsync(List<PurchaseRequisition> targetPrs, PurchaseOrder poTemplate) => Task.Run(() => CreateBatchPoCoreAsync(targetPrs, poTemplate));

        private async Task CreateBatchPoCoreAsync(List<PurchaseRequisition> targetPrs, PurchaseOrder poTemplate)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            var combinedPrNumbers = string.Join(", ", targetPrs.Select(p => p.PrNo));

            // Each PR's slice of the combined PO follows its own vendor quote (the vendor's latest
            // USABLE quote — a newer re-sent-but-unquoted RFQ must not zero the PR's share): value
            // pro-rata by landed cost — an even split misallocated per-PR reporting — and the
            // quote's currency/VAT/breakdown carried onto the row, which previously stored no
            // breakdown at all and always claimed AED.
            var prQuotes = targetPrs
                .Select(pr => RequestForQuotation.LatestQuoteForVendor(pr.Rfqs, poTemplate.Vendor))
                .ToList();

            // The confirmed total is denominated in the template currency, so only quotes in that
            // currency share it; a quote in another currency keeps its own landed value — scaling
            // it against the template-currency total would move money between currencies.
            var templateCur = string.IsNullOrWhiteSpace(poTemplate.Currency) ? "AED" : poTemplate.Currency.Trim();
            bool InTemplateCurrency(RequestForQuotation? q) =>
                q == null || string.Equals(string.IsNullOrWhiteSpace(q.Currency) ? "AED" : q.Currency.Trim(), templateCur, StringComparison.OrdinalIgnoreCase);

            var totalLanded = prQuotes.Where(q => q != null && InTemplateCurrency(q)).Sum(q => q!.TotalLandedCost);
            int templateSlotCount = prQuotes.Count(InTemplateCurrency);
            int lastTemplateIndex = prQuotes.FindLastIndex(q => InTemplateCurrency(q));

            decimal assignedValue = 0m;
            for (int prIndex = 0; prIndex < targetPrs.Count; prIndex++)
            {
                var pr = targetPrs[prIndex];
                var quote = prQuotes[prIndex];

                // Scale the quote's landed cost so the per-PR values sum exactly to the total the
                // user confirmed in the modal (factor is 1 when the prefill was left untouched).
                decimal allocatedValue;
                if (!InTemplateCurrency(quote))
                {
                    allocatedValue = Math.Round(quote!.TotalLandedCost, 2);
                }
                else if (prIndex == lastTemplateIndex)
                {
                    allocatedValue = Math.Max(0m, poTemplate.Value - assignedValue);
                }
                else
                {
                    var weight = totalLanded > 0
                        ? (quote?.TotalLandedCost ?? 0m) / totalLanded
                        : 1m / Math.Max(1, templateSlotCount);
                    allocatedValue = Math.Round(poTemplate.Value * weight, 2);
                    assignedValue += allocatedValue;
                }
                var factor = quote != null && quote.TotalLandedCost > 0 ? allocatedValue / quote.TotalLandedCost : 0m;

                var vatType = string.IsNullOrWhiteSpace(quote?.VatType) ? (string.IsNullOrWhiteSpace(poTemplate.VatType) ? "5%" : poTemplate.VatType) : quote!.VatType;
                var freight = quote?.Freight.HasValue == true && factor > 0 ? Math.Round(quote.Freight!.Value * factor, 2) : (decimal?)null;
                var otherCharges = quote?.OtherCharges.HasValue == true && factor > 0 ? Math.Round(quote.OtherCharges!.Value * factor, 2) : (decimal?)null;
                var discount = quote?.Discount.HasValue == true && factor > 0 ? Math.Round(quote.Discount!.Value * factor, 2) : (decimal?)null;

                // Derive the base from the allocated value so the stored breakdown reproduces
                // Value exactly — rounding every component independently let them drift apart by
                // up to ~2 cents, re-arming the startup Value repair on a future schema bump.
                decimal? baseAmount = null;
                if (quote != null && factor > 0 && quote.IsMixed)
                {
                    // Lines in several currencies or VAT rates: no single VAT factor backs the base out
                    // of the value, so the quote's own (converted) base is scaled like its charges.
                    baseAmount = Math.Round(quote.BaseAmount * factor, 2);
                }
                else if (quote != null && factor > 0)
                {
                    var vatFactor = vatType == "5%" ? 1.05m : 1.0m;
                    var net = Math.Round(allocatedValue / vatFactor, 2);
                    baseAmount = Math.Max(0m, net - (freight ?? 0m) - (otherCharges ?? 0m) + (discount ?? 0m));
                }

                var po = new PurchaseOrder
                {
                    Id = Guid.NewGuid(),
                    PrId = pr.Id,
                    PoNo = poTemplate.PoNo,
                    Vendor = poTemplate.Vendor,
                    LinkedRfqId = quote?.Id,
                    Value = allocatedValue,
                    Status = poTemplate.Status,
                    Date = poTemplate.Date ?? DateTime.Today,
                    CombinedPrs = combinedPrNumbers,
                    Currency = !string.IsNullOrWhiteSpace(quote?.Currency) ? quote!.Currency
                        : (string.IsNullOrWhiteSpace(poTemplate.Currency) ? "AED" : poTemplate.Currency),
                    VatType = vatType,
                    BaseAmount = baseAmount,
                    Freight = freight,
                    OtherCharges = otherCharges,
                    Discount = discount,
                    Rates = quote?.Rates ?? string.Empty,
                    FreightCurrency = quote?.FreightCurrency, FreightVatType = quote?.FreightVatType,
                    OtherChargesCurrency = quote?.OtherChargesCurrency, OtherChargesVatType = quote?.OtherChargesVatType,
                    DiscountCurrency = quote?.DiscountCurrency, DiscountVatType = quote?.DiscountVatType
                };
                pr.Pos.Add(po);

                if (pr.Status == ProcurementStatus.PcrApproved || pr.Status == ProcurementStatus.PcrSubmitted || pr.Status == ProcurementStatus.QuotesReceived || pr.Status == ProcurementStatus.PrRaised)
                {
                    pr.Status = ProcurementStatus.PoRaised;
                }

                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO PurchaseOrder (Id, PrId, PoNo, Vendor, LinkedRfqId, Value, Status, Date, CombinedPrs, Currency, BaseAmount, Freight, OtherCharges, Discount, VatType, Rates, " + ChargeColumns + @")
VALUES (@Id, @PrId, @PoNo, @Vendor, @LinkedRfqId, @Value, @Status, @Date, @CombinedPrs, @Currency, @BaseAmount, @Freight, @OtherCharges, @Discount, @VatType, @Rates, " + ChargeValues + @");

UPDATE PurchaseRequisition SET Status = @PrStatus, UpdatedAt = @UpdatedAt WHERE Id = @PrId;";

                cmd.Parameters.AddWithValue("@Id", po.Id.ToString());
                cmd.Parameters.AddWithValue("@PrId", pr.Id.ToString());
                cmd.Parameters.AddWithValue("@PoNo", po.PoNo);
                cmd.Parameters.AddWithValue("@Vendor", po.Vendor);
                cmd.Parameters.AddWithValue("@LinkedRfqId", po.LinkedRfqId.HasValue ? po.LinkedRfqId.Value.ToString() : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@Value", po.Value);
                cmd.Parameters.AddWithValue("@Status", po.Status);
                cmd.Parameters.AddWithValue("@Date", po.Date.HasValue ? po.Date.Value.ToString("o") : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@CombinedPrs", po.CombinedPrs);
                cmd.Parameters.AddWithValue("@Currency", po.Currency);
                cmd.Parameters.AddWithValue("@BaseAmount", po.BaseAmount.HasValue ? (object)po.BaseAmount.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@Freight", po.Freight.HasValue ? (object)po.Freight.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@OtherCharges", po.OtherCharges.HasValue ? (object)po.OtherCharges.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@Discount", po.Discount.HasValue ? (object)po.Discount.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@VatType", po.VatType);
                cmd.Parameters.AddWithValue("@Rates", po.Rates ?? string.Empty);
                AddChargeParameters(cmd, po);
                cmd.Parameters.AddWithValue("@PrStatus", pr.Status);
                cmd.Parameters.AddWithValue("@UpdatedAt", DateTime.Now.ToString("o"));

                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

                // A combined PO used to store money and nothing else — no line items at all. Its PRs
                // then read "Unordered / Pending" for ever, the Raw & Packing tab never saw the
                // quantity, and call-off had nothing to track. The lines come from this PR's own
                // quote, resolved through the shared matcher so duplicate item names still land on
                // distinct PR lines.
                //
                // Quantities are NOT scaled by the value apportionment above: money is split
                // pro-rata across PRs, but a PR ordered the quantity its quote says it ordered.
                if (quote?.Items != null && quote.Items.Count > 0)
                {
                    var lineFor = Procure.Utilities.PrLineMatcher.Map(quote.Items, pr.Items);
                    int lineSort = 0;
                    foreach (var quoteItem in quote.Items)
                    {
                        if (!quoteItem.IsQuoted || string.IsNullOrWhiteSpace(quoteItem.ItemName)) continue;

                        lineFor.TryGetValue(quoteItem, out var prLine);
                        var poItem = new PurchaseOrderItem
                        {
                            Id = Guid.NewGuid(),
                            PoId = po.Id,
                            PrItemId = quoteItem.PrItemId ?? prLine?.Id,
                            RfqItemId = quoteItem.Id,
                            ItemName = quoteItem.ItemName,
                            Quantity = quoteItem.Quantity,
                            Unit = quoteItem.Unit,
                            UnitPrice = quoteItem.QuotedUnitPrice,
                            Discount = quoteItem.Discount,
                            Currency = quoteItem.Currency,
                            VatType = quoteItem.VatType,
                            SortOrder = lineSort++
                        };
                        po.Items.Add(poItem);

                        using var lineCmd = connection.CreateCommand();
                        lineCmd.Transaction = tx;
                        lineCmd.CommandText = @"
INSERT INTO PurchaseOrderItem (Id, PoId, PrItemId, RfqItemId, ItemName, Quantity, Unit, UnitPrice, Discount, LineTotal, SortOrder, Currency, VatType)
VALUES (@Id, @PoId, @PrItemId, @RfqItemId, @ItemName, @Quantity, @Unit, @UnitPrice, @Discount, @LineTotal, @SortOrder, @Currency, @VatType);";

                        lineCmd.Parameters.AddWithValue("@Id", poItem.Id.ToString());
                        lineCmd.Parameters.AddWithValue("@PoId", po.Id.ToString());
                        lineCmd.Parameters.AddWithValue("@PrItemId", poItem.PrItemId.HasValue ? poItem.PrItemId.Value.ToString() : (object)DBNull.Value);
                        lineCmd.Parameters.AddWithValue("@RfqItemId", poItem.RfqItemId.HasValue ? poItem.RfqItemId.Value.ToString() : (object)DBNull.Value);
                        lineCmd.Parameters.AddWithValue("@ItemName", poItem.ItemName);
                        lineCmd.Parameters.AddWithValue("@Quantity", (double)poItem.Quantity);
                        lineCmd.Parameters.AddWithValue("@Unit", string.IsNullOrWhiteSpace(poItem.Unit) ? "pcs" : poItem.Unit);
                        lineCmd.Parameters.AddWithValue("@UnitPrice", poItem.UnitPrice.HasValue ? (double)poItem.UnitPrice.Value : (object)DBNull.Value);
                        lineCmd.Parameters.AddWithValue("@Discount", poItem.Discount.HasValue ? (double)poItem.Discount.Value : (object)DBNull.Value);
                        lineCmd.Parameters.AddWithValue("@LineTotal", (double)poItem.LineTotal);
                        lineCmd.Parameters.AddWithValue("@SortOrder", poItem.SortOrder);
                        lineCmd.Parameters.AddWithValue("@Currency", (object?)poItem.Currency ?? DBNull.Value);
                        lineCmd.Parameters.AddWithValue("@VatType", (object?)poItem.VatType ?? DBNull.Value);

                        await lineCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }
            }

            await tx.CommitAsync().ConfigureAwait(false);

            // These move rows between several PRs at once, so rebuild every PR's search text rather
            // than each operation maintaining its own list of which ones it touched.
            await RebuildAllDerivedDataAsync(connection).ConfigureAwait(false);

            foreach (var pr in targetPrs)
            {
                pr.NotifyHierarchyChanged();
            }
        }

        public Task CreateBatchRfqAsync(List<PurchaseRequisition> targetPrs, RequestForQuotation rfqTemplate, IEnumerable<RfqItem>? batchItems = null) => Task.Run(() => CreateBatchRfqCoreAsync(targetPrs, rfqTemplate, batchItems));

        private async Task CreateBatchRfqCoreAsync(List<PurchaseRequisition> targetPrs, RequestForQuotation rfqTemplate, IEnumerable<RfqItem>? batchItems)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            var sharedPrNumbers = string.Join(", ", targetPrs.Select(p => p.PrNo));
            var batchItemList = batchItems?.ToList() ?? new List<RfqItem>();

            // The batch dialog collects ONE quote amount and ONE freight/other/discount for the
            // whole lot. Copying them verbatim onto every per-PR RFQ multiplied the money N-fold
            // (each PR's PCR then carried the full batch charges). Instead: a PR's own priced rows
            // are its base; the typed lump sum, minus what priced rows already cover, is split
            // equally across the PRs without priced rows; header charges are apportioned pro-rata
            // by base share (equal split when nothing is priced).
            // A line in another currency counts at the quote's rate (QuoteMath), so every base below is in
            // the quote's own currency.
            var templateRates = Utilities.QuoteMath.ParseRates(rfqTemplate.Rates);
            var prShares = new List<(PurchaseRequisition Pr, List<RfqItem> Items, decimal Base)>();
            decimal totalQuotedSum = 0m;
            int unpricedCount = 0;
            foreach (var pr in targetPrs)
            {
                var items = batchItemList.Where(bi => bi.Notes == pr.PrNo || (pr.Items != null && pr.Items.Any(pi => pi.Id == bi.PrItemId))).ToList();
                var quotedSum = Math.Round(Utilities.QuoteMath.Compute(rfqTemplate.Currency, rfqTemplate.VatType,
                    items.Where(i => i.IsQuoted).Select(i => new Utilities.MoneyLine(i.LineTotal, i.Currency, i.VatType)),
                    0m, 0m, 0m, templateRates).Base, 2);
                prShares.Add((pr, items, quotedSum));
                totalQuotedSum += quotedSum;
                if (quotedSum <= 0) unpricedCount++;
            }

            var lumpRemainder = Math.Max(0m, (rfqTemplate.QuoteAmount ?? 0m) - totalQuotedSum);
            if (unpricedCount > 0)
            {
                var unpricedShare = Math.Round(lumpRemainder / unpricedCount, 2);
                int remainingUnpriced = unpricedCount;
                for (int i = 0; i < prShares.Count; i++)
                {
                    if (prShares[i].Base <= 0)
                    {
                        remainingUnpriced--;
                        // The last unpriced PR absorbs the rounding remainder so the per-PR
                        // amounts sum exactly to the lump the user confirmed.
                        var share = remainingUnpriced == 0
                            ? Math.Max(0m, lumpRemainder - unpricedShare * (unpricedCount - 1))
                            : unpricedShare;
                        prShares[i] = (prShares[i].Pr, prShares[i].Items, share);
                    }
                }
            }
            var totalBase = prShares.Sum(s => s.Base);

            // weights[i]: PR i's part of the whole; all zero splits equally.
            decimal?[] ApportionAcrossPrs(decimal? whole, decimal[] weights)
            {
                var shares = new decimal?[prShares.Count];
                if (!whole.HasValue || whole.Value == 0m) return shares;
                var total = weights.Sum();
                if (total <= 0m) weights = Enumerable.Repeat(1m, prShares.Count).ToArray();
                total = weights.Sum();
                // The last PR with a part absorbs the rounding remainder so the shares sum exactly.
                var last = Array.FindLastIndex(weights, w => w > 0m);
                decimal assigned = 0m;
                for (int i = 0; i < prShares.Count; i++)
                {
                    if (weights[i] <= 0m) continue;
                    var share = i == last ? Math.Max(0m, whole.Value - assigned) : Math.Round(whole.Value * weights[i] / total, 2);
                    if (i != last) assigned += share;
                    shares[i] = share > 0m ? share : null;
                }
                return shares;
            }

            var baseWeights = prShares.Select(s => Math.Max(0m, s.Base)).ToArray();
            var freightShares = ApportionAcrossPrs(rfqTemplate.Freight, baseWeights);
            var otherChargesShares = ApportionAcrossPrs(rfqTemplate.OtherCharges, baseWeights);
            // A discount in its own currency or VAT comes off those lines only, so it goes to the PRs that
            // have them, by their share of them: no PR gets a discount it has nothing to take it off.
            var discountPinned = !string.IsNullOrWhiteSpace(rfqTemplate.DiscountCurrency) || !string.IsNullOrWhiteSpace(rfqTemplate.DiscountVatType);
            var discountShares = ApportionAcrossPrs(rfqTemplate.Discount, discountPinned
                ? prShares.Select(s => Math.Max(0m, Utilities.QuoteMath.GroupLines(
                    s.Items.Where(i => i.IsQuoted).Select(i => new Utilities.MoneyLine(i.LineTotal, i.Currency, i.VatType)),
                    rfqTemplate.DiscountCurrency, rfqTemplate.DiscountVatType, rfqTemplate.Currency, rfqTemplate.VatType))).ToArray()
                : baseWeights);

            for (int prIndex = 0; prIndex < prShares.Count; prIndex++)
            {
                var (pr, prSpecificItems, prBase) = prShares[prIndex];
                var prQuoteAmount = prBase > 0 ? prBase : (decimal?)null;

                var rfq = new RequestForQuotation
                {
                    Id = Guid.NewGuid(),
                    PrId = pr.Id,
                    RfqNo = rfqTemplate.RfqNo,
                    Vendor = rfqTemplate.Vendor,
                    Currency = rfqTemplate.Currency,
                    Status = (prQuoteAmount.HasValue && prQuoteAmount.Value > 0) ? RfqStatus.QuoteReceived : rfqTemplate.Status,
                    SentDate = rfqTemplate.SentDate ?? DateTime.Today,
                    QuoteReceivedDate = (prQuoteAmount.HasValue && prQuoteAmount.Value > 0) ? DateTime.Today : rfqTemplate.QuoteReceivedDate,
                    QuoteAmount = prQuoteAmount,
                    PaymentTerms = rfqTemplate.PaymentTerms,
                    VatType = rfqTemplate.VatType,
                    Freight = freightShares[prIndex],
                    OtherCharges = otherChargesShares[prIndex],
                    Discount = discountShares[prIndex],
                    Incoterms = rfqTemplate.Incoterms,
                    DeliveryLeadTime = rfqTemplate.DeliveryLeadTime,
                    Warranty = rfqTemplate.Warranty,
                    TechnicalApproval = rfqTemplate.TechnicalApproval,
                    SharedPrs = sharedPrNumbers,
                    // A charge this PR has no part of has no currency or VAT of its own either.
                    FreightCurrency = freightShares[prIndex].HasValue ? rfqTemplate.FreightCurrency : null,
                    FreightVatType = freightShares[prIndex].HasValue ? rfqTemplate.FreightVatType : null,
                    OtherChargesCurrency = otherChargesShares[prIndex].HasValue ? rfqTemplate.OtherChargesCurrency : null,
                    OtherChargesVatType = otherChargesShares[prIndex].HasValue ? rfqTemplate.OtherChargesVatType : null,
                    DiscountCurrency = discountShares[prIndex].HasValue ? rfqTemplate.DiscountCurrency : null,
                    DiscountVatType = discountShares[prIndex].HasValue ? rfqTemplate.DiscountVatType : null,
                    Items = new ObservableCollection<RfqItem>()
                };
                // Only the rates this PR's own lines and charges need.
                var prUsed = Utilities.QuoteMath.UsedCurrencies(rfq.Currency,
                    prSpecificItems.Where(i => i.IsQuoted).Select(i => new Utilities.MoneyLine(i.LineTotal, i.Currency, i.VatType)), rfq.MoneyCharges());
                rfq.Rates = Utilities.QuoteMath.FormatRates(templateRates.Where(r => prUsed.Contains(Utilities.QuoteMath.Cur(r.Key))).ToDictionary(r => r.Key, r => r.Value));
                pr.Rfqs.Add(rfq);

                if (pr.Status == ProcurementStatus.PrRaised)
                {
                    pr.Status = (rfq.Status == RfqStatus.QuoteReceived) ? ProcurementStatus.QuotesReceived : ProcurementStatus.RfqSent;
                }

                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO RequestForQuotation (Id, PrId, RfqNo, Vendor, Status, SentDate, QuoteReceivedDate, QuoteAmount, PaymentTerms, VatType, Freight, OtherCharges, Discount, Incoterms, DeliveryLeadTime, Currency, SharedPrs, Warranty, TechnicalApproval, Rates, " + ChargeColumns + @", SortOrder)
VALUES (@Id, @PrId, @RfqNo, @Vendor, @Status, @SentDate, @QuoteReceivedDate, @QuoteAmount, @PaymentTerms, @VatType, @Freight, @OtherCharges, @Discount, @Incoterms, @DeliveryLeadTime, @Currency, @SharedPrs, @Warranty, @TechnicalApproval, @Rates, " + ChargeValues + ", " + DatabaseConstants.SqlNextRfqSortOrder + @");

UPDATE PurchaseRequisition SET Status = @PrStatus, UpdatedAt = @UpdatedAt WHERE Id = @PrId;";

                cmd.Parameters.AddWithValue("@Id", rfq.Id.ToString());
                cmd.Parameters.AddWithValue("@PrId", pr.Id.ToString());
                cmd.Parameters.AddWithValue("@RfqNo", rfq.RfqNo);
                cmd.Parameters.AddWithValue("@Vendor", rfq.Vendor);
                cmd.Parameters.AddWithValue("@Status", rfq.Status);
                cmd.Parameters.AddWithValue("@SentDate", rfq.SentDate.HasValue ? rfq.SentDate.Value.ToString("o") : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@QuoteReceivedDate", rfq.QuoteReceivedDate.HasValue ? rfq.QuoteReceivedDate.Value.ToString("o") : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@QuoteAmount", rfq.QuoteAmount.HasValue ? rfq.QuoteAmount.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@PaymentTerms", rfq.PaymentTerms ?? string.Empty);
                cmd.Parameters.AddWithValue("@VatType", rfq.VatType ?? "5%");
                cmd.Parameters.AddWithValue("@Freight", rfq.Freight.HasValue ? rfq.Freight.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@OtherCharges", rfq.OtherCharges.HasValue ? rfq.OtherCharges.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@Discount", rfq.Discount.HasValue ? rfq.Discount.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@Incoterms", rfq.Incoterms ?? string.Empty);
                cmd.Parameters.AddWithValue("@DeliveryLeadTime", rfq.DeliveryLeadTime ?? string.Empty);
                cmd.Parameters.AddWithValue("@Currency", rfq.Currency ?? "AED");
                cmd.Parameters.AddWithValue("@SharedPrs", rfq.SharedPrs);
                cmd.Parameters.AddWithValue("@Warranty", rfq.Warranty ?? string.Empty);
                cmd.Parameters.AddWithValue("@TechnicalApproval", rfq.TechnicalApproval ?? string.Empty);
                cmd.Parameters.AddWithValue("@Rates", rfq.Rates ?? string.Empty);
                AddChargeParameters(cmd, rfq);
                cmd.Parameters.AddWithValue("@PrStatus", pr.Status);
                cmd.Parameters.AddWithValue("@UpdatedAt", DateTime.Now.ToString("o"));

                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

                // Save RfqItems for this specific PR
                int sort = 0;
                foreach (var bi in prSpecificItems)
                {
                    var rfqItem = new RfqItem
                    {
                        Id = Guid.NewGuid(),
                        RfqId = rfq.Id,
                        PrItemId = bi.PrItemId,
                        ItemName = bi.ItemName,
                        Quantity = bi.Quantity,
                        Unit = bi.Unit,
                        IsQuoted = bi.IsQuoted,
                        QuotedUnitPrice = bi.QuotedUnitPrice,
                        Discount = bi.Discount,
                        LastPrice = bi.LastPrice,
                        LastPriceCurrency = bi.LastPriceCurrency,
                        Currency = bi.Currency,
                        VatType = bi.VatType,
                        Notes = bi.Notes,
                        SortOrder = sort++
                    };
                    rfq.Items.Add(rfqItem);

                    using var itemCmd = connection.CreateCommand();
                    itemCmd.Transaction = tx;
                    itemCmd.CommandText = @"
INSERT INTO RfqItem (Id, RfqId, PrItemId, ItemName, Quantity, Unit, IsQuoted, QuotedUnitPrice, Discount, LastPrice, PriceNote, Notes, SortOrder, LastPriceCurrency, Currency, VatType)
VALUES (@Id, @RfqId, @PrItemId, @ItemName, @Quantity, @Unit, @IsQuoted, @QuotedUnitPrice, @Discount, @LastPrice, @PriceNote, @Notes, @SortOrder, @LastPriceCurrency, @Currency, @VatType);";

                    itemCmd.Parameters.AddWithValue("@Id", rfqItem.Id.ToString());
                    itemCmd.Parameters.AddWithValue("@RfqId", rfq.Id.ToString());
                    itemCmd.Parameters.AddWithValue("@PrItemId", rfqItem.PrItemId.HasValue ? rfqItem.PrItemId.Value.ToString() : (object)DBNull.Value);
                    itemCmd.Parameters.AddWithValue("@ItemName", rfqItem.ItemName);
                    itemCmd.Parameters.AddWithValue("@Quantity", (double)rfqItem.Quantity);
                    itemCmd.Parameters.AddWithValue("@Unit", rfqItem.Unit ?? "pcs");
                    itemCmd.Parameters.AddWithValue("@IsQuoted", rfqItem.IsQuoted ? 1 : 0);
                    itemCmd.Parameters.AddWithValue("@QuotedUnitPrice", rfqItem.QuotedUnitPrice.HasValue ? (double)rfqItem.QuotedUnitPrice.Value : (object)DBNull.Value);
                    itemCmd.Parameters.AddWithValue("@Discount", rfqItem.Discount.HasValue ? (double)rfqItem.Discount.Value : (object)DBNull.Value);
                    itemCmd.Parameters.AddWithValue("@LastPrice", rfqItem.LastPrice.HasValue ? (double)rfqItem.LastPrice.Value : (object)DBNull.Value);
                    itemCmd.Parameters.AddWithValue("@PriceNote", rfqItem.PriceNote ?? string.Empty);
                    itemCmd.Parameters.AddWithValue("@Notes", rfqItem.Notes ?? string.Empty);
                    itemCmd.Parameters.AddWithValue("@SortOrder", rfqItem.SortOrder);
                    itemCmd.Parameters.AddWithValue("@LastPriceCurrency", (object?)rfqItem.LastPriceCurrency ?? DBNull.Value);
                    itemCmd.Parameters.AddWithValue("@Currency", (object?)rfqItem.Currency ?? DBNull.Value);
                    itemCmd.Parameters.AddWithValue("@VatType", (object?)rfqItem.VatType ?? DBNull.Value);

                    await itemCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }

            await tx.CommitAsync().ConfigureAwait(false);

            // These move rows between several PRs at once, so rebuild every PR's search text rather
            // than each operation maintaining its own list of which ones it touched.
            await RebuildAllDerivedDataAsync(connection).ConfigureAwait(false);

            foreach (var pr in targetPrs)
            {
                pr.NotifyHierarchyChanged();
            }
        }

        public Task SplitMergedPrAsync(Guid masterPrId) => Task.Run(() => SplitMergedPrCoreAsync(masterPrId));

        private async Task SplitMergedPrCoreAsync(Guid masterPrId)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            // 1. Get the master PR details
            string? consolidatedFrom = null;
            using (var getMasterCmd = connection.CreateCommand())
            {
                getMasterCmd.Transaction = tx;
                getMasterCmd.CommandText = "SELECT ConsolidatedFrom FROM PurchaseRequisition WHERE Id = @Id;";
                getMasterCmd.Parameters.AddWithValue("@Id", masterPrId.ToString());
                var obj = await getMasterCmd.ExecuteScalarAsync().ConfigureAwait(false);
                consolidatedFrom = obj?.ToString();
            }

            // 2. Find and restore child PRs linked to this master PR
            var childIds = new List<string>();
            using (var findCmd = connection.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = "SELECT Id FROM PurchaseRequisition WHERE ParentPrId = @ParentId;";
                findCmd.Parameters.AddWithValue("@ParentId", masterPrId.ToString());
                using var reader = await findCmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    childIds.Add(reader.GetString(0));
                }
            }

            // If no children by ParentPrId, fallback to matching by ConsolidatedFrom PR numbers
            if (childIds.Count == 0 && !string.IsNullOrWhiteSpace(consolidatedFrom))
            {
                var prNos = consolidatedFrom.Split(new[] { ',', '/' }, StringSplitOptions.RemoveEmptyEntries)
                                            .Select(s => s.Trim())
                                            .Where(s => !string.IsNullOrWhiteSpace(s))
                                            .ToList();
                foreach (var prNo in prNos)
                {
                    using var findByNoCmd = connection.CreateCommand();
                    findByNoCmd.Transaction = tx;
                    findByNoCmd.CommandText = "SELECT Id FROM PurchaseRequisition WHERE PrNo = @PrNo OR PrNo = @PrNoWithPrefix;";
                    findByNoCmd.Parameters.AddWithValue("@PrNo", prNo);
                    findByNoCmd.Parameters.AddWithValue("@PrNoWithPrefix", prNo.StartsWith("PR-", StringComparison.OrdinalIgnoreCase) ? prNo : $"PR-{prNo}");
                    using var rdr = await findByNoCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await rdr.ReadAsync().ConfigureAwait(false))
                    {
                        var id = rdr.GetString(0);
                        if (!childIds.Contains(id)) childIds.Add(id);
                    }
                }
            }

            // 3. Restore each child PR
            foreach (var childId in childIds)
            {
                string restoredStatus = ProcurementStatus.PrRaised;
                using (var checkPoCmd = connection.CreateCommand())
                {
                    checkPoCmd.Transaction = tx;
                    checkPoCmd.CommandText = "SELECT COUNT(*) FROM PurchaseOrder WHERE PrId = @PrId;";
                    checkPoCmd.Parameters.AddWithValue("@PrId", childId);
                    var poCount = Convert.ToInt32(await checkPoCmd.ExecuteScalarAsync().ConfigureAwait(false));
                    if (poCount > 0)
                    {
                        restoredStatus = ProcurementStatus.PoRaised;
                    }
                    else
                    {
                        using var checkRfqCmd = connection.CreateCommand();
                        checkRfqCmd.Transaction = tx;
                        checkRfqCmd.CommandText = "SELECT COUNT(*) FROM RequestForQuotation WHERE PrId = @PrId;";
                        checkRfqCmd.Parameters.AddWithValue("@PrId", childId);
                        var rfqCount = Convert.ToInt32(await checkRfqCmd.ExecuteScalarAsync().ConfigureAwait(false));
                        if (rfqCount > 0)
                        {
                            restoredStatus = ProcurementStatus.RfqSent;
                        }
                    }
                }

                using var restoreCmd = connection.CreateCommand();
                restoreCmd.Transaction = tx;
                restoreCmd.CommandText = @"
UPDATE PurchaseRequisition
SET Status = @Status, ParentPrId = NULL, UpdatedAt = @UpdatedAt
WHERE Id = @Id;";
                restoreCmd.Parameters.AddWithValue("@Status", restoredStatus);
                restoreCmd.Parameters.AddWithValue("@UpdatedAt", DateTime.Now.ToString("o"));
                restoreCmd.Parameters.AddWithValue("@Id", childId);
                await restoreCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // 4. Delete the master PR and its cascaded data
            using (var delRfqItemsCmd = connection.CreateCommand())
            {
                delRfqItemsCmd.Transaction = tx;
                delRfqItemsCmd.CommandText = "DELETE FROM RfqItem WHERE RfqId IN (SELECT Id FROM RequestForQuotation WHERE PrId = @PrId);";
                delRfqItemsCmd.Parameters.AddWithValue("@PrId", masterPrId.ToString());
                await delRfqItemsCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var delRfqsCmd = connection.CreateCommand())
            {
                delRfqsCmd.Transaction = tx;
                delRfqsCmd.CommandText = "DELETE FROM RequestForQuotation WHERE PrId = @PrId;";
                delRfqsCmd.Parameters.AddWithValue("@PrId", masterPrId.ToString());
                await delRfqsCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var delPosCmd = connection.CreateCommand())
            {
                delPosCmd.Transaction = tx;
                delPosCmd.CommandText = "DELETE FROM PurchaseOrder WHERE PrId = @PrId;";
                delPosCmd.Parameters.AddWithValue("@PrId", masterPrId.ToString());
                await delPosCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var delPcrCmd = connection.CreateCommand())
            {
                delPcrCmd.Transaction = tx;
                delPcrCmd.CommandText = @"
DELETE FROM Approval WHERE PcrId IN (SELECT Id FROM PriceComparisonRequest WHERE PrId = @PrId);
DELETE FROM PriceComparisonRequest WHERE PrId = @PrId;";
                delPcrCmd.Parameters.AddWithValue("@PrId", masterPrId.ToString());
                await delPcrCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var delItemsCmd = connection.CreateCommand())
            {
                delItemsCmd.Transaction = tx;
                delItemsCmd.CommandText = "DELETE FROM PrItem WHERE PrId = @PrId;";
                delItemsCmd.Parameters.AddWithValue("@PrId", masterPrId.ToString());
                await delItemsCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var delPrCmd = connection.CreateCommand())
            {
                delPrCmd.Transaction = tx;
                delPrCmd.CommandText = "DELETE FROM PurchaseRequisition WHERE Id = @Id;";
                delPrCmd.Parameters.AddWithValue("@Id", masterPrId.ToString());
                await delPrCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);

            // These move rows between several PRs at once, so rebuild every PR's search text rather
            // than each operation maintaining its own list of which ones it touched.
            await RebuildAllDerivedDataAsync(connection).ConfigureAwait(false);
        }

        public Task PartialSplitMergedPrAsync(Guid masterPrId, List<PurchaseRequisition> splitPrs, List<PurchaseRequisition> keptPrs) => Task.Run(() => PartialSplitMergedPrCoreAsync(masterPrId, splitPrs, keptPrs));

        private async Task PartialSplitMergedPrCoreAsync(Guid masterPrId, List<PurchaseRequisition> splitPrs, List<PurchaseRequisition> keptPrs)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            // 1. Restore each split PR
            foreach (var child in splitPrs)
            {
                string restoredStatus = ProcurementStatus.PrRaised;
                using (var checkPoCmd = connection.CreateCommand())
                {
                    checkPoCmd.Transaction = tx;
                    checkPoCmd.CommandText = "SELECT COUNT(*) FROM PurchaseOrder WHERE PrId = @PrId;";
                    checkPoCmd.Parameters.AddWithValue("@PrId", child.Id.ToString());
                    var poCount = Convert.ToInt32(await checkPoCmd.ExecuteScalarAsync().ConfigureAwait(false));
                    if (poCount > 0)
                    {
                        restoredStatus = ProcurementStatus.PoRaised;
                    }
                    else
                    {
                        using var checkRfqCmd = connection.CreateCommand();
                        checkRfqCmd.Transaction = tx;
                        checkRfqCmd.CommandText = "SELECT COUNT(*) FROM RequestForQuotation WHERE PrId = @PrId;";
                        checkRfqCmd.Parameters.AddWithValue("@PrId", child.Id.ToString());
                        var rfqCount = Convert.ToInt32(await checkRfqCmd.ExecuteScalarAsync().ConfigureAwait(false));
                        if (rfqCount > 0)
                        {
                            restoredStatus = ProcurementStatus.RfqSent;
                        }
                    }
                }

                // Clean Notes by removing "Merged into ..." if present
                var cleanedNotes = child.Notes ?? string.Empty;
                var lines = cleanedNotes.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None)
                                        .Where(l => !l.StartsWith("Merged into", StringComparison.OrdinalIgnoreCase))
                                        .ToList();
                cleanedNotes = string.Join("\n", lines).Trim();

                using var restoreCmd = connection.CreateCommand();
                restoreCmd.Transaction = tx;
                restoreCmd.CommandText = @"
UPDATE PurchaseRequisition
SET Status = @Status, ParentPrId = NULL, Notes = @Notes, UpdatedAt = @UpdatedAt
WHERE Id = @Id;";
                restoreCmd.Parameters.AddWithValue("@Status", restoredStatus);
                restoreCmd.Parameters.AddWithValue("@Notes", cleanedNotes);
                restoreCmd.Parameters.AddWithValue("@UpdatedAt", DateTime.Now.ToString("o"));
                restoreCmd.Parameters.AddWithValue("@Id", child.Id.ToString());
                await restoreCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // 2. Update master PR metadata for remaining kept PRs
            var cleanNumbers = keptPrs.Select(p =>
            {
                var no = p.PrNo.Trim();
                if (no.StartsWith("PR-", StringComparison.OrdinalIgnoreCase))
                    return no.Substring(3).Trim();
                if (no.StartsWith("PR ", StringComparison.OrdinalIgnoreCase))
                    return no.Substring(3).Trim();
                return no;
            }).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

            var newPrNo = cleanNumbers.Count > 0 ? string.Join("/", cleanNumbers) : $"PR-{DateTime.Now.Year}-{masterPrId.ToString().Substring(0, 4)}";
            var newConsolidatedFrom = string.Join(", ", keptPrs.Select(p => p.PrNo));
            var newDescription = string.Join("\n", keptPrs.Select(p => $"• {p.PrNo}: {p.Description} ({p.Requestor})"));
            var newNotes = $"Consolidated from: {newConsolidatedFrom}";

            using (var updateMasterCmd = connection.CreateCommand())
            {
                updateMasterCmd.Transaction = tx;
                updateMasterCmd.CommandText = @"
UPDATE PurchaseRequisition
SET PrNo = @PrNo, Description = @Description, ConsolidatedFrom = @ConsolidatedFrom, Notes = @Notes, UpdatedAt = @UpdatedAt
WHERE Id = @Id;";
                updateMasterCmd.Parameters.AddWithValue("@PrNo", newPrNo);
                updateMasterCmd.Parameters.AddWithValue("@Description", newDescription);
                updateMasterCmd.Parameters.AddWithValue("@ConsolidatedFrom", newConsolidatedFrom);
                updateMasterCmd.Parameters.AddWithValue("@Notes", newNotes);
                updateMasterCmd.Parameters.AddWithValue("@UpdatedAt", DateTime.Now.ToString("o"));
                updateMasterCmd.Parameters.AddWithValue("@Id", masterPrId.ToString());
                await updateMasterCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // 3. Rebuild line items on master PR from the kept PRs. Kept items REUSE their existing
            // master PrItem Ids (matched by name, preferring equal quantity) so RfqItem and
            // PurchaseOrderItem rows that reference them by PrItemId stay linked — regenerating
            // every Guid severed those links on every partial split.
            var existingMasterItems = new List<(Guid Id, string Name, decimal Qty)>();
            using (var readItemsCmd = connection.CreateCommand())
            {
                readItemsCmd.Transaction = tx;
                readItemsCmd.CommandText = "SELECT Id, ItemName, Quantity FROM PrItem WHERE PrId = @MasterId;";
                readItemsCmd.Parameters.AddWithValue("@MasterId", masterPrId.ToString());
                using var reader = await readItemsCmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    existingMasterItems.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1), (decimal)reader.GetDouble(2)));
                }
            }

            var reusedIds = new HashSet<Guid>();
            var keptItemIds = new List<Guid>();
            int itemSort = 0;
            foreach (var keptPr in keptPrs)
            {
                if (keptPr.Items != null)
                {
                    foreach (var srcItem in keptPr.Items)
                    {
                        var srcName = srcItem.ItemName.Trim();
                        Guid? reuse = null;
                        foreach (var em in existingMasterItems)
                        {
                            if (reusedIds.Contains(em.Id)) continue;
                            if (string.Equals(em.Name?.Trim(), srcName, StringComparison.OrdinalIgnoreCase) && em.Qty == srcItem.Quantity)
                            {
                                reuse = em.Id;
                                break;
                            }
                        }
                        if (reuse == null)
                        {
                            foreach (var em in existingMasterItems)
                            {
                                if (reusedIds.Contains(em.Id)) continue;
                                if (string.Equals(em.Name?.Trim(), srcName, StringComparison.OrdinalIgnoreCase))
                                {
                                    reuse = em.Id;
                                    break;
                                }
                            }
                        }

                        var itemId = reuse ?? Guid.NewGuid();
                        if (reuse.HasValue) reusedIds.Add(reuse.Value);
                        keptItemIds.Add(itemId);

                        using var itemCmd = connection.CreateCommand();
                        itemCmd.Transaction = tx;
                        itemCmd.CommandText = @"
INSERT INTO PrItem (Id, PrId, ItemName, Quantity, Unit, EstimatedUnitPrice, Notes, SortOrder, EstimatedCurrency)
VALUES (@Id, @PrId, @ItemName, @Quantity, @Unit, @EstimatedUnitPrice, @Notes, @SortOrder, @EstimatedCurrency)
ON CONFLICT(Id) DO UPDATE SET
    ItemName = excluded.ItemName,
    Quantity = excluded.Quantity,
    Unit = excluded.Unit,
    EstimatedUnitPrice = excluded.EstimatedUnitPrice,
    Notes = excluded.Notes,
    SortOrder = excluded.SortOrder,
    EstimatedCurrency = excluded.EstimatedCurrency;";

                        itemCmd.Parameters.AddWithValue("@Id", itemId.ToString());
                        itemCmd.Parameters.AddWithValue("@PrId", masterPrId.ToString());
                        itemCmd.Parameters.AddWithValue("@ItemName", srcName);
                        itemCmd.Parameters.AddWithValue("@Quantity", (double)srcItem.Quantity);
                        itemCmd.Parameters.AddWithValue("@Unit", string.IsNullOrWhiteSpace(srcItem.Unit) ? "pcs" : srcItem.Unit.Trim());
                        itemCmd.Parameters.AddWithValue("@EstimatedUnitPrice", srcItem.EstimatedUnitPrice.HasValue ? (double)srcItem.EstimatedUnitPrice.Value : (object)DBNull.Value);
                        itemCmd.Parameters.AddWithValue("@Notes", string.IsNullOrWhiteSpace(srcItem.Notes) ? $"From {keptPr.PrNo}" : $"{srcItem.Notes} (From {keptPr.PrNo})");
                        itemCmd.Parameters.AddWithValue("@EstimatedCurrency", (object?)srcItem.EstimatedCurrency ?? DBNull.Value);
                        itemCmd.Parameters.AddWithValue("@SortOrder", itemSort++);

                        await itemCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }
            }

            // 3b. Prune master RFQ lines that covered the split-out PRs — leaving them behind kept
            // the split-out amounts inside the master's quoted totals. A line is pruned when it
            // references a master item being removed, or is unlinked and named uniquely like a
            // split-out PR's item (names present on both kept and split PRs are left alone).
            var removedMasterItemIds = existingMasterItems.Select(e => e.Id).Where(id => !reusedIds.Contains(id)).ToList();
            var keptNames = new HashSet<string>(
                keptPrs.SelectMany(p => p.Items ?? new ObservableCollection<PrItem>()).Select(i => i.ItemName.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var splitOnlyNames = splitPrs
                .SelectMany(p => p.Items ?? new ObservableCollection<PrItem>())
                .Select(i => i.ItemName.Trim())
                .Where(n => !string.IsNullOrWhiteSpace(n) && !keptNames.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Only RFQs that actually LOSE rows to the prune are re-totaled afterwards — an RFQ
            // whose every line is pruned drops to a NULL quote, but an untouched RFQ (e.g. a
            // lump-sum quote whose item rows carry no prices) must keep its stored amount.
            var affectedRfqIds = new List<string>();
            if (removedMasterItemIds.Count > 0 || splitOnlyNames.Count > 0)
            {
                var idParams = removedMasterItemIds.Select((id, i) => $"@RmId{i}").ToList();
                var nameParams = splitOnlyNames.Select((n, i) => $"@RmName{i}").ToList();
                var conditions = new List<string>();
                if (idParams.Count > 0)
                    conditions.Add($"PrItemId IN ({string.Join(", ", idParams)})");
                if (nameParams.Count > 0)
                    conditions.Add($"(PrItemId IS NULL AND TRIM(ItemName) COLLATE NOCASE IN ({string.Join(", ", nameParams)}))");
                var pruneWhere = $@"
WHERE RfqId IN (SELECT Id FROM RequestForQuotation WHERE PrId = @MasterId)
  AND ({string.Join(" OR ", conditions)})";

                void AddPruneParameters(SqliteCommand cmd)
                {
                    cmd.Parameters.AddWithValue("@MasterId", masterPrId.ToString());
                    for (int i = 0; i < removedMasterItemIds.Count; i++)
                        cmd.Parameters.AddWithValue($"@RmId{i}", removedMasterItemIds[i].ToString());
                    for (int i = 0; i < splitOnlyNames.Count; i++)
                        cmd.Parameters.AddWithValue($"@RmName{i}", splitOnlyNames[i]);
                }

                using (var affectedCmd = connection.CreateCommand())
                {
                    affectedCmd.Transaction = tx;
                    affectedCmd.CommandText = $"SELECT DISTINCT RfqId FROM RfqItem {pruneWhere};";
                    AddPruneParameters(affectedCmd);
                    using var reader = await affectedCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                        affectedRfqIds.Add(reader.GetString(0));
                    }
                }

                using (var pruneCmd = connection.CreateCommand())
                {
                    pruneCmd.Transaction = tx;
                    pruneCmd.CommandText = $"DELETE FROM RfqItem {pruneWhere};";
                    AddPruneParameters(pruneCmd);
                    await pruneCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }

            if (affectedRfqIds.Count > 0)
            {
                using var retotalCmd = connection.CreateCommand();
                retotalCmd.Transaction = tx;
                var rfqParams = affectedRfqIds.Select((id, i) => $"@RfqId{i}").ToList();
                retotalCmd.CommandText = $@"
UPDATE RequestForQuotation
SET QuoteAmount = (SELECT SUM(Quantity * MAX(0, QuotedUnitPrice - COALESCE(Discount, 0)))
                   FROM RfqItem
                   WHERE RfqId = RequestForQuotation.Id AND IsQuoted = 1 AND QuotedUnitPrice > 0)
WHERE Id IN ({string.Join(", ", rfqParams)});";
                for (int i = 0; i < affectedRfqIds.Count; i++)
                    retotalCmd.Parameters.AddWithValue($"@RfqId{i}", affectedRfqIds[i]);
                await retotalCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // Finally drop the master items that belonged to the split-out PRs (their RfqItem
            // references were pruned above; PurchaseOrderItem links fall back to SET NULL + name).
            await DeleteDepartedChildrenAsync(connection, tx, "PrItem", "PrId", masterPrId, keptItemIds).ConfigureAwait(false);

            await tx.CommitAsync().ConfigureAwait(false);

            // These move rows between several PRs at once, so rebuild every PR's search text rather
            // than each operation maintaining its own list of which ones it touched.
            await RebuildAllDerivedDataAsync(connection).ConfigureAwait(false);
        }

        public Task SplitSharedRfqAsync(Guid rfqId) => Task.Run(() => SplitSharedRfqCoreAsync(rfqId));

        public Task<Dictionary<Guid, List<Guid>>> ReorderRfqsAsync(Guid prId, IReadOnlyList<Guid> orderedIds) =>
            Task.Run(() => ReorderRfqsCoreAsync(prId, orderedIds));

        // A shared RFQ is one RFQ sent against several PRs, stored once per PR and recognised by its
        // RFQ number (as SplitSharedRfqAsync recognises it).
        private const string IsShared = "COALESCE(SharedPrs, '') <> '' AND trim(COALESCE(RfqNo, '')) <> ''";

        private async Task<Dictionary<Guid, List<Guid>>> ReorderRfqsCoreAsync(Guid prId, IReadOnlyList<Guid> orderedIds)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            async Task WriteOrderAsync(Guid pr, IReadOnlyList<Guid> ids)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE RequestForQuotation SET SortOrder = @O WHERE Id = @Id AND PrId = @Pr;";
                var pO = cmd.Parameters.Add("@O", SqliteType.Integer);
                var pId = cmd.Parameters.Add("@Id", SqliteType.Text);
                cmd.Parameters.AddWithValue("@Pr", pr.ToString());
                for (var i = 0; i < ids.Count; i++)
                {
                    pO.Value = i;
                    pId.Value = ids[i].ToString();
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }

            await WriteOrderAsync(prId, orderedIds);

            // This PR's shared RFQs, by number, in their new order.
            var sharedNo = new Dictionary<Guid, string>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT Id, RfqNo FROM RequestForQuotation WHERE PrId = @Pr AND {IsShared};";
                cmd.Parameters.AddWithValue("@Pr", prId.ToString());
                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                    sharedNo[Guid.Parse(reader.GetString(0))] = reader.GetString(1);
            }
            var rank = new Dictionary<string, int>();
            foreach (var id in orderedIds)
                if (sharedNo.TryGetValue(id, out var no) && !rank.ContainsKey(no)) rank[no] = rank.Count;

            var changed = new Dictionary<Guid, List<Guid>>();
            if (rank.Count > 1)   // one shared RFQ alone has nothing to line up with
            {
                var others = new List<Guid>();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    var names = rank.Keys.Select((no, i) => { cmd.Parameters.AddWithValue("@N" + i, no); return "@N" + i; });
                    cmd.CommandText = $"SELECT DISTINCT PrId FROM RequestForQuotation WHERE PrId <> @Pr AND {IsShared} AND RfqNo IN ({string.Join(",", names)});";
                    cmd.Parameters.AddWithValue("@Pr", prId.ToString());
                    using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await reader.ReadAsync().ConfigureAwait(false)) others.Add(Guid.Parse(reader.GetString(0)));
                }

                foreach (var other in others)
                {
                    var rows = new List<(Guid Id, string? No)>();
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = $@"SELECT Id, CASE WHEN {IsShared} THEN RfqNo END FROM RequestForQuotation
WHERE PrId = @Pr ORDER BY SortOrder, rowid;";
                        cmd.Parameters.AddWithValue("@Pr", other.ToString());
                        using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                        while (await reader.ReadAsync().ConfigureAwait(false))
                            rows.Add((Guid.Parse(reader.GetString(0)), reader.IsDBNull(1) ? null : reader.GetString(1)));
                    }

                    var result = RfqOrder.AlignShared(rows, rank);
                    if (result.SequenceEqual(rows.Select(r => r.Id))) continue;
                    await WriteOrderAsync(other, result);
                    changed[other] = result;
                }
            }

            tx.Commit();
            return changed;
        }

        private async Task SplitSharedRfqCoreAsync(Guid rfqId)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            string? rfqNo = null;
            using (var getCmd = connection.CreateCommand())
            {
                getCmd.Transaction = tx;
                getCmd.CommandText = "SELECT RfqNo FROM RequestForQuotation WHERE Id = @Id;";
                getCmd.Parameters.AddWithValue("@Id", rfqId.ToString());
                var obj = await getCmd.ExecuteScalarAsync().ConfigureAwait(false);
                rfqNo = obj?.ToString();
            }

            using (var updateCmd = connection.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = @"
UPDATE RequestForQuotation 
SET SharedPrs = '' 
WHERE Id = @Id OR (@RfqNo IS NOT NULL AND RfqNo = @RfqNo);";
                updateCmd.Parameters.AddWithValue("@Id", rfqId.ToString());
                // A blank number links nothing: without this, unlinking one quote with no RFQ number
                // would unlink every other blank-numbered shared quote in the database.
                updateCmd.Parameters.AddWithValue("@RfqNo", string.IsNullOrWhiteSpace(rfqNo) ? DBNull.Value : rfqNo);
                await updateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);
            // No search-blob rebuild: SharedPrs is not part of the blob and nothing else changed.
        }

        public Task SplitCombinedPoAsync(Guid poId) => Task.Run(() => SplitCombinedPoCoreAsync(poId));

        private async Task SplitCombinedPoCoreAsync(Guid poId)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            string? poNo = null;
            using (var getCmd = connection.CreateCommand())
            {
                getCmd.Transaction = tx;
                getCmd.CommandText = "SELECT PoNo FROM PurchaseOrder WHERE Id = @Id;";
                getCmd.Parameters.AddWithValue("@Id", poId.ToString());
                var obj = await getCmd.ExecuteScalarAsync().ConfigureAwait(false);
                poNo = obj?.ToString();
            }

            using (var updateCmd = connection.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = @"
UPDATE PurchaseOrder 
SET CombinedPrs = '' 
WHERE Id = @Id OR (@PoNo IS NOT NULL AND PoNo = @PoNo);";
                updateCmd.Parameters.AddWithValue("@Id", poId.ToString());
                updateCmd.Parameters.AddWithValue("@PoNo", (object?)poNo ?? DBNull.Value);
                await updateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);
            // No search-blob rebuild: CombinedPrs is not part of the blob and nothing else changed.
        }
    }
}
