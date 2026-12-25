using MagickSharp.Coders;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

[CollectionDefinition("alone", DisableParallelization = true)]
public class AloneCollection;

/// <summary>
/// Decoders that share their work with another thread must finish without it: when every thread of the pool waits for a
/// helper that only the pool could start, nothing moves until the pool grows, which takes seconds each time on a busy machine.
/// </summary>
[Collection("alone")]
public class BusyThreadPoolTests
{
    [Theory]
    [InlineData("-define webp:lossless=true")]
    [InlineData("-quality 75")]
    [InlineData("-quality 75 -define webp:filter-strength=0")]
    public void WebPDecodesWhenNoThreadIsFree(string options)
    {
        MagickSettings settings = new();
        List<Image> images = CommandLine.Apply(TestImages.Load("photo:1200x900:rgb"), TestCase.Tokenize(options), settings);
        using PooledBufferWriter w = new();
        ImageFile.Write(images, w, "WEBP", settings);
        byte[] data = w.WrittenSpan.ToArray();
        ThreadPool.GetMaxThreads(out int most, out int ports);
        int threads = Math.Max(Environment.ProcessorCount, 4);
        Assert.True(ThreadPool.SetMaxThreads(threads, ports));
        try
        {
            // More decoders than threads, started together.
            using CountdownEvent left = new(3 * threads);
            for (int i = 0; i < 3 * threads; i++)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { foreach (Image image in ImageFile.Read(data, "WEBP")) image.Dispose(); }
                    finally { left.Signal(); }
                });
            Assert.True(left.Wait(60000, TestContext.Current.CancellationToken), "the decoders wait for each other");
        }
        finally { ThreadPool.SetMaxThreads(most, ports); }
    }
}
