using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Procure.Abstractions;
using Procure.Data.Repositories;
using Procure.Models;
using Procure.Services;
using Procure.Services.Export;
using Procure.Utilities;

namespace Procure.PageModels
{
    // Batch operations over the current selection: one shared RFQ, one combined PO.
    public partial class PrListPageModel
    {
        // Batch Shared RFQ modal state
        [ObservableProperty]
        public partial bool IsBatchRfqModalVisible { get; set; }

        [ObservableProperty]
        public partial string BatchRfqNo { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchRfqVendor { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchRfqCurrency { get; set; } = "AED";

        [ObservableProperty]
        public partial decimal? BatchRfqQuoteAmount { get; set; }

        [ObservableProperty]
        public partial decimal? BatchRfqFreight { get; set; }

        [ObservableProperty]
        public partial decimal? BatchRfqOtherCharges { get; set; }

        [ObservableProperty]
        public partial decimal? BatchRfqDiscount { get; set; }

        [ObservableProperty]
        public partial string BatchRfqPaymentTerms { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchRfqVatType { get; set; } = "5%";

        [ObservableProperty]
        public partial string BatchRfqIncoterms { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchRfqDeliveryLeadTime { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchRfqWarranty { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchRfqTechnicalApproval { get; set; } = TechnicalApprovalNotSet;

        [ObservableProperty]
        public partial string BatchRfqPrsSummary { get; set; } = string.Empty;

        [ObservableProperty]
        public partial ObservableCollection<RfqItem> BatchEditingRfqItems { get; set; } = new();

        [ObservableProperty]
        public partial bool HasBatchEditingRfqItems { get; set; }

        [ObservableProperty]
        public partial decimal CalculatedBatchRfqBaseTotal { get; set; }

        [ObservableProperty]
        public partial decimal CalculatedBatchRfqVatAmount { get; set; }

        [ObservableProperty]
        public partial decimal CalculatedBatchRfqGrandTotal { get; set; }

        [ObservableProperty]
        public partial string FormattedCalculatedBatchRfqGrandTotal { get; set; } = string.Empty;

        // Mirrors the single-RFQ modal: tracks whether the lump sum was machine-synced from the
        // items so clearing every price zeroes the total instead of resurrecting the stale sum.
        private bool _batchRfqQuoteAmountAutoSynced;
        private bool _syncingBatchRfqQuoteAmount;

        partial void OnBatchRfqQuoteAmountChanged(decimal? value)
        {
            if (_syncingBatchRfqQuoteAmount)
            {
                // The recalc itself is writing the synced sum; re-entering it doubled every pass.
                return;
            }
            _batchRfqQuoteAmountAutoSynced = false;
            RecalculateBatchRfqTotals();
        }
        partial void OnBatchRfqFreightChanged(decimal? value) => RecalculateBatchRfqTotals();
        partial void OnBatchRfqOtherChargesChanged(decimal? value) => RecalculateBatchRfqTotals();
        partial void OnBatchRfqDiscountChanged(decimal? value) => RecalculateBatchRfqTotals();
        partial void OnBatchRfqVatTypeChanged(string value) { FollowBatchRfqDefaults(); RecalculateBatchRfqTotals(); MarkBatchRfqTermTouched(nameof(BatchRfqVatType)); }
        partial void OnBatchRfqCurrencyChanged(string value) { FollowBatchRfqDefaults(); RecalculateBatchRfqTotals(); MarkBatchRfqTermTouched(nameof(BatchRfqCurrency)); }

        // Batch Combined PO modal state
        [ObservableProperty]
        public partial bool IsBatchPoModalVisible { get; set; }

        [ObservableProperty]
        public partial string BatchPoNo { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string BatchPoVendor { get; set; } = string.Empty;

        [ObservableProperty]
        public partial decimal BatchPoTotalValue { get; set; }

        [ObservableProperty]
        public partial string BatchPoStatus { get; set; } = PoStatus.Raised;

        [ObservableProperty]
        public partial string BatchPoCurrency { get; set; } = "AED";

        // ================= BATCH SHARED RFQ OPERATIONS =================

        private bool _inBatchRfqRecalc;

        public void RecalculateBatchRfqTotals()
        {
            // Syncing the rate rows can write a rate, whose change asks for this again.
            if (_inBatchRfqRecalc) return;
            _inBatchRfqRecalc = true;
            try { RecalculateBatchRfqTotalsCore(); }
            finally { _inBatchRfqRecalc = false; }
        }

        private void RecalculateBatchRfqTotalsCore()
        {
            var cur = string.IsNullOrWhiteSpace(BatchRfqCurrency) ? "AED" : BatchRfqCurrency;
            var vatType = string.IsNullOrWhiteSpace(BatchRfqVatType) ? "5%" : BatchRfqVatType;
            foreach (var tag in BatchRfqChargeTags) { tag.MainCurrency = QuoteMath.Cur(cur); tag.MainVat = QuoteMath.Vat(vatType); }
            var charges = BatchRfqCharges();
            SyncBatchRfqRates(QuotedMoney(BatchEditingRfqItems), charges);
            var rates = QuoteMath.RateTable(BatchRfqRates);

            // The lines when any is priced (each in its own currency and VAT); otherwise the lump sum.
            IEnumerable<MoneyLine> lines = new[] { new MoneyLine(BatchRfqQuoteAmount ?? 0m, null, null) };
            if (BatchEditingRfqItems != null && BatchEditingRfqItems.Count > 0)
            {
                var quoted = BatchEditingRfqItems.Where(i => i.IsQuoted).ToList();
                if (quoted.Any(i => i.LineTotal > 0))
                {
                    lines = quoted.Select(i => new MoneyLine(i.LineTotal, i.Currency, i.VatType)).ToList();
                    var itemsBase = Math.Round(QuoteMath.Compute(cur, vatType, lines, 0m, 0m, 0m, rates).Base, 2);
                    _syncingBatchRfqQuoteAmount = true;
                    BatchRfqQuoteAmount = itemsBase;
                    _syncingBatchRfqQuoteAmount = false;
                    _batchRfqQuoteAmountAutoSynced = true;
                }
                else if (_batchRfqQuoteAmountAutoSynced)
                {
                    _syncingBatchRfqQuoteAmount = true;
                    BatchRfqQuoteAmount = null;
                    _syncingBatchRfqQuoteAmount = false;
                    _batchRfqQuoteAmountAutoSynced = false;
                    lines = new[] { new MoneyLine(0m, null, null) };
                }
            }

            var t = QuoteMath.Compute(cur, vatType, lines, charges, rates);
            CalculatedBatchRfqBaseTotal = t.Base;
            BatchRfqDiscountPercentBase = BatchRfqDiscountTag.HasOverride
                ? QuoteMath.GroupLines(lines, BatchRfqDiscountTag.Currency, BatchRfqDiscountTag.VatType, cur, vatType)
                : t.Base;
            HasBatchRfqUnusedDiscount = t.UnusedDiscount >= 0.005m;
            BatchRfqUnusedDiscount = HasBatchRfqUnusedDiscount ? UnusedDiscountText(t, cur) : string.Empty;
            CalculatedBatchRfqVatAmount = t.Vat;
            CalculatedBatchRfqGrandTotal = t.Total;
            FormattedCalculatedBatchRfqGrandTotal = $"{(t.HasForeignLines ? "≈ " : string.Empty)}{cur} {t.Total:N2}";
            BatchRfqVatText = t.HasMixedVat && t.RcVat > 0m ? $"VAT: {t.Vat:N2} · Reverse charge: ({t.RcVat:N2})" : $"VAT: {t.Vat:N2}";
            BatchRfqPay = t.PayText.Length > 0 ? "Pay the vendor " + t.PayText : string.Empty;
            HasBatchRfqPay = t.PayText.Length > 0;
            HasBatchEditingRfqItems = BatchEditingRfqItems != null && BatchEditingRfqItems.Count > 0;
            OnPropertyChanged(nameof(AllBatchRfqItemsSelected));
        }

        public bool AllBatchRfqItemsSelected => BatchEditingRfqItems is { Count: > 0 } && BatchEditingRfqItems.All(i => i.IsQuoted);

        private void OnBatchEditingRfqItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            // "850 aed" typed on an AED quote is no exception: the line follows the quote.
            if (e.PropertyName == nameof(RfqItem.Currency) && sender is RfqItem { Currency: { } lineCurrency } line
                && QuoteMath.Override(lineCurrency, BatchRfqCurrency) is null)
            {
                line.Currency = null;   // raises this again, which re-totals
                return;
            }

            // LineTotal is only a companion notification of the four source properties below;
            // matching it too ran the recalc twice for every edit.
            if (e.PropertyName == nameof(RfqItem.IsQuoted) ||
                e.PropertyName == nameof(RfqItem.QuotedUnitPrice) ||
                e.PropertyName == nameof(RfqItem.Discount) ||
                e.PropertyName == nameof(RfqItem.Quantity) ||
                e.PropertyName == nameof(RfqItem.Currency) ||
                e.PropertyName == nameof(RfqItem.VatType))
            {
                RecalculateBatchRfqTotals();
            }
        }

        [RelayCommand]
        public void SelectAllBatchRfqItems()
        {
            foreach (var item in BatchEditingRfqItems)
            {
                item.IsQuoted = true;
            }
            RecalculateBatchRfqTotals();
        }

        [RelayCommand]
        public void DeselectAllBatchRfqItems()
        {
            foreach (var item in BatchEditingRfqItems)
            {
                item.IsQuoted = false;
            }
            RecalculateBatchRfqTotals();
        }

        [RelayCommand]
        public void ToggleAllBatchRfqItems()
        {
            if (AllBatchRfqItemsSelected) DeselectAllBatchRfqItems();
            else SelectAllBatchRfqItems();
        }

        [RelayCommand]
        public async Task CopySelectedBatchRfqItemsForEmailAsync()
        {
            if (BatchEditingRfqItems == null || BatchEditingRfqItems.Count == 0)
            {
                    await _dialogs.DisplayAlertAsync("No Items", "There are no items in this shared RFQ to copy.", "OK");
                return;
            }

            var selectedItems = BatchEditingRfqItems.Where(i => i.IsQuoted && !string.IsNullOrWhiteSpace(i.ItemName)).ToList();
            if (selectedItems.Count == 0)
            {
                    await _dialogs.DisplayAlertAsync("No Selected Items", "Please select at least one item to copy for email.", "OK");
                return;
            }

            try
            {
                await RfqClipboardFormatter.CopyToClipboardAsync(selectedItems);
                ShowToast($"Copied {selectedItems.Count} item(s) for email");
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
        }

        /// <summary>The batch dialog's "Paste Prices from Excel" - same rule as the single RFQ one:
        /// button only, never Ctrl+V inside a price box.</summary>
        [RelayCommand]
        public async Task PasteBatchRfqPricingFromClipboardAsync()
        {
            try
            {
                if (BatchEditingRfqItems == null || BatchEditingRfqItems.Count == 0)
                {
                    await _dialogs.DisplayAlertAsync("No Lines", "There are no quote lines to paste prices into.", "OK");
                    return;
                }

                if (!await _clipboard.HasTextAsync())
                {
                    await _dialogs.DisplayAlertAsync("Clipboard Empty", "No text found on clipboard. Copy the price column from Excel first.", "OK");
                    return;
                }

                var text = await _clipboard.GetTextAsync();
                if (string.IsNullOrWhiteSpace(text))
                {
                    await _dialogs.DisplayAlertAsync("Clipboard Empty", "Clipboard text is empty.", "OK");
                    return;
                }

                var applied = HandleBatchRfqPricingPaste(BatchEditingRfqItems[0], text, RfqPricingColumn.UnitPrice);
                if (applied == 0)
                {
                    await _dialogs.DisplayAlertAsync("No Prices Found", "Could not read any prices from the copied text.", "OK");
                    return;
                }

                ShowToast($"Pasted prices into {applied} line(s)");
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
        }

        /// <summary>Applies pasted pricing rows down from <paramref name="startItem"/>; returns the
        /// number of lines written.</summary>
        public int HandleBatchRfqPricingPaste(RfqItem startItem, string rawText, RfqPricingColumn targetColumn)
        {
            if (string.IsNullOrWhiteSpace(rawText) || BatchEditingRfqItems == null || BatchEditingRfqItems.Count == 0) return 0;

            var rows = ClipboardItemParser.ParseRfqPricingData(rawText, targetColumn);
            if (rows.Count == 0) return 0;

            var startIndex = BatchEditingRfqItems.IndexOf(startItem);
            if (startIndex < 0) startIndex = 0;

            int applied = 0;
            for (int i = 0; i < rows.Count && (startIndex + i) < BatchEditingRfqItems.Count; i++)
            {
                applied++;
                var targetItem = BatchEditingRfqItems[startIndex + i];
                var row = rows[i];

                if (row.HasUnitPrice)
                {
                    targetItem.QuotedUnitPrice = row.UnitPrice;
                    // "1240 USD" pasted: the line is in USD (same as the quote's: follows it).
                    if (row.UnitPriceCurrency is { } pastedCurrency)
                        targetItem.Currency = QuoteMath.Override(pastedCurrency, BatchRfqCurrency);
                    // Blank pasted cell explicitly un-quotes the row (keeps column alignment).
                    targetItem.IsQuoted = row.UnitPrice.HasValue;
                }

                if (row.HasDiscount)
                {
                    targetItem.Discount = ResolvePastedDiscount(row, targetItem);
                }

                if (row.HasLastPrice)
                {
                    targetItem.LastPrice = row.LastPrice;
                }
            }

            RecalculateBatchRfqTotals();
            return applied;
        }

        [RelayCommand]
        public async Task OpenBatchRfqModalAsync()
        {
            var selected = _loadedPrs.Where(p => p.IsSelected).ToList();
            await EnsureHydratedAsync(selected);   // the selection comes from the board, so it is shallow
            if (selected.Count < 1)
            {
                    await _dialogs.DisplayAlertAsync("Shared RFQ", "Please select at least 1 requisition.", "OK");
                return;
            }

            BatchRfqPrsSummary = $"Shared across {selected.Count} PR(s): {string.Join(", ", selected.Select(p => p.PrNo))}";

            var cleanNumbers = selected.Select(p =>
            {
                var no = p.PrNo.Trim();
                if (no.StartsWith("PR-", StringComparison.OrdinalIgnoreCase))
                    return no.Substring(3).Trim();
                if (no.StartsWith("PR ", StringComparison.OrdinalIgnoreCase))
                    return no.Substring(3).Trim();
                return no;
            }).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

            BatchRfqNo = cleanNumbers.Count > 0 ? $"RFQ-{string.Join("/", cleanNumbers)}" : $"RFQ-BUNDLE-{DateTime.Now:MMdd}-{new Random().Next(100, 999)}";
            BatchRfqVendor = string.Empty;
            BatchRfqCurrency = string.IsNullOrWhiteSpace(_settingsService.DefaultCurrency) ? "AED" : _settingsService.DefaultCurrency;
            BatchRfqQuoteAmount = null;
            _batchRfqQuoteAmountAutoSynced = false;
            BatchRfqFreight = null;
            BatchRfqOtherCharges = null;
            BatchRfqDiscount = null;
            BatchRfqPaymentTerms = string.Empty;
            BatchRfqVatType = "5%";
            BatchRfqIncoterms = "DDP";
            BatchRfqDeliveryLeadTime = string.Empty;
            BatchRfqWarranty = string.Empty;
            BatchRfqTechnicalApproval = TechnicalApprovalNotSet;
            LoadBatchRfqChargeTags();
            ResetBatchRfqTermsTouched();   // the defaults above are the form's, not the user's

            foreach (var item in BatchEditingRfqItems)
                item.PropertyChanged -= OnBatchEditingRfqItemPropertyChanged;

            BatchEditingRfqItems.Clear();
            BatchRfqRates.Clear();

            // Consolidate line items from all selected PRs
            int sort = 0;
            foreach (var pr in selected)
            {
                if (pr.Items != null && pr.Items.Count > 0)
                {
                    foreach (var prItem in pr.Items)
                    {
                        var rfqItem = new RfqItem
                        {
                            Id = Guid.NewGuid(),
                            PrItemId = prItem.Id,
                            ItemName = prItem.ItemName,
                            Quantity = prItem.Quantity,
                            Unit = prItem.Unit,
                            IsQuoted = true,
                            QuotedUnitPrice = null,
                            Discount = null,
                            LastPrice = prItem.EstimatedUnitPrice,
                            LastPriceCurrency = prItem.EstimatedCurrency,
                            Notes = pr.PrNo, // stores PR number for row badge and PR-item binding
                            SortOrder = sort++
                        };
                        rfqItem.PropertyChanged += OnBatchEditingRfqItemPropertyChanged;
                        BatchEditingRfqItems.Add(rfqItem);
                    }
                }
            }

            RecalculateBatchRfqTotals();
            IsBatchRfqModalVisible = true;
            _ = FillLastPricesAsync(BatchEditingRfqItems.ToList(), selected.Select(p => p.Id).ToList());
        }

        [RelayCommand]
        public void CloseBatchRfqModal()
        {
            foreach (var item in BatchEditingRfqItems)
                item.PropertyChanged -= OnBatchEditingRfqItemPropertyChanged;

            BatchEditingRfqItems.Clear();
            IsBatchRfqModalVisible = false;
        }

        [RelayCommand]
        public async Task SaveBatchRfqModalAsync()
        {
            if (string.IsNullOrWhiteSpace(BatchRfqNo))
            {
                    // The number is what ties the copies on each PR together (unlink and reorder find them
                    // by it), so a shared quote still needs one. Add RFQ (one PR) leaves it optional.
                    await _dialogs.DisplayAlertAsync("RFQ Number needed",
                        "Add an RFQ number to share this quote across the selected PRs. The number is what links them together.", "OK");
                return;
            }

            if (string.IsNullOrWhiteSpace(BatchRfqVendor))
            {
                    await _dialogs.DisplayAlertAsync("Validation", "Vendor name is required.", "OK");
                return;
            }

            // A line in another currency cannot be totalled without its rate.
            if (MissingRateMessage(BatchRfqRates) is { } rateMessage)
            {
                await _dialogs.DisplayAlertAsync("Exchange Rate", rateMessage, "OK");
                return;
            }

            var selected = _loadedPrs.Where(p => p.IsSelected).ToList();
            await EnsureHydratedAsync(selected);   // the selection comes from the board, so it is shallow
            if (selected.Count == 0) return;

            CollapseLineOverrides(BatchEditingRfqItems, string.IsNullOrWhiteSpace(BatchRfqCurrency) ? "AED" : BatchRfqCurrency.Trim(), BatchRfqVatType);

            try
            {
                IsBusy = true;
                var rfqTemplate = new RequestForQuotation
                {
                    RfqNo = BatchRfqNo.Trim(),
                    Vendor = BatchRfqVendor.Trim(),
                    Currency = string.IsNullOrWhiteSpace(BatchRfqCurrency) ? "AED" : BatchRfqCurrency.Trim(),
                    QuoteAmount = CalculatedBatchRfqBaseTotal > 0 ? CalculatedBatchRfqBaseTotal : BatchRfqQuoteAmount,
                    PaymentTerms = (BatchRfqPaymentTerms ?? string.Empty).Trim(),
                    VatType = string.IsNullOrWhiteSpace(BatchRfqVatType) ? "5%" : BatchRfqVatType,
                    Freight = BatchRfqFreight,
                    OtherCharges = BatchRfqOtherCharges,
                    Discount = BatchRfqDiscount,
                    Incoterms = BatchRfqIncoterms ?? string.Empty,
                    DeliveryLeadTime = BatchRfqDeliveryLeadTime?.Trim() ?? string.Empty,
                    Warranty = BatchRfqWarranty?.Trim() ?? string.Empty,
                    TechnicalApproval = StoredApproval(BatchRfqTechnicalApproval),
                    Rates = QuoteMath.FormatRates(QuoteMath.RateTable(BatchRfqRates)),
                    FreightCurrency = BatchRfqFreightTag.Currency, FreightVatType = BatchRfqFreightTag.VatType,
                    OtherChargesCurrency = BatchRfqOtherTag.Currency, OtherChargesVatType = BatchRfqOtherTag.VatType,
                    DiscountCurrency = BatchRfqDiscountTag.Currency, DiscountVatType = BatchRfqDiscountTag.VatType,
                    SentDate = DateTime.Today
                };

                if ((rfqTemplate.QuoteAmount.HasValue && rfqTemplate.QuoteAmount.Value > 0) || (BatchEditingRfqItems.Any(i => i.IsQuoted && i.LineTotal > 0)))
                {
                    rfqTemplate.Status = RfqStatus.QuoteReceived;
                    rfqTemplate.QuoteReceivedDate = DateTime.Today;
                }
                else
                {
                    rfqTemplate.Status = RfqStatus.Sent;
                }

                await _prRepo.CreateBatchRfqAsync(selected, rfqTemplate, BatchEditingRfqItems);

                foreach (var pr in selected)
                {
                    pr.IsSelected = false;
                    _selectedIds.Remove(pr.Id);
                    pr.NotifyHierarchyChanged();
                }

                foreach (var item in BatchEditingRfqItems)
                    item.PropertyChanged -= OnBatchEditingRfqItemPropertyChanged;

                BatchEditingRfqItems.Clear();
                IsBatchRfqModalVisible = false;
                UpdateSelectionState();
                ApplyFilters();
                DataChangeNotifier.Notify(ProcurementChange.Rfq);

                {
                    await _dialogs.DisplayAlertAsync(
                        "Shared RFQ Created",
                        $"Shared RFQ {rfqTemplate.RfqNo} created across {selected.Count} requisitions with full item quotes and commercial terms.",
                        "OK");
                }
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
            finally
            {
                IsBusy = false;
            }
        }

        // ================= BATCH COMBINED PO OPERATIONS =================

        [RelayCommand]
        public async Task OpenBatchPoModalAsync()
        {
            var selected = _loadedPrs.Where(p => p.IsSelected).ToList();
            await EnsureHydratedAsync(selected);   // the selection comes from the board, so it is shallow
            if (selected.Count < 1)
            {
                    await _dialogs.DisplayAlertAsync("Combined PO", "Please select at least 1 requisition.", "OK");
                return;
            }

            BatchPoNo = string.Empty;

            // Look for common vendor in quotes
            var vendors = selected.SelectMany(p => p.Rfqs).Select(r => r.Vendor).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
            var mostCommonVendor = vendors.GroupBy(v => v).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? string.Empty;
            BatchPoVendor = mostCommonVendor;

            // One quote per PR — the vendor's latest USABLE quote — summed at landed cost
            // (VAT-inclusive, like the single PO wizard). Summing every RFQ's base amount
            // double-counted revised quotes and understated the total by VAT and charges.
            var perPrQuotes = selected
                .Select(p => RequestForQuotation.LatestQuoteForVendor(p.Rfqs, mostCommonVendor))
                .Where(r => r != null)
                .Select(r => r!)
                .ToList();
            BatchPoCurrency = perPrQuotes
                .Select(r => string.IsNullOrWhiteSpace(r.Currency) ? "AED" : r.Currency.Trim())
                .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? "AED";
            // Quotes in different currencies cannot be summed into one number: the prefill counts
            // only the majority currency; other-currency PRs keep their own quote value at save.
            BatchPoTotalValue = perPrQuotes
                .Where(r => string.Equals(string.IsNullOrWhiteSpace(r.Currency) ? "AED" : r.Currency.Trim(), BatchPoCurrency, StringComparison.OrdinalIgnoreCase))
                .Sum(r => r.TotalLandedCost);
            BatchPoStatus = PoStatus.Raised;

            IsBatchPoModalVisible = true;
        }

        [RelayCommand]
        public void CloseBatchPoModal()
        {
            IsBatchPoModalVisible = false;
        }

        [RelayCommand]
        public async Task SaveBatchPoModalAsync()
        {
            if (string.IsNullOrWhiteSpace(BatchPoNo))
            {
                    await _dialogs.DisplayAlertAsync("Validation", "PO Number is required.", "OK");
                return;
            }

            var selected = _loadedPrs.Where(p => p.IsSelected).ToList();
            await EnsureHydratedAsync(selected);   // the selection comes from the board, so it is shallow
            if (selected.Count == 0) return;

            try
            {
                IsBusy = true;
                var poTemplate = new PurchaseOrder
                {
                    PoNo = BatchPoNo.Trim(),
                    Vendor = BatchPoVendor.Trim(),
                    Value = BatchPoTotalValue,
                    Status = BatchPoStatus,
                    Date = DateTime.Today,
                    Currency = string.IsNullOrWhiteSpace(BatchPoCurrency) ? "AED" : BatchPoCurrency
                };

                await _prRepo.CreateBatchPoAsync(selected, poTemplate);

                foreach (var pr in selected)
                {
                    pr.IsSelected = false;
                    _selectedIds.Remove(pr.Id);
                    pr.NotifyHierarchyChanged();
                }

                // Same signal the single-PO wizard sends. Without it the Raw & Packing tab kept
                // showing pre-PO balances until the app was restarted.
                Procure.Utilities.DataChangeNotifier.NotifyPoChanged();

                IsBatchPoModalVisible = false;
                UpdateSelectionState();
                ApplyFilters();

                {
                    await _dialogs.DisplayAlertAsync(
                        "Combined PO Created",
                        $"Combined PO {poTemplate.PoNo} created across {selected.Count} requisitions.",
                        "OK");
                }
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
            finally
            {
                IsBusy = false;
            }
        }

    }
}
