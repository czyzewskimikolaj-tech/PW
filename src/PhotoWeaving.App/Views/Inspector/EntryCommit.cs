using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.Views.Inspector;

/// <summary>
/// Typed entry applied as one edit. The value binding of the field (<see cref="NumericUpDown.Value"/> or
/// <see cref="TextBox.Text"/>) must use <c>UpdateSourceTrigger=Explicit</c>: this behaviour is the only writer. It commits
/// on Enter and on focus loss and restores the source value on Esc; a rejected or malformed entry is reset too. Spinner arrows
/// (buttons, keyboard arrows, wheel) still apply each step at once.
/// <para>
/// Window commands commit the focused field first (<see cref="CommitFocused"/>). A field detached from
/// the window, or whose data context changed, writes nothing: its text belongs to a view or object that is gone.
/// A field the user has not typed in since the last sync is not written either, so a field showing a value of a
/// replaced document cannot copy it into the new one. Typing (text input, Backspace/Delete, cut, paste) and spinner steps mark the field;
/// sync (commit, Esc, data context change) clears the mark. Values pushed by the source (undo, redo, wheel) do not
/// mark it, and retyping a value the field showed before counts as typed.
/// </para>
/// </summary>
public static class EntryCommit
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(EntryCommit));

    /// <summary>True when the user typed in the field since the last sync with the source.</summary>
    private static readonly AttachedProperty<bool> TypedProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("Typed", typeof(EntryCommit));

    static EntryCommit() => IsEnabledProperty.Changed.AddClassHandler<Control>(OnIsEnabledChanged);

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        control.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        control.RemoveHandler(InputElement.LostFocusEvent, OnLostFocus);
        control.RemoveHandler(InputElement.TextInputEvent, OnTyped);
        control.RemoveHandler(TextBox.PastingFromClipboardEvent, OnTyped);
        control.RemoveHandler(TextBox.CuttingToClipboardEvent, OnTyped);
        control.DataContextChanged -= OnDataContextChanged;
        if (control is NumericUpDown field) field.Spinned -= OnSpinned;
        if (e.NewValue is not true) return;
        control.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        control.AddHandler(InputElement.LostFocusEvent, OnLostFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        control.AddHandler(InputElement.TextInputEvent, OnTyped, RoutingStrategies.Tunnel, handledEventsToo: true);
        control.AddHandler(TextBox.PastingFromClipboardEvent, OnTyped, RoutingStrategies.Bubble, handledEventsToo: true);
        control.AddHandler(TextBox.CuttingToClipboardEvent, OnTyped, RoutingStrategies.Bubble, handledEventsToo: true);
        control.DataContextChanged += OnDataContextChanged;
        if (control is NumericUpDown numeric) numeric.Spinned += OnSpinned;
    }

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control control) return;
        if (e.Key is Key.Back or Key.Delete) control.SetValue(TypedProperty, true);
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Enter) Commit(control);
        else if (e.Key == Key.Escape)
        {
            Revert(control);
            e.Handled = true;
        }
    }

    private static void OnLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Control control) Commit(control);
    }

    private static void OnTyped(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control) control.SetValue(TypedProperty, true);
    }

    /// <summary>A spinner step (button, arrow key, wheel) is a user edit: it is written at once.</summary>
    private static void OnSpinned(object? sender, SpinEventArgs e)
    {
        if (sender is not Control control) return;
        control.SetValue(TypedProperty, true);
        Commit(control);
    }

    /// <summary>The typed text was meant for the previous data context: drop it.</summary>
    private static void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control) Revert(control);
    }

    /// <summary>
    /// Commits the entry field that holds the keyboard focus of <paramref name="root"/>, if any. Window commands (save,
    /// open, undo, …) and selection changes call this before they act, so the entry lands in the shown document.
    /// </summary>
    public static void CommitFocused(TopLevel root)
    {
        if (FocusedField(root) is { } field) Commit(field);
    }

    /// <summary>True when the focused entry field shows typed text that is not committed yet.</summary>
    public static bool HasPendingEntry(TopLevel root) => FocusedField(root) is { } field && IsPending(field);

    /// <summary>
    /// Writes the shown value to the source now, then shows the source value: a rejected entry returns to the value
    /// in the project (a change notification raised during the write does not reach the field). A detached field and
    /// a field not typed in since the last sync write nothing.
    /// </summary>
    public static void Commit(Control control)
    {
        if (TopLevel.GetTopLevel(control) is null) return;
        if (IsPending(control) && !IsMalformed(control)) Binding(control)?.UpdateSource();
        Revert(control);
    }

    /// <summary>Shows the source value again and drops the typed text.</summary>
    public static void Revert(Control control)
    {
        Binding(control)?.UpdateTarget();
        // UpdateTarget leaves the text alone when the typed text did not parse (the value never changed).
        if (control is NumericUpDown field)
            field.Text = NumberEntry.FormatValue(field);
        control.SetValue(TypedProperty, false);
    }

    private static bool IsPending(Control control) => control.GetValue(TypedProperty);

    /// <summary>
    /// Typed number text that does not parse as a whole ("1.000,5"): the field keeps the value of its last parsable
    /// prefix, which must not be written.
    /// </summary>
    private static bool IsMalformed(Control control) =>
        control is NumericUpDown { Text: { } text } && !string.IsNullOrWhiteSpace(text) && !NumberText.TryParse(text, out _);

    private static Control? FocusedField(TopLevel root)
    {
        if (root.FocusManager?.GetFocusedElement() is not Control focused) return null;
        return focused.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(GetIsEnabled);
    }

    private static BindingExpressionBase? Binding(Control control) =>
        BindingOperations.GetBindingExpressionBase(control, control is NumericUpDown ? NumericUpDown.ValueProperty : TextBox.TextProperty);
}
