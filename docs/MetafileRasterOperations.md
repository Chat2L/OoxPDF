# Managed metafile bitmap playback

EMF `BitBlt`, `StretchBlt`, and `StretchDIBits` now evaluate ROP3 truth tables rather
than accepting only SRCCOPY. Source-independent brush/black/white fills and inverse
fills work without a source DIB; fills that depend only on the brush paint exact vector
rectangles, so table gridlines keep their authored thickness. A source-free pattern operation with the hollow (null)
brush paints nothing, as in GDI. Destination-dependent operations read previously
painted opaque bitmap pixels or solid, unstroked rectangle fills. All 256 Boolean
ROP truth tables share one implementation. Other pattern operands currently require
a solid brush.

Identity pixels stay transparent. This also supports the common SRCAND mask plus
SRCPAINT image sequence without inventing a white background. A ROP that requires
unknown destination bits retains an unsupported-image diagnostic. Destination
compositing is bounded, safe managed code at integer device-pixel coordinates.
Unchanged vector content remains vector content in the emitted PDF.

Related records now include:

- `MaskBlt`: monochrome masks select foreground/background ROP3 functions from ROP4.
- `AlphaBlend`: constant alpha and premultiplied 32-bit BGRA source alpha.
- `TransparentBlt`: RGB color-key transparency.
- `SetDIBitsToDevice`: full scan payloads.
- `PlgBlt`: unmasked parallelogram placement with an identity source transform.

Source cropping, top-down/bottom-up DIBs, reflected extents, destination world
transforms and clipping are retained. Memory-DC source coordinates for BitBlt are
top-down, unlike bottom-up DIB-coordinate transfers. Bitmap offsets and lengths
must stay within their own record. Pixel budgets and cancellation apply to decoding
and compositing; the shipped library uses no native interop or unsafe memory access.

EMF+ Dual files continue to use their EMF drawing stream once. EMF+ Only supports
bitmap image objects (common raw RGB/ARGB/PARGB and compressed PNG/JPEG/GIF/TIFF/BMP),
DrawImage/DrawImagePoints, source crops, world/page transforms, rectangular clips,
and save/restore. Alpha is preserved. Unsupported EMF+ drawing or compositing modes
remain diagnosed; they are not silently discarded.

Remaining fallback cases include patterned brushes, palette-index DIBs, RLE DIBs,
partial scan payloads, masked PlgBlt, unsupported source transforms, destination
ROPs over unresolved vector/partially transparent content, nonrectangular ROP clips,
fractional/rotated destination ROP grids and unknown transparent backdrops. EMF+
continued objects, nested metafile objects, image attributes, relative image points,
non-pixel source units, GetDC interleaving, unsupported pixel-offset/compositing-quality
settings and unimplemented drawing records also remain unsupported.
WMF raster-operation support is unchanged.

Validation: 12 focused `EmfRasterTests` methods test ROP truth tables, independently
specified pixel results, masks, source orientation/cropping, transforms, transparency,
EMF+ Only/Dual behavior, malformed record bounds, cancellation and retained failures.
The `pptx-images` group passes on the offline macOS host. Office/PDFium visual
comparison is not available in this workspace; production document acceptance
rates have not been measured.
