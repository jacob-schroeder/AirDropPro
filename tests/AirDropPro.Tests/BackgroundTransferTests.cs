using System.Diagnostics;
using System.IO.Pipes;
using AirDropPro.Core;
using Xunit;

namespace AirDropPro.Tests;

public sealed class BackgroundTransferTests
{
    [Fact]
    public async Task NonIpPeerReceivesBothWaysAndResumesWithoutAnotherApproval()
    {
        var temp = Directory.CreateTempSubdirectory("AirDropPro-radio-");
        try
        {
            var radio = new PipeTransport();
            string macDownloads = Path.Combine(temp.FullName, "mac", "Downloads");
            string pcDownloads = Path.Combine(temp.FullName, "pc", "Downloads");
            using var macStore = new PeerStore(Path.Combine(temp.FullName, "mac", "identity"));
            using var pcStore = new PeerStore(Path.Combine(temp.FullName, "pc", "identity"));
            await using var mac = new PeerService(macStore, macDownloads, "Mac", transport: radio);
            await mac.HostAsync();
            Assert.True(mac.IsHosting);
            Assert.Equal(0, mac.ListeningPort);
            string sample = Path.Combine(temp.FullName, "notes.txt");
            await File.WriteAllTextAsync(sample, "Bluetooth sample");

            await using (var pc = new PeerService(pcStore, pcDownloads, "Windows", transport: radio))
            {
                await pc.JoinAsync(PipeTransport.Address).WaitAsync(TimeSpan.FromSeconds(15));
                await WaitUntil(() => mac.PairingCode is not null && pc.PairingCode is not null);
                Assert.Equal(mac.PairingCode, pc.PairingCode);
                await Assert.ThrowsAsync<InvalidOperationException>(() => mac.SendFileAsync(sample));
                await mac.ConfirmPairingAsync(mac.PairingCode);
                await pc.ConfirmPairingAsync(pc.PairingCode);
                await WaitUntil(() => pc.Connected && mac.Connected);
                await Task.WhenAll(pc.SendFileAsync(sample), mac.SendFileAsync(sample)).WaitAsync(TimeSpan.FromSeconds(15));
                foreach (var folder in new[] { pcDownloads, macDownloads })
                    Assert.Equal("Bluetooth sample", await File.ReadAllTextAsync(Path.Combine(folder, "notes.txt")));
            }
            await WaitUntil(() => !mac.Connected);
            Assert.Equal(PipeTransport.Address, pcStore.Load()?.Address);
            await using var reopened = new PeerService(pcStore, pcDownloads, "Windows", transport: radio);
            await reopened.StartAsync();
            await WaitUntil(() => reopened.Connected && mac.Connected);
            Assert.Null(reopened.PairingCode);
            await mac.SendFileAsync(sample).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("Bluetooth sample", await File.ReadAllTextAsync(Path.Combine(pcDownloads, "notes (1).txt")));
            await mac.ForgetAsync();
            Assert.Null(macStore.Load());
            Assert.False(mac.IsHosting);
            Assert.False(mac.CanSend);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        var start = Stopwatch.StartNew();
        while (!predicate())
        {
            Assert.True(start.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting for peer state.");
            await Task.Delay(20);
        }
    }

    // An OS pipe exercises full-duplex streams with no TCP listener, IP address or radio.
    private sealed class PipeTransport : IPeerStreamTransport
    {
        public const string Address = "AA:BB:CC:DD:EE:FF";
        private readonly string _pipe = "AirDropPro-" + Guid.NewGuid().ToString("N");

        public async Task<Stream> AcceptAsync(CancellationToken ct)
        {
            var server = new NamedPipeServerStream(_pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await server.WaitForConnectionAsync(ct); return server; }
            catch { server.Dispose(); throw; }
        }

        public async Task<Stream> ConnectAsync(string address, CancellationToken ct)
        {
            Assert.Equal(Address, address);
            var client = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await client.ConnectAsync(ct); return client; }
            catch { client.Dispose(); throw; }
        }
    }
}
