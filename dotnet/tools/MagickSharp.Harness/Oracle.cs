using System.Diagnostics;

namespace MagickSharp.Harness;

/// <summary>A running imref process: the original C ImageMagick.</summary>
public sealed class Oracle : IDisposable
{
    private readonly Process _process;

    public Oracle(int? threads = null, bool clean = false)
    {
        if (!File.Exists(Paths.OracleExecutable))
            throw new FileNotFoundException(
                $"Reference oracle {Paths.OracleExecutable} is missing. Build it with dotnet/tools/build-reference.sh");
        ProcessStartInfo info = new(Paths.OracleExecutable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
            WorkingDirectory = Paths.Artifacts,
        };
        Paths.LimitDisk(info);
        // Some operators leave meta channels unwritten. This makes glibc hand out zeros instead of leftovers.
        if (clean) info.Environment["MALLOC_PERTURB_"] = "255";
        _process = Process.Start(info)!;
        if (threads is not { } n) return;
        Send("threads", n.ToString());
        // The encoders of AVIF and HEIC start threads of their own, whatever ImageMagick's limit is: limit the cores, too.
        if (n < Environment.ProcessorCount && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
            _process.ProcessorAffinity = (nint)((1L << n) - 1);
    }

    /// <summary>Sends one command and returns the fields after "ok"; throws when the original reports an error.</summary>
    public string[] Send(params ReadOnlySpan<string> fields)
    {
        _process.StandardInput.WriteLine(string.Join('\t', fields!));
        _process.StandardInput.Flush();
        string answer = _process.StandardOutput.ReadLine()
            ?? throw new InvalidOperationException($"imref died on: {string.Join(' ', fields!)}");
        if (answer == "ok" || answer.StartsWith("ok ", StringComparison.Ordinal))
            return answer.Length > 3 ? answer[3..].Split(' ') : [];
        // Messages of some libraries end in newlines: skip the rest of them, up to the answer to another command.
        _process.StandardInput.WriteLine("version");
        _process.StandardInput.Flush();
        while (_process.StandardOutput.ReadLine() is { } line && !line.StartsWith("ok", StringComparison.Ordinal))
            if (!line.StartsWith("err", StringComparison.Ordinal)) answer = $"{answer} {line}".TrimEnd();
        throw new InvalidOperationException($"imref: {answer}");
    }

    public void Dispose()
    {
        try
        {
            _process.StandardInput.Close();
            if (!_process.WaitForExit(5000)) _process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (IOException) { }
        _process.Dispose();
    }
}
