using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Procure.Models;

namespace Procure.Utilities
{
    /// <summary>
    /// Keeps an open quote's lines in the same order as its requisition after the requisition's lines
    /// are reordered. Pairing is PrLineMatcher's (a saved link wins), so a reorder can never change which
    /// quote line belongs to which PR line - it only changes where the line sits.
    /// </summary>
    public static class QuoteLineOrder
    {
        /// <summary>True when the lines present both before and after appear in a different order, or a
        /// new line was placed before an existing one (dragged up into place). Removing lines, or adding
        /// them after the existing ones, is not a reorder.</summary>
        public static bool PrOrderChanged(IReadOnlyList<PrItem> before, IReadOnlyList<PrItem> after)
        {
            var afterIds = new HashSet<Guid>(after.Select(i => i.Id));
            var beforeIds = new HashSet<Guid>(before.Select(i => i.Id));
            var lastKept = after.Select((i, at) => beforeIds.Contains(i.Id) ? at : -1).Max(at => (int?)at) ?? -1;
            var newLineBeforeKept = after.Take(lastKept).Any(i => !beforeIds.Contains(i.Id));
            return newLineBeforeKept || !before.Where(i => afterIds.Contains(i.Id)).Select(i => i.Id)
                .SequenceEqual(after.Where(i => beforeIds.Contains(i.Id)).Select(i => i.Id));
        }

        /// <summary>Moves the quote's lines, in place, into the order of the PR lines they belong to.
        /// Lines that belong to no PR line keep their order after the rest. Returns whether any moved.</summary>
        public static bool FollowPr(ObservableCollection<RfqItem> lines, IReadOnlyList<PrItem> prOrder)
        {
            var map = PrLineMatcher.Map(lines, prOrder);
            var position = new Dictionary<PrItem, int>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < prOrder.Count; i++) position[prOrder[i]] = i;

            // OrderBy is stable, so unmatched lines (and any two on one PR line) keep their order.
            var target = lines.OrderBy(l => map.TryGetValue(l, out var pr) && position.TryGetValue(pr, out var at) ? at : int.MaxValue).ToList();

            var moved = false;
            for (var i = 0; i < target.Count; i++)
            {
                var from = lines.IndexOf(target[i]);
                if (from == i) continue;
                lines.Move(from, i);
                moved = true;
            }
            return moved;
        }
    }

    internal static class QuoteLineOrderSelfCheck
    {
        public static void Run()
        {
            var a = Pr("A", 1); var b = Pr("B", 2); var c = Pr("C", 3);

            // A: a quote follows its PR's new order.
            var quote = new ObservableCollection<RfqItem> { Line(a), Line(b), Line(c) };
            Check(QuoteLineOrder.FollowPr(quote, new[] { c, a, b }), "A: a reordered PR moves the quote's lines");
            Expect(quote, "C A B", "A: the quote reads in the PR's new order");

            // B: a line that matches no PR line goes after the matched ones.
            var x = new RfqItem { Id = Guid.NewGuid(), ItemName = "X (vendor's extra)", Quantity = 1 };
            quote = new ObservableCollection<RfqItem> { Line(a), x, Line(b) };
            Check(QuoteLineOrder.FollowPr(quote, new[] { b, a }), "B: lines moved");
            Expect(quote, "B A X (vendor's extra)", "B: an unmatched line keeps its place after the matched ones");

            // C: already in order - nothing moves and it says so.
            quote = new ObservableCollection<RfqItem> { Line(a), Line(b), Line(c) };
            var before = quote.ToList();
            Check(!QuoteLineOrder.FollowPr(quote, new[] { a, b, c }), "C: an in-order quote reports no change");
            Check(before.SequenceEqual(quote), "C: and every line is where it was");

            // D: two lines with the same name each follow their own PR line, so quantities never swap.
            var brush1 = Pr("Brush", 12); var brush2 = Pr("Brush", 33);
            var q1 = Line(brush1); var q2 = Line(brush2);
            quote = new ObservableCollection<RfqItem> { q1, q2 };
            Check(QuoteLineOrder.FollowPr(quote, new[] { brush2, brush1 }), "D: same-named lines moved");
            Check(ReferenceEquals(quote[0], q2) && ReferenceEquals(quote[1], q1), "D: each brush line follows its own PR line");
            Check(quote[0].Quantity == 33 && quote[1].Quantity == 12, $"D: quantities 33 then 12; got {quote[0].Quantity} then {quote[1].Quantity}");

            // E: only a change in the relative order of surviving lines counts as a reorder.
            var d = Pr("D", 4);
            Check(!QuoteLineOrder.PrOrderChanged(new[] { a, b, c }, new[] { a, b, c, d }), "E: an added line is not a reorder");
            Check(!QuoteLineOrder.PrOrderChanged(new[] { a, b, c }, new[] { a, c }), "E: a removed line is not a reorder");
            Check(QuoteLineOrder.PrOrderChanged(new[] { a, b, c }, new[] { b, a, c }), "E: a swap is a reorder");
            Check(QuoteLineOrder.PrOrderChanged(new[] { a, b }, new[] { b, a, d }), "E: a swap plus an addition is a reorder");
            Check(!QuoteLineOrder.PrOrderChanged(Array.Empty<PrItem>(), new[] { a }), "E: a first line is not a reorder");
            Check(QuoteLineOrder.PrOrderChanged(new[] { a, b, c }, new[] { a, d, b, c }), "E: a new line placed between existing lines is a reorder");
            Check(!QuoteLineOrder.PrOrderChanged(new[] { a, b }, new[] { a, b, d, c }), "E: new lines added after the existing ones are not a reorder");
        }

        private static PrItem Pr(string name, decimal qty) => new() { Id = Guid.NewGuid(), ItemName = name, Quantity = qty, Unit = "NOS" };

        private static RfqItem Line(PrItem pr) => new()
        {
            Id = Guid.NewGuid(), PrItemId = pr.Id, ItemName = pr.ItemName, Quantity = pr.Quantity, Unit = pr.Unit, IsQuoted = true
        };

        private static void Expect(IEnumerable<RfqItem> lines, string expected, string what)
        {
            var got = string.Join(" ", lines.Select(l => l.ItemName));
            Check(got == expected, $"{what}; expected \"{expected}\", got \"{got}\"");
        }

        private static void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException("QUOTE LINE ORDER: " + what);
        }
    }
}
