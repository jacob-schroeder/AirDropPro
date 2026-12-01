using System.Diagnostics;

namespace AirDropPro.Desktop.Bluetooth;

internal static class BluetoothTransfer
{
    public static Task SendAsync(IReadOnlyList<string> paths)
    {
        if (OperatingSystem.IsMacOS())
            return MacBluetooth.SendAsync(paths);
        if (OperatingSystem.IsWindows())
        {
            // Shell drop targets run on the desktop UI's OLE apartment.
            WindowsBluetooth.Send(paths);
            return Task.CompletedTask;
        }
        throw Unsupported();
    }

    public static Task OpenReceiverAsync()
    {
        if (OperatingSystem.IsMacOS())
            return MacBluetooth.OpenSharingSettingsAsync();
        if (OperatingSystem.IsWindows())
        {
            WindowsBluetooth.OpenWizard();
            return Task.CompletedTask;
        }
        throw Unsupported();
    }

    public static Task OpenPairingSettingsAsync()
    {
        if (OperatingSystem.IsMacOS())
            return MacBluetooth.OpenPairingSettingsAsync();
        if (OperatingSystem.IsWindows())
        {
            using var settings = Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
            return Task.CompletedTask;
        }
        throw Unsupported();
    }

    private static PlatformNotSupportedException Unsupported() =>
        new("Bluetooth file transfer is available on Windows and macOS.");
}
