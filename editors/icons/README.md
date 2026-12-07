# KScript file icons

The icon for KScript files (`.kscript`, `.ks.xml` and the rest): the glass K from the website, a violet tile with the `\` and `<` strokes. Every file comes in a light and a dark version. The dark one has a brighter tile and rim so it stands out on a dark background.

| File | Use it for |
| --- | --- |
| `kscript-file-light.svg`, `kscript-file-dark.svg` | 48 px and up. Drawn on a 100-unit grid, with the glass highlight and rounded strokes. |
| `kscript-file-small-light.svg`, `kscript-file-small-dark.svg` | 16 to 32 px. Drawn on a 16-unit grid so the tile, rim and strokes land on whole pixels; this is the one VS Code shows (`editors/vscode/icons/kscript-*.svg` are copies). |
| `kscript-file-16-light.svg`, `kscript-file-16-dark.svg` | Exactly 16 x 16. Drawn pixel by pixel (one `<rect>` per pixel), for places that show a bitmap at 1x. |
| `kscript-file-light.ico`, `kscript-file-dark.ico` | Windows file associations: 16, 24, 32, 48, 64, 128 and 256 px in one file. The 16 is the hand-drawn one. |
| `png/kscript-file-<light\|dark>-<size>.png` | 16, 24, 32, 48, 64, 128, 256 and 512 px. 16 is the hand-drawn grid, 24 and 32 come from the small SVG, the rest from the large one. |

To change the 16 px icon, edit the pixels in `kscript-file-16-*.svg` and keep them on the same grid: the strokes are two pixels wide, the `\` steps right every two rows, the `<` steps one pixel a row, and a one-pixel gap keeps them apart. Then render the PNGs and `.ico` again from the SVGs at the sizes above.
