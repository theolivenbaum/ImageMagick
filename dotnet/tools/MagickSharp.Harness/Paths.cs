namespace MagickSharp.Harness;

public static class Paths
{
    /// <summary>The dotnet/ folder of this checkout.</summary>
    public static string Root { get; } = FindRoot();
    public static string Repository => Path.GetDirectoryName(Root)!;
    public static string Cases => Path.Combine(Root, "tests", "cases");
    public static string Artifacts { get; } = Directory.CreateDirectory(Path.Combine(Root, "artifacts")).FullName;
    public static string OracleExecutable =>
        Path.Combine(Environment.GetEnvironmentVariable("IMREF_HOME") ?? "/opt/im-ref", "imref");

    /// <summary>The original's command-line program.</summary>
    public static string MagickExecutable => Path.Combine(Path.GetDirectoryName(OracleExecutable)!, "install", "bin", "magick");

    /// <summary>
    /// Makes the original fail on absurd image sizes instead of filling the disk with its pixel cache, whose file also
    /// stays behind when the process is killed.
    /// </summary>
    public static void LimitDisk(System.Diagnostics.ProcessStartInfo info) => info.Environment["MAGICK_DISK_LIMIT"] = "2GiB";

    private static string FindRoot()
    {
        for (string? d = AppContext.BaseDirectory; d is not null; d = Path.GetDirectoryName(d))
            if (File.Exists(Path.Combine(d, "MagickSharp.slnx"))) return d;
        throw new DirectoryNotFoundException("MagickSharp.slnx not found above " + AppContext.BaseDirectory);
    }
}
