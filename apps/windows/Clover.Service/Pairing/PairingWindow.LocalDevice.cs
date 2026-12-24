using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView
    {
        private int localDetailsVersion;
        private RoutedEventHandler? pairLearnedClick;

        public void AddLocalDeviceRow() => peers!.AddDeviceRow("This Device", "\uE7F8", Environment.MachineName);

        private void ShowDeviceSummary(string name, string info, bool local)
        {
            C<TextBlock>("DeviceSummaryName").Text = name;
            C<TextBlock>("DeviceSummaryInfo").Text = info;
            C<Viewbox>("LocalDeviceArt").Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            C<FontIcon>("PairedDeviceArt").Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            C<Border>("DeviceSummary").Visibility = Visibility.Visible;
        }

        public void ShowPairedDevice(string name, string hardwareNotice)
        {
            ShowDeviceSummary(name, "", local: false);
            SetPairedHardware(hardwareNotice, null);
            C<StackPanel>("OverviewCommands").Visibility = Visibility.Visible;
            C<Border>("PeerNetworkCard").Visibility = Visibility.Visible;
        }

        public void ShowLearnedDevice(PairedLanDevice device, Action? pair)
        {
            ShowDeviceSummary(device.Name, "", local: false);
            C<TextBlock>("DeviceSummaryInfo").Visibility = Visibility.Collapsed;
            C<TextBlock>("LearnedLanStatus").Text = device.Status;
            var introducer = C<TextBlock>("LearnedIntroducer");
            introducer.Text = device.IntroducedBy is { } name ? $"Introduced by {name}" : "";
            introducer.Visibility = device.IntroducedBy is null ? Visibility.Collapsed : Visibility.Visible;
            C<Grid>("LearnedStatusRow").Visibility = Visibility.Visible;
            var button = C<Button>("PairLearnedDevice");
            if (pairLearnedClick is not null) button.Click -= pairLearnedClick;
            pairLearnedClick = pair is null ? null : (_, _) => pair();
            if (pairLearnedClick is not null) button.Click += pairLearnedClick;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"Pair with {device.Name}");
            button.IsEnabled = pair is not null;
            button.Visibility = Visibility.Visible;
        }

        public void SetPairedHardware(string notice, DeviceHardware? hardware)
        {
            var status = C<TextBlock>("DeviceSnapshotStatus");
            status.Visibility = Visibility.Visible;
            status.Text = notice;
            C<TextBlock>("DeviceSummaryInfo").Visibility = hardware is null ? Visibility.Collapsed : Visibility.Visible;
            C<Border>("LocalNetworkCard").Visibility = Visibility.Collapsed;
            C<TextBlock>("LocalInventoryNote").Visibility = Visibility.Collapsed;
            C<StackPanel>("LocalDeviceDetails").Visibility = hardware is null ? Visibility.Collapsed : Visibility.Visible;
            RenderHardware(hardware, null);
        }

        public void SetConnectionRoutes(IReadOnlyList<RouteRow> rows, string? notice)
        {
            var host = C<StackPanel>("RouteEvidenceRows");
            var focused = host.XamlRoot is { } current ? FocusManager.GetFocusedElement(current) as Button : null;
            string? focusName = focused?.Tag as string;
            Button? restore = null;
            host.Children.Clear();
            foreach (var row in rows)
            {
                if (row.Address is null)
                {
                    host.Children.Add(new TextBlock { Text = row.Status, Style = ServiceStyle("AddDeviceStatus"), TextWrapping = TextWrapping.Wrap });
                    continue;
                }
                var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var endpoint = new StackPanel { Spacing = 2 };
                endpoint.Children.Add(new TextBlock { Text = row.Address, Style = ServiceStyle("ServiceLabel"),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                endpoint.Children.Add(new TextBlock { Text = row.Source, Style = ServiceStyle("AddDeviceStatus"), TextWrapping = TextWrapping.Wrap });
                grid.Children.Add(endpoint);
                var evidence = new TextBlock { Text = row.Status, TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right,
                    Style = ServiceStyle(row.Evidence == RouteEvidence.Verified ? "ServiceLabel" : "AddDeviceStatus") };
                Grid.SetColumn(evidence, 1);
                grid.Children.Add(evidence);
                if (row.Edit is { } edit && row.Remove is { } remove)
                {
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                    AddAction($"Edit {row.Address}", Symbol.Edit, edit);
                    AddAction($"Remove {row.Address}", Symbol.Delete, remove);
                    Grid.SetColumn(actions, 2);
                    grid.Children.Add(actions);

                    void AddAction(string label, Symbol icon, Action action)
                    {
                        var button = IpAction(label, icon, action);
                        button.Tag = label;
                        if (focusName == label) restore = button;
                        actions.Children.Add(button);
                    }
                }
                host.Children.Add(grid);
            }
            restore?.Focus(FocusState.Keyboard);
            var status = C<TextBlock>("RouteEvidenceNotice");
            status.Text = notice ?? "";
            status.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
        }

        public void ShowLocalDevice()
        {
            Label("This Device", PairingArea.Detail, PairingTextStyle.Heading);
            var host = C<StackPanel>("LocalDeviceDetails");
            int version = ++localDetailsVersion;
            ShowDeviceSummary(Environment.MachineName, "Reading PC model…", local: true);
            C<TextBlock>("DeviceSummaryInfo").Visibility = Visibility.Visible;
            C<Border>("LocalNetworkCard").Visibility = Visibility.Visible;
            C<TextBlock>("LocalInventoryNote").Visibility = Visibility.Visible;
            C<TextBlock>("LocalStorageFree").Text = "Reading system volume…";
            C<TextBlock>("LocalStorageTotal").Text = "";
            C<ProgressBar>("LocalStorageUsed").Visibility = Visibility.Collapsed;
            C<TextBlock>("LocalProcessor").Text = "Reading processor…";
            C<TextBlock>("LocalMemory").Text = "";
            C<TextBlock>("LocalAddresses").Text = "Reading local IP addresses…";
            C<TextBlock>("LocalWiFi").Text = "";
            C<TextBlock>("LocalSensorList").Text = "Checking available sensors…";
            C<TextBlock>("LocalSystemSpecs").Text = "Reading Windows information…";
            host.Visibility = Visibility.Visible;
            _ = ReadLocalDeviceAsync(version);
        }

        private async Task ReadLocalDeviceAsync(int version)
        {
            // Capture the UI context; retired views must never overwrite the active pane.
            var info = await Task.Run(LocalPcInventory.Read);
            if (root is null || version != localDetailsVersion) return;
            RenderHardware(info.Hardware, info.VolumeLabel);
            C<TextBlock>("LocalAddresses").Text = info.Addresses;
            C<TextBlock>("LocalWiFi").Text = info.WiFi;
        }

        private void RenderHardware(DeviceHardware? info, string? volumeLabel)
        {
            const string unavailable = LocalPcInventory.Unavailable;
            C<TextBlock>("DeviceSummaryInfo").Text = info is null ? "" : info.Model ?? "Model not reported";
            var meter = C<ProgressBar>("LocalStorageUsed");
            meter.Visibility = Visibility.Collapsed;
            meter.Value = 0;
            C<TextBlock>("LocalStorageFree").Text = info is null ? "" : unavailable;
            C<TextBlock>("LocalStorageTotal").Text = "";
            if (info is { StorageTotal: > 0 })
            {
                var used = info.StorageTotal - info.StorageFree;
                meter.Maximum = info.StorageTotal;
                meter.Value = used;
                meter.Visibility = Visibility.Visible;
                C<TextBlock>("LocalStorageFree").Text = $"{FormatSize(info.StorageFree)} free";
                C<TextBlock>("LocalStorageTotal").Text = $"{FormatSize(used)} used · {FormatSize(info.StorageTotal)} total" +
                    (volumeLabel is null ? "" : $" ({volumeLabel})");
            }
            C<TextBlock>("LocalProcessor").Text = info is null ? "" : info.Processor ?? $"Processor: {unavailable}";
            C<TextBlock>("LocalMemory").Text = info is null ? "" : info.Ram > 0 ? $"RAM: {FormatSize(info.Ram)}" : $"RAM: {unavailable}";
            C<TextBlock>("LocalSensorList").Text = info is null ? "" : info.Sensors switch
            {
                null => unavailable, { Count: 0 } => "No sensors reported", _ => string.Join("\n", info.Sensors)
            };
            C<TextBlock>("LocalSystemSpecs").Text = info is null ? "" : $"Operating system: {info.Os ?? unavailable}\n" +
                $"System architecture: {info.Architecture ?? unavailable}\n" +
                $"Logical processors: {(info.LogicalProcessors == 0 ? unavailable : info.LogicalProcessors.ToString())}";
        }

        private void ClearLocalDevice()
        {
            ++localDetailsVersion;
            var pair = C<Button>("PairLearnedDevice");
            if (pairLearnedClick is not null) pair.Click -= pairLearnedClick;
            pairLearnedClick = null;
            pair.Visibility = Visibility.Collapsed;
            C<Grid>("LearnedStatusRow").Visibility = Visibility.Collapsed;
            C<Border>("DeviceSummary").Visibility = Visibility.Collapsed;
            C<Border>("PeerNetworkCard").Visibility = Visibility.Collapsed;
            C<StackPanel>("LocalDeviceDetails").Visibility = Visibility.Collapsed;
            C<StackPanel>("OverviewCommands").Visibility = Visibility.Collapsed;
            SetConnectionRoutes([], null);
            var status = C<TextBlock>("DeviceSnapshotStatus");
            status.Visibility = Visibility.Collapsed;
            status.Text = "";
            RenderHardware(null, null);
            C<Expander>("LocalSensors").IsExpanded = false;
            C<Expander>("LocalSystem").IsExpanded = false;
        }

        private void ArrangeLocalDevice(double width)
        {
            var grid = C<Grid>("LocalQuickSpecs");
            var hardware = C<Border>("LocalHardwareCard");
            bool sideBySide = width >= 420;
            if (Grid.GetColumn(hardware) == (sideBySide ? 1 : 0)) return;
            ArrangePair(grid, hardware, sideBySide, 10);
            hardware.Margin = sideBySide ? new Thickness(0) : new Thickness(0, 10, 0, 0);
            ArrangePair(C<Grid>("LocalNetworkReadings"), C<TextBlock>("LocalWiFi"), sideBySide, 16);

            static void ArrangePair(Grid pair, FrameworkElement second, bool horizontal, double gap)
            {
                pair.ColumnSpacing = horizontal ? gap : 0;
                pair.ColumnDefinitions[1].Width = horizontal ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                Grid.SetColumn(second, horizontal ? 1 : 0);
                Grid.SetRow(second, horizontal ? 0 : 1);
            }
        }

        private static string FormatSize(double bytes) => bytes >= 1_073_741_824
            ? $"{bytes / 1_073_741_824:0.#} GiB" : $"{bytes / 1_048_576:0.#} MiB";
    }
}
