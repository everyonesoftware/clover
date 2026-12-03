using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace Storage.Service;

public sealed partial class ServiceApplication : Application, IXamlMetadataProvider
{
    private readonly Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider metadata = new();
    private readonly NativeTrayWindow tray;
    private readonly Action<Exception> startupFailed;

    private ServiceApplication(NativeTrayWindow tray, Action<Exception> startupFailed)
    {
        this.tray = tray;
        this.startupFailed = startupFailed;
    }

    internal static int Run(NativeTrayWindow tray)
    {
        Exception? failure = null;
        TrayWin32.SetThreadDpiAwarenessContext((nint)(-4)); // per-monitor v2, before creating either window
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new ServiceApplication(tray, error => failure = error);
        });
        if (failure is not null) throw new InvalidOperationException("Couldn't start the Storage Service tray.", failure);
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
            using var theme = typeof(ServiceApplication).Assembly.GetManifestResourceStream("Storage.Service.ServiceTheme.xaml")
                ?? throw new InvalidOperationException("The Storage Service theme is missing.");
            using var reader = new StreamReader(theme);
            Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(reader.ReadToEnd()));
            tray.Initialize();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            startupFailed(error);
            Exit();
        }
    }
}
