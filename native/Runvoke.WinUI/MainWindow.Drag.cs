using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Runvoke.WinUI.Controls;
using Runvoke.WinUI.Models;
using Windows.Foundation;

namespace Runvoke.WinUI;

public sealed partial class MainWindow
{
    private const double DragStartThreshold = 4;
    private const double DragScrollZone = 26;
    private const double DragScrollStep = 14;

    private ListViewItem? _dragContainer;
    private SidebarRow? _dragRow;
    private Border? _dragPreview;
    private TranslateTransform? _dragPreviewShift;
    private Point _dragPreviewHome;
    private ScrollViewer? _dragScrollViewer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragScrollTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragExpandTimer;
    private ProjectGroup? _dragPendingExpandGroup;
    private Point _dragPointer;
    private Point _dragOrigin;
    private Point _dragGrab;
    private bool _dragArmed;
    private bool _dragActive;
    // Slots stay in panel coordinates throughout a drag, including while the viewport scrolls.
    private readonly List<(ListViewItem Item, Rect Slot, bool CanInsertAfter)> _dragSlots = [];
    private int _dragSource = -1;
    private int _dragTarget = -1;
    private bool _savingDragOrder;

    private void AttachProjectDrag()
    {
        ProjectListView.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ProjectList_PointerPressed), true);
        ProjectListView.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(ProjectList_PointerMoved), true);
        ProjectListView.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ProjectList_PointerReleased), true);
        ProjectListView.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(ProjectList_PointerCanceled), true);
        ProjectListView.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ProjectList_PointerCaptureLost), true);
    }

    private void ProjectList_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_dragActive || _savingDragOrder || _projectSearch.Trim().Length > 0 || _sidebarToggling) return;
        var point = args.GetCurrentPoint(DragLayer);
        if (!point.Properties.IsLeftButtonPressed) return;
        var container = FindAncestor<ListViewItem>(args.OriginalSource as DependencyObject);
        if (container is null || container.Content is not SidebarRow { Project: not null } row) return;
        if (FindAncestor<Microsoft.UI.Xaml.Controls.Primitives.ButtonBase>(args.OriginalSource as DependencyObject) is not null) return;
        _dragContainer = container;
        _dragRow = row;
        _dragOrigin = point.Position;
        _dragPointer = point.Position;
        _dragArmed = true;
    }

    private void ProjectList_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_dragArmed && !_dragActive) return;
        var position = args.GetCurrentPoint(DragLayer).Position;
        _dragPointer = position;
        if (!_dragActive)
        {
            var dx = position.X - _dragOrigin.X;
            var dy = position.Y - _dragOrigin.Y;
            if (dx * dx + dy * dy < DragStartThreshold * DragStartThreshold) return;
            if (!args.GetCurrentPoint(ProjectListView).Properties.IsLeftButtonPressed)
            {
                ClearDragCandidate();
                return;
            }
            _dragArmed = false;
            ProjectListView.CapturePointer(args.Pointer);
            StartProjectDrag();
            return;
        }
        UpdateProjectDrag();
    }

    private void StartProjectDrag()
    {
        if (_dragContainer is null || _dragRow is null || !SidebarRows.Contains(_dragRow)) return;
        _dragActive = true;
        HandCursor.IsDragging = true;
        StopAllSidebarMotion();
        var container = _dragContainer;
        var bounds = container.TransformToVisual(DragLayer).TransformBounds(
            new Rect(0, 0, container.ActualWidth, container.ActualHeight));
        _dragGrab = new Point(_dragOrigin.X - bounds.X, _dragOrigin.Y - bounds.Y);

        if (!CacheDragSlots())
        {
            EndDragVisuals();
            return;
        }
        SetRowGhost(container, true);

        var shift = new TranslateTransform();
        var preview = new Border
        {
            Width = container.ActualWidth,
            Height = container.ActualHeight,
            Background = ThemedBrush("RunvokeSurfaceBrush"),
            BorderBrush = ThemedBrush("RunvokeLineStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Opacity = 0.97,
            Child = new ContentPresenter { Content = _dragRow, ContentTemplate = ProjectListView.ItemTemplate },
            Shadow = new ThemeShadow(),
            Translation = new System.Numerics.Vector3(0, 0, 16),
            RenderTransform = shift,
        };
        Canvas.SetLeft(preview, bounds.X);
        Canvas.SetTop(preview, bounds.Y);
        Canvas.SetZIndex(preview, 2);
        DragLayer.Children.Add(preview);
        _dragPreview = preview;
        _dragPreviewShift = shift;
        _dragPreviewHome = new Point(bounds.X, bounds.Y);

        if (_dragScrollViewer is null && SidebarScroll is { } scroll)
        {
            _dragScrollViewer = scroll;
            // Re-target only once the new offset has really been applied; ChangeView is asynchronous.
            scroll.ViewChanged += (_, _) => { if (_dragActive) UpdateDragTarget(); };
        }
        _dragScrollTimer ??= DispatcherQueue.CreateTimer();
        _dragScrollTimer.Interval = TimeSpan.FromMilliseconds(50);
        _dragScrollTimer.Tick -= DragScrollTick;
        _dragScrollTimer.Tick += DragScrollTick;
        _dragScrollTimer.Start();

        UpdateProjectDrag();
    }

    private void UpdateProjectDrag()
    {
        if (!_dragActive || _dragPreview is null) return;
        // Move the card with a render transform so following the pointer never triggers layout.
        var left = Math.Clamp(_dragPointer.X - _dragGrab.X, 4, Math.Max(4, DragLayer.ActualWidth - _dragPreview.Width - 4));
        var top = Math.Clamp(_dragPointer.Y - _dragGrab.Y, 0, Math.Max(0, DragLayer.ActualHeight - _dragPreview.Height));
        if (_dragPreviewShift is not null)
        {
            _dragPreviewShift.X = left - _dragPreviewHome.X;
            _dragPreviewShift.Y = top - _dragPreviewHome.Y;
        }
        UpdateDragTarget();
    }

    private bool CacheDragSlots()
    {
        _dragSlots.Clear();
        _dragSource = _dragTarget = SidebarRows.IndexOf(_dragRow!);
        if (_dragSource < 0) return false;
        // The sidebar uses a non-virtualized StackPanel. Capture its mixed-height slots once.
        var canInsert = true;
        for (var i = 0; i < SidebarRows.Count; i++)
        {
            if (ProjectListView.ContainerFromIndex(i) is not ListViewItem item) return false;
            if (SidebarRows[i].IsHeader) canInsert = !SidebarRows[i].Collapsed;
            _dragSlots.Add((item, Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(item), canInsert));
        }
        return true;
    }

    private (int Index, Rect Bounds) PreviewSlotAt(int position)
    {
        var index = position;
        if (position == _dragTarget) index = _dragSource;
        else if (position >= _dragSource && position < _dragTarget) index++;
        else if (position > _dragTarget && position <= _dragSource) index--;
        var slot = _dragSlots[index].Slot;
        slot.Y += DragOffset(index, _dragTarget);
        return (index, slot);
    }

    private double DragOffset(int index, int target)
    {
        var source = _dragSlots[_dragSource].Slot;
        if (index == _dragSource)
        {
            var destination = _dragSlots[target].Slot;
            return (target > index ? destination.Bottom - source.Height : destination.Top) - source.Top;
        }
        if (index > _dragSource && index <= target) return -source.Height;
        if (index < _dragSource && index >= target) return source.Height;
        return 0;
    }

    private void UpdateDragTarget()
    {
        if (!_dragActive || _dragSlots.Count == 0 || _dragPreview is null || ProjectListView.ItemsPanelRoot is not { } panel) return;
        var bounds = ProjectListView.TransformToVisual(DragLayer).TransformBounds(
            new Rect(0, 0, ProjectListView.ActualWidth, ProjectListView.ActualHeight));
        if (_dragPointer.X < bounds.X - 40 || _dragPointer.X > bounds.Right + 40)
        {
            CancelDragExpand();
            return;
        }
        var point = new Point(_dragPointer.X, Math.Clamp(_dragPointer.Y, bounds.Top, bounds.Bottom));
        var y = DragLayer.TransformToVisual(panel).TransformPoint(point).Y;
        var low = 0;
        var high = _dragSlots.Count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            var (_, slot) = PreviewSlotAt(mid);
            if (y < slot.Y + slot.Height / 2) high = mid;
            else low = mid + 1;
        }
        // The pointer can be in either half of a collapsed header.
        for (var i = Math.Max(0, low - 1); i <= Math.Min(low, _dragSlots.Count - 1); i++)
        {
            var (index, slot) = PreviewSlotAt(i);
            if (SidebarRows[index] is { Collapsed: true, Group: { } group } && y >= slot.Top && y <= slot.Bottom)
            {
                ScheduleDragExpand(group);
                return;
            }
        }
        CancelDragExpand();
        // Keep projects below the first group header and out of hidden groups.
        var target = low > _dragTarget ? low - 1 : low;
        if (target == _dragTarget) return;
        var gap = target > _dragSource ? target + 1 : target;
        if (gap == 0 ? SidebarRows[0].IsHeader : !_dragSlots[gap - 1].CanInsertAfter) return;
        PreviewDragTarget(target);
    }

    private void ScheduleDragExpand(ProjectGroup group)
    {
        if (_dragPendingExpandGroup?.Id == group.Id) return;
        CancelDragExpand();
        _dragPendingExpandGroup = group;
        _dragExpandTimer ??= DispatcherQueue.CreateTimer();
        _dragExpandTimer.Interval = TimeSpan.FromMilliseconds(500);
        _dragExpandTimer.IsRepeating = false;
        _dragExpandTimer.Tick -= DragExpandTick;
        _dragExpandTimer.Tick += DragExpandTick;
        _dragExpandTimer.Start();
    }

    private void CancelDragExpand()
    {
        _dragPendingExpandGroup = null;
        _dragExpandTimer?.Stop();
    }

    private async void DragExpandTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        var group = _dragPendingExpandGroup;
        _dragPendingExpandGroup = null;
        if (!_dragActive || group is null || _dragRow is null) return;
        var headerRow = SidebarRows.FirstOrDefault(row => row.IsHeader && row.Group?.Id == group.Id);
        if (headerRow is not { Collapsed: true }) return;

        ResetDragOffsets();
        QueueExpand(Projects.Where(project => project.GroupId == group.Id).Select(project => project.Id));
        group.Collapsed = false;
        RefreshVisibleProjects();
        ReleaseCollapsedRows();
        ClearExpandFlagsSoon();
        ProjectListView.UpdateLayout();
        if (CacheDragSlots())
        {
            _dragContainer = _dragSlots[_dragSource].Item;
            SetRowGhost(_dragContainer, true);
            var gap = SidebarRows.IndexOf(headerRow) + 1;
            PreviewDragTarget(gap > _dragSource ? gap - 1 : gap);
        }
        else EndDragVisuals();
        _suppressWorkspaceReload = true;
        try { await _core.SaveGroupAsync(group); }
        catch (Exception error) { await ShowErrorAsync("保存分组状态失败", error); }
        finally { _suppressWorkspaceReload = false; }
    }

    private void PreviewDragTarget(int target)
    {
        if (target == _dragTarget) return;
        // Only rows crossed since the last pointer position need a new destination.
        for (var i = Math.Min(target, _dragTarget); i <= Math.Max(target, _dragTarget); i++)
        {
            if (i == _dragSource) continue;
            var offset = DragOffset(i, target);
            if (offset != DragOffset(i, _dragTarget)) SetDragOffset(i, offset, SidebarMotion);
        }
        SetDragOffset(_dragSource, DragOffset(_dragSource, target), false);
        _dragTarget = target;
    }

    private void SetDragOffset(int index, double offset, bool animate)
    {
        var item = _dragSlots[index].Item;
        if (item.RenderTransform is not TranslateTransform shift)
            item.RenderTransform = shift = new TranslateTransform();
        var from = shift.Y;
        StopSidebar(shift);
        shift.Y = offset;
        if (!animate || Math.Abs(from - offset) < 0.5) return;
        var slide = new Storyboard();
        slide.Children.Add(Tween(shift, "Y", from, offset, 160, Decelerate));
        PlaySidebar(shift, slide);
    }

    private void ResetDragOffsets()
    {
        foreach (var (item, _, _) in _dragSlots)
        {
            if (item.RenderTransform is not TranslateTransform shift) continue;
            StopSidebar(shift);
            shift.Y = 0;
        }
        _dragSlots.Clear();
        _dragSource = _dragTarget = -1;
    }

    private async void ProjectList_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_dragActive)
        {
            ClearDragCandidate();
            return;
        }
        var released = args.GetCurrentPoint(DragLayer).Position;
        if (released != _dragPointer)
        {
            _dragPointer = released;
            UpdateDragTarget();
        }
        var row = _dragRow;
        var source = _dragSource;
        var target = _dragTarget;
        EndDragVisuals();
        if (source == target || row?.Project is not { } project) return;
        _savingDragOrder = true;
        try
        {
            SidebarRows.Move(source, target);
            _projectOrderBeforeDrag = Projects.ToList();
            await PersistSidebarOrderAsync(project.Id, dropped: true);
        }
        finally { _savingDragOrder = false; }
    }

    private void ProjectList_PointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        if (_dragActive) EndDragVisuals();
        else ClearDragCandidate();
    }

    private void ProjectList_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, ProjectListView)) return;
        if (_dragActive) EndDragVisuals();
        else ClearDragCandidate();
    }

    private void ClearDragCandidate()
    {
        _dragArmed = false;
        _dragContainer = null;
        _dragRow = null;
    }

    private void EndDragVisuals()
    {
        _dragActive = false;
        _dragArmed = false;
        HandCursor.IsDragging = false;
        CancelDragExpand();
        ResetDragOffsets();
        _dragScrollTimer?.Stop();
        if (_dragContainer is not null) SetRowGhost(_dragContainer, false);
        if (_dragPreview is not null) DragLayer.Children.Remove(_dragPreview);
        _dragPreview = null;
        _dragPreviewShift = null;
        _dragContainer = null;
        _dragRow = null;
    }

    private void DragScrollTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_dragActive || _dragScrollViewer is null)
        {
            sender.Stop();
            return;
        }
        var bounds = ProjectListView.TransformToVisual(DragLayer).TransformBounds(
            new Rect(0, 0, ProjectListView.ActualWidth, ProjectListView.ActualHeight));
        var delta = _dragPointer.Y < bounds.Y + DragScrollZone ? -DragScrollStep
            : _dragPointer.Y > bounds.Bottom - DragScrollZone ? DragScrollStep
            : 0;
        if (delta == 0) return;
        var offset = Math.Clamp(_dragScrollViewer.VerticalOffset + delta, 0, _dragScrollViewer.ScrollableHeight);
        // At either end there is nothing left to scroll; asking anyway only makes the view twitch.
        if (Math.Abs(offset - _dragScrollViewer.VerticalOffset) < 0.5) return;
        _dragScrollViewer.ChangeView(null, offset, null, true);
    }

    private void SetRowGhost(ListViewItem container, bool ghost)
    {
        if (FindTemplateElement(container, "GhostLayer") is { } layer) layer.Opacity = ghost ? 1 : 0;
        if (FindTemplateElement(container, "Presenter") is { } presenter) presenter.Opacity = ghost ? 0.24 : 1;
        if (ghost && FindTemplateElement(container, "HoverFill") is { } hover) hover.Opacity = 0;
    }

    private Brush ThemedBrush(string key)
    {
        var theme = DropRoot.ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        return (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme])[key];
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}
