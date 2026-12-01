# AirDropPro

Drop files from Finder or File Explorer onto AirDropPro. Both **Bluetooth** and **Wi-Fi** can automatically receive files from a laptop you have paired with AirDropPro. Close the window to keep receiving in the Mac menu bar or Windows system tray. Files arrive in the receiving user's Downloads folder.

## Build and run

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on each computer. Choose Arm64 for an Apple silicon Mac and the architecture of your Windows laptop. Building on macOS also requires Apple's Command Line Tools for the native Bluetooth helper. If they are missing, run `xcode-select --install` once and finish the installer. Run these commands from the directory containing `AirDropPro.sln`.

```sh
dotnet build AirDropPro.sln -c Release
dotnet run --project src/AirDropPro.Desktop -c Release --no-build
```

You can also open the solution in a .NET 10-compatible IDE and run `AirDropPro.Desktop`. The first build restores the Avalonia and test packages from NuGet.

## Automatic Bluetooth transfers

1. Pair the two laptops with each other in the operating systems' Bluetooth settings. Open **Bluetooth** in AirDropPro on both laptops.
2. On the Mac, click **Listen for Windows**. Allow Bluetooth access if macOS asks.
3. On Windows, select the paired Mac and click **Connect to Mac**. If it was paired while the list was open, refresh the list.
4. Compare the codes in the two AirDropPro windows and click **Codes match** on both.
5. Drop a small file on either window. Its partner saves it directly to Downloads. Close the receiving window and send another file to verify background delivery.

After that first pairing, the apps remember each other and reconnect when both are running. Windows initiates a Bluetooth Classic RFCOMM connection to the Mac, and both laptops use that connection to send. AirDropPro verifies the pinned device certificates over TLS before accepting files. A sender sees a receipt after the receiver saves the file. Duplicate filenames get a suffix such as `report (1).pdf`.

To stop receiving, quit AirDropPro from its tray or menu-bar icon. To remove the remembered Bluetooth pairing, use **Unpair…** in the Bluetooth tab on both machines. Relaunch the app after login to resume receiving with an existing pairing. The VPN can stay connected throughout. Both machines need Bluetooth Classic and permission to use the AirDropPro Bluetooth service. Its service UUID is `28eb2fa5-32a4-4c62-947b-ef8c4ad52291`. A managed laptop may restrict Bluetooth services. [Windows Bluetooth service policy](https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-bluetooth)

If Windows lists the Mac but cannot connect, check that both machines have this version of AirDropPro, the Mac is awake and listening in the **Bluetooth** tab, and macOS has granted Bluetooth access to the app or its launching terminal. The **System transfer** tab uses a different Bluetooth service.

## Use the system Bluetooth file-transfer tools

1. Select **System transfer** in AirDropPro on both laptops. Open Bluetooth settings and pair the Mac and the Windows PC with each other. Confirm the operating systems' pairing prompt.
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

The tests use temporary identities and Downloads directories. They exercise TLS over TCP and over a non-IP duplex pipe, including initial approval, automatic delivery, reconnecting, and unpairing. The pipe test does not require Bluetooth hardware.
