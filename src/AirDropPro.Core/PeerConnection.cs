using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AirDropPro.Core;

// Exactly one reader per connection. Each write holds the wire lock for a complete
// frame (including its file body); the lock is released before awaiting a receipt.
internal sealed class Connection : IDisposable
{
    private const int MaxHeaderSize = 4096;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);
    private readonly TcpClient _socket;
    private readonly SslStream _wire;
    private readonly string _downloads;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _closed;
    private readonly SemaphoreSlim _write = new(1);
    private readonly SemaphoreSlim _outgoing = new(1);
    private readonly TaskCompletionSource _approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sync = new();
    private Receipt? _receipt;
    private long _lastIncomingProgress;
    private long _lastProgressNotice;

    public Connection(TcpClient socket, SslStream wire, string downloads, CancellationToken ct)
    {
        _socket = socket;
        _wire = wire;
        _downloads = downloads;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _closed = _stop.Token;
    }

    public async Task<(string Name, bool Remembered, string Code)> HelloAsync(string name,
        string localPin, string remotePin, bool remembered, bool host, CancellationToken ct)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await WriteFrameAsync(new Frame("hello", Name: name, Nonce: nonce, Remembered: remembered), ct).ConfigureAwait(false);
        var remote = await ReadFrameAsync(ct).ConfigureAwait(false);
        if (remote.Type != "hello" || remote.Version != 1 || string.IsNullOrWhiteSpace(remote.Name) ||
            remote.Name.Length > 128 || remote.Name.Any(char.IsControl) ||
            remote.Nonce?.Length != 32 || !remote.Nonce.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The other laptop sent an incompatible greeting.");

        // The comparison authenticates both device certificates and this specific
        // handshake. Both endpoints must show the same code before either is trusted.
        var identities = host
            ? $"{localPin}:{remotePin}:{nonce}:{remote.Nonce}"
            : $"{remotePin}:{localPin}:{remote.Nonce}:{nonce}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("AirDropPro-v1:" + identities)));
        var code = string.Join(" ", digest[..4], digest[4..8], digest[8..12], digest[12..16]);
        return (remote.Name, remote.Remembered, code);
    }

    public void Confirm() => _approval.TrySetResult();

    public async Task WaitForConfirmationAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var send = ConfirmLocallyAsync(ct);
        var receive = ConfirmRemotelyAsync(ct);
        try
        {
            var first = await Task.WhenAny(send, receive).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await Task.WhenAll(send, receive).ConfigureAwait(false);
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            // Observe both tasks if the other laptop cancels before local approval.
            await Task.WhenAll(send, receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ConfirmLocallyAsync(CancellationToken ct)
    {
        await _approval.Task.WaitAsync(ct).ConfigureAwait(false);
        await WriteFrameAsync(new Frame("confirm"), ct).ConfigureAwait(false);
    }

    private async Task ConfirmRemotelyAsync(CancellationToken ct)
    {
        if ((await ReadFrameAsync(ct).ConfigureAwait(false)).Type != "confirm")
            throw new InvalidDataException("Pairing confirmation was expected.");
    }

    public async Task<string> SendFileAsync(string path, IProgress<double>? progress, CancellationToken ct)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed);
        var token = operation.Token;
        await _outgoing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var size = input.Length;
            var receipt = new Receipt(Guid.NewGuid().ToString("N"));
            await _write.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_sync) _receipt = receipt;
                operation.CancelAfter(IdleLimit);
                await WriteFrameAsync(new Frame("file", Name: Path.GetFileName(path), Length: size, Id: receipt.Id), token)
                    .ConfigureAwait(false);
                var buffer = new byte[65536];
                long count = 0;
                var lastReport = Environment.TickCount64;
                progress?.Report(0);
                while (count < size)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - count)), token)
                        .ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("The source file changed during the transfer.");
                    await _wire.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    operation.CancelAfter(IdleLimit);
                    count += read;
                    if (count < size && Environment.TickCount64 - lastReport >= 100)
                    {
                        progress?.Report((double)count / size);
                        lastReport = Environment.TickCount64;
                    }
                }
                await _wire.FlushAsync(token).ConfigureAwait(false);
            }
            catch { _socket.Dispose(); throw; }
            finally { _write.Release(); }

            try
            {
                operation.CancelAfter(Timeout.InfiniteTimeSpan);
                var saved = await WaitForReceiptAsync(receipt, token).ConfigureAwait(false);
                progress?.Report(1);
                return saved;
            }
            catch { _socket.Dispose(); throw; }
        }
        finally
        {
            lock (_sync) _receipt = null;
            _outgoing.Release();
        }
    }

    private async Task<string> WaitForReceiptAsync(Receipt receipt, CancellationToken ct)
    {
        // The opposite direction may be sending a much larger file on the same
        // connection. Its receipt follows that body, so count incoming progress
        // while waiting rather than placing a wall-clock limit on its file size.
        var started = Environment.TickCount64;
        while (true)
        {
            var lastProgress = Math.Max(started, Volatile.Read(ref _lastIncomingProgress));
            var remaining = IdleLimit - TimeSpan.FromMilliseconds(Environment.TickCount64 - lastProgress);
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("The other laptop did not confirm saving the file.");
            try { return await receipt.Saved.Task.WaitAsync(remaining, ct).ConfigureAwait(false); }
            catch (TimeoutException) when (Volatile.Read(ref _lastIncomingProgress) > lastProgress) { }
        }
    }

    public async Task ReceiveLoopAsync(Action<string> received)
    {
        while (true)
        {
            var frame = await ReadFrameAsync(_closed).ConfigureAwait(false);
            if (!Guid.TryParseExact(frame.Id, "N", out _))
                throw new InvalidDataException("Invalid transfer header.");

            if (frame.Type == "receiving")
            {
                lock (_sync)
                {
                    if (_receipt?.Id != frame.Id)
                        throw new InvalidDataException("Unexpected progress message.");
                }
                Volatile.Write(ref _lastIncomingProgress, Environment.TickCount64);
                continue;
            }
            if (string.IsNullOrWhiteSpace(frame.Name)) throw new InvalidDataException("Missing file name.");
            if (frame.Type == "saved")
            {
                lock (_sync)
                {
                    if (_receipt?.Id != frame.Id || !_receipt.Saved.TrySetResult(frame.Name))
                        throw new InvalidDataException("Unexpected file receipt.");
                }
                continue;
            }
            if (frame.Type != "file" || frame.Length < 0)
                throw new InvalidDataException("Unrecognized transfer request.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed);
            deadline.CancelAfter(IdleLimit);
            using var body = new BodyReader(_wire, deadline, () => ReportIncomingProgressAsync(frame.Id!, deadline.Token));
            var saved = await Downloads.ReceiveAsync(_downloads, frame.Name, frame.Length, body, deadline.Token)
                .ConfigureAwait(false);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            // A large outgoing file may own the wire for longer than a minute.
            // Its own progress deadline guards it while the receipt waits its turn.
            await _write.WaitAsync(_closed).ConfigureAwait(false);
            try
            {
                deadline.CancelAfter(IdleLimit);
                await WriteFrameAsync(new Frame("saved", Name: saved, Id: frame.Id), deadline.Token).ConfigureAwait(false);
            }
            finally { _write.Release(); }
            received(saved);
        }
    }

    private async ValueTask ReportIncomingProgressAsync(string id, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        Volatile.Write(ref _lastIncomingProgress, now);
        // A slow link may still be delivering buffered bytes after the sender's
        // final write. Tell it we are receiving when our own wire is available.
        if (now - _lastProgressNotice < IdleLimit.TotalMilliseconds / 4 || !_write.Wait(0)) return;
        try
        {
            await WriteFrameAsync(new Frame("receiving", Id: id), ct).ConfigureAwait(false);
            _lastProgressNotice = now;
        }
        finally { _write.Release(); }
    }

    private async Task WriteFrameAsync(Frame frame, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (data.Length > MaxHeaderSize) throw new InvalidDataException("Transfer header is too large.");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        await _wire.WriteAsync(prefix, ct).ConfigureAwait(false);
        await _wire.WriteAsync(data, ct).ConfigureAwait(false);
    }

    private async Task<Frame> ReadFrameAsync(CancellationToken ct)
    {
        var prefix = new byte[4];
        // A paired connection can remain idle indefinitely between complete messages.
        await _wire.ReadExactlyAsync(prefix.AsMemory(0, 1), ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IdleLimit);
        await _wire.ReadExactlyAsync(prefix.AsMemory(1), timeout.Token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size is <= 0 or > MaxHeaderSize) throw new InvalidDataException("Invalid transfer header size.");
        var data = new byte[size];
        await _wire.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Frame>(data) ?? throw new InvalidDataException("Missing transfer header.");
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket.Dispose();
        _stop.Dispose();
    }

    private sealed record Frame(string Type, string? Name = null, long Length = 0, string? Id = null,
        string? Nonce = null, bool Remembered = false, int Version = 1);
    private sealed record Receipt(string Id)
    {
        public TaskCompletionSource<string> Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BodyReader(Stream wire, CancellationTokenSource deadline, Func<ValueTask> onProgress) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var count = await wire.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count > 0)
            {
                deadline.CancelAfter(IdleLimit);
                await onProgress().ConfigureAwait(false);
            }
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
