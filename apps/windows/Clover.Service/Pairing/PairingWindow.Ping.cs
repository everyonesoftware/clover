using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView
    {
        private Button? pingAction;
        private Action? togglePing, startStopPing;
        private PeerPingPresentation? pingPresentation;
        private string? pingName;

        private void AttachPing(Grid layout)
        {
            C<Button>("PeerPingStart").Click += (_, _) => startStopPing?.Invoke();
            C<Button>("PeerPingClose").Click += (_, _) => DismissPeerPing();
            C<Canvas>("PeerPingPlotArea").SizeChanged += (_, _) =>
            {
                if (ReferenceEquals(root, layout)) DrawPingChart();
            };
        }

        public IPairingControl RoutePing(string name, Action toggle, Action startStop)
        {
            pingName = name;
            togglePing = toggle;
            startStopPing = startStop;
            var pulse = new ShapePath { Data = new PathGeometry(), StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
            ((PathGeometry)pulse.Data).Figures.Add(Figure(new Point(1, 9), new Point(5, 9), new Point(8, 4), new Point(11, 14), new Point(14, 9), new Point(19, 9)));
            var icon = new Microsoft.UI.Xaml.Controls.Viewbox { Width = 20, Height = 16,
                Child = new Canvas { Width = 20, Height = 16, Children = { pulse } } };
            var button = pingAction = new Button
            {
                Style = ServiceStyle("ServiceSecondaryButton"), Width = 36, Height = 36,
                MinWidth = 36, MinHeight = 36, Padding = new Thickness(0), Content = icon,
            };
            pulse.SetBinding(ShapePath.StrokeProperty, new Microsoft.UI.Xaml.Data.Binding { Source = button, Path = new PropertyPath("Foreground") });
            SetActionLabel(open: false);
            button.Click += (_, _) => toggle();
            Panel(PairingArea.Overview).Children.Add(button);
            return new ViewControl(button);
        }

        internal bool DismissPeerPing()
        {
            if (pingPresentation is null || togglePing is not { } toggle) return false;
            toggle();
            return true;
        }

        public void SetPeerPing(PeerPingPresentation? presentation, bool restoreFocus = false)
        {
            bool wasOpen = pingPresentation is not null;
            pingPresentation = presentation;
            C<Border>("PeerPingPanel").Visibility = presentation is null ? Visibility.Collapsed : Visibility.Visible;
            if (wasOpen != (presentation is not null)) SetActionLabel(open: presentation is not null);
            if (presentation is null)
            {
                if (restoreFocus) pingAction?.Focus(FocusState.Programmatic);
                return;
            }
            C<TextBlock>("PeerPingTitle").Text = $"Ping {pingName}";
            C<TextBlock>("PeerPingRoute").Text = presentation.RouteLabel;
            SetMetric("PeerPingLatest", "Latest round trip", presentation.Latest);
            SetMetric("PeerPingBest", "Best", presentation.Best);
            SetMetric("PeerPingAverage", "Average", presentation.Average);
            SetMetric("PeerPingUnanswered", "Unanswered", presentation.Unanswered);
            var chart = C<TextBlock>("PeerPingChartSummary");
            chart.Text = presentation.Samples.Count == 0 ? "No samples yet" : $"{presentation.Samples.Count} of 10 pings";
            AutomationProperties.SetName(chart, presentation.ChartSummary);
            C<TextBlock>("PeerPingStatus").Text = presentation.Status;
            var start = C<Button>("PeerPingStart");
            string command = presentation.Running || presentation.Stopping ? "Stop" : "Start";
            if (!Equals(start.Content, command) || !wasOpen)
            {
                start.Content = command;
                AutomationProperties.SetName(start, $"{command} pinging {pingName}");
            }
            start.IsEnabled = !presentation.Stopping;
            DrawPingChart();
            if (!wasOpen && start.IsEnabled)
            {
                var launcher = pingAction;
                start.DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(pingAction, launcher) && pingPresentation is not null && start.IsEnabled)
                        start.Focus(FocusState.Programmatic);
                });
            }
        }

        private void ResetPing()
        {
            SetPeerPing(null);
            pingAction = null;
            togglePing = startStopPing = null;
            pingName = null;
        }

        private void SetActionLabel(bool open)
        {
            if (pingAction is not { } button) return;
            string label = open ? $"Hide ping for {pingName}" : $"Ping {pingName}";
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetItemStatus(button, open ? "Expanded" : "Collapsed");
            ToolTipService.SetToolTip(button, label);
        }

        private void SetMetric(string name, string label, string value)
        {
            var text = C<TextBlock>(name);
            text.Text = value;
            AutomationProperties.SetName(text, $"{label}: {value}");
        }

        private void DrawPingChart()
        {
            if (pingPresentation is not { } state) return;
            var area = C<Canvas>("PeerPingPlotArea");
            const double inset = 3;
            double right = area.ActualWidth - inset, bottom = area.ActualHeight - inset;
            if (right <= inset || bottom <= inset) return;
            var grid = new PathGeometry();
            for (int i = 0; i < 4; i++)
            {
                var y = inset + i * (bottom - inset) / 3;
                grid.Figures.Add(Figure(new Point(inset, y), new Point(right, y)));
            }
            C<ShapePath>("PeerPingGridLines").Data = grid;
            double max = Math.Max(1, Math.Ceiling(state.Samples.Max(sample => sample?.TotalMilliseconds) * 1.15 ?? 0));
            C<TextBlock>("PeerPingScale").Text = $"{max:0} ms";
            var plot = new PathGeometry();
            Point? last = null;
            for (int i = 0; i < state.Samples.Count; i++)
            {
                if (state.Samples[i] is not { } reply) { last = null; continue; }
                var point = new Point(inset + i * (right - inset) / 9, bottom - reply.TotalMilliseconds / max * (bottom - inset));
                if (last is { } previous) plot.Figures.Add(Figure(previous, point));
                plot.Figures.Add(Figure(new Point(point.X - 0.7, point.Y), new Point(point.X + 0.7, point.Y)));
                last = point;
            }
            C<ShapePath>("PeerPingPlot").Data = plot;
        }

        private static PathFigure Figure(Point start, params Point[] points)
        {
            var figure = new PathFigure { StartPoint = start };
            foreach (var point in points) figure.Segments.Add(new LineSegment { Point = point });
            return figure;
        }
    }
}
