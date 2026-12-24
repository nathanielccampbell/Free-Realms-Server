using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Evergrove.Wire;

/// <summary>
/// Collects packet bytes in one growing array; every number is written little-endian.
/// </summary>
public sealed class WireWriter
{
    private byte[] _buffer;
    private int _length;

    /// <summary>
    /// Starts with an array of at least the given capacity; throws
    /// <see cref="ArgumentOutOfRangeException"/> when the capacity is below 1.
    /// </summary>
    public WireWriter(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _buffer = new byte[capacity];
    }

    /// <summary>How many bytes have been written.</summary>
    public int Length => _length;

    /// <summary>The written bytes, without copying.</summary>
    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    /// <summary>A copy of the written bytes.</summary>
    public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

    /// <summary>Forgets what was written but keeps the array for reuse.</summary>
    public void Reset() => _length = 0;

    /// <summary>Writes one byte.</summary>
    public void U8(byte value)
    {
        Ensure(1);
        _buffer[_length] = value;
        _length++;
    }

    /// <summary>Writes one byte: 1 for true, 0 for false.</summary>
    public void Bool(bool value) => U8(value ? (byte)1 : (byte)0);

    /// <summary>Writes two bytes.</summary>
    public void I16(short value)
    {
        BinaryPrimitives.WriteInt16LittleEndian(Reserve(2), value);
        _length += 2;
    }

    /// <summary>Writes two bytes.</summary>
    public void U16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
        _length += 2;
    }

    /// <summary>Writes four bytes.</summary>
    public void I32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);
        _length += 4;
    }

    /// <summary>Writes four bytes.</summary>
    public void U32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        _length += 4;
    }

    /// <summary>Writes eight bytes.</summary>
    public void I64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);
        _length += 8;
    }

    /// <summary>Writes eight bytes.</summary>
    public void U64(ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        _length += 8;
    }

    /// <summary>Writes four bytes, IEEE 754.</summary>
    public void F32(float value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(Reserve(4), value);
        _length += 4;
    }

    /// <summary>Writes eight bytes, IEEE 754.</summary>
    public void F64(double value)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(Reserve(8), value);
        _length += 8;
    }

    /// <summary>
    /// Writes the UTF-8 byte count as an I32 and then those bytes; null and "" write only the 0.
    /// Throws <see cref="ArgumentException"/> and writes nothing at all when the text needs more
    /// than <paramref name="maxBytes"/> bytes.
    /// </summary>
    public void Text(string? value, int maxBytes = int.MaxValue)
    {
        if (string.IsNullOrEmpty(value))
        {
            I32(0);
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount > maxBytes)
        {
            throw new ArgumentException(
                $"The text needs {byteCount} UTF-8 bytes, more than the {maxBytes} allowed.",
                nameof(value));
        }

        I32(byteCount);
        _length += Encoding.UTF8.GetBytes(value, Reserve(byteCount));
    }

    /// <summary>Writes the bytes as they are, with no length in front.</summary>
    public void Raw(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(Reserve(bytes.Length));
        _length += bytes.Length;
    }

    /// <summary>Writes the byte count as an I32 and then the bytes.</summary>
    public void Blob(ReadOnlySpan<byte> bytes)
    {
        I32(bytes.Length);
        Raw(bytes);
    }

    /// <summary>Writes X, Y and Z as F32; W is left out.</summary>
    public void Vec3(Vector4 value)
    {
        F32(value.X);
        F32(value.Y);
        F32(value.Z);
    }

    /// <summary>Writes X, Y, Z and W as F32.</summary>
    public void Vec4(Vector4 value)
    {
        F32(value.X);
        F32(value.Y);
        F32(value.Z);
        F32(value.W);
    }

    /// <summary>Writes X, Y and Z as F32; W is left out.</summary>
    public void Quat3(Quaternion value)
    {
        F32(value.X);
        F32(value.Y);
        F32(value.Z);
    }

    /// <summary>Writes X, Y, Z and W as F32.</summary>
    public void Quat4(Quaternion value)
    {
        F32(value.X);
        F32(value.Y);
        F32(value.Z);
        F32(value.W);
    }

    /// <summary>Writes whole seconds since 1970-01-01 00:00 UTC as an I64.</summary>
    public void UnixTime(DateTimeOffset value) => I64(value.ToUnixTimeSeconds());

    /// <summary>Writes the item count as an I32 and then each item in order.</summary>
    public void List<T>(IReadOnlyCollection<T> items, Action<WireWriter, T> writeItem)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(writeItem);

        I32(items.Count);
        foreach (T item in items)
        {
            writeItem(this, item);
        }
    }

    /// <summary>Makes room for <paramref name="count"/> more bytes and returns that free space.</summary>
    private Span<byte> Reserve(int count)
    {
        Ensure(count);
        return _buffer.AsSpan(_length, count);
    }

    /// <summary>Grows the array, at least doubling it, until <paramref name="extra"/> bytes fit.</summary>
    private void Ensure(int extra)
    {
        if (_buffer.Length - _length >= extra)
        {
            return;
        }

        int capacity = _buffer.Length;
        while (capacity < int.MaxValue && capacity - _length < extra)
        {
            capacity = capacity > int.MaxValue / 2 ? int.MaxValue : capacity * 2;
        }

        Array.Resize(ref _buffer, capacity);
    }
}

/// <summary>
/// Reads one item of a list; returns false when the bytes are not a valid item.
/// </summary>
public delegate bool ReadItem<T>(ref WireReader reader, out T item);

/// <summary>
/// Reads little-endian values from packet bytes. No read ever throws because of the bytes, and a
/// read that returns false leaves the position exactly where it was before the call.
/// </summary>
public ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    /// <summary>Reads from the given bytes, starting at the first one.</summary>
    public WireReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    /// <summary>How many bytes have not been read yet.</summary>
    public int Remaining => _data.Length - _position;

    /// <summary>True when nothing is left to read.</summary>
    public bool AtEnd => _position >= _data.Length;

    /// <summary>Reads one byte.</summary>
    public bool U8(out byte value)
    {
        if (!TrySlice(1, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = bytes[0];
        _position += 1;
        return true;
    }

    /// <summary>Reads one byte: 0 is false and every other value is true.</summary>
    public bool Bool(out bool value)
    {
        if (!TrySlice(1, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = bytes[0] != 0;
        _position += 1;
        return true;
    }

    /// <summary>Reads two bytes.</summary>
    public bool I16(out short value)
    {
        if (!TrySlice(2, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadInt16LittleEndian(bytes);
        _position += 2;
        return true;
    }

    /// <summary>Reads two bytes.</summary>
    public bool U16(out ushort value)
    {
        if (!TrySlice(2, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        _position += 2;
        return true;
    }

    /// <summary>Reads four bytes.</summary>
    public bool I32(out int value)
    {
        if (!TrySlice(4, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        _position += 4;
        return true;
    }

    /// <summary>Reads four bytes.</summary>
    public bool U32(out uint value)
    {
        if (!TrySlice(4, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        _position += 4;
        return true;
    }

    /// <summary>Reads eight bytes.</summary>
    public bool I64(out long value)
    {
        if (!TrySlice(8, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        _position += 8;
        return true;
    }

    /// <summary>Reads eight bytes.</summary>
    public bool U64(out ulong value)
    {
        if (!TrySlice(8, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        _position += 8;
        return true;
    }

    /// <summary>Reads four bytes, IEEE 754.</summary>
    public bool F32(out float value)
    {
        if (!TrySlice(4, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
        _position += 4;
        return true;
    }

    /// <summary>Reads eight bytes, IEEE 754.</summary>
    public bool F64(out double value)
    {
        if (!TrySlice(8, out ReadOnlySpan<byte> bytes))
        {
            value = default;
            return false;
        }

        value = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
        _position += 8;
        return true;
    }

    /// <summary>
    /// Reads an I32 length and then that many UTF-8 bytes; bytes that are not valid UTF-8 become
    /// U+FFFD. A length below 0, above <paramref name="maxBytes"/> or above what is left is not a
    /// valid value.
    /// </summary>
    public bool Text(out string value, int maxBytes = 65535)
    {
        value = string.Empty;
        if (!TryPeekLength(out int length) || length < 0 || length > maxBytes || length > Remaining - 4)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(_data.Slice(_position + 4, length));
        _position += 4 + length;
        return true;
    }

    /// <summary>
    /// Returns a slice of the data without copying; a negative count or more than is left is not a
    /// valid value.
    /// </summary>
    public bool Raw(int count, out ReadOnlySpan<byte> bytes)
    {
        if (!TrySlice(count, out bytes))
        {
            return false;
        }

        _position += count;
        return true;
    }

    /// <summary>
    /// Reads an I32 length and then that many bytes; the same limits as <see cref="Text"/>.
    /// </summary>
    public bool Blob(out ReadOnlySpan<byte> bytes, int maxBytes = 65535)
    {
        bytes = ReadOnlySpan<byte>.Empty;
        if (!TryPeekLength(out int length) || length < 0 || length > maxBytes || length > Remaining - 4)
        {
            return false;
        }

        bytes = _data.Slice(_position + 4, length);
        _position += 4 + length;
        return true;
    }

    /// <summary>Reads X, Y and Z as F32; W becomes 1. Needs all twelve bytes or nothing is read.</summary>
    public bool Vec3(out Vector4 value)
    {
        value = default;
        if (Remaining < 12)
        {
            return false;
        }

        value = new Vector4(ReadF32(0), ReadF32(4), ReadF32(8), 1f);
        _position += 12;
        return true;
    }

    /// <summary>Reads X, Y, Z and W as F32. Needs all sixteen bytes or nothing is read.</summary>
    public bool Vec4(out Vector4 value)
    {
        value = default;
        if (Remaining < 16)
        {
            return false;
        }

        value = new Vector4(ReadF32(0), ReadF32(4), ReadF32(8), ReadF32(12));
        _position += 16;
        return true;
    }

    /// <summary>Reads X, Y and Z as F32; W becomes 0. Needs all twelve bytes or nothing is read.</summary>
    public bool Quat3(out Quaternion value)
    {
        value = default;
        if (Remaining < 12)
        {
            return false;
        }

        value = new Quaternion(ReadF32(0), ReadF32(4), ReadF32(8), 0f);
        _position += 12;
        return true;
    }

    /// <summary>Reads X, Y, Z and W as F32. Needs all sixteen bytes or nothing is read.</summary>
    public bool Quat4(out Quaternion value)
    {
        value = default;
        if (Remaining < 16)
        {
            return false;
        }

        value = new Quaternion(ReadF32(0), ReadF32(4), ReadF32(8), ReadF32(12));
        _position += 16;
        return true;
    }

    /// <summary>
    /// Reads an I32 count and then that many items. A count below 0 or above <paramref name="maxItems"/>,
    /// or any item for which <paramref name="readItem"/> returns false, is not a valid value; the whole
    /// list is then empty and the position is back where the count was. Memory is only ever reserved
    /// for items that have actually been read, never for the counted amount.
    /// </summary>
    public bool List<T>(ReadItem<T> readItem, int maxItems, out List<T> items)
    {
        ArgumentNullException.ThrowIfNull(readItem);

        items = new List<T>();
        if (!TryPeekLength(out int count) || count < 0 || count > maxItems)
        {
            return false;
        }

        int start = _position;
        _position += 4;

        for (int i = 0; i < count; i++)
        {
            if (!readItem(ref this, out T item))
            {
                _position = start;
                items.Clear();
                return false;
            }

            items.Add(item);
        }

        return true;
    }

    /// <summary>Returns the next <paramref name="count"/> bytes without moving past them.</summary>
    private bool TrySlice(int count, out ReadOnlySpan<byte> bytes)
    {
        if (count < 0 || _data.Length - _position < count)
        {
            bytes = ReadOnlySpan<byte>.Empty;
            return false;
        }

        bytes = _data.Slice(_position, count);
        return true;
    }

    /// <summary>Reads the I32 that starts a counted value without moving past it.</summary>
    private bool TryPeekLength(out int length)
    {
        if (!TrySlice(4, out ReadOnlySpan<byte> bytes))
        {
            length = 0;
            return false;
        }

        length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        return true;
    }

    /// <summary>Reads an F32 at an offset from the current position; the caller has checked the bytes.</summary>
    private float ReadF32(int offset) => BinaryPrimitives.ReadSingleLittleEndian(_data.Slice(_position + offset, 4));
}
