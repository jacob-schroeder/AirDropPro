namespace AirDropPro.Core;

/// <summary>A duplex connection that carries the same authenticated session as the LAN transport.</summary>
public interface IPeerStreamTransport
{
    Task<Stream> AcceptAsync(CancellationToken cancellationToken);
    Task<Stream> ConnectAsync(string address, CancellationToken cancellationToken);
}
