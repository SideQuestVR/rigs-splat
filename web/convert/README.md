# Browser RIGS converter

`index.html` turns a Gaussian splat file into a `.rigs` archive inside the browser. Nothing is uploaded. It is a port of the Unity converter (`packages/RigsConverter/Editor/Core`), so both write the same archives. Only this one can add a collider.

## Use it

The page needs a web server, because browsers don't run module workers from `file://`. From the repository root:

```powershell
python -m http.server 8000 --directory web/convert
```

Then open http://localhost:8000 in Chrome or Edge, drop a file and press **Convert**. Chrome and Edge ask where to save and write straight to disk, so archives of several GB never sit in memory. Firefox and Safari keep the archive in memory and download it at the end, which suits files up to about 1 GB.

| Input | How it is read |
| --- | --- |
| Gaussian PLY (float or double fields, SH degree 0–4), SPLAT | Read in chunks directly from the file |
| SPZ, SOG, KSPLAT, compressed PLY | Decoded by PlayCanvas SplatTransform 3.13.1 (`vendor/formats.mjs`) into a PLY in memory first |
| Zip with one splat file in it, such as a download from SuperSplat (streamed SOG with `lod-meta.json`) | Read in memory by SplatTransform. Of a streamed SOG the full level is used |
| MINT clip (volumetric video) | Read segment by segment with our own reader (`mint.mjs`) and written as a movie, profile `anim-1`. Scale, collider and Smaller file do not apply |

Scans from 750,000 splats become `spatial-gs-1` archives with every splat in the finest level. Smaller scans become `static-gs-1` with the 200,000 and 50,000 splat tiers. Sharpening is not available in the browser.

**Smaller file** is ticked at first. It stores every splat with fewer bits, and the harmonics once in a shared palette of up to 65,536 entries. A scan without harmonics gets a third smaller, a scan with harmonics up to five times smaller. Building the palette adds 5 to 15 seconds. It needs RIGS Player 0.1.16 or later (0.1.15 for still scans without harmonics). Untick it for older players.

## Preview

After a conversion the page shows the result in a large 3D view below the converter. The camera flies:

- **Keyboard:** W A S D move, Q and E go down and up, Shift is faster, R resets.
- **Mouse:** drag to look around, scroll to move forwards, right-drag to slide.
- **Touch:** one finger looks around, two fingers slide, moving them apart moves forwards.

**Full screen** fills the screen, **Reset** returns to the start. **Flip** turns the view over for scans whose Y axis points up. It draws the 200,000 splat level (all splats of a smaller scan) with base colours only, so it is coarser than the RIGS player and does not change colour with the viewing angle. It needs WebGL 2.

## Collider

**Make collider** adds one simplified mesh to the archive, for one Unity `MeshCollider`. The [RIGS Player](../../packages/RigsPlayer/README.md#collider) creates it when the scan opens. Older players ignore it.

- **Triangles:** 5,000 by default.
- **Area width:** the side of the square to cover, in scan units after scaling, around the middle of the scan. Empty means automatic: a whole object or room, or the middle of an open scene. Outside the area there is nothing to stand on.

It adds about 60 KB, and took 4 to 7 seconds in most tests. [How well it fits, and what is not tested](../../docs/guides/COLLIDERS.md).

## How it works

- `source.mjs` reads PLY and SPLAT rows in 64k-row chunks (port of `SplatSource.cs`).
- `pack.mjs` reads every position once, splits the scan into 256–16,384 cells at the median, then reads the file again for each batch of cells that fits in 512 MB. A 24M-splat scan reads the file about eight times. This keeps memory to about 16 bytes per splat plus the batch.
- `palette.mjs` builds the harmonics palette from up to 524,288 sampled splats and finds the closest entry for every splat.
- `core.mjs` has the merging, ordering, record encoding and the compact pages (ports of `SplatMerge.cs` and `RigsPacker.cs`). `cell-worker.mjs` runs it on all processor cores but one, up to eight.
- `collider.mjs` makes the collision mesh on the processor, from the third detail level (about 2 million splats for a 24M scan). `vendor/meshopt_simplifier.mjs` reduces it.
- `preview.mjs` draws the preview: one instanced quad per splat, sorted by depth on the processor each time the view changes.
- Finest pages wait in the browser's private storage (OPFS) until the page directory is known, then are copied into the archive.

## Checks

`node.mjs` runs the same code from the command line (Node 22):

```powershell
node web/convert/node.mjs scene.ply scene.rigs [scale] [--collider 5000] [--area 20] [--legacy] [--full-harmonics]
```

`--legacy` writes the larger pages for players before 0.1.15. `--full-harmonics` keeps the harmonics of every splat (codec `zlib-quant-1`, players from 0.1.15), about 2.5 times the size of the default on a scan with third degree harmonics.

Harmonics palette, 19 December 2026, a 1,855,777-splat scan with 45 harmonics: 289.3 MB plain, 148.6 MB with `--full-harmonics`, 57.6 MB by default (57.6 MB in the Unity converter too), in 20 s instead of 6 s. Against the plain file, the colour a splat adds from its harmonics is off by 4.4 of 255 on average and 20 of 255 for the worst 1 %. Pictures in the Unity player against the plain archive, 7 views each: Lioness 33 to 39 dB (46 to 50 dB with `--full-harmonics`), Church 37 to 45 dB (48 to 50 dB). In side by side pictures the difference was not visible.

Compact pages, 19 December 2026: a 2,000,000-splat scan without harmonics went from 78.8 MB to 51.0 MB here and to 51.0 MB in the Unity converter. Where both converters reduced a cell to the same splats, their compact pages were the same bytes (1,763 of 3,073 pages; the others already differed with plain pages). Read back, the largest differences from the plain pages were 0.25° of rotation, 0.9 % of splat size and 0.5 of 255 colour steps. The layout is described at `quantise` in `core.mjs`.

On 18 December 2026 the decompressed pages matched the Unity C# converter (built with .NET 8 outside Unity) byte for byte on a 53,062-splat studio scan. On a 120,000-splat static and a 1.5M-splat spatial test scan, 2 and 8 bytes out of 6.4 MB and 160 MB differed by one in the last bit of a float, from `Math.exp` rounding differently in .NET and JavaScript. Headers and page boxes were identical. The page in headless Chrome 160 wrote exactly the same file as `node.mjs` for PLY, SPZ, SOG and the 1.5M spatial scan. Speed on 4 cores: 1.5M splats in 7–9 s, similar to the C# version. A 23.9M-splat church scan (3.64 GB PLY) converted in 82 and 85 s in two runs of headless Edge on the development PC. That output was not compared with the Unity one.

## Hosted copy

The page runs at https://rigs-convert.bonto.page. `server/index.js` serves it with Node and no dependencies, and only answers for the files in its list. On Bonto, `server/index.js` and `server/package.json` sit at the top and the page files in `public/`. Bonto refused the 5.9 MB `vendor/formats.mjs`, so it is uploaded in 900,000-byte parts that the server joins at startup. Restart the app after uploading, because the server reads the files once.

The colours and shapes follow the [AltVR branding](https://altvr.app/branding). The fonts in `brand/` are bundled under the OFL (`brand/OFL.txt`).

## MINT clips

`mint.mjs` reads the clip one segment at a time, so a clip of several GB needs about 300 MB of memory. Every splat keeps its position, motion, rotation, sizes, opacity, animated colour and harmonics; the tables of a segment are copied and each splat becomes one row of 26 words. Rows are ordered by importance, and a splat keeps its place over a segment join, so a player with a splat budget shows the same splats before and after.

**Floor normal** and **Centre** place the clip. The values the page starts with fit the MMA clip; another clip may need its own.

Checked 19 December 2026 against `tools/convert_mint.py`: the 2.25 GB MMA clip (51 segments, 379,603 splats, 1,619 frames) gives the same 2.42 GB archive, with every table and every row identical, in 90 s in Node. Five smaller clips with the other chunk kinds also match.

```
node web/convert/node.mjs clip.mint out.rigs [--segments FIRST END]
```

## Rebuild the format reader

```powershell
cd web/convert
npm install
npm run vendor
```

Licences of the bundled code are in `vendor/LICENSES.txt` (SplatTransform and the PlayCanvas engine are MIT, SPZ and meshoptimizer are MIT).

When the Unity converter's merging or packing changes, port the change to `core.mjs` and `pack.mjs` and compare outputs again.
