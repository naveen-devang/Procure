using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Procure.App.Views.Modals;

/// <summary>
/// The line lists in Edit PR and Create PR. Dragging is the ListView's own (CanReorderItems); this adds
/// the keyboard half: Alt+Up / Alt+Down moves the line you are typing in, and the cursor stays in the
/// same box of that line, where it was in the text.
/// </summary>
internal static class PrLineList
{
    public static void EnableKeyboardMove(ListView list) =>
        list.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) => OnKey(list, e)), handledEventsToo: false);

    private static void OnKey(ListView list, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
        if (!InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down)) return;
        if (e.OriginalSource is not TextBox box || box.DataContext is not PrItem item) return;
        if (list.ItemsSource is not ObservableCollection<PrItem> lines) return;

        var from = lines.IndexOf(item);
        var to = from + (e.Key == VirtualKey.Up ? -1 : 1);
        if (from < 0) return;
        if (to < 0 || to >= lines.Count) { e.Handled = true; return; }   // first line up / last line down: nothing, not even a scroll

        var boxIndex = list.ContainerFromItem(item) is DependencyObject row ? Boxes(row).ToList().IndexOf(box) : -1;
        var (start, length) = (box.SelectionStart, box.SelectionLength);

        lines.Move(from, to);
        e.Handled = true;
        Refocus(list, item, Math.Max(0, boxIndex), start, length, retry: true);
    }

    // The move rebuilds the row, so the box that had focus is gone: focus the same box in the new row.
    private static void Refocus(ListView list, PrItem item, int boxIndex, int start, int length, bool retry)
    {
        list.ScrollIntoView(item);
        list.UpdateLayout();
        if (list.ContainerFromItem(item) is DependencyObject row && Boxes(row).ElementAtOrDefault(boxIndex) is { } box)
        {
            box.Focus(FocusState.Keyboard);
            box.Select(Math.Min(start, box.Text.Length), Math.Max(0, Math.Min(length, box.Text.Length - start)));
            return;
        }
        if (retry)
            list.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Refocus(list, item, boxIndex, start, length, retry: false));
    }

    // The row's text boxes in visual order (name, quantity, unit, price), not looking inside a TextBox's own template.
    private static IEnumerable<TextBox> Boxes(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox box) { yield return box; continue; }
            foreach (var deeper in Boxes(child)) yield return deeper;
        }
    }
}
