using System.Diagnostics;
using System.Text;

namespace AirDropPro.Desktop.Bluetooth;

internal static class MacRadio
{
    public static async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var executable = Path.Combine(AppContext.BaseDirectory, "AirDropPro.BluetoothHost");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Build AirDropPro on this Mac to include the Bluetooth listener.", executable);

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        var process = Process.Start(start) ?? throw new IOException("Could not start the Mac Bluetooth listener.");
        var stream = new RadioStream(process, ct);
        try
        {
            var marker = new byte[1];
            if (await stream.ReadAsync(marker.AsMemory(), ct).ConfigureAwait(false) == 1 && marker[0] == (byte)'+')
                return stream;

            ct.ThrowIfCancellationRequested();
            if (marker[0] == (byte)'!')
            {
                // Only pre-connection diagnostics are text. Once connected, every byte belongs to TLS.
                using var diagnostic = new StreamReader(stream, Encoding.UTF8, false, 256, leaveOpen: true);
                throw new IOException(await diagnostic.ReadLineAsync(ct).ConfigureAwait(false) ?? "Bluetooth listener unavailable.");
            }
            throw new IOException("The Mac Bluetooth listener stopped. Check Bluetooth power and Bluetooth access in System Settings.");
        }
        catch
        {
            stream.Dispose();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private sealed class RadioStream : Stream
    {
        private readonly Process _process;
        private readonly Stream _incoming;
        private readonly Stream _outgoing;
        private readonly CancellationTokenRegistration _cancel;
        private int _disposed;

        public RadioStream(Process process, CancellationToken ct)
        {
            _process = process;
            _incoming = process.StandardOutput.BaseStream;
            _outgoing = process.StandardInput.BaseStream;
            _cancel = ct.Register(Stop);
        }

        private void Stop()
        {
            try { _process.Kill(); }
            catch (InvalidOperationException) { } // Already exited.
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _cancel.Dispose();
                Stop();
                _incoming.Dispose();
                _outgoing.Dispose();
                _process.Dispose();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => _incoming.CanRead;
        public override bool CanWrite => _outgoing.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _outgoing.Flush();
        public override Task FlushAsync(CancellationToken ct) => _outgoing.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => _incoming.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _outgoing.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _incoming.ReadAsync(buffer, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _outgoing.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
