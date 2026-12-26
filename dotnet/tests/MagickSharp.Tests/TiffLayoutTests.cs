using System.Buffers.Binary;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>TIFF layouts that ImageMagick reads but never writes, built by hand and compared with the original.</summary>
public class TiffLayoutTests
{
    private const int W = 45, H = 31;

    /// <summary>A little-endian TIFF with one strip or tile per element of <paramref name="chunks"/>.</summary>
    private static byte[] Build(byte[][] chunks, bool tiled, params (int Tag, int Type, int[] Values)[] tags)
    {
        MemoryStream s = new();
        s.Write([.. "II*\0"u8, 0, 0, 0, 0]);
        int[] offsets = new int[chunks.Length];
        for (int i = 0; i < chunks.Length; i++) { offsets[i] = (int)s.Length; s.Write(chunks[i]); if ((s.Length & 1) != 0) s.WriteByte(0); }
        List<(int Tag, int Type, int[] Values)> all = [.. tags, (tiled ? 324 : 273, 4, offsets), (tiled ? 325 : 279, 4, [.. chunks.Select(c => c.Length)])];
        List<(int Tag, int Type, int Count, byte[] Data)> entries = [];
        foreach ((int tag, int type, int[] values) in all.OrderBy(t => t.Tag))
        {
            int size = type switch { 3 => 2, 5 => 8, _ => 4 };
            byte[] d = new byte[Math.Max(4, values.Length * size)];
            for (int i = 0; i < values.Length; i++)
            {
                if (type == 3) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(i * 2), (ushort)values[i]);
                else BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(i * size), values[i]);
                // Rationals are given in thousandths.
                if (type == 5) BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(i * 8 + 4), 1000);
            }
            entries.Add((tag, type, values.Length, d));
        }
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Data.Length <= 4) continue;
            int at = (int)s.Length;
            s.Write(entries[i].Data);
            entries[i] = (entries[i].Tag, entries[i].Type, entries[i].Count, BitConverter.GetBytes(at));
        }
        int directory = (int)s.Length;
        s.Write(BitConverter.GetBytes((ushort)entries.Count));
        foreach (var e in entries)
        {
            s.Write(BitConverter.GetBytes((ushort)e.Tag));
            s.Write(BitConverter.GetBytes((ushort)e.Type));
            s.Write(BitConverter.GetBytes(e.Count));
            s.Write(e.Data);
        }
        s.Write(new byte[4]);
        byte[] file = s.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), directory);
        return file;
    }

    private static byte[] Noise(int n, int seed)
    {
        byte[] b = new byte[n];
        new Random(seed).NextBytes(b);
        // Smooth enough for the conversions not to clamp everywhere.
        for (int i = 8; i < n; i++) b[i] = (byte)((b[i] + 3 * b[i - 6]) / 4);
        return b;
    }

    private static (int, int, int[])[] Tags(int bits, int samples, int photometric, int rows, params (int, int, int[])[] more)
    {
        List<(int, int, int[])> t = [(256, 3, [W]), (257, 3, [H]), (258, 3, [.. Enumerable.Repeat(bits, samples)]), (259, 3, [1]),
            (262, 3, [photometric]), (277, 3, [samples])];
        if (rows > 0) t.Add((278, 3, [rows]));
        foreach (var m in more) { t.RemoveAll(x => x.Item1 == m.Item1); t.Add(m); }
        return [.. t];
    }

    private static byte[][] Strips(int rowBytes, int rows, int planes = 1)
    {
        List<byte[]> l = [];
        for (int p = 0; p < planes; p++) for (int y = 0; y < H; y += rows) l.Add(Noise(rowBytes * Math.Min(rows, H - y), l.Count + 1));
        return [.. l];
    }

    public static TheoryData<string> Names() => [.. Files().Keys];

    private static Dictionary<string, byte[]> Files()
    {
        Dictionary<string, byte[]> f = [];
        foreach ((int h, int v) in new[] { (1, 1), (2, 1), (2, 2), (1, 2), (4, 1), (4, 2), (4, 4) })
        {
            int rows = 16, unit = h * v + 2, line = (W + h - 1) / h * unit;
            byte[][] strips = [Noise(line * (16 / v), 1), Noise(line * ((H - 16 + v - 1) / v), 2)];
            f[$"ycbcr-{h}{v}"] = Build(strips, false, Tags(8, 3, 6, rows, (530, 3, [h, v])));
        }
        f["ycbcr-601-range"] = Build(Strips(W * 3, 8), false, Tags(8, 3, 6, 8, (530, 3, [1, 1]),
            (529, 5, [213, 715, 72]), (532, 5, [16000, 235000, 128000, 240000, 128000, 240000])));
        f["ycbcr-planar"] = Build(Strips(W, 8, 3), false, Tags(8, 3, 6, 8, (530, 3, [1, 1]), (284, 3, [2])));
        foreach (int bits in new[] { 1, 2, 4, 8 })
        {
            int row = (W * bits + 7) / 8;
            foreach (int photometric in new[] { 0, 1 })
            {
                f[$"gray{bits}-{photometric}-no-rows"] = Build([Noise(row * H, 3)], false, Tags(bits, 1, photometric, 0));
                f[$"gray{bits}-{photometric}-strips"] = Build(Strips(row, 8), false, Tags(bits, 1, photometric, 8));
            }
            int n = 1 << bits;
            foreach (int range in new[] { 255, 65535 })
            {
                Random r = new(5);
                int[] map = [.. Enumerable.Range(0, 3 * n).Select(_ => r.Next(range + 1))];
                f[$"palette{bits}-{range}"] = Build(Strips(row, 8), false, Tags(bits, 1, 3, 8, (320, 3, map)));
                f[$"palette{bits}-{range}-no-rows"] = Build([Noise(row * H, 3)], false, Tags(bits, 1, 3, 0, (320, 3, map), (259, 3, [32773])));
            }
        }
        f["palette-alpha"] = Build(Strips(W * 2, 8), false, Tags(8, 2, 3, 8, (338, 3, [2]), (320, 3, [.. Enumerable.Range(0, 768).Select(i => i * 85)])));
        f["rgb-extra-unspecified"] = Build(Strips(W * 4, 8), false, Tags(8, 4, 2, 8, (338, 3, [0])));
        f["rgb-four-no-extra"] = Build(Strips(W * 4, 8), false, Tags(8, 4, 2, 8));
        f["rgb-five"] = Build(Strips(W * 5, 8), false, Tags(8, 5, 2, 8, (338, 3, [2, 0])));
        f["rgb-one-extra-first"] = Build(Strips(W * 5, 8), false, Tags(8, 5, 2, 8, (338, 3, [0, 2])));
        // Extra samples in every layout: photometric, samples and kinds of the extra samples.
        foreach ((string name, int photometric, int samples, int[] extra) in new[]
        {
            ("gray-1", 1, 2, new[] { 0 }), ("gray-3", 1, 4, [0, 2, 0]), ("white-1", 0, 2, [0]), ("rgb-2", 2, 5, [0, 0]), ("rgb-3-associated", 2, 6, [1, 0, 0]),
            ("rgb-late-alpha", 2, 6, [0, 0, 2]), ("cmyk-1", 5, 5, [0]), ("cmyk-3", 5, 7, [2, 0, 0]), ("lab-2", 8, 5, [0, 0]), ("palette-2", 3, 3, [0, 0]),
        })
        {
            (int, int, int[])[] more = [(338, 3, extra), .. photometric == 3 ? new[] { (320, 3, (int[])[.. Enumerable.Range(0, 768).Select(i => i * 85)]) } : []];
            f[$"extra-{name}"] = Build(Strips(W * samples, 8), false, Tags(8, samples, photometric, 8, more));
            if (photometric != 3)
            {
                f[$"extra-{name}-16"] = Build(Strips(W * samples * 2, 8), false, Tags(16, samples, photometric, 8, more));
                f[$"extra-{name}-4"] = Build(Strips((W * samples + 1) / 2, 8), false, Tags(4, samples, photometric, 8, more));
            }
            f[$"extra-{name}-no-rows"] = Build([Noise(W * samples * H, 7)], false, Tags(8, samples, photometric, 0, [.. more, (259, 3, [32773])]));
            f[$"extra-{name}-tiles"] = Build([.. Enumerable.Range(1, 6).Select(i => Noise(16 * 16 * samples, i))], true, Tags(8, samples, photometric, 0, [.. more, (322, 3, [16]), (323, 3, [16])]));
            f[$"extra-{name}-planes"] = Build(Strips(W, 8, samples), false, Tags(8, samples, photometric, 8, [.. more, (284, 3, [2])]));
            f[$"extra-{name}-tiled-planes"] = Build([.. Enumerable.Range(1, 6 * samples).Select(i => Noise(16 * 16, i))], true,
                Tags(8, samples, photometric, 0, [.. more, (322, 3, [16]), (323, 3, [16]), (284, 3, [2])]));
        }
        foreach (int alpha in new[] { 0, 1, 2 })
            f[$"rgba-no-rows-{alpha}"] = Build([Noise(W * 4 * H, 7)], false, Tags(8, 4, 2, 0, (338, 3, [alpha]), (259, 3, [32773])));
        f["cmyk-no-rows"] = Build([Noise(W * 4 * H, 7)], false, Tags(8, 4, 5, 0, (259, 3, [32773])));
        for (int o = 2; o <= 8; o++) f[$"orientation-{o}"] = Build(Strips(W * 3, 8), false, Tags(8, 3, 6, 8, (530, 3, [1, 1]), (274, 3, [o])));
        f["gray16-planar"] = Build(Strips(W * 2, 8, 2), false, Tags(16, 2, 1, 8, (284, 3, [2]), (338, 3, [2])));
        f["cmyk-planar"] = Build(Strips(W, 8, 4), false, Tags(8, 4, 5, 8, (284, 3, [2])));
        f["cmyka-planar"] = Build(Strips(W, 8, 5), false, Tags(8, 5, 5, 8, (284, 3, [2]), (338, 3, [1])));
        f["rgb-planar-12"] = Build(Strips((W * 12 + 7) / 8, 8, 3), false, Tags(12, 3, 2, 8, (284, 3, [2])));
        f["cielab16"] = Build(Strips(W * 2, 8), false, Tags(16, 1, 1, 8, (339, 3, [2])));
        f["tiles"] = Build([.. Enumerable.Range(0, 6).Select(i => Noise(16 * 16 * 3, i))], true, Tags(8, 3, 2, 0, (322, 3, [16]), (323, 3, [16])));
        f["tiles-gray4"] = Build([.. Enumerable.Range(0, 6).Select(i => Noise(16 * 8, i))], true, Tags(4, 1, 0, 0, (322, 3, [16]), (323, 3, [16])));
        f["short-strip"] = Build([.. Strips(W * 3, 8).Select((s, i) => i == 2 ? s[..50] : s)], false, Tags(8, 3, 2, 8));
        f["missing-strip"] = Build([.. Strips(W * 3, 8).Select((s, i) => i == 1 ? [] : s)], false, Tags(8, 3, 2, 8));
        f["one-strip"] = Build([Noise(W * 3 * H, 3)], false, Tags(8, 3, 2, H));
        f["one-strip-short"] = Build([Noise(W * 3 * H - 700, 3)], false, Tags(8, 3, 2, H));
        f["no-photometric"] = Build(Strips(W * 3, 8), false, [.. Tags(8, 3, 2, 8).Where(t => t.Item1 != 262)]);
        f["min-is-black-rgb"] = Build(Strips(W * 3, 8), false, Tags(8, 3, 1, 8));
        f["fax3-2d-junk"] = Build(Strips(W, 8), false, Tags(1, 1, 0, 8, (259, 3, [3]), (292, 4, [1])));
        f["fax4-junk"] = Build(Strips(W, 8), false, Tags(1, 1, 0, 8, (259, 3, [4])));
        f["rle-junk"] = Build(Strips(W, 8), false, Tags(1, 1, 0, 8, (259, 3, [2])));
        return f;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void DecodesLikeTheOriginal(string name)
    {
        byte[] data = Files()[name];
        string file = Path.Combine(Path.GetTempPath(), $"msharp-{Guid.NewGuid():N}.tif");
        List<Image>? expected = null, actual = null;
        try
        {
            File.WriteAllBytes(file, data);
            using Oracle oracle = new(1);
            try { oracle.Send("read", $"TIFF:{file}", file + ".msf"); expected = MsfFile.Read(file + ".msf"); }
            catch (InvalidOperationException e) when (!e.Message.Contains("died")) { }
            try { actual = ImageFile.Read(data, "TIFF"); }
            catch (MagickException) when (expected is null) { return; }
            Assert.True(expected is not null, "the original refuses this file");
            Difference d = Comparison.Compare(actual, expected);
            Assert.True(d.Mismatch is null && d.Max == 0, d.ToString());
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".msf");
            foreach (Image i in (expected ?? []).Concat(actual ?? [])) i.Dispose();
        }
    }
}
