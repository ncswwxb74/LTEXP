using System.Globalization;
using System.Text;

namespace LTEXP.Archive.Writing;

// Emits POSIX ustar headers with a PAX extended header for each member. The PAX size and
// UTF-8 path are authoritative. The destination and source can both be forward-only.
internal static class PaxTar
{
    internal const int BlockSize = 512;
    private static readonly byte[] Zeros = new byte[1024];
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private const long MaxOctalSize = 0x1FFFFFFFF;
    private const long UnixEpochFileTime = 116444736000000000;

    public static long Padding(long length) => (BlockSize - length % BlockSize) % BlockSize;
    public static long PrefixLength(string path, long length, long modified) =>
        checked(2 * BlockSize + AttributeLength(path, length, modified));

    private static long AttributeLength(string path, long length, long modified)
    {
        var size = Utf8.GetByteCount(Attributes(path, length, modified));
        return size + Padding(size);
    }

    public static async ValueTask WritePrefixAsync(Stream destination, int index, string path, long length,
        long modified, CancellationToken ct)
    {
        var attributes = Utf8.GetBytes(Attributes(path, length, modified));
        var time = Math.Clamp((modified - UnixEpochFileTime) / 10_000_000, 0, MaxOctalSize);
        await destination.WriteAsync(Header($"PaxHeaders/{index}", 'x', attributes.Length, time), ct);
        await destination.WriteAsync(attributes, ct);
        await WritePaddingAsync(destination, attributes.Length, ct);
        await destination.WriteAsync(Header($"PaxFiles/{index}", '0', length > MaxOctalSize ? 0 : length, time), ct);
    }

    public static ValueTask WritePaddingAsync(Stream destination, long payloadBytes, CancellationToken ct) =>
        destination.WriteAsync(Zeros.AsMemory(0, (int)Padding(payloadBytes)), ct);

    public static ValueTask FinishAsync(Stream destination, CancellationToken ct) => destination.WriteAsync(Zeros, ct);

    private static string Attributes(string path, long length, long modified) =>
        Record("path", path) + Record("size", length.ToString(CultureInfo.InvariantCulture)) +
        Record("mtime", ((modified - (decimal)UnixEpochFileTime) / 10_000_000m)
            .ToString("0.#######", CultureInfo.InvariantCulture));

    private static string Record(string name, string value)
    {
        string body = $" {name}={value}\n";
        int bodyBytes = Utf8.GetByteCount(body);
        int size = checked(bodyBytes + 1);
        while (true)
        {
            var prefix = size.ToString(CultureInfo.InvariantCulture);
            int actual = checked(bodyBytes + prefix.Length);
            if (actual == size) return prefix + body;
            size = actual;
        }
    }

    private static byte[] Header(string name, char type, long size, long time)
    {
        var header = new byte[BlockSize];
        Encoding.ASCII.GetBytes(name, header);
        Octal(header, 100, 8, 420); // 0644
        Octal(header, 108, 8, 0);
        Octal(header, 116, 8, 0);
        Octal(header, 124, 12, size);
        Octal(header, 136, 12, time);
        header.AsSpan(148, 8).Fill((byte)' ');
        header[156] = (byte)type;
        "ustar\0"u8.CopyTo(header.AsSpan(257));
        "00"u8.CopyTo(header.AsSpan(263));
        Octal(header, 148, 7, header.Sum(value => (int)value));
        return header;
    }

    private static void Octal(byte[] header, int offset, int width, long number) =>
        Encoding.ASCII.GetBytes(Convert.ToString(number, 8).PadLeft(width - 1, '0') + '\0', header.AsSpan(offset, width));
}
