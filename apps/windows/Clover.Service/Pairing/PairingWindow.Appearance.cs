using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using ZXing.Common;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView(Func<nint> ownerHandle) : IPairingView
    {
        private Grid? root;
        private XamlRoot? xamlRoot;
        private ViewList? peers;
        private MenuFlyout? menu;
        private bool menuOpen;
        private ContentDialog? dialog;
        private BitMatrix? qr;
        private int qrPixelPitch;

        internal bool HasOpenPopup => menuOpen || addDeviceInfo is not null || dialog is not null;
        public IPairingList Peers => peers ?? throw new InvalidOperationException("The Devices view is not open.");

        internal Grid Attach()
        {
            using var resource = typeof(PairingWindow).Assembly.GetManifestResourceStream("Clover.Service.Pairing.Devices.xaml")
                ?? throw new InvalidOperationException("The Devices layout is missing.");
            using var reader = new StreamReader(resource);
            var layout = root = (Grid)XamlReader.Load(reader.ReadToEnd());
            AttachPing(layout);
            peers = new ViewList(C<ListView>("PeerList"), deviceRows: true);
            C<Grid>("LocalQuickSpecs").SizeChanged += (_, args) =>
            {
                if (ReferenceEquals(root, layout)) ArrangeLocalDevice(args.NewSize.Width);
            };
            layout.Loaded += OnLoaded;
            return layout;
        }

        internal void ThemeTitleBar(Window window, Grid layout)
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var heading = C<TextBlock>("DevicesHeading");
            var title = window.AppWindow.TitleBar;
            var theme = ThemeSettings.CreateForWindowId(window.AppWindow.Id);
            var dispatcher = layout.DispatcherQueue;
            void Apply()
            {
                if (!ReferenceEquals(root, layout) || !layout.IsLoaded) return;
                if (theme.HighContrast)
                {
                    title.ResetToDefault();
                }
                else if (layout.Background is SolidColorBrush background && heading.Foreground is SolidColorBrush foreground)
                {
                    title.BackgroundColor = title.InactiveBackgroundColor = background.Color;
                    title.ButtonBackgroundColor = title.ButtonInactiveBackgroundColor = background.Color;
                    title.ForegroundColor = title.ButtonForegroundColor = foreground.Color;
                    var text = foreground.Color;
                    var surface = background.Color;
                    var inactiveText = Microsoft.UI.ColorHelper.FromArgb(255,
                        (byte)((3 * text.R + surface.R) / 4),
                        (byte)((3 * text.G + surface.G) / 4),
                        (byte)((3 * text.B + surface.B) / 4));
                    title.InactiveForegroundColor = title.ButtonInactiveForegroundColor = inactiveText;
                }
            }
            void OnLoaded(object sender, RoutedEventArgs args) => Apply();
            void OnThemeChanged(ThemeSettings sender, object args) => dispatcher.TryEnqueue(Apply);
            layout.Loaded += OnLoaded;
            theme.Changed += OnThemeChanged;
            window.Closed += (_, _) =>
            {
                theme.Changed -= OnThemeChanged;
                layout.Loaded -= OnLoaded;
            };
            Apply();
        }

        internal void Detach()
        {
            if (root is null) return;
            Clear();
            root.Loaded -= OnLoaded;
            if (xamlRoot is not null) xamlRoot.Changed -= OnRasterizationChanged;
            xamlRoot = null;
            root = null;
            peers = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs args)
        {
            if (!ReferenceEquals(sender, root) || root?.XamlRoot is not { } loaded || ReferenceEquals(xamlRoot, loaded)) return;
            if (xamlRoot is not null) xamlRoot.Changed -= OnRasterizationChanged;
            xamlRoot = loaded;
            xamlRoot.Changed += OnRasterizationChanged;
            RenderQr();
        }

        private T C<T>(string name) where T : FrameworkElement =>
            (T)(root?.FindName(name) ?? throw new InvalidOperationException("Missing Devices control: " + name));

        public void ShowDevices()
        {
            Clear();
            C<ScrollViewer>("WorkflowSection").Visibility = Visibility.Collapsed;
            if (C<ScrollViewer>("SettingsSection").Visibility != Visibility.Visible)
                C<Grid>("DevicesSection").Visibility = Visibility.Visible;
        }

        public void ShowWorkflow(string title, string help)
        {
            Clear();
            C<TextBlock>("WorkflowTitle").Text = title;
            C<TextBlock>("WorkflowHelp").Text = help;
            C<TextBlock>("WorkflowHelp").Visibility = help.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            C<ScrollViewer>("SettingsSection").Visibility = Visibility.Collapsed;
            C<Grid>("DevicesSection").Visibility = Visibility.Collapsed;
            var workflow = C<ScrollViewer>("WorkflowSection");
            workflow.Visibility = Visibility.Visible;
            workflow.ChangeView(null, 0, null, disableAnimation: true);
        }

        public void Clear()
        {
            if (root is null) return;
            ClearAddDevice();
            var closing = dialog;
            dialog = null;
            closing?.Hide();
            ClearDetails();
            ShowQr(null);
            peers?.ResetPeerList();
            var actions = C<Grid>("PairActions").Children;
            while (actions.Count > 1) actions.RemoveAt(actions.Count - 1);
            foreach (string name in new[] { "DeviceStatus", "WorkflowBody", "WorkflowCommands" })
                C<StackPanel>(name).Children.Clear();
        }

        public void ClearDetails()
        {
            ResetPing();
            ClearLocalDevice();
            C<ScrollViewer>("DetailScroll").ChangeView(null, 0, null, disableAnimation: true);
            var retiring = menu;
            menu = null;
            menuOpen = false;
            retiring?.Hide();
            C<TextBlock>("PeerTitle").Text = "";
            C<TextBlock>("PeerTitle").Visibility = Visibility.Collapsed;
            foreach (string name in new[] { "Details", "DetailActions", "DetailCommands", "OverviewCommands" })
                C<StackPanel>(name).Children.Clear();
        }

        public IPairingControl PairAction(Action action)
        {
            var button = IconButton("Add Device", "\uE710");
            button.Style = ServiceStyle("ServicePrimaryButton");
            button.ClearValue(Control.BorderThicknessProperty);
            button.Click += (_, _) => action();
            Grid.SetColumn(button, 1);
            C<Grid>("PairActions").Children.Add(button);
            return new ViewControl(button);
        }

        public IPairingControl DeviceActions(Action delete)
        {
            var button = IconButton("More device actions", "\uE712");
            var flyout = menu = new MenuFlyout();
            var item = new MenuFlyoutItem { Text = "Delete device", Icon = new SymbolIcon(Symbol.Delete) };
            item.Click += (_, _) => { if (ReferenceEquals(menu, flyout)) delete(); };
            flyout.Items.Add(item);
            flyout.Opening += (_, _) => { if (ReferenceEquals(menu, flyout)) menuOpen = true; };
            flyout.Closed += (_, _) => { if (ReferenceEquals(menu, flyout)) menuOpen = false; };
            button.Flyout = flyout;
            C<StackPanel>("DetailActions").Children.Add(button);
            return new ViewControl(button);
        }

        public IPairingControl CloseDetails(Action action)
        {
            var button = IconButton("Close device details", "\uE711");
            button.Click += (_, _) => action();
            C<StackPanel>("DetailActions").Children.Add(button);
            return new ViewControl(button);
        }

        public async Task<bool> ConfirmDeletionAsync(string peerName)
        {
            if (root?.XamlRoot is not { } current || dialog is not null) return false;
            var confirming = new ContentDialog
            {
                XamlRoot = current,
                RequestedTheme = root.RequestedTheme,
                Title = $"Remove {peerName}?",
                Content = new TextBlock
                {
                    Text = "This PC will forget the pairing and remove its saved routes to this device. No files will be deleted. To connect again, pair the devices again.",
                    TextWrapping = TextWrapping.Wrap
                },
                CloseButtonText = "Cancel",
                PrimaryButtonText = "Delete device",
                DefaultButton = ContentDialogButton.Close
            };
            if (menuOpen) menu?.Hide();
            dialog = confirming;
            try
            {
                return await confirming.ShowAsync() == ContentDialogResult.Primary && ReferenceEquals(dialog, confirming);
            }
            finally { if (ReferenceEquals(dialog, confirming)) dialog = null; }
        }

        public async Task<bool> ConfirmPeerAsync(PairingChallenge challenge, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !PairingNotifications.OnInteractiveDesktop() || root?.XamlRoot is not { } current || dialog is not null)
                return false;
            addDeviceInfo?.Hide();
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = challenge.PeerName, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBlock { Text = challenge.Code, FontFamily = new FontFamily("Consolas"), FontSize = 38 });
            content.Children.Add(new TextBlock
            {
                Text = "Only approve if this code matches the code on the other device. Both devices must approve.",
                TextWrapping = TextWrapping.Wrap
            });
            var confirming = new ContentDialog
            {
                XamlRoot = current,
                RequestedTheme = root.RequestedTheme,
                Title = "Do these codes match?",
                Content = content,
                CloseButtonText = "Cancel",
                PrimaryButtonText = "Codes match",
                DefaultButton = ContentDialogButton.Close
            };
            var dispatcher = root.DispatcherQueue;
            dialog = confirming;
            using var registration = ct.Register(() => dispatcher.TryEnqueue(() =>
            {
                if (ReferenceEquals(dialog, confirming)) confirming.Hide();
            }));
            try
            {
                return await confirming.ShowAsync() == ContentDialogResult.Primary &&
                    ReferenceEquals(dialog, confirming) && !ct.IsCancellationRequested && PairingNotifications.OnInteractiveDesktop();
            }
            finally { if (ReferenceEquals(dialog, confirming)) dialog = null; }
        }

        public IPairingText Label(string text, PairingArea area, PairingTextStyle style)
        {
            if (area == PairingArea.Detail && style == PairingTextStyle.Heading)
                return new ViewText(C<TextBlock>("PeerTitle"), text);
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = ServiceStyle("ServiceLabel") };
            if (style == PairingTextStyle.Heading)
            {
                label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
            }
            if (area == PairingArea.DeviceStatus) AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            Panel(area).Children.Add(label);
            return new ViewText(label, text);
        }

        public IPairingControl RouteRetry(Action action)
        {
            const string label = "Retry routes";
            var button = new Button
            {
                Style = ServiceStyle("ServiceSecondaryButton"), Width = 36, Height = 36,
                MinWidth = 36, MinHeight = 36, Padding = new Thickness(0),
                Content = new SymbolIcon(Symbol.Refresh),
            };
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            button.Click += (_, _) => action();
            Panel(PairingArea.Overview).Children.Add(button);
            return new ViewControl(button);
        }

        public IPairingControl Button(string text, Action action, PairingArea area, bool primary)
        {
            var button = new Button
            {
                Content = text,
                Style = ServiceStyle(primary ? "ServicePrimaryButton" : "ServiceSecondaryButton")
            };
            button.Click += (_, _) => action();
            if (area == PairingArea.QrCode) DecorateQrAction(button, text);
            Panel(area).Children.Add(button);
            return new ViewControl(button);
        }

        public IPairingList List(string name, double height, PairingArea area)
        {
            var panel = Panel(area);
            var heading = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, Style = ServiceStyle("ServiceLabel") };
            var list = new ListView { Height = height, SelectionMode = ListViewSelectionMode.Single };
            AutomationProperties.SetName(list, name);
            panel.Children.Add(heading);
            panel.Children.Add(list);
            return new ViewList(list, heading);
        }

        public IPairingInput Edit(string name, int limit, string placeholder, PairingArea area)
        {
            var edit = new TextBox { Header = name, PlaceholderText = placeholder, MaxLength = limit };
            Panel(area).Children.Add(edit);
            return new ViewInput(edit);
        }

        private StackPanel Panel(PairingArea area)
        {
            if (addDeviceActions.TryGetValue(area, out var actions)) return actions;
            return C<StackPanel>(area switch
            {
                PairingArea.Body => "WorkflowBody",
                PairingArea.Commands => "WorkflowCommands",
                PairingArea.Detail => "Details",
                PairingArea.DetailCommands => "DetailCommands",
                PairingArea.Overview => "OverviewCommands",
                PairingArea.DeviceStatus => "DeviceStatus",
                _ => throw new ArgumentOutOfRangeException(nameof(area))
            });
        }

        public void ShowQr(BitMatrix? modules)
        {
            qr = modules;
            qrPixelPitch = 0;
            RenderQr();
        }

        private void OnRasterizationChanged(XamlRoot sender, XamlRootChangedEventArgs args) => RenderQr();

        private void RenderQr()
        {
            var image = C<Image>("PairingQr");
            if (qr is not { } modules)
            {
                image.Source = null;
                image.Visibility = Visibility.Collapsed;
                return;
            }
            // Render whole device pixels per module, preserving the encoder's white quiet zone.
            double scale = xamlRoot?.RasterizationScale ?? 1;
            int pitch = Math.Max(1, (int)(240 * scale) / modules.Width);
            int width = pitch * modules.Width, height = pitch * modules.Height;
            if (pitch != qrPixelPitch)
            {
                var bitmap = new WriteableBitmap(width, height);
                var row = new byte[width * 4];
                using (var pixels = bitmap.PixelBuffer.AsStream())
                {
                    for (int y = 0; y < modules.Height; y++)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            byte value = modules[x / pitch, y] ? (byte)0 : (byte)255;
                            int offset = x * 4;
                            row[offset] = row[offset + 1] = row[offset + 2] = value;
                            row[offset + 3] = 255;
                        }
                        for (int repeat = 0; repeat < pitch; repeat++) pixels.Write(row);
                    }
                }
                bitmap.Invalidate();
                image.Source = bitmap;
                qrPixelPitch = pitch;
            }
            image.Width = width / scale;
            image.Height = height / scale;
            image.Visibility = Visibility.Visible;
        }

        private static Button IconButton(string name, string glyph)
        {
            var button = new Button
            {
                Content = Icon(glyph),
                Style = ServiceStyle("ServiceSecondaryButton"),
                BorderThickness = new Thickness(0),
                MinWidth = 36,
                MinHeight = 36,
                Padding = new Thickness(6)
            };
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            return button;
        }

        private static Style ServiceStyle(string key) => (Style)Application.Current.Resources[key];

        private static FontIcon Icon(string glyph)
        {
            var icon = new FontIcon { Glyph = glyph, FontSize = 16 };
            AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
            return icon;
        }

        private class ViewControl(FrameworkElement element) : IPairingControl
        {
            public bool Enabled
            {
                get => element is not Control control || control.IsEnabled;
                set { if (element is Control control) control.IsEnabled = value; }
            }
            public virtual bool Visible
            {
                get => element.Visibility == Visibility.Visible;
                set => element.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            }
            public bool HasFocus => element is Control { FocusState: not FocusState.Unfocused };
            public void Focus()
            {
                if (element is not Control control) return;
                if (control.IsLoaded) control.Focus(FocusState.Programmatic);
                else
                {
                    void OnLoaded(object sender, RoutedEventArgs args)
                    {
                        control.Loaded -= OnLoaded;
                        if (control.IsEnabled && control.Visibility == Visibility.Visible) control.Focus(FocusState.Programmatic);
                    }
                    control.Loaded += OnLoaded;
                }
            }
        }

        private sealed class ViewText : ViewControl, IPairingText
        {
            private readonly TextBlock label;
            internal ViewText(TextBlock label, string text) : base(label)
            {
                this.label = label;
                Text = text;
            }
            public string Text { get => label.Text; set { label.Text = value; Visible = value.Length != 0; } }
        }

        private sealed class ViewInput(TextBox edit) : IPairingInput { public string Text { get => edit.Text; set => edit.Text = value; } }

        private sealed class ViewList : ViewControl, IPairingList
        {
            private readonly ListView list;
            private readonly TextBlock? heading;
            private readonly bool deviceRows;
            internal ViewList(ListView list, TextBlock? heading = null, bool deviceRows = false) : base(list)
            {
                this.list = list;
                this.heading = heading;
                this.deviceRows = deviceRows;
                list.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
            }
            public override bool Visible
            {
                get => base.Visible;
                set
                {
                    base.Visible = value;
                    if (heading is not null) heading.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            public int SelectedIndex { get => list.SelectedIndex; set => list.SelectedIndex = value; }
            public event Action? SelectionChanged;
            public void Clear() => list.Items.Clear();
            internal void ResetPeerList()
            {
                SelectionChanged = null;
                Clear();
            }
            public void Add(string label)
            {
                if (!deviceRows) { list.Items.Add(label); return; }
                AddDeviceRow(label, "\uE770");
            }
            public void ReplaceLearned(int start, IReadOnlyList<PairedLanDevice> peers)
            {
                int index = start;
                foreach (var peer in peers)
                {
                    if (index < list.Items.Count && list.Items[index] is ListViewItem item && item.Tag is PairedLanDevice prior && prior.Pin == peer.Pin)
                    {
                        if (prior != peer && item.Content is Grid row && row.Children[1] is StackPanel text)
                        {
                            ((TextBlock)text.Children[0]).Text = peer.Name;
                            ((TextBlock)text.Children[1]).Text = peer.Subtitle;
                            AutomationProperties.SetName(item, $"{peer.Name}, {peer.Subtitle}");
                            item.Tag = peer;
                        }
                    }
                    else
                    {
                        var replacement = DeviceRow(peer.Name, "\uE8A7", peer.Subtitle, $"{peer.Name}, {peer.Subtitle}");
                        replacement.Tag = peer;
                        if (index == list.Items.Count) list.Items.Add(replacement);
                        else list.Items[index] = replacement;
                    }
                    index++;
                }
                while (list.Items.Count > index) list.Items.RemoveAt(list.Items.Count - 1);
            }
            internal void AddDeviceRow(string label, string glyph, string? subtitle = null)
                => list.Items.Add(DeviceRow(label, glyph, subtitle));

            private static ListViewItem DeviceRow(string label, string glyph, string? subtitle, string? automationName = null)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var icon = Icon(glyph);
                icon.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(icon);
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 6, 0, 6) };
                text.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis });
                if (subtitle is not null)
                    text.Children.Add(new TextBlock { Text = subtitle, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Opacity = 0.85 });
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
                var item = new ListViewItem { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(item, automationName ?? label);
                return item;
            }
        }
    }
}
