using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Runvoke.WinUI.Controls;

/// <summary>Clips a naturally measured panel while its surrounding lines move with the reveal.</summary>
internal sealed class ChatReveal
{
    private static readonly UISettings SystemUi = new();
    private readonly Grid _viewport;
    private readonly Func<bool> _reduceMotion;
    private Storyboard? _transition;
    public bool Expanded { get; private set; }
    public event Action? Collapsed;

    public ChatReveal(Grid viewport, Func<bool> reduceMotion)
    {
        _viewport = viewport;
        _reduceMotion = reduceMotion;
        var clip = new RectangleGeometry();
        viewport.Clip = clip;
        viewport.SizeChanged += (_, args) =>
            clip.Rect = new Windows.Foundation.Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
        viewport.Unloaded += (_, _) => Settle();
        viewport.Visibility = Visibility.Collapsed;
        viewport.Opacity = 0;
    }

    public void SetExpanded(bool expanded, double width, bool animate = true)
    {
        Expanded = expanded;
        if (!animate || _reduceMotion() || !SystemUi.AnimationsEnabled || width <= 0)
        {
            Settle();
            return;
        }

        // Capture the visible frame before stopping to allow a mid-animation reversal.
        var height = _viewport.Visibility == Visibility.Collapsed ? 0 : _viewport.ActualHeight;
        var opacity = _viewport.Opacity;
        _transition?.Stop();
        _viewport.Height = height;
        _viewport.Visibility = Visibility.Visible;
        _viewport.IsHitTestVisible = expanded;
        var contents = (FrameworkElement)_viewport.Children[0];
        // Measure against the owning column, even while the clipped viewport is nearly closed.
        _viewport.Width = width;
        contents.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        var storyboard = new Storyboard();
        _transition = storyboard;
        Animate("Height", height, expanded ? contents.DesiredSize.Height : 0);
        Animate("Opacity", opacity, expanded ? 1 : 0);
        storyboard.Completed += (_, _) => { if (_transition == storyboard) Settle(); };
        storyboard.Begin();

        void Animate(string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from, To = to, EnableDependentAnimation = property == "Height",
                Duration = new Duration(TimeSpan.FromMilliseconds(expanded ? 210 : 170)),
                EasingFunction = new CubicEase { EasingMode = expanded ? EasingMode.EaseOut : EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(animation, _viewport);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
    }

    private void Settle()
    {
        _transition?.Stop();
        _transition = null;
        // Release the animated height for subsequent streaming updates and window resizes.
        _viewport.ClearValue(FrameworkElement.HeightProperty);
        _viewport.ClearValue(FrameworkElement.WidthProperty);
        _viewport.Visibility = Expanded ? Visibility.Visible : Visibility.Collapsed;
        _viewport.IsHitTestVisible = Expanded;
        _viewport.Opacity = Expanded ? 1 : 0;
        if (!Expanded) Collapsed?.Invoke();
    }
}
