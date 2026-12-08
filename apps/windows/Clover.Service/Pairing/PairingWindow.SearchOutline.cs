using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed class SearchOutline
    {
        private const double StrokeWidth = 2;
        private const double Radius = 7;
        // XAML dash lengths are measured in stroke widths, not DIPs.
        private const double Lap = (4 * (40 - StrokeWidth - 2 * Radius) + 2 * Math.PI * Radius) / StrokeWidth;
        private const double BrightFraction = 0.24;
        private readonly Rectangle track;
        private readonly Rectangle segment;
        private readonly Storyboard loop;
        private bool animating;

        internal SearchOutline(Grid icon, Style style)
        {
            track = CreateOutline(style);
            segment = CreateOutline(style);
            segment.StrokeDashArray = new DoubleCollection { Lap * BrightFraction, Lap * (1 - BrightFraction) };
            segment.StrokeDashCap = PenLineCap.Round;
            icon.Children.Add(track);
            icon.Children.Add(segment);

            var offset = new DoubleAnimation
            {
                From = 0, To = -Lap, EnableDependentAnimation = true,
                Duration = new Duration(TimeSpan.FromSeconds(1.5)), RepeatBehavior = RepeatBehavior.Forever
            };
            Storyboard.SetTarget(offset, segment);
            Storyboard.SetTargetProperty(offset, "StrokeDashOffset");
            loop = new Storyboard();
            loop.Children.Add(offset);
        }

        internal bool Searching { get; private set; }

        internal void SetSearching(bool searching, bool allowMotion)
        {
            bool animate = searching && allowMotion;
            if (searching == Searching && animate == animating) return;
            if (animating) loop.Stop();
            Searching = searching;
            animating = animate;
            track.Opacity = animate ? 0.24 : 1;
            track.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            segment.Visibility = animate ? Visibility.Visible : Visibility.Collapsed;
            if (animate) loop.Begin();
        }

        private static Rectangle CreateOutline(Style style)
        {
            var outline = new Rectangle
            {
                Style = style, StrokeThickness = StrokeWidth, RadiusX = Radius, RadiusY = Radius,
                Visibility = Visibility.Collapsed, IsHitTestVisible = false
            };
            AutomationProperties.SetAccessibilityView(outline, AccessibilityView.Raw);
            return outline;
        }
    }
}
