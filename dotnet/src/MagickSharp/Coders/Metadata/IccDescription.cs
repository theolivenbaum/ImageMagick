using System.Buffers.Binary;

namespace MagickSharp.Coders.Metadata;

/// <summary>GetICCProperty(): the texts of an ICC profile, chosen as Little CMS does for American English.</summary>
internal static class IccDescription
{
    /// <summary>The description that %[profile:icc] gives.</summary>
    internal static string? Of(ReadOnlySpan<byte> d)
    {
        if (d.Length < 132 || !d[36..].StartsWith("acsp"u8)) return null;
        uint size = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(d), (uint)d.Length), tags = BinaryPrimitives.ReadUInt32BigEndian(d[128..]);
        return size < 132 || tags > 100 ? null : Tag(d[..(int)size], tags, "desc"u8);
    }

    internal static void Load(ImageAttributes a)
    {
        if (!a.Profiles.TryGetValue("icc", out byte[]? profile) && !a.Profiles.TryGetValue("icm", out profile) || profile.Length < 132) return;
        ReadOnlySpan<byte> d = profile;
        if (!d[36..].StartsWith("acsp"u8)) return;
        uint size = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(d), (uint)d.Length), tags = BinaryPrimitives.ReadUInt32BigEndian(d[128..]);
        if (size < 132 || tags > 100) return;
        d = d[..(int)size];
        Set("icc:description", Tag(d, tags, "dscm"u8) ?? Tag(d, tags, "desc"u8));
        Set("icc:manufacturer", Tag(d, tags, "dmnd"u8));
        Set("icc:model", Tag(d, tags, "dmdd"u8));
        Set("icc:copyright", Tag(d, tags, "cprt"u8));

        void Set(string name, string? text)
        {
            if (text is not null) a.Properties[name] = text;
        }
    }

    private static string? Tag(ReadOnlySpan<byte> d, uint tags, ReadOnlySpan<byte> name)
    {
        for (int i = 0; i < tags && 144 + i * 12 <= d.Length; i++)
        {
            ReadOnlySpan<byte> entry = d.Slice(132 + i * 12, 12);
            if (!entry.StartsWith(name)) continue;
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]), size = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (size < 8 || (ulong)offset + size > (ulong)d.Length) continue;
            return Text(d.Slice((int)offset, (int)size));
        }
        return null;
    }

    private static string? Text(ReadOnlySpan<byte> d)
    {
        if (d.StartsWith("text"u8)) return ProfileReader.Text(d[8..]);
        if (d.StartsWith("desc"u8))
        {
            if (d.Length < 12) return null;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
            return length > d.Length - 12 ? null : ProfileReader.Text(d.Slice(12, (int)length));
        }
        if (!d.StartsWith("mluc"u8) || d.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(d[12..]) != 12) return null;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
        int best = -1;
        for (int i = 0; i < count && 28 + i * 12 <= d.Length; i++)
        {
            ReadOnlySpan<byte> entry = d.Slice(16 + i * 12, 12);
            if (entry.StartsWith("enUS"u8))
            {
                best = i;
                break;
            }
            if (best < 0 && entry.StartsWith("en"u8)) best = i;
        }
        best = Math.Max(best, 0);
        if (count == 0 || 28 + best * 12 > d.Length) return null;
        uint bytes = BinaryPrimitives.ReadUInt32BigEndian(d[(20 + best * 12)..]), at = BinaryPrimitives.ReadUInt32BigEndian(d[(24 + best * 12)..]);
        if ((ulong)at + bytes > (ulong)d.Length) return null;
        ReadOnlySpan<byte> wide = d.Slice((int)at, (int)bytes);
        // Little CMS keeps the low byte of each character.
        byte[] narrow = new byte[wide.Length / 2];
        for (int i = 0; i < narrow.Length; i++) narrow[i] = wide[2 * i + 1];
        return ProfileReader.Text(narrow);
    }
}
