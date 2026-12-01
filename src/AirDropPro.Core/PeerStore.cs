using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AirDropPro.Core;

public sealed record SavedPeer(string Name, string Fingerprint, string? Address);

public sealed class PeerStore : IDisposable
{
    private readonly string _peerFile;

    public PeerStore(string? directory = null)
    {
        directory ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirDropPro");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        _peerFile = Path.Combine(directory, "peer.json");
        Certificate = OpenIdentity(Path.Combine(directory, "identity.pfx"));
    }

    public X509Certificate2 Certificate { get; }

    public SavedPeer? Load()
    {
        try
        {
            var peer = JsonSerializer.Deserialize<SavedPeer>(File.ReadAllBytes(_peerFile));
            if (peer is null)
                throw new InvalidDataException("The saved pairing is empty.");
            Validate(peer);
            return peer;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public void Save(SavedPeer peer)
    {
        Validate(peer);
        WriteAtomically(_peerFile, JsonSerializer.SerializeToUtf8Bytes(peer), replace: true);
    }

    public void Clear() => File.Delete(_peerFile);

    public void Dispose() => Certificate.Dispose();

    private static void Validate(SavedPeer peer)
    {
        if (string.IsNullOrWhiteSpace(peer.Name) || peer.Fingerprint is not { Length: 64 } ||
            !peer.Fingerprint.All(char.IsAsciiHexDigit) ||
            (peer.Address is not null && string.IsNullOrWhiteSpace(peer.Address)))
            throw new InvalidDataException("The saved pairing is invalid.");
    }

    private static X509Certificate2 OpenIdentity(string path)
    {
        if (!File.Exists(path))
        {
            using var key = RSA.Create(3072);
            var request = new CertificateRequest("CN=AirDropPro", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
            {
                new Oid("1.3.6.1.5.5.7.3.1"), // TLS server
                new Oid("1.3.6.1.5.5.7.3.2")  // TLS client
            }, false));
            var now = DateTimeOffset.UtcNow;
            using var identity = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
            byte[] pfx = identity.Export(X509ContentType.Pfx);
            try
            {
                WriteAtomically(path, pfx, replace: false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }

        // Allow the platform TLS provider to acquire and use the imported private key.
        return X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.DefaultKeySet);
    }

    private static void WriteAtomically(string destination, byte[] bytes, bool replace)
    {
        string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(staged, options);
        try
        {
            using (stream)
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (replace)
                File.Move(staged, destination, overwrite: true);
            else
                FilePublication.TryMoveNew(staged, destination); // Concurrent launches use the winning identity.
        }
        finally
        {
            File.Delete(staged);
        }
    }
}
