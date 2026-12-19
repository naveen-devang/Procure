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
    // Inline RFQ operations: the add/edit modal, quote totals and pricing paste.
    public partial class PrListPageModel
    {
        // Inline Add / Edit RFQ form state
        [ObservableProperty]
        public partial bool IsAddRfqModalVisible { get; set; }
        [ObservableProperty]
        public partial bool IsEditingRfq { get; set; }
        [ObservableProperty]
        public partial string ModalRfqTitle { get; set; } = "Add Request for Quotation (RFQ)";
        [ObservableProperty]
        public partial RequestForQuotation? EditingRfq { get; set; }
        [ObservableProperty]
        public partial PurchaseRequisition? TargetPrForRfq { get; set; }
        [ObservableProperty]
        public partial string NewRfqNo { get; set; } = string.Empty;
        [ObservableProperty]
        public partial string NewRfqVendor { get; set; } = string.Empty;
        [ObservableProperty]
        public partial string NewRfqCurrency { get; set; } = "AED";
        [ObservableProperty]
        public partial decimal? NewRfqQuoteAmount { get; set; }
        [ObservableProperty]
        public partial decimal? NewRfqFreight { get; set; }
        [ObservableProperty]
        public partial decimal? NewRfqOtherCharges { get; set; }
        [ObservableProperty]
        public partial decimal? NewRfqDiscount { get; set; }
        [ObservableProperty]
        public partial string NewRfqPaymentTerms { get; set; } = string.Empty;
        [ObservableProperty]
        public partial string NewRfqVatType { get; set; } = "5%";
        [ObservableProperty]
        public partial string NewRfqIncoterms { get; set; } = string.Empty;
        [ObservableProperty]
        public partial string NewRfqDeliveryLeadTime { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string NewRfqWarranty { get; set; } = string.Empty;

        [ObservableProperty]
        public partial string NewRfqTechnicalApproval { get; set; } = TechnicalApprovalNotSet;

        // Blank first entry = "no technical approval recorded". Stored as an empty string, which
        // both PCR exporters already render as "-". Shared by the Add RFQ and Batch RFQ pickers.
        // "Not set" rather than an empty first entry: a ComboBox whose selected item is an empty
        // string leaves its ContentPresenter with no content, and a ContentPresenter with null
        // content renders its DataContext - the box read "Procure.PageModels.PrListPageModel".
        // Stored as an empty string either way; see TechnicalApprovalNotSet.
        public const string TechnicalApprovalNotSet = "Not set";
        // Anything else is a custom entry typed through the picker's "Custom…" panel.
        public static readonly string[] StandardTechnicalApprovals = { TechnicalApprovalNotSet, "Approved", "Not Approved" };

        private static string StoredApproval(string? shown) =>
            string.IsNullOrWhiteSpace(shown) || shown == TechnicalApprovalNotSet ? string.Empty : shown.Trim();

        private static string ShownApproval(string? stored) =>
            string.IsNullOrWhiteSpace(stored) ? TechnicalApprovalNotSet : stored;

        [ObservableProperty]
        public partial ObservableCollection<RfqItem> EditingRfqItems { get; set; } = new();

        [ObservableProperty]
        public partial bool HasEditingRfqItems { get; set; }

        [ObservableProperty]
        public partial decimal CalculatedRfqBaseTotal { get; set; }

        [ObservableProperty]
        public partial decimal CalculatedRfqVatAmount { get; set; }

        [ObservableProperty]
        public partial decimal CalculatedRfqGrandTotal { get; set; }

        [ObservableProperty]
        public partial string FormattedCalculatedRfqGrandTotal { get; set; } = string.Empty;

        // The working shown under the totals boxes, in the order the PCR sheet prints it: base,
        // overall discount, freight + other charges, the taxable amount VAT is charged on, VAT.
        // Signed ("- 10,000.00", "+ 7,500.00") so a negative entry still reads as what it does.
        [ObservableProperty]
        public partial string RfqLedgerBase { get; set; } = "0.00";

        [ObservableProperty]
        public partial string RfqLedgerDiscount { get; set; } = "0.00";

        [ObservableProperty]
        public partial string RfqLedgerFreight { get; set; } = "0.00";

        [ObservableProperty]
        public partial string RfqLedgerOther { get; set; } = "0.00";

        [ObservableProperty]
        public partial string RfqLedgerTaxable { get; set; } = "0.00";

        [ObservableProperty]
        public partial string RfqLedgerVatLabel { get; set; } = "VAT 5%";

        [ObservableProperty]
        public partial string RfqLedgerVat { get; set; } = "0.00";

        private static string SignedAmount(decimal value) =>
            value < 0 ? $"- {Math.Abs(value):N2}" : value > 0 ? $"+ {value:N2}" : "0.00";

        // Distinguishes the recalc's own item-sum sync from a user-typed lump sum: after the sync
        // has driven NewRfqQuoteAmount, clearing every price must zero the total instead of
        // falling back to the stale synced figure (which then saved as a phantom quote).
        private bool _rfqQuoteAmountAutoSynced;
        private bool _syncingRfqQuoteAmount;

        partial void OnNewRfqQuoteAmountChanged(decimal? value)
        {
            if (_syncingRfqQuoteAmount)
            {
                // The recalc itself is writing the synced sum; re-entering it doubled every pass.
                return;
            }
            _rfqQuoteAmountAutoSynced = false;
            RecalculateRfqTotals();
        }
        partial void OnNewRfqFreightChanged(decimal? value) => RecalculateRfqTotals();
        partial void OnNewRfqOtherChargesChanged(decimal? value) => RecalculateRfqTotals();
        partial void OnNewRfqDiscountChanged(decimal? value) => RecalculateRfqTotals();
        partial void OnNewRfqVatTypeChanged(string value) { FollowRfqDefaults(); RecalculateRfqTotals(); MarkRfqTermTouched(nameof(NewRfqVatType)); }
        partial void OnNewRfqCurrencyChanged(string value) { FollowRfqDefaults(); RecalculateRfqTotals(); MarkRfqTermTouched(nameof(NewRfqCurrency)); }

        public IReadOnlyList<string> AvailableCurrencies => AppConstants.SupportedCurrencies;
        public List<string> AvailableVatTypes { get; } = new() { "5%", "RC", "V0" };
        // Incoterms 2020 in ICC order - the seven any-mode rules, then the four sea and inland
        // waterway ones - followed by two withdrawn terms vendors here still write on quotes.
        // DDU was replaced by DAP in the 2010 revision; DAT was renamed DPU in 2020. Kept so a
        // quote that says DDU can be recorded as it stands, not silently rewritten.
        public List<string> AvailableIncoterms { get; } = new()
        {
            "EXW", "FCA", "CPT", "CIP", "DAP", "DPU", "DDP",   // any mode of transport
            "FAS", "FOB", "CFR", "CIF",                         // sea / inland waterway
            "DDU", "DAT",                                       // withdrawn, still seen on paperwork
        };


        // ================= RFQ INLINE OPERATIONS =================

        private bool _inRfqRecalc;

        public void RecalculateRfqTotals()
        {
            // Syncing the rate rows can write a rate, whose change asks for this again.
            if (_inRfqRecalc) return;
            _inRfqRecalc = true;
            try { RecalculateRfqTotalsCore(); }
            finally { _inRfqRecalc = false; }
        }

        private void RecalculateRfqTotalsCore()
        {
            var cur = string.IsNullOrWhiteSpace(NewRfqCurrency) ? "AED" : NewRfqCurrency;
            var vatType = string.IsNullOrWhiteSpace(NewRfqVatType) ? "5%" : NewRfqVatType;
            foreach (var tag in RfqChargeTags) { tag.MainCurrency = QuoteMath.Cur(cur); tag.MainVat = QuoteMath.Vat(vatType); }
            var charges = RfqCharges();
            SyncRfqRates(QuotedMoney(EditingRfqItems), charges);
            var rates = QuoteMath.RateTable(EditingRfqRates);

            // The lines when any is priced (each in its own currency and VAT); otherwise the lump sum.
            IEnumerable<MoneyLine> lines = new[] { new MoneyLine(NewRfqQuoteAmount ?? 0m, null, null) };
            if (EditingRfqItems != null && EditingRfqItems.Count > 0)
            {
                var quoted = EditingRfqItems.Where(i => i.IsQuoted).ToList();
                if (quoted.Any(i => i.LineTotal > 0))
                {
                    lines = quoted.Select(i => new MoneyLine(i.LineTotal, i.Currency, i.VatType)).ToList();
                    var itemsBase = Math.Round(QuoteMath.Compute(cur, vatType, lines, 0m, 0m, 0m, rates).Base, 2);
                    _syncingRfqQuoteAmount = true;
                    NewRfqQuoteAmount = itemsBase;
                    _syncingRfqQuoteAmount = false;
                    _rfqQuoteAmountAutoSynced = true;
                }
                else if (_rfqQuoteAmountAutoSynced)
                {
                    // The lump sum was machine-written from the items; with every price cleared
                    // the items are authoritative again, so the total drops to zero.
                    _syncingRfqQuoteAmount = true;
                    NewRfqQuoteAmount = null;
                    _syncingRfqQuoteAmount = false;
                    _rfqQuoteAmountAutoSynced = false;
                    lines = new[] { new MoneyLine(0m, null, null) };
                }
            }

            var freight = NewRfqFreight ?? 0m;
            var otherCharges = NewRfqOtherCharges ?? 0m;
            var discount = NewRfqDiscount ?? 0m;
            var t = QuoteMath.Compute(cur, vatType, lines, charges, rates);
            CalculatedRfqBaseTotal = t.Base;
            CalculatedRfqVatAmount = t.Vat;
            CalculatedRfqGrandTotal = t.Total;
            RfqDiscountPercentBase = RfqDiscountTag.HasOverride
                ? QuoteMath.GroupLines(lines, RfqDiscountTag.Currency, RfqDiscountTag.VatType, cur, vatType)
                : t.Base;

            RfqLedgerDiscount = ChargeFigure(discount, RfqDiscountTag, cur, rates, -1);
            RfqLedgerFreight = ChargeFigure(freight, RfqFreightTag, cur, rates, 1);
            RfqLedgerOther = ChargeFigure(otherCharges, RfqOtherTag, cur, rates, 1);
            RfqLedgerDiscountDetail = ChargeDetail(RfqDiscountTag, discount);
            RfqLedgerFreightDetail = ChargeDetail(RfqFreightTag, freight);
            RfqLedgerOtherDetail = ChargeDetail(RfqOtherTag, otherCharges);
            HasRfqLedgerUnusedDiscount = t.UnusedDiscount >= 0.005m;
            RfqLedgerUnusedDiscount = HasRfqLedgerUnusedDiscount ? UnusedDiscountText(t, cur) : string.Empty;
            ApplyRfqLedger(t, cur, vatType);
            HasEditingRfqItems = EditingRfqItems != null && EditingRfqItems.Count > 0;
            OnPropertyChanged(nameof(AllRfqItemsSelected));
        }

        public bool AllRfqItemsSelected => EditingRfqItems is { Count: > 0 } && EditingRfqItems.All(i => i.IsQuoted);

        private void OnEditingRfqItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            // "850 aed" typed on an AED quote is no exception: the line follows the quote.
            if (e.PropertyName == nameof(RfqItem.Currency) && sender is RfqItem { Currency: { } lineCurrency } line
                && QuoteMath.Override(lineCurrency, NewRfqCurrency) is null)
            {
                line.Currency = null;   // raises this again, which re-totals
                return;
            }

            // LineTotal is only ever raised as a companion of the four source properties below;
            // matching it too ran the recalc twice for every edit.
            if (e.PropertyName == nameof(RfqItem.IsQuoted) ||
                e.PropertyName == nameof(RfqItem.QuotedUnitPrice) ||
                e.PropertyName == nameof(RfqItem.Discount) ||
                e.PropertyName == nameof(RfqItem.Quantity) ||
                e.PropertyName == nameof(RfqItem.Currency) ||
                e.PropertyName == nameof(RfqItem.VatType))
            {
                RecalculateRfqTotals();
            }
        }

        [RelayCommand]
        public void SelectAllRfqItems()
        {
            foreach (var item in EditingRfqItems)
            {
                item.IsQuoted = true;
            }
            RecalculateRfqTotals();
        }

        [RelayCommand]
        public void DeselectAllRfqItems()
        {
            foreach (var item in EditingRfqItems)
            {
                item.IsQuoted = false;
            }
            RecalculateRfqTotals();
        }

        [RelayCommand]
        public void ToggleAllRfqItems()
        {
            if (AllRfqItemsSelected) DeselectAllRfqItems();
            else SelectAllRfqItems();
        }

        /// <summary>Quote lines the user typed in during THIS editing session. Only these get the
        /// "this isn't on the requisition - add it?" question at save; asking about every unlinked
        /// line would re-ask on every save for a line already declined once.</summary>
        private readonly HashSet<Guid> _rfqLinesAddedThisSession = new();

        [RelayCommand]
        public void AddEditingRfqItem()
        {
            var item = new RfqItem
            {
                Id = Guid.NewGuid(),
                RfqId = EditingRfq?.Id ?? Guid.Empty,
                PrItemId = null, // split / extra line, no direct PR origin
                ItemName = string.Empty,
                Quantity = 1,
                Unit = "pcs",
                IsQuoted = true,
                SortOrder = EditingRfqItems.Count
            };
            item.PropertyChanged += OnEditingRfqItemPropertyChanged;
            _rfqLinesAddedThisSession.Add(item.Id);
            EditingRfqItems.Add(item);
            RecalculateRfqTotals();
        }

        [RelayCommand]
        public async Task RemoveEditingRfqItemAsync(RfqItem item)
        {
            // Keep at least one line: an RFQ item table with zero rows is meaningless (lump-sum
            // quoting is the separate quote-amount field).
            if (EditingRfqItems.Count <= 1) return;

            // A PO line points back at the quote line it was priced from. Dropping the quote line
            // silently cut that reference, so the order could no longer show what it was based on.
            var orderedBy = TargetPrForRfq?.Pos?
                .Where(po => po.Items != null && po.Items.Any(pi => pi.RfqItemId.HasValue && pi.RfqItemId.Value == item.Id))
                .Select(po => po.PoNo)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct()
                .ToList();

            if (orderedBy is { Count: > 0 })
            {
                {
                    await _dialogs.DisplayAlertAsync(
                        "Line Already Ordered",
                        $"'{item.ItemName}' was ordered on {string.Join(", ", orderedBy)}. Edit or cancel that PO first, then remove the line.",
                        "OK");
                }
                return;
            }

            if (EditingRfqItems.Remove(item))
            {
                item.PropertyChanged -= OnEditingRfqItemPropertyChanged;
                RecalculateRfqTotals();
            }
        }

        [RelayCommand]
        public async Task CopySelectedRfqItemsForEmailAsync()
        {
            if (EditingRfqItems == null || EditingRfqItems.Count == 0)
            {
                    await _dialogs.DisplayAlertAsync("No Items", "There are no items in this RFQ to copy.", "OK");
                return;
            }

            var selectedItems = EditingRfqItems.Where(i => i.IsQuoted && !string.IsNullOrWhiteSpace(i.ItemName)).ToList();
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

        /// <summary>"Paste Prices from Excel": the copied Unit Price column (with Discount and Last
        /// Price beside it, if they were copied too) applied down the quote lines from the first one.
        /// Button only - Ctrl+V inside a price box stays a plain text paste.</summary>
        [RelayCommand]
        public async Task PasteRfqPricingFromClipboardAsync()
        {
            try
            {
                if (EditingRfqItems == null || EditingRfqItems.Count == 0)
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

                var applied = HandleRfqPricingPaste(EditingRfqItems[0], text, RfqPricingColumn.UnitPrice);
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
        public int HandleRfqPricingPaste(RfqItem startItem, string rawText, RfqPricingColumn targetColumn)
        {
            if (string.IsNullOrWhiteSpace(rawText) || EditingRfqItems == null || EditingRfqItems.Count == 0) return 0;

            var rows = ClipboardItemParser.ParseRfqPricingData(rawText, targetColumn);
            if (rows.Count == 0) return 0;

            var startIndex = EditingRfqItems.IndexOf(startItem);
            if (startIndex < 0) startIndex = 0;

            int applied = 0;
            for (int i = 0; i < rows.Count && (startIndex + i) < EditingRfqItems.Count; i++)
            {
                applied++;
                var targetItem = EditingRfqItems[startIndex + i];
                var row = rows[i];

                if (row.HasUnitPrice)
                {
                    targetItem.QuotedUnitPrice = row.UnitPrice;
                    // "1240 USD" pasted: the line is in USD (same as the quote's: follows it).
                    if (row.UnitPriceCurrency is { } pastedCurrency)
                        targetItem.Currency = QuoteMath.Override(pastedCurrency, NewRfqCurrency);
                    // A blank cell in the pasted column explicitly un-quotes the row; treating it
                    // as absent shifted every following price onto the wrong item.
                    targetItem.IsQuoted = row.UnitPrice.HasValue;
                }

                if (row.HasDiscount)
                {
                    targetItem.Discount = ResolvePastedDiscount(row, targetItem);
                }

                if (row.HasLastPrice)
                {
                    targetItem.LastPrice = row.LastPrice;
                    // A currency named in the pasted cell wins; a bare number leaves whatever
                    // currency the row already had rather than silently resetting it.
                    if (row.LastPriceCurrency != null) targetItem.LastPriceCurrency = row.LastPriceCurrency;
                }
            }

            RecalculateRfqTotals();
            return applied;
        }

        // "5%" pasted into the per-unit discount column carries a percentage; storing the bare
        // number applied it as 5 currency units. Convert against the row's unit price, or drop
        // the value when no price is available to convert with.
        private static decimal? ResolvePastedDiscount(RfqPricingPasteRow row, RfqItem targetItem)
        {
            if (!row.Discount.HasValue || !row.DiscountIsPercent)
            {
                return row.Discount;
            }
            var unitPrice = row.HasUnitPrice ? row.UnitPrice : targetItem.QuotedUnitPrice;
            return unitPrice.HasValue ? Math.Round(unitPrice.Value * row.Discount.Value / 100m, 2) : null;
        }

        [RelayCommand]
        public async Task OpenAddRfqModalAsync(PurchaseRequisition pr)
        {
            pr = await EnsureHydratedAsync(pr);   // the board read leaves the lines out
            EditingRfq = null;
            IsEditingRfq = false;
            _rfqQuoteAmountAutoSynced = false;
            ModalRfqTitle = "Add Request for Quotation (RFQ)";
            TargetPrForRfq = pr;
            NewRfqNo = string.Empty;
            NewRfqVendor = string.Empty;
            NewRfqCurrency = string.IsNullOrWhiteSpace(_settingsService.DefaultCurrency) ? "AED" : _settingsService.DefaultCurrency;
            NewRfqQuoteAmount = null;
            NewRfqFreight = null;
            NewRfqOtherCharges = null;
            NewRfqDiscount = null;
            NewRfqPaymentTerms = string.Empty;
            NewRfqVatType = "5%";
            NewRfqIncoterms = "DDP";
            NewRfqDeliveryLeadTime = string.Empty;
            NewRfqWarranty = string.Empty;
            NewRfqTechnicalApproval = TechnicalApprovalNotSet;
            LoadRfqChargeTags(null);
            ResetRfqTermsTouched();   // the defaults above are the form's, not the user's

            foreach (var item in EditingRfqItems)
                item.PropertyChanged -= OnEditingRfqItemPropertyChanged;

            EditingRfqItems.Clear();
            _rfqLinesAddedThisSession.Clear();

            // Automatically clone all line items from the PR into the RFQ
            if (pr.Items != null && pr.Items.Count > 0)
            {
                int sortOrder = 0;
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
                        SortOrder = sortOrder++
                    };
                    rfqItem.PropertyChanged += OnEditingRfqItemPropertyChanged;
                    EditingRfqItems.Add(rfqItem);
                }
            }

            EditingRfqRates.Clear();
            RecalculateRfqTotals();
            IsAddRfqModalVisible = true;
            // Editing (below) keeps the quote's saved prices; only a new quote's empty lines are filled.
            _ = FillLastPricesAsync(EditingRfqItems.ToList(), new[] { pr.Id });
        }

        [RelayCommand]
        public void OpenEditRfqModal(RequestForQuotation rfq)
        {
            if (rfq == null) return;
            EditingRfq = rfq;
            IsEditingRfq = true;
            _rfqQuoteAmountAutoSynced = false;
            ModalRfqTitle = $"Edit Commercial Terms - {rfq.Vendor}";
            TargetPrForRfq = LoadedPrs.FirstOrDefault(p => p.Id == rfq.PrId);
            NewRfqNo = rfq.RfqNo;
            NewRfqVendor = rfq.Vendor;
            NewRfqCurrency = string.IsNullOrWhiteSpace(rfq.Currency) ? _settingsService.DefaultCurrency : rfq.Currency;
            NewRfqQuoteAmount = rfq.QuoteAmount;
            NewRfqFreight = rfq.Freight;
            NewRfqOtherCharges = rfq.OtherCharges;
            NewRfqDiscount = rfq.Discount;
            NewRfqPaymentTerms = rfq.PaymentTerms ?? string.Empty;
            NewRfqVatType = string.IsNullOrWhiteSpace(rfq.VatType) ? "5%" : rfq.VatType;
            NewRfqIncoterms = rfq.Incoterms ?? string.Empty;
            NewRfqDeliveryLeadTime = rfq.DeliveryLeadTime ?? string.Empty;
            NewRfqWarranty = rfq.Warranty ?? string.Empty;
            NewRfqTechnicalApproval = ShownApproval(rfq.TechnicalApproval);
            LoadRfqChargeTags(rfq);

            foreach (var item in EditingRfqItems)
                item.PropertyChanged -= OnEditingRfqItemPropertyChanged;

            EditingRfqItems.Clear();
            _rfqLinesAddedThisSession.Clear();

            if (rfq.Items != null && rfq.Items.Count > 0)
            {
                foreach (var rfqItem in rfq.Items)
                {
                    var clone = new RfqItem
                    {
                        Id = rfqItem.Id,
                        RfqId = rfq.Id,
                        PrItemId = rfqItem.PrItemId,
                        ItemName = rfqItem.ItemName,
                        Quantity = rfqItem.Quantity,
                        Unit = rfqItem.Unit,
                        IsQuoted = rfqItem.IsQuoted,
                        QuotedUnitPrice = rfqItem.QuotedUnitPrice,
                        Discount = rfqItem.Discount,
                        LastPrice = rfqItem.LastPrice,
                        LastPriceCurrency = rfqItem.LastPriceCurrency,
                        PriceNote = rfqItem.PriceNote,
                        Notes = rfqItem.Notes,
                        SortOrder = rfqItem.SortOrder,
                        Currency = rfqItem.Currency,
                        VatType = rfqItem.VatType
                    };
                    clone.PropertyChanged += OnEditingRfqItemPropertyChanged;
                    EditingRfqItems.Add(clone);
                }
            }
            else if (TargetPrForRfq?.Items != null && TargetPrForRfq.Items.Count > 0)
            {
                // Populate from PR items for legacy RFQs that didn't have RfqItem rows
                int sortOrder = 0;
                foreach (var prItem in TargetPrForRfq.Items)
                {
                    var rfqItem = new RfqItem
                    {
                        Id = Guid.NewGuid(),
                        RfqId = rfq.Id,
                        PrItemId = prItem.Id,
                        ItemName = prItem.ItemName,
                        Quantity = prItem.Quantity,
                        Unit = prItem.Unit,
                        IsQuoted = true,
                        QuotedUnitPrice = null,
                        Discount = null,
                        LastPrice = prItem.EstimatedUnitPrice,
                        LastPriceCurrency = prItem.EstimatedCurrency,
                        SortOrder = sortOrder++
                    };
                    rfqItem.PropertyChanged += OnEditingRfqItemPropertyChanged;
                    EditingRfqItems.Add(rfqItem);
                }
            }

            LoadRateRows(EditingRfqRates, rfq.Rates, NewRfqCurrency);
            RecalculateRfqTotals();
            IsAddRfqModalVisible = true;
        }

        [RelayCommand]
        public async Task SaveNewRfqAsync()
        {
            if (TargetPrForRfq == null && EditingRfq != null)
            {
                TargetPrForRfq = LoadedPrs.FirstOrDefault(p => p.Id == EditingRfq.PrId);
            }

            if (TargetPrForRfq == null) return;

            // RFQ Number is optional: a blank one prints as "-" on the PCR.
            if (string.IsNullOrWhiteSpace(NewRfqVendor))
            {
                    await _dialogs.DisplayAlertAsync("Validation", "Please enter a Vendor name.", "OK");
                return;
            }

            // A line in another currency cannot be totalled without its rate.
            if (MissingRateMessage(EditingRfqRates) is { } rateMessage)
            {
                await _dialogs.DisplayAlertAsync("Exchange Rate", rateMessage, "OK");
                return;
            }

            // Drop unused "+ Add Line" rows the user never filled in.
            var savedRfqItems = EditingRfqItems.Where(i => !string.IsNullOrWhiteSpace(i.ItemName)).ToList();
            var savedCurrency = string.IsNullOrWhiteSpace(NewRfqCurrency) ? "AED" : NewRfqCurrency.Trim();
            CollapseLineOverrides(savedRfqItems, savedCurrency, NewRfqVatType);
            var savedRates = QuoteMath.FormatRates(QuoteMath.RateTable(EditingRfqRates));

            // A line typed straight into the quote used to reach nowhere: it priced, it ordered, and
            // the requisition never learned it existed, so the PR's pending figure stayed short by
            // that quantity for ever. Offer to put it on the PR before anything is written.
            await ReconcileNewQuoteLinesToPrAsync(savedRfqItems);

            // The orders on this requisition have to be in memory with their lines before the save
            // can carry a change down into them.
            await EnsureHydratedAsync(TargetPrForRfq);

            try
            {
                if (IsEditingRfq && EditingRfq != null)
                {
                    // The quote's lines as they stand before this save. The order sync below needs
                    // them to tell which box the user actually changed - the modal edits clones, so
                    // the live quote still holds the pre-edit values right up to this point.
                    var preEditQuoteLines = EditingRfq.Items?.Select(i => new RfqItem
                    {
                        Id = i.Id,
                        ItemName = i.ItemName,
                        Quantity = i.Quantity,
                        Unit = i.Unit,
                        QuotedUnitPrice = i.QuotedUnitPrice,
                        Discount = i.Discount,
                        Currency = i.Currency,
                        VatType = i.VatType
                    }).ToList() ?? new List<RfqItem>();

                    // Update existing RFQ
                    EditingRfq.RfqNo = NewRfqNo?.Trim() ?? string.Empty;
                    EditingRfq.Vendor = NewRfqVendor.Trim();
                    EditingRfq.Currency = string.IsNullOrWhiteSpace(NewRfqCurrency) ? "AED" : NewRfqCurrency.Trim();
                    EditingRfq.QuoteAmount = CalculatedRfqBaseTotal > 0 ? CalculatedRfqBaseTotal : NewRfqQuoteAmount;
                    EditingRfq.Freight = NewRfqFreight;
                    EditingRfq.OtherCharges = NewRfqOtherCharges;
                    EditingRfq.Discount = NewRfqDiscount;
                    EditingRfq.PaymentTerms = (NewRfqPaymentTerms ?? string.Empty).Trim();
                    EditingRfq.VatType = string.IsNullOrWhiteSpace(NewRfqVatType) ? "5%" : NewRfqVatType;
                    EditingRfq.Incoterms = NewRfqIncoterms ?? string.Empty;
                    EditingRfq.DeliveryLeadTime = NewRfqDeliveryLeadTime?.Trim() ?? string.Empty;
                    EditingRfq.Warranty = NewRfqWarranty?.Trim() ?? string.Empty;
                    EditingRfq.TechnicalApproval = StoredApproval(NewRfqTechnicalApproval);
                    EditingRfq.Rates = savedRates;
                    EditingRfq.FreightCurrency = RfqFreightTag.Currency; EditingRfq.FreightVatType = RfqFreightTag.VatType;
                    EditingRfq.OtherChargesCurrency = RfqOtherTag.Currency; EditingRfq.OtherChargesVatType = RfqOtherTag.VatType;
                    EditingRfq.DiscountCurrency = RfqDiscountTag.Currency; EditingRfq.DiscountVatType = RfqDiscountTag.VatType;

                    // Update items
                    EditingRfq.Items = new ObservableCollection<RfqItem>(savedRfqItems);

                    if ((EditingRfq.QuoteAmount.HasValue && EditingRfq.QuoteAmount.Value > 0) || (EditingRfq.HasLineItems && EditingRfq.QuotedItemsCount > 0 && EditingRfq.BaseAmount > 0))
                    {
                        if (EditingRfq.Status == RfqStatus.Sent)
                        {
                            EditingRfq.Status = RfqStatus.QuoteReceived;
                            EditingRfq.QuoteReceivedDate = DateTime.Today;
                        }
                    }
                    else if (EditingRfq.Status == RfqStatus.QuoteReceived)
                    {
                        // Clearing every price returns the RFQ to awaiting-quote; the one-way
                        // escalation previously left a phantom QuoteReceived state behind.
                        EditingRfq.Status = RfqStatus.Sent;
                        EditingRfq.QuoteReceivedDate = null;
                    }

                    await _prRepo.SaveRfqAsync(EditingRfq);

                    // What changed on this quote now reaches the orders raised from it - the same
                    // field-by-field rule, one step further down. Nothing travels back up.
                    var orderSummary = await SyncOrdersToQuoteAsync(TargetPrForRfq, EditingRfq, preEditQuoteLines);

                    EditingRfq.NotifyCalculationsChanged();
                    TargetPrForRfq.NotifyHierarchyChanged();
                    DataChangeNotifier.Notify(orderSummary.Length > 0
                        ? ProcurementChange.Rfq | ProcurementChange.Po
                        : ProcurementChange.Rfq);
                    if (orderSummary.Length > 0) ShowToast(orderSummary);

                    foreach (var item in EditingRfqItems)
                        item.PropertyChanged -= OnEditingRfqItemPropertyChanged;

                    EditingRfqItems.Clear();
                    IsAddRfqModalVisible = false;
                    return;
                }

                // Create new RFQ
                var rfq = new RequestForQuotation
                {
                    Id = Guid.NewGuid(),
                    PrId = TargetPrForRfq.Id,
                    RfqNo = NewRfqNo?.Trim() ?? string.Empty,
                    Vendor = NewRfqVendor.Trim(),
                    Currency = string.IsNullOrWhiteSpace(NewRfqCurrency) ? "AED" : NewRfqCurrency.Trim(),
                    QuoteAmount = CalculatedRfqBaseTotal > 0 ? CalculatedRfqBaseTotal : NewRfqQuoteAmount,
                    PaymentTerms = (NewRfqPaymentTerms ?? string.Empty).Trim(),
                    VatType = string.IsNullOrWhiteSpace(NewRfqVatType) ? "5%" : NewRfqVatType,
                    Freight = NewRfqFreight,
                    OtherCharges = NewRfqOtherCharges,
                    Discount = NewRfqDiscount,
                    Incoterms = NewRfqIncoterms ?? string.Empty,
                    DeliveryLeadTime = NewRfqDeliveryLeadTime?.Trim() ?? string.Empty,
                    Warranty = NewRfqWarranty?.Trim() ?? string.Empty,
                    TechnicalApproval = StoredApproval(NewRfqTechnicalApproval),
                    Rates = savedRates,
                    FreightCurrency = RfqFreightTag.Currency, FreightVatType = RfqFreightTag.VatType,
                    OtherChargesCurrency = RfqOtherTag.Currency, OtherChargesVatType = RfqOtherTag.VatType,
                    DiscountCurrency = RfqDiscountTag.Currency, DiscountVatType = RfqDiscountTag.VatType,
                    SentDate = DateTime.Today,
                    Items = new ObservableCollection<RfqItem>(savedRfqItems)
                };

                foreach (var it in rfq.Items)
                    it.RfqId = rfq.Id;

                if ((rfq.QuoteAmount.HasValue && rfq.QuoteAmount.Value > 0) || (rfq.HasLineItems && rfq.QuotedItemsCount > 0 && rfq.BaseAmount > 0))
                {
                    rfq.Status = RfqStatus.QuoteReceived;
                    rfq.QuoteReceivedDate = DateTime.Today;
                }
                else
                {
                    rfq.Status = RfqStatus.Sent;
                }

                await _prRepo.SaveRfqAsync(rfq);
                TargetPrForRfq.Rfqs.Add(rfq);

                // Auto-advance PR status if it was PR Raised
                if (TargetPrForRfq.Status == ProcurementStatus.PrRaised)
                {
                    TargetPrForRfq.Status = ProcurementStatus.RfqSent;
                    await _prRepo.SavePrFieldsAsync(TargetPrForRfq);
                }

                rfq.NotifyCalculationsChanged();
                TargetPrForRfq.NotifyHierarchyChanged();
                DataChangeNotifier.Notify(ProcurementChange.Rfq);

                foreach (var item in EditingRfqItems)
                    item.PropertyChanged -= OnEditingRfqItemPropertyChanged;

                EditingRfqItems.Clear();
                IsAddRfqModalVisible = false;
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
        }

        /// <summary>Offers to put quote lines the requisition does not have onto the requisition.
        /// Only asks about lines added in this session, and only once - decline and the line simply
        /// stays unlinked, which the PO window then shows as an extra rather than inventing a
        /// requisition target for it.</summary>
        private async Task ReconcileNewQuoteLinesToPrAsync(List<RfqItem> lines)
        {
            var pr = TargetPrForRfq;
            if (pr == null || false || _rfqLinesAddedThisSession.Count == 0) return;

            var matched = PrLineMatcher.Map(lines, pr.Items);
            var strays = lines
                .Where(l => _rfqLinesAddedThisSession.Contains(l.Id) && !matched.ContainsKey(l))
                .ToList();

            if (strays.Count == 0) return;

            var listing = string.Join("\n", strays.Take(5).Select(l => $"• {l.ItemName} ({l.FormattedQuantity})"));
            if (strays.Count > 5) listing += $"\n• …and {strays.Count - 5} more";

            var add = await _dialogs.DisplayAlertAsync(
                strays.Count == 1 ? "Line Not On The Requisition" : "Lines Not On The Requisition",
                $"{listing}\n\nAdd to requisition {pr.PrNo}? Without this the quantity is quoted and ordered but never counted against the PR.",
                "Add to PR",
                "Keep as extra");

            // Answered either way, so stop asking about these on the next save.
            foreach (var stray in strays) _rfqLinesAddedThisSession.Remove(stray.Id);

            if (!add) return;

            var sortOrder = pr.Items.Count == 0 ? 0 : pr.Items.Max(i => i.SortOrder) + 1;
            foreach (var stray in strays)
            {
                var prItem = new PrItem
                {
                    Id = Guid.NewGuid(),
                    PrId = pr.Id,
                    ItemName = stray.ItemName,
                    Quantity = stray.Quantity,
                    Unit = stray.Unit,
                    EstimatedUnitPrice = stray.LastPrice,
                    EstimatedCurrency = stray.LastPriceCurrency,
                    SortOrder = sortOrder++
                };
                pr.Items.Add(prItem);
                stray.PrItemId = prItem.Id;
            }

            await _prRepo.SaveAsync(pr);
            DataChangeNotifier.Notify(ProcurementChange.Pr);
            ShowToast(strays.Count == 1
                ? $"Added 1 item to {pr.PrNo}"
                : $"Added {strays.Count} items to {pr.PrNo}");
        }

        [RelayCommand]
        public void CloseAddRfqModal()
        {
            foreach (var item in EditingRfqItems)
                item.PropertyChanged -= OnEditingRfqItemPropertyChanged;

            EditingRfqItems.Clear();
            _rfqLinesAddedThisSession.Clear();
            IsAddRfqModalVisible = false;
            EditingRfq = null;
            IsEditingRfq = false;
        }

        [RelayCommand]
        public async Task DeleteRfqAsync(RequestForQuotation rfq)
        {

            // A PO raised from this quote keeps its money but loses its provenance when the quote
            // goes: its Edit screen can no longer show the terms it was built on, and the price
            // comparison loses that column. Allowed, but not without saying so.
            var parent = LoadedPrs.FirstOrDefault(p => p.Id == rfq.PrId);
            var dependentPos = parent?.Pos?
                .Where(p => p.LinkedRfqId.HasValue && p.LinkedRfqId.Value == rfq.Id)
                .Select(p => p.PoNo)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct()
                .ToList();

            var confirm = dependentPos is { Count: > 0 }
                ? await _dialogs.DisplayAlertAsync(
                    "Delete Quoted RFQ",
                    $"Purchase order {string.Join(", ", dependentPos)} was raised from this quote.\n\nDeleting it keeps the order and its value, but the order loses the commercial terms it was built on and drops out of the price comparison.\n\nYou can undo this for 10 seconds.",
                    "Delete anyway",
                    "Cancel")
                : await _dialogs.DisplayAlertAsync("Delete RFQ",
                    $"Are you sure you want to delete the RFQ for {rfq.Vendor}?\n\nYou can undo this for 10 seconds.", "Delete", "Cancel");

            if (!confirm) return;

            try
            {
                var message = string.IsNullOrWhiteSpace(rfq.Vendor) ? "RFQ deleted" : $"RFQ for {rfq.Vendor} deleted";
                await DeleteChildWithUndoAsync(rfq, r => r.Id, rfq.PrId, DeleteKind.Rfq, message, pr => pr.Rfqs,
                    () => DataChangeNotifier.Notify(ProcurementChange.Rfq));
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
        }

        /// <summary>After an RFQ card is dragged to a new place: saves the order of this PR's RFQs, and
        /// lines up the shared ones on any other PR on the board (see ReorderRfqsAsync). The detail
        /// panel's list has already moved the card; the PCR export, preview and PO wizard read this
        /// same list, so they follow.</summary>
        public async Task ReorderRfqsAsync(PurchaseRequisition pr)
        {
            var ids = pr.Rfqs.Select(r => r.Id).ToList();
            for (var i = 0; i < pr.Rfqs.Count; i++) pr.Rfqs[i].SortOrder = i;
            try
            {
                var others = await _prRepo.ReorderRfqsAsync(pr.Id, ids);
                foreach (var (otherId, order) in others)
                {
                    if (_loadedPrs.FirstOrDefault(p => p.Id == otherId) is not { } other) continue;
                    for (var i = 0; i < order.Count; i++)
                    {
                        var at = IndexOfRfq(other, order[i]);
                        if (at < 0) continue;   // hidden for Undo, or not loaded
                        other.Rfqs[at].SortOrder = i;
                        if (at != i && i < other.Rfqs.Count) other.Rfqs.Move(at, i);
                    }
                }
                pr.NotifyHierarchyChanged();
            }
            catch (Exception ex)
            {
                _errorHandler.HandleError(ex);
            }
        }

        private static int IndexOfRfq(PurchaseRequisition pr, Guid id)
        {
            for (var i = 0; i < pr.Rfqs.Count; i++)
                if (pr.Rfqs[i].Id == id) return i;
            return -1;
        }
    }
}
