using System.Drawing;
using Microsoft.UI.Dispatching;
using Windows.UI.ViewManagement;

namespace Runvoke.WinUI;

internal sealed partial class WindowDocking
{
    private const int TransitionMilliseconds = 180;
    private readonly UISettings _systemUi = new();
    private FrameTransition? _transition;

    private bool CanAnimate => !_main.ReduceWindowMotion && _systemUi.AnimationsEnabled;

    private void MoveTo(Rectangle target, bool animate, bool rememberFloating = false)
    {
        if (animate && _transition is { } running && running.Target == target) return;
        var start = GetFrame(_handle);
        if (animate && start != target && CanAnimate)
        {
            _transition = new FrameTransition(start, target, Stopwatch.GetTimestamp(), rememberFloating);
            if (!_frameTimer.IsRunning) _frameTimer.Start();
            return;
        }
        CompleteTransition(new FrameTransition(start, target, 0, rememberFloating));
    }

    private void AnimationTick(DispatcherQueueTimer sender, object args)
    {
        if (_transition is not { } transition) return;
        var progress = EaseProgress(transition.StartedAt);
        if (progress >= 1 || _main.ReduceWindowMotion)
        {
            CompleteTransition(transition);
            return;
        }
        var start = transition.Start;
        var target = transition.Target;
        Place(new Rectangle(
            Interpolate(start.X, target.X, progress),
            Interpolate(start.Y, target.Y, progress),
            Interpolate(start.Width, target.Width, progress),
            Interpolate(start.Height, target.Height, progress)));
    }

    private void CompleteTransition(FrameTransition transition)
    {
        Place(transition.Target);
        if (transition.RememberFloating) RememberFloatingFrame(GetFrame(_handle));
        CancelTransition();
    }

    private void CancelTransition()
    {
        _transition = null;
        _frameTimer.Stop();
    }

    private static double EaseProgress(long startedAt)
    {
        if (startedAt == 0) return 1;
        var remaining = 1 - Math.Min(1, Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds / TransitionMilliseconds);
        return 1 - remaining * remaining * remaining;
    }

    private static int Interpolate(int start, int end, double progress) =>
        start + (int)Math.Round((end - start) * progress);

    private readonly record struct FrameTransition(Rectangle Start, Rectangle Target, long StartedAt, bool RememberFloating);
}
