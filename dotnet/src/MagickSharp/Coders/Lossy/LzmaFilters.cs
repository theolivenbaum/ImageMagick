using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The filters of .xz files that make jumps in machine code easier to compress: they store where a jump goes instead of how
/// far. These undo that, as liblzma's "simple" coders do. Bytes at the end that are too few for an instruction stay.
/// </summary>
internal static class LzmaFilters
{
    internal const int X86 = 4, PowerPc = 5, Ia64 = 6, Arm = 7, ArmThumb = 8, Sparc = 9, Arm64 = 10;

    /// <summary>No filter looks further ahead than that.</summary>
    internal const int Ahead = 16;

    internal static bool IsKnown(int id) => id is >= X86 and <= Arm64;

    /// <summary>What the start offset must be a multiple of.</summary>
    internal static int Alignment(int id) => id switch { X86 => 1, ArmThumb => 2, Ia64 => 16, _ => 4 };

    internal static void Undo(int id, uint start, Span<byte> data)
    {
        switch (id)
        {
            case X86: UndoX86(start, data); break;
            case Ia64: UndoIa64(start, data); break;
            case ArmThumb: UndoArmThumb(start, data); break;
            default:
                for (uint at = start; data.Length >= 4; data = data[4..], at += 4)
                {
                    Cancel(at);
                    switch (id)
                    {
                        case PowerPc:
                        {
                            uint code = BinaryPrimitives.ReadUInt32BigEndian(data);
                            if ((code & 0xFC000003) == 0x48000001) BinaryPrimitives.WriteUInt32BigEndian(data, 0x48000001 | (code & 0x03FFFFFC) - at & 0x03FFFFFC);
                            break;
                        }
                        case Arm:
                        {
                            uint code = BinaryPrimitives.ReadUInt32LittleEndian(data);
                            if (code >> 24 == 0xEB) BinaryPrimitives.WriteUInt32LittleEndian(data, 0xEB000000 | ((code & 0xFFFFFF) << 2) - (at + 8) >> 2 & 0xFFFFFF);
                            break;
                        }
                        case Sparc:
                        {
                            uint code = BinaryPrimitives.ReadUInt32BigEndian(data);
                            if (code >> 22 is not (0x100 or 0x1FF)) break;
                            uint to = (code << 2) - at >> 2;
                            BinaryPrimitives.WriteUInt32BigEndian(data, (0 - (to >> 22 & 1) << 22 & 0x3FFFFFFF) | to & 0x3FFFFF | 0x40000000);
                            break;
                        }
                        default:
                        {
                            uint code = BinaryPrimitives.ReadUInt32LittleEndian(data);
                            if (code >> 26 == 0x25) BinaryPrimitives.WriteUInt32LittleEndian(data, 0x94000000 | code - (at >> 2) & 0x03FFFFFF);
                            else if ((code & 0x9F000000) == 0x90000000)
                            {
                                uint page = code >> 29 & 3 | code >> 3 & 0x1FFFFC;
                                if ((page + 0x20000 & 0x1C0000) != 0) break;
                                page -= at >> 12;
                                BinaryPrimitives.WriteUInt32LittleEndian(data, code & 0x9000001F | (page & 3) << 29 | (page & 0x3FFFC) << 3 | 0 - (page & 0x20000) & 0xE00000);
                            }
                            break;
                        }
                    }
                }
                break;
        }
    }

    private static void Cancel(uint at) { if ((at & 0xFFFFC) == 0) Cancellation.Check(); }

    private static void UndoArmThumb(uint start, Span<byte> data)
    {
        for (int i = 0; i + 4 <= data.Length; i += 2)
        {
            Cancel((uint)i);
            uint code = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            if ((code & 0xF800F800) != 0xF800F000) continue;
            uint to = (code & 0x7FF) << 11 | code >> 16 & 0x7FF;
            to = (to << 1) - (start + (uint)i + 4) >> 1;
            BinaryPrimitives.WriteUInt32LittleEndian(data[i..], 0xF800F000 | to >> 11 & 0x7FF | (to & 0x7FF) << 16);
            i += 2;
        }
    }

    private static void UndoIa64(uint start, Span<byte> data)
    {
        // Which of the three instructions of a bundle can be jumps.
        ReadOnlySpan<byte> slots = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 4, 6, 6, 0, 0, 7, 7, 4, 4, 0, 0, 4, 4, 0, 0];
        for (int i = 0; i + 16 <= data.Length; i += 16)
        {
            Cancel((uint)i);
            int mask = slots[data[i] & 0x1F];
            for (int slot = 0, bit = 5; slot < 3; slot++, bit += 41)
            {
                if ((mask >> slot & 1) == 0) continue;
                Span<byte> place = data.Slice(i + (bit >> 3), 6);
                ulong all = BinaryPrimitives.ReadUInt32LittleEndian(place) | (ulong)BinaryPrimitives.ReadUInt16LittleEndian(place[4..]) << 32, code = all >> (bit & 7);
                if ((code >> 37 & 0xF) != 5 || (code >> 9 & 7) != 0) continue;
                uint to = (uint)(code >> 13 & 0xFFFFF) | (uint)(code >> 36 & 1) << 20;
                to = (to << 4) - (start + (uint)i) >> 4;
                code = code & ~(0x8FFFFFUL << 13) | (ulong)(to & 0xFFFFF) << 13 | (ulong)(to & 0x100000) << 16;
                all = all & (1UL << (bit & 7)) - 1 | code << (bit & 7);
                BinaryPrimitives.WriteUInt32LittleEndian(place, (uint)all);
                BinaryPrimitives.WriteUInt16LittleEndian(place[4..], (ushort)(all >> 32));
            }
        }
    }

    /// <summary>x86_code(): the opcodes E8 and E9, unless one just before could have been the jump as well.</summary>
    private static void UndoX86(uint start, Span<byte> data)
    {
        ReadOnlySpan<byte> allowed = [1, 1, 1, 0, 1, 0, 0, 0], number = [0, 1, 2, 2, 3, 3, 3, 3];
        uint mask = 0;
        int last = -5, i = 0;
        while (i + 5 <= data.Length)
        {
            int n = data[i..^4].IndexOfAny((byte)0xE8, (byte)0xE9);
            if (n < 0) return;
            i += n;
            Cancellation.Check();
            int offset = i - last;
            last = i;
            if (offset > 5) mask = 0;
            else for (; offset > 0; offset--) mask = (mask & 0x77) << 1;
            byte high = data[i + 4];
            if (high is 0 or 0xFF && mask >> 1 < 0x10 && allowed[(int)(mask >> 1 & 7)] != 0)
            {
                uint from = BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 1)..]), to;
                while (true)
                {
                    to = from - (start + (uint)i + 5);
                    if (mask == 0) break;
                    int shift = number[(int)(mask >> 1)] * 8;
                    if ((byte)(to >> 24 - shift) is not (0 or 0xFF)) break;
                    from = to ^ (uint)((1UL << 32 - shift) - 1);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(data[(i + 1)..], to & 0xFFFFFF | 0 - (to >> 24 & 1) << 24);
                i += 5;
                mask = 0;
            }
            else
            {
                i++;
                mask |= high is 0 or 0xFF ? 0x11u : 1u;
            }
        }
    }
}

/// <summary>CRC-64 as .xz files have it: the ECMA-182 polynomial with the bits of bytes reversed.</summary>
internal static class LzmaCrc64
{
    private static readonly ulong[] s_table = Table();

    private static ulong[] Table()
    {
        ulong[] t = new ulong[8 * 256];
        for (int i = 0; i < t.Length; i++)
        {
            ulong c = i < 256 ? (ulong)i : t[i - 256];
            if (i < 256) for (int k = 0; k < 8; k++) c = c >> 1 ^ ((c & 1) != 0 ? 0xC96C5795D7870F42 : 0);
            else c = t[(int)(c & 0xFF)] ^ c >> 8;
            t[i] = c;
        }
        return t;
    }

    internal static ulong Of(ReadOnlySpan<byte> s)
    {
        ReadOnlySpan<ulong> t = s_table.AsSpan(0, 2048);
        ulong c = ulong.MaxValue;
        for (; s.Length >= 8; s = s[8..])
        {
            c ^= BinaryPrimitives.ReadUInt64LittleEndian(s);
            c = t[0x700 + (int)(c & 0xFF)] ^ t[0x600 + (int)(c >> 8 & 0xFF)] ^ t[0x500 + (int)(c >> 16 & 0xFF)] ^ t[0x400 + (int)(c >> 24 & 0xFF)]
                ^ t[0x300 + (int)(c >> 32 & 0xFF)] ^ t[0x200 + (int)(c >> 40 & 0xFF)] ^ t[0x100 + (int)(c >> 48 & 0xFF)] ^ t[(int)(c >> 56)];
        }
        foreach (byte b in s) c = t[(int)((c ^ b) & 0xFF)] ^ c >> 8;
        return ~c;
    }
}
