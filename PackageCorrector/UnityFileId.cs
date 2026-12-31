using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace PackageCorrector;

/// <summary>
/// Pure C# MD4 implementation (RFC 1320), dependency-free and Native AOT safe.
/// </summary>
public static class Md4
{
    public static byte[] HashData(ReadOnlySpan<byte> data)
    {
        byte[] hash = new byte[16];
        HashData(data, hash);
        return hash;
    }

    public static void HashData(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (destination.Length < 16)
        {
            throw new ArgumentException("Destination must be at least 16 bytes.", nameof(destination));
        }

        uint a = 0x67452301;
        uint b = 0xEFCDAB89;
        uint c = 0x98BADCFE;
        uint d = 0x10325476;

        int offset = 0;
        while (data.Length - offset >= 64)
        {
            ProcessBlock(data.Slice(offset, 64), ref a, ref b, ref c, ref d);
            offset += 64;
        }

        Span<byte> tail = stackalloc byte[128];
        tail.Clear();

        int remaining = data.Length - offset;
        data[offset..].CopyTo(tail);
        tail[remaining] = 0x80;

        int paddedLength = remaining < 56 ? 64 : 128;
        BinaryPrimitives.WriteUInt64LittleEndian(tail[(paddedLength - 8)..], (ulong)data.Length * 8UL);

        ProcessBlock(tail[..64], ref a, ref b, ref c, ref d);
        if (paddedLength == 128)
        {
            ProcessBlock(tail.Slice(64, 64), ref a, ref b, ref c, ref d);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[..4], a);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), c);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), d);
    }

    private static void ProcessBlock(ReadOnlySpan<byte> block, ref uint a, ref uint b, ref uint c, ref uint d)
    {
        Span<uint> x = stackalloc uint[16];
        for (int i = 0; i < 16; i++)
        {
            x[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4, 4));
        }

        uint aa = a;
        uint bb = b;
        uint cc = c;
        uint dd = d;

        // Round 1
        a = FF(a, b, c, d, x[0], 3);
        d = FF(d, a, b, c, x[1], 7);
        c = FF(c, d, a, b, x[2], 11);
        b = FF(b, c, d, a, x[3], 19);
        a = FF(a, b, c, d, x[4], 3);
        d = FF(d, a, b, c, x[5], 7);
        c = FF(c, d, a, b, x[6], 11);
        b = FF(b, c, d, a, x[7], 19);
        a = FF(a, b, c, d, x[8], 3);
        d = FF(d, a, b, c, x[9], 7);
        c = FF(c, d, a, b, x[10], 11);
        b = FF(b, c, d, a, x[11], 19);
        a = FF(a, b, c, d, x[12], 3);
        d = FF(d, a, b, c, x[13], 7);
        c = FF(c, d, a, b, x[14], 11);
        b = FF(b, c, d, a, x[15], 19);

        // Round 2
        a = GG(a, b, c, d, x[0], 3);
        d = GG(d, a, b, c, x[4], 5);
        c = GG(c, d, a, b, x[8], 9);
        b = GG(b, c, d, a, x[12], 13);
        a = GG(a, b, c, d, x[1], 3);
        d = GG(d, a, b, c, x[5], 5);
        c = GG(c, d, a, b, x[9], 9);
        b = GG(b, c, d, a, x[13], 13);
        a = GG(a, b, c, d, x[2], 3);
        d = GG(d, a, b, c, x[6], 5);
        c = GG(c, d, a, b, x[10], 9);
        b = GG(b, c, d, a, x[14], 13);
        a = GG(a, b, c, d, x[3], 3);
        d = GG(d, a, b, c, x[7], 5);
        c = GG(c, d, a, b, x[11], 9);
        b = GG(b, c, d, a, x[15], 13);

        // Round 3
        a = HH(a, b, c, d, x[0], 3);
        d = HH(d, a, b, c, x[8], 9);
        c = HH(c, d, a, b, x[4], 11);
        b = HH(b, c, d, a, x[12], 15);
        a = HH(a, b, c, d, x[2], 3);
        d = HH(d, a, b, c, x[10], 9);
        c = HH(c, d, a, b, x[6], 11);
        b = HH(b, c, d, a, x[14], 15);
        a = HH(a, b, c, d, x[1], 3);
        d = HH(d, a, b, c, x[9], 9);
        c = HH(c, d, a, b, x[5], 11);
        b = HH(b, c, d, a, x[13], 15);
        a = HH(a, b, c, d, x[3], 3);
        d = HH(d, a, b, c, x[11], 9);
        c = HH(c, d, a, b, x[7], 11);
        b = HH(b, c, d, a, x[15], 15);

        a += aa;
        b += bb;
        c += cc;
        d += dd;
    }

    private static uint FF(uint a, uint b, uint c, uint d, uint x, int s) =>
        BitOperations.RotateLeft(a + ((b & c) | (~b & d)) + x, s);

    private static uint GG(uint a, uint b, uint c, uint d, uint x, int s) =>
        BitOperations.RotateLeft(a + ((b & c) | (b & d) | (c & d)) + x + 0x5A827999U, s);

    private static uint HH(uint a, uint b, uint c, uint d, uint x, int s) =>
        BitOperations.RotateLeft(a + (b ^ c ^ d) + x + 0x6ED9EBA1U, s);
}

/// <summary>
/// Computes Unity's MonoScript fileID for a type compiled into a managed .dll.
/// Unity hashes the UTF-8 bytes of "s\0\0\0" + namespace + class name with MD4
/// and interprets the first four digest bytes as a little-endian signed 32-bit integer.
/// </summary>
public static class UnityFileId
{
    public const int ScriptFileId = 11500000;

    public static int ComputeDllFileId(string? @namespace, string className)
    {
        string key = "s\0\0\0" + (@namespace ?? string.Empty) + className;
        byte[] bytes = Encoding.UTF8.GetBytes(key);
        Span<byte> digest = stackalloc byte[16];
        Md4.HashData(bytes, digest);
        return BinaryPrimitives.ReadInt32LittleEndian(digest);
    }
}
