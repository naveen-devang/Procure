using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Procure.Models;

namespace Procure.Data.Repositories
{
    // Single-entity writes: PR, RFQ, PCR/approval and PO, plus the shared UPSERT helpers.
    public partial class PurchaseRequisitionRepository
    {
        // A charge's own currency and VAT (v31), on quotes and POs alike; NULL follows the quote / PO.
        internal const string ChargeColumns = "FreightCurrency, FreightVatType, OtherChargesCurrency, OtherChargesVatType, DiscountCurrency, DiscountVatType";
        private const string ChargeValues = "@FreightCurrency, @FreightVatType, @OtherChargesCurrency, @OtherChargesVatType, @DiscountCurrency, @DiscountVatType";
        private const string ChargeUpdates = @",
    FreightCurrency = excluded.FreightCurrency, FreightVatType = excluded.FreightVatType,
    OtherChargesCurrency = excluded.OtherChargesCurrency, OtherChargesVatType = excluded.OtherChargesVatType,
    DiscountCurrency = excluded.DiscountCurrency, DiscountVatType = excluded.DiscountVatType";

        private static void AddChargeParameters(SqliteCommand cmd, string? freightCurrency, string? freightVat,
            string? otherCurrency, string? otherVat, string? discountCurrency, string? discountVat)
        {
            static object V(string? s) => string.IsNullOrWhiteSpace(s) ? DBNull.Value : s.Trim();
            cmd.Parameters.AddWithValue("@FreightCurrency", V(freightCurrency));
            cmd.Parameters.AddWithValue("@FreightVatType", V(freightVat));
            cmd.Parameters.AddWithValue("@OtherChargesCurrency", V(otherCurrency));
            cmd.Parameters.AddWithValue("@OtherChargesVatType", V(otherVat));
            cmd.Parameters.AddWithValue("@DiscountCurrency", V(discountCurrency));
            cmd.Parameters.AddWithValue("@DiscountVatType", V(discountVat));
        }

        private static void AddChargeParameters(SqliteCommand cmd, RequestForQuotation q) => AddChargeParameters(cmd,
            q.FreightCurrency, q.FreightVatType, q.OtherChargesCurrency, q.OtherChargesVatType, q.DiscountCurrency, q.DiscountVatType);

        private static void AddChargeParameters(SqliteCommand cmd, PurchaseOrder p) => AddChargeParameters(cmd,
            p.FreightCurrency, p.FreightVatType, p.OtherChargesCurrency, p.OtherChargesVatType, p.DiscountCurrency, p.DiscountVatType);

        // UPSERTs the PurchaseRequisition row only. Shared by SaveAsync (inside its transaction)
        // and SavePrFieldsAsync (standalone), so the UPSERT SQL exists exactly once.
        private static async Task UpsertPrRowAsync(SqliteConnection connection, SqliteTransaction? tx, PurchaseRequisition pr)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO PurchaseRequisition (Id, PrNo, Description, Requestor, Plant, Priority, Status, Notes, CreatedAt, UpdatedAt, ParentPrId, ConsolidatedFrom, PrType, RequestedFor)
VALUES (@Id, @PrNo, @Description, @Requestor, @Plant, @Priority, @Status, @Notes, @CreatedAt, @UpdatedAt, @ParentPrId, @ConsolidatedFrom, @PrType, @RequestedFor)
ON CONFLICT(Id) DO UPDATE SET
    PrNo = excluded.PrNo,
    Description = excluded.Description,
    Requestor = excluded.Requestor,
    RequestedFor = excluded.RequestedFor,
    Plant = excluded.Plant,
    PrType = excluded.PrType,
    Priority = excluded.Priority,
    Status = excluded.Status,
    Notes = excluded.Notes,
    UpdatedAt = excluded.UpdatedAt,
    ParentPrId = excluded.ParentPrId,
    ConsolidatedFrom = excluded.ConsolidatedFrom;";

            cmd.Parameters.AddWithValue("@Id", pr.Id.ToString());
            cmd.Parameters.AddWithValue("@PrNo", pr.PrNo);
            cmd.Parameters.AddWithValue("@Description", pr.Description);
            cmd.Parameters.AddWithValue("@Requestor", pr.Requestor);
            cmd.Parameters.AddWithValue("@RequestedFor", pr.RequestedFor ?? string.Empty);
            cmd.Parameters.AddWithValue("@Plant", string.IsNullOrWhiteSpace(pr.Plant) ? ProcurementPlant.RW01 : pr.Plant);
            cmd.Parameters.AddWithValue("@PrType", string.IsNullOrWhiteSpace(pr.PrType) ? ProcurementPrType.StoresAndSpares : pr.PrType);
            cmd.Parameters.AddWithValue("@Priority", pr.Priority);
            cmd.Parameters.AddWithValue("@Status", pr.Status);
            cmd.Parameters.AddWithValue("@Notes", pr.Notes);
            cmd.Parameters.AddWithValue("@CreatedAt", pr.CreatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@UpdatedAt", pr.UpdatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@ParentPrId", pr.ParentPrId.HasValue ? pr.ParentPrId.Value.ToString() : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@ConsolidatedFrom", pr.ConsolidatedFrom ?? string.Empty);

            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        // Scalar-field-only save: writes the PurchaseRequisition row and nothing else.
        // Use instead of SaveAsync when Items and CustomValues are untouched.
        // Microsoft.Data.Sqlite's *Async methods run synchronously, so every public write method here
        // and in the Restructure partial hops to the thread pool once via Task.Run; page models can
        // await them straight from the UI thread without blocking the dispatcher.
        public Task SavePrFieldsAsync(PurchaseRequisition pr) => Task.Run(() => SavePrFieldsCoreAsync(pr));

        private async Task SavePrFieldsCoreAsync(PurchaseRequisition pr)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            pr.UpdatedAt = DateTime.Now;

            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            // Before the upsert: PrType may be changing, and that moves every material this PR
            // names in or out of the Raw & Packing tab.
            var materialKeys = await MaterialAggregateMaintenance.KeysForPrAsync(connection, null, pr.Id).ConfigureAwait(false);
            await UpsertPrRowAsync(connection, null, pr).ConfigureAwait(false);
            await RefreshSearchIndexAsync(connection, null, pr.Id).ConfigureAwait(false);
            await MaterialAggregateMaintenance.RefreshForPrAsync(connection, null, pr.Id, materialKeys).ConfigureAwait(false);
        }

        /// <summary>
        /// Re-indexes one PR for search after a write that could have changed anything the index
        /// covers. Three indexed child lookups - about 2ms. Every write path that touches a PR, its
        /// items, its RFQs or its POs has to end in one of these or search silently goes stale for
        /// that PR; SearchIndexStaysFresh in DatabaseSelfCheck is what catches it. PCR and approval
        /// writes deliberately do not, because the index does not cover them.
        /// </summary>
        private static async Task RefreshSearchIndexAsync(SqliteConnection connection, SqliteTransaction? tx, Guid prId)
        {
            // FTS5 has no UPDATE: a row is re-indexed by deleting and re-inserting it. Those two
            // statements have to be one atomic step. Without a transaction around them, two saves of
            // the SAME PR arriving together - which is exactly what happens when two approvals are
            // signed at once and UpdateParentPrApprovalState fires twice - interleave as
            // delete/delete/insert/insert, and the second insert collides with the first on the
            // rowid: "SQLite Error 19: constraint failed", shown to the user as a failed save.
            //
            // IMMEDIATE takes the write lock up front rather than on the first write, so the second
            // saver waits at BEGIN (busy_timeout, 5s) instead of getting partway in and failing.
            var owned = tx is null ? (SqliteTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable).ConfigureAwait(false) : null;
            try
            {
                using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = tx ?? owned;
                    cmd.CommandText = DatabaseConstants.SqlDeleteSearchRow + DatabaseConstants.SqlInsertSearchRow;
                    cmd.Parameters.AddWithValue("@SearchPrId", prId.ToString());
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                if (owned is not null) await owned.CommitAsync().ConfigureAwait(false);
            }
            finally
            {
                if (owned is not null) await owned.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Re-indexes whatever a restructure moved, and rebuilds the material aggregates.
        /// The restructure operations move rows between several PRs at once, so both derived stores
        /// are reconciled from the data rather than each operation listing what it touched - the kind
        /// of list that goes stale silently.</summary>
        private static async Task RebuildAllDerivedDataAsync(SqliteConnection connection)
        {
            await ReindexChangedSearchRowsAsync(connection).ConfigureAwait(false);
            await MaterialAggregateMaintenance.RebuildAllAsync(connection).ConfigureAwait(false);
        }

        private static async Task ReindexChangedSearchRowsAsync(SqliteConnection connection)
        {
            // Ask the database which index rows no longer match the text they should hold - a
            // restructure moves a handful of PRs - and re-index only those. Re-indexing the whole
            // table instead cost 1.7 seconds per operation at 20,000 PRs.
            var stale = new List<long>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = DatabaseConstants.SqlStaleSearchRowIds;
                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false)) stale.Add(reader.GetInt64(0));
            }

            if (stale.Count == 0) return;

            // One prepared statement reused across the rows, rather than a new command each time.
            using var ftsCmd = connection.CreateCommand();
            ftsCmd.CommandText = DatabaseConstants.SqlDeleteSearchRowByRowId + DatabaseConstants.SqlInsertSearchRowByRowId;
            var rowid = ftsCmd.Parameters.Add("@Rowid", Microsoft.Data.Sqlite.SqliteType.Integer);
            foreach (var id in stale)
            {
                rowid.Value = id;
                await ftsCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }


        /// <summary>Syncs a PR's item rows to match <paramref name="pr"/>.Items: departed rows are
        /// deleted, survivors UPSERTed under their existing Ids. Deleting and reinserting instead would
        /// fire the ON DELETE SET NULL on RfqItem.PrItemId / PurchaseOrderItem.PrItemId and sever those
        /// links permanently — FK actions run at delete time, so reinserting the same Guid does not
        /// restore them. Callers that only change scalar PR fields must use SavePrFieldsAsync.</summary>
        private static async Task SyncPrItemsAsync(SqliteConnection connection, SqliteTransaction tx, PurchaseRequisition pr)
        {
            var kept = new List<PrItem>();
            if (pr.Items != null)
            {
                foreach (var item in pr.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.ItemName)) continue;
                    item.PrId = pr.Id;
                    item.SortOrder = kept.Count;
                    kept.Add(item);
                }
            }

            await DeleteDepartedChildrenAsync(connection, tx, "PrItem", "PrId", pr.Id, kept.Select(i => i.Id).ToList()).ConfigureAwait(false);

            // One prepared statement reused across every item, rather than a new command - and a
            // fresh SQLite parse/plan of the same UPSERT - per row. Matters for a consolidated PR or
            // a bulk-pasted line list, where "every item" can run to the hundreds.
            using var insItemCmd = connection.CreateCommand();
            insItemCmd.Transaction = tx;
            insItemCmd.CommandText = @"
INSERT INTO PrItem (Id, PrId, ItemName, Quantity, Unit, EstimatedUnitPrice, Notes, SortOrder, EstimatedCurrency)
VALUES (@Id, @PrId, @ItemName, @Quantity, @Unit, @EstimatedUnitPrice, @Notes, @SortOrder, @EstimatedCurrency)
ON CONFLICT(Id) DO UPDATE SET
    PrId = excluded.PrId,
    ItemName = excluded.ItemName,
    Quantity = excluded.Quantity,
    Unit = excluded.Unit,
    EstimatedUnitPrice = excluded.EstimatedUnitPrice,
    Notes = excluded.Notes,
    SortOrder = excluded.SortOrder,
    EstimatedCurrency = excluded.EstimatedCurrency;";

            var pId = insItemCmd.Parameters.Add("@Id", SqliteType.Text);
            var pPrId = insItemCmd.Parameters.Add("@PrId", SqliteType.Text);
            var pItemName = insItemCmd.Parameters.Add("@ItemName", SqliteType.Text);
            var pQuantity = insItemCmd.Parameters.Add("@Quantity", SqliteType.Real);
            var pUnit = insItemCmd.Parameters.Add("@Unit", SqliteType.Text);
            var pEstimatedUnitPrice = insItemCmd.Parameters.Add("@EstimatedUnitPrice", SqliteType.Real);
            var pNotes = insItemCmd.Parameters.Add("@Notes", SqliteType.Text);
            var pSortOrder = insItemCmd.Parameters.Add("@SortOrder", SqliteType.Integer);
            var pEstimatedCurrency = insItemCmd.Parameters.Add("@EstimatedCurrency", SqliteType.Text);

            foreach (var item in kept)
            {
                pId.Value = item.Id.ToString();
                pPrId.Value = item.PrId.ToString();
                pItemName.Value = item.ItemName.Trim();
                pQuantity.Value = (double)item.Quantity;
                pUnit.Value = string.IsNullOrWhiteSpace(item.Unit) ? "pcs" : item.Unit.Trim();
                pEstimatedUnitPrice.Value = item.EstimatedUnitPrice.HasValue ? (double)item.EstimatedUnitPrice.Value : (object)DBNull.Value;
                pNotes.Value = item.Notes ?? string.Empty;
                pSortOrder.Value = item.SortOrder;
                pEstimatedCurrency.Value = (object?)item.EstimatedCurrency ?? DBNull.Value;

                await insItemCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        public Task SaveAsync(PurchaseRequisition pr) => Task.Run(() => SaveCoreAsync(pr));

        private async Task SaveCoreAsync(PurchaseRequisition pr)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            pr.UpdatedAt = DateTime.Now;

            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            // Before the write: PrType may be changing, which moves every material this PR names in
            // or out of the Raw & Packing tab.
            var materialKeysBefore = await MaterialAggregateMaintenance.KeysForPrAsync(connection, null, pr.Id).ConfigureAwait(false);

            using var tx = connection.BeginTransaction();

            await UpsertPrRowAsync(connection, tx, pr).ConfigureAwait(false);

            await SyncPrItemsAsync(connection, tx, pr).ConfigureAwait(false);
            if (pr.CustomValues.Count > 0)
            {
                await CustomColumnRepository.WriteValuesForPrAsync(connection, tx, pr.Id, pr.CustomValues).ConfigureAwait(false);
            }
            await RefreshSearchIndexAsync(connection, tx, pr.Id).ConfigureAwait(false);
            await MaterialAggregateMaintenance.RefreshForPrAsync(connection, tx, pr.Id, materialKeysBefore).ConfigureAwait(false);

            await tx.CommitAsync().ConfigureAwait(false);
        }

        public Task SaveBatchPrsAsync(List<PurchaseRequisition> prs) => Task.Run(() => SaveBatchPrsCoreAsync(prs));

        private async Task SaveBatchPrsCoreAsync(List<PurchaseRequisition> prs)
        {
            if (prs == null || prs.Count == 0) return;

            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            foreach (var pr in prs)
            {
                pr.UpdatedAt = DateTime.Now;
                var materialKeysBefore = await MaterialAggregateMaintenance.KeysForPrAsync(connection, tx, pr.Id).ConfigureAwait(false);
                await UpsertPrRowAsync(connection, tx, pr).ConfigureAwait(false);
                await SyncPrItemsAsync(connection, tx, pr).ConfigureAwait(false);
                if (pr.CustomValues.Count > 0)
                {
                    await CustomColumnRepository.WriteValuesForPrAsync(connection, tx, pr.Id, pr.CustomValues).ConfigureAwait(false);
                }
                await RefreshSearchIndexAsync(connection, tx, pr.Id).ConfigureAwait(false);
                await MaterialAggregateMaintenance.RefreshForPrAsync(connection, tx, pr.Id, materialKeysBefore).ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);
        }

        public Task DeleteAsync(Guid id) => Task.Run(() => DeleteCoreAsync(id));

        private async Task DeleteCoreAsync(Guid id)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            // Before the delete: the PR's POs and their items go with it by cascade, so once the row
            // is gone nothing points at the materials those lines counted towards. Deleting a PR was
            // the one path this was originally missing, and the staleness guard in DatabaseSelfCheck
            // is what caught it.
            var materialKeysBefore = await MaterialAggregateMaintenance.KeysForPrAsync(connection, null, id).ConfigureAwait(false);

            // Before the requisition itself: a virtual table has no foreign key so the index row
            // does not cascade, and it is addressed by the PR's rowid - which stops existing the
            // moment the PR does.
            using (var ftsCmd = connection.CreateCommand())
            {
                ftsCmd.CommandText = DatabaseConstants.SqlDeleteSearchRow;
                ftsCmd.Parameters.AddWithValue("@SearchPrId", id.ToString());
                await ftsCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PurchaseRequisition WHERE Id = @Id;";
            cmd.Parameters.AddWithValue("@Id", id.ToString());

            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

            await MaterialAggregateMaintenance.RefreshKeysAsync(connection, null, materialKeysBefore).ConfigureAwait(false);
        }

        // Deletes only the child rows that are gone from memory, so an unchanged child set writes nothing.
        // Table and column names are compile-time constants; every value is parameterised via BindIdList.
        private static async Task DeleteDepartedChildrenAsync(SqliteConnection connection, SqliteTransaction tx, string table, string parentColumn, Guid parentId, IReadOnlyList<Guid> keepIds)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@ParentId", parentId.ToString());

            // NOT IN () is not valid SQL, so an empty keep set is its own statement rather than an
            // empty placeholder list.
            cmd.CommandText = keepIds.Count == 0
                ? $"DELETE FROM {table} WHERE {parentColumn} = @ParentId;"
                : $"DELETE FROM {table} WHERE {parentColumn} = @ParentId AND Id NOT IN ({BindIdList(cmd, "@Keep", keepIds)});";

            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public Task SaveRfqAsync(RequestForQuotation rfq) => Task.Run(() => SaveRfqCoreAsync(rfq));

        private async Task SaveRfqCoreAsync(RequestForQuotation rfq)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO RequestForQuotation (Id, PrId, RfqNo, Vendor, Status, SentDate, QuoteReceivedDate, QuoteAmount, PaymentTerms, VatType, Freight, OtherCharges, Discount, Incoterms, DeliveryLeadTime, Currency, SharedPrs, Warranty, TechnicalApproval, Rates, " + ChargeColumns + @", SortOrder)
VALUES (@Id, @PrId, @RfqNo, @Vendor, @Status, @SentDate, @QuoteReceivedDate, @QuoteAmount, @PaymentTerms, @VatType, @Freight, @OtherCharges, @Discount, @Incoterms, @DeliveryLeadTime, @Currency, @SharedPrs, @Warranty, @TechnicalApproval, @Rates, " + ChargeValues + ", " + DatabaseConstants.SqlNextRfqSortOrder + @")
-- An edit never moves an RFQ: SortOrder is not in the update list.
ON CONFLICT(Id) DO UPDATE SET
    RfqNo = excluded.RfqNo,
    Vendor = excluded.Vendor,
    Status = excluded.Status,
    SentDate = excluded.SentDate,
    QuoteReceivedDate = excluded.QuoteReceivedDate,
    QuoteAmount = excluded.QuoteAmount,
    PaymentTerms = excluded.PaymentTerms,
    VatType = excluded.VatType,
    Freight = excluded.Freight,
    OtherCharges = excluded.OtherCharges,
    Discount = excluded.Discount,
    Incoterms = excluded.Incoterms,
    DeliveryLeadTime = excluded.DeliveryLeadTime,
    Currency = excluded.Currency,
    SharedPrs = excluded.SharedPrs,
    Warranty = excluded.Warranty,
    TechnicalApproval = excluded.TechnicalApproval,
    Rates = excluded.Rates" + ChargeUpdates + ";";

                cmd.Parameters.AddWithValue("@Id", rfq.Id.ToString());
                cmd.Parameters.AddWithValue("@PrId", rfq.PrId.ToString());
                cmd.Parameters.AddWithValue("@RfqNo", rfq.RfqNo);
                cmd.Parameters.AddWithValue("@Vendor", rfq.Vendor);
                cmd.Parameters.AddWithValue("@Status", rfq.Status);
                cmd.Parameters.AddWithValue("@SentDate", rfq.SentDate.HasValue ? rfq.SentDate.Value.ToString("o") : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@QuoteReceivedDate", rfq.QuoteReceivedDate.HasValue ? rfq.QuoteReceivedDate.Value.ToString("o") : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@QuoteAmount", rfq.BaseAmount > 0 ? (object)rfq.BaseAmount : (rfq.QuoteAmount.HasValue ? rfq.QuoteAmount.Value : (object)DBNull.Value));
                cmd.Parameters.AddWithValue("@PaymentTerms", rfq.PaymentTerms ?? string.Empty);
                cmd.Parameters.AddWithValue("@VatType", rfq.VatType ?? "5%");
                cmd.Parameters.AddWithValue("@Freight", rfq.Freight.HasValue ? rfq.Freight.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@OtherCharges", rfq.OtherCharges.HasValue ? rfq.OtherCharges.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@Discount", rfq.Discount.HasValue ? rfq.Discount.Value : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@Incoterms", rfq.Incoterms ?? string.Empty);
                cmd.Parameters.AddWithValue("@DeliveryLeadTime", rfq.DeliveryLeadTime ?? string.Empty);
                cmd.Parameters.AddWithValue("@Currency", rfq.Currency ?? "AED");
                cmd.Parameters.AddWithValue("@SharedPrs", rfq.SharedPrs ?? string.Empty);
                cmd.Parameters.AddWithValue("@Warranty", rfq.Warranty ?? string.Empty);
                cmd.Parameters.AddWithValue("@TechnicalApproval", rfq.TechnicalApproval ?? string.Empty);
                cmd.Parameters.AddWithValue("@Rates", rfq.Rates ?? string.Empty);
                AddChargeParameters(cmd, rfq);

                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // Save RfqItems
            if (rfq.Items != null)
            {
                // Only a quote whose lines were actually read can say which lines are gone. Deleting
                // against a list that was never loaded wiped the vendor's priced lines.
                if (rfq.ItemsLoaded)
                {
                    await DeleteDepartedChildrenAsync(connection, tx, "RfqItem", "RfqId", rfq.Id, rfq.Items.Select(i => i.Id).ToList()).ConfigureAwait(false);
                }

                // One prepared statement reused across every line, rather than a new command - and a
                // fresh SQLite parse/plan of the same UPSERT - per row.
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO RfqItem (Id, RfqId, PrItemId, ItemName, Quantity, Unit, IsQuoted, QuotedUnitPrice, Discount, LastPrice, PriceNote, Notes, SortOrder, LastPriceCurrency, Currency, VatType)
VALUES (@Id, @RfqId, @PrItemId, @ItemName, @Quantity, @Unit, @IsQuoted, @QuotedUnitPrice, @Discount, @LastPrice, @PriceNote, @Notes, @SortOrder, @LastPriceCurrency, @Currency, @VatType)
ON CONFLICT(Id) DO UPDATE SET
    ItemName = excluded.ItemName,
    Quantity = excluded.Quantity,
    Unit = excluded.Unit,
    IsQuoted = excluded.IsQuoted,
    QuotedUnitPrice = excluded.QuotedUnitPrice,
    Discount = excluded.Discount,
    LastPrice = excluded.LastPrice,
    PriceNote = excluded.PriceNote,
    Notes = excluded.Notes,
    SortOrder = excluded.SortOrder,
    LastPriceCurrency = excluded.LastPriceCurrency,
    Currency = excluded.Currency,
    VatType = excluded.VatType;";

                var pId = cmd.Parameters.Add("@Id", SqliteType.Text);
                var pRfqId = cmd.Parameters.Add("@RfqId", SqliteType.Text);
                var pPrItemId = cmd.Parameters.Add("@PrItemId", SqliteType.Text);
                var pItemName = cmd.Parameters.Add("@ItemName", SqliteType.Text);
                var pQuantity = cmd.Parameters.Add("@Quantity", SqliteType.Real);
                var pUnit = cmd.Parameters.Add("@Unit", SqliteType.Text);
                var pIsQuoted = cmd.Parameters.Add("@IsQuoted", SqliteType.Integer);
                var pQuotedUnitPrice = cmd.Parameters.Add("@QuotedUnitPrice", SqliteType.Real);
                var pDiscount = cmd.Parameters.Add("@Discount", SqliteType.Real);
                var pLastPrice = cmd.Parameters.Add("@LastPrice", SqliteType.Real);
                var pPriceNote = cmd.Parameters.Add("@PriceNote", SqliteType.Text);
                var pNotes = cmd.Parameters.Add("@Notes", SqliteType.Text);
                var pSortOrder = cmd.Parameters.Add("@SortOrder", SqliteType.Integer);
                var pLastPriceCurrency = cmd.Parameters.Add("@LastPriceCurrency", SqliteType.Text);
                var pCurrency = cmd.Parameters.Add("@Currency", SqliteType.Text);
                var pVatType = cmd.Parameters.Add("@VatType", SqliteType.Text);

                int sortOrder = 0;
                foreach (var item in rfq.Items)
                {
                    pId.Value = item.Id.ToString();
                    pRfqId.Value = rfq.Id.ToString();
                    pPrItemId.Value = item.PrItemId.HasValue ? item.PrItemId.Value.ToString() : (object)DBNull.Value;
                    pItemName.Value = item.ItemName;
                    pQuantity.Value = (double)item.Quantity;
                    pUnit.Value = item.Unit ?? "pcs";
                    pIsQuoted.Value = item.IsQuoted ? 1 : 0;
                    pQuotedUnitPrice.Value = item.QuotedUnitPrice.HasValue ? (double)item.QuotedUnitPrice.Value : (object)DBNull.Value;
                    pDiscount.Value = item.Discount.HasValue ? (double)item.Discount.Value : (object)DBNull.Value;
                    pLastPrice.Value = item.LastPrice.HasValue ? (double)item.LastPrice.Value : (object)DBNull.Value;
                    pPriceNote.Value = item.PriceNote ?? string.Empty;
                    pNotes.Value = item.Notes ?? string.Empty;
                    pSortOrder.Value = sortOrder++;
                    pLastPriceCurrency.Value = (object?)item.LastPriceCurrency ?? DBNull.Value;
                    pCurrency.Value = (object?)item.Currency ?? DBNull.Value;
                    pVatType.Value = (object?)item.VatType ?? DBNull.Value;

                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }

            await RefreshSearchIndexAsync(connection, tx, rfq.PrId).ConfigureAwait(false);
            await tx.CommitAsync().ConfigureAwait(false);
        }

        /// <summary>After an order or quote is deleted, lets the requisition's status fall back to what it
        /// still has, so "PO Raised" never outlives its last order. Here rather than in the page so it also
        /// runs when the delete is carried out by the Undo timer, the app closing, or the next launch.
        /// Same transaction as the delete. The rules, and which statuses are never touched, are StatusFlow.</summary>
        private static async Task ReconcileStatusAfterDeleteAsync(SqliteConnection connection, SqliteTransaction tx, Guid prId, bool orderDeleted)
        {
            string? current;
            using (var read = connection.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT Status FROM PurchaseRequisition WHERE Id = @Id;";
                read.Parameters.AddWithValue("@Id", prId.ToString());
                current = (await read.ExecuteScalarAsync().ConfigureAwait(false)) as string;
            }
            if (current is null) return;

            int rfqCount, rfqOutstanding, poCount, poDelivered, pcrCount, pcrApproved;
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                // A quote counts as received the way RequestForQuotation.IsQuoteReceived counts it from its own
                // columns; the PCR as approved the way the board's "PCR awaiting sign" filter does.
                cmd.CommandText = $@"
SELECT
  (SELECT COUNT(*) FROM RequestForQuotation WHERE PrId = @Id),
  (SELECT COUNT(*) FROM RequestForQuotation WHERE PrId = @Id
     AND NOT (Status = @Received OR QuoteReceivedDate IS NOT NULL OR COALESCE(QuoteAmount, 0) > 0)),
  (SELECT COUNT(*) FROM PurchaseOrder WHERE PrId = @Id),
  (SELECT COUNT(*) FROM PurchaseOrder WHERE PrId = @Id AND Status = @Delivered),
  (SELECT COUNT(*) FROM PriceComparisonRequest WHERE PrId = @Id),
  (SELECT COUNT(*) FROM PriceComparisonRequest p WHERE p.PrId = @Id AND NOT ({SqlPcrPending}));";
                cmd.Parameters.AddWithValue("@Id", prId.ToString());
                cmd.Parameters.AddWithValue("@Received", RfqStatus.QuoteReceived);
                cmd.Parameters.AddWithValue("@Delivered", PoStatus.Delivered);
                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                await reader.ReadAsync().ConfigureAwait(false);
                rfqCount = reader.GetInt32(0);
                rfqOutstanding = reader.GetInt32(1);
                poCount = reader.GetInt32(2);
                poDelivered = reader.GetInt32(3);
                pcrCount = reader.GetInt32(4);
                pcrApproved = reader.GetInt32(5);
            }

            var next = StatusFlow.AfterDelete(current, orderDeleted, rfqCount, rfqOutstanding == 0,
                pcrCount > 0, pcrApproved > 0, poCount, poDelivered);
            if (next is null) return;

            using var update = connection.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE PurchaseRequisition SET Status = @Status, UpdatedAt = @Now WHERE Id = @Id;";
            update.Parameters.AddWithValue("@Status", next);
            update.Parameters.AddWithValue("@Now", DateTime.Now.ToString("o"));
            update.Parameters.AddWithValue("@Id", prId.ToString());
            await update.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public Task DeleteRfqAsync(Guid rfqId) => Task.Run(() => DeleteRfqCoreAsync(rfqId));

        private async Task DeleteRfqCoreAsync(Guid rfqId)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            // Read the parent before the row goes, so its search text can be rebuilt afterwards.
            Guid prId;
            using (var lookup = connection.CreateCommand())
            {
                lookup.CommandText = "SELECT PrId FROM RequestForQuotation WHERE Id = @Id;";
                lookup.Parameters.AddWithValue("@Id", rfqId.ToString());
                var found = await lookup.ExecuteScalarAsync().ConfigureAwait(false);
                if (found is null or DBNull) return;
                prId = Guid.Parse((string)found);
            }

            using var tx = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM RequestForQuotation WHERE Id = @Id;";
                cmd.Parameters.AddWithValue("@Id", rfqId.ToString());
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await ReconcileStatusAfterDeleteAsync(connection, tx, prId, orderDeleted: false).ConfigureAwait(false);
            await RefreshSearchIndexAsync(connection, tx, prId).ConfigureAwait(false);
            await tx.CommitAsync().ConfigureAwait(false);
        }

        public Task SavePcrAsync(PriceComparisonRequest pcr) => Task.Run(() => SavePcrCoreAsync(pcr));

        private async Task SavePcrCoreAsync(PriceComparisonRequest pcr)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            using var tx = connection.BeginTransaction();

            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO PriceComparisonRequest (Id, PrId, PcrNo, CreatedAt, Remarks)
VALUES (@Id, @PrId, @PcrNo, @CreatedAt, @Remarks)
ON CONFLICT(Id) DO UPDATE SET
    PcrNo = excluded.PcrNo,
    Remarks = excluded.Remarks;";

                cmd.Parameters.AddWithValue("@Id", pcr.Id.ToString());
                cmd.Parameters.AddWithValue("@PrId", pcr.PrId.ToString());
                cmd.Parameters.AddWithValue("@PcrNo", pcr.PcrNo);
                cmd.Parameters.AddWithValue("@CreatedAt", pcr.CreatedAt.ToString("o"));
                cmd.Parameters.AddWithValue("@Remarks", pcr.Remarks ?? string.Empty);

                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            pcr.EnsureDefaultApprovals();

            // Delete any approvals removed from memory
            if (pcr.Approvals.Count > 0)
            {
                await DeleteDepartedChildrenAsync(connection, tx, "Approval", "PcrId", pcr.Id, pcr.Approvals.Select(a => a.Id).ToList()).ConfigureAwait(false);
            }

            // One prepared statement reused across every stage, rather than a new command - and a
            // fresh SQLite parse/plan of the same UPSERT - per row.
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO Approval (Id, PcrId, Role, SignedByName, Signed, SignedDate, SentDate, ReceivedDate, SortOrder, RequiresMultipleDates)
VALUES (@Id, @PcrId, @Role, @SignedByName, @Signed, @SignedDate, @SentDate, @ReceivedDate, @SortOrder, @RequiresMultipleDates)
ON CONFLICT(Id) DO UPDATE SET
    Role = excluded.Role,
    SignedByName = excluded.SignedByName,
    Signed = excluded.Signed,
    SignedDate = excluded.SignedDate,
    SentDate = excluded.SentDate,
    ReceivedDate = excluded.ReceivedDate,
    SortOrder = excluded.SortOrder,
    RequiresMultipleDates = excluded.RequiresMultipleDates;";

                var pId = cmd.Parameters.Add("@Id", SqliteType.Text);
                var pPcrId = cmd.Parameters.Add("@PcrId", SqliteType.Text);
                var pRole = cmd.Parameters.Add("@Role", SqliteType.Text);
                var pSignedByName = cmd.Parameters.Add("@SignedByName", SqliteType.Text);
                var pSigned = cmd.Parameters.Add("@Signed", SqliteType.Integer);
                var pSignedDate = cmd.Parameters.Add("@SignedDate", SqliteType.Text);
                var pSentDate = cmd.Parameters.Add("@SentDate", SqliteType.Text);
                var pReceivedDate = cmd.Parameters.Add("@ReceivedDate", SqliteType.Text);
                var pSortOrder = cmd.Parameters.Add("@SortOrder", SqliteType.Integer);
                var pRequiresMultipleDates = cmd.Parameters.Add("@RequiresMultipleDates", SqliteType.Integer);

                foreach (var approval in pcr.Approvals)
                {
                    pId.Value = approval.Id.ToString();
                    pPcrId.Value = pcr.Id.ToString();
                    pRole.Value = approval.Role;
                    pSignedByName.Value = (object?)approval.SignedByName ?? DBNull.Value;
                    pSigned.Value = (approval.Signed || approval.ReceivedDate.HasValue) ? 1 : 0;
                    pSignedDate.Value = approval.SignedDate.HasValue ? approval.SignedDate.Value.ToString("o") : (object)DBNull.Value;
                    pSentDate.Value = approval.SentDate.HasValue ? approval.SentDate.Value.ToString("o") : (object)DBNull.Value;
                    pReceivedDate.Value = approval.ReceivedDate.HasValue ? approval.ReceivedDate.Value.ToString("o") : (object)DBNull.Value;
                    pSortOrder.Value = approval.SortOrder;
                    pRequiresMultipleDates.Value = approval.RequiresMultipleDates ? 1 : 0;

                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }

            await tx.CommitAsync().ConfigureAwait(false);
        }

        public Task UpdateApprovalAsync(Approval approval) => Task.Run(() => UpdateApprovalCoreAsync(approval));

        private async Task UpdateApprovalCoreAsync(Approval approval)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
INSERT INTO Approval (Id, PcrId, Role, SignedByName, Signed, SignedDate, SentDate, ReceivedDate, SortOrder, RequiresMultipleDates)
VALUES (@Id, @PcrId, @Role, @SignedByName, @Signed, @SignedDate, @SentDate, @ReceivedDate, @SortOrder, @RequiresMultipleDates)
ON CONFLICT(Id) DO UPDATE SET
    Role = excluded.Role,
    SignedByName = excluded.SignedByName,
    Signed = excluded.Signed,
    SignedDate = excluded.SignedDate,
    SentDate = excluded.SentDate,
    ReceivedDate = excluded.ReceivedDate,
    SortOrder = excluded.SortOrder,
    RequiresMultipleDates = excluded.RequiresMultipleDates;";

            cmd.Parameters.AddWithValue("@Id", approval.Id.ToString());
            cmd.Parameters.AddWithValue("@PcrId", approval.PcrId.ToString());
            cmd.Parameters.AddWithValue("@Role", approval.Role);
            cmd.Parameters.AddWithValue("@SignedByName", (object?)approval.SignedByName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Signed", (approval.Signed || approval.ReceivedDate.HasValue) ? 1 : 0);
            cmd.Parameters.AddWithValue("@SignedDate", approval.SignedDate.HasValue ? approval.SignedDate.Value.ToString("o") : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@SentDate", approval.SentDate.HasValue ? approval.SentDate.Value.ToString("o") : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@ReceivedDate", approval.ReceivedDate.HasValue ? approval.ReceivedDate.Value.ToString("o") : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@SortOrder", approval.SortOrder);
            cmd.Parameters.AddWithValue("@RequiresMultipleDates", approval.RequiresMultipleDates ? 1 : 0);

            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public Task SavePoAsync(PurchaseOrder po) => Task.Run(() => SavePoCoreAsync(po));

        private async Task SavePoCoreAsync(PurchaseOrder po)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            // Before the write: saving a PO rewrites its item rows, so a renamed or removed line
            // changes the totals of the material it moved away from as well as the one it lands on.
            var materialKeysBefore = await MaterialAggregateMaintenance.KeysForPrAsync(connection, null, po.PrId).ConfigureAwait(false);

            using var tx = connection.BeginTransaction();

            try
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO PurchaseOrder (Id, PrId, PoNo, Vendor, LinkedRfqId, Value, Status, Date, CombinedPrs, Currency, BaseAmount, Freight, OtherCharges, Discount, VatType, TransportContractNumber, TransporterName, TransportRatePerUnit, TransportTotal, TransportMode, Rates, " + ChargeColumns + @")
VALUES (@Id, @PrId, @PoNo, @Vendor, @LinkedRfqId, @Value, @Status, @Date, @CombinedPrs, @Currency, @BaseAmount, @Freight, @OtherCharges, @Discount, @VatType, @TransportContractNumber, @TransporterName, @TransportRatePerUnit, @TransportTotal, @TransportMode, @Rates, " + ChargeValues + @")
ON CONFLICT(Id) DO UPDATE SET
    PoNo = excluded.PoNo,
    Vendor = excluded.Vendor,
    LinkedRfqId = excluded.LinkedRfqId,
    Value = excluded.Value,
    Status = excluded.Status,
    Date = excluded.Date,
    CombinedPrs = excluded.CombinedPrs,
    Currency = excluded.Currency,
    BaseAmount = excluded.BaseAmount,
    Freight = excluded.Freight,
    OtherCharges = excluded.OtherCharges,
    Discount = excluded.Discount,
    VatType = excluded.VatType,
    TransportContractNumber = excluded.TransportContractNumber,
    TransporterName = excluded.TransporterName,
    TransportRatePerUnit = excluded.TransportRatePerUnit,
    TransportTotal = excluded.TransportTotal,
    TransportMode = excluded.TransportMode,
    Rates = excluded.Rates" + ChargeUpdates + ";";

                cmd.Parameters.AddWithValue("@Id", po.Id.ToString());
                cmd.Parameters.AddWithValue("@PrId", po.PrId.ToString());
                cmd.Parameters.AddWithValue("@PoNo", po.PoNo ?? string.Empty);
                cmd.Parameters.AddWithValue("@Vendor", po.Vendor ?? string.Empty);
                cmd.Parameters.AddWithValue("@LinkedRfqId", po.LinkedRfqId.HasValue ? po.LinkedRfqId.Value.ToString() : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@Value", po.Value);
                cmd.Parameters.AddWithValue("@Status", po.Status ?? PoStatus.Raised);
                cmd.Parameters.AddWithValue("@Date", po.Date.HasValue ? po.Date.Value.ToString("o") : (object)DBNull.Value);
                cmd.Parameters.AddWithValue("@CombinedPrs", po.CombinedPrs ?? string.Empty);
                cmd.Parameters.AddWithValue("@Currency", string.IsNullOrWhiteSpace(po.Currency) ? "AED" : po.Currency);
                cmd.Parameters.AddWithValue("@BaseAmount", po.BaseAmount.HasValue ? (object)po.BaseAmount.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@Freight", po.Freight.HasValue ? (object)po.Freight.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@OtherCharges", po.OtherCharges.HasValue ? (object)po.OtherCharges.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@Discount", po.Discount.HasValue ? (object)po.Discount.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@VatType", string.IsNullOrWhiteSpace(po.VatType) ? "5%" : po.VatType);
                cmd.Parameters.AddWithValue("@TransportContractNumber", (object?)po.TransportContractNumber ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@TransporterName", (object?)po.TransporterName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@TransportRatePerUnit", po.TransportRatePerUnit.HasValue ? (object)po.TransportRatePerUnit.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@TransportTotal", po.TransportTotal.HasValue ? (object)po.TransportTotal.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@TransportMode", string.IsNullOrWhiteSpace(po.TransportMode) ? TransportModes.Order : po.TransportMode);
                cmd.Parameters.AddWithValue("@Rates", po.Rates ?? string.Empty);
                AddChargeParameters(cmd, po);

                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

                // Save PO Items: drop only the departed rows, then UPSERT the survivors, so a PO
                // whose items did not change writes no item rows at all.
                // Line order is persisted in SortOrder, so it survives the switch from
                // delete-and-reinsert to UPSERT.
                // As for quotes: an order whose lines were never read cannot say which are departed.
                if (po.ItemsLoaded)
                {
                    await DeleteDepartedChildrenAsync(connection, tx, "PurchaseOrderItem", "PoId", po.Id, po.Items?.Select(i => i.Id).ToList() ?? new List<Guid>()).ConfigureAwait(false);
                }

                if (po.Items != null && po.Items.Count > 0)
                {
                    // One prepared statement reused across every line, rather than a new command -
                    // and a fresh SQLite parse/plan of the same UPSERT - per row.
                    using var itemCmd = connection.CreateCommand();
                    itemCmd.Transaction = tx;
                    itemCmd.CommandText = @"
INSERT INTO PurchaseOrderItem (Id, PoId, PrItemId, RfqItemId, ItemName, Quantity, Unit, UnitPrice, Discount, LineTotal, SortOrder, Currency, VatType)
VALUES (@Id, @PoId, @PrItemId, @RfqItemId, @ItemName, @Quantity, @Unit, @UnitPrice, @Discount, @LineTotal, @SortOrder, @Currency, @VatType)
ON CONFLICT(Id) DO UPDATE SET
    PoId = excluded.PoId,
    PrItemId = excluded.PrItemId,
    RfqItemId = excluded.RfqItemId,
    ItemName = excluded.ItemName,
    Quantity = excluded.Quantity,
    Unit = excluded.Unit,
    UnitPrice = excluded.UnitPrice,
    Discount = excluded.Discount,
    LineTotal = excluded.LineTotal,
    SortOrder = excluded.SortOrder,
    Currency = excluded.Currency,
    VatType = excluded.VatType;";

                    var iSortOrder = itemCmd.Parameters.Add("@SortOrder", SqliteType.Integer);
                    var iId = itemCmd.Parameters.Add("@Id", SqliteType.Text);
                    var iPoId = itemCmd.Parameters.Add("@PoId", SqliteType.Text);
                    var iPrItemId = itemCmd.Parameters.Add("@PrItemId", SqliteType.Text);
                    var iRfqItemId = itemCmd.Parameters.Add("@RfqItemId", SqliteType.Text);
                    var iItemName = itemCmd.Parameters.Add("@ItemName", SqliteType.Text);
                    var iQuantity = itemCmd.Parameters.Add("@Quantity", SqliteType.Real);
                    var iUnit = itemCmd.Parameters.Add("@Unit", SqliteType.Text);
                    var iUnitPrice = itemCmd.Parameters.Add("@UnitPrice", SqliteType.Real);
                    var iDiscount = itemCmd.Parameters.Add("@Discount", SqliteType.Real);
                    var iLineTotal = itemCmd.Parameters.Add("@LineTotal", SqliteType.Real);
                    var iCurrency = itemCmd.Parameters.Add("@Currency", SqliteType.Text);
                    var iVatType = itemCmd.Parameters.Add("@VatType", SqliteType.Text);

                    // Same reuse for the nested transport-allocation UPSERT, shared across every
                    // item's allocations rather than rebuilt per item or per allocation.
                    using var tCmd = connection.CreateCommand();
                    tCmd.Transaction = tx;
                    tCmd.CommandText = @"
INSERT INTO PoItemTransport (Id, PoItemId, Quantity, ContractNumber, TransporterName, RatePerUnit, SortOrder)
VALUES (@Id, @PoItemId, @Quantity, @ContractNumber, @TransporterName, @RatePerUnit, @SortOrder)
ON CONFLICT(Id) DO UPDATE SET
    PoItemId = excluded.PoItemId,
    Quantity = excluded.Quantity,
    ContractNumber = excluded.ContractNumber,
    TransporterName = excluded.TransporterName,
    RatePerUnit = excluded.RatePerUnit,
    SortOrder = excluded.SortOrder;";
                    var tId = tCmd.Parameters.Add("@Id", SqliteType.Text);
                    var tPoItemId = tCmd.Parameters.Add("@PoItemId", SqliteType.Text);
                    var tQuantity = tCmd.Parameters.Add("@Quantity", SqliteType.Real);
                    var tContractNumber = tCmd.Parameters.Add("@ContractNumber", SqliteType.Text);
                    var tTransporterName = tCmd.Parameters.Add("@TransporterName", SqliteType.Text);
                    var tRatePerUnit = tCmd.Parameters.Add("@RatePerUnit", SqliteType.Real);
                    var tSortOrder = tCmd.Parameters.Add("@SortOrder", SqliteType.Integer);

                    int poSortOrder = 0;
                    foreach (var item in po.Items)
                    {
                        item.SortOrder = poSortOrder++;

                        iSortOrder.Value = item.SortOrder;
                        iId.Value = item.Id.ToString();
                        iPoId.Value = po.Id.ToString();
                        iPrItemId.Value = item.PrItemId.HasValue ? item.PrItemId.Value.ToString() : (object)DBNull.Value;
                        iRfqItemId.Value = item.RfqItemId.HasValue ? item.RfqItemId.Value.ToString() : (object)DBNull.Value;
                        iItemName.Value = item.ItemName ?? string.Empty;
                        iQuantity.Value = item.Quantity;
                        iUnit.Value = item.Unit ?? "pcs";
                        iUnitPrice.Value = item.UnitPrice.HasValue ? (object)item.UnitPrice.Value : DBNull.Value;
                        iDiscount.Value = item.Discount.HasValue ? (object)item.Discount.Value : DBNull.Value;
                        iLineTotal.Value = item.LineTotal;
                        iCurrency.Value = (object?)item.Currency ?? DBNull.Value;
                        iVatType.Value = (object?)item.VatType ?? DBNull.Value;

                        await itemCmd.ExecuteNonQueryAsync().ConfigureAwait(false);

                        // Transport allocations, line-transport orders only. A whole-order PO owns
                        // none, and is cleared in one statement after the loop rather than paying a
                        // delete per item on every save.
                        if (!po.IsLineTransport) continue;

                        var allocations = item.Transports?.ToList() ?? new List<PoItemTransport>();

                        await DeleteDepartedChildrenAsync(connection, tx, "PoItemTransport", "PoItemId", item.Id,
                            allocations.Select(t => t.Id).ToList()).ConfigureAwait(false);

                        var transportSort = 0;
                        foreach (var t in allocations)
                        {
                            t.PoItemId = item.Id;
                            t.SortOrder = transportSort++;

                            tId.Value = t.Id.ToString();
                            tPoItemId.Value = item.Id.ToString();
                            tQuantity.Value = t.Quantity;
                            tContractNumber.Value = (object?)t.ContractNumber ?? DBNull.Value;
                            tTransporterName.Value = (object?)t.TransporterName ?? DBNull.Value;
                            tRatePerUnit.Value = t.RatePerUnit.HasValue ? (object)t.RatePerUnit.Value : DBNull.Value;
                            tSortOrder.Value = t.SortOrder;
                            await tCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                        }
                    }
                }

                // One statement for a whole-order PO instead of one per line. This is the common
                // case, and the per-line version was costing a query per item on every save.
                if (!po.IsLineTransport)
                {
                    using var clearCmd = connection.CreateCommand();
                    clearCmd.Transaction = tx;
                    clearCmd.CommandText =
                        "DELETE FROM PoItemTransport WHERE PoItemId IN (SELECT Id FROM PurchaseOrderItem WHERE PoId = @ClearPoId);";
                    clearCmd.Parameters.AddWithValue("@ClearPoId", po.Id.ToString());
                    await clearCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                await RefreshSearchIndexAsync(connection, tx, po.PrId).ConfigureAwait(false);
                await MaterialAggregateMaintenance.RefreshForPrAsync(connection, tx, po.PrId, materialKeysBefore).ConfigureAwait(false);
                await tx.CommitAsync().ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync().ConfigureAwait(false);
                throw;
            }
        }

        public Task DeletePoAsync(Guid poId) => Task.Run(() => DeletePoCoreAsync(poId));

        private async Task DeletePoCoreAsync(Guid poId)
        {
            await _db.InitializeAsync().ConfigureAwait(false);
            using var connection = _db.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);

            Guid prId;
            using (var lookup = connection.CreateCommand())
            {
                lookup.CommandText = "SELECT PrId FROM PurchaseOrder WHERE Id = @Id;";
                lookup.Parameters.AddWithValue("@Id", poId.ToString());
                var found = await lookup.ExecuteScalarAsync().ConfigureAwait(false);
                if (found is null or DBNull) return;
                prId = Guid.Parse((string)found);
            }

            // Before the delete: once the PO's items are gone there is nothing left pointing at the
            // materials they counted towards.
            var materialKeysBefore = await MaterialAggregateMaintenance.KeysForPrAsync(connection, null, prId).ConfigureAwait(false);

            using var tx = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM PurchaseOrder WHERE Id = @Id;";
                cmd.Parameters.AddWithValue("@Id", poId.ToString());
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await ReconcileStatusAfterDeleteAsync(connection, tx, prId, orderDeleted: true).ConfigureAwait(false);
            await RefreshSearchIndexAsync(connection, tx, prId).ConfigureAwait(false);
            await MaterialAggregateMaintenance.RefreshKeysAsync(connection, tx, materialKeysBefore).ConfigureAwait(false);
            await tx.CommitAsync().ConfigureAwait(false);
        }
    }
}
