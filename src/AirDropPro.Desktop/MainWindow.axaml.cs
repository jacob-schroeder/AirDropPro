using System.Diagnostics;
using AirDropPro.Core;
using AirDropPro.Desktop.Bluetooth;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AirDropPro.Desktop;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _closing = new();
    private PeerStore? _store;
    private PeerService? _peer;
    private Task _startup = Task.CompletedTask;
    private string? _confirmedCode;
    private string _activity = "";
    private bool _ready;
    private bool _busy;
    private bool _sending;
    private bool _choosingFiles;

    private bool CanStartSend => _ready && !_busy && !_sending && !_choosingFiles && _peer?.CanSend == true;

    public MainWindow()
    {
        InitializeComponent();
        ListenButton.IsVisible = OperatingSystem.IsMacOS();
        DevicePicker.IsVisible = OperatingSystem.IsWindows();
        RadioInstructions.Text = OperatingSystem.IsMacOS()
            ? "Listen here, then select this Mac in AirDropPro on Windows."
            : "Choose Listen for Windows on your Mac, then select it below.";
        Devices.SelectionChanged += (_, _) => Refresh();
        DragDrop.AddDragOverHandler(this, DragOver);
        DragDrop.AddDragLeaveHandler(this, (_, _) => DropButton.Classes.Remove("dragging"));
        DragDrop.AddDropHandler(this, FilesDropped);
        Opened += OnFirstOpened;
        Closing += (_, args) =>
        {
            if (args.CloseReason != WindowCloseReason.WindowClosing) return;
            args.Cancel = true;
            Hide();
        };
    }

    private async void OnFirstOpened(object? sender, EventArgs args)
    {
        Opened -= OnFirstOpened;
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows())
        {
            SetActivity("AirDropPro Bluetooth transfers require Windows or macOS.");
            return;
        }
        await StartServiceAsync();
    }

    private async void RetryStartupClicked(object? sender, RoutedEventArgs args) => await StartServiceAsync();

    private async Task StartServiceAsync()
    {
        if (_busy || _closing.IsCancellationRequested) return;
        _busy = true;
        SetActivity("");
        try
        {
            _startup = Task.Run(async () =>
            {
                if (_peer is null)
                {
                    _store ??= RadioPeer.OpenStore();
                    _peer = RadioPeer.Create(_store, Downloads.GetDirectory());
                    _peer.Changed += OnStateChanged;
                    _peer.Activity += OnActivity;
                }
                await _peer.StartAsync(_closing.Token);
            });
            await _startup;
            _ready = true;
        }
        catch (Exception ex) { _activity = ex.Message; }
        finally
        {
            _busy = false;
            Refresh();
        }
        await LoadDevicesForSetupAsync();
    }

    private void OnStateChanged() => Dispatcher.UIThread.Post(Refresh);
    private void OnActivity(string message) => Dispatcher.UIThread.Post(() => SetActivity(message));

    private void Refresh()
    {
        if (_closing.IsCancellationRequested) return;
        var peer = _ready ? _peer : null;
        bool paired = peer?.PeerName is not null;
        string? code = peer?.PairingCode;
        bool hosting = peer?.IsHosting == true;
        if (code is null) _confirmedCode = null;

        RadioSetup.IsVisible = peer is not null && !paired && !hosting && code is null;
        RadioSetup.IsEnabled = !_busy;
        DeviceConnect.IsEnabled = Devices.SelectedItem is RadioDevice;
        HostingPanel.IsVisible = hosting && !paired && code is null;
        StopHosting.IsEnabled = !_busy;
        VerifyPanel.IsVisible = code is not null;
        TransferPanel.IsVisible = paired;
        PairedActions.IsVisible = paired;
        ConnectionLabel.IsVisible = peer is not null;
        NetworkStatus.IsVisible = peer is not null;
        if (peer is not null)
        {
            ConnectionLabel.Text = paired ? (peer.Connected ? "Paired · Online" : "Paired · Offline") : "Pairing";
            NetworkStatus.Text = peer.Connected ? $"{peer.PeerName} / Downloads" : peer.Status;
        }
        if (code is not null)
        {
            CodeDisplay.Text = code;
            VerifyInstructions.Text = $"Compare this code with {peer!.PendingName}. Confirm on both laptops to automatically receive files from each other.";
            bool confirmed = _confirmedCode == code;
            ConfirmButton.IsEnabled = !_busy && !confirmed;
            ConfirmButton.Content = confirmed ? "Waiting for other laptop…" : "Codes match";
        }
        DropButton.IsEnabled = CanStartSend;
        if (paired && !_sending)
        {
            DropTitle.Text = $"Drop files for {peer!.PeerName}";
            DropHint.Text = peer.Connected ? "or click to choose files" : "Waiting for the other laptop";
        }
        ForgetButton.IsEnabled = !_busy && !_sending && !_choosingFiles;
        if (!paired) ConfirmForget.IsVisible = false;
        ActivityLabel.Text = _activity;
        ActivityLabel.IsVisible = _activity.Length > 0;
        RetryStartup.IsVisible = !_ready && !_busy && _activity.Length > 0 &&
            (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
    }

    private void SetActivity(string message)
    {
        _activity = message;
        Refresh();
    }

    private async void OpenPairingSettingsClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(_ => BluetoothSettings.OpenAsync());

    private async Task RunActionAsync(Func<PeerService, Task> action)
    {
        if (_busy || !_ready || _peer is null || _closing.IsCancellationRequested) return;
        _busy = true;
        SetActivity("");
        try { await action(_peer); }
        catch (Exception ex) { _activity = ex.Message; }
        finally
        {
            _busy = false;
            Refresh();
        }
    }

    private async void HostClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(peer => Task.Run(() => peer.HostAsync()));

    private async Task LoadDevicesForSetupAsync()
    {
        if (OperatingSystem.IsWindows() && _ready && _peer?.PeerName is null)
            await LoadDevicesAsync();
    }

    private async Task LoadDevicesAsync()
    {
        await RunActionAsync(async _ =>
        {
            SetActivity("Looking for paired Bluetooth devices…");
            var devices = await RadioPeer.ListDevicesAsync();
            if (_closing.IsCancellationRequested) return;
            var oldAddress = (Devices.SelectedItem as RadioDevice)?.Address;
            Devices.ItemsSource = devices;
            Devices.SelectedItem = devices.FirstOrDefault(d => d.Address == oldAddress)
                ?? (devices.Count == 1 ? devices[0] : null);
            SetActivity(devices.Count == 0 ? "No paired devices found. Pair your Mac in Bluetooth settings, then refresh devices." : "");
        });
    }

    private async void RefreshDevicesClicked(object? sender, RoutedEventArgs args) => await LoadDevicesAsync();

    private async void ConnectDeviceClicked(object? sender, RoutedEventArgs args)
    {
        if (Devices.SelectedItem is RadioDevice device)
            await RunActionAsync(peer => Task.Run(() => peer.JoinAsync(device.Address)));
    }

    private async void ConfirmClicked(object? sender, RoutedEventArgs args)
    {
        var code = CodeDisplay.Text;
        if (code is null) return;
        await RunActionAsync(async peer =>
        {
            await Task.Run(() => peer.ConfirmPairingAsync(code));
            _confirmedCode = code;
        });
    }

    private async void CancelClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(peer => Task.Run(() => peer.CancelPairingAsync()));

    private async void ForgetClicked(object? sender, RoutedEventArgs args)
    {
        await RunActionAsync(peer => Task.Run(() => peer.ForgetAsync()));
        await LoadDevicesForSetupAsync();
    }

    private void UnpairClicked(object? sender, RoutedEventArgs args) => ConfirmForget.IsVisible = true;
    private void KeepPairedClicked(object? sender, RoutedEventArgs args) => ConfirmForget.IsVisible = false;

    private void OpenDownloadsClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            var downloads = Downloads.GetDirectory();
            Directory.CreateDirectory(downloads);
            Process.Start(new ProcessStartInfo(downloads) { UseShellExecute = true });
        }
        catch (Exception ex) { SetActivity($"Couldn’t open Downloads. {ex.Message}"); }
    }

    private void DragOver(object? sender, DragEventArgs args)
    {
        var accept = CanStartSend && args.DataTransfer.Contains(DataFormat.File);
        args.DragEffects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        DropButton.Classes.Set("dragging", accept);
        args.Handled = true;
    }

    private async void FilesDropped(object? sender, DragEventArgs args)
    {
        args.Handled = true;
        DropButton.Classes.Remove("dragging");
        try
        {
            if (args.DataTransfer.TryGetFiles() is { } items) await SendSelectionAsync(items);
        }
        catch (Exception ex) { SetActivity($"Couldn’t read the dropped files. {ex.Message}"); }
    }

    private async void ChooseClicked(object? sender, RoutedEventArgs args)
    {
        if (!CanStartSend) return;
        _choosingFiles = true;
        Refresh();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Send files to {_peer?.PeerName}",
                AllowMultiple = true
            });
            _choosingFiles = false;
            if (files.Count != 0) await SendSelectionAsync(files);
        }
        catch (Exception ex) { SetActivity($"Couldn’t select files. {ex.Message}"); }
        finally
        {
            _choosingFiles = false;
            Refresh();
        }
    }

    private async Task SendSelectionAsync(IEnumerable<IStorageItem> items)
    {
        if (!CanStartSend) return;
        var paths = new List<string>();
        foreach (var item in items)
        {
            if (item is not IStorageFile || item.TryGetLocalPath() is not { } path)
            {
                SetActivity("Choose files from this computer. To send a folder, zip it first.");
                return;
            }
            paths.Add(path);
        }
        if (paths.Count == 0) return;

        var peer = _peer!;
        _sending = true;
        SendProgress.IsVisible = true;
        Refresh();
        SetActivity("");
        var peerName = peer.PeerName;
        int completed = 0;
        try
        {
            foreach (var path in paths)
            {
                int index = completed;
                DropTitle.Text = $"Sending {Path.GetFileName(path)}";
                DropHint.Text = $"{index + 1} of {paths.Count} to {peerName}";
                SendProgress.Value = 0;
                var progress = new TransferProgress(value =>
                {
                    if (_sending && index == completed) SendProgress.Value = value;
                });
                await Task.Run(() => peer.SendFileAsync(path, progress, _closing.Token));
                completed++;
            }
            if (completed > 1) SetActivity($"Saved {completed} files to {peerName}’s Downloads.");
        }
        catch (Exception ex)
        {
            if (!_closing.IsCancellationRequested)
                SetActivity($"{completed} of {paths.Count} files confirmed. Check the other laptop’s Downloads before retrying {Path.GetFileName(paths[completed])}. {ex.Message}");
        }
        finally
        {
            _sending = false;
            SendProgress.IsVisible = false;
            Refresh();
        }
    }

    // Limit progress dispatches even when a large file is streamed in small chunks.
    private sealed class TransferProgress(Action<int> update) : IProgress<double>
    {
        private int _last = -1;
        public void Report(double fraction)
        {
            int percent = Math.Clamp((int)(fraction * 100), 0, 100);
            if (percent == _last) return;
            _last = percent;
            Dispatcher.UIThread.Post(() => update(percent));
        }
    }

    public void Stop()
    {
        _closing.Cancel();
        // Startup runs off the UI thread and may still be creating the identity.
        _startup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        try
        {
            if (_peer is { } peer)
            {
                peer.Changed -= OnStateChanged;
                peer.Activity -= OnActivity;
                Task.Run(async () => await peer.DisposeAsync()).GetAwaiter().GetResult();
            }
        }
        finally { _store?.Dispose(); }
    }
}
