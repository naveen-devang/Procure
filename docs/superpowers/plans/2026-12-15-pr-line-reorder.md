# Reorder PR Lines by Drag and Drop: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Lines in Edit PR and Create PR (Batch Create) can be reordered by dragging a ⋮⋮ grip or with Alt+↑/↓. The order saves with the PR, and open quotes follow it.

**Architecture:** Both modals swap their lines `ItemsControl` for a stock reorderable `ListView` bound to the same `ObservableCollection<PrItem>`. Line numbers (`LineNumbers<T>`) and save order (`SyncPrItemsAsync` writes `SortOrder` from list position) already follow the collection, so the UI change carries the order end to end. One new Core helper, `QuoteLineOrder`, re-sorts open quotes inside the existing quote sync.

**Tech Stack:** WinUI 3 (Windows App SDK 1.8), .NET 10, CommunityToolkit.Mvvm, Microsoft.Data.Sqlite. Tests are the repo's opt-in self-checks (`PROCURE_SELFCHECK`, `PROCURE_FLOW_SELFCHECK`); there is no unit-test project.

**Spec:** `docs/superpowers/specs/2026-12-15-pr-line-reorder-design.md`

## Global Constraints

- Stock WinUI controls only: `ListView` with `CanReorderItems="True"`, `CanDragItems="True"`, `AllowDrop="True"`. No custom drag code.
- Grip glyph: Segoe Fluent Icons `&#xE784;` (GripperBarVertical).
- Keyboard: Alt+Up / Alt+Down moves the focused line by one; focus stays in the same box of that line.
- Tab must still walk every box row by row (`TabNavigation="Local"`, container `IsTabStop="False"`).
- Rows look like today: no hover, pressed or selection fill on the row (`SelectionMode="None"`).
- Lines list `MaxHeight="420"` (about 10 rows) in both modals; the column header stays above it, outside the list.
- PR line ↔ quote/PO line pairing stays with `PrLineMatcher` and saved `PrItemId`. Nothing here may change it.
- Quotes with a PO (`!IsQuoteOpen`) and POs never change order.
- No schema change and no `DatabaseConstants.SchemaVersion` bump.
- Build: `dotnet build -c Debug -f net10.0-windows10.0.19041.0` in `Procure.App`. After every code task, stop `Procure.exe`, build, launch `Procure.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\Procure.exe`.
- Don't commit unless the owner asks. The commit steps below are the points where a commit belongs once asked.
- Copy is plain words: "line order updated".

## Review Focus

1. **Dragging a blank line** (an unnamed row added but not typed in). Expect: it moves like any row, shows "–", and Save still drops it. Pinned by Task 2's flow check (a blank line in the edited list) and Task 4's manual step.
2. **Reorder plus another edit in the same save** (rename, quantity change, a new line). Expect: open quotes get both the field changes and the new order, and the new line lands at its PR position, not at the end. Pinned by Task 2's flow check, which reorders and adds a line in one save.
3. **Two lines with the same name** (a merged PR: 12 NOS and 33 NOS of one brush). Expect: each quote line follows its own PR line, so quantities don't swap. Pinned by Task 1's self-check case D.
4. **Cancel after dragging.** Expect: the PR keeps its old order (the modal edits copies). Pinned by Task 4's manual step.
5. **Alt+↑ on the first line or Alt+↓ on the last.** Expect: nothing moves, no exception, focus stays. Pinned by Task 3's manual step.

---

### Task 1: QuoteLineOrder helper (Core)

**Files:**
- Create: `Procure.Core/Utilities/QuoteLineOrder.cs` (helper + `QuoteLineOrderSelfCheck` in the same file, like `LineNumbers.cs`)
- Modify: `Procure.Core/Data/SelfCheckSuite.cs:46` (register the self-check right after `LineNumbersSelfCheck.Run();`)

**Interfaces:**
- Produces:
  - `public static bool QuoteLineOrder.PrOrderChanged(IReadOnlyList<PrItem> before, IReadOnlyList<PrItem> after)`: true only if the lines present in both (matched by `Id`) appear in a different relative order. Additions and removals alone return false.
  - `public static bool QuoteLineOrder.FollowPr(ObservableCollection<RfqItem> lines, IReadOnlyList<PrItem> prOrder)`: reorders `lines` in place with `Move` (the collection instance is kept) so lines follow the index of their matched PR line. Matching uses `PrLineMatcher.Map(lines, prOrder)`. Unmatched lines keep their relative order after all matched ones. The sort is stable. Returns true if any line moved.
  - `internal static class QuoteLineOrderSelfCheck { public static void Run(); }`: throws `InvalidOperationException("QUOTE LINE ORDER: ...")` on the first failed case.

- [ ] **Step 1: Write the self-check.** Use `PrItem`s A, B, C with fixed Ids and quote lines linked by `PrItemId`. Each case asserts the resulting order of line names and the return value:
  - A: PR `[C,A,B]`, quote `[A,B,C]` → `FollowPr` returns true; quote reads `C A B`.
  - B: PR `[B,A]`, quote `[A,X,B]`, where X has no `PrItemId` and a name matching nothing → returns true; quote reads `B A X`.
  - C: PR `[A,B,C]`, quote `[A,B,C]` → returns false; nothing moved (same instances at the same indexes).
  - D: PR `[Brush#2 (33), Brush#1 (12)]`, both named "Brush"; quote lines q1→Brush#1 (qty 12) and q2→Brush#2 (qty 33), linked by `PrItemId`, in order `[q1,q2]` → quote reads `q2 q1` with quantities `33 12`.
  - E: `PrOrderChanged`: `[A,B,C]→[A,B,C,D]` false; `[A,B,C]→[A,C]` false; `[A,B,C]→[B,A,C]` true; `[A,B]→[B,A,D]` true; `[]→[A]` false.
- [ ] **Step 2: Register it** in `SelfCheckSuite.RunAsync` under `PROCURE_SELFCHECK`, after `LineNumbersSelfCheck.Run();`, as `QuoteLineOrderSelfCheck.Run();`.
- [ ] **Step 3: Build to confirm it fails.** Run the build from Global Constraints. Expected: compile error, `QuoteLineOrder` not found.
- [ ] **Step 4: Implement `PrOrderChanged` and `FollowPr`** in `Procure.Core/Utilities/QuoteLineOrder.cs`, namespace `Procure.Utilities`, `public static class QuoteLineOrder`. `FollowPr` computes the target order as a stable `OrderBy` on (matched ? PR index : `int.MaxValue`), then applies it with `lines.Move(currentIndex, targetIndex)` walking targets from index 0.
- [ ] **Step 5: Run the self-check.** Self-checks write to the database they're pointed at, so make a throwaway copy of the 20k database first. Never point them at the original. Tasks 2, 4 and 5 reuse this copy; re-copy it if a run crashed partway. Then stop Procure, build, and launch:
  ```powershell
  $flow = "C:\Users\devan\AppData\Local\Temp\claude\s\689431173745\scratchpad\flowdb"
  New-Item -ItemType Directory -Force $flow | Out-Null
  Copy-Item "E:\Procure\Procure\TestData\procure-20k\procure_tracker.db3" $flow -Force
  $env:PROCURE_SELFCHECK = "1"; $env:PROCURE_DB_DIR = $flow
  Start-Process "E:\Procure\Procure\Procure.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\Procure.exe"
  ```
  Expected: the app stays open, and `%LOCALAPPDATA%\User Name\com.companyname.procure\Data\crash.log` gains a `DATABASE SELF-CHECKS PASSED` line with no `QUOTE LINE ORDER` exception. A failed case crashes the app at launch and logs the case's message.
- [ ] **Step 6: Commit** (once the owner has asked): `Procure.Core/Utilities/QuoteLineOrder.cs`, `Procure.Core/Data/SelfCheckSuite.cs`. Message: "Quote line order: helper that re-sorts an open quote to its PR's line order".

### Task 2: Open quotes follow a reordered PR

**Files:**
- Modify: `Procure.Core/PageModels/PrListPageModel.PrSync.cs`: `SyncQuotesToPrAsync` (line 158 onward) and `BuildSyncSummary` (line 445)
- Test: `Procure.Core/Data/ProcurementFlowSelfCheck.cs`: new phase method `ReorderFollowsIntoOpenQuotesAsync`, registered after phase `09e` (line ~104) as `await Measure("09f reordered PR re-sorts its open quotes", () => ReorderFollowsIntoOpenQuotesAsync(db, repo));`

**Interfaces:**
- Consumes: `QuoteLineOrder.PrOrderChanged`, `QuoteLineOrder.FollowPr` (Task 1).
- Produces: `BuildSyncSummary(int quoteCount, int added, int retitled, int requantified, int purged, int needsRepricing, int lastPriceUpdated, int reordered)`. A `reordered > 0` adds the part `"line order updated"`, so a reorder alone reads "line order updated across 1 quote".

- [ ] **Step 1: Use the `$flow` database copy from Task 1 Step 5.** The flow check writes marker PRs and deletes them, so it never runs on the original.
- [ ] **Step 2: Write the flow phase `ReorderFollowsIntoOpenQuotesAsync`.** Model it on `QuoteSyncFlowAsync` (line 512): same `HostServices` model lookup and SKIPPED message ("SKIPPED 09f: ..."), and the same helpers `NewPr`, `NewRfq`, `NewRfqLine`, `NewPo`, `NewPoLine`, `Reload`. The setup and assertions:
  - PR `NewPr("reorder", (A,1),(B,2),(C,3))`. An open quote "open-vendor" with lines for A, B, C priced 10, 20, 30. An ordered quote "ordered-vendor" with lines A, B, C and a PO from it (as in `QuoteSyncFlowAsync`).
  - The edit list is the live items reordered to `[C, A, B]`, plus one blank line (`ItemName = ""`) between C and A, plus a new line "D" at the end. Save the PR, then `RunQuoteSyncForTestAsync(live, preEdit, edited)`, in the same order as `QuoteSyncFlowAsync`.
  - `Assert` reloaded PR item names, in `SortOrder` order, are `C A B D` (the blank line dropped).
  - `Assert` open quote line names, in `SortOrder` order, are `C A B D`, and C/A/B keep prices 30/10/20.
  - `Assert` ordered quote line names stay `A B C` and it has 3 lines.
  - `Assert` the summary contains `"line order updated"`.
  - A second edit on the same PR that only changes C's quantity (no reorder): after the sync, the open quote's order is unchanged, and the summary doesn't contain `"line order updated"`.
- [ ] **Step 3: Run it to confirm it fails.** Stop Procure, build, then launch with `PROCURE_FLOW_SELFCHECK=1` and `PROCURE_DB_DIR=$flow`. Expected: `$flow\procurement-flow-selfcheck.log` ends in `FAIL`, with a 09f failure saying the open quote reads `A B C D` where `C A B D` was expected.
- [ ] **Step 4: Wire it in.** In `SyncQuotesToPrAsync`:
  - before the `foreach (var rfq ...)`, add `var prReordered = QuoteLineOrder.PrOrderChanged(oldItems, newItems);` and an `int reordered = 0` counter;
  - after the "lines the requisition has that this quote does not" loop and before `if (changed)`, add `if (quoteOpen && prReordered && QuoteLineOrder.FollowPr(rfq.Items, newItems)) { reordered++; changed = true; }`;
  - pass `reordered` to `BuildSyncSummary`, and add the `"line order updated"` part there.
- [ ] **Step 5: Run the flow check again.** Expected: the log's last line starts `PASS`, every phase including 09f is listed, and no phase that passed before now fails.
- [ ] **Step 6: Commit** (once asked): `PrListPageModel.PrSync.cs`, `ProcurementFlowSelfCheck.cs`. Message: "PR edit: open quotes follow a reordered PR; ordered quotes keep their order".

### Task 3: Shared line-list behaviour (App)

**Files:**
- Create: `Procure.App/Views/Modals/PrLineList.cs`
- Modify: `Procure.App/Themes/Styles.xaml` (add the shared container style)

**Interfaces:**
- Produces:
  - `internal static class PrLineList { public static void EnableKeyboardMove(ListView list); }`: adds a `PreviewKeyDown` handler (`list.AddHandler(UIElement.PreviewKeyDownEvent, ..., handledEventsToo: false)`). On Up/Down with Alt held (`Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)` has `CoreVirtualKeyStates.Down`), it finds the line from `(e.OriginalSource as FrameworkElement)?.DataContext as PrItem` and the collection from `list.ItemsSource as ObservableCollection<PrItem>`. It moves the line one place with `Move`, sets `e.Handled = true`, and puts focus back. At either end it does nothing and leaves `Handled` false.
  - Refocus: before moving, note the focused box's index among the row's `TextBox` descendants (visual-tree order). After `Move`, call `list.ScrollIntoView(item)` and `list.UpdateLayout()`, take `list.ContainerFromItem(item)`, and `Focus(FocusState.Keyboard)` the `TextBox` at the same index. If the container is still null, retry once via `list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ...)`.
  - Style key `PrLineItemContainerStyle` (TargetType `ListViewItem`, BasedOn `DefaultListViewItemStyle`): `HorizontalContentAlignment=Stretch`, `Padding=0`, `MinHeight=0`, `Margin=0`, `IsTabStop=False`.

- [ ] **Step 1: Add the style** to `Styles.xaml`, and create `PrLineList.cs` with `EnableKeyboardMove` as above.
- [ ] **Step 2: Build.** Expected: 0 errors. It has no caller yet; Tasks 4 and 5 use it, and its manual check runs in Task 4 Step 4.
- [ ] **Step 3: Commit** (once asked): `PrLineList.cs`, `Styles.xaml`. Message: "PR line lists: Alt+Up/Down moves a line; shared row style".

### Task 4: Edit PR window

**Files:**
- Modify: `Procure.App/Views/Modals/EditPrModal.xaml:96-158` (the header grid and the lines `ItemsControl`)
- Modify: `Procure.App/Views/Modals/EditPrModal.xaml.cs` (constructor)

**Interfaces:**
- Consumes: `PrLineList.EnableKeyboardMove(ListView)`, `PrLineItemContainerStyle` (Task 3).

- [ ] **Step 1: Swap the list.** Replace the lines `ItemsControl` with `<ListView x:Name="ItemList" ItemsSource="{Binding EditingPrItems}" SelectionMode="None" CanReorderItems="True" CanDragItems="True" AllowDrop="True" TabNavigation="Local" MaxHeight="420" ItemContainerStyle="{StaticResource PrLineItemContainerStyle}">`. In its `ListView.Resources`, set `ListViewItemBackgroundPointerOver` and `ListViewItemBackgroundPressed` to a `SolidColorBrush Color="Transparent"`. Keep the `DataTemplate` (`x:DataType="models:PrItem"`) as is, except for the grip:
  - the inner `22 / *` grid becomes `14 / 22 / *`;
  - column 0 is `<FontIcon Glyph="&#xE784;" FontSize="12" Foreground="{ThemeResource AppTextTertiary}" VerticalAlignment="Top" Margin="0,11,0,0" ToolTipService.ToolTip="Drag to reorder (or Alt+↑ / Alt+↓)" />`;
  - the `#` TextBlock moves to column 1 and the name box to column 2;
  - the header's `#` cell gets a matching 14 px spacer.
- [ ] **Step 2: Wire the keyboard.** In the constructor, after `InitializeComponent()`, add `PrLineList.EnableKeyboardMove(ItemList);`.
- [ ] **Step 3: Build and launch** (the Global Constraints sequence) against the 20k copy (`PROCURE_DB_DIR=$flow`). Expected: 0 errors; the app opens.
- [ ] **Step 4: Manual check (Edit PR).** Open a PR with 3+ lines and Edit it. Each must hold:
  - Drag line 3 to the top by its grip: the rows slide apart, the numbers read 1 2 3 top to bottom, and the moved line keeps its name, quantity and price.
  - Alt+↑ in line 1's name box: nothing moves. Alt+↓ in line 2's quantity box: it moves down, and the cursor is in its quantity box.
  - Tab from line 1's price box reaches line 2's name box.
  - Add a blank line, drag it to the middle: it shows "–". Save: the blank line is gone and the order holds after reopening.
  - Drag, then Cancel, then reopen: the old order.
  - On a PR with 15+ lines, drag the last line up past the box's top edge: the box scrolls by itself. The mouse wheel over the list scrolls the list, then the window.
  - Light and dark mode: the rows have no hover fill, and the grip is visible in both.
  - On a PR with an open quote: after a drag and Save, the message says "line order updated", and that quote's lines show in the new order.
  - Export the PCR for that PR: the sheet lists the items in the new order.
- [ ] **Step 5: Commit** (once asked): `EditPrModal.xaml`, `EditPrModal.xaml.cs`. Message: "Edit PR: drag a line by its grip (or Alt+Up/Down) to reorder".

### Task 5: Create PR window (Batch Create)

**Files:**
- Modify: `Procure.App/Views/Modals/BatchCreateModal.xaml:187-246` (the header grid and the lines `ItemsControl` bound to `SelectedBatchEntry.Items`)
- Modify: `Procure.App/Views/Modals/BatchCreateModal.xaml.cs` (constructor)

**Interfaces:**
- Consumes: the same as Task 4.

- [ ] **Step 1: Swap the list** exactly as in Task 4 Step 1, with `x:Name="ItemList"` and `ItemsSource="{Binding SelectedBatchEntry.Items}"`. Keep the template's own differences from Edit PR (it isn't identical, so edit this file's template rather than copying Task 4's).
- [ ] **Step 2: Wire the keyboard:** `PrLineList.EnableKeyboardMove(ItemList);` in the constructor.
- [ ] **Step 3: Build and launch** as in Task 4 Step 3.
- [ ] **Step 4: Manual check (Create PR).** On the board, New PR (Batch Create), with two PR entries on the left. Each must hold:
  - In entry 1, add 3 lines and drag line 3 to the top: the numbers read 1 2 3.
  - Switch to entry 2 and back: entry 1 keeps the new order, and entry 2's lines are untouched.
  - Alt+↑/↓ works as in Edit PR.
  - Create: open the new PR in Edit PR, and the lines are in the dragged order.
  - Paste a multi-line list from Excel into an entry: it numbers from 1, and the pasted lines can be dragged.
- [ ] **Step 5: Measure under load** (per the owner's perf rule). Run with `PROCURE_HUD=1` on the 20k copy. Open Edit PR on a 50+ line PR, drag a line, and note the frame time, RAM and CPU against the same open before this change (`git stash` the App changes for the baseline). Expected: open time within ~10% of the baseline, and no frame worse than 50 ms during the drag.
- [ ] **Step 6: Commit** (once asked): `BatchCreateModal.xaml`, `BatchCreateModal.xaml.cs`. Message: "Create PR: drag a line by its grip (or Alt+Up/Down) to reorder".
