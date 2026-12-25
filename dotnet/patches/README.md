# Pending patches

`+antialias` text needs FreeType's monochrome hinting. https://github.com/curiosity-ai/harfbuzz/pull/4 adds it to HarfBuzz.Net
(`GlyphHinter.Mode` and `HintedOutline.Advance`).

Once a HarfBuzz.Net package with that change is published, reference it and apply `magicksharp-mono-text.patch`. It also corrects
CJK text, which is now up to about 2/64 px off horizontally, and adds 5 cases. Checked against a local build of the pull
request: all draw, text, annotate, svg and pseudo cases pass.
