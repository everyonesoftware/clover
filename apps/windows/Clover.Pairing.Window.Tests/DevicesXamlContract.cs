using System.Xml.Linq;
using System.Text.RegularExpressions;

internal static class DevicesXamlContract
{
    internal static void Check()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Devices.xaml");
        if (!File.Exists(path)) throw new Exception("The Devices window must use embedded WinUI layout.");
        var root = XDocument.Load(path).Root!;
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        if (root.Name != ui + "Grid" || root.Attribute(x + "Class") is not null)
            throw new Exception("Devices must use a runtime-loadable native WinUI Grid.");
        if ((string?)root.Attribute("RequestedTheme") != "Dark" ||
            (string?)root.Attribute("Background") != "{ThemeResource TrayBackground}")
            throw new Exception("Devices must use the tray's dark surface instead of the Windows page background.");
        if (!root.Descendants(ui + "Border").Any(e => (string?)e.Attribute("Background") == "{ThemeResource TrayDivider}"))
            throw new Exception("The Devices split-pane divider must use the tray palette.");
        var names = root.Descendants().Where(e => e.Attribute(x + "Name") is not null)
            .ToDictionary(e => (string)e.Attribute(x + "Name")!, e => e.Name);
        var view = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PairingWindow.Appearance.cs"));
        if (!view.Contains("title.InactiveForegroundColor = title.ButtonInactiveForegroundColor = inactiveText;", StringComparison.Ordinal) ||
            !view.Contains("title.ResetToDefault();", StringComparison.Ordinal))
            throw new Exception("Devices captions must distinguish inactive windows and defer to Windows in high contrast.");
        var local = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PairingWindow.LocalDevice.cs"));
        var ping = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PairingWindow.Ping.cs"));
        foreach (var source in new[] { view, local, ping.Replace("C<ShapePath>", "C<Path>", StringComparison.Ordinal) })
            foreach (Match binding in Regex.Matches(source, "C<([A-Za-z]+)>\\(\"([A-Za-z]+)\"\\)"))
                RequireType(binding.Groups[2].Value, binding.Groups[1].Value);
        var heading = root.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "DevicesHeading");
        RequireType("PairActions", "Grid");
        if ((string?)heading.Attribute("Text") != "Devices" ||
            (string?)heading.Parent?.Element(ui + "Grid.ColumnDefinitions")?.Elements().Last().Attribute("Width") != "Auto")
            throw new Exception("Devices needs its own heading with a trailing slot for Add Device.");
        RequireType("LocalDeviceDetails", "StackPanel");
        RequireType("DeviceSummary", "Border");
        RequireType("PeerNetworkCard", "Border");
        XElement Named(string name) => root.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);
        RequireType("PairLearnedDevice", "Button");
        RequireType("LearnedLanStatus", "TextBlock");
        RequireType("LearnedIntroducer", "TextBlock");
        if (Named("PairLearnedDevice").Parent != Named("DeviceSummaryName").Parent ||
            Named("LearnedLanStatus").Parent != Named("LearnedIntroducer").Parent ||
            (string?)Named("LearnedIntroducer").Attribute("Grid.Column") != "1" ||
            (string?)Named("LearnedIntroducer").Attribute("HorizontalAlignment") != "Right" ||
            local.Contains("Not directly paired", StringComparison.Ordinal))
            throw new Exception("Learned details must put Pair beside the device name and provenance at the right of the LAN status.");
        if (names.Keys.Any(name => name.Contains("Mesh", StringComparison.Ordinal)))
            throw new Exception("Devices must not expose the retired separate mesh page or command.");
        RequireType("SettingsButton", "Button");
        var overview = Named("DeviceSummary");
        var network = Named("PeerNetworkCard");
        RequireType("PeerPingPanel", "Border");
        RequireType("PeerPingRoute", "TextBlock");
        if (!Named("PeerPingRoute").Ancestors().Contains(Named("PeerPingPanel")) ||
            !ping.Contains("C<TextBlock>(\"PeerPingRoute\").Text = presentation.RouteLabel;", StringComparison.Ordinal))
            throw new Exception("The exact pinned LAN address belongs inside the Ping panel.");
        if (Named("PeerPingPanel").Parent != Named("RouteEvidenceRows").Parent ||
            !Named("PeerPingPanel").ElementsBeforeSelf().Contains(Named("RouteEvidenceRows")) ||
            (string?)Named("PeerPingPanel").Attribute("Visibility") != "Collapsed" ||
            Named("PeerPingPanel").Descendants(ui + "ComboBox").Any())
            throw new Exception("Ping belongs under the saved route rows, collapsed by default, with no VPN selector.");
        if ((string?)Named("OverviewCommands").Attribute("Orientation") != "Horizontal" ||
            Named("PeerPingPanel").Descendants().Any(element => element.Attribute("AutomationProperties.LiveSetting") is not null))
            throw new Exception("Ping and Retry need one action row, and samples must not use a live announcement region.");
        RequireType("DeviceSnapshotStatus", "TextBlock");
        RequireType("OverviewCommands", "StackPanel");
        var hardware = Named("LocalDeviceDetails");
        foreach (var field in new[] { "LocalQuickSpecs", "LocalSensors", "LocalSystem" })
            if (!Named(field).Ancestors().Contains(hardware)) throw new Exception("The local and remote views must reuse the hardware cards.");
        if ((string?)Named("DeviceSnapshotStatus").Attribute("AutomationProperties.LiveSetting") != "Polite" ||
            !Named("DeviceSnapshotStatus").Ancestors().Contains(overview) || !Named("LocalAddresses").Ancestors().Contains(Named("LocalNetworkCard")))
            throw new Exception("The remote snapshot status must be announced; addresses belong only to the local network card.");
        if (overview.Parent != Named("LocalDeviceDetails").Parent || overview.Parent != network.Parent ||
            !Named("Details").Ancestors().Contains(network) || !Named("DetailCommands").Ancestors().Contains(network))
            throw new Exception("The shared summary, local readings and peer network card must be separate, with route controls inside the peer card.");
        RequireType("DetailScroll", "ScrollViewer");
        var detailScroll = Named("DetailScroll");
        if (overview.Parent?.Parent != detailScroll || (string?)overview.Parent.Attribute("Margin") != "0,0,20,0")
            throw new Exception("Reserve a trailing scrollbar gutter inside the shared device details viewport.");
        RequireType("LocalStorageUsed", "ProgressBar");
        RequireType("LocalSensors", "Expander");
        RequireType("LocalSystem", "Expander");
        if (names.ContainsKey("DevicesCommands"))
            throw new Exception("The retired Devices footer must not reserve a row for pairing commands.");
        RequireType("WorkflowBack", "ContentControl");
        var back = root.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "WorkflowBack");
        var title = root.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "WorkflowTitle");
        if (back.Parent != title.Parent || (string?)title.Attribute("Grid.Column") != "1" ||
            back.Attribute("Grid.Column") is not null || names.ContainsKey("AddPeerColumns"))
            throw new Exception("Back belongs to the left of the title; the old two-column discovery layout must not remain.");
        foreach (var name in new[] { "DeviceStatus", "DetailActions", "Details", "DetailCommands", "WorkflowBody", "WorkflowCommands" })
            RequireType(name, "StackPanel");
        if (!view.Contains("new MenuFlyout()", StringComparison.Ordinal) ||
            !view.Contains("button.Flyout = flyout", StringComparison.Ordinal) ||
            !view.Contains("DefaultButton = ContentDialogButton.Close", StringComparison.Ordinal) ||
            !view.Contains("confirming.ShowAsync() == ContentDialogResult.Primary", StringComparison.Ordinal))
            throw new Exception("Delete must use native overflow and require Primary, with Cancel as the default.");

        var promptStart = view.IndexOf("public async Task<bool> ConfirmPeerAsync", StringComparison.Ordinal);
        var promptEnd = view.IndexOf("public IPairingText Label(", StringComparison.Ordinal);
        if (promptStart < 0 || promptEnd <= promptStart) throw new Exception("Missing native peer confirmation.");
        var prompt = view[promptStart..promptEnd];
        foreach (var required in new[] { "new ContentDialog", "challenge.PeerName", "challenge.Code",
                     "DefaultButton = ContentDialogButton.Close", "confirming.ShowAsync() == ContentDialogResult.Primary",
                     "ReferenceEquals(dialog, confirming)", "confirming.Hide()" })
            if (!prompt.Contains(required, StringComparison.Ordinal)) throw new Exception("Missing peer confirmation guard: " + required);

        void RequireType(string name, string type)
        {
            if (!names.TryGetValue(name, out var actual) || actual != ui + type)
                throw new Exception($"Expected native {type} for {name}.");
        }
    }
}
