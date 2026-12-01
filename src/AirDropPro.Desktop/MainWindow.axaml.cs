using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
    private sealed class PairingSession
    {
        public PeerStore? Store;
        public PeerService? Peer;
        public Task Startup = Task.CompletedTask;
        public string Activity = "";
        public string? ConfirmedCode;
        public bool Ready;
        public bool Busy;
    }

    private readonly CancellationTokenSource _closing = new();
    private readonly PairingSession _wifi = new();
    private readonly PairingSession _radio = new();
    private bool _sending;
    private bool _systemBusy;
    private bool _choosingFiles;
    private bool _listedDevices;
    private bool _selectedTab;
    private int _shownPort;

    private bool RadioSelected => TransportSelector.SelectedIndex == 1;
    private bool SystemSelected => TransportSelector.SelectedIndex == 2;
    private PairingSession SelectedSession => RadioSelected ? _radio : _wifi;
    private bool CanStartSend => !_systemBusy && !_sending && !_choosingFiles &&
        (SystemSelected || (SelectedSession is { Ready: true, Busy: false } && SelectedSession.Peer?.CanSend == true));

    public MainWindow()
    {
        InitializeComponent();
        TransportSelector.IsVisible = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        ReceiverButton.Content = OperatingSystem.IsWindows() ? "Open Bluetooth wizard" : "Open Sharing settings";
        ReceiverInstructions.Text = OperatingSystem.IsWindows()
            ? "To receive from the Mac, choose Receive files in the wizard first. Select Downloads when Windows asks where to save."
            : "Before sending, choose Receive files on Windows. To receive here, turn on Bluetooth Sharing in General → Sharing and choose Downloads.";
        ListenButton.IsVisible = OperatingSystem.IsMacOS();
        DevicePicker.IsVisible = OperatingSystem.IsWindows();
        RadioInstructions.Text = OperatingSystem.IsMacOS()
            ? "Listen here, then select this Mac in AirDropPro on Windows."
            : "Choose Listen for Windows on your Mac, then select it below.";
        Devices.SelectionChanged += (_, _) => Refresh();
        TransportSelector.SelectionChanged += async (_, _) =>
        {
            _selectedTab = true;
            ConfirmForget.IsVisible = false;
            Refresh();
            await LoadDevicesIfNeededAsync();
        };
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
        var wifiStartup = StartServiceAsync(_wifi);
        if (TransportSelector.IsVisible)
            await Task.WhenAll(wifiStartup, StartServiceAsync(_radio));
        else
            await wifiStartup;
        if (_closing.IsCancellationRequested) return;
        if (!_selectedTab && _radio.Peer?.PeerName is not null)
            TransportSelector.SelectedIndex = 1;
        await LoadDevicesIfNeededAsync();
    }

    private async void RetryStartupClicked(object? sender, RoutedEventArgs args)
    {
        await StartServiceAsync(SelectedSession);
        await LoadDevicesIfNeededAsync();
    }

    private async Task StartServiceAsync(PairingSession session)
    {
        if (session.Busy || _closing.IsCancellationRequested) return;
        session.Busy = true;
        session.Activity = "";
        Refresh();
        try
        {
            session.Startup = Task.Run(async () =>
            {
                if (session.Peer is null)
                {
                    var downloads = Downloads.GetDirectory();
                    session.Store ??= session == _radio ? RadioPeer.OpenStore() : new PeerStore();
                    session.Peer = session == _radio
                        ? RadioPeer.Create(session.Store, downloads)
                        : new PeerService(session.Store, downloads);
                    session.Peer.Changed += () => Dispatcher.UIThread.Post(Refresh);
                    session.Peer.Activity += message => Dispatcher.UIThread.Post(() => SetActivity(session, message));
                }
                await session.Peer.StartAsync(_closing.Token);
            });
            await session.Startup;
            session.Ready = true;
        }
        catch (Exception ex)
        {
            session.Activity = ex.Message;
        }
        finally
        {
            session.Busy = false;
            Refresh();
        }
    }

    private void Refresh()
    {
        if (_closing.IsCancellationRequested) return;
        var session = SelectedSession;
        var peer = session.Peer;
        bool ready = !SystemSelected && session.Ready && peer is not null;
        bool paired = ready && peer!.PeerName is not null;
        string? code = ready ? peer!.PairingCode : null;
        bool hosting = ready && peer!.IsHosting;
        bool needsSetup = ready && !paired && !hosting && code is null;

        TransportSelector.IsEnabled = !_sending && !_systemBusy && !_choosingFiles;
        BluetoothSetup.IsVisible = SystemSelected || (RadioSelected && needsSetup);
        BluetoothSetup.IsEnabled = !_systemBusy;
        BluetoothReceive.IsVisible = SystemSelected;
        ReceiverButton.IsEnabled = !_systemBusy;
        StatusPanel.IsVisible = !SystemSelected;
        NetworkStatus.IsVisible = ready;
        RetryStartup.IsVisible = !session.Ready && !session.Busy && session.Activity.Length != 0;
        if (ready && code is null) session.ConfirmedCode = null;
        SetupPanel.IsVisible = needsSetup && !RadioSelected;
        SetupPanel.IsEnabled = !session.Busy;
        RadioSetup.IsVisible = needsSetup && RadioSelected;
        RadioSetup.IsEnabled = !session.Busy;
        DeviceConnect.IsEnabled = Devices.SelectedItem is RadioDevice;
        HostingPanel.IsVisible = hosting && !paired && code is null;
        StopHosting.IsEnabled = !session.Busy;
        VerifyPanel.IsVisible = code is not null;
        TransferPanel.IsVisible = SystemSelected || (paired && code is null);
        PairedActions.IsVisible = paired && code is null;
        BackgroundHint.IsVisible = RadioSelected;
        ConnectionLabel.IsVisible = ready;
        if (ready)
        {
            ConnectionLabel.Text = paired ? (peer!.Connected ? "Paired · Online" : "Paired · Offline") : "Pairing";
            NetworkStatus.Text = peer!.Connected ? $"{peer.PeerName} / Downloads" : peer.Status;
        }
        if (code is not null)
        {
            CodeDisplay.Text = code;
            VerifyInstructions.Text = $"Compare this code with {peer!.PendingName}. Confirm on both laptops to automatically receive files from each other.";
            bool confirmed = session.ConfirmedCode == code;
            ConfirmButton.IsEnabled = !session.Busy && !confirmed;
            ConfirmButton.Content = confirmed ? "Waiting for other laptop…" : "Codes match";
        }
        HostAddresses.IsVisible = !RadioSelected;
        if (hosting && RadioSelected)
            HostInstructions.Text = "On Windows, select this Mac in the Bluetooth tab and choose Connect to Mac.";
        else if (hosting && _shownPort != peer!.ListeningPort)
        {
            _shownPort = peer.ListeningPort;
            HostAddresses.Text = LocalAddresses(_shownPort);
            HostInstructions.Text = "In Join host on the other laptop, enter the Wi-Fi address shown below.";
        }
        if (RadioSelected || !hosting) _shownPort = 0;

        DropButton.IsEnabled = CanStartSend;
        if (SystemSelected)
        {
            DropTitle.Text = "Drop files to send via Bluetooth";
            DropHint.Text = "or click to choose files";
        }
        else if (paired && !_sending)
        {
            DropTitle.Text = $"Drop files for {peer!.PeerName}";
            DropHint.Text = peer.Connected ? "or click to choose files" : "Waiting for the other laptop";
        }
        ForgetButton.IsEnabled = !session.Busy && !_sending;
        if (!paired) ConfirmForget.IsVisible = false;
        ActivityLabel.Text = session.Activity;
        ActivityLabel.IsVisible = session.Activity.Length > 0;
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

    private void SetActivity(PairingSession session, string message)
    {
        session.Activity = message;
        if (!SystemSelected && session == SelectedSession) Refresh();
    }

    private void ShowTransferFeedback(string message)
    {
        if (SystemSelected)
        {
            BluetoothActivity.Text = message;
            BluetoothActivity.IsVisible = message.Length > 0;
        }
        else SetActivity(SelectedSession, message);
    }

    private async Task RunSystemActionAsync(Func<Task> launch, string handoffMessage)
    {
        if (_systemBusy || _closing.IsCancellationRequested) return;
        _systemBusy = true;
        Refresh();
        try
        {
            await launch();
            ShowTransferFeedback(handoffMessage);
        }
        catch (Exception ex) { ShowTransferFeedback(ex.Message); }
        finally
        {
            _systemBusy = false;
            Refresh();
        }
    }

    private async void OpenReceiverClicked(object? sender, RoutedEventArgs args) =>
        await RunSystemActionAsync(BluetoothTransfer.OpenReceiverAsync, "");

    private async void OpenPairingSettingsClicked(object? sender, RoutedEventArgs args) =>
        await RunSystemActionAsync(BluetoothTransfer.OpenPairingSettingsAsync, "");

    private async Task RunActionAsync(PairingSession session, Func<PeerService, Task> action)
    {
        if (session.Busy || session.Peer is not { } peer || !session.Ready || _closing.IsCancellationRequested) return;
        session.Busy = true;
        session.Activity = "";
        Refresh();
        try { await action(peer); }
        catch (Exception ex) { session.Activity = ex.Message; }
        finally
        {
            session.Busy = false;
            Refresh();
        }
    }

    private async void HostClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(SelectedSession, peer => Task.Run(() => peer.HostAsync()));

    private async void JoinClicked(object? sender, RoutedEventArgs args) => await JoinWifiAsync();

    private async void AddressKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        await JoinWifiAsync();
    }

    private async Task JoinWifiAsync()
    {
        var address = AddressInput.Text?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            SetActivity(_wifi, "Enter the address shown on the host laptop.");
            AddressInput.Focus();
            return;
        }
        await RunActionAsync(_wifi, async peer =>
        {
            SetActivity(_wifi, $"Connecting to {address}…");
            try
            {
                await Task.Run(() => peer.JoinAsync(address));
                SetActivity(_wifi, "");
            }
            catch (Exception ex)
            {
                SetActivity(_wifi, $"Couldn’t connect to {address}. Check local Wi-Fi access or choose Bluetooth above. {ex.Message}");
            }
        });
    }

    private async Task LoadDevicesIfNeededAsync()
    {
        if (RadioSelected && OperatingSystem.IsWindows() && _radio.Ready && !_listedDevices && _radio.Peer?.PeerName is null)
            await LoadDevicesAsync();
    }

    private async Task LoadDevicesAsync()
    {
        await RunActionAsync(_radio, async _ =>
        {
            _listedDevices = true;
            SetActivity(_radio, "Looking for paired Bluetooth devices…");
            var devices = await RadioPeer.ListDevicesAsync();
            var oldAddress = (Devices.SelectedItem as RadioDevice)?.Address;
            Devices.ItemsSource = devices;
            Devices.SelectedItem = devices.FirstOrDefault(d => d.Address == oldAddress)
                ?? (devices.Count == 1 ? devices[0] : null);
            SetActivity(_radio, devices.Count == 0 ? "No paired devices found. Pair your Mac in Bluetooth settings, then refresh devices." : "");
        });
    }

    private async void RefreshDevicesClicked(object? sender, RoutedEventArgs args) => await LoadDevicesAsync();

    private async void ConnectDeviceClicked(object? sender, RoutedEventArgs args)
    {
        if (Devices.SelectedItem is RadioDevice device)
            await RunActionAsync(_radio, peer => Task.Run(() => peer.JoinAsync(device.Address)));
    }

    private async void ConfirmClicked(object? sender, RoutedEventArgs args)
    {
        var session = SelectedSession;
        var code = CodeDisplay.Text;
        if (code is null) return;
        await RunActionAsync(session, async peer =>
        {
            await Task.Run(() => peer.ConfirmPairingAsync(code));
            session.ConfirmedCode = code;
        });
    }

    private async void CancelClicked(object? sender, RoutedEventArgs args) =>
        await RunActionAsync(SelectedSession, peer => Task.Run(() => peer.CancelPairingAsync()));

    private async void ForgetClicked(object? sender, RoutedEventArgs args)
    {
        var session = SelectedSession;
        await RunActionAsync(session, peer => Task.Run(() => peer.ForgetAsync()));
        if (session == _radio) _listedDevices = false;
        await LoadDevicesIfNeededAsync();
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
        catch (Exception ex) { ShowTransferFeedback($"Couldn’t open Downloads. {ex.Message}"); }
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
        if (!CanStartSend) return;
        _choosingFiles = true;
        Refresh();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = SystemSelected ? "Send files via Bluetooth" : $"Send files to {SelectedSession.Peer?.PeerName}",
                AllowMultiple = true
            });
            _choosingFiles = false;
            if (files.Count != 0) await SendSelectionAsync(files);
        }
        catch (Exception ex) { ShowTransferFeedback($"Couldn’t select files. {ex.Message}"); }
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
                ShowTransferFeedback("Choose files from this computer. To send a folder, zip it first.");
                return;
            }
            paths.Add(path);
        }
        if (paths.Count == 0) return;

        if (SystemSelected)
        {
            string next = OperatingSystem.IsWindows() ? "Bluetooth File Transfer" : "Bluetooth File Exchange";
            await RunSystemActionAsync(() => BluetoothTransfer.SendAsync(paths), $"Continue in {next}.");
            return;
        }
        var session = SelectedSession;
        var peer = session.Peer!;
        _sending = true;
        SendProgress.IsVisible = true;
        Refresh();
        SetActivity(session, "");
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
            if (completed > 1) SetActivity(session, $"Saved {completed} files to {peerName}’s Downloads.");
        }
        catch (Exception ex)
        {
            if (!_closing.IsCancellationRequested)
                SetActivity(session, $"{completed} of {paths.Count} files confirmed. Check the other laptop’s Downloads before retrying {Path.GetFileName(paths[completed])}. {ex.Message}");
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
        foreach (var session in new[] { _wifi, _radio })
        {
            // Startup runs off the UI thread; it can finish even while the window exits.
            session.Startup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            try
            {
                if (session.Peer is { } peer)
                    Task.Run(async () => await peer.DisposeAsync()).GetAwaiter().GetResult();
            }
            finally { session.Store?.Dispose(); }
        }
    }
}
