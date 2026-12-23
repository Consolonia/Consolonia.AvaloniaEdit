using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using Consolonia.AvaloniaEdit.Tests.Base;
using Consolonia.NUnit;
using NUnit.Framework;

namespace Consolonia.AvaloniaEdit.Tests
{
    [TestFixture]
    public class ScrollOffsetSelectionTests : TextEditorTestsBase
    {
        private sealed class NoopInputHandler : ITextAreaInputHandler
        {
            public NoopInputHandler(TextArea textArea)
            {
                TextArea = textArea;
            }

            public TextArea TextArea { get; }

            public void Attach()
            {
            }

            public void Detach()
            {
            }
        }

        private const string IssueText =
            "This is a test! asd asd asd asd asd asd asd asd asd asd asd asd asd\n" +
            "\n\nqweqweqweqew\n\n\n\n\nqweqeqweqwe\n\n\n\n\nqweqweqwe";

        /// <summary>
        ///     Consolonia.NUnit 12.1.4.21 has no public mouse input helper, the console exposes its input through the
        ///     MouseEvent event, so raise it directly.
        /// </summary>
        private async Task Mouse(RawPointerEventType type, Point point, Vector? wheelDelta = null,
            RawInputModifiers modifiers = RawInputModifiers.None)
        {
            FieldInfo field = typeof(UnitTestConsole).GetField("MouseEvent",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var handler =
                (Action<RawPointerEventType, Point, Vector?, RawInputModifiers>)field.GetValue(UITest)!;
            await Dispatcher.UIThread.InvokeAsync(() => handler(type, point, wheelDelta, modifiers));
            await UITest.WaitRendered();
        }

        [Test]
        public async Task ClickingBelowDocumentAfterScrollingToBottomDoesNotOverflowTheStack()
        {
            bool savedWordWrap = false;
            double savedWidth = double.NaN;
            double savedHeight = double.NaN;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                savedWordWrap = Editor.WordWrap;
                savedWidth = Editor.Width;
                savedHeight = Editor.Height;
                Editor.WordWrap = true;
                Editor.Width = 40;
                Editor.Height = 10;
                Editor.Document.Text = IssueText;
                Editor.CaretOffset = 0;
                Editor.TextArea.ClearSelection();
            });
            try
            {
                await WaitRenderedAsync();

                Point editorPoint = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Window window = ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!)
                        .MainWindow!;
                    Point origin = Editor.TranslatePoint(new Point(0, 0), window) ?? new Point(0, 0);
                    return new Point(origin.X + 20, origin.Y + 2);
                });

                for (int i = 0; i < 20; i++)
                    await Mouse(RawPointerEventType.Wheel, editorPoint, new Vector(0, -3));

                double scrolledTo =
                    await Dispatcher.UIThread.InvokeAsync(() => Editor.TextArea.TextView.ScrollOffset.Y);
                Assert.That(scrolledTo, Is.GreaterThan(0),
                    "the document must scroll down so empty space is below the text");

                var clickPoint = new Point(editorPoint.X, editorPoint.Y + 6);
                await Mouse(RawPointerEventType.Move, clickPoint);
                await Mouse(RawPointerEventType.LeftButtonDown, clickPoint,
                    modifiers: RawInputModifiers.LeftMouseButton);
                await Mouse(RawPointerEventType.LeftButtonUp, clickPoint);
                await WaitRenderedAsync();

                (Vector offset, int caretOffset, int textLength) = await Dispatcher.UIThread.InvokeAsync(() => (
                    Editor.TextArea.TextView.ScrollOffset, Editor.TextArea.Caret.Offset,
                    Editor.Document.TextLength));

                Assert.Multiple(() =>
                {
                    Assert.That(offset.Y % 1, Is.Zero, "the scroll offset must stay on whole console cells");
                    Assert.That(caretOffset, Is.EqualTo(textLength),
                        "clicking below the document must place the caret at the end of the document");
                });
            }
            finally
            {
                // The editor is shared by the whole test run: leave the layout as it was for other fixtures.
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Editor.WordWrap = savedWordWrap;
                    Editor.Width = savedWidth;
                    Editor.Height = savedHeight;
                });
                await WaitRenderedAsync();
            }
        }

        [Test]
        public async Task RestoringDefaultInputHandlerKeepsSelectionScrollHandlerGuarded()
        {
            FieldInfo scrollOffsetChangedField = typeof(TextView).GetField("ScrollOffsetChanged",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            int RawSelectionHandlerCount()
            {
                var handlers = (EventHandler)scrollOffsetChangedField.GetValue(Editor.TextArea.TextView)!;
                return handlers.GetInvocationList()
                    .Count(d => d.Target?.GetType().FullName == "AvaloniaEdit.Editing.SelectionMouseHandler");
            }

            int GuardedSelectionHandlerCount()
            {
                var handlers = (EventHandler)scrollOffsetChangedField.GetValue(Editor.TextArea.TextView)!;
                return handlers.GetInvocationList()
                    .Count(d => d.Target != null && d.Target.GetType()
                        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .Any(f => f.FieldType == typeof(EventHandler) &&
                                  string.Equals((f.GetValue(d.Target) as EventHandler)?.Target?.GetType().FullName,
                                      "AvaloniaEdit.Editing.SelectionMouseHandler")));
            }

            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    TextArea area = Editor.TextArea;
                    area.ActiveInputHandler = new NoopInputHandler(area);
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    TextArea area = Editor.TextArea;
                    area.ActiveInputHandler = area.DefaultInputHandler;
                });

                Assert.Multiple(() =>
                {
                    Assert.That(RawSelectionHandlerCount(), Is.Zero,
                        "the restored SelectionMouseHandler subscription must be guarded, not left raw beside a wrapper");
                    Assert.That(GuardedSelectionHandlerCount(), Is.GreaterThanOrEqualTo(1),
                        "the restored SelectionMouseHandler subscription must still exist inside a guard wrapper");
                });
            }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    TextArea area = Editor.TextArea;
                    if (area.ActiveInputHandler is not TextAreaDefaultInputHandler)
                        area.ActiveInputHandler = area.DefaultInputHandler;
                });
                await WaitRenderedAsync();
            }
        }
    }
}