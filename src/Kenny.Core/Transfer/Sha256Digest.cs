using System.Buffers;
using System.Runtime.InteropServices;

namespace Kenny.Core.Transfer;

/// <summary>A SHA-256 as 32 bytes in place, so a set of a million digests stays small.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Sha256Digest(ulong A, ulong B, ulong C, ulong D)
{
    static readonly SearchValues<char> s_hex = SearchValues.Create("0123456789abcdef");

    public static Sha256Digest Parse(string hex) =>
        TryParse(hex, out var digest) ? digest : throw new FormatException("Expected a lowercase SHA-256.");

    public static bool TryParse(ReadOnlySpan<char> hex, out Sha256Digest digest)
    {
        digest = default;
        if (hex.Length != 64 || hex.ContainsAnyExcept(s_hex))
            return false;
        Span<ulong> parts = stackalloc ulong[4];
        for (var i = 0; i < parts.Length; i++)
            parts[i] = ulong.Parse(hex.Slice(i * 16, 16), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture);
        digest = new(parts[0], parts[1], parts[2], parts[3]);
        return true;
    }

    public override string ToString() => $"{A:x16}{B:x16}{C:x16}{D:x16}";
}
