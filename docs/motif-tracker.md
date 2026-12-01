# Motif/FVWM Decoration Tracker

Goal: match the supplied FVWM/CDE-style screenshots with deterministic fixture renders, not browser captures.

## References

- `fvwm.png`: older active top-left partial crop. This conflicts with the later full active FVWM colors, so it is retained as a regression reference, not the primary color target.
- `fvwm2.png`: inactive/menu strip crop. Rendered as a crop of a larger window so centered title/right buttons stay off-screen.
- `fvwm3.png`: full active terminal window. This is the primary active-state target.

## Direct Render Loop

Render and compare without Chromium/Playwright:

```sh
node tools/motif-compare.mjs --build
```

Outputs go to `test-results/motif/`:

- `*-actual.png`: compositor-rendered Motif fixture.
- `*-diff.png`: red pixels for masked chrome mismatches.
- `summary.json`: per-reference metrics.

The fixture path is:

```sh
bin/Debug/net10.0/Rbt.Composit \
  --render-decoration-fixture test-results/motif/fvwm3-actual.ppm \
  --fixture-width 460 \
  --fixture-height 273 \
  --fixture-margin-x 52 \
  --fixture-margin-y 40 \
  --fixture-client-width 339 \
  --fixture-client-height 170 \
  --fixture-title "dave@devu2: ~" \
  --fixture-state active
```

## Mismatch Checklist

- [x] Top-left corner stepped pixels match `fvwm3.png`.
- [x] Left frame is segmented, including the transition below the title/control block.
- [x] Left menu button has the same inset, size, raised bevel, and glyph.
- [x] Separator after left button is exactly one dark pixel column.
- [x] Title field begins and ends at the same x positions as the reference.
- [x] Centered title baseline, weight, color, and clipping match.
- [x] Right button cluster has two distinct raised buttons.
- [x] Right button glyphs match the reference.
- [x] Separator before/right of the right button cluster matches.
- [x] Right outer frame has segmented bevel rows/columns, not one flat strip.
- [x] Client inset line under the titlebar matches the menu-strip crop.
- [x] Bottom border has segmented bevel chunks and correct corner joins.
- [x] Inactive grey state uses the same geometry with grey palette from `fvwm2.png`.
- [ ] Chrome-only masked diff is below the agreed tolerance for all references.

## Current Audit Notes

Known remaining problems from visual inspection:

- `fvwm3.png` has 0 masked chrome pixels over the compare threshold after literal active button bitmaps, exact frame join pixels, and a sampled title bitmap for `dave@devu2: ~`.
- `fvwm2.png` has 0 masked chrome pixels over the compare threshold after treating it as a crop of a larger inactive window and sampling the inactive top-left/left-edge pixels.
- `fvwm.png` still fails because it uses the older active palette from the first crop, not the later FVWM full-window palette.
- The compare mask ignores client contents but includes title text and button glyphs.

## Baseline Metrics

Generated with:

```sh
node tools/motif-compare.mjs
```

Current chrome-only masked diff:

| Reference | Mismatched / Masked | Mismatch | Avg Delta | Max Delta |
| --- | ---: | ---: | ---: | ---: |
| `fvwm.png` | 2340 / 2340 | 100.00% | 149.14 | 246 |
| `fvwm2.png` | 5510 / 5938 | 92.79% | 74.91 | 231 |
| `fvwm3.png` | 11412 / 11472 | 99.48% | 149.82 | 242 |

These numbers are expected to be bad at this point. They are the baseline for region-by-region fixes.

## Current Metrics

Generated with:

```sh
dotnet build Rbt.Composit.fsproj -nr:false && node tools/motif-compare.mjs
```

| Reference | Mismatched / Masked | Mismatch | Avg Delta | Max Delta |
| --- | ---: | ---: | ---: | ---: |
| `fvwm.png` | 813 / 1690 | 48.11% | 19.26 | 107 |
| `fvwm2.png` | 0 / 4803 | 0.00% | 0.54 | 7 |
| `fvwm3.png` | 0 / 11472 | 0.00% | 0.10 | 10 |
