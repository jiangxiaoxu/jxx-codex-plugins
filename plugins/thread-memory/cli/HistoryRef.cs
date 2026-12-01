using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;

namespace ThreadMemoryCli;

internal sealed record HistoryRef(
    string SegmentId, long Line, string Proof, string Kind, int? Index, int? Start = null, int? End = null)
{
    private const string Prefix = "r2_";
    private const string LowerHex = "0123456789abcdef";
    private const int SegmentSize = 8;
    private const int ProofSize = 12;
    private const int FixedSize = 1 + SegmentSize + ProofSize;
    private const int MaxSize = FixedSize + 9 + 3 * 5;
    private const byte IndexFlag = 0x10;
    private const byte RangeFlag = 0x20;

    // The array position is the kind's wire value. Additional bits describe its selectors.
    private static readonly (string Name, byte Flags)[] Kinds =
    [
        ("record", 0), ("transcript", 0), ("hit", IndexFlag | RangeFlag), ("field", IndexFlag | RangeFlag),
        ("input", 0), ("output", 0), ("image", IndexFlag), ("audio", IndexFlag),
    ];

    internal static HistoryRef FromRow(HistoryRow row, string kind = "record", int? index = null, int? start = null, int? end = null) =>
        new(row.Segment.Id, row.Line, ComputeProof(row.Offset, row.Digest), kind, index, start, end);

    internal static string ComputeProof(long offset, ReadOnlySpan<char> digest)
    {
        ReadOnlySpan<byte> domain = "thread-memory-ref-r2\0"u8;
        Span<byte> input = stackalloc byte[domain.Length + sizeof(long) + ProofSize];
        domain.CopyTo(input);
        BinaryPrimitives.WriteInt64LittleEndian(input[domain.Length..], offset);
        WriteHexBytes(digest, input[(domain.Length + sizeof(long))..]);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, hash);
        return Convert.ToHexStringLower(hash[..ProofSize]);
    }

    public override string ToString()
    {
        int kind = KindIndex(Kind);
        if (kind < 0 || Line < 1)
            throw new InvalidOperationException("Invalid rollout reference location or kind.");
        byte flags = Kinds[kind].Flags;
        if (Index.HasValue != ((flags & IndexFlag) != 0) || Start.HasValue != ((flags & RangeFlag) != 0) ||
            End.HasValue != Start.HasValue || Index is < 0 || Start is < 0 || End < Start)
            throw new InvalidOperationException("Invalid rollout reference selectors.");

        Span<byte> bytes = stackalloc byte[MaxSize];
        bytes[0] = (byte)(kind | flags);
        WriteHexBytes(SegmentId, bytes.Slice(1, SegmentSize));
        WriteHexBytes(Proof, bytes.Slice(1 + SegmentSize, ProofSize));
        int position = FixedSize;
        WriteUnsigned(bytes, ref position, Line);
        if (Index is int index)
            WriteUnsigned(bytes, ref position, index);
        if (Start is int start && End is int end)
        {
            WriteUnsigned(bytes, ref position, start);
            WriteUnsigned(bytes, ref position, end - start);
        }

        Span<char> token = stackalloc char[Prefix.Length + Base64Url.GetEncodedLength(MaxSize)];
        Prefix.AsSpan().CopyTo(token);
        int encoded = Base64Url.EncodeToChars(bytes[..position], token[Prefix.Length..]);
        return new string(token[..(Prefix.Length + encoded)]);
    }

    internal static HistoryRef Parse(string token) => token.StartsWith(Prefix, StringComparison.Ordinal)
        ? ParseCompact(token.AsSpan(Prefix.Length)) : ParseLegacy(token.AsSpan());

    private static HistoryRef ParseCompact(ReadOnlySpan<char> token)
    {
        Span<char> encoded = stackalloc char[Base64Url.GetEncodedLength(MaxSize)];
        Span<byte> buffer = stackalloc byte[MaxSize];
        if (token.Length > encoded.Length ||
            Base64Url.DecodeFromChars(token, buffer, out _, out int length) != OperationStatus.Done ||
            length <= FixedSize)
            throw InvalidReference();
        ReadOnlySpan<byte> bytes = buffer[..length];
        int encodedLength = Base64Url.EncodeToChars(bytes, encoded);
        if (!token.SequenceEqual(encoded[..encodedLength]))
            throw InvalidReference();

        int kind = bytes[0] & 0x0f;
        if (kind >= Kinds.Length || bytes[0] != (kind | Kinds[kind].Flags))
            throw InvalidReference();
        byte flags = Kinds[kind].Flags;
        int position = FixedSize;
        long line = ReadUnsigned(bytes, ref position, long.MaxValue);
        if (line == 0)
            throw InvalidReference();
        int? index = null, start = null, end = null;
        if ((flags & IndexFlag) != 0)
            index = (int)ReadUnsigned(bytes, ref position, int.MaxValue);
        if ((flags & RangeFlag) != 0)
        {
            start = (int)ReadUnsigned(bytes, ref position, int.MaxValue);
            end = start.Value + (int)ReadUnsigned(bytes, ref position, int.MaxValue - start.Value);
        }
        if (position != bytes.Length)
            throw InvalidReference();
        return new HistoryRef(Convert.ToHexStringLower(bytes.Slice(1, SegmentSize)), line,
            Convert.ToHexStringLower(bytes.Slice(1 + SegmentSize, ProofSize)), Kinds[kind].Name, index, start, end);
    }

    private static HistoryRef ParseLegacy(ReadOnlySpan<char> token)
    {
        Span<Range> parts = stackalloc Range[10];
        int count = token.Split(parts, ':');
        if (count is not (6 or 7 or 9) || !token[parts[0]].SequenceEqual("r1") ||
            !IsLowerHex(token[parts[1]], SegmentSize) || !IsLowerHex(token[parts[4]], ProofSize) ||
            !TryLegacyHex(token[parts[2]], out long line) || line < 1 ||
            !TryLegacyHex(token[parts[3]], out long offset) || offset < 0)
            throw InvalidReference();

        int kind = KindIndex(token[parts[5]]);
        if (kind < 0)
            throw InvalidReference();
        byte flags = Kinds[kind].Flags;
        int? index = null, start = null, end = null;
        if ((flags & IndexFlag) != 0)
        {
            if (count < 7 || !TryLegacyDecimal(token[parts[6]], out int selected))
                throw new CliInputException("Invalid record field reference.");
            index = selected;
        }
        if ((flags & RangeFlag) != 0)
        {
            if (count != 9 || !TryLegacyDecimal(token[parts[7]], out int first) ||
                !TryLegacyDecimal(token[parts[8]], out int last) || last < first)
                throw new CliInputException("Invalid record reference character range.");
            start = first;
            end = last;
        }
        else if (count != (index.HasValue ? 7 : 6))
            throw InvalidReference();

        return new HistoryRef(token[parts[1]].ToString(), line, ComputeProof(offset, token[parts[4]]),
            Kinds[kind].Name, index, start, end);
    }

    private static int KindIndex(ReadOnlySpan<char> name)
    {
        for (int index = 0; index < Kinds.Length; index++)
            if (name.SequenceEqual(Kinds[index].Name))
                return index;
        return -1;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> text, int bytes) =>
        text.Length == bytes * 2 && !text.ContainsAnyExcept(LowerHex);

    private static bool TryLegacyHex(ReadOnlySpan<char> text, out long value) =>
        long.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
        && text.Length <= 16 && (text.Length == 1 || text[0] != '0') && !text.ContainsAnyExcept(LowerHex);

    private static bool TryLegacyDecimal(ReadOnlySpan<char> text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
        && (text.Length == 1 || text[0] != '0') && !text.ContainsAnyExcept("0123456789");

    private static void WriteHexBytes(ReadOnlySpan<char> source, Span<byte> destination)
    {
        if (source.Length != destination.Length * 2 ||
            Convert.FromHexString(source, destination, out _, out _) != OperationStatus.Done)
            throw new InvalidOperationException("Invalid rollout reference hex data.");
    }

    // Unsigned LEB128, with the shortest representation required on input.
    private static void WriteUnsigned(Span<byte> bytes, ref int position, long value)
    {
        while (value >= 0x80)
        {
            bytes[position++] = (byte)(0x80 | (value & 0x7f));
            value >>= 7;
        }
        bytes[position++] = (byte)value;
    }

    private static long ReadUnsigned(ReadOnlySpan<byte> bytes, ref int position, long maximum)
    {
        long value = 0;
        for (int shift = 0; shift < 63 && position < bytes.Length; shift += 7)
        {
            byte next = bytes[position++];
            value |= (long)(next & 0x7f) << shift;
            if ((next & 0x80) == 0)
            {
                if (value > maximum || (shift != 0 && next == 0))
                    break;
                return value;
            }
        }
        throw InvalidReference();
    }

    private static CliInputException InvalidReference() =>
        new("Invalid record reference. Request a fresh reference.");
}
