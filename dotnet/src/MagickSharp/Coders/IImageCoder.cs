using System.Buffers;

namespace MagickSharp.Coders;

/// <summary>
/// An image format. Implementations must be stateless and thread-safe, and must treat input as hostile: validate every
/// size and offset, and throw <see cref="MagickException"/> for corrupt data.
/// </summary>
public interface IImageCoder
{
    /// <summary>Upper-case format names handled ("PNG", "PNG24", ...). The first is the canonical one.</summary>
    IReadOnlyList<string> Formats { get; }
    bool CanWrite { get; }
    /// <summary>Whether nothing that <see cref="Read"/> returns refers to the data, so that its buffer can be used again.</summary>
    bool CopiesData => false;
    /// <summary>Whether the leading bytes identify this format.</summary>
    bool Matches(ReadOnlySpan<byte> header);
    /// <summary>Name of the format of data that <see cref="Matches"/>, where a coder has several.</summary>
    string Name(ReadOnlySpan<byte> header) => Formats[0];
    /// <summary>Whether a file with these bytes is still of the <see cref="Formats"/> that its extension names.</summary>
    /// <remarks>As in SetImageInfo(): true where the name that the original finds in the bytes is that of the coder.</remarks>
    bool TrustsExtension(string format, ReadOnlySpan<byte> header) => true;
    /// <param name="format">Requested format name, or the canonical one when sniffed.</param>
    List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings);
    void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings);
}

/// <summary>A coder whose "path" is a specification rather than a file (xc:, gradient:, ...).</summary>
public interface IPseudoCoder : IImageCoder
{
    List<Image> Read(string specification, string format, MagickSettings settings);
}
