using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AirDropPro.Desktop.Bluetooth;

internal sealed record RadioDevice(string Name, string Address)
{
    public override string ToString() => $"{Name} ({Address})";
}

[SupportedOSPlatform("windows")]
internal static class WindowsRadio
{
    // Windows SDK ws2bth.h. All connections use SDP for our registered service,
    // so the Bluetooth stack applies its service policy before opening a channel.
    private const AddressFamily BluetoothFamily = (AddressFamily)32;
    private const ProtocolType Rfcomm = (ProtocolType)3;
    private const SocketOptionLevel RfcommOptions = (SocketOptionLevel)3;
    private const SocketOptionName Authenticate = unchecked((SocketOptionName)0x80000001);
    private const SocketOptionName Encrypt = (SocketOptionName)2;
    private static readonly Guid ServiceId = new("28eb2fa5-32a4-4c62-947b-ef8c4ad52291");

    public static IReadOnlyList<RadioDevice> GetPairedDevices()
    {
        var search = new SearchParameters { Size = Marshal.SizeOf<SearchParameters>(), Authenticated = 1 };
        var info = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
        var devices = new Dictionary<ulong, RadioDevice>();
        const int noMoreItems = 259;
        nint find = BluetoothFindFirstDevice(ref search, ref info);
        if (find == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == noMoreItems) return [];
            throw new IOException("Windows could not list paired devices. Check that Bluetooth is on.", new Win32Exception(error));
        }
        try
        {
            do
            {
                if (info.Authenticated != 0)
                {
                    string address = info.Address.ToString("X12", CultureInfo.InvariantCulture);
                    devices[info.Address] = new RadioDevice(string.IsNullOrWhiteSpace(info.Name) ? "Bluetooth device" : info.Name, address);
                }
            } while (BluetoothFindNextDevice(find, ref info));
            int error = Marshal.GetLastPInvokeError();
            if (error != noMoreItems) throw new Win32Exception(error);
        }
        finally { BluetoothFindDeviceClose(find); }
        return devices.Values.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static async Task<Stream> ConnectAsync(string address, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (address.Length != 12 || !ulong.TryParse(address, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out ulong deviceAddress))
            throw new ArgumentException("Choose a paired Bluetooth device.", nameof(address));

        var paired = await Task.Run(GetPairedDevices, ct).ConfigureAwait(false);
        if (!paired.Any(device => StringComparer.OrdinalIgnoreCase.Equals(device.Address, address)))
            throw new IOException("The selected Mac is no longer paired. Pair it in Windows Bluetooth settings.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        Socket? socket = null;
        try
        {
            socket = new Socket(BluetoothFamily, SocketType.Stream, Rfcomm);
            socket.SetSocketOption(RfcommOptions, Authenticate, 1);
            socket.SetSocketOption(RfcommOptions, Encrypt, 1);
            // The Windows Bluetooth provider supports nonblocking connect. Avoid
            // ConnectEx, a Winsock extension that is not required of this provider.
            socket.Blocking = false;
            try { socket.Connect(new ServiceEndpoint(deviceAddress)); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock)
            {
                while (!socket.Connected)
                {
                    if (socket.Poll(0, SelectMode.SelectError))
                    {
                        int error = (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
                        throw new SocketException(error);
                    }
                    await Task.Delay(100, timeout.Token).ConfigureAwait(false);
                }
            }
            timeout.Token.ThrowIfCancellationRequested();
            socket.Blocking = true;
            var stream = new NetworkStream(socket, ownsSocket: true);
            socket = null;
            return stream;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out connecting to the Mac. Check that AirDropPro is listening over Bluetooth.");
        }
        catch (SocketException ex)
        {
            throw new IOException(ex.SocketErrorCode == SocketError.AccessDenied
                ? "Windows denied the Bluetooth connection. Check the pairing and allowed Bluetooth services."
                : $"Could not reach AirDropPro on the paired Mac. Check that its Bluetooth receiver is running. {ex.Message}", ex);
        }
        finally { socket?.Dispose(); }
    }

    private sealed class ServiceEndpoint(ulong address) : EndPoint
    {
        public override AddressFamily AddressFamily => BluetoothFamily;

        public override SocketAddress Serialize()
        {
            // SOCKADDR_BTH is packed to one byte. A zero port requests SDP resolution.
            var result = new SocketAddress(BluetoothFamily, 30);
            BinaryPrimitives.WriteUInt64LittleEndian(result.Buffer.Span[2..], address);
            ServiceId.TryWriteBytes(result.Buffer.Span[10..26]);
            return result;
        }

        public override EndPoint Create(SocketAddress socketAddress) =>
            new ServiceEndpoint(BinaryPrimitives.ReadUInt64LittleEndian(socketAddress.Buffer.Span[2..]));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SearchParameters
    {
        public int Size, Authenticated, Remembered, Unknown, Connected, Inquire;
        public byte TimeoutMultiplier;
        public nint Radio;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DeviceInfo
    {
        public int Size;
        public ulong Address;
        public uint DeviceClass;
        public int Connected, Remembered, Authenticated;
        public SystemTime LastSeen, LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string? Name;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bthprops.cpl", ExactSpelling = true, SetLastError = true)]
    private static extern nint BluetoothFindFirstDevice(ref SearchParameters search, ref DeviceInfo info);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bthprops.cpl", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(nint find, ref DeviceInfo info);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bthprops.cpl", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(nint find);
}
