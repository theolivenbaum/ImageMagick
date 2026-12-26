# ImageMagick, and MagickSharp: its C# port

This repository is a fork of ImageMagick (C, `MagickCore/`, `MagickWand/`, `coders/`). The C sources are the
**reference**: do not change them. All port work happens in `dotnet/`. Progress and open work: `TODO.md`.

CI is off on purpose: the workflow files and dependabot.yml carry a `.disabled` suffix. Do not re-enable them unasked.
The exception is `.devops/build-magicksharp-nuget.yml`, for Azure: a push to `main` that touches `dotnet/` publishes
MagickSharp, MagickSharp.Pdf, MagickSharp.Hevc and magick-sharp to NuGet. It runs no tests: run them before merging.

## Rules for the port

- Target .NET 11 (`net11.0`), latest C#. Library name: **MagickSharp**.
- **No unsafe code.** `Directory.Build.props` sets `AllowUnsafeBlocks=false` plus the C# feature
  `updated-memory-safety-rules` (needs `LangVersion=preview`), so the compiler rejects `unsafe` syntax *and* calls to APIs
  marked unsafe (CS9362): `Unsafe.*`, `Vector*.LoadUnsafe`/`Load`, all reinterpreting `MemoryMarshal` methods including
  `Cast` and `AsBytes`, `GC.AllocateUninitializedArray`. `NoUnsafeCodeTests` covers the rest (GCHandle, native memory,
  P/Invoke). Never relax these settings, and never use `safe extern`. Use instead:
  `Vector512.Create<T>(ReadOnlySpan<T>)` and `.CopyTo(span)`; reinterpret with `.AsByte()`, `.AsSingle()` etc. on vectors;
  `BinaryPrimitives` for scalars; `TensorPrimitives` for bulk maths; `ArrayPool` for uninitialised buffers. Advancing
  by slicing (`span = span[n..]` while `span.Length >= n`) lets the JIT drop most bounds checks.
- **Always validate against the real ImageMagick**, built from this repository. "Looks right" is not validation. Port the
  algorithm from the C source (same formulas, rounding, edge handling) instead of from memory of what it should do.
- Never loosen a tolerance to hide a defect. A tolerance above 1 quantum unit (of 65535) needs a comment in the case file
  saying why the difference is legitimate (e.g. float versus double accumulation).
- **Performance target: at least as fast as the original; at most 2x slower is acceptable.** Compare at the same thread
  count, both at all cores and with `--threads 1`.
- Avoid allocations per row and per pixel. Rent scratch from `ArrayPool<T>.Shared` (return it in `finally`), `stackalloc`
  small constant sizes outside loops, and never capture spans, LINQ or closures in inner loops.
- Treat encoded input as hostile: check every size and offset, throw `MagickException`, never index past or allocate
  unbounded memory from a header field.

## Layout

    dotnet/src/MagickSharp/Core        Image, geometry, colours, options, row scheduler, virtual pixels
    dotnet/src/MagickSharp/Operators   one partial file set per family; hook points in BuiltinOperators.cs
    dotnet/src/MagickSharp/Coders      one coder per format; hook points in BuiltinCoders.cs
    dotnet/src/MagickSharp/Cli         `magick`-compatible option processing
    dotnet/src/MagickSharp/Pipeline    `ImagePipeline`: typed methods that write options, so that the cases cover them, too.
                                       A new operator gets a method and a row in `ImagePipelineTests`
    dotnet/src/MagickSharp.Pdf         package that adds reading of PDF, PostScript and EPS
    dotnet/src/MagickSharp.Hevc        package that adds HEIC; apart because HEVC is covered by patents
    dotnet/src/MagickSharp.Cli         command-line executable (magick-sharp); HEIC only with --enable-hevc
    dotnet/tools/imref                 the oracle: a C program that drives the original through its CLI layer
    dotnet/tools/MagickSharp.Harness   validation and benchmarks against the oracle
    dotnet/tests/cases/<area>.txt      validation and benchmark cases
    dotnet/tests/MagickSharp.Tests     xunit: runs all cases, plus unit tests

## Model

- Quantum depth is 16 with HDRI: samples are `float`, nominally 0..65535, not clamped unless the C code clamps
  (`Quantum.ClampPixel`). `Image` holds interleaved samples: Gray | RGB, then K (CMYK), then alpha.
- `Image.Clone()` is O(1) copy-on-write. Read with `Row`/`Pixels`, write with `MutableRow`/`MutablePixels`. Do not read
  through a span obtained before the first write to the same image.
- Out-of-place operators build `image.CloneEmpty(w, h)` and finish with `image.ReplacePixels(result)`.
- `RowParallel.ForRange` schedules rows; rent scratch once per range. Its cost argument is samples per row times kernel cost.
- Cancellation: `Cancellation` holds the token of the running work and flows to worker threads, so it is no parameter.
  `RowParallel` checks it; long loops outside of it call `Cancellation.Check()` per row, block or few thousand pixels. Use
  `RowParallel.Run` instead of `Parallel.For`, `ThreadPool.QueueUserWorkItem` instead of the unsafe variant, let
  `OperationCanceledException` through every `catch`, and do not call code that checks from static initialisers: the
  failure would stay.
- `-channel` arrives as `Attributes.ChannelMask`; use `image.GetUpdateFlags`. `-define` values arrive in
  `Attributes.Artifacts`.
- HEVC code lives in `MagickSharp.Hevc` only: neither the core nor the default build of the command line may contain it.
  `--enable-hevc`, the first argument, loads `MagickSharp.Hevc.dll` from next to `magick-sharp`; building with
  `-p:IncludeHevc=true` puts it there. Tests and harness always have it.
  It is published as a package of its own, with its own `LICENSE` and `README.md` (patent clause and warning): keep both.
- Colormaps are metadata; pixels are always direct. Index, mask and meta channels are not modelled yet.

## Commands

    dotnet/tools/build-reference.sh                build the reference into /opt/im-ref (IMREF_HOME); once per machine
    dotnet/tools/build-reference.sh --imref-only   rebuild only the oracle after editing imref.c
    cd dotnet && dotnet build MagickSharp.slnx -c Release
    H=tools/MagickSharp.Harness/bin/Release/net11.0/MagickSharp.Harness
    $H validate resize -v         area(s), optional name filter; -v lists passes too
    $H bench resize lanczos       --threads N, --ms BUDGET per side
    $H cancel resize              cancels benchmarks and prints how long they go on; sweep cancels cases at many places
    $H validate all --cancellable cuts the work into single rows, as a token does with large images
    $H sysinfo
    dotnet test --project tests/MagickSharp.Tests -c Release

Benchmarks print CPU, SIMD, memory and synthetic throughput first: compare those lines before comparing numbers between
runs, the VM may have changed. Numbers taken while other work is running are meaningless; check the printed load average.
Warm-up is in `WarmUp.cs`; reaching the final JIT tier takes several rounds of calls with pauses, not just "a few calls".

The `Magick.NET-Q16-HDRI` NuGet package wraps the native library and may be used in **test projects only**, as a second
opinion. The source build stays the primary oracle: it is the same version as the code being ported.

Text shaping and glyph outlines come from the NuGet package `HarfBuzz.Net`, our own C# port
(github.com/curiosity-ai/harfbuzz).

## Case files

One case per line, ` | ` separated: `kind | name | input | arguments | flags`

- `op`: apply CLI arguments to the input in both implementations and compare.
- `read`: the original encodes the input (`arguments` = `FORMAT [options]`), both decode it, compare.
- `write`: we encode; the original decodes our file and its own, compare. Flag `lossy[=ratio]` compares error and size instead.
- `copy`: file to file. The original encodes the input, then each side converts that file, and the original decodes both
  results, compare. `arguments` = `FORMAT [write options] -- [read options] FORMAT`: the format of the file, then that of the
  result. The size is checked, too (`size=RATIO`, default 1.25); flag `bytes` compares the files byte for byte.
- `file`: both decode a repository file (`input` = path from the repository root; optional argument = `FORMAT:` prefix).

Inputs are `photo|flat|noise:WxH:rgb|rgba|gray|graya|cmyk|bilevel` or `file:path`; join a list with `+`.
Flags: `tol=N` (max sample difference, default 1), `rmse=N`, `size=RATIO`, `bench` or `bench=WxH` (default 1920x1080).
Use odd sizes, alpha, gray and CMYK inputs, and extreme parameters, not just the easy path.
