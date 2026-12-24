using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Clover.Service.Pairing;

internal sealed partial class PairingWindow
{
    private sealed partial class DevicesView
    {
        public IPairingControl RouteAdd(Action action)
        {
            var button = IpAction("Add IP address", Symbol.Add, action);
            Panel(PairingArea.Overview).Children.Add(button);
            return new ViewControl(button);
        }

        private Button IpAction(string label, Symbol icon, Action action)
        {
            var button = new Button
            {
                Style = ServiceStyle("ServiceSecondaryButton"), Width = 36, Height = 36,
                MinWidth = 36, MinHeight = 36, Padding = new Thickness(0), Content = new SymbolIcon(icon),
            };
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            button.Click += (_, _) => action();
            return button;
        }

        public async Task<bool> EditPeerIpAsync(string? previous, bool remove,
            Func<string?, CancellationToken, Task<string?>> submit, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || root?.XamlRoot is not { } current || dialog is not null) return false;
            var content = new StackPanel { Spacing = 12 };
            TextBox? input = remove ? null : new TextBox
            {
                Header = "IPv4 address", PlaceholderText = "192.168.1.24", MaxLength = 64, Text = previous ?? "",
            };
            if (input is not null) content.Children.Add(input);
            content.Children.Add(new TextBlock
            {
                Text = remove ? $"This PC will stop trying {previous} for this device. The device stays paired."
                    : "Enter the other device’s local IPv4 address. Clover verifies the pairing at that address before saving it on this PC.",
                TextWrapping = TextWrapping.Wrap,
            });
            var inline = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(inline, AutomationLiveSetting.Polite);
            content.Children.Add(inline);
            var confirming = new ContentDialog
            {
                XamlRoot = current, RequestedTheme = root.RequestedTheme, Content = content,
                Title = remove ? "Remove IP address?" : previous is null ? "Add IP address" : "Edit IP address",
                PrimaryButtonText = remove ? "Remove" : "Verify and save", CloseButtonText = "Cancel",
                DefaultButton = remove ? ContentDialogButton.Close : ContentDialogButton.Primary,
            };
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var dispatcher = root.DispatcherQueue;
            dialog = confirming;
            bool committed = false;
            Task? pending = null;
            string? submittedAddress = null;
            if (input is not null)
            {
                confirming.Opened += (_, _) => { input.Focus(FocusState.Programmatic); if (previous is not null) input.SelectAll(); };
                // WinUI can deliver a queued TextChanged after a fast reply re-enables input.
                input.TextChanged += (_, _) =>
                {
                    if (input.IsEnabled && input.Text != submittedAddress) inline.Visibility = Visibility.Collapsed;
                };
            }
            confirming.PrimaryButtonClick += (_, args) =>
            {
                args.Cancel = true; // Keep Cancel and Escape available while awaiting the exact-target check.
                if (!confirming.IsPrimaryButtonEnabled || operation.IsCancellationRequested) return;
                submittedAddress = input?.Text;
                pending = SaveAsync(submittedAddress);
            };
            using var retire = ct.Register(() => dispatcher.TryEnqueue(() =>
            {
                if (ReferenceEquals(dialog, confirming)) confirming.Hide();
            }));
            try
            {
                await confirming.ShowAsync();
                operation.Cancel();
                if (pending is not null) await pending;
                return committed;
            }
            finally { if (ReferenceEquals(dialog, confirming)) dialog = null; }

            async Task SaveAsync(string? address)
            {
                confirming.IsPrimaryButtonEnabled = false;
                if (input is not null) input.IsEnabled = false;
                inline.Text = remove ? "Removing…" : "Verifying…";
                inline.Visibility = Visibility.Visible;
                string? error;
                try
                {
                    await Task.Yield(); // Let the native click finish before a successful save closes the dialog.
                    operation.Token.ThrowIfCancellationRequested();
                    error = await submit(address, operation.Token);
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested) { return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
                { error = "Couldn’t change the saved IP address. Try again."; }
                committed = error is null;
                if (operation.IsCancellationRequested || !ReferenceEquals(dialog, confirming)) return;
                if (committed) { confirming.Hide(); return; }
                if (input is not null) { input.IsEnabled = true; input.Focus(FocusState.Programmatic); }
                inline.Text = error!;
                inline.Visibility = Visibility.Visible;
                confirming.IsPrimaryButtonEnabled = true;
            }
        }
    }
}
