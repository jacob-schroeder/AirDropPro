using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AirDropPro.Core;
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
    private string? _downloads;
    private string? _confirmedCode;
    private bool _working;
    private bool _sending;
    private bool _ready;
    private bool _bluetoothBusy;
    private int _shownPort;

    private bool UsesBluetooth => TransportSelector.SelectedIndex == 1;
    private bool CanStartSend => UsesBluetooth
        ? !_bluetoothBusy
        : _ready && !_working && !_sending && _peer?.CanSend == true;

    public MainWindow()
    {
        InitializeComponent();
        TransportSelector.IsVisible = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        ReceiverButton.Content = OperatingSystem.IsWindows() ? "Open Bluetooth wizard" : "Open Sharing settings";
        ReceiverInstructions.Text = OperatingSystem.IsWindows()
            ? "To receive from the Mac, choose Receive files in the wizard first. Select Downloads when Windows asks where to save."
            : "To receive from Windows, turn on Bluetooth Sharing in General → Sharing and choose Downloads for received items.";
        TransportSelector.SelectionChanged += (_, _) => Refresh();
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
        await StartServiceAsync();
    }

    private async void RetryStartupClicked(object? sender, RoutedEventArgs args) => await StartServiceAsync();

    private async Task StartServiceAsync()
    {
        RetryStartup.IsVisible = false;
        await RunActionAsync(async () =>
        {
            _startup = Task.Run(async () =>
            {
                if (_peer is null)
                {
                    _downloads = Downloads.GetDirectory();
                    _store ??= new PeerStore();
                    _peer = new PeerService(_store, _downloads);
                    _peer.Changed += OnStateChanged;
                    _peer.Activity += OnActivity;
                }
                await _peer.StartAsync(_closing.Token);
            });
            await _startup;
            _ready = true;
        });
        RetryStartup.IsVisible = !_ready && !_closing.IsCancellationRequested;
    }

    private void OnStateChanged() => Dispatcher.UIThread.Post(Refresh);
    private void OnActivity(string message) => Dispatcher.UIThread.Post(() => ShowActivity(message));

    private void Refresh()
    {
        if (_closing.IsCancellationRequested) return;
        var peer = _peer;
        bool bluetooth = UsesBluetooth;
        bool lanReady = !bluetooth && _ready && peer is not null;
        bool paired = lanReady && peer!.PeerName is not null;
        var code = lanReady ? peer!.PairingCode : null;
        bool verifying = code is not null;
        bool hosting = lanReady && peer!.ListeningPort > 0;

        TransportSelector.IsEnabled = !_sending && !_bluetoothBusy;
        BluetoothSetup.IsVisible = bluetooth;
        BluetoothSetup.IsEnabled = !_bluetoothBusy;
        BluetoothReceive.IsVisible = bluetooth;
        ReceiverButton.IsEnabled = !_bluetoothBusy;
        StatusPanel.IsVisible = !bluetooth;
        if (lanReady && !verifying) _confirmedCode = null;
        SetupPanel.IsVisible = lanReady && !paired && !hosting && !verifying;
        SetupPanel.IsEnabled = !_working;
        HostingPanel.IsVisible = hosting && !paired && !verifying;
        StopHosting.IsEnabled = !_working;
        VerifyPanel.IsVisible = verifying;
        TransferPanel.IsVisible = bluetooth || (paired && !verifying);
        PairedActions.IsVisible = paired && !verifying;
        ConnectionLabel.IsVisible = lanReady;
        if (lanReady)
        {
            ConnectionLabel.Text = paired ? (peer!.Connected ? "Paired · Online" : "Paired · Offline") : "Pairing";
            NetworkStatus.Text = peer!.Connected ? $"{peer.PeerName} / Downloads" : peer.Status;
        }
        if (verifying)
        {
            CodeDisplay.Text = code;
            VerifyInstructions.Text = $"Check that this code matches on {peer!.PendingName}. Confirm on both laptops.";
            ConfirmButton.IsEnabled = !_working && _confirmedCode != code;
            ConfirmButton.Content = _confirmedCode == code ? "Waiting for other laptop…" : "Codes match";
        }
        if (hosting && _shownPort != peer!.ListeningPort)
        {
            _shownPort = peer.ListeningPort;
            HostAddresses.Text = LocalAddresses(_shownPort);
            HostInstructions.Text = "In Join host on the other laptop, enter the Wi-Fi address shown below.";
        }
        if (!hosting) _shownPort = 0;

        DropButton.IsEnabled = CanStartSend;
        if (bluetooth)
        {
            DropTitle.Text = "Drop files to send via Bluetooth";
            DropHint.Text = "or click to choose files";
        }
        else if (paired && !_sending)
        {
            DropTitle.Text = $"Drop files for {peer!.PeerName}";
            DropHint.Text = peer.Connected ? "or click to choose files" : "Waiting for the other laptop";
        }
        ForgetButton.IsEnabled = !_working && !_sending;
        if (!paired) ConfirmForget.IsVisible = false;
    }

    private static string LocalAddresses(int port)
    {
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up &&
                              nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
                .OrderByDescending(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(item.Address))
                .Select(item => $"{item.Address}:{port}").Distinct().ToList();
            if (addresses.Count > 0) return string.Join("  ·  ", addresses);
        }
        catch (NetworkInformationException) { }
        return $"Use the host’s local IPv4 address with port {port}.";
    }

    private void ShowActivity(string message)
    {
        ActivityLabel.Text = message;
        ActivityLabel.IsVisible = message.Length > 0;
    }

    private void ShowTransferFeedback(string message)
    {
        if (UsesBluetooth)
        {
            BluetoothActivity.Text = message;
            BluetoothActivity.IsVisible = message.Length > 0;
        }
        else ShowActivity(message);
    }

    private async Task RunBluetoothActionAsync(Func<Task> launch, string handoffMessage)
    {
        if (_bluetoothBusy || _closing.IsCancellationRequested) return;
        _bluetoothBusy = true;
        Refresh();
        try
        {
            await launch();
            ShowTransferFeedback(handoffMessage);
        }
        catch (Exception ex) { ShowTransferFeedback(ex.Message); }
        finally
        {
            _bluetoothBusy = false;
            Refresh();
        }
    }

    private async void OpenReceiverClicked(object? sender, RoutedEventArgs args) =>
        await RunBluetoothActionAsync(Bluetooth.BluetoothTransfer.OpenReceiverAsync, "");

    private async void OpenPairingSettingsClicked(object? sender, RoutedEventArgs args) =>
        await RunBluetoothActionAsync(Bluetooth.BluetoothTransfer.OpenPairingSettingsAsync, "");

    private async Task RunActionAsync(Func<Task> action)
    {
        if (_working || _closing.IsCancellationRequested) return;
        _working = true;
        ShowActivity("");
        Refresh();
        try { await action(); }
        catch (Exception ex)
        {
            if (!_closing.IsCancellationRequested) ShowActivity(ex.Message);
        }
        finally
        {
            _working = false;
            Refresh();
        }
    }

    private async void HostClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(() => Task.Run(() => _peer!.HostAsync()));

    private async void JoinClicked(object? sender, RoutedEventArgs args) => await JoinAsync();

    private async void AddressKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        await JoinAsync();
    }

    private async Task JoinAsync()
    {
        var address = AddressInput.Text?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            ShowActivity("Enter the address shown on the host laptop.");
            AddressInput.Focus();
            return;
        }
        await RunActionAsync(async () =>
        {
            ShowActivity($"Connecting to {address}…");
            try
            {
                await Task.Run(() => _peer!.JoinAsync(address));
                ShowActivity("");
            }
            catch (Exception ex)
            {
                ShowActivity($"Couldn’t connect to {address}. Check local Wi-Fi access or choose Bluetooth above. {ex.Message}");
            }
        });
    }

    private async void ConfirmClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(async () =>
        {
            var code = CodeDisplay.Text ?? throw new InvalidOperationException("The pairing request has expired.");
            await Task.Run(() => _peer!.ConfirmPairingAsync(code));
            _confirmedCode = code;
        });

    private async void CancelClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(() => Task.Run(() => _peer!.CancelPairingAsync()));

    private async void ForgetClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(() => Task.Run(() => _peer!.ForgetAsync()));

    private void UnpairClicked(object? sender, RoutedEventArgs args) => ConfirmForget.IsVisible = true;
    private void KeepPairedClicked(object? sender, RoutedEventArgs args) => ConfirmForget.IsVisible = false;

    private void OpenDownloadsClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            Directory.CreateDirectory(_downloads!);
            Process.Start(new ProcessStartInfo(_downloads!) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowActivity($"Couldn’t open Downloads. {ex.Message}"); }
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
        catch (Exception ex) { ShowTransferFeedback($"Couldn’t read the dropped files. {ex.Message}"); }
    }

    private async void ChooseClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = UsesBluetooth ? "Send files via Bluetooth" : $"Send files to {_peer?.PeerName}",
                AllowMultiple = true
            });
            if (files.Count != 0) await SendSelectionAsync(files);
        }
        catch (Exception ex) { ShowTransferFeedback($"Couldn’t select files. {ex.Message}"); }
    }

    private async Task SendSelectionAsync(IEnumerable<IStorageItem> items)
    {
        if (!CanStartSend) return;
        var paths = new List<string>();
        foreach (var item in items)
        {
            if (item is not IStorageFile || item.TryGetLocalPath() is not { } path)
            {
                ShowTransferFeedback("Choose files from this computer. To send a folder, zip it first.");
                return;
            }
            paths.Add(path);
        }
        if (paths.Count == 0) return;

        if (UsesBluetooth)
        {
            string next = OperatingSystem.IsWindows() ? "Bluetooth File Transfer" : "Bluetooth File Exchange";
            await RunBluetoothActionAsync(() => Bluetooth.BluetoothTransfer.SendAsync(paths), $"Continue in {next}.");
            return;
        }
        var peer = _peer!;
        _sending = true;
        SendProgress.IsVisible = true;
        Refresh();
        ShowActivity("");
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
            if (completed > 1) ShowActivity($"Saved {completed} files to {peerName}’s Downloads.");
        }
        catch (Exception ex)
        {
            if (!_closing.IsCancellationRequested)
                ShowActivity($"{completed} of {paths.Count} files confirmed. Check the other laptop’s Downloads before retrying {Path.GetFileName(paths[completed])}. {ex.Message}");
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
        // A user may quit while the first-run identity is being created.
        _startup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        try
        {
            if (_peer is null) return;
            _peer.Changed -= OnStateChanged;
            _peer.Activity -= OnActivity;
            Task.Run(async () => await _peer.DisposeAsync()).GetAwaiter().GetResult();
        }
        finally { _store?.Dispose(); }
    }
}
