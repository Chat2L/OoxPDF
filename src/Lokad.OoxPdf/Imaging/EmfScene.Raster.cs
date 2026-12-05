namespace Lokad.OoxPdf.Imaging;

internal sealed partial class EmfScene
{
    // ROP3's high byte is a truth table indexed by (pattern, source, destination).
    // This evaluates all 256 Boolean raster operations, independently per color bit.
    internal static byte RasterByte(byte rop, byte pattern, byte source, byte destination)
    {
        int value = 0;
        for (int bit = 0; bit < 8; bit++)
        {
            int index = ((pattern >> bit & 1) << 2) | ((source >> bit & 1) << 1) | (destination >> bit & 1);
            value |= (rop >> index & 1) << bit;
        }
        return (byte)value;
    }

    private static bool DependsOn(byte rop, int operand)
    {
        for (int i = 0; i < 8; i++)
            if ((rop >> i & 1) != (rop >> (i ^ operand) & 1)) return true;
        return false;
    }

    private static EmfBitmapOp Pixels(EmfMatrix matrix, int width, int height, byte[] rgb, byte[]? alpha,
        EmfClip? clip, byte rop = 0xCC, uint pattern = 0, bool rasterMask = false) => new()
    {
        UnitToDevice = matrix, SrcX = 0, SrcY = 0, SrcWidth = width, SrcHeight = height,
        InfoOffset = 0, InfoLength = 0, BitsOffset = 0, BitsLength = 0,
        Rgb = rgb, Alpha = alpha, Clip = clip, RasterOperation = rop, Pattern = pattern, RasterMask = rasterMask
    };

    private sealed partial class EmfPlayer
    {
        private static void RequireRecord(int size, int minimum)
        {
            if (size < minimum) throw new InvalidDataException("EMF bitmap record is truncated.");
        }

        private uint RasterPattern(byte rop)
        {
            if (!DependsOn(rop, 4)) return 0;
            var brush = (BrushObject)dc.Brush;
            if (brush.IsNull || brush.Unsupported is not null || (brush.Color & 0x01000000u) != 0)
                throw new NotSupportedException("EMF raster operation requires an unsupported pattern brush.");
            // ROP2 only applies to pen drawing, not to a BitBlt's ROP3 brush operand.
            return brush.Color;
        }

        private void RasterBlock(int x, int y, int width, int height, byte rop)
        {
            if (width == 0 || height == 0 || rop == 0xAA) return;
            if (DependsOn(rop, 2)) throw new NotSupportedException("EMF raster operation requires a missing source bitmap.");
            // GDI paints nothing for a pattern operation with the hollow (null) brush.
            if (DependsOn(rop, 4) && ((BrushObject)dc.Brush).IsNull) return;
            if (!DependsOn(rop, 1))
            {
                // Brush-only results (PATCOPY, NOTPATCOPY, BLACKNESS, WHITENESS) are solid fills.
                // Keep them as exact vector rectangles: Excel draws table gridlines this way,
                // and device-pixel snapping thickens every rule.
                uint pattern = RasterPattern(rop);
                uint color = RasterByte(rop, (byte)pattern, 0, 0) | (uint)RasterByte(rop, (byte)(pattern >> 8), 0, 0) << 8 |
                    (uint)RasterByte(rop, (byte)(pattern >> 16), 0, 0) << 16;
                ops.Add(new EmfPathOp { Segments = MapToDevice(RectanglePath(x, y, x + width, y + height)), FillColor = color, Clip = dc.Clip });
                return;
            }
            ops.Add(Pixels(new EmfMatrix(width, 0, 0, height, x, y).Then(LogicalToDevice()),
                1, 1, [0, 0, 0], null, dc.Clip, rop, RasterPattern(rop)));
        }

        private void StretchDibits(int p)
        {
            byte rop = (byte)(I32(p + 68) >> 16);
            if (rop == 0xAA) return;
            if (!DependsOn(rop, 2))
            {
                RasterBlock(I32(p + 24), I32(p + 28), I32(p + 72), I32(p + 76), rop);
                return;
            }
            AddBitmap(I32(p + 24), I32(p + 28), I32(p + 72), I32(p + 76), I32(p + 32), I32(p + 36), I32(p + 40), I32(p + 44),
                I32(p + 48), I32(p + 52), I32(p + 56), I32(p + 60), I32(p + 64), p,
                rop, RasterPattern(rop), recordLength: I32(p + 4));
        }

        private void BitBlt(int p, bool stretch)
        {
            byte rop = (byte)(I32(p + 40) >> 16);
            if (rop == 0xAA) return;
            int width = I32(p + 32), height = I32(p + 36);
            if (!DependsOn(rop, 2))
            {
                RasterBlock(I32(p + 24), I32(p + 28), width, height, rop);
                return;
            }
            var source = SourceRectangle(p, stretch ? I32(p + 100) : width, stretch ? I32(p + 104) : height);
            AddBitmap(I32(p + 24), I32(p + 28), width, height, source.X, source.Y, source.Width, source.Height,
                I32(p + 84), I32(p + 88), I32(p + 92), I32(p + 96), I32(p + 80), p,
                rop, RasterPattern(rop), dibCoordinates: false, recordLength: I32(p + 4));
        }

        private (int X, int Y, int Width, int Height) SourceRectangle(int p, int width, int height)
        {
            EmfMatrix source = ReadTransform(p + 52);
            if (source.B != 0 || source.C != 0)
                throw new NotSupportedException("EMF bitmap source rotation or shear is not supported.");
            (double x, double y) = source.Apply(I32(p + 44), I32(p + 48));
            static int Integral(double n) => double.IsFinite(n) && n >= int.MinValue && n <= int.MaxValue && n == Math.Truncate(n)
                ? (int)n : throw new NotSupportedException("EMF bitmap source transform is not pixel-aligned.");
            return (Integral(x), Integral(y), Integral(width * source.A), Integral(height * source.D));
        }

        private void PlgBlt(int p)
        {
            if (I32(p + 128) != 0 || I32(p + 136) != 0)
                throw new NotSupportedException("EMF parallelogram blit with a mask is not supported.");
            EmfMatrix transform = ReadTransform(p + 64);
            if (transform != EmfMatrix.Identity)
                throw new NotSupportedException("EMF parallelogram source transform is not supported.");
            int width = I32(p + 56), height = I32(p + 60);
            if (width <= 0 || height <= 0) throw new NotSupportedException("EMF parallelogram source extent is not positive.");
            int before = ops.Count;
            AddBitmap(0, 0, width, height, I32(p + 48), I32(p + 52), width, height,
                I32(p + 96), I32(p + 100), I32(p + 104), I32(p + 108), I32(p + 92), p,
                dibCoordinates: false, recordLength: I32(p + 4));
            if (ops.Count == before) return;
            var bitmap = (EmfBitmapOp)ops[^1];
            using var pixels = SceneForDecode().DecodeBitmap(bitmap, cancellationToken);
            if (pixels.Width != width || pixels.Height != height)
                throw new NotSupportedException("EMF parallelogram source rectangle extends beyond its bitmap.");
            double x = I32(p + 24), y = I32(p + 28);
            var placement = new EmfMatrix(I32(p + 32) - x, I32(p + 36) - y, I32(p + 40) - x, I32(p + 44) - y, x, y);
            ops[^1] = Pixels(placement.Then(LogicalToDevice()), width, height, pixels.Rgb, pixels.Alpha, bitmap.Clip);
        }

        private void MaskBlt(int p)
        {
            byte foreground = (byte)(I32(p + 40) >> 16), background = (byte)(I32(p + 40) >> 24);
            int width = I32(p + 32), height = I32(p + 36);
            if (width <= 0 || height <= 0) throw new NotSupportedException("EMF masked blit has a nonpositive extent.");
            ImagePixelBudget.Check(width, height, "EMF mask");
            var placement = new EmfMatrix(width, 0, 0, height, I32(p + 24), I32(p + 28)).Then(LogicalToDevice());
            byte[] rgb;
            if (DependsOn(foreground, 2) || DependsOn(background, 2))
            {
                var source = SourceRectangle(p, width, height);
                if (source.Width != width || source.Height != height)
                    throw new NotSupportedException("EMF masked source transform scales the bitmap.");
                int before = ops.Count;
                AddBitmap(I32(p + 24), I32(p + 28), width, height, source.X, source.Y, width, height,
                    I32(p + 84), I32(p + 88), I32(p + 92), I32(p + 96), I32(p + 80), p,
                    dibCoordinates: false, recordLength: I32(p + 4));
                if (ops.Count == before) return;
                var sourceOp = (EmfBitmapOp)ops[^1];
                ops.RemoveAt(ops.Count - 1);
                using var pixels = SceneForDecode().DecodeBitmap(sourceOp, cancellationToken);
                if (pixels.Width != width || pixels.Height != height)
                    throw new NotSupportedException("EMF masked source rectangle extends beyond its bitmap.");
                rgb = pixels.Rgb;
            }
            else rgb = new byte[width * height * 3];
            int info = I32(p + 112), infoBytes = I32(p + 116), bits = I32(p + 120), bitBytes = I32(p + 124);
            if (info < 128 || infoBytes < 40 || bits < 128 || bitBytes <= 0 ||
                info + (long)infoBytes > I32(p + 4) || bits + (long)bitBytes > I32(p + 4))
                throw new InvalidDataException("EMF mask bitmap extends beyond its record.");
            if (I32(p + 108) != 0 || I32(p + info + 16) != 0 || BitConverter.ToUInt16(data, p + info + 14) != 1 ||
                I32(p + info) < 40 || BitConverter.ToUInt16(data, p + info + 12) != 1)
                throw new NotSupportedException("EMF mask must be an uncompressed monochrome DIB.");
            int mw = I32(p + info + 4), mh = Math.Abs(I32(p + info + 8));
            ImagePixelBudget.Check(mw, mh, "EMF mask");
            int mx = I32(p + 100), my = I32(p + 104), stride = checked((mw + 31) / 32 * 4);
            if (mx < 0 || my < 0 || mx + (long)width > mw || my + (long)height > mh || stride * (long)mh > bitBytes)
                throw new InvalidDataException("EMF mask source rectangle or pixels are truncated.");
            byte[] front = new byte[width * height], back = new byte[width * height];
            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int row = I32(p + info + 8) > 0 ? mh - 1 - my - y : my + y;
                for (int x = 0; x < width; x++)
                {
                    bool bit = (data[p + bits + row * stride + (mx + x) / 8] & (128 >> ((mx + x) % 8))) != 0;
                    front[y * width + x] = bit ? (byte)255 : (byte)0;
                    back[y * width + x] = bit ? (byte)0 : (byte)255;
                }
            }
            ops.Add(Pixels(placement, width, height, rgb, front, dc.Clip, foreground, RasterPattern(foreground), true));
            ops.Add(Pixels(placement, width, height, rgb, back, dc.Clip, background, RasterPattern(background), true));
        }

        private void SetDibits(int p)
        {
            int info = I32(p + 48), length = I32(p + 52), start = I32(p + 68), scans = I32(p + 72);
            if (info < 76 || length < 40 || info + (long)length > I32(p + 4))
                throw new InvalidDataException("EMF scan bitmap header is truncated.");
            int height = Math.Abs(I32(p + info + 8));
            // Partial scan payloads use a different row origin; keep them explicit until supported.
            if (start != 0 || scans != height)
                throw new NotSupportedException("EMF partial scan bitmap transfer is not supported.");
            AddBitmap(I32(p + 24), I32(p + 28), I32(p + 40), I32(p + 44), I32(p + 32), I32(p + 36), I32(p + 40), I32(p + 44),
                info, length, I32(p + 56), I32(p + 60), I32(p + 64), p, recordLength: I32(p + 4));
        }

        private void TransparentBlt(int p)
        {
            int before = ops.Count;
            AddBltSource(p);
            if (ops.Count == before) return;
            var bitmap = (EmfBitmapOp)ops[^1];
            using var pixels = SceneForDecode().DecodeBitmap(bitmap, cancellationToken);
            byte[] alpha = new byte[pixels.Width * pixels.Height];
            uint key = (uint)I32(p + 40) & 0xFFFFFFu;
            for (int i = 0; i < alpha.Length; i++)
                alpha[i] = Color(pixels.Rgb, i) == key ? (byte)0 : (byte)255;
            ops[^1] = Pixels(bitmap.UnitToDevice, pixels.Width, pixels.Height, pixels.Rgb, alpha, bitmap.Clip);
        }

        private void AddBltSource(int p)
        {
            var source = SourceRectangle(p, I32(p + 100), I32(p + 104));
            AddBitmap(I32(p + 24), I32(p + 28), I32(p + 32), I32(p + 36), source.X, source.Y, source.Width, source.Height,
                I32(p + 84), I32(p + 88), I32(p + 92), I32(p + 96), I32(p + 80), p,
                dibCoordinates: false, recordLength: I32(p + 4));
        }

        private void AlphaBlend(int p)
        {
            uint blend = (uint)I32(p + 40);
            int constant = (int)(blend >> 16 & 255);
            bool perPixel = (blend >> 24) == 1;
            if ((blend & 0xFFFF) != 0 || (blend >> 24) > 1)
                throw new NotSupportedException("EMF alpha blend function is not supported.");
            int before = ops.Count;
            AddBltSource(p);
            if (ops.Count == before) return;
            var bitmap = (EmfBitmapOp)ops[^1];
            using var pixels = SceneForDecode().DecodeBitmap(bitmap, cancellationToken);
            byte[] rgb = pixels.Rgb.ToArray(), alpha = new byte[pixels.Width * pixels.Height];
            if (perPixel && (BitConverter.ToUInt16(data, bitmap.InfoOffset + 14) != 32 || I32(bitmap.InfoOffset + 16) != 0))
                throw new NotSupportedException("EMF per-pixel alpha requires a 32-bit BGRA bitmap.");
            int wholeWidth = I32(bitmap.InfoOffset + 4), signedHeight = I32(bitmap.InfoOffset + 8);
            for (int y = 0; y < pixels.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int row = signedHeight > 0 ? Math.Abs(signedHeight) - 1 - bitmap.SrcY - y : bitmap.SrcY + y;
                for (int x = 0; x < pixels.Width; x++)
                {
                    int i = y * pixels.Width + x;
                    int a = perPixel ? data[bitmap.BitsOffset + (row * wholeWidth + bitmap.SrcX + x) * 4 + 3] : 255;
                    alpha[i] = (byte)((a * constant + 127) / 255);
                    if (perPixel)
                        for (int c = 0; c < 3; c++)
                            rgb[i * 3 + c] = a == 0 ? (byte)0 : (byte)Math.Min(255, (rgb[i * 3 + c] * 255 + a / 2) / a);
                }
            }
            ops[^1] = Pixels(bitmap.UnitToDevice, pixels.Width, pixels.Height, rgb, alpha, bitmap.Clip);
        }

        private EmfScene SceneForDecode() => new(data, frameLeft, frameTop, frameWidth, frameHeight, ops);
        private static uint Color(byte[] rgb, int i) => (uint)(rgb[i * 3] | rgb[i * 3 + 1] << 8 | rgb[i * 3 + 2] << 16);

        private List<EmfOp> ResolveRasterOperations()
        {
            var resolved = new List<EmfOp>(ops.Count);
            var cache = new Dictionary<EmfBitmapOp, DecodedPixels>();
            var scene = SceneForDecode();
            DecodedPixels Decode(EmfBitmapOp b)
            {
                if (!cache.TryGetValue(b, out var pixels)) cache[b] = pixels = scene.DecodeBitmap(b, cancellationToken);
                return pixels;
            }
            try
            {
                foreach (EmfOp op in ops)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (op is not EmfBitmapOp bitmap || bitmap.RasterOperation == 0xCC) { resolved.Add(op); continue; }
                    byte rop = bitmap.RasterOperation;
                    if (rop == 0xAA) continue;
                    var source = Decode(bitmap);
                    bool needsDestination = DependsOn(rop, 1);
                    EmfMatrix m = bitmap.UnitToDevice;
                    int width = source.Width, height = source.Height;
                    if (needsDestination)
                    {
                        // Exact GDI device-pixel compositing; do not guess rotated/fractional pixel coverage.
                        if (m.B != 0 || m.C != 0 || !Integral(m.A) || !Integral(m.D) || !Integral(m.E) || !Integral(m.F))
                            throw new NotSupportedException("EMF destination raster operation is not aligned to device pixels.");
                        width = checked((int)Math.Abs(m.A)); height = checked((int)Math.Abs(m.D));
                    }
                    ImagePixelBudget.Check(width, height, "EMF raster operation");
                    byte[] rgb = new byte[checked(width * height * 3)], alpha = new byte[checked(width * height)];
                    for (int y = 0; y < height; y++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        for (int x = 0; x < width; x++)
                        {
                            int i = y * width + x;
                            int si = Math.Min(source.Height - 1, (int)((y + .5) * source.Height / height)) * source.Width +
                                Math.Min(source.Width - 1, (int)((x + .5) * source.Width / width));
                            if (bitmap.RasterMask && source.Alpha?[si] == 0) continue;
                            uint s = Color(source.Rgb, si), p = bitmap.Pattern;
                            uint low = Evaluate(rop, p, s, 0), high = Evaluate(rop, p, s, 0xFFFFFFu);
                            // Identity pixels are transparent even when the metafile backdrop is unknown.
                            if (low == 0 && high == 0xFFFFFFu) continue;
                            (double dx, double dy) = m.Apply((x + .5) / width, (y + .5) / height);
                            if (low != high && !InsideClip(bitmap.Clip, dx, dy)) continue;
                            uint result = low == high ? low : Evaluate(rop, p, s, Destination(resolved, dx, dy, Decode));
                            rgb[i * 3] = (byte)result; rgb[i * 3 + 1] = (byte)(result >> 8); rgb[i * 3 + 2] = (byte)(result >> 16);
                            alpha[i] = 255;
                        }
                    }
                    resolved.Add(Pixels(m, width, height, rgb, alpha.All(a => a == 255) ? null : alpha, bitmap.Clip));
                }
                return resolved;
            }
            finally { foreach (var pixels in cache.Values) pixels.Dispose(); }
        }

        private static bool Integral(double x) => double.IsFinite(x) && x == Math.Truncate(x) && Math.Abs(x) <= int.MaxValue;
        private static uint Evaluate(byte rop, uint p, uint s, uint d) =>
            (uint)(RasterByte(rop, (byte)p, (byte)s, (byte)d) |
            RasterByte(rop, (byte)(p >> 8), (byte)(s >> 8), (byte)(d >> 8)) << 8 |
            RasterByte(rop, (byte)(p >> 16), (byte)(s >> 16), (byte)(d >> 16)) << 16);

        private static bool ContainsRectangle(List<EmfSegment> segments, double x, double y, out bool contains, bool evenOdd = false)
        {
            contains = false;
            if (segments.Count == 0) return true;
            // Multiple disjoint region rectangles also occur in clips. Reject all other geometry.
            if (segments.Count % 5 != 0) return false;
            int winding = 0, hits = 0;
            for (int i = 0; i < segments.Count; i += 5)
            {
                var a = segments[i]; var b = segments[i + 1]; var c = segments[i + 2]; var d = segments[i + 3];
                if (a.Kind != EmfSegmentKind.Move || b.Kind != EmfSegmentKind.Line || c.Kind != EmfSegmentKind.Line ||
                    d.Kind != EmfSegmentKind.Line || segments[i + 4].Kind != EmfSegmentKind.Close ||
                    a.Y1 != b.Y1 || b.X1 != c.X1 || c.Y1 != d.Y1 || d.X1 != a.X1) return false;
                if (x >= Math.Min(a.X1, c.X1) && x < Math.Max(a.X1, c.X1) &&
                    y >= Math.Min(a.Y1, c.Y1) && y < Math.Max(a.Y1, c.Y1))
                {
                    hits++;
                    winding += Math.Sign((b.X1 - a.X1) * (c.Y1 - b.Y1));
                }
            }
            contains = evenOdd ? (hits & 1) != 0 : winding != 0;
            return true;
        }

        private static bool InsideClip(EmfClip? clip, double x, double y)
        {
            for (; clip is not null; clip = clip.Parent)
            {
                if (!ContainsRectangle(clip.Segments, x, y, out bool inside, clip.EvenOdd))
                    throw new NotSupportedException("EMF raster operation intersects a nonrectangular clip.");
                if (!inside) return false;
            }
            return true;
        }

        private static uint Destination(List<EmfOp> prior, double x, double y, Func<EmfBitmapOp, DecodedPixels> decode)
        {
            for (int i = prior.Count - 1; i >= 0; i--)
            {
                var op = prior[i];
                if (op is EmfTextOp) continue; // invisible text; its outline paths own the paint.
                if (!InsideClip(op.Clip, x, y)) continue;
                if (op is EmfBitmapOp b)
                {
                    var m = b.UnitToDevice;
                    double determinant = m.A * m.D - m.B * m.C;
                    if (!double.IsFinite(determinant) || determinant == 0) continue;
                    double u = ((x - m.E) * m.D - (y - m.F) * m.C) / determinant;
                    double v = ((y - m.F) * m.A - (x - m.E) * m.B) / determinant;
                    if (u < 0 || u >= 1 || v < 0 || v >= 1) continue;
                    var pixels = decode(b);
                    int index = Math.Min(pixels.Height - 1, (int)(v * pixels.Height)) * pixels.Width + Math.Min(pixels.Width - 1, (int)(u * pixels.Width));
                    int a = pixels.Alpha?[index] ?? 255;
                    if (a == 0) continue;
                    if (a != 255) throw new NotSupportedException("EMF raster destination has fractional alpha.");
                    return Color(pixels.Rgb, index);
                }
                if (op is EmfPathOp path)
                {
                    if (path.Stroke is not null || !ContainsRectangle(path.Segments, x, y, out bool inside, path.EvenOdd))
                        throw new NotSupportedException("EMF raster destination requires vector rasterization.");
                    if (inside && path.FillColor is { } fill) return fill;
                }
            }
            throw new NotSupportedException("EMF raster operation depends on an unknown transparent backdrop.");
        }
    }
}
