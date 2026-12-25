# Pending patches

`+antialias` text needs FreeType's monochrome hinting. HarfBuzz.Net has it internally but does not expose it.

1. `harfbuzz-hinting-mode.patch`: for github.com/curiosity-ai/harfbuzz. Adds `GlyphHinter.Mode` and `HintedOutline.Advance`.
2. `magicksharp-mono-text.patch`: for this repository, once a HarfBuzz.Net package with the first patch is referenced. Also
   corrects CJK text, which is now up to about 2/64 px off horizontally, and adds 5 cases.
