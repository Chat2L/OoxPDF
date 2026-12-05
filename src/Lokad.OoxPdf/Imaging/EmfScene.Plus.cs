namespace Lokad.OoxPdf.Imaging;

internal sealed partial class EmfScene
{
    private sealed partial class EmfPlayer
    {
        // EMF+ Dual uses the ordinary EMF drawing stream exactly once. EMF+ Only
        // plays supported image objects itself and rejects unimplemented visible records.
        private bool plusHeaderSeen;
        private EmfMatrix plusWorld = EmfMatrix.Identity;
        private double plusPageScale = 1, plusDpiX = 96, plusDpiY = 96;
        private int plusPageUnit = 2;
        private EmfClip? plusClip;
        private readonly Dictionary<int, EmfBitmapOp> plusImages = [];
        private readonly List<(int Id, EmfMatrix World, double Scale, int Unit, EmfClip? Clip)> plusSaved = [];

        private void ReadComment(int p, int size)
        {
            if (size < 12) throw new InvalidDataException("EMF comment is truncated.");
            int bytes = I32(p + 8);
            if (bytes < 0 || bytes > size - 12) throw new InvalidDataException("EMF comment data is truncated.");
            if (bytes < 4 || I32(p + 12) != 0x2B464D45) return;
            int end = p + 12 + bytes;
            for (int q = p + 16; q < end;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (end - q < 12) throw new InvalidDataException("EMF+ record header is truncated.");
                int type = BitConverter.ToUInt16(data, q), flags = BitConverter.ToUInt16(data, q + 2);
                int length = I32(q + 4), payload = I32(q + 8);
                if (length < 12 || (length & 3) != 0 || length > end - q || payload < 0 || payload > length - 12)
                    throw new InvalidDataException("EMF+ record data is truncated.");
                if (type == 0x4001)
                {
                    RequireRecord(payload, 16);
                    plusHeaderSeen = true;
                    emfPlusOnly = (flags & 1) == 0;
                    plusDpiX = I32(q + 20); plusDpiY = I32(q + 24);
                    if (plusDpiX <= 0 || plusDpiY <= 0) throw new InvalidDataException("EMF+ logical resolution is invalid.");
                }
                else if (!plusHeaderSeen) throw new InvalidDataException("EMF+ header is missing.");
                else if (emfPlusOnly) PlayPlus(type, flags, q + 12, payload);
                q += length;
            }
        }

        private EmfMatrix PlusToDevice()
        {
            double Unit(double dpi) => plusPageUnit switch
            {
                2 => 1, 3 => dpi / 72, 4 => dpi, 5 => dpi / 300, 6 => dpi / 25.4,
                _ => throw new NotSupportedException("EMF+ page unit is not supported.")
            };
            return plusWorld.Then(new(Unit(plusDpiX) * plusPageScale, 0, 0, Unit(plusDpiY) * plusPageScale, 0, 0));
        }

        private void PlayPlus(int type, int flags, int q, int bytes)
        {
            switch (type)
            {
                case 0x4002: case 0x4003: return; // EOF and comments
                case 0x4004: throw new NotSupportedException("EMF+ GetDC drawing interleaving is not supported.");
                case 0x4008: PlusObject(flags, q, bytes); return;
                case 0x401A: case 0x401B: PlusDrawImage(flags, q, bytes, type == 0x401B); return;
                case 0x401E: case 0x401F: case 0x4020:
                    return; // vector/text quality state, no supported drawing depends on it
                case 0x4022:
                    if ((flags & 255) is not (0 or 3)) throw new NotSupportedException("EMF+ pixel offset mode is not supported.");
                    return;
                case 0x4024:
                    if ((flags & 255) != 0) throw new NotSupportedException("EMF+ compositing quality is not supported.");
                    return;
                case 0x4021: // Only nearest/default interpolation is exact for our bitmap image emission.
                    if ((flags & 255) is not (0 or 5))
                        throw new NotSupportedException("EMF+ bitmap interpolation mode is not supported.");
                    return;
                case 0x4023:
                    if ((flags & 255) != 0) throw new NotSupportedException("EMF+ source-copy compositing is not supported.");
                    return;
                case 0x4025:
                    RequireRecord(bytes, 4);
                    if (plusSaved.Count >= 64) throw new NotSupportedException("EMF+ graphics state nesting is too deep.");
                    plusSaved.Add((I32(q), plusWorld, plusPageScale, plusPageUnit, plusClip)); return;
                case 0x4026:
                    RequireRecord(bytes, 4);
                    int index = plusSaved.FindLastIndex(s => s.Id == I32(q));
                    if (index < 0) throw new InvalidDataException("EMF+ saved state is missing.");
                    var state = plusSaved[index];
                    (plusWorld, plusPageScale, plusPageUnit, plusClip) = (state.World, state.Scale, state.Unit, state.Clip);
                    plusSaved.RemoveRange(index, plusSaved.Count - index); return;
                case 0x402A: RequireRecord(bytes, 24); plusWorld = ReadTransform(q); return;
                case 0x402B: plusWorld = EmfMatrix.Identity; return;
                case 0x402C: RequireRecord(bytes, 24); PlusMultiply(ReadTransform(q), flags); return;
                case 0x402D: RequireRecord(bytes, 8); PlusMultiply(new(1, 0, 0, 1, F32(q), F32(q + 4)), flags); return;
                case 0x402E: RequireRecord(bytes, 8); PlusMultiply(new(F32(q), 0, 0, F32(q + 4), 0, 0), flags); return;
                case 0x402F:
                    RequireRecord(bytes, 4);
                    double angle = F32(q) * Math.PI / 180;
                    PlusMultiply(new(Math.Cos(angle), Math.Sin(angle), -Math.Sin(angle), Math.Cos(angle), 0, 0), flags); return;
                case 0x4030:
                    RequireRecord(bytes, 4); plusPageUnit = flags & 255; plusPageScale = F32(q);
                    if (!double.IsFinite(plusPageScale) || plusPageScale <= 0) throw new InvalidDataException("EMF+ page scale is invalid.");
                    return;
                case 0x4031: plusClip = null; return;
                case 0x4032:
                    RequireRecord(bytes, 16);
                    int mode = flags >> 8 & 15;
                    if (mode is not (0 or 1)) throw new NotSupportedException("EMF+ clip combination is not supported.");
                    if (mode == 0) plusClip = null;
                    if (plusClip is { Depth: >= 64 }) throw new NotSupportedException("EMF+ clip nesting is too deep.");
                    var matrix = PlusToDevice();
                    var segments = RectanglePath(F32(q), F32(q + 4), F32(q) + F32(q + 8), F32(q + 4) + F32(q + 12));
                    plusClip = new(plusClip, segments.Select(s =>
                    {
                        var point = matrix.Apply(s.X1, s.Y1);
                        return s with { X1 = point.X, Y1 = point.Y };
                    }).ToList(), false); return;
                default: throw new NotSupportedException($"EMF+ record type 0x{type:X4} is not supported.");
            }
        }

        private void PlusMultiply(EmfMatrix matrix, int flags) =>
            plusWorld = (flags & 0x2000) != 0 ? plusWorld.Then(matrix) : matrix.Then(plusWorld);

        private void PlusObject(int flags, int q, int bytes)
        {
            if ((flags & 0x8000) != 0) throw new NotSupportedException("EMF+ continued objects are not supported.");
            int id = flags & 255, kind = flags >> 8 & 127;
            plusImages.Remove(id);
            if (kind != 5) return; // A later unsupported drawing record will reject its object type.
            RequireRecord(bytes, 28);
            if (I32(q + 4) != 1) throw new NotSupportedException("EMF+ nested metafile images are not supported.");
            int width = I32(q + 8), height = I32(q + 12), stride = I32(q + 16), format = I32(q + 20), encoding = I32(q + 24);
            if (encoding == 0) ImagePixelBudget.Check(width, height, "EMF+");
            byte[] rgb; byte[]? alpha;
            if (encoding == 1)
            {
                byte[] image = data.AsSpan(q + 28, bytes - 28).ToArray();
                string? contentType = OoxImageDecoder.Sniff(image);
                if (contentType is not ("image/png" or "image/jpeg" or "image/gif" or "image/tiff" or "image/bmp"))
                    throw new NotSupportedException("EMF+ compressed bitmap encoding is not supported.");
                using var pixels = OoxImageDecoder.DecodePixelsOwned(contentType, image, cancellationToken);
                // Compressed image dimensions come from the encoded image, not the optional header dimensions.
                (width, height, rgb, alpha) = (pixels.Width, pixels.Height, pixels.Rgb, pixels.Alpha);
            }
            else if (encoding == 0)
            {
                int bpp = format switch { 0x21808 => 3, 0x22009 or 0x26200A or 0xE200B => 4, _ => 0 };
                if (bpp == 0) throw new NotSupportedException("EMF+ raw bitmap pixel format is not supported.");
                if (stride < width * (long)bpp || stride * (long)height > bytes - 28)
                    throw new InvalidDataException("EMF+ raw bitmap rows are truncated or unsupported.");
                rgb = new byte[checked(width * height * 3)];
                alpha = format is 0x26200A or 0xE200B ? new byte[width * height] : null;
                for (int y = 0; y < height; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int x = 0; x < width; x++)
                    {
                        int source = q + 28 + y * stride + x * bpp, target = y * width + x;
                        int a = alpha is null ? 255 : data[source + 3];
                        if (alpha is not null) alpha[target] = (byte)a;
                        for (int c = 0; c < 3; c++)
                        {
                            int value = data[source + 2 - c];
                            rgb[target * 3 + c] = format == 0xE200B
                                ? a == 0 ? (byte)0 : (byte)Math.Min(255, (value * 255 + a / 2) / a) : (byte)value;
                        }
                    }
                }
            }
            else throw new NotSupportedException("EMF+ bitmap encoding is not supported.");
            plusImages[id] = Pixels(EmfMatrix.Identity, width, height, rgb, alpha, null);
        }

        private void PlusDrawImage(int flags, int q, int bytes, bool points)
        {
            bool compressed = (flags & 0x4000) != 0;
            if ((flags & 0x0800) != 0) throw new NotSupportedException("EMF+ relative image points are not supported.");
            RequireRecord(bytes, points ? 28 + (compressed ? 12 : 24) : 24 + (compressed ? 8 : 16));
            if (!plusImages.TryGetValue(flags & 255, out var image)) throw new InvalidDataException("EMF+ image object is missing.");
            if (I32(q) != -1) throw new NotSupportedException("EMF+ image attributes are not supported.");
            if (I32(q + 4) != 2) throw new NotSupportedException("EMF+ image source unit must be pixels.");
            double sx = F32(q + 8), sy = F32(q + 12), sw = F32(q + 16), sh = F32(q + 20);
            if (!Integral(sx) || !Integral(sy) || !Integral(sw) || !Integral(sh) || sw <= 0 || sh <= 0 ||
                sx < 0 || sy < 0 || sx + sw > image.SrcWidth || sy + sh > image.SrcHeight)
                throw new NotSupportedException("EMF+ source rectangle is not a contained pixel rectangle.");
            int p = q + (points ? 28 : 24), step = compressed ? 2 : 4;
            double Coordinate(int index) => compressed ? BitConverter.ToInt16(data, p + index * step) : F32(p + index * step);
            EmfMatrix placement;
            if (points)
            {
                if (I32(q + 24) != 3) throw new InvalidDataException("EMF+ image requires three destination points.");
                double x = Coordinate(0), y = Coordinate(1);
                placement = new(Coordinate(2) - x, Coordinate(3) - y, Coordinate(4) - x, Coordinate(5) - y, x, y);
            }
            else placement = new(Coordinate(2), 0, 0, Coordinate(3), Coordinate(0), Coordinate(1));
            int width = (int)sw, height = (int)sh;
            byte[] rgb = new byte[width * height * 3];
            byte[]? alpha = image.Alpha is null ? null : new byte[width * height];
            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int source = ((int)sy + y) * image.SrcWidth + (int)sx;
                Array.Copy(image.Rgb!, source * 3, rgb, y * width * 3, width * 3);
                if (alpha is not null) Array.Copy(image.Alpha!, source, alpha, y * width, width);
            }
            ops.Add(Pixels(placement.Then(PlusToDevice()), width, height, rgb, alpha, plusClip));
        }
    }
}
