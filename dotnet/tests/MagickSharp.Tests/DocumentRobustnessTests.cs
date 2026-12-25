using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Damaged PDF, PostScript and EPT files may only ever raise a MagickException, in bounded time and memory.</summary>
[Collection(typeof(MeasuresAllocations))]
public class DocumentRobustnessTests
{
    private const string Folder = "dotnet/tests/data/documents";

    public static TheoryData<string> Names() =>
        [.. Directory.EnumerateFiles(Path.Combine(Paths.Repository, Folder)).Where(f => !f.EndsWith(".py")).Select(f => Path.GetFileName(f)!).Order(), "made.ept"];

    private static byte[] Load(string name)
    {
        if (name != "made.ept") return File.ReadAllBytes(Path.Combine(Paths.Repository, Folder, name));
        List<Image> images = TestImages.Load("photo:23x17:rgb");
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "EPT", new());
        foreach (Image i in images) i.Dispose();
        return w.WrittenSpan.ToArray();
    }

    private static MagickSettings Settings()
    {
        MagickSettings settings = new();
        settings.Options["authenticate"] = "user";
        return settings;
    }

    private static string Format(string name) => Path.GetExtension(name)[1..].ToUpperInvariant();

    private static int Decode(string name, ReadOnlyMemory<byte> data, string what)
    {
        long time = Stopwatch.GetTimestamp(), allocated = GC.GetTotalAllocatedBytes();
        int count = 0;
        bool limited = false;
        try
        {
            foreach (Image i in ImageFile.Find(Format(name))!.Read(data, Format(name), Settings()))
            {
                // A damaged page box may well ask for a large page.
                allocated += (long)i.Width * i.Height * i.Channels * sizeof(float);
                count++;
                i.Dispose();
            }
        }
        catch (MagickException e) { limited = e.Message.Contains("limitcheck", StringComparison.Ordinal); }
        catch (Exception e) { Assert.Fail($"{name}, {what}: {e}"); }
        allocated = GC.GetTotalAllocatedBytes() - allocated;
        // PostScript is a programming language: damage can make an endless loop, which only the memory limit of the interpreter
        // (256 MB alive, as large scans need) ends, after some seconds and much garbage. Ghostscript never ends there.
        Assert.True(Stopwatch.GetElapsedTime(time).TotalSeconds < 60, $"{name}, {what}: took {Stopwatch.GetElapsedTime(time)}");
        Assert.True(PoolCheck.Enabled || limited || allocated < 768L << 20, $"{name}, {what}: allocated {allocated >> 20} MB for {data.Length} bytes");
        return count;
    }

    [Theory, MemberData(nameof(Names))]
    public void IntactFilesDecode(string name) => Assert.True(Decode(name, Load(name), "intact") > 0);

    [Theory, MemberData(nameof(Names))]
    public void TruncatedFiles(string name)
    {
        byte[] data = Load(name);
        for (int n = 0; n < data.Length; n += 1 + data.Length / 150) Decode(name, data.AsMemory(0, n), $"cut to {n}");
    }

    [Theory, MemberData(nameof(Names))]
    public void DamagedFiles(string name)
    {
        byte[] original = Load(name), data = new byte[original.Length];
        Random random = new(20240607);
        for (int round = 0; round < 250; round++)
        {
            original.CopyTo(data, 0);
            int count = 1 + random.Next(6);
            List<string> what = [];
            for (int i = 0; i < count; i++)
            {
                int at = random.Next(data.Length);
                // Digits turn into other digits: these files are text.
                data[at] = data[at] is >= (byte)'0' and <= (byte)'9' ? (byte)('0' + random.Next(10)) : random.Next(3) switch
                {
                    0 => (byte)' ', 1 => (byte)(data[at] ^ 1 << random.Next(8)), _ => (byte)random.Next(256),
                };
                what.Add($"[{at}]={data[at]}");
            }
            Decode(name, data, string.Join(' ', what));
        }
    }
}
