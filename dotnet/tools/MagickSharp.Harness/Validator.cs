using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MagickSharp.Coders;

namespace MagickSharp.Harness;

public readonly record struct CaseResult(TestCase Case, bool Passed, string Detail);

/// <summary>Runs cases through MagickSharp and through the original, and compares the pixels.</summary>
public static partial class Validator
{
    public static List<CaseResult> Run(IEnumerable<TestCase> cases)
    {
        ConcurrentBag<Oracle> oracles = [];
        ConcurrentBag<(int, CaseResult)> results = [];
        ConcurrentDictionary<TestCase, long> running = [];
        // Names the cases that take suspiciously long, so that a hang can be traced.
        using Timer watch = new(_ =>
        {
            foreach ((TestCase c, long start) in running)
                if (Stopwatch.GetElapsedTime(start) is { TotalSeconds: > 30 } t) Console.Error.WriteLine($"still running after {t.TotalSeconds:0} s: {c.Area}/{c.Name}");
        }, null, 30000, 30000);
        try
        {
            Parallel.ForEach(cases.Select((c, i) => (c, i)).ToList(),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) }, item =>
            {
                Oracle? oracle = oracles.TryTake(out Oracle? o) ? o : new Oracle(1, clean: true);
                CaseResult r;
                running[item.c] = Stopwatch.GetTimestamp();
                try { r = RunOne(item.c, oracle); }
                catch (Exception e)
                {
                    string first = e.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "";
                    r = new(item.c, false, $"{e.GetType().Name}: {e.Message} {first}");
                    if (e.Message.Contains("imref died")) { oracle.Dispose(); oracle = null; }
                }
                finally { running.TryRemove(item.c, out _); }
                if (oracle is not null) oracles.Add(oracle);
                results.Add((item.i, r));
            });
        }
        finally { foreach (Oracle o in oracles) o.Dispose(); }
        return [.. results.OrderBy(r => r.Item1).Select(r => r.Item2)];
    }

    private static CaseResult RunOne(TestCase c, Oracle oracle)
    {
        string directory = Directory.CreateTempSubdirectory("msharp-").FullName;
        List<Image> actual = [], expected = [];
        try
        {
            string reference = Path.Combine(directory, "reference.msf");
            switch (c.Kind)
            {
                case "op":
                    oracle.Send(["run", TestImages.Materialize(c.Input), reference, .. c.Arguments]);
                    expected = MsfFile.Read(reference);
                    actual = CommandLine.Apply(TestImages.Load(c.Input), c.Arguments);
                    break;
                case "read":
                {
                    string file = EncodeWithOracle(c, oracle, directory);
                    oracle.Send("read", file, reference);
                    expected = MsfFile.Read(reference);
                    actual = ImageFile.ReadFile(file);
                    break;
                }
                case "raw":
                {
                    string[] tokens = RawTokens(c, EncodeWithOracle(c, oracle, directory), c.Input);
                    oracle.Send(["run", TestImages.Materialize(RawPlaceholder), reference, .. tokens]);
                    expected = MsfFile.Read(reference);
                    actual = CommandLine.Apply(TestImages.Load(RawPlaceholder), tokens);
                    break;
                }
                case "copy": return RunCopy(c, oracle, directory);
                case "file":
                {
                    string path = Path.Combine(Paths.Repository, c.Input);
                    if (HasOptions(c))
                    {
                        string[] tokens = FileTokens(c, path);
                        oracle.Send(["run", TestImages.Materialize(RawPlaceholder), reference, .. tokens]);
                        expected = MsfFile.Read(reference);
                        actual = CommandLine.Apply(TestImages.Load(RawPlaceholder), tokens);
                        break;
                    }
                    oracle.Send("read", path, reference);
                    expected = MsfFile.Read(reference);
                    actual = ImageFile.ReadFile(c.Arguments.Length > 0 ? c.Arguments[0] + path : path);
                    break;
                }
                case "write": return RunWrite(c, oracle, directory);
                case "cli": return RunCommandLine(c, oracle, directory);
                default: throw new FormatException($"unknown case kind '{c.Kind}'");
            }
            Difference d = Comparison.Compare(actual, expected);
            return new(c, d.Mismatch is null && d.Max <= c.Tolerance && d.Rmse <= c.RmseTolerance, d.ToString());
        }
        finally
        {
            foreach (Image i in actual) i.Dispose();
            foreach (Image i in expected) i.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Reading with options goes through the command line, whose list starts with this image until it is deleted.</summary>
    internal const string RawPlaceholder = "flat:1x1:rgb";

    internal static string[] RawTokens(TestCase c, string file, string input)
        => [.. c.RawOptions(true, input), $"{c.Arguments[0]}:{file}", "-delete", "0"];

    /// <summary>Whether the arguments of a "file" case are options with {file} for the name, instead of a prefix.</summary>
    internal static bool HasOptions(TestCase c) => c.Kind == "file" && c.Arguments.Any(static a => a.Contains("{file}"));

    internal static string[] FileTokens(TestCase c, string path) => [.. c.Arguments.Select(a => a.Replace("{file}", path)), "-delete", "0"];

    private static CaseResult RunCommandLine(TestCase c, Oracle oracle, string directory)
    {
        string input = Path.Combine(directory, "in.miff");
        if (c.Input != "-") oracle.Send("write", TestImages.Materialize(c.Input), "MIFF:" + input);
        string ours = Directory.CreateDirectory(Path.Combine(directory, "a")).FullName, theirs = Directory.CreateDirectory(Path.Combine(directory, "b")).FullName;
        string[] Arguments(string output) => Array.ConvertAll(c.Arguments, a => Script(a, output).Replace("{in}", input).Replace("{out}", output));

        // "{script:XML}" is a file with that text, "{edit:XML}" one that reads the input, does that and writes it. "{text:TEXT}" is
        // the bare name of a file with TEXT.
        string Script(string argument, string output)
        {
            if (argument.StartsWith("{text:", StringComparison.Ordinal) && argument.EndsWith('}'))
            {
                string content = argument[6..^1].Replace("\\n", "\n").Replace("{in}", input).Replace("{out}", output);
                string name = Path.Combine(Directory.CreateDirectory(output + "-script").FullName, $"text{(uint)string.GetHashCode(argument):x}");
                File.WriteAllText(name, content);
                return name;
            }
            bool edit = argument.StartsWith("{edit:", StringComparison.Ordinal);
            if (!argument.EndsWith('}') || !edit && !argument.StartsWith("{script:", StringComparison.Ordinal)) return argument;
            string text = argument[(edit ? 6 : 8)..^1];
            if (edit) text = $"<msl><image><read filename=\"{{in}}\"/>{text}<write filename=\"{{out}}/out.miff\"/></image></msl>";
            string file = Path.Combine(Directory.CreateDirectory(output + "-script").FullName, "script.msl");
            File.WriteAllText(file, text.Replace("\\n", "\n").Replace("{in}", input).Replace("{out}", output));
            return "msl:" + file;
        }

        ProcessStartInfo info = new(Paths.MagickExecutable) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        info.Environment["MAGICK_THREAD_LIMIT"] = "1";
        Paths.LimitDisk(info);
        foreach (string a in Arguments(theirs)) info.ArgumentList.Add(a);
        using Process process = Process.Start(info)!;
        process.StandardInput.Close();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        string expected = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        using MemoryStream output = new();
        StringWriter problems = new();
        int exit = CommandLine.Main(Arguments(ours), output, problems);
        if (exit != 0 && process.ExitCode == 0) return new(c, false, $"failed: {problems.ToString().Trim()}");
        if (exit == 0 && process.ExitCode != 0) return new(c, false, $"succeeded, but the original failed: {errors.Result.Trim()}");
        if (c.Flags.ContainsKey("errors"))
        {
            string said = Messages(problems.ToString(), ours), theirWords = Messages(errors.Result, theirs);
            if (exit != process.ExitCode || said != theirWords)
                return new(c, false, $"exit {exit} {JsonSerializer.Serialize(said)}, expected {process.ExitCode} {JsonSerializer.Serialize(theirWords)}");
            if (said.Length > 0 && Directory.GetFiles(theirs).Length == 0 && expected.Length == 0 && output.Length == 0
                && Directory.GetFiles(ours).Length == 0) return new(c, true, said.ReplaceLineEndings(" "));
        }
        string actual = Normalize(Encoding.UTF8.GetString(output.ToArray()), ours);
        expected = Normalize(expected, theirs);
        if (!(c.Flags.ContainsKey("digits") ? AgreeTo((int)c.Flag("digits", 6), actual, expected) : actual == expected)) return new(c, false, $"{Mismatch(actual, expected)} {errors.Result.Trim()}");

        string[] Names(string folder) => [.. Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)).Order()];
        string[] names = Names(ours);
        if (!names.SequenceEqual(Names(theirs))) return new(c, false, $"wrote {string.Join(' ', names)}, expected {string.Join(' ', Names(theirs))} {errors.Result.Trim()}");
        string detail = $"{names.Length} files, {actual.Length} characters";
        foreach (string name in names)
        {
            if (c.Flags.ContainsKey("bytes") && CompareBytes(c, Path.Combine(ours, name), Path.Combine(theirs, name)) is { Passed: false } bad) return bad;
            if (c.Flags.ContainsKey("bytes")) continue;
            string a = Path.Combine(ours, name + ".msf"), e = Path.Combine(theirs, name + ".msf");
            oracle.Send("read", Path.Combine(ours, name), a);
            oracle.Send("read", Path.Combine(theirs, name), e);
            Difference d = Comparison.Compare(MsfFile.Read(a), MsfFile.Read(e));
            if (d.Mismatch is not null || d.Max > c.Tolerance) return new(c, false, $"{name}: {d}");
        }
        // A case that shows nothing proves nothing.
        return new(c, names.Length > 0 || actual.Length > 0, detail);

        // The original ends its messages with the place in its sources.
        static string Messages(string text, string folder) => string.Join('\n', Timing().Replace(text.Replace(folder, "{out}"), "TIME").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static l => l.LastIndexOf(" @ ", StringComparison.Ordinal) is >= 0 and int at
                && l.AsSpan(at + 3).IndexOfAnyInRange('a', 'z') == 0 ? l[..at] + "." : l));

        // Processing times and file dates differ from run to run.
        static string Normalize(string text, string folder) => About().Replace(Dates().Replace(Timing().Replace(Version().Replace(text.Replace(folder, "{out}"), "VERSION"), "TIME"), ""), "$1:");
    }

    private static CaseResult CompareBytes(TestCase c, string ours, string theirs)
    {
        ReadOnlySpan<byte> x = Undated(File.ReadAllBytes(ours)), y = Undated(File.ReadAllBytes(theirs));
        int at = x.CommonPrefixLength(y);
        return new(c, x.SequenceEqual(y), at == x.Length && at == y.Length ? "identical" : $"differs at byte {at}, size {x.Length} vs {y.Length}");
    }

    /// <summary>PDF and PostScript files contain the time when they were made.</summary>
    private static byte[] Undated(byte[] file)
        => file.AsSpan().StartsWith("%PDF-"u8) || file.AsSpan().StartsWith("%!PS"u8)
            ? Encoding.Latin1.GetBytes(Moments().Replace(Encoding.Latin1.GetString(file), "DATE").Replace("/ours/reference.", "/reference.")) : file;

    [GeneratedRegex(@"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\+00:00|\(D:\d{14}\)")]
    private static partial Regex Moments();

    /// <summary>Two different texts, from the line on where they part.</summary>
    private static string Mismatch(string actual, string expected)
    {
        int same = actual.AsSpan().CommonPrefixLength(expected), start = same == 0 ? 0 : actual.LastIndexOf('\n', same - 1) + 1;
        return $"at line {actual.AsSpan(0, start).Count('\n') + 1} printed {Rest(actual)}, expected {Rest(expected)}";

        string Rest(string text) => JsonSerializer.Serialize(text.Length - start > 400 ? text[start..(start + 400)] + "..." : text[start..]);
    }

    /// <summary>Whether two texts are the same but for numbers that differ after some digits.</summary>
    private static bool AgreeTo(int digits, string a, string b)
    {
        (a, b) = (Signature().Replace(a, ""), Signature().Replace(b, ""));
        if (Number().Replace(a, "#") != Number().Replace(b, "#")) return false;
        double tolerance = Math.Pow(10, 1 - digits);
        foreach ((Match x, Match y) in Number().Matches(a).Zip(Number().Matches(b)))
        {
            double p = double.Parse(x.ValueSpan, CultureInfo.InvariantCulture), q = double.Parse(y.ValueSpan, CultureInfo.InvariantCulture);
            if (Math.Abs(p - q) > tolerance * Math.Max(Math.Abs(p), Math.Abs(q))) return false;
        }
        return true;
    }

    [GeneratedRegex(@"[-+]?\d+(\.\d+)?(e[-+]?\d+)?")]
    private static partial Regex Number();

    [GeneratedRegex(@"^\s*""?signature""?: .*\n", RegexOptions.Multiline)]
    private static partial Regex Signature();

    /// <summary>What -version says of the program itself, and where tables come from.</summary>
    [GeneratedRegex(@"^(Version|Features|Delegates \(built-in\)|Compiler|Path):.*$", RegexOptions.Multiline)]
    private static partial Regex About();

    [GeneratedRegex(@"(ImageMagick 7\.|MagickSharp Q16)[^""\n]*")]
    private static partial Regex Version();

    [GeneratedRegex(@"\d+\.\d+u \d+:\d+\.\d+")]
    private static partial Regex Timing();

    [GeneratedRegex(@"^\s*""?(date:\w+|png:tIME|Pixels per second|pixelsPerSecond|User time|userTime|Elapsed time|elapsedTime)""?(=|: ).*\n", RegexOptions.Multiline)]
    private static partial Regex Dates();

    internal static string EncodeWithOracle(TestCase c, Oracle oracle, string directory, string? input = null)
    {
        string format = c.Arguments[0];
        string file = Path.Combine(directory, "reference." + format.ToLowerInvariant());
        oracle.Send(["write", TestImages.Materialize(input ?? c.Input), $"{format}:{file}", .. c.Kind is "raw" or "copy" ? c.RawOptions(false, input ?? c.Input) : c.Arguments[1..]]);
        return file;
    }

    /// <summary>
    /// Our encoder against the original's: both files are decoded by the original. Lossless formats must agree within
    /// tol; with the "lossy" flag our error and size must stay within lossy=ratio (default 1.1) of the original's.
    /// </summary>
    /// <summary>From one file to another: the options after "--" end with the format to write.</summary>
    internal static string[] CopyTokens(TestCase c, string file, string input, string output)
    {
        string[] options = c.RawOptions(true, input);
        return [.. options[..^1], $"{c.Arguments[0]}:{file}", "-delete", "0", "-write", $"{options[^1]}:{output}"];
    }

    /// <summary>Both read the same file and write it in another format; the original reads what they wrote.</summary>
    private static CaseResult RunCopy(TestCase c, Oracle oracle, string directory)
    {
        string source = EncodeWithOracle(c, oracle, directory);
        string ours = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "ours")).FullName, "copy");
        string theirs = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "theirs")).FullName, "copy");
        string format = c.Arguments[^1], msf = Path.Combine(directory, "copy.msf");
        oracle.Send(["run", TestImages.Materialize(RawPlaceholder), msf, .. CopyTokens(c, source, c.Input, theirs)]);
        foreach (Image i in CommandLine.Apply(TestImages.Load(RawPlaceholder), CopyTokens(c, source, c.Input, ours))) i.Dispose();
        if (c.Flags.ContainsKey("bytes")) return CompareBytes(c, ours, theirs);
        oracle.Send("read", $"{format}:{ours}", msf);
        List<Image> actual = MsfFile.Read(msf);
        oracle.Send("read", $"{format}:{theirs}", msf);
        List<Image> expected = MsfFile.Read(msf);
        Difference d = Comparison.Compare(actual, expected);
        long size = new FileInfo(ours).Length, limit = new FileInfo(theirs).Length;
        bool fits = size <= c.Flag("size", 1.25) * limit + 1024;
        foreach (Image i in actual.Concat(expected)) i.Dispose();
        return new(c, d.Mismatch is null && d.Max <= c.Tolerance && fits, $"{d}, size {size} vs {limit}");
    }

    private static CaseResult RunWrite(TestCase c, Oracle oracle, string directory)
    {
        string format = c.Arguments[0], reference = EncodeWithOracle(c, oracle, directory);
        // The same name in another directory: some formats write their file name as the title.
        string ours = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "ours")).FullName, Path.GetFileName(reference));
        MagickSettings settings = new();
        List<Image> images = CommandLine.Apply(TestImages.Load(c.Input), c.Arguments.AsSpan(1), settings);
        ImageFile.WriteFile(images, $"{format}:{ours}", settings);
        foreach (Image i in images) i.Dispose();

        // For headerless formats, which cannot be decoded without knowing their geometry: the files must be identical.
        if (c.Flags.ContainsKey("bytes")) return CompareBytes(c, ours, reference);

        List<Image> Decode(string path)
        {
            string msf = path + ".msf";
            oracle.Send("read", path, msf);
            return MsfFile.Read(msf);
        }

        List<Image> a = Decode(ours), e = Decode(reference);
        long sizeOurs = new FileInfo(ours).Length, sizeReference = new FileInfo(reference).Length;
        string sizes = $"size {sizeOurs} vs {sizeReference}";
        double sizeLimit = c.Flag("size", 1.25) * sizeReference + 1024;
        if (!c.Flags.ContainsKey("lossy"))
        {
            Difference d = Comparison.Compare(a, e);
            return new(c, d.Mismatch is null && d.Max <= c.Tolerance && sizeOurs <= sizeLimit, $"{d}, {sizes}");
        }
        List<Image> original = TestImages.Load(c.Input);
        for (int i = 0; i < Math.Min(original.Count, e.Count); i++) original[i] = AsDecoded(original[i], e[i]);
        Difference da = Comparison.Compare(a, original), de = Comparison.Compare(e, original);
        double ratio = c.Flags["lossy"].Length > 0 ? c.Flag("lossy", 0) : 1.1;
        return new(c, da.Mismatch is null && da.Rmse <= de.Rmse * ratio + 1 && sizeOurs <= sizeLimit,
            $"rmse {da.Rmse:0.#} vs {de.Rmse:0.#} {da.Mismatch}, {sizes}");
    }

    /// <summary>The input with the page geometry and colour channels that a decoder of the format gives it.</summary>
    private static Image AsDecoded(Image input, Image decoded)
    {
        Image image = input;
        if (input.IsGray && !decoded.IsGray && decoded.ColorChannels == 3)
        {
            image = new Image(input.Width, input.Height, decoded.Colorspace, input.HasAlpha);
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<float> from = input.Row(y);
                Span<float> to = image.MutableRow(y);
                for (int x = 0; x < image.Width; x++)
                {
                    to.Slice(x * image.Channels, 3).Fill(from[x * input.Channels]);
                    if (image.HasAlpha) to[x * image.Channels + 3] = from[x * input.Channels + 1];
                }
            }
        }
        image.Attributes.Page = decoded.Attributes.Page;
        return image;
    }
}
