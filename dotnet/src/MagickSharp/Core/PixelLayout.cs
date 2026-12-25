using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp;

/// <summary>
/// Copies one whole pixel of a channel count known at JIT time, so that code which only moves pixels can be generic over
/// the layout and compile to plain loads and stores. Use through <see cref="PixelLayout.Dispatch"/>.
/// </summary>
internal interface IPixelLayout
{
    static abstract int Channels { get; }
    static abstract void Copy(ReadOnlySpan<float> source, Span<float> destination);
}

internal readonly struct Layout1 : IPixelLayout
{
    public static int Channels => 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<float> source, Span<float> destination) => destination[0] = source[0];
}

internal readonly struct Layout2 : IPixelLayout
{
    public static int Channels => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<float> source, Span<float> destination)
        => Vector64.Create(source).CopyTo(destination);
}

internal readonly struct Layout3 : IPixelLayout
{
    public static int Channels => 3;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<float> source, Span<float> destination)
    {
        // The highest index first: one bounds check covers the others.
        destination[2] = source[2];
        destination[1] = source[1];
        destination[0] = source[0];
    }
}

internal readonly struct Layout4 : IPixelLayout
{
    public static int Channels => 4;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<float> source, Span<float> destination)
        => Vector128.Create(source).CopyTo(destination);
}

internal readonly struct Layout5 : IPixelLayout
{
    public static int Channels => 5;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<float> source, Span<float> destination)
    {
        destination[4] = source[4];
        Vector128.Create(source).CopyTo(destination);
    }
}

/// <summary>Work to run with the layout of an image.</summary>
internal interface IPixelLayoutAction
{
    void Run<TLayout>() where TLayout : struct, IPixelLayout;
}

internal static class PixelLayout
{
    public static void Dispatch<TAction>(int channels, TAction action) where TAction : IPixelLayoutAction
    {
        switch (channels)
        {
            case 1: action.Run<Layout1>(); break;
            case 2: action.Run<Layout2>(); break;
            case 3: action.Run<Layout3>(); break;
            case 4: action.Run<Layout4>(); break;
            case 5: action.Run<Layout5>(); break;
            default: throw new MagickException($"unsupported channel count {channels}");
        }
    }
}
