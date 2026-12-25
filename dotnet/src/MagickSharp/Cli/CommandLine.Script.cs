using System.Globalization;
using System.Diagnostics;
using System.Text;
using MagickSharp.Coders;

namespace MagickSharp;

// Scripts (magick-cli.c, script-token.c) and -bench (mogrify.c).
public sealed partial class CommandLine
{
    /// <summary>What messages say about the place of an option, if it does not come from the command line.</summary>
    private string? _where;
    /// <summary>The last argument, which is the output unless -script takes it.</summary>
    private string _last = "";

    /// <summary>ProcessScriptOptions(): options from a file, after which the program ends without an output file.</summary>
    private void RunScript(string file)
    {
        byte[] text;
        try
        {
            // The original does not follow a link here.
            if (file != "-" && new FileInfo(file).LinkTarget is not null) throw new UsageException(Error($"unable to open script '{file}': Too many levels of symbolic links").Message);
            text = ImageFile.ReadBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException || e is MagickException and not UsageException)
        {
            string reason = Directory.Exists(file) ? "Is a directory" : File.Exists(file) ? "Permission denied" : "No such file or directory";
            throw new UsageException(Error($"unable to open script '{file}': {reason}").Message);
        }
        ScriptTokens script = new(text);
        string name = file == "-" ? "stdin" : file;
        while (Next())
        {
            string option = script.Token;
            if (option is "(" or ")" or "{" or "}" || !IsOption(option) && option != "--")
            {
                Run([option]);
                continue;
            }
            int count = option == "--" ? 1 : MagickOptions.CountArguments(option);
            if (count < 0) throw new UsageException(Error($"unrecognized option `{option}'").Message);
            string[] command = new string[count + 1];
            command[0] = option;
            for (int i = 1; i <= count; i++) command[i] = script.Next() ? script.Token : throw new UsageException(Error($"MissingArgument `{option}'").Message);
            if (option.Equals("-exit", StringComparison.OrdinalIgnoreCase)) break;
            if (option[1..].ToLowerInvariant() is "bench" or "concurrent" or "duration" or "script") throw Error($"invalid use of option `{option}'");
            Run(command);
        }
        _exit = true;
        switch (script.State)
        {
            case ScriptTokens.Status.Quoted:
                string rest = script.Token.Length > 63 ? script.Token[..60] + "..." : script.Token;
                throw new UsageException(Error($"script token with unbalanced quotes `{rest}'").Message);
            case ScriptTokens.Status.Binary: throw new UsageException(Error("script is binary `'").Message);
        }
        if (_stack.Count > 0) throw Error("unbalanced parenthesis `(eof)'");
        if (_settings.Count > 0) throw Error("unbalanced braces `(eof)'");

        bool Next()
        {
            bool found = script.Next();
            _where = $"in \"{name}\" at line {script.Line},column {script.Column}";
            return found;
        }
    }

    /// <summary>GetScriptToken(): words with quotes, backslashes and comments.</summary>
    private sealed class ScriptTokens(byte[] text)
    {
        public enum Status { Ready, End, Quoted, Binary }

        private int _p, _line = 1, _column;

        public string Token { get; private set; } = "";
        public Status State { get; private set; }
        /// <summary>Where the last token started.</summary>
        public int Line { get; private set; }
        public int Column { get; private set; }

        /// <summary>The next byte, or -1. A CR alone counts as the end of a line.</summary>
        private int Read()
        {
            int c = _p < text.Length ? text[_p++] : -1;
            _column++;
            if (c == '\r') c = _p < text.Length && text[_p] == '\n' ? '\r' : '\n';
            if (c == '\n') (_line, _column) = (_line + 1, 0);
            if (c is >= 0 and < 7 or > 13 and < 32 and not 27)
            {
                State = Status.Binary;
                return -1;
            }
            return c;
        }

        public bool Next()
        {
            Token = "";
            if (State != Status.Ready) return false;
            MemoryStream word = new();
            bool comment = false, started = false;
            int quote = 0;
            while (true)
            {
                int c = Read();
                if (c < 0) break;
                if (comment)
                {
                    comment = c != '\n';
                    continue;
                }
                if (!started && (c == '#' || _column == 1 && c is ':' or '@'))
                {
                    comment = true;
                    continue;
                }
                if (c is ' ' or '\n' or '\r' or '\t')
                {
                    if (quote != 0) word.WriteByte((byte)c);
                    else if (started) return Finish();
                    continue;
                }
                if (c is '\'' or '"')
                {
                    if (quote == 0)
                    {
                        Start();
                        quote = c;
                    }
                    else if (c == quote) quote = 0;
                    else word.WriteByte((byte)c);
                    continue;
                }
                if (c == '\\')
                {
                    if (quote == '\'')
                    {
                        word.WriteByte((byte)c);
                        continue;
                    }
                    c = Read();
                    if (c == '\r') c = Read();
                    if (c < 0) break;
                    // The line goes on.
                    if (c == '\n') continue;
                    Start();
                    if (quote != 0 && c != quote && c != '\\') word.WriteByte((byte)'\\');
                    word.WriteByte((byte)c);
                    continue;
                }
                Start();
                word.WriteByte((byte)c);
            }
            if (State == Status.Binary) return false;
            State = quote != 0 ? Status.Quoted : Status.End;
            return Finish() && started && quote == 0;

            void Start()
            {
                if (!started) (Line, Column) = (_line, _column);
                started = true;
            }

            bool Finish()
            {
                Token = Encoding.UTF8.GetString(word.GetBuffer(), 0, (int)word.Length);
                return true;
            }
        }
    }

    /// <summary>-bench anywhere but in the last place: how often, and with -duration for how many seconds at most.</summary>
    private static (int Iterations, double Seconds)? FindBenchmark(ReadOnlySpan<string> arguments)
    {
        double iterations = 1, seconds = -1;
        for (int i = 0; i + 1 < arguments.Length; i++)
        {
            if (arguments[i].Equals("-bench", StringComparison.OrdinalIgnoreCase)) iterations = OptionParser.Number(arguments[++i]);
            else if (arguments[i].Equals("-duration", StringComparison.OrdinalIgnoreCase)) seconds = OptionParser.Number(arguments[++i]);
            else if (arguments[i].Equals("-debug", StringComparison.OrdinalIgnoreCase)) i++;
        }
        return iterations is >= 1 and < 2 ? null : ((int)Math.Clamp(iterations, 0, int.MaxValue), seconds);
    }

    /// <summary>Runs the program that often with one thread, with two and so on, and prints how long each round takes.</summary>
    private static int RunBenchmark(ReadOnlySpan<string> arguments, (int Iterations, double Seconds) benchmark, Stream output, TextWriter errors, string name)
    {
        int threads = RowParallel.MaxThreads, exit = 0;
        double serial = 0;
        try
        {
            for (int n = 1; n <= threads; n++)
            {
                RowParallel.MaxThreads = n;
                using Process process = Process.GetCurrentProcess();
                TimeSpan before = process.UserProcessorTime;
                Stopwatch clock = Stopwatch.StartNew();
                for (int i = 0; i < benchmark.Iterations && exit == 0; i++)
                {
                    if (benchmark.Seconds > 0 && clock.Elapsed.TotalSeconds > benchmark.Seconds) break;
                    exit = RunOnce(arguments, output, errors, name);
                }
                // An error that ends the program ends it here as well.
                if (exit > 2) return exit;
                double elapsed = Math.Max(clock.Elapsed.TotalSeconds, 1e-9), efficiency = 1;
                process.Refresh();
                double user = (process.UserProcessorTime - before).TotalSeconds;
                if (n == 1) serial = elapsed;
                else
                {
                    double share = serial / (serial + elapsed);
                    efficiency = (share + (1 - share) / n - 1.0 / n) / (1 - 1.0 / n);
                }
                errors.Write(string.Create(CultureInfo.InvariantCulture,
                    $"  Performance[{n}]: {benchmark.Iterations}i {benchmark.Iterations / elapsed:0.000}ips {efficiency:0.000000}e {user:0.000000}u {(int)(elapsed / 60)}:{(int)(elapsed % 60):00}.{(int)(1000 * (elapsed - Math.Floor(elapsed)) + 0.5):000}\n"));
            }
        }
        finally { RowParallel.MaxThreads = threads; }
        return exit;
    }
}
