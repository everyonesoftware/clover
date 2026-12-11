using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Clover.Service;

public sealed partial class ServiceApplication : Application, IXamlMetadataProvider
{
    private readonly Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider metadata = new();

    private readonly Action<Exception> startupFailed;
    private readonly Action initializeTray;
    private ResourceDictionary normalTheme = null!;

    internal static Color NormalBrushColor(string key) =>
        ((SolidColorBrush)((ServiceApplication)Current).normalTheme[key]).Color;

    private ServiceApplication(Action initializeTray, Action<Exception> startupFailed)
    {
        this.initializeTray = initializeTray;
        this.startupFailed = startupFailed;
    }

    internal static int Run(NativeTrayWindow tray) => Run(tray.Initialize);

    internal static int Run(Action initializeTray)
    {
        Exception? failure = null;
        TrayWin32.SetThreadDpiAwarenessContext((nint)(-4)); // per-monitor v2, before creating either window
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new ServiceApplication(initializeTray, error => failure = error);
        });
        if (failure is not null) throw new InvalidOperationException("Couldn't start the Clover Service tray.", failure);
        return 0;
    }

    public IXamlType GetXamlType(Type type) => metadata.GetXamlType(type);
    public IXamlType GetXamlType(string name) => metadata.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => metadata.GetXmlnsDefinitions();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Resources.MergedDictionaries.Add(new XamlControlsResources());
            using var theme = typeof(ServiceApplication).Assembly.GetManifestResourceStream("Clover.Service.ServiceTheme.xaml")
                ?? throw new InvalidOperationException("The Clover Service theme is missing.");
            using var reader = new StreamReader(theme);
            var serviceTheme = (ResourceDictionary)XamlReader.Load(reader.ReadToEnd());
            Resources.MergedDictionaries.Add(serviceTheme);
            normalTheme = (ResourceDictionary)serviceTheme.ThemeDictionaries["Default"];
            initializeTray();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            startupFailed(error);
            Exit();
        }
    }
}
