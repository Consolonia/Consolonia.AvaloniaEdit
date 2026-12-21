using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls.Primitives;
using AvaloniaEdit.Rendering;

namespace Consolonia.AvaloniaEdit
{
    /// <summary>
    ///     Keeps <see cref="TextView.ScrollOffset" /> on whole console cells.
    /// </summary>
    /// <remarks>
    ///     AvaloniaEdit scrolls in device pixels and happily lands on a fraction of a line. TextView.MakeVisible()
    ///     for example reveals a rectangle it considers taller than the viewport by scrolling to the middle of it,
    ///     which is half a line for a single line rectangle, and that is what happens when the search panel reveals
    ///     a result. Half a line is a rounding detail on a pixel backend, but a console cell can not be split, and
    ///     the two ways a line is painted round it differently: the glyphs of a line sitting at y = -0.5 are drawn
    ///     on the row above and clipped away, while the rectangles BackgroundGeometryBuilder produces for that same
    ///     line are snapped to whole pixels and land on row 0. Selections, the current line highlight and search
    ///     markers then show up one row below the text they belong to, until any ordinary scrolling puts the offset
    ///     back on a whole line.
    ///     Rounding down rather than to the nearest cell keeps the line the scroll was meant to reveal fully visible.
    /// </remarks>
    internal static class ConsoleScrollOffset
    {
        private static readonly FieldInfo ScrollOffsetChangedField =
            typeof(TextView).GetField("ScrollOffsetChanged", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly ConditionalWeakTable<TextView, GuardedHandlers> Guarded = new();

        private sealed record GuardedHandlers(EventHandler Inner, EventHandler Wrapper);

        public static void Attach(TextView textView)
        {
            // subscribing is idempotent so that switching the attached property on twice does not snap twice
            textView.ScrollOffsetChanged -= OnScrollOffsetChanged;
            textView.ScrollOffsetChanged += OnScrollOffsetChanged;
            GuardSelectionScrollHandler(textView);
            Snap(textView);
        }

        public static void Detach(TextView textView)
        {
            textView.ScrollOffsetChanged -= OnScrollOffsetChanged;
            if (!Guarded.TryGetValue(textView, out GuardedHandlers guarded))
                return;

            Guarded.Remove(textView);
            if (ScrollOffsetChangedField?.GetValue(textView) is not EventHandler current)
                return;

            // Unwrap from the current invocation list rather than restoring an old snapshot: the snapping
            // callback was unsubscribed above and must stay removed, while subscriptions added after Attach
            // must be kept.
            EventHandler rebuilt = null;
            foreach (Delegate handler in current.GetInvocationList())
            {
                Delegate candidate = ReferenceEquals(handler, guarded.Wrapper) ? guarded.Inner : handler;
                rebuilt = rebuilt == null ? (EventHandler)candidate : (EventHandler)Delegate.Combine(rebuilt, candidate);
            }

            ScrollOffsetChangedField.SetValue(textView, rebuilt);
        }

        private static void OnScrollOffsetChanged(object sender, EventArgs e)
        {
            // Snap assigns the offset again, which raises this a second time with an already aligned offset
            Snap((TextView)sender);
        }

        private static void Snap(TextView textView)
        {
            Vector offset = textView.ScrollOffset;
            var aligned = new Vector(Math.Floor(offset.X), Math.Floor(offset.Y));
            if (aligned.NearlyEquals(offset))
                return;

            ((IScrollable)textView).Offset = aligned;
        }

        /// <summary>
        ///     AvaloniaEdit's SelectionMouseHandler.ExtendSelectionToMouse() calls BringCaretToView(5.0) and the 5px
        ///     border is half of a 10-row console viewport. Clicking in the blank space below the document makes
        ///     MakeVisible() alternate between two offsets, and every ScrollOffsetChanged event re-enters
        ///     ExtendSelectionToMouse() until the stack overflows. The guard ignores the nested notification while
        ///     the handler is already running; the outer call finishes the selection update on its own.
        /// </summary>
        private static void GuardSelectionScrollHandler(TextView textView)
        {
            if (ScrollOffsetChangedField?.GetValue(textView) is not EventHandler handlers
                || Guarded.TryGetValue(textView, out _))
                return;

            EventHandler rebuilt = null;
            EventHandler selectionHandler = null;
            EventHandler guardedWrapper = null;
            bool guarded = false;
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                Delegate candidate = handler;
                if (handler.Target?.GetType().FullName == "AvaloniaEdit.Editing.SelectionMouseHandler")
                {
                    var inner = (EventHandler)handler;
                    bool running = false;
                    guardedWrapper = new EventHandler((sender, e) =>
                    {
                        if (running)
                            return;
                        running = true;
                        try
                        {
                            inner(sender, e);
                        }
                        finally
                        {
                            running = false;
                        }
                    });
                    selectionHandler = inner;
                    candidate = guardedWrapper;
                    guarded = true;
                }

                rebuilt = rebuilt == null ? (EventHandler)candidate : (EventHandler)Delegate.Combine(rebuilt, candidate);
            }

            if (!guarded)
                return;

            Guarded.Add(textView, new GuardedHandlers(selectionHandler, guardedWrapper));
            ScrollOffsetChangedField.SetValue(textView, rebuilt);
        }
    }
}
