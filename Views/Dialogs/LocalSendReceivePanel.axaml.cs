using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views.Dialogs;

public partial class LocalSendReceivePanel : DialogWindow
{
    private readonly ILocalSendService _localSend;
    private readonly DispatcherTimer _refreshTimer;
    private bool _initializing = true;
    private bool _busy;
    private string _addressSignature = "\0";

    public LocalSendReceivePanel()
        : this(App.Services.GetRequiredService<ILocalSendService>())
    {
    }

    internal LocalSendReceivePanel(ILocalSendService localSend)
    {
        _localSend = localSend;
        InitializeComponent();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += (_, _) => Refresh();
        Opened += (_, _) =>
        {
            Refresh();
            _refreshTimer.Start();
        };
        Closed += (_, _) => _refreshTimer.Stop();
        _initializing = false;
        Refresh();
    }

    private void Refresh()
    {
        if (_initializing || _busy) return;

        var port = _localSend.ListeningPort;
        var addresses = _localSend.GetLocalIPv4Addresses();
        var alias = _localSend.Alias;
        var directory = _localSend.ReceiveDirectory;

        EnabledToggle.IsChecked = _localSend.Enabled;
        AliasText.Text = alias;
        DirectoryText.Text = directory;
        ToolTip.SetTip(DirectoryText, directory);
        RenderAddresses(addresses);

        StatusText.Text = _localSend.LastError
            ?? (!_localSend.Enabled
                ? LocalizationText.Get("localsend.receive.stopped")
                : port > 0
                    ? LocalizationText.Get("localsend.receive.listening", port)
                    : LocalizationText.Get("localsend.receive.starting"));

        PortText.Text = port switch
        {
            <= 0 => "—",
            ILocalSendService.DefaultPort => LocalizationText.Get("localsend.receive.port_default", port),
            _ => LocalizationText.Get("localsend.receive.port_fallback", port)
        };

        HintText.Text = LocalizationText.Get("localsend.receive.hint", alias);
        ManualHintText.Text = addresses.Count > 0 && port > 0
            ? port == ILocalSendService.DefaultPort
                ? LocalizationText.Get("localsend.receive.manual_default", addresses[0])
                : LocalizationText.Get("localsend.receive.manual_port", addresses[0], port)
            : "";

        var standalone = FindLocalSendProcesses();
        var fallback = port > 0 && port != ILocalSendService.DefaultPort;
        var defaultPortBusy = fallback && IsTcpPortInUse(ILocalSendService.DefaultPort);
        var hasError = !string.IsNullOrEmpty(_localSend.LastError);
        var conflicts = new List<string>();
        if (standalone.Count > 0)
            conflicts.Add(LocalizationText.Get("localsend.receive.standalone"));
        if (defaultPortBusy)
            conflicts.Add(LocalizationText.Get("localsend.receive.conflict", ILocalSendService.DefaultPort, port));
        ConflictGroup.IsVisible = conflicts.Count > 0 || hasError;
        QuitButton.IsVisible = standalone.Count > 0;
        RestartButton.IsVisible = standalone.Count > 0 || defaultPortBusy || hasError;
        ConflictText.Text = conflicts.Count > 0 ? string.Join("\n\n", conflicts) : _localSend.LastError ?? "";
    }

    private void RenderAddresses(IReadOnlyList<string> addresses)
    {
        var signature = string.Join("|", addresses);
        if (signature == _addressSignature) return;
        _addressSignature = signature;
        AddressList.Children.Clear();

        if (addresses.Count == 0)
        {
            AddressList.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("localsend.receive.no_address"),
                Classes = { "settings-description" },
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
            return;
        }

        foreach (var address in addresses)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8
            };
            row.Children.Add(new TextBlock
            {
                Text = address,
                Classes = { "settings-description" },
                VerticalAlignment = VerticalAlignment.Center
            });
            var copy = new AppButton
            {
                Content = LocalizationText.Get("localsend.receive.copy"),
                Classes = { "ghost", "compact" }
            };
            Grid.SetColumn(copy, 1);
            copy.Click += async (_, _) => await CopyAsync(address, copy);
            row.Children.Add(copy);
            AddressList.Children.Add(row);
        }
    }

    private async Task CopyAsync(string text, AppButton button)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null) return;
        try
        {
            await clipboard.SetTextAsync(text);
            button.Content = LocalizationText.Get("localsend.receive.copied");
            await Task.Delay(1200);
            if (button.IsVisible) button.Content = LocalizationText.Get("localsend.receive.copy");
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void OnEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _busy) return;
        var enabled = EnabledToggle.IsChecked == true;
        await RunBusyAsync(() => _localSend.SetEnabledAsync(enabled));
    }

    private async void OnRestart(object? sender, RoutedEventArgs e)
        => await RunBusyAsync(() => _localSend.RestartAsync());

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        EnabledToggle.IsEnabled = false;
        QuitButton.IsEnabled = false;
        RestartButton.IsEnabled = false;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            EnabledToggle.IsEnabled = true;
            QuitButton.IsEnabled = true;
            RestartButton.IsEnabled = true;
            Refresh();
        }
    }

    private async void OnQuitLocalSend(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var confirm = new ConfirmDialog(
            LocalizationText.Get("localsend.receive.confirm_quit"),
            LocalizationText.Get("localsend.receive.confirm_quit_detail", ILocalSendService.DefaultPort),
            LocalizationText.Get("localsend.receive.confirm_accept"));
        if (!await confirm.ShowDialog<bool>(this)) return;

        _busy = true;
        EnabledToggle.IsEnabled = false;
        QuitButton.IsEnabled = false;
        RestartButton.IsEnabled = false;
        try
        {
            foreach (var process in FindLocalSendProcesses())
            {
                try { process.Kill(); }
                catch (Exception) { }
            }
            for (var attempt = 0; attempt < 10 && IsTcpPortInUse(ILocalSendService.DefaultPort); attempt++)
                await Task.Delay(200);
            await _localSend.RestartAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            EnabledToggle.IsEnabled = true;
            QuitButton.IsEnabled = true;
            RestartButton.IsEnabled = true;
            Refresh();
        }
    }

    private static List<Process> FindLocalSendProcesses()
    {
        var result = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.ProcessName.Contains("LocalSend", StringComparison.OrdinalIgnoreCase))
                    result.Add(process);
            }
            catch (InvalidOperationException) { }
        }
        return result;
    }

    private static bool IsTcpPortInUse(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(250) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async void OnChooseDirectory(object? sender, RoutedEventArgs e)
    {
        if (StorageProvider == null) return;
        var folders = await StorageProvider.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("选择 LocalSend 接收位置"), AllowMultiple = false
        });
        if (folders.Count == 0) return;
        _localSend.ReceiveDirectory = folders[0].Path.LocalPath;
        Refresh();
    }

    private void OnOpenReceiveFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var directory = _localSend.ReceiveDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false,
                ArgumentList = { directory }
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
