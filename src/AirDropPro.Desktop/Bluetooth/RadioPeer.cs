using AirDropPro.Core;

namespace AirDropPro.Desktop.Bluetooth;

internal sealed class RadioPeer : IPeerStreamTransport
{
    public static PeerStore OpenStore() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirDropPro", "Bluetooth"));

    public static PeerService Create(PeerStore store, string downloads) =>
        new(store, downloads, transport: new RadioPeer());

    public static Task<IReadOnlyList<RadioDevice>> ListDevicesAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Choose the Mac on the Windows laptop.");
        return Task.Run(WindowsRadio.GetPairedDevices);
    }

    public Task<Stream> AcceptAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Start Bluetooth pairing on the Mac.");
        return MacRadio.AcceptAsync(ct);
    }

    public Task<Stream> ConnectAsync(string address, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Connect to the Mac from Windows.");
        return WindowsRadio.ConnectAsync(address, ct);
    }
}
