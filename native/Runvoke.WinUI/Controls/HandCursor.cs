using System.Reflection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Runvoke.WinUI.Controls;

/// <summary>WinUI keeps the arrow over buttons; the Vue client showed a hand cursor on every action.</summary>
public static class HandCursor
{
    private static readonly PropertyInfo? ProtectedCursorProperty = typeof(UIElement)
        .GetProperty("ProtectedCursor", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly InputCursor Hand = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    private static readonly InputCursor Arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private static readonly InputCursor ResizeHorizontal = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

    /// <summary>Splitter hot zones show the horizontal resize cursor.</summary>
    public static void SetResizeCursor(UIElement element) => ProtectedCursorProperty?.SetValue(element, ResizeHorizontal);

    /// <summary>Set while a custom drag owns the pointer; skips the per-move ancestor walk.</summary>
    public static bool IsDragging { get; set; }

    public static void Attach(FrameworkElement root)
    {
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        if (root.IsLoaded) Apply(root);
        else root.Loaded += (_, _) => Apply(root);
    }

    public static void Apply(DependencyObject? root)
    {
        if (root is null or ScrollBar) return;
        if (root is ButtonBase or ListViewItem or MenuFlyoutItem && IsClickable(root)) SetHand(root);
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++) Apply(VisualTreeHelper.GetChild(root, i));
    }

    private static void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (IsDragging || args.OriginalSource is not DependencyObject source) return;
        DependencyObject? candidate = null;
        for (DependencyObject? element = source; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ScrollBar) return;
            if (candidate is null && element is ButtonBase or ListViewItem or MenuFlyoutItem) candidate = element;
        }
        if (candidate is not null && IsClickable(candidate)) SetHand(candidate);
    }

    private static bool IsClickable(DependencyObject element) =>
        element is not Control { IsEnabled: false } &&
        (element is not ListViewItem item
         || ItemsControl.ItemsControlFromItemContainer(item) is not ListView list
         || list.SelectionMode != ListViewSelectionMode.None);

    private static void SetHand(DependencyObject element)
    {
        if (ProtectedCursorProperty is null) return;
        if (ProtectedCursorProperty.GetValue(element) is not null) return;
        ProtectedCursorProperty.SetValue(element, Hand);
        if (element is Control control) control.IsEnabledChanged += EnabledChanged;
    }

    private static void EnabledChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var control = (Control)sender;
        ProtectedCursorProperty?.SetValue(control, IsClickable(control) ? Hand : Arrow);
    }
}
