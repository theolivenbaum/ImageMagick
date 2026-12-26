using System.Buffers;

namespace MagickSharp.Coders;

/// <summary>
/// Asynchronous reading and writing: files and streams are read and written without holding a thread, and the work on the
/// pixels is done on the thread pool. Images and settings that are passed in may not be used by anything else until the
/// task is finished; calls that run at the same time need settings of their own.
/// </summary>
public static partial class ImageFile
{
    /// <summary>Files up to this size are read into buffers of the pool.</summary>
    private const int MostRented = int.MaxValue / 2;

    private sealed record LoadedFile(string Path, ReadOnlyMemory<byte> Data);

    private sealed record EncodedFile(string Name, string Format, PooledBufferWriter Data);

    /// <summary>
    /// <see cref="ReadFile(string, MagickSettings?, CancellationToken)"/> without blocking the caller. Names that stand for
    /// several files, and files that another file refers to, are read by the thread that decodes them.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<List<Image>> ReadFileAsync(string spec, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();
        (LoadedFile? file, byte[]? rented) = await Load(spec, cancellationToken).ConfigureAwait(false);
        List<Image> images = await Task.Run(() => ReadFile(spec, settings, file, cancellationToken), cancellationToken).ConfigureAwait(false);
        // After an error it is left to the collector: something may still work on it.
        if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        return images;
    }

    /// <summary>
    /// Loads the file that a specification names if it is an ordinary one. Everything else, also whatever is wrong with the
    /// file, is left to the synchronous code.
    /// </summary>
    /// <returns>The file, and its buffer if that can be returned to the pool afterwards.</returns>
    private static async Task<(LoadedFile?, byte[]?)> Load(string spec, CancellationToken cancellationToken)
    {
        PathParts parts = new(spec);
        (string? format, string path) = SplitPrefix(parts.Modifier.Length == 0 ? spec : spec[..^(parts.Modifier.Length + 2)]);
        IImageCoder? coder = format is null ? null : Find(format);
        if (path is "" or "-" || coder is IPseudoCoder || IsRegistry(format)) return default;
        try
        {
            FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (file.ConfigureAwait(false))
            {
                if (!file.CanSeek || file.Length is <= 0 or > MostRented) return default;
                int length = (int)file.Length;
                bool rents = (coder ?? (Extension(path) is { } e ? Find(e) : null)) is { CopiesData: true };
                byte[] data = rents ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
                await file.ReadExactlyAsync(data.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                return (new(path, data.AsMemory(0, length)), rents && Copies(format, path, data.AsSpan(0, length)) ? data : null);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return default; }
    }

    /// <summary>Whether no coder that may read the file returns images that refer to the data.</summary>
    private static bool Copies(string? format, string path, ReadOnlySpan<byte> data)
    {
        if (format is not null) return Find(format) is { CopiesData: true };
        return Sniff(data) is not { CopiesData: false } && (Extension(path) is not { } e || Find(e) is not { CopiesData: false });
    }

    /// <summary>Reads a stream to its end and decodes it. Without a format it is told by the data.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<List<Image>> ReadAsync(Stream stream, string? format = null, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();
        // One byte more than the length says, to find the end without growing.
        long expected = stream.CanSeek ? stream.Length - stream.Position + 1 : 0;
        PooledBufferWriter data = new((int)Math.Clamp(expected, 1 << 16, MostRented));
        while (true)
        {
            int count = await stream.ReadAsync(data.GetMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            data.Advance(count);
            if (data.WrittenCount > MostRented) throw new MagickException("file too large");
        }
        List<Image> images = await Task.Run(() => Read(data.WrittenMemory, format, settings, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (Copies(format, "", data.WrittenSpan)) data.Dispose();
        return images;
    }

    /// <summary><see cref="Read"/> on a thread of the pool.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task<List<Image>> ReadAsync(ReadOnlyMemory<byte> data, string? format = null, MagickSettings? settings = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Read(data, format, settings, cancellationToken), cancellationToken);

    /// <summary>
    /// <see cref="WriteFile"/> without blocking the caller. When a list goes to several files, all are encoded before the
    /// first is written.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. A file that was opened is always written to the end, so none is
    /// left cut off.
    /// </exception>
    public static async Task WriteFileAsync(IReadOnlyList<Image> images, string spec, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(spec);
        settings ??= new();
        List<EncodedFile> files = [];
        try
        {
            await Task.Run(() =>
            {
                using IDisposable? scope = Cancellation.Enter(cancellationToken);
                Cancellation.Check();
                Write(images, spec, settings, files);
            }, cancellationToken).ConfigureAwait(false);
            foreach (EncodedFile file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await File.WriteAllBytesAsync(file.Name, file.Data.WrittenMemory, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw CannotWrite(file.Name, file.Format, e, settings.Session); }
            }
        }
        finally { foreach (EncodedFile file in files) file.Data.Dispose(); }
    }

    /// <summary>Encodes images on the thread pool and then writes them to a stream, which stays open.</summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. If the encoding was finished by then, a part may have been written.
    /// </exception>
    public static async Task WriteAsync(IReadOnlyList<Image> images, Stream stream, string format, MagickSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(stream);
        using PooledBufferWriter data = new();
        await Task.Run(() => Write(images, data, format, settings, cancellationToken), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(data.WrittenMemory, cancellationToken).ConfigureAwait(false);
    }
}
