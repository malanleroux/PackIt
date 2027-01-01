using System.Text;

namespace PackIt.Cli;

/// <summary>Reads a password that a file or another program gives.</summary>
internal static class PasswordFile
{
    private const int Most = 64 * 1024;

    /// <summary>The first line. What comes after it does not count, because most programs end a text with a new line.</summary>
    /// <param name="old">For text that is not UTF-8. Null takes the character set that older Windows programs save files in.</param>
    public static string Read(Stream stream, Encoding? old, CancellationToken token)
    {
        var bytes = new List<byte>();
        var buffer = new byte[4096];
        while (!HasLine(bytes))
        {
            // Reading from another program waits for as long as it likes, so a cancel does not wait for that.
            var read = Task.Run(() => stream.Read(buffer, 0, buffer.Length), token).WaitAsync(token).GetAwaiter().GetResult();
            if (read == 0) break;
            bytes.AddRange(buffer.AsSpan(0, read));
            if (bytes.Count > Most) throw new IOException(T("The password is too long. Is this the right file?"));
        }
        var password = Decode([.. bytes], old).Split('\r', '\n')[0];
        return password.Length > 0 ? password : throw new IOException(T("There is no password in the first line."));
    }

    // Windows PowerShell 5.1 saves files as UTF-16.
    private static bool IsUtf16(ReadOnlySpan<byte> bytes) => bytes is [0xFF, 0xFE, ..];

    private static bool HasLine(List<byte> bytes)
    {
        var all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes);
        return IsUtf16(all) ? all.Length % 2 == 0 && System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(all).Contains('\n') : all.Contains((byte)'\n');
    }

    private static string Decode(byte[] bytes, Encoding? old)
    {
        if (IsUtf16(bytes)) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return (old ?? Encoding.GetEncoding(0)).GetString(bytes);
        }
    }
}
