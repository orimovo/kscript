# KScript file icons

The icon for KScript files (`.kscript`, `.ks.xml` and the rest): the glass K from the website, a violet tile with the `\` and `<` strokes. Codex drew it; its two drawings are in `codex/`. Its lavender rim keeps it clear on light and dark backgrounds alike, so there's one version for both.

| File | Use it for |
| --- | --- |
| `codex/icon-large.png` | Codex's frosted-glass drawing (1024 px on white). The 48 px and larger PNGs are cut from it. |
| `codex/icon-small.png` | Codex's flat drawing with thicker strokes (1024 px on white), made to stay readable when small. The 24 and 32 px PNGs are cut from it. |
| `kscript-file-16.svg`, `png/kscript-file-16.png` | Exactly 16 x 16, pixel by pixel (one `<rect>` per pixel), traced from the flat drawing. VS Code shows this one (`editors/vscode/icons/kscript-*.svg` are copies). |
| `png/kscript-file-<size>.png` | 16, 24, 32, 48, 64, 128, 256 and 512 px, on a clear background. |
| `kscript-file.svg` | The 512 px picture inside an SVG, for places that only take SVG. |
| `kscript-file.ico` | Windows file associations: 16, 24, 32, 48, 64, 128 and 256 px in one file. |

To change the 16 px icon, edit its pixels and keep them on the same grid: a one-pixel rim, strokes two pixels wide, the `\` stepping right every two rows, the `<` stepping one pixel a row, at least one pixel between them, and a half-tone pixel on the outer corner of each stroke end to round it.
