# AirDropPro

Drop one or more files from Finder or File Explorer onto AirDropPro to send them over Bluetooth to your paired laptop. Files arrive in the receiving user's Downloads folder. Close the window to keep receiving in the Mac menu bar or Windows system tray.

## Build and run

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on each computer. Choose Arm64 for an Apple silicon Mac and the architecture of your Windows laptop. Building on macOS also requires Apple's Command Line Tools for the native Bluetooth helper. If they are missing, run `xcode-select --install` once and finish the installer. Run these commands from the directory containing `AirDropPro.sln`.

```sh
dotnet build AirDropPro.sln -c Release
dotnet run --project src/AirDropPro.Desktop -c Release --no-build
```

On macOS, the Release build creates `src/AirDropPro.Desktop/bin/Release/net10.0/AirDropPro.app`. Double-click **AirDropPro** in Finder to launch it, or copy the whole app to your Applications folder to find it in the app launcher. On Windows, the executable is `AirDropPro.exe`.

You can also open the solution in a .NET 10-compatible IDE and run the desktop project. The first build restores the Avalonia and test packages from NuGet.

## Automatic Bluetooth transfers

1. Open AirDropPro on both laptops. For first-time setup, pair the two laptops in their operating systems' Bluetooth settings.
2. On the Mac, click **Listen for Windows**. Allow Bluetooth access if macOS asks.
3. On Windows, select the paired Mac and click **Connect to Mac**. If you paired it while the list was open, click **Refresh devices**.
4. Compare the codes in the two AirDropPro windows and click **Codes match** on both.
5. Drop a small file on either window, or click the drop area to choose files. Its partner saves each file directly to Downloads. To send a folder, create a ZIP and drop that file.

After that first pairing, the apps remember each other and reconnect when both are running. Windows initiates a Bluetooth Classic RFCOMM connection to the Mac, and both laptops use that connection to send. AirDropPro verifies the pinned device certificates over TLS before accepting files. A sender sees a receipt after the receiver saves the file. Duplicate filenames get a suffix such as `report (1).pdf`.

To stop receiving, quit AirDropPro from its tray or menu-bar icon. Relaunch the app after login to resume receiving with an existing pairing. To remove the remembered AirDropPro pairing, click **Unpair…** on both machines.

## If Bluetooth pairing fails

If Windows lists the Mac but cannot connect, check that both machines are running AirDropPro, the Mac is awake and listening, and macOS has granted Bluetooth access to the app or its launching terminal. The VPN can stay connected throughout.

Both machines need Bluetooth Classic and permission to use the AirDropPro Bluetooth service. Its service UUID is `28eb2fa5-32a4-4c62-947b-ef8c4ad52291`. A managed laptop may restrict Bluetooth services. [Windows Bluetooth service policy](https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-bluetooth)

## Run the tests

```sh
dotnet test AirDropPro.sln -c Release
```

The tests use temporary identities and Downloads directories. They exercise TLS over TCP and over a non-IP duplex pipe, including initial approval, automatic delivery, reconnecting, and unpairing. The pipe test does not require Bluetooth hardware.
