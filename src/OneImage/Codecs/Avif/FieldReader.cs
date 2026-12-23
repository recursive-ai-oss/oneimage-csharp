using System.Buffers.Binary;

namespace OneImage.Codecs.Avif;

/// <summary>Big-endian fields read from a box body. Reading past the end is a format error.</summary>
internal ref struct FieldReader
{
    private ReadOnlySpan<byte> _rest;

    public FieldReader(ReadOnlySpan<byte> data) => _rest = data;

    public readonly int Remaining => _rest.Length;

    public readonly ReadOnlySpan<byte> Rest => _rest;

    public ReadOnlySpan<byte> Bytes(int count)
    {
        if ((uint)count > (uint)_rest.Length)
        {
            throw new ImageFormatException("AVIF box is too short.");
        }

        ReadOnlySpan<byte> head = _rest[..count];
        _rest = _rest[count..];
        return head;
    }

    public void Skip(int count) => Bytes(count);

    public byte U8() => Bytes(1)[0];

    public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Bytes(2));

    public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Bytes(4));

    public ulong U64() => BinaryPrimitives.ReadUInt64BigEndian(Bytes(8));

    /// <summary>An unsigned field of 0, 2, 4 or 8 bytes.</summary>
    public ulong UInt(int size) => size switch
    {
        0 => 0,
        2 => U16(),
        4 => U32(),
        8 => U64(),
        _ => throw new ImageFormatException("AVIF field size is invalid."),
    };

    /// <summary>The version and flags that start a "full box".</summary>
    public (int Version, int Flags) FullBox()
    {
        uint v = U32();
        return ((int)(v >> 24), (int)(v & 0xFFFFFF));
    }
}
