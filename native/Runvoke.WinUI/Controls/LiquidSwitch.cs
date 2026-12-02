using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.Numerics;

namespace Runvoke.WinUI.Controls;

/// <summary>
/// Switch whose knob moves like a drop of liquid: the leading edge reaches out first, the trailing edge
/// catches up, and the drop settles with a small overshoot. Used with <c>RunvokeSwitchStyle</c>, whose
/// template supplies the <c>Root</c>, <c>Knob</c> and <c>OnFill</c> parts.
/// </summary>
public sealed class LiquidSwitch : CheckBox
{
    private const double KnobSize = 18;
    private const double StretchedSize = 28;
    private const double Travel = 18;
    private const double TrailingSlip = 1;
    private const double TrackWidth = 44;
    private const double TrackHeight = 26;
    private const float TrackRadius = 13;

    private FrameworkElement? _knob;
    private UIElement? _onFill;
    private CompositeTransform? _knobTransform;
    private Storyboard? _storyboard;
    private bool _userToggle;

    /// <summary>When set, every switch snaps to its new state without animating.</summary>
    public static bool ReduceMotion { get; set; }

    public LiquidSwitch()
    {
        RegisterPropertyChangedCallback(IsCheckedProperty, (_, _) => Update(_userToggle && !ReduceMotion));
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _knob = GetTemplateChild("Knob") as FrameworkElement;
        _onFill = GetTemplateChild("OnFill") as UIElement;
        _knobTransform = _knob?.RenderTransform as CompositeTransform;
        if (GetTemplateChild("Root") is UIElement root)
        {
            // The liquid stretch must never paint outside the pill while the knob settles.
            var visual = ElementCompositionPreview.GetElementVisual(root);
            var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
            geometry.Size = new Vector2((float)TrackWidth, (float)TrackHeight);
            geometry.CornerRadius = new Vector2(TrackRadius);
            visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
        }
        Update(animate: false);
    }

    // Only a click or key press animates; values restored from settings appear in place.
    protected override void OnToggle()
    {
        _userToggle = true;
        try { base.OnToggle(); }
        finally { _userToggle = false; }
    }

    private void Update(bool animate)
    {
        if (_knob is null || _onFill is null || _knobTransform is null) return;
        var on = IsChecked == true;
        _storyboard?.Stop();
        _storyboard = null;
        // Base values hold the resting state, so the knob stays put once the storyboard ends.
        _knob.Width = KnobSize;
        _knobTransform.TranslateX = on ? Travel : 0;
        _knobTransform.ScaleY = 1;
        _onFill.Opacity = on ? 1 : 0;
        if (!animate) return;

        var from = on ? 0 : Travel;
        var to = on ? Travel : 0;
        // While stretched, the trailing edge has barely left its starting side.
        var stretchedX = on ? TrailingSlip : Travel + KnobSize - TrailingSlip - StretchedSize;
        var reach = TimeSpan.FromMilliseconds(120);
        var settle = TimeSpan.FromMilliseconds(380);
        var reachEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        var width = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        width.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = KnobSize });
        width.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = reach, Value = StretchedSize, EasingFunction = reachEase });
        width.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = settle, Value = KnobSize, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });

        var shift = new DoubleAnimationUsingKeyFrames();
        shift.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
        shift.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = reach, Value = stretchedX, EasingFunction = reachEase });
        // No overshoot on the settle: the leading edge must never leave the 44px track.
        shift.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = settle, Value = to, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        var squash = new DoubleAnimationUsingKeyFrames();
        squash.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 1 });
        squash.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = reach, Value = 0.86, EasingFunction = reachEase });
        squash.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(320), Value = 1.04, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        squash.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(480), Value = 1, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });

        var fill = new DoubleAnimation
        {
            From = on ? 0 : 1,
            To = on ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(280),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        var storyboard = new Storyboard();
        Add(storyboard, width, _knob, "Width");
        Add(storyboard, shift, _knobTransform, "TranslateX");
        Add(storyboard, squash, _knobTransform, "ScaleY");
        Add(storyboard, fill, _onFill, "Opacity");
        foreach (var timeline in storyboard.Children) timeline.FillBehavior = FillBehavior.Stop;
        _storyboard = storyboard;
        storyboard.Begin();
    }

    private static void Add(Storyboard storyboard, Timeline timeline, DependencyObject target, string property)
    {
        Storyboard.SetTarget(timeline, target);
        Storyboard.SetTargetProperty(timeline, property);
        storyboard.Children.Add(timeline);
    }
}
