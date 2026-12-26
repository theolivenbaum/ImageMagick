using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Cancellation and the asynchronous entry points. The harness command "sweep" cancels every case of the case files.</summary>
public sealed class CancellationTests : IDisposable
{
    private const string Photo = "photo:300x200:rgb";
    private readonly string _directory = Directory.CreateTempSubdirectory("msharp-async-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string At(string name) => Path.Combine(_directory, name);

    private static List<Image> Load(string spec = Photo) => [.. TestImages.Load(spec).Select(static i => i.Clone())];

    private static void Clear(IEnumerable<Image> images) { foreach (Image i in images) i.Dispose(); }

    private static void AssertSame(IReadOnlyList<Image> expected, IReadOnlyList<Image> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal((expected[i].Width, expected[i].Height, expected[i].Channels), (actual[i].Width, actual[i].Height, actual[i].Channels));
            Assert.True(expected[i].Pixels.SequenceEqual(actual[i].Pixels));
        }
    }

    /// <summary>Cancels at the given check, whatever thread makes it.</summary>
    private static void CancelAt(int check, Action<CancellationToken> work)
    {
        using CancellationTokenSource source = new();
        int left = check;
        OperationCanceledException e = Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            using (Cancellation.Enter(source.Token, () => { if (Interlocked.Decrement(ref left) == 0) source.Cancel(); })) work(source.Token);
        });
        Assert.Equal(source.Token, e.CancellationToken);
    }

    // ---- Tokens ----

    [Fact]
    public void ACancelledTokenStopsEverythingBeforeItStarts()
    {
        CancellationToken cancelled = new(true);
        List<Image> images = Load();
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "PNG");
        byte[] data = w.WrittenSpan.ToArray();
        w.Clear();
        Assert.Throws<OperationCanceledException>(() => ImageFile.Read(data, cancellationToken: cancelled));
        Assert.Throws<OperationCanceledException>(() => ImageFile.ReadFile("xc:red", cancellationToken: cancelled));
        Assert.Throws<OperationCanceledException>(() => ImageFile.Write(images, w, "PNG", cancellationToken: cancelled));
        Assert.Equal(0, w.WrittenCount);
        Assert.Throws<OperationCanceledException>(() => ImageFile.WriteFile(images, At("a.png"), cancellationToken: cancelled));
        Assert.False(File.Exists(At("a.png")));
        Assert.Throws<OperationCanceledException>(() => CommandLine.Main(["xc:red", At("a.png")], Stream.Null, TextWriter.Null, cancellationToken: cancelled));
        Assert.Throws<OperationCanceledException>(() => CommandLine.Apply(images, [], cancellationToken: cancelled));
    }

    [Fact]
    public void CancellingInTheMiddleOfAnOperatorDisposesTheInputs()
    {
        List<Image> images = Load();
        CancelAt(5, token => CommandLine.Apply(images, ["-resize", "50%", "-blur", "0x3", "-colors", "16"], cancellationToken: token));
        Assert.All(images, static i => Assert.ThrowsAny<Exception>(() => i.Row(0).Length));
    }

    [Fact]
    public void ALongOperationStopsSoon()
    {
        using CancellationTokenSource source = new(200);
        long start = Stopwatch.GetTimestamp();
        Assert.ThrowsAny<OperationCanceledException>(() => CommandLine.Apply(Load("photo:2000x1500:rgb"), ["-statistic", "median", "61x61"], cancellationToken: source.Token));
        // Minutes otherwise. The rest is room for a busy machine.
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void AnUnusedTokenChangesNothing()
    {
        using CancellationTokenSource source = new();
        string[] options = ["-resize", "71%", "-unsharp", "0x1", "-dither", "Riemersma", "-colors", "40", "-rotate", "7"];
        List<Image> expected = CommandLine.Apply(Load(), options), actual = CommandLine.Apply(Load(), options, cancellationToken: source.Token);
        AssertSame(expected, actual);
        Clear([.. expected, .. actual]);
        Assert.False(Cancellation.Token.CanBeCanceled);
    }

    [Fact]
    public void ScopesNestAndEnd()
    {
        using CancellationTokenSource outer = new(), inner = new();
        using (Cancellation.Enter(outer.Token))
        {
            Assert.Null(Cancellation.Enter(outer.Token));
            Assert.Null(Cancellation.Enter(CancellationToken.None));
            using (Cancellation.Enter(inner.Token))
            {
                Assert.Equal(inner.Token, Cancellation.Token);
                Cancellation.Check();
                outer.Cancel();
                Assert.Throws<OperationCanceledException>(Cancellation.Check);
            }
            Assert.Equal(outer.Token, Cancellation.Token);
        }
        Cancellation.Check();
        Assert.Equal(CancellationToken.None, Cancellation.Token);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void WorkersSeeTheTokenOfTheirCaller(int threads)
    {
        using CancellationTokenSource source = new();
        using IDisposable? scope = Cancellation.Enter(source.Token);
        RowParallel.Run(16, threads, _ => Assert.Equal(source.Token, Cancellation.Token));
    }

    // ---- Asynchronous ----

    [Theory]
    [InlineData("a.png")]
    [InlineData("a.exr")]
    [InlineData("a.miff")]
    [InlineData("PPM:a.dat")]
    public async Task FilesAreTheSameAsWithoutAsync(string name)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string prefix = name.Contains(':') ? name[..(name.IndexOf(':') + 1)] : "", file = name[prefix.Length..];
        List<Image> images = Load();
        ImageFile.WriteFile(images, prefix + At(file));
        await ImageFile.WriteFileAsync(images, prefix + At("b" + file), cancellationToken: token);
        if (!name.EndsWith("png", StringComparison.Ordinal)) Assert.Equal(File.ReadAllBytes(At(file)), File.ReadAllBytes(At("b" + file)));

        foreach (string modifier in (string[])["", "[50x40+10+5]"])
        {
            List<Image> expected = ImageFile.ReadFile(prefix + At(file) + modifier), actual = await ImageFile.ReadFileAsync(prefix + At(file) + modifier, cancellationToken: token);
            AssertSame(expected, actual);
            Assert.Equal(expected[0].Attributes.FileSize, actual[0].Attributes.FileSize);
            Clear([.. expected, .. actual]);
        }
        Clear(images);
    }

    [Fact]
    public async Task StreamsAreTheSameAsMemory()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        List<Image> images = Load("photo:90x70:rgba+noise:90x70:rgba");
        using MemoryStream stream = new();
        await ImageFile.WriteAsync(images, stream, "MIFF", cancellationToken: token);
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "MIFF");
        Assert.Equal(w.WrittenSpan.ToArray(), stream.ToArray());

        // From where the stream stands, in small pieces, with and without a known length.
        stream.Position = 0;
        List<Image> seekable = await ImageFile.ReadAsync(stream, cancellationToken: token);
        List<Image> trickling = await ImageFile.ReadAsync(new Trickle(stream.ToArray()), cancellationToken: token);
        List<Image> memory = await ImageFile.ReadAsync(stream.ToArray(), cancellationToken: token);
        foreach (List<Image> read in (List<Image>[])[seekable, trickling, memory]) AssertSame(images, read);
        Clear([.. images, .. seekable, .. trickling, .. memory]);
    }

    [Fact]
    public async Task ListsAreWrittenToSeveralFiles()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        List<Image> images = Load("photo:9x7:rgb+noise:9x7:rgb");
        await ImageFile.WriteFileAsync(images, At("n-%d.ppm"), cancellationToken: token);
        await ImageFile.WriteFileAsync(images, At("m.ppm"), new() { Options = { ["adjoin"] = "false" } }, token);
        foreach (string name in (string[])["n-0.ppm", "n-1.ppm", "m-0.ppm", "m-1.ppm"]) Assert.True(File.Exists(At(name)), name);
        List<Image> read = await ImageFile.ReadFileAsync(At("n-%d.ppm[0-1]"), cancellationToken: token);
        Assert.Equal(2, read.Count);
        Clear([.. images, .. read]);
    }

    [Fact]
    public async Task ErrorsAreTheSameAsWithoutAsync()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        File.WriteAllText(At("bad.png"), "\u0089PNG\r\n\u001a\nrubbish");
        File.WriteAllText(At("empty.png"), "");
        foreach (string spec in (string[])[At("missing.png"), _directory, At("bad.png"), At("empty.png"), "nothing", "", "mpr:nothing", "xc:nonsense"])
        {
            Exception expected = Assert.ThrowsAny<Exception>(() => ImageFile.ReadFile(spec));
            Exception actual = await Assert.ThrowsAnyAsync<Exception>(() => ImageFile.ReadFileAsync(spec, cancellationToken: token));
            Assert.Equal((expected.GetType(), expected.Message), (actual.GetType(), actual.Message));
        }
        List<Image> images = Load();
        foreach (string spec in (string[])[At("no/such/folder.ppm"), At("no/such/folder.png"), _directory + "/x.nothing/y.ppm"])
        {
            Exception expected = Assert.ThrowsAny<Exception>(() => ImageFile.WriteFile(images, spec));
            Exception actual = await Assert.ThrowsAnyAsync<Exception>(() => ImageFile.WriteFileAsync(images, spec, cancellationToken: token));
            Assert.Equal((expected.GetType(), expected.Message), (actual.GetType(), actual.Message));
        }
        Clear(images);
    }

    [Fact]
    public async Task ApplyAsyncIsApply()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string[] options = ["-resize", "60%", "(", "+clone", "-negate", ")", "-append"];
        List<Image>[] results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => CommandLine.ApplyAsync(Load(), options, cancellationToken: token)));
        List<Image> expected = CommandLine.Apply(Load(), options);
        foreach (List<Image> actual in results) AssertSame(expected, actual);
        Clear([.. expected, .. results.SelectMany(static r => r)]);
    }

    [Fact]
    public async Task ACancelledTokenCancelsTheTasks()
    {
        CancellationToken cancelled = new(true);
        List<Image> images = Load();
        List<Task> tasks =
        [
            ImageFile.ReadFileAsync("xc:red", cancellationToken: cancelled),
            ImageFile.ReadAsync(new MemoryStream([1, 2, 3]), cancellationToken: cancelled),
            ImageFile.ReadAsync(new byte[] { 1, 2, 3 }, cancellationToken: cancelled),
            ImageFile.WriteAsync(images, Stream.Null, "PNG", cancellationToken: cancelled),
            ImageFile.WriteFileAsync(images, At("a.png"), cancellationToken: cancelled),
        ];
        foreach (Task task in tasks)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(task.IsCanceled);
        }
        Assert.False(File.Exists(At("a.png")));
        // The inputs of this one are consumed all the same.
        Task<List<Image>> apply = CommandLine.ApplyAsync(images, ["-negate"], cancellationToken: cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
        Assert.True(apply.IsCanceled);
        Assert.All(images, static i => Assert.ThrowsAny<Exception>(() => i.Row(0).Length));
    }

    [Fact]
    public async Task OneCancelledCallLeavesTheOthersAlone()
    {
        using CancellationTokenSource source = new();
        string[] options = ["-morphology", "dilate", "disk:12", "-blur", "0x4"];
        Task<List<Image>> cancelled = CommandLine.ApplyAsync(Load("photo:900x700:rgb"), options, cancellationToken: source.Token);
        Task<List<Image>> other = CommandLine.ApplyAsync(Load("photo:900x700:rgb"), options, cancellationToken: TestContext.Current.CancellationToken);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        List<Image> expected = CommandLine.Apply(Load("photo:900x700:rgb"), options), actual = await other;
        AssertSame(expected, actual);
        Clear([.. expected, .. actual]);
    }

    [Fact]
    public async Task ReadingAStreamThatStallsCanBeCancelled()
    {
        using CancellationTokenSource source = new(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageFile.ReadAsync(new Trickle([1, 2, 3], stalls: true), cancellationToken: source.Token));
    }

    /// <summary>A stream of unknown length that delivers a few bytes at a time, like a network connection.</summary>
    private sealed class Trickle(byte[] data, bool stalls = false) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("not asynchronous");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at == data.Length && stalls) await Task.Delay(Timeout.Infinite, cancellationToken);
            await Task.Yield();
            int n = Math.Min(Math.Min(buffer.Length, 1000), data.Length - _at);
            data.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
