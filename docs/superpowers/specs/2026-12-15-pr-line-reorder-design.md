# Reorder PR lines by drag and drop: design

## Why
The owner wants to put the lines of a requisition in the order they choose, both while creating a PR and
when editing one later. The new order is the PR's order from then on.

## Goals
- Drag a line by a ⋮⋮ grip to a new position in **Edit PR** and in **Create PR** (the Batch Create window, per PR).
- Alt+↑ / Alt+↓ moves the line whose box has focus, so the mouse isn't needed.
- The # (Sl No.) column renumbers as soon as a line moves.
- On Save the order is kept, and the PCR sheet lists items in that order.
- Open quotes (no PO raised against them) re-sort their lines to match the new PR order.

## Non-goals
- Reordering lines inside an RFQ, a PO, or the side panel's read-only item list.
- Dragging lines between two PRs in Batch Create.

## Anti-goals
- A reorder must never change which quote or PO line belongs to which PR line. Pairing stays with
  PrLineMatcher and the saved PrItemId, which don't depend on position.
- Quotes that already have a PO, and POs themselves, never change order: they are a record of what went out.
- Cancel discards the reorder like any other edit.

## Approaches
- **A. The stock reorderable ListView (picked).** This is the same control the approval-stages list
  already uses. The other rows slide apart as you drag. It can't scroll the outer window while dragging,
  so the lines get their own scroll area that scrolls by itself as you drag past its edge.
- **B. Custom pointer-driven drag on the grip.** Keeps today's layout and scrolls the whole window, but
  means about 150 lines of our own drag code and a non-standard feel. Not picked: the owner prefers stock
  WinUI controls.

## Design
- **Both windows:** the lines' `ItemsControl` becomes a `ListView` with `CanReorderItems`, `AllowDrop`,
  `SelectionMode=None` and `TabNavigation=Local`. Tab must still walk from one row's boxes to the next
  row's; a ListView's default lets Tab leave the list after one row. The item container gets no hover,
  selection or padding chrome, so rows look like today. A ⋮⋮ grip (Segoe Fluent Icons GripperBarVertical)
  sits left of the # column. The list has a `MaxHeight` of about 10 rows and scrolls inside the window.
  The column header stays above it.
- **Order and numbers:** the ListView moves lines within the existing `ObservableCollection`
  (`EditingPrItems` / `BatchPrEntry.Items`). `LineNumbers<T>` already renumbers on any collection change,
  and the save (`SyncPrItemsAsync`) already writes `SortOrder` from list position. Nothing changes in the
  database or schema.
- **Keyboard:** Alt+↑ / Alt+↓ inside a line's text box calls `Move(i, i±1)` on the collection and keeps
  focus in the same box of the moved line.
- **Open quotes follow:** in `SyncQuotesToPrAsync`, and only when this save changed the order of the PR's
  existing lines, or placed a new line above an existing one (removing lines, or adding them at the end, doesn't count), each open quote's lines are stable-sorted
  by the position of their matched PR line in the new order. Lines that match no PR line keep their
  relative order at the end. The quote is marked changed only if its order actually moved, so it's saved
  with the new `SortOrder`, and the save message says "line order updated". Quotes with a PO aren't
  touched. *(Builder's call, added while planning: a quote isn't re-sorted by an edit that didn't reorder
  the PR, so a quantity fix never reshuffles a quote laid out in the vendor's own order.)*

## Left to the builder
- The exact grip size and colours, using the theme brushes the modals already use.
- The scroll area's exact MaxHeight, chosen so the window still shows the PR header and the custom
  fields without scrolling on a 1080p screen.
- Self-checks: extend the flow self-check so a reordered PR saves in the new order, an open quote
  follows it, and an ordered quote doesn't.
