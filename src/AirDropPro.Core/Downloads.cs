using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace AirDropPro.Core;

public static class Downloads
{
    private static readonly Guid WindowsDownloads = new("374DE290-123F-4565-9164-39C4925E467B");
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"
    };

    public static string GetDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            int result = SHGetKnownFolderPath(in WindowsDownloads, 0, IntPtr.Zero, out var pointer);
            try
            {
                if (result == 0 && Marshal.PtrToStringUni(pointer) is { Length: > 0 } path)
                    return path;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);

    public static async Task<string> ReceiveAsync(
        string directory, string fileName, long length, Stream source, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ct.ThrowIfCancellationRequested();
        string name = SafeName(fileName);
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, $".airdroppro-{Guid.NewGuid():N}.part");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var output = new FileStream(staged, options);
        try
        {
            await using (output)
            {
                byte[] buffer = new byte[64 * 1024];
                long remaining = length;
                while (remaining > 0)
                {
                    int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct);
                    if (count == 0)
                        throw new EndOfStreamException("The transfer ended before the complete file arrived.");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    remaining -= count;
                }
            }
            ct.ThrowIfCancellationRequested();
            return Publish(staged, directory, name);
        }
        finally
        {
            File.Delete(staged);
        }
    }

    private static string SafeName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(['/', '\\']) >= 0)
            throw new InvalidDataException("Expected a single file name.");
        string name = new string(fileName.Select(c => char.IsControl(c) || "<>:\"|?*".Contains(c) ? '_' : c).ToArray())
            .TrimEnd(' ', '.');
        if (name.Length == 0)
            throw new InvalidDataException("The incoming file needs a name.");
        string firstPart = name.Split('.', 2)[0].TrimEnd(' ');
        return ReservedNames.Contains(firstPart) ? "_" + name : name;
    }

    private static string Publish(string staged, string directory, string name)
    {
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : "";
        for (int index = 0; ; index++)
        {
            string suffix = index == 0 ? "" : " (" + index.ToString(CultureInfo.InvariantCulture) + ")";
            // Keep complete Unicode characters within a portable 255-byte file-name limit.
            string ext = FitUtf8(extension, 255 - suffix.Length - stem.EnumerateRunes().First().Utf8SequenceLength);
            string prefix = FitUtf8(stem, 255 - suffix.Length - Encoding.UTF8.GetByteCount(ext));
            string candidate = prefix + suffix + ext;
            string path = Path.Combine(directory, candidate);
            if (FilePublication.TryMoveNew(staged, path))
                return candidate;
        }
    }

    private static string FitUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;

        int bytes = 0, chars = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maxBytes) break;
            bytes += rune.Utf8SequenceLength;
            chars += rune.Utf16SequenceLength;
        }
        return value[..chars];
    }
}

internal static class FilePublication
{
    internal static bool TryMoveNew(string staged, string destination)
    {
        if (OperatingSystem.IsMacOS())
        {
            // File.Move(..., overwrite: false) on Unix may check then rename. Request an atomic exclusion.
            const uint renameExclusive = 4;
            if (renamex_np(staged, destination, renameExclusive) == 0)
                return true;
            int error = Marshal.GetLastPInvokeError();
            if (error == 17) return false; // EEXIST
            throw new IOException($"Could not save {Path.GetFileName(destination)}: {Marshal.GetPInvokeErrorMessage(error)}");
        }
        try
        {
            File.Move(staged, destination, overwrite: false);
            return true;
        }
        catch (IOException) when (Path.Exists(destination))
        {
            return false;
        }
        catch (UnauthorizedAccessException) when (Directory.Exists(destination))
        {
            return false;
        }
    }

    [DllImport("libSystem.B.dylib", SetLastError = true)]
    private static extern int renamex_np(string source, string destination, uint flags);
}
