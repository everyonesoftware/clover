using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView
    {
        private int localDetailsVersion;

        public void AddLocalDeviceRow() => peers!.AddDeviceRow("This Device", "\uE7F8", Environment.MachineName);

        public void ShowLocalDevice()
        {
            Label("This Device", PairingArea.Detail, PairingTextStyle.Heading);
            var host = C<StackPanel>("LocalDeviceDetails");
            int version = ++localDetailsVersion;
            C<TextBlock>("LocalComputerName").Text = Environment.MachineName;
            C<TextBlock>("LocalComputerModel").Text = "Reading PC model…";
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
            C<TextBlock>("LocalComputerModel").Text = info.Model ?? "PC model not reported by Windows";
            if (info.Storage is { } disk)
            {
                var meter = C<ProgressBar>("LocalStorageUsed");
                meter.Maximum = disk.TotalBytes;
                meter.Value = disk.TotalBytes - disk.FreeBytes;
                meter.Visibility = Visibility.Visible;
                C<TextBlock>("LocalStorageFree").Text = $"{FormatSize(disk.FreeBytes)} free";
                C<TextBlock>("LocalStorageTotal").Text = $"{FormatSize(disk.TotalBytes - disk.FreeBytes)} used · {FormatSize(disk.TotalBytes)} total ({disk.Name})";
            }
            else C<TextBlock>("LocalStorageFree").Text = LocalPcInventory.Unavailable;
            C<TextBlock>("LocalProcessor").Text = info.Processor ?? $"Processor: {LocalPcInventory.Unavailable}";
            C<TextBlock>("LocalMemory").Text = info.MemoryKiB is { } kib
                ? $"Installed RAM: {FormatSize(kib * 1024.0)}" : $"Installed RAM: {LocalPcInventory.Unavailable}";
            C<TextBlock>("LocalAddresses").Text = info.Addresses;
            C<TextBlock>("LocalWiFi").Text = info.WiFi;
            C<TextBlock>("LocalSensorList").Text = info.Sensors;
            C<TextBlock>("LocalSystemSpecs").Text = info.SystemSpecs;
        }

        private void ClearLocalDevice()
        {
            ++localDetailsVersion;
            C<StackPanel>("LocalDeviceDetails").Visibility = Visibility.Collapsed;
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
