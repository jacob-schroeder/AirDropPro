# AirDropPro

Drop one or more files from Finder or File Explorer onto the AirDropPro window to send them to your paired laptop. Incoming files go into the receiving user's Downloads folder as soon as each transfer finishes. Existing files keep their names, and additional copies get names such as `report (1).pdf`.

## Build and run

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on each computer. Choose Arm64 for an Apple silicon Mac and the architecture of your Windows laptop. Copy the source directory to each computer and run these commands from the directory containing `AirDropPro.sln`.

```sh
dotnet build AirDropPro.sln -c Release
dotnet run --project src/AirDropPro.Desktop -c Release --no-build
```

You can also open the solution in a .NET 10-compatible IDE and run `AirDropPro.Desktop`. The first build restores the Avalonia and test packages from NuGet.

## Pair the laptops

1. On the Mac, select **Host on this laptop**. Leave the window open and note the Wi-Fi address shown there.
2. On Windows, enter that address and select **Join host**. The default port is TCP 45873.
3. Compare the code displayed on the two screens. Select **Codes match** on **both** laptops when the codes match.
4. Drag a small file onto either window. Look in **Downloads on the other laptop**. You can also click the drop area to select files.

Windows initiates the encrypted connection. Both directions use that connection, so only the host accepts incoming network connections. Keep the apps running to receive files. Closing the window hides it in the macOS menu bar or Windows notification area. Use the icon to show the window or quit. After you launch the apps again, they reconnect using the saved address and device identities.

The app streams regular files over the local network. For a folder, create a ZIP and drop that file. Each device generates its own identity in its user application data directory. Copy only the source when setting up the second computer.

## If the devices cannot connect

With the Mac hosting and the VPN connected, run this in Windows PowerShell, replacing the example address with the Mac's Wi-Fi address.

```powershell
Test-NetConnection 192.168.1.42 -Port 45873
```

A successful TCP test means Windows can reach the listening port. If it fails, check the address, that the Mac is hosting and awake, and whether its firewall permits AirDropPro to receive connections. Guest Wi-Fi isolation and the work VPN's local-network policy can also prevent a connection. Use a network path permitted by your organization. This version uses Wi-Fi or Ethernet and requires direct IP connectivity.

If the Mac's address changes, use **Unpair…** on both devices and pair again with the new address.

## Run the tests

```sh
dotnet test AirDropPro.sln -c Release
```

The transfer tests use temporary identities and Downloads directories with real TLS connections over loopback.
