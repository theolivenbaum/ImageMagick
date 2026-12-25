using System.Globalization;
using MagickSharp;
using MagickSharp.Harness;

// harness sysinfo
// harness validate [area[,area]|all] [name-filter] [-v]
//   --meta N runs the "op" cases with N meta channels added to generated inputs
// MAGICKSHARP_CHECK_POOLS=1 fills rented buffers with NaN and reports misuse of the pools (see PoolCheck)
// harness bench    [area[,area]|all] [name-filter] [--threads N] [--ms BUDGET]
List<string> positional = [];
int? threads = null;
double budget = 300;
bool verbose = false;
int meta = 0;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--threads") threads = int.Parse(args[++i]);
    else if (args[i] == "--ms") budget = double.Parse(args[++i], CultureInfo.InvariantCulture);
    else if (args[i] == "--meta") meta = int.Parse(args[++i]);
    else if (args[i] == "-v") verbose = true;
    else positional.Add(args[i]);
}
string command = positional.ElementAtOrDefault(0) ?? "";
string area = positional.ElementAtOrDefault(1) ?? "all", filter = positional.ElementAtOrDefault(2) ?? "";
if (threads is { } n) RowParallel.MaxThreads = n;

if (command == "sysinfo")
{
    SystemInfo.Print(Console.Out);
    return 0;
}
List<TestCase> cases = [.. (area == "all" ? TestCase.Areas() : area.Split(',')).SelectMany(TestCase.Load)
    .Where(c => c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))];
if (meta > 0) cases = [.. cases.Where(static c => c.Kind == "op" && !c.Input.Contains('/')).Select(c => c.WithMeta(meta))];

if (command == "validate")
{
    List<CaseResult> results = Validator.Run(cases);
    foreach (CaseResult r in results)
        if (!r.Passed || verbose) Console.WriteLine($"{(r.Passed ? "ok  " : "FAIL")} {r.Case.Area}/{r.Case.Name}: {r.Detail}");
    foreach (var g in results.GroupBy(r => r.Case.Area)) Console.WriteLine($"{g.Key,-12} {g.Count(r => r.Passed)}/{g.Count()}");
    int failed = results.Count(r => !r.Passed);
    string[] problems = PoolCheck.Enabled ? PoolCheck.Collect() : [];
    foreach (var g in problems.GroupBy(static p => p)) Console.WriteLine($"POOL {g.Count()} times: {g.Key}");
    if (PoolCheck.Enabled) Console.WriteLine($"{problems.Length} pool problems, {PoolCheck.Rented} buffers rented");
    Console.WriteLine($"{results.Count - failed} passed, {failed} failed");
    return failed + problems.Length == 0 ? 0 : 1;
}
if (command == "bench")
{
    SystemInfo.Print(Console.Out);
    using Oracle oracle = new(threads);
    Console.WriteLine($"reference  {string.Join(' ', oracle.Send("version"))} | threads {threads ?? Environment.ProcessorCount}");
    Console.WriteLine($"{"case",-44} {"ours ms",10} {"IM ms",10} {"ratio",7} {"alloc KB",9}");
    int slow = 0, errors = 0;
    double logSum = 0;
    int counted = 0;
    using Benchmarker benchmarker = new(oracle, budget);
    foreach (BenchmarkResult r in benchmarker.Run(cases.Where(c => c.Benchmark)))
    {
        TestCase c = r.Case;
        if (r.Error is not null)
        {
            errors++;
            Console.WriteLine($"{c.Area + "/" + c.Name,-44} {r.Error}");
            continue;
        }
        if (r.Ratio > 2) slow++;
        logSum += Math.Log(r.Ratio);
        counted++;
        Console.WriteLine($"{c.Area + "/" + c.Name,-44} {r.OursMs,10:0.000} {r.ReferenceMs,10:0.000} {r.Ratio,6:0.00}x {r.AllocatedBytes / 1024.0,9:0.0}{(r.Ratio > 2 ? "  SLOW" : "")}");
    }
    Console.WriteLine($"{counted} benchmarks, {slow} slower than 2x, {errors} errors, geometric mean ratio {(counted > 0 ? Math.Exp(logSum / counted) : double.NaN):0.00}x");
    return slow + errors == 0 ? 0 : 1;
}
Console.Error.WriteLine("usage: harness sysinfo | validate [area] [filter] [-v] | bench [area] [filter] [--threads N] [--ms BUDGET]");
return 2;
