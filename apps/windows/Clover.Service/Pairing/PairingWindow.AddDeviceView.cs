using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.ViewManagement;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView
    {
        private readonly Dictionary<PairingArea, StackPanel> addDeviceActions = [];
        private readonly Dictionary<PeerCandidate, (Border Row, Button? Request, Flyout Info)> addDevicePeers = [];
        private Flyout? addDeviceInfo;
        private readonly Dictionary<PairingArea, SearchOutline> searchOutlines = [];
        private UISettings? searchMotionSettings;

        public IPairingControl AddDeviceBack(Action action)
        {
            var back = IconButton("Back to devices", "\uE72B");
            back.Width = 44;
            back.Click += (_, _) => action();
            var host = C<ContentControl>("WorkflowBack");
            host.Content = back;
            host.Visibility = Visibility.Visible;
            return new ViewControl(back);
        }

        public IPairingText AddDeviceCard(PairingArea area, string title, string status, Func<string>? details,
            Func<string>? diagnostics)
        {
            var header = Columns(GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto);
            var glyph = new Border { Style = ServiceStyle("AddDeviceGlyph"), Child = area == PairingArea.Tailscale
                ? TailscaleGlyph() : Icon(area == PairingArea.QrCode ? "\uED14" : "\uE839") };
            var icon = new Grid { VerticalAlignment = VerticalAlignment.Top };
            icon.Children.Add(glyph);
            if (area is PairingArea.LocalNetwork or PairingArea.Tailscale)
            {
                searchOutlines.Add(area, new SearchOutline(icon, ServiceStyle("AddDeviceSearchOutline")));
                if (searchMotionSettings is null)
                {
                    searchMotionSettings = new UISettings();
                    searchMotionSettings.AnimationsEnabledChanged += OnSearchMotionChanged;
                }
            }
            header.Children.Add(icon);
            var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var heading = new TextBlock { Text = title, Style = ServiceStyle("ServiceLabel"), FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
            labels.Children.Add(heading);
            var subtitle = new TextBlock { Style = ServiceStyle("AddDeviceStatus"), TextWrapping = TextWrapping.Wrap };
            if (area is PairingArea.LocalNetwork or PairingArea.Manual or PairingArea.Tailscale) AutomationProperties.SetLiveSetting(subtitle, AutomationLiveSetting.Polite);
            labels.Children.Add(subtitle);
            Grid.SetColumn(labels, 1);
            header.Children.Add(labels);
            if (details is not null)
            {
                var (info, _) = InfoButton($"{title} search details", $"More info about {title} discovery", details, diagnostics);
                Grid.SetColumn(info, 2);
                header.Children.Add(info);
            }
            var actions = new StackPanel { Spacing = 6 };
            // Windows' standard Add Device width fits both QR actions; the stack leaves all text readable at narrower widths.
            if (area == PairingArea.QrCode) actions.Orientation = Orientation.Horizontal;
            addDeviceActions.Add(area, actions);
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(header);
            panel.Children.Add(actions);
            C<StackPanel>("WorkflowBody").Children.Add(new Border { Style = ServiceStyle("AddDeviceCard"), Child = panel });
            return new ViewText(subtitle, status);
        }

        public void SetAddDevicePeers(PairingArea area, IReadOnlyList<PeerCandidate> candidates, bool canRequest, Action<PeerCandidate> request)
        {
            var rows = addDeviceActions[area];
            var active = candidates.ToHashSet();
            bool restoreFocus = false;
            foreach (var peer in addDevicePeers.Keys.Where(candidate => !active.Contains(candidate) &&
                (candidate.Mode == PairingMode.Tailscale ? PairingArea.Tailscale :
                    candidate.ManualBinding is null ? PairingArea.LocalNetwork : PairingArea.Manual) == area).ToArray())
            {
                var (row, button, info) = addDevicePeers[peer];
                restoreFocus |= (button is not null && button.FocusState != FocusState.Unfocused) || ReferenceEquals(addDeviceInfo, info) ||
                    row.Child is Grid grid && grid.Children.OfType<Button>().Any(b => b.FocusState != FocusState.Unfocused);
                if (ReferenceEquals(addDeviceInfo, info)) info.Hide();
                rows.Children.Remove(row);
                addDevicePeers.Remove(peer);
            }

            foreach (var candidate in candidates)
            {
                if (!addDevicePeers.TryGetValue(candidate, out var item))
                {
                    var line = Columns(GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto);
                    line.Children.Add(Icon("\uE7F4")); // Device form factor is unknown.
                    var name = new TextBlock { Text = candidate.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center, Style = ServiceStyle("ServiceLabel") };
                    Grid.SetColumn(name, 1);
                    line.Children.Add(name);
                    var method = PairingLanMdns.Describe(candidate.Methods);
                    var (info, flyout) = InfoButton(candidate.Name, $"More info about {candidate.Name}", () =>
                        (method.Length == 0 ? "" : $"Discovered via: {method}\n") + $"Device IPv4: {candidate.Address}\nIdentity: Not yet verified");
                    Grid.SetColumn(info, 2);
                    line.Children.Add(info);
                    Button? pair = null;
                    if (candidate.AcceptsIncomingPairing == false)
                    {
                        var guidance = new TextBlock { Text = "Start pairing on this device", TextWrapping = TextWrapping.Wrap,
                            MaxWidth = 130, VerticalAlignment = VerticalAlignment.Center, Style = ServiceStyle("AddDeviceStatus") };
                        Grid.SetColumn(guidance, 3);
                        line.Children.Add(guidance);
                    }
                    else
                    {
                        pair = new Button { Content = "Request pairing", Style = ServiceStyle("ServicePrimaryButton"),
                            MinHeight = 38, VerticalAlignment = VerticalAlignment.Center };
                        AutomationProperties.SetName(pair, $"Request pairing with {candidate.Name}");
                        pair.Click += (_, _) => request(candidate);
                        Grid.SetColumn(pair, 3);
                        line.Children.Add(pair);
                    }
                    var row = new Border { Style = ServiceStyle("AddDevicePeer"), Child = line };
                    item = (row, pair, flyout);
                    rows.Children.Add(row);
                    addDevicePeers.Add(candidate, item);
                }
                if (item.Request is { } requestButton) requestButton.IsEnabled = canRequest;
            }
            if (restoreFocus && C<ContentControl>("WorkflowBack").Content is Button back)
                back.Focus(FocusState.Programmatic);
        }

        private (Button, Flyout) InfoButton(string title, string accessibleName, Func<string> details,
            Func<string>? diagnostics = null)
        {
            var info = IconButton(accessibleName, "\uE946");
            info.VerticalAlignment = VerticalAlignment.Top;
            var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var content = new StackPanel { MaxWidth = 330, Spacing = 8 };
            content.Children.Add(heading);
            content.Children.Add(new ScrollViewer { MaxHeight = 250, HorizontalScrollMode = ScrollMode.Disabled, Content = text });
            var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight, Content = content };
            flyout.Opening += (_, _) => { addDeviceInfo = flyout; text.Text = details(); };
            if (diagnostics is not null)
            {
                var copy = new Button { Content = "Copy diagnostics" };
                var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
                copy.Click += (_, _) =>
                {
                    bool copied;
                    try
                    {
                        var data = new DataPackage();
                        data.SetText(diagnostics());
                        copied = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions
                        {
                            IsAllowedInHistory = false,
                            IsRoamable = false
                        });
                    }
                    catch (System.Runtime.InteropServices.COMException) { copied = false; }
                    feedback.Text = copied ? "Diagnostics copied." : "Couldn’t copy diagnostics. Try again.";
                    if (FrameworkElementAutomationPeer.FromElement(feedback) is AutomationPeer peer)
                        peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
                };
                flyout.Opening += (_, _) => feedback.Text = "";
                content.Children.Add(copy);
                content.Children.Add(feedback);
            }
            flyout.Closed += (_, _) => { if (ReferenceEquals(addDeviceInfo, flyout)) addDeviceInfo = null; };
            info.Flyout = flyout;
            return (info, flyout);
        }

        public void SetAddDeviceSearching(bool searching, PairingArea area = PairingArea.LocalNetwork)
        {
            if (searchOutlines.TryGetValue(area, out var outline))
                outline.SetSearching(searching, searching && searchMotionSettings?.AnimationsEnabled == true);
        }

        private void OnSearchMotionChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args)
        {
            root?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(searchMotionSettings, sender)) return;
                bool animate = sender.AnimationsEnabled;
                foreach (var outline in searchOutlines.Values)
                    outline.SetSearching(outline.Searching, animate);
            });
        }

        private void ClearAddDevice()
        {
            addDeviceInfo?.Hide();
            addDeviceInfo = null;
            if (searchMotionSettings is { } settings)
            {
                searchMotionSettings = null;
                settings.AnimationsEnabledChanged -= OnSearchMotionChanged;
            }
            foreach (var outline in searchOutlines.Values) outline.SetSearching(false, false);
            searchOutlines.Clear();
            addDevicePeers.Clear();
            addDeviceActions.Clear();
            var back = C<ContentControl>("WorkflowBack");
            back.Content = null;
            back.Visibility = Visibility.Collapsed;
        }

        private static void DecorateQrAction(Button button, string text)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(Icon(text == "Show QR code" ? "\uED14" : "\uE8A7"));
            content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            button.Content = content;
            button.MinHeight = 40;
            AutomationProperties.SetName(button, text);
        }

        private static Grid Columns(params GridLength[] widths)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            foreach (var width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            return grid;
        }

        private static FrameworkElement TailscaleGlyph()
        {
            var mark = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            for (int index = 0; index < 3; index++)
            {
                mark.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
                mark.RowDefinitions.Add(new RowDefinition { Height = new GridLength(7) });
            }
            for (int row = 0; row < 3; row++)
            for (int column = 0; column < 3; column++)
            {
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Style = ServiceStyle(row == 1 || row == 2 && column == 1
                    ? "AddDeviceTailDotOn" : "AddDeviceTailDotOff") };
                Grid.SetRow(dot, row);
                Grid.SetColumn(dot, column);
                mark.Children.Add(dot);
            }
            AutomationProperties.SetAccessibilityView(mark, AccessibilityView.Raw);
            return mark;
        }
    }
}
