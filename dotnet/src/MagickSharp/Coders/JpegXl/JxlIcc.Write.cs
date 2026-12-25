// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers.Binary;
using System.Text;

namespace MagickSharp.Coders.JpegXl;

internal static partial class JxlIcc
{
    /// <summary>WriteICC().</summary>
    internal static void Write(JxlBitWriter w, byte[] icc)
    {
        byte[] data = Encode(icc);
        w.U64((ulong)data.Length);
        using JxlTokens tokens = new();
        tokens.Reserve(data.Length);
        for (int i = 0; i < data.Length; i++) tokens.Add(Context(i, i > 0 ? data[i - 1] : (byte)0, i > 1 ? data[i - 2] : (byte)0), data[i]);
        using JxlEntropyCode code = JxlEntropyCode.Build(new() { Copies = JxlCopies.Matches }, Contexts, [tokens], w, out _);
        code.Write(tokens.Span, w);
    }

    private static void AddVarInt(List<byte> to, ulong v)
    {
        for (; v > 127; v >>= 7) to.Add((byte)(v | 128));
        to.Add((byte)v);
    }

    private static uint U32(ReadOnlySpan<byte> icc, long at) => at < 0 || at + 4 > icc.Length ? 0 : BinaryPrimitives.ReadUInt32BigEndian(icc[(int)at..]);

    private static string TagAt(ReadOnlySpan<byte> icc, long at) => at < 0 || at + 4 > icc.Length ? "    " : Encoding.Latin1.GetString(icc.Slice((int)at, 4));

    /// <summary>PredictICC(): sizes, commands and data that make the profile.</summary>
    private static byte[] Encode(ReadOnlySpan<byte> icc)
    {
        List<byte> result = [], commands = [], data = [];
        int size = icc.Length;
        AddVarInt(result, (ulong)size);
        byte[] header = PredictedHeader((uint)size);
        for (int i = 0; i < HeaderSize && i < size; i++)
        {
            PredictHeader(icc, header, i);
            data.Add((byte)(icc[i] - header[i]));
        }
        if (size <= HeaderSize)
        {
            AddVarInt(result, 0);
            result.AddRange(data);
            return result.ToArray();
        }
        Dictionary<long, (long Start, long Size)> tags = [];
        int pos = HeaderSize;
        if (pos + 4 <= size) EncodeTags(icc, ref pos, commands, data, tags);
        commands.Add(0);

        string tag = "";
        long tagStart = 0, tagSize = 0, table = 0;
        int done = pos;
        while (pos <= size)
        {
            int before = pos;
            List<byte> newCommands = [], newData = [];
            if (pos > tagStart + tagSize) tag = "";
            bool zeros = pos + 8 <= size && U32(icc, pos + 4) == 0;
            if (pos + 4 <= size && tags.TryGetValue(pos, out var entry))
            {
                tag = TagAt(icc, pos);
                (tagStart, tagSize) = entry;
                if (zeros && pos + tagSize <= size && tagSize > 8)
                {
                    int count = (int)tagSize - 8;
                    if (tag == "mluc")
                    {
                        newCommands.Add(16 + 3);
                        newCommands.Add(2);
                        AddVarInt(newCommands, (ulong)count);
                        newData.AddRange(Unshuffle(icc.Slice(pos + 8, count).ToArray(), 2));
                        pos += 8 + count;
                    }
                    else if (tag == "curv" && count > 16)
                    {
                        newCommands.Add(16 + 5);
                        pos += 8;
                        AddPrediction(icc, ref pos, 1, 2, 2, count, newCommands, newData);
                    }
                }
            }
            if (tag is "mAB " or "mBA ")
            {
                if (pos + 12 < size && U32(icc, pos + 4) == 0 && TagAt(icc, pos) is "curv" or "vcgt")
                {
                    long count = U32(icc, pos + 8) * 2L;
                    if (count > 16 && pos + 12 + count <= size)
                    {
                        pos += 12;
                        before = pos;
                        AddPrediction(icc, ref pos, 1, 2, 2, (int)count, newCommands, newData);
                    }
                }
                if (pos == tagStart + 24 && pos + 4 < size) table = tagStart + U32(icc, pos);
                if (pos == table && table + 16 < size)
                {
                    int inputs = icc[(int)tagStart + 8], outputs = icc[(int)tagStart + 9], width = icc[pos + 16], stride = width * outputs;
                    long count = stride;
                    for (int i = 0; i < inputs && pos + i < size && count < size; i++) count *= icc[pos + i];
                    if (width is 1 or 2 && count > 64 && pos + count <= size && pos > stride * 4)
                        AddPrediction(icc, ref pos, 1, width, stride, (int)count, newCommands, newData);
                }
            }
            if (newCommands.Count == 0 && tag == "gbd " && pos == tagStart + 8 && pos + tagSize - 8 <= size && tagSize > 8)
                AddPrediction(icc, ref pos, 0, 4, 4, (int)tagSize - 8, newCommands, newData);
            if (newCommands.Count == 0 && zeros)
            {
                string type = TagAt(icc, pos);
                int known = Array.IndexOf(Types, type);
                if (type == "XYZ " && pos + 20 <= size)
                {
                    newCommands.Add(10);
                    newData.AddRange(icc.Slice(pos + 8, 12));
                    pos += 20;
                }
                else if (known >= 0)
                {
                    newCommands.Add((byte)(16 + known));
                    pos += 8;
                }
            }
            if (newCommands.Count > 0 || pos == size)
            {
                if (done < before)
                {
                    commands.Add(1);
                    AddVarInt(commands, (ulong)(before - done));
                    data.AddRange(icc[done..before]);
                }
                commands.AddRange(newCommands);
                data.AddRange(newData);
                done = pos;
            }
            if (newCommands.Count == 0) pos++;
        }
        AddVarInt(result, (ulong)commands.Count);
        result.AddRange(commands);
        result.AddRange(data);
        return result.ToArray();
    }

    private static void EncodeTags(ReadOnlySpan<byte> icc, ref int pos, List<byte> commands, List<byte> data, Dictionary<long, (long, long)> tags)
    {
        uint count = U32(icc, pos);
        pos += 4;
        AddVarInt(commands, count + 1ul);
        ulong previousStart = HeaderSize + count * 12ul, previousSize = 0;
        for (uint i = 0; i < count && pos + 12 <= icc.Length; i++)
        {
            string tag = TagAt(icc, pos);
            uint start = U32(icc, pos + 4), size = U32(icc, pos + 8);
            tags[start] = (start, size);
            pos += 12;
            int known = Array.IndexOf(Tags, tag), code = known < 0 ? 1 : known + 4;
            if (pos + 24 < icc.Length && count - i > 2)
            {
                string second = TagAt(icc, pos), third = TagAt(icc, pos + 12);
                uint start2 = U32(icc, pos + 4), size2 = U32(icc, pos + 8), start3 = U32(icc, pos + 16), size3 = U32(icc, pos + 20);
                if (tag == "rTRC" && second == "gTRC" && third == "bTRC" && start2 == start && start3 == start && size2 == size && size3 == size) code = 2;
                if (tag == "rXYZ" && second == "gXYZ" && third == "bXYZ" && size == 20 && size2 == 20 && size3 == 20
                    && start2 == start + 20ul && start3 == start + 40ul) code = 3;
                if (code is 2 or 3)
                {
                    if (code == 3)
                    {
                        tags[start2] = (start2, size2);
                        tags[start3] = (start3, size3);
                    }
                    pos += 24;
                    i += 2;
                }
            }
            ulong predictedSize = tag is "rXYZ" or "gXYZ" or "bXYZ" or "kXYZ" or "wtpt" or "bkpt" or "lumi" ? 20 : previousSize;
            bool hasStart = previousStart + previousSize != start, hasSize = predictedSize != size;
            commands.Add((byte)(code | (hasStart ? 64 : 0) | (hasSize ? 128 : 0)));
            if (code == 1) AddTag(data, tag);
            if (hasStart) AddVarInt(commands, start);
            if (hasSize) AddVarInt(commands, size);
            (previousStart, previousSize) = (start, size);
        }
    }

    private static void AddPrediction(ReadOnlySpan<byte> icc, ref int pos, int order, int width, int stride, int count, List<byte> commands, List<byte> data)
    {
        commands.Add(4);
        commands.Add((byte)(order << 2 | width - 1 | (stride == width ? 0 : 16)));
        if (stride != width) AddVarInt(commands, (ulong)stride);
        AddVarInt(commands, (ulong)count);
        byte[] rest = new byte[count];
        for (int i = 0; i < count; i++)
        {
            int at = pos + (i & -width), shift = (width - 1 - (i & width - 1)) * 8;
            uint p1 = Number(icc, at - stride, width), p2 = Number(icc, at - stride * 2, width);
            rest[i] = (byte)(icc[pos + i] - (byte)((order == 0 ? p1 : 2 * p1 - p2) >> shift));
        }
        pos += count;
        data.AddRange(width > 1 ? Unshuffle(rest, width) : rest);

        static uint Number(ReadOnlySpan<byte> d, int at, int width)
            => width == 1 ? d[at] : width == 2 ? BinaryPrimitives.ReadUInt16BigEndian(d[at..]) : BinaryPrimitives.ReadUInt32BigEndian(d[at..]);
    }

    /// <summary>Splits numbers into planes of bytes.</summary>
    private static byte[] Unshuffle(byte[] data, int width)
    {
        byte[] result = new byte[data.Length];
        int height = (data.Length + width - 1) / width, s = 0, j = 0;
        foreach (byte b in data)
        {
            result[j] = b;
            j += height;
            if (j >= data.Length) j = ++s;
        }
        return result;
    }
}
