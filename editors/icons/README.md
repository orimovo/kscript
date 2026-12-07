# KScript file icons

The icon for KScript files (`.kscript`, `.ks.xml` and the rest) is the website's glass K: the straight frosted tile with the `\` and `<` strokes, cut from the same layers as `<glass-logo>` (`site/assets/art/k-small-*` and `k-large-*`). The tile is see-through like the site's, so it reads pale lilac on a light background and deep indigo on a dark one.

| File | Use it for |
| --- | --- |
| `kscript-file-small-light.svg`, `kscript-file-small-dark.svg` | The 16 px design as vector paths (tile, rim and the two round-capped strokes), so it stays sharp on high-density screens. VS Code shows these (`editors/vscode/icons/kscript-*.svg` are copies). The light one has deeper strokes so they stand out on the pale tile. |
| `kscript-file-16-light.svg`, `kscript-file-16-dark.svg`, `png/kscript-file-16-*.png` | Exactly 16 x 16, drawn pixel by pixel (one `<rect>` per pixel), for places that show the icon at exactly 16 device pixels. Scaled up on a high-density screen they look blocky, so editors use the vector ones above. |
| `png/kscript-file-24-*.png`, `png/kscript-file-32-*.png` | The site's small cut, which has bolder strokes. The light ones have deeper strokes. |
| `png/kscript-file-<48\|64\|128\|256\|384>.png` | The site's large cut. 384 is its full size. |
| `kscript-file.svg` | The 384 px picture inside an SVG, for places that only take SVG. |
| `kscript-file.ico` | Windows file associations: 16 to 256 px in one file, using the light 16, 24 and 32. |

To change the 16 px icon, change the vector files and the pixel ones together. Edit the pixels and keep them on the same grid: a one-pixel rim, strokes two pixels wide, the `\` stepping right every two rows, the `<` stepping one pixel a row, and at least one pixel between them. If the site's glass K is redrawn, cut these again from its new layers.

## Activity bar and docs panel

`editors/vscode/icons/activity.svg` is the KScript view container in VS Code's activity bar, and `docs-light.svg` / `docs-dark.svg` are the KScript Docs panel's tab icon. They are the same K as a one-colour outline (rounded tile with the `\` and `<` strokes): `activity.svg` uses `currentColor` so VS Code can tint it, and the docs pair use VS Code's light (`#424242`) and dark (`#C5C5C5`) icon greys.
