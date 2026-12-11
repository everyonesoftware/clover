using System.Text.RegularExpressions;
using System.Xml.Linq;

static class SettingsSourceTests
{
    public static void Run()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "ServiceSource");
        string xaml = File.ReadAllText(Path.Combine(directory, "Devices.xaml"));
        var shell = XDocument.Parse(xaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var controls = shell.Descendants().Where(e => e.Attribute(x + "Name") is not null)
            .ToDictionary(e => e.Attribute(x + "Name")!.Value, e => e.Name.LocalName);
        foreach (string file in new[] { "PairingWindow.cs", "CloverUpdateSettings.cs" })
        {
            string code = File.ReadAllText(Path.Combine(directory, file + ".txt"));
            var casts = Regex.Matches(code, "\\(([A-Za-z]+)\\)root.FindName\\(\"([^\"]+)\"\\)");
            FeedTests.Require(casts.Count > 0, "Production Settings wiring exists in " + file);
            foreach (Match match in casts) FeedTests.Require(controls.GetValueOrDefault(match.Groups[2].Value) == match.Groups[1].Value, "Real shell typed lookup: " + match.Value);
        }
        FeedTests.Require(!xaml.Contains("x:Class") && !xaml.Contains("x:Bind") && !xaml.Contains("Click="), "Runtime shell remains independent of generated XAML code");
        foreach (string name in new[] { "WhatsNew", "CommitDetails" })
            FeedTests.Require(shell.Descendants().Single(e => e.Attribute(x + "Name")?.Value == name).Attribute("IsExpanded")?.Value == "False", "Native disclosure initially collapsed: " + name);
        XElement Named(string name) => shell.Descendants().Single(e => e.Attribute(x + "Name")?.Value == name);
        var viewport = Named("SettingsSection");
        FeedTests.Require(!viewport.Descendants().Any(e => e.Name.LocalName == "ToggleSwitch" ||
                e.Attribute(x + "Name")?.Value.StartsWith("BackgroundHardware", StringComparison.Ordinal) == true ||
                e.Attributes().Any(a => a.Value.Contains("hardware details", StringComparison.OrdinalIgnoreCase))),
            "Settings has no retired hardware-sharing controls or help text");
        FeedTests.Require(Named("BackToDevices").Ancestors().Contains(viewport) && Named("ApplicationBuild").Ancestors().Contains(viewport),
            "Settings still contains navigation back to Devices and build information");
        FeedTests.Require(viewport.Attribute("HorizontalScrollBarVisibility")?.Value == "Disabled" &&
            viewport.Attribute("HorizontalScrollMode")?.Value == "Disabled" && viewport.Attribute("HorizontalContentAlignment")?.Value == "Stretch",
            "Settings is vertically scrollable without shifting the card's horizontal origin");
        var host = Named("UpdatesHost");
        FeedTests.Require(host.Ancestors().Contains(viewport) && host.Attribute("IsTabStop")?.Value == "False" &&
            host.Attribute("HorizontalContentAlignment")?.Value == "Stretch" && !host.HasElements && Named("WhatsNew").Parent == Named("ChangelogStagingHost"),
            "The shared Updates host and independent disclosure staging are present in Devices Settings");
        Console.WriteLine($"PASS actual Devices XAML parses; {controls.Count} unique control names, typed Settings lookups and collapsed disclosures");
    }
}
