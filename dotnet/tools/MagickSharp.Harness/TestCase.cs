using System.Globalization;
using System.Text;

namespace MagickSharp.Harness;

/// <summary>
/// One line of tests/cases/&lt;area&gt;.txt: "kind | name | input | arguments | flags". See CLAUDE.md for the grammar.
/// The arguments of a "file" case are a prefix ("FORMAT:"), or options with {file} for the name: "-density 144 {file}[0]".
/// In arguments, {repo} stands for the repository folder. The "bytes" flag on a write case requires a file identical to
/// the original's, for headerless formats; on a cli case all written files must be
/// identical (but for the dates in PDF and PostScript). The kind "cli" runs the whole command line in both programs: {in} is the
/// input as a MIFF file ("-" for none), {out} a folder for output. Printed text and written files must agree;
/// with the flag "errors" also the exit code and the messages, up to the place in the C sources that the original names.
/// An argument "{script:XML}" becomes the name of a file with that script, "{edit:XML}" one that reads {in}, does XML and
/// writes {out}/out.miff.
/// The flag "digits=N" compares printed numbers to N significant digits and ignores pixel signatures.
/// </summary>
public sealed record TestCase(string Area, string Kind, string Name, string Input, string[] Arguments,
    Dictionary<string, string> Flags)
{
    /// <summary>Largest allowed absolute difference of any sample, in quantum units (0..65535).</summary>
    public double Tolerance => Flag("tol", 1.0);
    public double RmseTolerance => Flag("rmse", double.PositiveInfinity);
    public bool Benchmark => Flags.ContainsKey("bench");

    /// <summary>Input for benchmarking: the same spec at 1920x1080, or at bench=WxH; without the flag, the input.</summary>
    public string BenchmarkInput
    {
        get
        {
            if (!Benchmark) return Input;
            string size = Flags["bench"] is { Length: > 0 } s ? s : "1920x1080";
            return string.Join('+', Input.Split('+').Select(i =>
            {
                string[] p = i.Split(':');
                if (p[0] == "file") return i;
                p[1] = size;
                return string.Join(':', p);
            }));
        }
    }

    /// <summary>
    /// For "raw" cases, whose arguments are "FORMAT [write options] -- [read options]": the options of one side. In
    /// both, {size} stands for the size of the first input.
    /// </summary>
    public string[] RawOptions(bool reading, string input)
    {
        int split = Array.IndexOf(Arguments, "--");
        string[] part = split < 0 ? reading ? [] : Arguments[1..] : reading ? Arguments[(split + 1)..] : Arguments[1..split];
        return [.. part.Select(a => a.Replace("{size}", input.Split('+')[0].Split(':')[1]))];
    }

    public double Flag(string name, double fallback)
        => Flags.TryGetValue(name, out string? v) ? double.Parse(v, CultureInfo.InvariantCulture) : fallback;

    /// <summary>The same case on generated inputs with <paramref name="count"/> meta channels more.</summary>
    public TestCase WithMeta(int count) => this with
    {
        Input = string.Join('+', Input.Split('+').Select(i => i.StartsWith("file:", StringComparison.Ordinal) ? i : $"{i}/{count}")),
    };

    public static IEnumerable<string> Areas()
        => Directory.EnumerateFiles(Paths.Cases, "*.txt").Select(f => Path.GetFileNameWithoutExtension(f)).Order();

    public static List<TestCase> Load(string area)
    {
        List<TestCase> cases = [];
        int number = 0;
        foreach (string raw in File.ReadLines(Path.Combine(Paths.Cases, area + ".txt")))
        {
            number++;
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            string[] f = line.Split(" | ");
            if (f.Length is < 4 or > 5) throw new FormatException($"{area}.txt:{number}: expected 4 or 5 ' | '-separated fields");
            Dictionary<string, string> flags = [];
            if (f.Length == 5)
                foreach (string flag in f[4].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = flag.IndexOf('=');
                    flags[eq < 0 ? flag : flag[..eq]] = eq < 0 ? "" : flag[(eq + 1)..];
                }
            cases.Add(new(area, f[0].Trim(), f[1].Trim(), f[2].Trim(), Tokenize(f[3].Replace("{repo}", Paths.Repository)), flags));
        }
        return cases;
    }

    /// <summary>Splits on blanks; single quotes group. (In a case line, {repo} stands for the repository's folder.)</summary>
    public static string[] Tokenize(string text)
    {
        List<string> tokens = [];
        StringBuilder b = new();
        bool quoted = false, any = false;
        foreach (char c in text)
        {
            if (c == '\'') { quoted = !quoted; any = true; }
            else if (c == ' ' && !quoted) { if (any || b.Length > 0) tokens.Add(b.ToString()); b.Clear(); any = false; }
            else b.Append(c);
        }
        if (any || b.Length > 0) tokens.Add(b.ToString());
        return [.. tokens];
    }
}
