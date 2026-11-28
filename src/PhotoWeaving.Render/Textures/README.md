# Data textures for the shader

The shader samples up to 8 textures: 4 sources, the order map, the guide table and the two Bézier layer
atlases. All data textures are RGBA8 with A = 255 (premultiplication leaves RGB intact), sampled at texel centres with
nearest filtering and no colour management. Fixed-point values are 24-bit, R = high byte: `q = R << 16 | G << 8 | B`.
No F16: 11 mantissa bits are too few for coordinates above 12 000 px.

## Coordinates

Uniforms and per-pixel arithmetic are relative to the tile (`PlannedTile.ToLocal`): tile-local pixel (x, y) has its
centre at canvas (`Rect.X + x + 0.5`, `Rect.Y + y + 0.5`). Geometry decoded from the tables is relative to the frame
centre (`PixelFrame.CentreX/Y`); pass the tile origin minus the frame centre as a uniform and add it to the local
position in the shader, so no texel stores absolute canvas coordinates of a large frame.

## Order map (Core `OrderMap`, 2048 × 1088)

- Six 512 × 512 tiles for the pairs of regular sets by list position (0,1), (0,2), (0,3), (1,2), (1,3), (2,3), four
  per row from the top left; below them, at y = 1024, four 512 × 64 tiles "set k × single Bézier strips".
- Set-pair tile (a, b), a < b: x = strip of set a, y = strip of set b, both at `TexelOf(n) = n mod 512`. Bézier tile k:
  x = strip of set k, y = list index of the Bézier strip.
- Texel = `OrderTexel`: bit 23 = the x-axis strip is on top, bit 22 = manual override, bits 0–21 = override rank
  (larger = newer, 0 without an override). The CPU buffer is RGB, 3 bytes per texel; the texture adds A = 255.

## Guide table (Core `GuideTable`, 12 288 × 2 rows per set)

- Set r owns rows 2r and 2r + 1, read as one run of 24 576 texels: texel L is at (L mod 12 288, 2r + L / 12 288).
- Node i (texels 3i .. 3i + 2): position, slope, index of the first breakpoint of interval [i, i + 1]; node 2047 holds
  the breakpoint total. Breakpoint j (texels 6144 + 4j ..): fraction κ / 2²⁴ in its interval, position, slope left, slope right.
- Position = `PositionBasePx + q · PositionStepPx`, slope = (q − 2²³) / 2¹⁴; the per-row constants (`GuideTableRow`:
  axes, node spacing, base, step, pitch, half width) are uniforms.
- Decoding is `GuideTable.Evaluate`: node interval from `(along − AlongStartPx) / NodeSpacingPx`, linear extrapolation
  outside, cubic Hermite inside; an interval with breakpoints is split by a 13-step binary search (`BreakSearchSteps`)
  into Hermite pieces between node and breakpoint values. `GuideTable.Hit` turns it into the strip hit.

## Bézier layer atlases (Render `BezierLayerAtlas`, two textures of 4096 × 2048)

- Both textures share one slot layout. A tile of size S (1024, 512, 256, from `TilePlan`) uses slots of S × S, row by
  row from the top left: 8, 32 or 128 slots (`TilePlanOptions.Default` = 8 at 1024). Tile-local pixel (x, y) of slot k
  is texel `SlotOrigin(k, S) + (x, y)`; edge tiles use the top-left part of each slot.
- Slot k of a pixel holds the k-th single Bézier strip, in list order, whose reach (half width + shadow limit,
  `BezierStripShape.ReachPx`) covers the pixel centre. Slots of a pixel are packed from 0; the first empty slot ends
  the list. Loop over at most `BezierLayerBake.SlotCount` slots (a uniform) and stop at the first empty one.
- **Distance texture:** signed distance from the strip edge at the pixel centre (half width − distance to the
  polyline, positive inside), offset binary: d = (q − 2²³) / 256 px, saturated to [−32 768, 32 768 − 1/256].
- **Identity texture:** R = list index + 1 (0 = empty slot); G, B = caster ramp u, 16-bit unorm (G = high byte):
  u = clamp(sd(q) / rampWidth + 0.5, 0, 1) with q = p − offset of that strip (`BezierCasterSample`, the shadow
  geometry already limited by the strip's shadow limit). The ramp is baked from the strip's polyline at q, so the
  shadow does not depend on texels outside the tile; u = 0 when the bake had no caster samples.
- A self-crossing strip is one layer: its distance is that of the nearest segment and its alpha composites once;
  there is no shadow between passes of one strip.
- More layers on one pixel than slots: `TilePlan` splits the tile to 512 and 256 px, then adds passes; pass j holds
  layers [j · capacity, (j + 1) · capacity) in slots from 0. The reference decoder is `BezierLayerAtlas.ReadLayers`;
  it equals `BezierStripIndex.Query` at the pixel centre (tests).
- CPU memory: 64 MiB for both textures plus 28 MiB of baker scratch (`BezierLayerAtlasBaker.ScratchBytes`).
