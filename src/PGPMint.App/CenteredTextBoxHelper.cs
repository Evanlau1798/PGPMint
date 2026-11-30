using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace PGPMint.App;

/// <summary>
/// Preserves TextAlignment="Center" on WinUI 3 TextBox controls while preventing clicks in
/// the empty horizontal gutters to the left of index 0 or right of the last character from
/// triggering WinUI 3's select-all / dead-zone behavior.
/// </summary>
internal static class CenteredTextBoxHelper
{
    private const double DragThresholdDip = 4.0;
    private static readonly ConditionalWeakTable<TextBox, SnapState> States = new();

    private sealed class SnapState
    {
        public bool Attached;
        public int? PendingSnapIndex;
        public double PressX;
        public double PressY;
        public PointerEventHandler? PressedHandler;
        public PointerEventHandler? ReleasedHandler;
    }

    public static void Attach(TextBox textBox)
    {
        var state = States.GetOrCreateValue(textBox);
        if (state.Attached)
        {
            return;
        }

        state.PressedHandler ??= (sender, e) => OnPointerPressed(textBox, state, e);
        state.ReleasedHandler ??= (sender, e) => OnPointerReleased(textBox, state, e);

        textBox.AddHandler(UIElement.PointerPressedEvent, state.PressedHandler, handledEventsToo: true);
        textBox.AddHandler(UIElement.PointerReleasedEvent, state.ReleasedHandler, handledEventsToo: true);
        state.Attached = true;
    }

    public static void Detach(TextBox textBox)
    {
        if (!States.TryGetValue(textBox, out var state) || !state.Attached)
        {
            return;
        }

        if (state.PressedHandler is not null)
        {
            textBox.RemoveHandler(UIElement.PointerPressedEvent, state.PressedHandler);
        }

        if (state.ReleasedHandler is not null)
        {
            textBox.RemoveHandler(UIElement.PointerReleasedEvent, state.ReleasedHandler);
        }

        state.Attached = false;
        state.PendingSnapIndex = null;
    }

    private static void OnPointerPressed(TextBox textBox, SnapState state, PointerRoutedEventArgs e)
    {
        state.PendingSnapIndex = null;

        if (!textBox.IsEnabled || textBox.IsReadOnly)
        {
            return;
        }

        var text = textBox.Text;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var boxPoint = e.GetCurrentPoint(textBox);
        if (!boxPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Preserve Shift+Click range selection.
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        if (shiftState.HasFlag(CoreVirtualKeyStates.Down))
        {
            return;
        }

        // Never interfere with the built-in Clear (DeleteButton) inside TextBox.
        if (IsInsideButton(e.OriginalSource as DependencyObject, textBox))
        {
            return;
        }

        var firstRect = textBox.GetRectFromCharacterIndex(0, trailingEdge: false);
        var lastRect = textBox.GetRectFromCharacterIndex(text.Length - 1, trailingEdge: true);
        if (firstRect.Height <= 0 || lastRect.Height <= 0)
        {
            return;
        }

        var contentElement = FindContentElement(textBox);
        double clickX = contentElement is not null
            ? e.GetCurrentPoint(contentElement).Position.X
            : boxPoint.Position.X - textBox.Padding.Left;

        int? snapIndex = null;
        if (clickX < firstRect.Left)
        {
            snapIndex = 0;
        }
        else if (clickX > lastRect.Right)
        {
            snapIndex = text.Length;
        }

        if (snapIndex is null)
        {
            return;
        }

        int targetIndex = snapIndex.Value;
        state.PendingSnapIndex = targetIndex;
        state.PressX = boxPoint.Position.X;
        state.PressY = boxPoint.Position.Y;

        if (textBox.FocusState == FocusState.Unfocused)
        {
            textBox.Focus(FocusState.Pointer);
        }

        ApplyCaret(textBox, targetIndex);

        textBox.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (state.PendingSnapIndex == targetIndex && textBox.SelectionLength > 0)
            {
                ApplyCaret(textBox, targetIndex);
            }
        });
    }

    private static void OnPointerReleased(TextBox textBox, SnapState state, PointerRoutedEventArgs e)
    {
        if (state.PendingSnapIndex is not int targetIndex)
        {
            return;
        }

        state.PendingSnapIndex = null;

        var boxPoint = e.GetCurrentPoint(textBox).Position;
        if (Math.Abs(boxPoint.X - state.PressX) >= DragThresholdDip ||
            Math.Abs(boxPoint.Y - state.PressY) >= DragThresholdDip)
        {
            // User dragged across the text to select; preserve their selection.
            return;
        }

        ApplyCaret(textBox, targetIndex);

        textBox.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (textBox.SelectionLength == textBox.Text.Length && textBox.Text.Length > 0)
            {
                ApplyCaret(textBox, targetIndex);
            }
        });
    }

    private static void ApplyCaret(TextBox textBox, int index)
    {
        int clamped = Math.Clamp(index, 0, textBox.Text.Length);
        textBox.SelectionStart = clamped;
        textBox.SelectionLength = 0;
    }

    private static bool IsInsideButton(DependencyObject? source, DependencyObject stopAt)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is Button)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static FrameworkElement? FindContentElement(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv && string.Equals(sv.Name, "ContentElement", StringComparison.Ordinal))
            {
                return sv;
            }

            var nested = FindContentElement(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
