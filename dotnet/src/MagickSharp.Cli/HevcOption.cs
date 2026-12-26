using System.Reflection;
using System.Runtime.Loader;

namespace MagickSharp.Tool;

/// <summary>
/// <c>magick-sharp --enable-hevc ...</c> reads and writes HEIC. HEVC is covered by patents, so the codec is off without the
/// option, and its library is not delivered with the tool: it has to be put next to it, or built in with
/// <c>-p:IncludeHevc=true</c>.
/// </summary>
internal static class HevcOption
{
    private const string Library = "MagickSharp.Hevc";

    /// <summary>Takes the option off the front of the arguments. Returns false when it is there but the codec is not.</summary>
    public static bool Apply(ref ReadOnlySpan<string> arguments, TextWriter errors, string name)
    {
        if (arguments.Length == 0 || arguments[0] != "--enable-hevc") return true;
        arguments = arguments[1..];
        if (Find() is not { } library)
        {
            errors.WriteLine($"{name}: --enable-hevc needs {Library}.dll in {AppContext.BaseDirectory}");
            return false;
        }
        library.GetType(Library + ".HevcSupport", throwOnError: true)!.GetMethod("Register")!.Invoke(null, null);
        return true;
    }

    private static Assembly? Find()
    {
        // Known to the host when it was built in; otherwise a file that someone added.
        try { return Assembly.Load(Library); }
        catch (FileNotFoundException) { }
        string path = Path.Combine(AppContext.BaseDirectory, Library + ".dll");
        return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
    }
}
