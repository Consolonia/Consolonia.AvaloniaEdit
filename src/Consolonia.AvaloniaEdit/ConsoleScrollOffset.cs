using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls.Primitives;
using AvaloniaEdit.Editing;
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
            if (guarded.TextArea != null)
                guarded.TextArea.ActiveInputHandlerChanged -= guarded.ActiveInputHandlerChanged;
            if (ScrollOffsetChangedField?.GetValue(textView) is not EventHandler current)
                return;

            // Unwrap from the current invocation list rather than restoring an old snapshot: the snapping
            // callback was unsubscribed above and must stay removed, while subscriptions added after Attach
            // must be kept.
            EventHandler rebuilt = null;
            foreach (Delegate handler in current.GetInvocationList())
            {
                Delegate candidate = guarded.Wrapper != null && ReferenceEquals(handler, guarded.Wrapper)
                    ? guarded.Inner
                    : handler;
                rebuilt = rebuilt == null
                    ? (EventHandler)candidate
                    : (EventHandler)Delegate.Combine(rebuilt, candidate);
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
        ///     The guard follows TextArea.ActiveInputHandler changes so that switching the active input handler away
        ///     removes the stale wrapper and restoring the default handler guards the new SelectionMouseHandler
        ///     subscription, the same way AvaloniaEdit manages its own delegate.
        /// </summary>
        private static void GuardSelectionScrollHandler(TextView textView)
        {
            if (ScrollOffsetChangedField?.GetValue(textView) is not EventHandler handlers)
                return;

            Guarded.TryGetValue(textView, out GuardedHandlers existing);
            TextArea textArea = existing?.TextArea;
            EventHandler rebuilt = null;
            EventHandler innerHandler = null;
            EventHandler wrapperHandler = null;
            bool changed = false;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                Delegate candidate = handler;
                if (existing?.Wrapper != null && ReferenceEquals(handler, existing.Wrapper))
                {
                    if (existing.Inner != null && IsHandlerAttached(existing.Inner.Target))
                    {
                        innerHandler = existing.Inner;
                        wrapperHandler = existing.Wrapper;
                    }
                    else
                    {
                        // The SelectionMouseHandler detached itself (for example ActiveInputHandler was switched
                        // away); drop the stale wrapper instead of keeping the handler alive.
                        changed = true;
                        continue;
                    }
                }
                else if (handler.Target?.GetType().FullName == "AvaloniaEdit.Editing.SelectionMouseHandler")
                {
                    var raw = (EventHandler)handler;
                    if (!IsHandlerAttached(raw.Target))
                    {
                        changed = true;
                        continue;
                    }

                    if (wrapperHandler != null && innerHandler != null && innerHandler.Equals(raw))
                    {
                        // A copy added after re-attaching the same handler; keep only the guarded wrapper.
                        changed = true;
                        continue;
                    }

                    innerHandler = raw;
                    wrapperHandler = CreateGuardedWrapper(raw);
                    candidate = wrapperHandler;
                    changed = true;
                    textArea = GetTextArea(raw.Target) ?? textArea;
                }

                rebuilt = rebuilt == null
                    ? (EventHandler)candidate
                    : (EventHandler)Delegate.Combine(rebuilt, candidate);
            }

            if (wrapperHandler == null)
            {
                if (existing != null)
                    // Stay subscribed to ActiveInputHandlerChanged while the text view is attached so that a
                    // later restore of the default input handler is guarded again.
                    if (!ReferenceEquals(existing.Inner, null) || !ReferenceEquals(existing.Wrapper, null))
                    {
                        Guarded.Remove(textView);
                        Guarded.Add(textView, new GuardedHandlers
                        {
                            Inner = null,
                            Wrapper = null,
                            TextArea = existing.TextArea,
                            ActiveInputHandlerChanged = existing.ActiveInputHandlerChanged
                        });
                    }

                if (changed || !ReferenceEquals(rebuilt, handlers))
                    ScrollOffsetChangedField.SetValue(textView, rebuilt ?? handlers);
                return;
            }

            if (existing != null &&
                ReferenceEquals(existing.Inner, innerHandler) &&
                ReferenceEquals(existing.Wrapper, wrapperHandler) &&
                ReferenceEquals(existing.TextArea, textArea))
            {
                if (changed || !ReferenceEquals(rebuilt, handlers))
                    ScrollOffsetChangedField.SetValue(textView, rebuilt);
                return;
            }

            EventHandler activeInputHandlerChanged = existing?.ActiveInputHandlerChanged;
            if (existing != null && existing.TextArea != null && !ReferenceEquals(existing.TextArea, textArea))
                existing.TextArea.ActiveInputHandlerChanged -= existing.ActiveInputHandlerChanged;

            if (activeInputHandlerChanged == null)
                activeInputHandlerChanged = (_, _) => GuardSelectionScrollHandler(textView);

            if (textArea != null &&
                (existing?.TextArea == null ||
                 !ReferenceEquals(existing.TextArea, textArea) ||
                 existing.ActiveInputHandlerChanged == null))
                textArea.ActiveInputHandlerChanged += activeInputHandlerChanged;

            Guarded.Remove(textView);
            Guarded.Add(textView, new GuardedHandlers
            {
                Inner = innerHandler,
                Wrapper = wrapperHandler,
                TextArea = textArea,
                ActiveInputHandlerChanged = activeInputHandlerChanged
            });

            ScrollOffsetChangedField.SetValue(textView, rebuilt);
        }

        private static EventHandler CreateGuardedWrapper(EventHandler inner)
        {
            bool running = false;
            return (sender, e) =>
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
            };
        }

        private static bool IsHandlerAttached(object target)
        {
            if (target is not ITextAreaInputHandler handler)
                return false;

            TextArea textArea = handler.TextArea;
            if (textArea == null)
                return false;

            ITextAreaInputHandler active = textArea.ActiveInputHandler;
            if (ReferenceEquals(active, target))
                return true;

            if (active is TextAreaDefaultInputHandler defaultHandler)
                return defaultHandler.IsAttached && ReferenceEquals(defaultHandler.MouseSelection, target);

            if (active is TextAreaInputHandler textAreaInputHandler)
                return textAreaInputHandler.IsAttached && ContainsHandler(textAreaInputHandler, target);

            return false;
        }

        private static bool ContainsHandler(ITextAreaInputHandler handler, object target)
        {
            if (ReferenceEquals(handler, target))
                return true;

            if (handler is TextAreaInputHandler composite && composite.IsAttached)
                return composite.NestedInputHandlers.Any(child => ContainsHandler(child, target));

            return false;
        }

        private static TextArea GetTextArea(object target)
        {
            return (target as ITextAreaInputHandler)?.TextArea;
        }

        private sealed class GuardedHandlers
        {
            public EventHandler Inner { get; init; }
            public EventHandler Wrapper { get; init; }
            public TextArea TextArea { get; init; }
            public EventHandler ActiveInputHandlerChanged { get; init; }
        }
    }
}