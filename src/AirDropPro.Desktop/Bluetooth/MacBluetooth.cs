using System.Diagnostics;

namespace AirDropPro.Desktop.Bluetooth;

internal static class MacBluetooth
{
    public static Task SendAsync(IReadOnlyList<string> absolutePaths)
    {
        ArgumentNullException.ThrowIfNull(absolutePaths);
        if (absolutePaths.Count == 0)
            throw new ArgumentException("Choose at least one file to send.", nameof(absolutePaths));

        var arguments = new List<string> { "-b", "com.apple.BluetoothFileExchange" };
        foreach (string path in absolutePaths)
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new IOException($"Bluetooth File Exchange needs an existing local file: {path}");
            arguments.Add(path);
        }
        return OpenAsync(arguments, "Bluetooth File Exchange");
    }

    public static Task OpenSharingSettingsAsync() =>
        OpenAsync(["x-apple.systempreferences:com.apple.Sharing-Settings.extension"], "Sharing settings");

    public static Task OpenPairingSettingsAsync() =>
        OpenAsync(["x-apple.systempreferences:com.apple.BluetoothSettings"], "Bluetooth settings");

    private static async Task OpenAsync(IReadOnlyList<string> arguments, string destination)
    {
        var start = new ProcessStartInfo("/usr/bin/open")
        {
            UseShellExecute = false,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException($"Could not start {destination}.");
        var error = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"Could not open {destination}. {error.Trim()}".TrimEnd());
    }
}
