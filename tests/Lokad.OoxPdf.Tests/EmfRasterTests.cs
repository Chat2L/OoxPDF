using Lokad.OoxPdf.Imaging;
using Lokad.OoxPdf.Pdf;

namespace Lokad.OoxPdf.Tests;

internal static class EmfRasterTests
{
    public static void EmfAllRasterTruthTablesMatchBooleanInputs()
    {
        for (int rop = 0; rop < 256; rop++)
        for (int p = 0; p < 2; p++) for (int s = 0; s < 2; s++) for (int d = 0; d < 2; d++)
        {
            byte expected = (rop & (1 << (4 * p + 2 * s + d))) != 0 ? (byte)255 : (byte)0;
            TestAssert.Equal(expected, EmfScene.RasterByte((byte)rop, (byte)(p * 255), (byte)(s * 255), (byte)(d * 255)));
        }
        TestAssert.Equal((byte)0x26, EmfScene.RasterByte(0x66, 0, 0x35, 0x13)); // SRCINVERT
        TestAssert.Equal((byte)0xEC, EmfScene.RasterByte(0x55, 0, 0, 0x13)); // DSTINVERT
    }

    public static void EmfBitBltStretchBltAndDibitsRenderRasterOperations()
    {
        foreach (int type in new[] { 76, 77, 81 })
        foreach (byte rop in new byte[] { 0xCC, 0x33, 0x88, 0xEE, 0x66, 0x44, 0xBB, 0xC0, 0xFB, 0x5A })
        {
            byte[] background = [0x13, 0x24, 0x35, 0x46, 0x57, 0x68];
            byte[] source = [0x35, 0x69, 0xA5, 0x71, 0x82, 0x93];
            var scene = EmfScene.Read(Emf(2, 1, Blt(81, 0xCC, background), Blt(type, rop, source)));
            var last = (EmfBitmapOp)scene.Ops[^1];
            using var result = scene.DecodeBitmap(last);
            for (int i = 0; i < source.Length; i++)
            {
                byte expected = EmfScene.RasterByte(rop, 255, source[i], background[i]);
                TestAssert.Equal(expected, result.Rgb[i]);
            }
        }
    }

    public static void EmfSourceFreeRopsUseDestinationAndBrush()
    {
        var scene = EmfScene.Read(Emf(2, 1, Blt(81, 0xCC, [10, 20, 30, 40, 50, 60]), Blt(76, 0x55, null)));
        using var inverted = scene.DecodeBitmap((EmfBitmapOp)scene.Ops[^1]);
        TestAssert.True(inverted.Rgb.SequenceEqual(new byte[] {245,235,225,215,205,195}), "DSTINVERT must read the existing pixels.");
        // Brush-only fills (0x00, 0xFF, 0xF0, 0x0F) render as vector rectangles:
        // EmfBrushOnlyRopsPaintExactVectorRectangles checks their colors.
        TestAssert.Equal(0, EmfScene.Read(Emf(2, 1, Blt(76, 0xAA, null))).Ops.Count);
    }

    // Slide pictures saved by PowerPoint open with a PATCOPY over the frame while the stock
    // NULL_BRUSH is selected, then draw the picture. GDI paints nothing with the hollow brush
    // (as did this player before ROP3 evaluation, and LibreOffice); flagging the record sent
    // decks that already rendered natively to the fallback renderer.
    public static void EmfPatternRopWithNullBrushPaintsNothing()
    {
        byte[] nullBrush = Record(37, 12); Put(nullBrush, 8, unchecked((int)0x80000005));
        byte[] whiteBrush = Record(37, 12); Put(whiteBrush, 8, unchecked((int)0x80000000));
        byte[] picture = [10, 20, 30, 40, 50, 60];
        var scene = EmfScene.Read(Emf(2, 1, nullBrush, Blt(76, 0xF0, null), whiteBrush, Blt(81, 0xCC, picture), nullBrush, Blt(76, 0xAA, null)));
        var bitmap = (EmfBitmapOp)scene.Ops.Single();
        using var pixels = scene.DecodeBitmap(bitmap);
        TestAssert.True(pixels.Rgb.SequenceEqual(picture), "The picture must render unchanged over the hollow-brush PATCOPY.");
        foreach (byte rop in new byte[] { 0xF0, 0x0F, 0x5A, 0xA0 })
            TestAssert.Equal(0, EmfScene.Read(Emf(2, 1, nullBrush, Blt(76, rop, null))).Ops.Count);
        // Source-and-pattern operations with the hollow brush are not evaluated yet and stay diagnosed.
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, nullBrush, Blt(76, 0xC0, picture))));
    }

    // Excel pastes table gridlines as PATCOPY rectangles one logical unit thick. Before ROP3
    // evaluation they painted as exact vector fills; snapping them to device pixels turned
    // 0.65 pt rules into 1 pt rules across whole production tables.
    public static void EmfBrushOnlyRopsPaintExactVectorRectangles()
    {
        foreach (var (rop, color) in new (byte Rop, uint Color)[] { (0xF0, 0x00FFFFFFu), (0x0F, 0u), (0x00, 0u), (0xFF, 0x00FFFFFFu) })
        {
            var fill = (EmfPathOp)EmfScene.Read(Emf(2, 1, Blt(76, rop, null))).Ops.Single();
            TestAssert.Equal<uint?>(color, fill.FillColor);
            TestAssert.True(fill.Stroke is null, "A brush-only raster operation is an unstroked fill.");
        }
        byte[] redBrush = Record(39, 24); Put(redBrush, 8, 1); Put(redBrush, 16, 0x0000FF);
        byte[] selectRed = Record(37, 12); Put(selectRed, 8, 1);
        var red = (EmfPathOp)EmfScene.Read(Emf(2, 1, redBrush, selectRed, Blt(77, 0xF0, null))).Ops.Single();
        TestAssert.Equal<uint?>(0x0000FFu, red.FillColor);
        var scene = EmfScene.Read(Emf(2, 1, redBrush, selectRed, Blt(76, 0xF0, null), Blt(76, 0x55, null)));
        using var inverted = scene.DecodeBitmap((EmfBitmapOp)scene.Ops[^1]);
        TestAssert.True(inverted.Rgb.SequenceEqual(new byte[] { 0, 255, 255, 0, 255, 255 }), "DSTINVERT must read the vector PATCOPY fill.");
    }

    public static void EmfDestinationCompositingRespectsExcludedClipHoles()
    {
        var save = Record(33, 8);
        var exclude = Record(29, 24); Put(exclude, 8, 1); Put(exclude, 16, 2); Put(exclude, 20, 1);
        var restore = Record(34, 12); Put(restore, 8, -1);
        var scene = EmfScene.Read(Emf(2, 1, Blt(76, 0xCC, [10,20,30,40,50,60]), save, exclude,
            Blt(76, 0xCC, [70,80,90,100,110,120]), restore, Blt(76, 0x55, null)));
        using var pixels = scene.DecodeBitmap((EmfBitmapOp)scene.Ops[^1]);
        TestAssert.True(pixels.Rgb.SequenceEqual(new byte[] {185,175,165,215,205,195}), "Excluded destination pixel must come from the older bitmap.");
    }

    public static void EmfMaskAndPaintPreserveTransparentBackdrop()
    {
        var scene = EmfScene.Read(Emf(2, 1,
            Blt(76, 0x88, [0,0,0,255,255,255]), Blt(76, 0xEE, [90,120,150,0,0,0])));
        using var mask = scene.DecodeBitmap((EmfBitmapOp)scene.Ops[0]);
        using var paint = scene.DecodeBitmap((EmfBitmapOp)scene.Ops[1]);
        TestAssert.True(mask.Alpha!.SequenceEqual(new byte[] {255,0}), "AND mask must preserve white-mask backdrop.");
        TestAssert.True(paint.Alpha!.SequenceEqual(new byte[] {255,0}), "OR paint must preserve zero source backdrop.");
        TestAssert.True(paint.Rgb.Take(3).SequenceEqual(new byte[] {90,120,150}), "Masked source color missing.");
    }

    public static void EmfRasterUnknownBackdropAndVectorsRemainUnsupported()
    {
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, Blt(76, 0x55, null))));
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, Blt(76, 0xCC, null))));
        byte[] rectangle = Record(43, 24); Put(rectangle, 16, 2); Put(rectangle, 20, 1);
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, rectangle, Blt(76, 0x55, null))));
        byte[] rotated = Blt(76, 0xCC, [10,20,30,40,50,60]); Float(rotated, 56, 1);
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, rotated)));
    }

    public static void EmfBitmapCropOrientationMirrorClipAndWorldTransform()
    {
        byte[] blt = Blt(77, 0xCC, [10,20,30,40,50,60]);
        Put(blt, 44, 1); Put(blt, 100, 1); // crop right source pixel, stretch to two destination pixels
        var scene = EmfScene.Read(Emf(2, 1, blt));
        using var cropped = scene.DecodeSingleBitmap();
        TestAssert.True(cropped.Rgb.SequenceEqual(new byte[] {40,50,60}), "Source cropping differs.");
        blt = Blt(81, 0xCC, [10,20,30,40,50,60]); Put(blt, 32, 2); Put(blt, 40, -2);
        scene = EmfScene.Read(Emf(2, 1, blt));
        using var mirror = scene.DecodeSingleBitmap();
        TestAssert.True(mirror.Rgb.SequenceEqual(new byte[] {40,50,60,10,20,30}), "Negative source extent must mirror pixels.");
        var world = Record(35, 32); Float(world, 8, 2); Float(world, 20, 3); Float(world, 24, 5); Float(world, 28, 7);
        var clip = Record(30, 24); Put(clip, 16, 1); Put(clip, 20, 1);
        scene = EmfScene.Read(Emf(2, 1, world, clip, Blt(76, 0x33, [10,20,30,40,50,60])));
        var image = (EmfBitmapOp)scene.Ops[0];
        TestAssert.Equal(new EmfMatrix(4,0,0,3,5,7), image.UnitToDevice);
        TestAssert.True(image.Clip is not null, "Image clip was lost.");
        // A bottom-up memory DC addresses its top row, while StretchDIBits uses DIB coordinates.
        blt = Blt(76, 0xCC, [10,20,30,40,50,60], width: 1, height: 2, bottomUp: true);
        Put(blt, 36, 1);
        scene = EmfScene.Read(Emf(1, 1, blt));
        using var top = scene.DecodeSingleBitmap();
        TestAssert.True(top.Rgb.SequenceEqual(new byte[] {10,20,30}), "BitBlt must address top-down DC coordinates.");
    }

    public static void EmfAlphaBlendAndTransparentBltRenderPixels()
    {
        byte[] blend = Blt(114, 0xCC, [50,25,10,40,50,60], alpha: [128,255]);
        Put(blend, 40, 0x01800000); // source alpha, 128 constant alpha
        var scene = EmfScene.Read(Emf(2, 1, blend));
        using var alpha = scene.DecodeSingleBitmap();
        TestAssert.True(alpha.Rgb.Take(3).SequenceEqual(new byte[] {100,50,20}), "Premultiplied BGRA must be unpremultiplied.");
        TestAssert.True(alpha.Alpha!.SequenceEqual(new byte[] {64,128}), "Source and constant alpha must multiply.");
        byte[] transparent = Blt(116, 0xCC, [10,20,30,40,50,60]);
        Put(transparent, 40, 10 | 20 << 8 | 30 << 16);
        scene = EmfScene.Read(Emf(2, 1, transparent));
        using var keyed = scene.DecodeSingleBitmap();
        TestAssert.True(keyed.Alpha!.SequenceEqual(new byte[] {0,255}), "TransparentBlt color key differs.");
    }

    public static void EmfMaskBltSelectsForegroundAndBackgroundRasterOperations()
    {
        byte[] source = Blt(76, 0xCC, [10,20,30,40,50,60]);
        byte[] mask = Record(78, 128 + 48 + 48 + 4);
        Array.Copy(source, 8, mask, 8, 92);
        Put(mask, 40, unchecked((int)0xAACC0000)); // foreground copy, background unchanged
        Put(mask, 84, 128); Put(mask, 92, 168);
        Array.Copy(source, 100, mask, 128, 48);
        Put(mask, 112, 176); Put(mask, 116, 48); Put(mask, 120, 224); Put(mask, 124, 4);
        Put(mask, 176, 40); Put(mask, 180, 2); Put(mask, 184, -1); mask[188] = 1; mask[190] = 1;
        mask[224] = 0x80; // foreground for first pixel, background for second
        var scene = EmfScene.Read(Emf(2, 1, mask));
        TestAssert.Equal(1, scene.Ops.Count);
        using var pixels = scene.DecodeSingleBitmap();
        TestAssert.True(pixels.Rgb.SequenceEqual(new byte[] {10,20,30,40,50,60}), "Masked source differs.");
        TestAssert.True(pixels.Alpha!.SequenceEqual(new byte[] {255,0}), "ROP4 mask polarity differs.");
        Put(mask, 40, 0x55330000); // source invert / destination invert on complementary mask pixels
        scene = EmfScene.Read(Emf(2, 1, Blt(76, 0xCC, [1,2,3,4,5,6]), mask));
        using var back = scene.DecodeBitmap((EmfBitmapOp)scene.Ops[^1]);
        TestAssert.True(back.Alpha!.SequenceEqual(new byte[] {0,255}), "Background ROP leaked into foreground mask.");
        TestAssert.True(back.Rgb.Skip(3).SequenceEqual(new byte[] {251,250,249}), "Background must invert original destination.");
    }

    public static void EmfSetDibitsAndParallelogramBlitRenderTheirGeometry()
    {
        byte[] source = Blt(81, 0xCC, [10,20,30,40,50,60]);
        byte[] set = Record(80, 76 + 48);
        Array.Copy(source, 8, set, 8, 60);
        Put(set, 48, 76); Put(set, 56, 116); Put(set, 68, 0); Put(set, 72, 1);
        Array.Copy(source, 80, set, 76, 48);
        var scene = EmfScene.Read(Emf(2, 1, set));
        using var pixels = scene.DecodeSingleBitmap();
        TestAssert.True(pixels.Rgb.SequenceEqual(new byte[] {10,20,30,40,50,60}), "SetDIBitsToDevice pixels differ.");
        Put(set, 72, 0);
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, set)));
        byte[] plg = Record(79, 140 + 48);
        Put(plg, 24, 1); Put(plg, 28, 2); Put(plg, 32, 3); Put(plg, 36, 3); Put(plg, 40, 2); Put(plg, 44, 4);
        Put(plg, 56, 2); Put(plg, 60, 1); Float(plg, 64, 1); Float(plg, 76, 1);
        Put(plg, 96, 140); Put(plg, 100, 40); Put(plg, 104, 180); Put(plg, 108, 8);
        Array.Copy(source, 80, plg, 140, 48);
        scene = EmfScene.Read(Emf(4, 4, plg));
        TestAssert.Equal(new EmfMatrix(2,1,1,2,1,2), ((EmfBitmapOp)scene.Ops.Single()).UnitToDevice);
    }

    public static void EmfRasterRejectsRecordOverreadsAndHonorsCancellation()
    {
        byte[] blt = Blt(81, 0xCC, [10,20,30,40,50,60]);
        Put(blt, 56, blt.Length); // points into the following record, which is not bitmap data
        TestAssert.Throws<InvalidDataException>(() => EmfScene.Read(Emf(2, 1, blt, Record(14, 20))));
        TestAssert.Throws<InvalidDataException>(() => EmfScene.Read(Emf(2, 1, Record(76, 8))));
        TestAssert.Throws<OperationCanceledException>(() => EmfScene.Read(Emf(2, 1, Blt(76, 0x33, [10,20,30,40,50,60])), new(true)));
    }

    public static void EmfPlusOnlyDrawsBitmapAndDualDoesNotDoublePaint()
    {
        var header = Plus(0x4001, 0, 16); Put(header, 12, unchecked((int)0xDBC01002)); Put(header, 20, 96); Put(header, 24, 96);
        var image = Plus(0x4008, 0x0501, 36); Put(image, 12, unchecked((int)0xDBC01002)); Put(image, 16, 1);
        Put(image, 20, 2); Put(image, 24, 1); Put(image, 28, 8); Put(image, 32, 0x26200A);
        image[40] = 30; image[41] = 20; image[42] = 10; image[43] = 255;
        image[44] = 60; image[45] = 50; image[46] = 40; image[47] = 128;
        var draw = Plus(0x401A, 1, 40); Put(draw, 12, -1); Put(draw, 16, 2);
        Float(draw, 28, 2); Float(draw, 32, 1); Float(draw, 44, 2); Float(draw, 48, 1);
        var scene = EmfScene.Read(Emf(2, 1, Comment(header, image, draw)));
        using var pixels = scene.DecodeSingleBitmap();
        TestAssert.True(pixels.Rgb.SequenceEqual(new byte[] {10,20,30,40,50,60}), "EMF+ bitmap RGB missing.");
        TestAssert.True(pixels.Alpha!.SequenceEqual(new byte[] {255,128}), "EMF+ alpha missing.");
        header[2] = 1; // Dual: only the EMF fallback stream should be drawn.
        scene = EmfScene.Read(Emf(2, 1, Comment(header, image, draw), Blt(76, 0xCC, [1,2,3,4,5,6])));
        TestAssert.Equal(1, scene.Ops.Count);
        using var dual = scene.DecodeSingleBitmap();
        TestAssert.True(dual.Rgb.SequenceEqual(new byte[] {1,2,3,4,5,6}), "Dual must use its EMF representation once.");
        header[2] = 0;
        TestAssert.Throws<NotSupportedException>(() => EmfScene.Read(Emf(2, 1, Comment(header, Plus(0x400E, 0, 0)))));
        var graphics = new PdfGraphicsBuilder();
        int images = 0;
        EmfPdfWriter.Draw(graphics, scene, 0, 0, 2, 1, image => { images++; return "Im1"; }, default);
        TestAssert.Equal(1, images);
    }

    private static byte[] Record(int type, int size) { var b = new byte[size]; Put(b, 0, type); Put(b, 4, size); return b; }
    private static void Put(byte[] b, int p, int n) => BitConverter.GetBytes(n).CopyTo(b, p);
    private static void Float(byte[] b, int p, float n) => BitConverter.GetBytes(n).CopyTo(b, p);
    private static byte[] Emf(int width, int height, params byte[][] records)
    {
        var header = Record(1, 88); Put(header, 16, width - 1); Put(header, 20, height - 1);
        Put(header, 40, 0x464D4520);
        byte[] bytes = header.Concat(records.SelectMany(r => r)).Concat(Record(14, 20)).ToArray();
        Put(bytes, 48, bytes.Length); Put(bytes, 52, records.Length + 2);
        return bytes;
    }
    private static byte[] Blt(int type, byte rop, byte[]? rgb, int width = 2, int height = 1, bool bottomUp = false, byte[]? alpha = null)
    {
        int fixedSize = type == 81 ? 80 : type == 76 ? 100 : 108;
        int bpp = alpha is null ? 3 : 4, stride = (width * bpp + 3) / 4 * 4;
        byte[] b = Record(type, fixedSize + (rgb is null ? 0 : 40 + stride * height));
        if (type == 81)
        {
            Put(b, 40, width); Put(b, 44, height); Put(b, 68, rop << 16); Put(b, 72, width); Put(b, 76, height);
            if (rgb is not null) { Put(b, 48, fixedSize); Put(b, 52, 40); Put(b, 56, fixedSize + 40); Put(b, 60, stride * height); }
        }
        else
        {
            Put(b, 32, width); Put(b, 36, height); Put(b, 40, rop << 16); Float(b, 52, 1); Float(b, 64, 1);
            if (type != 76) { Put(b, 100, width); Put(b, 104, height); }
            if (rgb is not null) { Put(b, 84, fixedSize); Put(b, 88, 40); Put(b, 92, fixedSize + 40); Put(b, 96, stride * height); }
        }
        if (rgb is null) return b;
        Put(b, fixedSize, 40); Put(b, fixedSize + 4, width); Put(b, fixedSize + 8, bottomUp ? height : -height);
        b[fixedSize + 12] = 1; b[fixedSize + 14] = (byte)(bpp * 8);
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int source = (y * width + x) * 3, target = fixedSize + 40 + (bottomUp ? height - 1 - y : y) * stride + x * bpp;
            b[target] = rgb[source + 2]; b[target + 1] = rgb[source + 1]; b[target + 2] = rgb[source];
            if (alpha is not null) b[target + 3] = alpha[y * width + x];
        }
        return b;
    }
    private static byte[] Plus(int type, int flags, int bytes)
    {
        var b = new byte[12 + bytes]; b[0] = (byte)type; b[1] = (byte)(type >> 8);
        b[2] = (byte)flags; b[3] = (byte)(flags >> 8); Put(b, 4, b.Length); Put(b, 8, bytes); return b;
    }
    private static byte[] Comment(params byte[][] records)
    {
        int bytes = records.Sum(r => r.Length);
        var b = Record(70, bytes + 16); Put(b, 8, bytes + 4); Put(b, 12, 0x2B464D45);
        int offset = 16; foreach (var record in records) { record.CopyTo(b, offset); offset += record.Length; }
        return b;
    }
}
