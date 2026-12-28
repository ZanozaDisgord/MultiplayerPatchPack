using System.IO.Compression;

namespace MapSimLod;

internal static partial class MapSnapshot
{
    internal static byte[] Gzip(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(raw, 0, raw.Length);
        return output.ToArray();
    }

    internal static byte[] Gunzip(byte[] packed)
    {
        using var input = new MemoryStream(packed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    internal static string PackText(byte[] packed) => Convert.ToBase64String(packed);

    internal static byte[] UnpackText(string text) => Convert.FromBase64String(text);
}
