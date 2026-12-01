# AirDropPro

Drop files from Finder or File Explorer onto AirDropPro. Choose **Wi-Fi** for automatic transfers to a paired laptop, or **Bluetooth** to send through the operating system's Bluetooth file-transfer tool. Bluetooth works without a local IP address.

## Build and run

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on each computer. Choose Arm64 for an Apple silicon Mac and the architecture of your Windows laptop. Copy the source directory to each computer and run these commands from the directory containing `AirDropPro.sln`.

```sh
dotnet build AirDropPro.sln -c Release
dotnet run --project src/AirDropPro.Desktop -c Release --no-build
```

You can also open the solution in a .NET 10-compatible IDE and run `AirDropPro.Desktop`. The first build restores the Avalonia and test packages from NuGet.

## Try Bluetooth while the VPN is connected

1. Select **Bluetooth** in AirDropPro on both laptops. Open Bluetooth settings and pair the Mac and the Windows PC with each other. Confirm the operating systems' pairing prompt. The Wi-Fi host address and AirDropPro's Wi-Fi comparison code apply only to Wi-Fi.
2. Prepare the receiver before dropping files on the sender. For the first test, use a small text file.

| Direction | Prepare the receiver | Send |
| --- | --- | --- |
| Mac → Windows | On Windows, open the Bluetooth file-transfer wizard from AirDropPro, choose **Receive files**, and wait for a connection. | Drop the file onto AirDropPro on the Mac and select the PC in **Bluetooth File Exchange**. At the end, choose your **Downloads** folder and **Finish** on Windows. |
| Windows → Mac | On the Mac, open Sharing settings from AirDropPro and turn on **Bluetooth Sharing**. Choose **Ask What to Do** for incoming items and set the folder to **Downloads**. | Drop the file onto AirDropPro on Windows and select the Mac in the Bluetooth wizard. If Windows cannot take a dropped selection, open the wizard, choose **Send files**, and browse to the file. Accept the incoming transfer on the Mac. |

The system utility shows the transfer result. To receive again on Windows, start **Receive files** again. On the Mac, **Accept and Save** can save incoming Bluetooth files automatically. This is a system-wide Bluetooth Sharing preference and applies to other senders too. A work laptop can allow Bluetooth accessories while restricting Bluetooth file transfers. If Windows reports that file transfer is disabled by policy, your IT team can confirm which transfer methods are available. [Windows file transfer](https://support.microsoft.com/en-us/windows/hardware/bluetooth/send-and-receive-files-over-bluetooth-in-windows) · [Mac Bluetooth Sharing](https://support.apple.com/guide/mac-help/mchlp1673/mac)

## Pair over Wi-Fi

1. On the Mac, select **Host on this laptop**. Leave the window open and note the Wi-Fi address shown there.
2. On Windows, enter that address and select **Join host**. The default port is TCP 45873.
3. Compare the code displayed on the two screens. Select **Codes match** on **both** laptops when the codes match.
4. Drag a small file onto either window. Look in **Downloads on the other laptop**. You can also click the drop area to select files.

Windows initiates the encrypted connection. Both directions use that connection, so only the host accepts incoming network connections. Keep the apps running to receive files. Closing the window hides it in the macOS menu bar or Windows notification area. Use the icon to show the window or quit. After you launch the apps again, they reconnect using the saved address and device identities.

Wi-Fi mode streams regular files directly to the receiving user's Downloads folder. Existing files keep their names, and additional copies get names such as `report (1).pdf`. For a folder, create a ZIP and drop that file. Each device generates its own identity in its user application data directory. Copy only the source when setting up the second computer.

## If Wi-Fi pairing fails

With the Mac hosting and the VPN connected, run this in Windows PowerShell, replacing the example address with the Mac's Wi-Fi address.

```powershell
Test-NetConnection 192.168.1.42 -Port 45873
```

A successful TCP test means Windows can reach the listening port. If it fails, check the address, that the Mac is hosting and awake, and whether its firewall permits AirDropPro to receive connections. Guest Wi-Fi isolation and the work VPN's local-network policy can also prevent a connection. Bluetooth uses the radios directly and has its own device pairing and file-transfer settings.

If the Mac's address changes, use **Unpair…** on both devices and pair again with the new address.

## Run the tests

```sh
dotnet test AirDropPro.sln -c Release
```

The transfer tests use temporary identities and Downloads directories with real TLS connections over loopback.
