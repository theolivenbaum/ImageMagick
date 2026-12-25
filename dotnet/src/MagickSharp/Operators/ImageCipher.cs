using System.Buffers;
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Security.Cryptography;
using MagickSharp.Coders.Formats;

namespace MagickSharp.Operators;

/// <summary>-encipher and -decipher: MagickCore/cipher.c, AES in counter mode over the samples as the depth of the image stores them.</summary>
internal static class ImageCipher
{
    private const int BlockSize = 16;

    public static void Apply(Image image, string path, bool encipher)
    {
        byte[] pass;
        try { pass = BuiltinOperators.ReadWholeFile(path); }
        catch (MagickException e) when (!encipher) { throw new MagickException(e.Message); }
        if (pass.Length < 2) throw new MagickException($"PassphraseTooShort `{image.Attributes.SourceName}'");
        ImageAttributes a = image.Attributes;
        a.StorageClass = StorageClass.Direct;
        // The first half of the file sets the counter, the second is the key.
        ReadOnlySpan<byte> nonce = pass.AsSpan(0, pass.Length / 2), secret = pass.AsSpan(pass.Length / 2);
        byte[] key = new byte[secret.Length >= 32 ? 32 : secret.Length >= 24 ? 24 : 16];
        secret[..Math.Min(secret.Length, key.Length)].CopyTo(key);
        byte[] digest = Digest(nonce, (ulong)((long)image.Width * image.Height));
        if (encipher)
        {
            a.Properties["cipher:type"] = "AES";
            a.Properties["cipher:mode"] = "CTR";
            a.Properties["cipher:nonce"] = Convert.ToHexStringLower(digest);
        }
        else foreach (string name in (ReadOnlySpan<string>)["cipher:type", "cipher:mode", "cipher:nonce"]) a.Properties.Remove(name);
        UInt128 counter = BinaryPrimitives.ReadUInt128BigEndian(digest);
        SamplePacker packer = new(Math.Clamp(a.Depth, 1, 32), SamplePacking.Stream, bigEndian: true);
        int length = checked((int)packer.RowBytes(image.Stride)), blocks = (length + BlockSize - 1) / BlockSize;
        RowParallel.ForRange(image.Height, image.Stride * 4L, (from, to) =>
        {
            using Aes aes = Aes.Create();
            aes.Key = key;
            byte[] samples = ArrayPool<byte>.Shared.Rent(length), stream = ArrayPool<byte>.Shared.Rent(blocks * BlockSize);
            try
            {
                Span<byte> row = samples.AsSpan(0, length), mask = stream.AsSpan(0, blocks * BlockSize);
                for (int y = from; y < to; y++)
                {
                    Span<float> d = image.MutableRow(y);
                    row.Clear();
                    packer.Pack(d, row);
                    UInt128 at = counter + (UInt128)((long)y * blocks);
                    for (int i = 0; i < blocks; i++) BinaryPrimitives.WriteUInt128BigEndian(mask[(i * BlockSize)..], at + (UInt128)i);
                    aes.EncryptEcb(mask, mask, PaddingMode.None);
                    TensorPrimitives.Xor(row, mask[..length], row);
                    packer.Unpack(row, d);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(samples);
                ArrayPool<byte>.Shared.Return(stream, clearArray: true);
            }
        });
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(pass);
    }

    /// <summary>DeriveCipherCounter()</summary>
    private static byte[] Digest(ReadOnlySpan<byte> nonce, ulong extent)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(nonce);
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(size, extent);
        hash.AppendData(size);
        return hash.GetHashAndReset();
    }
}
