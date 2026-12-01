using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AirDropPro.Core;

public sealed class PeerService : IAsyncDisposable
{
    public const int DefaultPort = 45873;
    private readonly PeerStore _store;
    private readonly string _downloads;
    private readonly string _deviceName;
    private readonly int _port;
    private readonly IPeerStreamTransport? _transport;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycle = new(1);
    private SavedPeer? _peer;
    private Run? _run;
    private Connection? _connection;
    private const string ReadyToPair = "Ready to pair.";
    private string _status = ReadyToPair;
    private string? _code;
    private string? _candidate;
    private bool _connected;

    public PeerService(PeerStore store, string downloadsDirectory, string? deviceName = null,
        int port = DefaultPort, IPeerStreamTransport? transport = null)
    {
        _store = store;
        _peer = store.Load();
        _downloads = downloadsDirectory;
        _deviceName = deviceName ?? Environment.MachineName;
        _port = port;
        _transport = transport;
    }

    public event Action? Changed;
    public event Action<string>? Activity;
    public string? PeerName { get { lock (_sync) return _peer?.Name; } }
    public string Status { get { lock (_sync) return _status; } }
    public string? PairingCode { get { lock (_sync) return _code; } }
    public string? PendingName { get { lock (_sync) return _candidate; } }
    public bool Connected { get { lock (_sync) return _connected; } }
    public bool CanSend => Connected;
    public int ListeningPort { get { lock (_sync) return _run?.BoundPort ?? 0; } }
    public bool IsHosting { get { lock (_sync) return _run is { Address: null }; } }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_peer is not null && _run is null)
                Begin(_peer.Address, true);
        }
        finally { _lifecycle.Release(); }
    }

    public Task HostAsync() => BeginSetupAsync(null);

    public Task JoinAsync(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (_transport is null) ParseEndpoint(address);
        return BeginSetupAsync(address.Trim());
    }

    private async Task BeginSetupAsync(string? address)
    {
        Task initialized;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_peer is not null)
                throw new InvalidOperationException("Forget the paired laptop before pairing another.");
            await StopAsync().ConfigureAwait(false);
            var run = Begin(address, false);
            initialized = run.Initialized.Task;
        }
        finally { _lifecycle.Release(); }

        await initialized.ConfigureAwait(false);
    }

    private Run Begin(string? address, bool reconnect)
    {
        var run = new Run(address);
        if (address is null && _transport is null)
        {
            run.Listener = new TcpListener(IPAddress.Any, _port);
            run.Listener.Start(4);
            run.BoundPort = ((IPEndPoint)run.Listener.LocalEndpoint).Port;
        }
        lock (_sync)
        {
            _run = run;
            _status = address is null ? "Waiting for the other laptop…" : "Connecting…";
        }
        run.Loop = Task.Run(() => RunAsync(run, reconnect));
        if (address is null || reconnect)
            run.Initialized.TrySetResult();
        Changed?.Invoke();
        return run;
    }

    public Task ConfirmPairingAsync(string? expectedCode = null)
    {
        lock (_sync)
        {
            if (_code is null || _connection is null)
                throw new InvalidOperationException("There is no active pairing request.");
            if (expectedCode is not null && !string.Equals(_code, expectedCode, StringComparison.Ordinal))
                throw new InvalidOperationException("The pairing request changed. Compare the new code on both laptops.");
            _connection.Confirm();
            _status = "Waiting for confirmation on the other laptop…";
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task CancelPairingAsync() => ResetAsync(false);
    public Task ForgetAsync() => ResetAsync(true);

    private async Task ResetAsync(bool forget)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!forget && _peer is not null) return;
            await StopAsync().ConfigureAwait(false);
            if (forget)
            {
                _store.Clear();
                lock (_sync) _peer = null;
            }
            lock (_sync) _status = ReadyToPair;
            Changed?.Invoke();
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StopAsync()
    {
        Run? run;
        lock (_sync)
        {
            run = _run;
            _run = null;
            ClearConnection();
        }
        if (run is null) return;
        await run.Stop.CancelAsync().ConfigureAwait(false);
        run.Listener?.Stop();
        await run.Loop.ConfigureAwait(false);
        run.Stop.Dispose();
    }

    public async Task SendFileAsync(string path, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Connection connection;
        string name;
        lock (_sync)
        {
            if (!_connected || _connection is null || _peer is null)
                throw new InvalidOperationException("The paired laptop is offline.");
            connection = _connection;
            name = _peer.Name;
        }
        var saved = await connection.SendFileAsync(path, progress, ct).ConfigureAwait(false);
        Activity?.Invoke($"Saved {saved} to {name} / Downloads");
    }

    private async Task RunAsync(Run run, bool reconnect)
    {
        var ct = run.Stop.Token;
        int retrySeconds = 3;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool opened = false;
                try
                {
                    using var stream = await OpenStreamAsync(run, ct).ConfigureAwait(false);
                    opened = true;
                    retrySeconds = 3;
                    using var abortOnStop = ct.Register(stream.Dispose);
                    await UseStreamAsync(stream, run, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lock (_sync)
                    {
                        if (_run == run)
                        {
                            ClearConnection();
                            _status = run.Address is null
                                ? $"Waiting for a connection. {FriendlyError(ex)}"
                                : $"Disconnected. {FriendlyError(ex)}";
                            reconnect |= _peer is not null;
                        }
                    }
                    Changed?.Invoke();
                    if (run.Address is not null && !reconnect)
                    {
                        run.Initialized.TrySetException(ex);
                        return;
                    }
                    // A missing radio or denied permission on first setup requires user action.
                    if (_transport is not null && !opened && !reconnect)
                    {
                        lock (_sync)
                            if (_run == run) _status = $"{FriendlyError(ex)} Cancel pairing and try again.";
                        Changed?.Invoke();
                        return;
                    }
                }
                if (run.Address is not null || _transport is not null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), ct).ConfigureAwait(false);
                    if (_transport is not null && !opened)
                        retrySeconds = Math.Min(30, retrySeconds * 2);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { run.Initialized.TrySetCanceled(); }
    }

    private static string FriendlyError(Exception ex) => ex switch
    {
        EndOfStreamException => "The other laptop closed the connection.",
        OperationCanceledException => "The connection timed out.",
        _ => ex.Message
    };

    private async Task<Stream> OpenStreamAsync(Run run, CancellationToken ct)
    {
        if (_transport is not null)
        {
            if (run.Address is null) return await _transport.AcceptAsync(ct).ConfigureAwait(false);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(25));
            return await _transport.ConnectAsync(run.Address, attempt.Token).ConfigureAwait(false);
        }

        var client = run.Listener is null ? new TcpClient() :
            await run.Listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        try
        {
            if (run.Listener is null)
            {
                var (host, port) = ParseEndpoint(run.Address!);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            }
            client.NoDelay = true;
            ConfigureKeepAlive(client.Client);
            return client.GetStream(); // The NetworkStream owns the connected socket.
        }
        catch { client.Dispose(); throw; }
    }

    private static (string Host, int Port) ParseEndpoint(string address)
    {
        var input = address.Trim();
        if (input.IndexOfAny(['/', '?', '#', '@', '\\']) >= 0 ||
            !Uri.TryCreate("tcp://" + input, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) || uri.Port == 0)
            throw new ArgumentException("Enter the host laptop’s Wi-Fi address, optionally followed by a port.");
        return (uri.IdnHost, uri.Port < 0 ? DefaultPort : uri.Port);
    }

    private async Task UseStreamAsync(Stream stream, Run run, CancellationToken ct)
    {
        SavedPeer? known;
        lock (_sync) known = _peer;
        var local = _store.Certificate;
        bool Validate(object _, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
            certificate is not null && (known is null || string.Equals(known.Fingerprint,
                certificate.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase));

        using var tls = new SslStream(stream, leaveInnerStreamOpen: true, Validate);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromSeconds(15));
        bool host = run.Address is null;
        if (host)
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = local,
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, setup.Token).ConfigureAwait(false);
        else
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "AirDropPro",
                ClientCertificates = new X509CertificateCollection { local },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => local,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, setup.Token).ConfigureAwait(false);

        if (!tls.IsMutuallyAuthenticated || tls.RemoteCertificate is null)
            throw new IOException("Both laptops must present their device identity.");
        var remotePin = tls.RemoteCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (known is not null && !string.Equals(known.Fingerprint, remotePin, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The other laptop’s identity does not match the saved pairing.");
        using var connection = new Connection(stream, tls, _downloads, ct);
        var remote = await connection.HelloAsync(_deviceName, local.GetCertHashString(HashAlgorithmName.SHA256),
            remotePin, known is not null, host, setup.Token).ConfigureAwait(false);
        if (remote.Remembered != (known is not null))
            throw new IOException("Pairing records differ. Forget the pairing on both laptops, then pair again.");
        if (known is null)
        {
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (run != _run) throw new OperationCanceledException(ct);
                _connection = connection;
                _code = remote.Code;
                _candidate = remote.Name;
                _status = "Compare the code on both laptops.";
            }
            Changed?.Invoke();
            run.Initialized.TrySetResult();
            await connection.WaitForConfirmationAsync().ConfigureAwait(false);
        }

        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            if (run != _run) throw new OperationCanceledException(ct);
            if (known is null)
            {
                var peer = new SavedPeer(remote.Name, remotePin, run.Address);
                _store.Save(peer);
                _peer = peer;
            }
            _connection = connection;
            _connected = true;
            _code = null;
            _candidate = null;
            _status = "Paired and online";
        }
        Changed?.Invoke();
        run.Initialized.TrySetResult();
        await connection.ReceiveLoopAsync(name => Activity?.Invoke($"Received {name} in Downloads")).ConfigureAwait(false);
    }

    private static void ConfigureKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        // Clear stale connections after a laptop sleeps or leaves Wi-Fi. Some OS
        // versions choose their own probe count or interval; retain their defaults.
        foreach (var (option, value) in new[]
        {
            (SocketOptionName.TcpKeepAliveTime, 30),
            (SocketOptionName.TcpKeepAliveInterval, 10),
            (SocketOptionName.TcpKeepAliveRetryCount, 3)
        })
        {
            try { socket.SetSocketOption(SocketOptionLevel.Tcp, option, value); }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ProtocolOption
                or SocketError.OperationNotSupported or SocketError.InvalidArgument) { }
            catch (PlatformNotSupportedException) { }
        }
    }

    private void ClearConnection()
    {
        _connection = null;
        _connected = false;
        _code = null;
        _candidate = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private sealed class Run(string? address)
    {
        public string? Address { get; } = address;
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TcpListener? Listener { get; set; }
        public int BoundPort { get; set; }
        public Task Loop { get; set; } = Task.CompletedTask;
    }
}
