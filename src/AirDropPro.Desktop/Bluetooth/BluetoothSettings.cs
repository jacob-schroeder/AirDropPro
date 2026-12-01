using System.Diagnostics;

namespace AirDropPro.Desktop.Bluetooth;

internal static class BluetoothSettings
{
    public static async Task OpenAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            using var settings = Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
            return;
        }

        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Bluetooth pairing is available on macOS and Windows.");

        var start = new ProcessStartInfo("/usr/bin/open")
        {
            ArgumentList = { "x-apple.systempreferences:com.apple.BluetoothSettings" },
            UseShellExecute = false,
            RedirectStandardError = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not open Bluetooth settings.");
        var error = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"Could not open Bluetooth settings. {error.Trim()}".TrimEnd());
    }
}
