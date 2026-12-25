# ImageMagick, and MagickSharp: its C# port

This repository is a fork of ImageMagick (C, `MagickCore/`, `MagickWand/`, `coders/`). The C sources are the
**reference**: do not change them. All port work happens in `dotnet/`. Progress and open work: `TODO.md`.

CI is off on purpose: the workflow files and dependabot.yml carry a `.disabled` suffix. Do not re-enable them unasked.

## Rules for the port

- Target .NET 11 (`net11.0`), latest C#. Library name: **MagickSharp**.
- **No unsafe code**: no `unsafe`, pointers, `Unsafe.*`, `MemoryMarshal.GetReference`/`CreateSpan`, `Vector*.LoadUnsafe`
  or `Load(ref ...)`, P/Invoke or native packages. `NoUnsafeCodeTests` enforces it. Allowed: `Vector512.Create(span)`,
  `.CopyTo(span)`, `MemoryMarshal.Cast`/`AsBytes`, `TensorPrimitives`, BCL compression.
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
    dotnet/src/MagickSharp.Cli         command-line executable (magick-sharp)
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
- `-channel` arrives as `Attributes.ChannelMask`; use `image.GetUpdateFlags`. `-define` values arrive in
  `Attributes.Artifacts`.
- Colormaps are metadata; pixels are always direct. Index, mask and meta channels are not modelled yet.

## Commands

    dotnet/tools/build-reference.sh                build the reference into /opt/im-ref (IMREF_HOME); once per machine
    dotnet/tools/build-reference.sh --imref-only   rebuild only the oracle after editing imref.c
    cd dotnet && dotnet build MagickSharp.slnx -c Release
    H=tools/MagickSharp.Harness/bin/Release/net11.0/MagickSharp.Harness
    $H validate resize -v         area(s), optional name filter; -v lists passes too
    $H bench resize lanczos       --threads N, --ms BUDGET per side
    $H sysinfo
    dotnet test --project tests/MagickSharp.Tests -c Release

Benchmarks print CPU, SIMD, memory and synthetic throughput first: compare those lines before comparing numbers between
runs, the VM may have changed. Numbers taken while other work is running are meaningless; check the printed load average.
Warm-up is in `WarmUp.cs`; reaching the final JIT tier takes several rounds of calls with pauses, not just "a few calls".

The `Magick.NET-Q16-HDRI` NuGet package wraps the native library and may be used in **test projects only**, as a second
opinion. The source build stays the primary oracle: it is the same version as the code being ported.

Text shaping and glyph outlines come from `HarfBuzz.Net`, our C# port (github.com/curiosity-ai/harfbuzz). Until it is
published it is restored from `dotnet/local-packages`, mapped in `dotnet/nuget.config` so that only the local build is used.
To refresh it, clone that repository and run `dotnet pack src/HarfBuzz/HarfBuzz.csproj -c Release -o <local-packages>
-p:Version=0.1.0-local.<commit>`, then update the version in `MagickSharp.csproj`. Once published, delete the folder and
the mapping and reference the real version.

## Case files

One case per line, ` | ` separated: `kind | name | input | arguments | flags`

- `op`: apply CLI arguments to the input in both implementations and compare.
- `read`: the original encodes the input (`arguments` = `FORMAT [options]`), both decode it, compare.
- `write`: we encode; the original decodes our file and its own, compare. Flag `lossy[=ratio]` compares error and size instead.
- `file`: both decode a repository file (`input` = path from the repository root; optional argument = `FORMAT:` prefix).

Inputs are `photo|flat|noise:WxH:rgb|rgba|gray|graya|cmyk|bilevel` or `file:path`; join a list with `+`.
Flags: `tol=N` (max sample difference, default 1), `rmse=N`, `size=RATIO`, `bench` or `bench=WxH` (default 1920x1080).
Use odd sizes, alpha, gray and CMYK inputs, and extreme parameters, not just the easy path.
