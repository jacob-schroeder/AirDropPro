using System.Diagnostics;
using System.Security.Cryptography;
using AirDropPro.Core;
using Xunit;

namespace AirDropPro.Tests;

public sealed class TransferTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("AirDropPro-tests-").FullName;

    [Fact]
    public async Task PairedLaptopsSendInBothDirectionsAndReconnectAfterRestart()
    {
        var hostDownloads = Path.Combine(_root, "host", "Downloads");
        var joinDownloads = Path.Combine(_root, "join", "Downloads");
        using var hostStore = new PeerStore(Path.Combine(_root, "host", "identity"));
        using var joinStore = new PeerStore(Path.Combine(_root, "join", "identity"));
        var file = Path.Combine(_root, "sample.bin");
        var empty = Path.Combine(_root, "empty.txt");
        var data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 17);
        await File.WriteAllBytesAsync(file, data);
        await File.WriteAllTextAsync(empty, string.Empty);
        int port;
        await using (var host = new PeerService(hostStore, hostDownloads, "Mac", 0))
        await using (var join = new PeerService(joinStore, joinDownloads, "Windows"))
        {
            await host.StartAsync();
            await join.StartAsync();
            await host.HostAsync();
            port = host.ListeningPort;
            await join.JoinAsync($"127.0.0.1:{port}").WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => host.PairingCode != null && join.PairingCode != null, "pairing codes");
            Assert.Equal(host.PairingCode, join.PairingCode);
            Assert.False(host.CanSend);
            Assert.False(join.CanSend);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConfirmPairingAsync("stale comparison"));
            await host.ConfirmPairingAsync(host.PairingCode!);
            Assert.False(host.CanSend);
            Assert.False(join.CanSend);
            await join.ConfirmPairingAsync(join.PairingCode!);
            await UntilAsync(() => host.CanSend && join.CanSend, "both confirmations");
            Assert.Equal("Windows", host.PeerName);
            Assert.Equal("Mac", join.PeerName);

            // Both endpoints must be able to write while the other is sending.
            await Task.WhenAll(join.SendFileAsync(file), host.SendFileAsync(file)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(hostDownloads, "sample.bin")));
            Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(joinDownloads, "sample.bin")));
            await host.SendFileAsync(empty).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(joinDownloads, "empty.txt")));
        }

        // Exercise startup from the on-disk identities, with the client launching first.
        using var reopenedJoin = new PeerStore(Path.Combine(_root, "join", "identity"));
        using var reopenedHost = new PeerStore(Path.Combine(_root, "host", "identity"));
        await using var restartedJoin = new PeerService(reopenedJoin, joinDownloads, "Windows");
        await using var restartedHost = new PeerService(reopenedHost, hostDownloads, "Mac", port);
        var joinStart = restartedJoin.StartAsync();
        await restartedHost.StartAsync();
        await joinStart;
        await UntilAsync(() => restartedHost.CanSend && restartedJoin.CanSend, "automatic reconnection");
        Assert.Null(restartedJoin.PairingCode);
        await restartedJoin.SendFileAsync(file).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(hostDownloads, "sample (1).bin")));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(hostDownloads, "sample.bin")));
    }

    [Fact]
    public async Task HostRequiresThePreviouslyConfirmedIdentity()
    {
        using var hostStore = new PeerStore(Path.Combine(_root, "mac"));
        using var trustedStore = new PeerStore(Path.Combine(_root, "windows"));
        using var otherStore = new PeerStore(Path.Combine(_root, "other"));
        var downloads = Path.Combine(_root, "Downloads");
        await using var host = new PeerService(hostStore, downloads, "Mac", 0);
        await host.HostAsync();
        string address = $"127.0.0.1:{host.ListeningPort}";
        await using (var trusted = new PeerService(trustedStore, downloads, "Windows"))
        {
            await trusted.JoinAsync(address);
            await UntilAsync(() => host.PairingCode != null && trusted.PairingCode != null, "initial pairing");
            await Task.WhenAll(host.ConfirmPairingAsync(), trusted.ConfirmPairingAsync());
            await UntilAsync(() => host.CanSend && trusted.CanSend, "paired connection");
        }
        await UntilAsync(() => !host.Connected, "peer disconnection");
        await using var other = new PeerService(otherStore, downloads, "Windows");
        var error = await Record.ExceptionAsync(() => other.JoinAsync(address).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.NotNull(error);
        Assert.IsNotType<TimeoutException>(error);
        Assert.Null(host.PairingCode);
        Assert.False(host.CanSend);
        Assert.False(other.CanSend);
        Assert.Null(otherStore.Load());
        Assert.Equal(trustedStore.Certificate.GetCertHashString(HashAlgorithmName.SHA256), hostStore.Load()?.Fingerprint);
    }

    [Fact]
    public async Task InterruptedReceiveLeavesDownloadsUnchanged()
    {
        var folder = Path.Combine(_root, "Downloads");
        Directory.CreateDirectory(folder);
        var oldFile = Path.Combine(folder, "notes.txt");
        await File.WriteAllTextAsync(oldFile, "earlier copy");
        using var shortStream = new MemoryStream(new byte[] { 42 });
        await Assert.ThrowsAnyAsync<IOException>(() =>
            Downloads.ReceiveAsync(folder, "notes.txt", 5, shortStream, CancellationToken.None));
        Assert.Equal(new[] { oldFile }, Directory.GetFiles(folder));
        Assert.Equal("earlier copy", await File.ReadAllTextAsync(oldFile));
    }

    [Fact]
    public async Task ConcurrentReceivesKeepBothCopies()
    {
        var folder = Path.Combine(_root, "Downloads");
        using var first = new MemoryStream(new byte[] { 1 });
        using var second = new MemoryStream(new byte[] { 2 });
        var files = await Task.WhenAll(
            Downloads.ReceiveAsync(folder, "notes.txt", 1, first, CancellationToken.None),
            Downloads.ReceiveAsync(folder, "notes.txt", 1, second, CancellationToken.None));
        Assert.Equal(2, files.Distinct().Count());
        Assert.Equal((byte)1, (await File.ReadAllBytesAsync(Path.Combine(folder, files[0]))).Single());
        Assert.Equal((byte)2, (await File.ReadAllBytesAsync(Path.Combine(folder, files[1]))).Single());
    }

    private static async Task UntilAsync(Func<bool> condition, string expected)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"Timed out waiting for {expected}.");
            await Task.Delay(25);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
