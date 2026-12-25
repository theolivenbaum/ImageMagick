using System.Runtime.InteropServices;

namespace MagickSharp;

/// <summary>
/// One whole pixel as a struct, so that code which only moves pixels can be generic over the channel count and compile
/// to plain loads and stores. Use through <see cref="PackedPixel.Dispatch"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Pixel2 { public float A, B; }

[StructLayout(LayoutKind.Sequential)]
internal struct Pixel3 { public float A, B, C; }

[StructLayout(LayoutKind.Sequential)]
internal struct Pixel4 { public float A, B, C, D; }

[StructLayout(LayoutKind.Sequential)]
internal struct Pixel5 { public float A, B, C, D, E; }

/// <summary>A pixel-moving kernel; <c>T</c> is float (1 channel) or Pixel2..Pixel5.</summary>
internal interface IPackedPixelAction
{
    void Run<T>() where T : struct;
}

internal static class PackedPixel
{
    public static void Dispatch<TAction>(int channels, TAction action) where TAction : IPackedPixelAction
    {
        switch (channels)
        {
            case 1: action.Run<float>(); break;
            case 2: action.Run<Pixel2>(); break;
            case 3: action.Run<Pixel3>(); break;
            case 4: action.Run<Pixel4>(); break;
            case 5: action.Run<Pixel5>(); break;
            default: throw new MagickException($"unsupported channel count {channels}");
        }
    }

    public static ReadOnlySpan<T> Pack<T>(this ReadOnlySpan<float> samples) where T : struct
        => MemoryMarshal.Cast<float, T>(samples);

    public static Span<T> Pack<T>(this Span<float> samples) where T : struct => MemoryMarshal.Cast<float, T>(samples);
}
