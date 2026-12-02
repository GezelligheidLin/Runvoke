using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Runvoke.WinUI.Models;
using Anim = Microsoft.UI.Xaml.Media.Animation;

namespace Runvoke.WinUI;

public sealed partial class MainWindow
{
    private static readonly (double, double, double, double) Decelerate = (0.2, 0, 0, 1);
    private static readonly (double, double, double, double) Standard = (0.4, 0, 0.2, 1);
    private static readonly (double, double, double, double) Accelerate = (0.4, 0, 1, 1);

    private readonly Dictionary<DependencyObject, Anim.Storyboard> _sidebarStoryboards = [];
    private readonly List<DependencyObject> _heldCollapseRows = [];
    private readonly Dictionary<FrameworkElement, SidebarRow> _rowOwners = [];
    private HashSet<string>? _pendingExpandProjects;
    private bool _sidebarToggling;

    private bool SidebarMotion => !_settings.ReduceMotion;

    private static Anim.DoubleAnimationUsingKeyFrames Tween(DependencyObject target, string property,
        double from, double to, double milliseconds, (double X1, double Y1, double X2, double Y2) spline, double delay = 0)
    {
        var animation = new Anim.DoubleAnimationUsingKeyFrames { EnableDependentAnimation = property == "Height" };
        animation.KeyFrames.Add(new Anim.DiscreteDoubleKeyFrame { KeyTime = Anim.KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
        if (delay > 0)
            animation.KeyFrames.Add(new Anim.DiscreteDoubleKeyFrame { KeyTime = Anim.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay)), Value = from });
        animation.KeyFrames.Add(new Anim.SplineDoubleKeyFrame
        {
            KeyTime = Anim.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + milliseconds)),
            Value = to,
            KeySpline = new Anim.KeySpline
            {
                ControlPoint1 = new Windows.Foundation.Point(spline.X1, spline.Y1),
                ControlPoint2 = new Windows.Foundation.Point(spline.X2, spline.Y2),
            },
        });
        Anim.Storyboard.SetTarget(animation, target);
        Anim.Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

    // FillBehavior.Stop lets the final value come from the binding or local value, so recycled containers never inherit a held animation.
    private void PlaySidebar(DependencyObject key, Anim.Storyboard storyboard, bool hold = false)
    {
        StopSidebar(key);
        storyboard.FillBehavior = hold ? Anim.FillBehavior.HoldEnd : Anim.FillBehavior.Stop;
        _sidebarStoryboards[key] = storyboard;
        if (!hold)
            storyboard.Completed += (_, _) =>
            {
                if (_sidebarStoryboards.TryGetValue(key, out var current) && ReferenceEquals(current, storyboard))
                    _sidebarStoryboards.Remove(key);
            };
        storyboard.Begin();
    }

    private void StopSidebar(DependencyObject? key)
    {
        if (key is not null && _sidebarStoryboards.Remove(key, out var storyboard)) storyboard.Stop();
    }

    private void StopAllSidebarMotion()
    {
        foreach (var storyboard in _sidebarStoryboards.Values) storyboard.Stop();
        _sidebarStoryboards.Clear();
        _heldCollapseRows.Clear();
    }

    private sealed record RowParts(FrameworkElement Anim, FrameworkElement Body, CompositeTransform BodyTransform,
        Border Fill, Border Line, ScaleTransform LineScale, FrameworkElement Chevron, RotateTransform ChevronRotate, Border Hover);

    private static RowParts? PartsOf(DependencyObject? container)
    {
        if (container is not ListViewItem { ContentTemplateRoot: FrameworkElement root }) return null;
        return root.FindName("ProjectRowAnim") is FrameworkElement anim &&
            root.FindName("ProjectRowBody") is FrameworkElement { RenderTransform: CompositeTransform bodyTransform } body &&
            root.FindName("SelectFill") is Border fill &&
            root.FindName("SelectLine") is Border { RenderTransform: ScaleTransform lineScale } line &&
            root.FindName("GroupChevron") is FrameworkElement { RenderTransform: RotateTransform chevronRotate } chevron &&
            root.FindName("HoverFill") is Border hover
            ? new RowParts(anim, body, bodyTransform, fill, line, lineScale, chevron, chevronRotate, hover)
            : null;
    }

    private RowParts? PartsOf(SidebarRow row) => PartsOf(ProjectListView.ContainerFromItem(row));

    private void ResetRowParts(RowParts parts, SidebarRow? row)
    {
        StopSidebar(parts.Anim);
        StopSidebar(parts.Body);
        StopSidebar(parts.Fill);
        StopSidebar(parts.Chevron);
        StopSidebar(parts.Hover);
        parts.Hover.Opacity = 0;
        _heldCollapseRows.Remove(parts.Anim);
        parts.Anim.Height = double.NaN;
        parts.Body.Opacity = 1;
        parts.BodyTransform.TranslateY = 0;
        parts.BodyTransform.ScaleX = parts.BodyTransform.ScaleY = 1;
        parts.LineScale.ScaleY = 1;
        parts.ChevronRotate.Angle = row is { IsHeader: true, Collapsed: true } ? -90 : 0;
    }

    private void ProjectListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem container)
        {
            var draggingSelf = _dragActive && ReferenceEquals(container, _dragContainer);
            if (container.RenderTransform is TranslateTransform shift)
            {
                StopSidebar(shift);
                _heldCollapseRows.Remove(shift);
                shift.Y = 0;
            }
            // The drag ghost lives on the item container template, so clear it for every reused container.
            if (!draggingSelf)
            {
                if (FindTemplateElement(container, "GhostLayer") is { } ghost) ghost.Opacity = 0;
                if (FindTemplateElement(container, "Presenter") is { } presenter) presenter.Opacity = 1;
            }
        }
        if (PartsOf(args.ItemContainer) is not { } parts) return;
        var row = args.InRecycleQueue ? null : args.Item as SidebarRow;
        ResetRowParts(parts, row);
        if (row is null) _rowOwners.Remove(parts.Anim);
        else _rowOwners[parts.Anim] = row;
        if (row is not { ExpandOrder: >= 0 } || row.IsHeader) return;
        row.ExpandOrder = -1;
        if (!SidebarMotion) return;
        // Only independent properties (opacity / render transform) are animated, so the motion runs on the
        // composition thread; the rows below are slid by ShiftRowsBelowExpanded in the same frame.
        parts.Body.Opacity = 0;
        parts.BodyTransform.TranslateY = -6;
        StartRowExpand(parts, row);
    }

    private const double SidebarMoveDuration = 200;

    private void StartRowExpand(RowParts parts, SidebarRow row)
    {
        void Begin()
        {
            if (!_rowOwners.TryGetValue(parts.Anim, out var owner) || !ReferenceEquals(owner, row)) return;
            var storyboard = new Anim.Storyboard();
            storyboard.Children.Add(Tween(parts.Body, "Opacity", 0, 1, 180, Decelerate));
            storyboard.Children.Add(Tween(parts.BodyTransform, "TranslateY", -6, 0, SidebarMoveDuration, Decelerate));
            parts.Body.Opacity = 1;
            parts.BodyTransform.TranslateY = 0;
            PlaySidebar(parts.Body, storyboard);
        }
        if (parts.Body.IsLoaded) { Begin(); return; }
        RoutedEventHandler? loaded = null;
        loaded = (_, _) =>
        {
            parts.Body.Loaded -= loaded;
            Begin();
        };
        parts.Body.Loaded += loaded;
    }


    // Snapshot where every realized row is drawn before an expand mutates the list.
    private Dictionary<SidebarRow, double>? CaptureRowPositions(IReadOnlyList<SidebarRow> rows)
    {
        if (!SidebarMotion || !rows.Any(row => row.ExpandOrder >= 0) || ProjectListView.ItemsPanelRoot is not UIElement panel)
            return null;
        var positions = new Dictionary<SidebarRow, double>();
        foreach (var row in SidebarRows)
            if (ProjectListView.ContainerFromItem(row) is ListViewItem { IsLoaded: true } container)
                positions[row] = container.TransformToVisual(panel).TransformPoint(default).Y;
        return positions;
    }

    // FLIP: lay out synchronously right after the insert, then draw every surviving row back at its old spot
    // and slide it to the new one, in the same frame and alongside the new rows fading in. Works whatever the
    // row heights are, and never relies on the list's own reposition transition (which animates recycled
    // containers in from stale positions and leaves ghost rows).
    private void SlideRowsToNewPositions(Dictionary<SidebarRow, double> before, UIElement? relativeTo = null)
    {
        if ((relativeTo ?? ProjectListView.ItemsPanelRoot) is not UIElement panel) return;
        // While dragging, a row can only have been displaced by rows changing place inside the list, never
        // by more than the viewport; anything larger is the panel re-basing itself and must not be animated.
        var limit = relativeTo is null ? double.MaxValue : Math.Max(120, ProjectListView.ActualHeight);
        foreach (var (row, oldY) in before)
        {
            if (ProjectListView.ContainerFromItem(row) is not ListViewItem container) continue;
            if (container.RenderTransform is not TranslateTransform translate)
                container.RenderTransform = translate = new TranslateTransform();
            StopSidebar(translate);
            translate.Y = 0;
            var delta = oldY - container.TransformToVisual(panel).TransformPoint(default).Y;
            if (Math.Abs(delta) < 0.5 || Math.Abs(delta) > limit) continue;
            var storyboard = new Anim.Storyboard();
            storyboard.Children.Add(Tween(translate, "Y", delta, 0, SidebarMoveDuration, Decelerate));
            PlaySidebar(translate, storyboard);
        }
    }

    private void ApplySidebarTransitions()
    {
        Controls.LiquidSwitch.ReduceMotion = _settings.ReduceMotion;
        // Row motion is driven by hand; the built-in transitions stay off for good.
        ProjectListView.ItemContainerTransitions ??= new Anim.TransitionCollection();
        ProjectListView.ItemContainerTransitions.Clear();
        ProjectListView.ItemsPanelRoot?.ChildrenTransitions?.Clear();
    }

    // Fade the collapsing rows and slide everything below up at the same time, all on the composition thread.
    // When the rows are then removed, the held transforms are released in the same tick, so nothing jumps.
    private async Task CollapseRowsAsync(Func<SidebarRow, bool> match)
    {
        if (!SidebarMotion) return;
        var targets = new List<RowParts>();
        var shifts = new List<(ListViewItem Container, double Offset)>();
        var collapsedAbove = 0.0;
        foreach (var row in SidebarRows)
        {
            if (ProjectListView.ContainerFromItem(row) is not ListViewItem { IsLoaded: true } container) continue;
            if (!row.IsHeader && match(row) && PartsOf(container) is { } parts && container.ActualHeight > 0)
            {
                targets.Add(parts);
                collapsedAbove += container.ActualHeight;
            }
            else if (collapsedAbove > 0) shifts.Add((container, collapsedAbove));
        }
        if (targets.Count == 0) return;
        const double duration = 200;
        var completion = new TaskCompletionSource();
        var pending = targets.Count + shifts.Count;
        void Done() { if (--pending == 0) completion.TrySetResult(); }
        foreach (var parts in targets)
        {
            StopSidebar(parts.Body);
            var storyboard = new Anim.Storyboard();
            storyboard.Children.Add(Tween(parts.Body, "Opacity", 1, 0, 110, Accelerate));
            storyboard.Children.Add(Tween(parts.BodyTransform, "TranslateY", 0, -6, 140, Accelerate));
            storyboard.Completed += (_, _) => Done();
            _heldCollapseRows.Add(parts.Anim);
            PlaySidebar(parts.Anim, storyboard, hold: true);
        }
        foreach (var (container, offset) in shifts)
        {
            if (container.RenderTransform is not TranslateTransform translate)
                container.RenderTransform = translate = new TranslateTransform();
            var storyboard = new Anim.Storyboard();
            storyboard.Children.Add(Tween(translate, "Y", 0, -offset, duration, Standard));
            storyboard.Completed += (_, _) => Done();
            _heldCollapseRows.Add(translate);
            PlaySidebar(translate, storyboard, hold: true);
        }
        await completion.Task;
    }

    // Must run right after the data refresh, in the same UI tick: removed rows are detached and the shifted rows
    // have moved up in layout by exactly their held offset, so releasing everything causes no visible snap.
    private void ReleaseCollapsedRows()
    {
        foreach (var key in _heldCollapseRows.ToArray()) StopSidebar(key);
        _heldCollapseRows.Clear();
    }

    private void QueueExpand(IEnumerable<string> projectIds) => _pendingExpandProjects = projectIds.ToHashSet();

    // ---- Row hover, drawn inside the item template ----
    private static Border? HoverOf(object sender) =>
        (sender as FrameworkElement)?.FindName("HoverFill") as Border;

    private void SetRowHover(Border hover, bool on)
    {
        var to = on ? 1.0 : 0.0;
        StopSidebar(hover);
        if (!SidebarMotion || Math.Abs(hover.Opacity - to) < 0.01) { hover.Opacity = to; return; }
        var storyboard = new Anim.Storyboard();
        storyboard.Children.Add(Tween(hover, "Opacity", hover.Opacity, to, on ? 120 : 160, Decelerate));
        hover.Opacity = to;
        PlaySidebar(hover, storyboard);
    }

    private void ProjectRow_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        // Rows sliding under a still pointer during expand/collapse must not light up.
        if (_sidebarToggling || HoverOf(sender) is not { } hover) return;
        SetRowHover(hover, true);
    }

    private void ProjectRow_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (HoverOf(sender) is { } hover) SetRowHover(hover, false);
    }

    // Moving rows never receive PointerExited, so drop every hover before the list changes shape.
    private void ClearRowHovers()
    {
        foreach (var row in SidebarRows)
            if (!row.IsHeader && PartsOf(row) is { } parts)
            {
                StopSidebar(parts.Hover);
                parts.Hover.Opacity = 0;
            }
    }

    // ---- Scroll anchoring for collapse ----
    // Collapsing near the bottom shrinks the extent, so the ScrollViewer would clamp its offset and drop the
    // clicked header down the screen. A temporary footer spacer keeps the offset valid; it then only ever
    // shrinks (as the user scrolls up or content grows), so nothing jumps.
    private Border? _sidebarSpacer;
    private ScrollViewer? _sidebarScroll;

    private ScrollViewer? SidebarScroll => _sidebarScroll ??= FindDescendant<ScrollViewer>(ProjectListView);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private Border EnsureSidebarSpacer()
    {
        if (_sidebarSpacer is not null) return _sidebarSpacer;
        _sidebarSpacer = new Border { Height = 0, IsHitTestVisible = false };
        ProjectListView.Footer = _sidebarSpacer;
        if (SidebarScroll is { } scroll) scroll.ViewChanged += (_, _) => TrimSidebarSpacer();
        return _sidebarSpacer;
    }

    // Call right before the collapsed rows are removed: over-pad, the trim after layout settles the exact size.
    private void PadSidebarBeforeCollapse()
    {
        if (SidebarScroll is not { } scroll) return;
        var spacer = EnsureSidebarSpacer();
        spacer.Height += scroll.ExtentHeight;
    }

    private void TrimSidebarSpacer()
    {
        if (_sidebarSpacer is not { Height: > 0 } spacer || SidebarScroll is not { } scroll) return;
        var content = scroll.ExtentHeight - spacer.Height;
        var needed = Math.Max(0, scroll.VerticalOffset + scroll.ViewportHeight - content);
        if (needed < spacer.Height - 0.5) spacer.Height = needed < 0.5 ? 0 : needed;
    }

    private void SettleSidebarSpacer()
    {
        if (_sidebarSpacer is not { Height: > 0 }) return;
        ProjectListView.UpdateLayout();
        TrimSidebarSpacer();
    }

    private void ClearExpandFlagsSoon()
    {
        _ = Task.Delay(600).ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var row in SidebarRows) row.ExpandOrder = -1;
        }));
    }

    private void RotateChevron(SidebarRow header, bool collapsed)
    {
        if (PartsOf(header) is not { } parts) return;
        var from = parts.ChevronRotate.Angle;
        var to = collapsed ? -90 : 0;
        parts.ChevronRotate.Angle = to;
        if (!SidebarMotion || from == to) return;
        var storyboard = new Anim.Storyboard();
        storyboard.Children.Add(Tween(parts.ChevronRotate, "Angle", from, to, 220, Decelerate));
        PlaySidebar(parts.Chevron, storyboard);
    }

    private void SyncGroupChevrons()
    {
        foreach (var row in SidebarRows)
            if (row.IsHeader && PartsOf(row) is { } parts && !_sidebarStoryboards.ContainsKey(parts.Chevron))
                parts.ChevronRotate.Angle = row.Collapsed ? -90 : 0;
    }

    private void AnimateRowSelection(SidebarRow row)
    {
        if (!SidebarMotion || PartsOf(row) is not { } parts) return;
        var storyboard = new Anim.Storyboard();
        if (row.IsSelected)
        {
            storyboard.Children.Add(Tween(parts.Fill, "Opacity", 0, 1, 200, Decelerate));
            storyboard.Children.Add(Tween(parts.Line, "Opacity", 0, 1, 160, Decelerate));
            storyboard.Children.Add(Tween(parts.LineScale, "ScaleY", 0.3, 1, 280, Decelerate));
        }
        else
        {
            storyboard.Children.Add(Tween(parts.Fill, "Opacity", 1, 0, 180, Standard));
            storyboard.Children.Add(Tween(parts.Line, "Opacity", 1, 0, 140, Standard));
        }
        PlaySidebar(parts.Fill, storyboard);
    }

    private void SettleDroppedRow(string projectId)
    {
        if (!SidebarMotion) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            var row = SidebarRows.FirstOrDefault(item => item.Project?.Id == projectId);
            if (row is null || PartsOf(row) is not { } parts) return;
            var storyboard = new Anim.Storyboard();
            storyboard.Children.Add(Tween(parts.BodyTransform, "ScaleX", 0.96, 1, 320, Decelerate));
            storyboard.Children.Add(Tween(parts.BodyTransform, "ScaleY", 0.96, 1, 320, Decelerate));
            storyboard.Children.Add(Tween(parts.Body, "Opacity", 0.55, 1, 260, Decelerate));
            PlaySidebar(parts.Body, storyboard);
        });
    }
}
