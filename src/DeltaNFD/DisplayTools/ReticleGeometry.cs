namespace DeltaNFD.DisplayTools;

/// <summary>One physical-pixel stencil for both the editor and the static desktop bitmap.</summary>
internal static class ReticleGeometry
{
    internal static int[] Raster(ReticleStyle mark)
    {
        if (!mark.Valid) throw new ArgumentOutOfRangeException(nameof(mark));
        int radius = mark.Size / 2, edge = mark.Size + 2, center = edge / 2;
        int width = mark.PaintedStroke, half = width / 2;
        int outer = 2 * radius + 1, inner = outer - 2 * width;
        int armStart = Math.Min(radius, Math.Max(half + 2, (radius + 1) / 3 + 1));
        int cornerLength = Math.Min(radius, Math.Max(width + 1, (2 * radius + 2) / 3));
        int fill = unchecked((int)0xff000000) | (int)mark.Rgb;
        uint luminance = ((mark.Rgb >> 16) * 299 + ((mark.Rgb >> 8) & 255) * 587 + (mark.Rgb & 255) * 114) / 1000;
        int outline = luminance >= 128 ? unchecked((int)0xff141414) : unchecked((int)0xfff4f4f4);
        var pixels = new int[edge * edge];

        bool Contains(int x, int y)
        {
            int ax = Math.Abs(x), ay = Math.Abs(y), distance = x * x + y * y;
            return mark.Shape switch
            {
                ReticleShape.Dot => distance <= radius * radius,
                ReticleShape.Cross => ax <= half || ay <= half,
                ReticleShape.Ring => 4 * distance <= outer * outer && 4 * distance > inner * inner,
                ReticleShape.Diamond => ax + ay <= radius && ax + ay > radius - width,
                ReticleShape.DiagonalCross => Math.Abs(ax - ay) <= half,
                ReticleShape.Tee => y < -radius + width || ax <= half,
                ReticleShape.GapCross => ax >= armStart && ay <= half || ay >= armStart && ax <= half,
                ReticleShape.CornerFrame => radius - ax < cornerLength && radius - ay < cornerLength
                    && (radius - ax < width || radius - ay < width),
                _ => throw new ArgumentOutOfRangeException(nameof(mark))
            };
        }

        for (int y = -radius; y <= radius; y++)
            for (int x = -radius; x <= radius; x++)
                if (Contains(x, y)) pixels[(y + center) * edge + x + center] = fill;

        // The legacy 4-neighbour outline is always distinct from the fill. Keep the center of
        // hollow marks (and the four corner breaks) transparent even on a tiny 3-pixel stencil.
        for (int y = 0; y < edge; y++) for (int x = 0; x < edge; x++)
        {
            int i = y * edge + x;
            if (pixels[i] == fill) continue;
            if (x == center && y == center && mark.Shape is ReticleShape.Ring or ReticleShape.Diamond or ReticleShape.GapCross) continue;
            if ((x == center || y == center) && mark.Shape == ReticleShape.CornerFrame) continue;
            if (x > 0 && pixels[i - 1] == fill || x + 1 < edge && pixels[i + 1] == fill ||
                y > 0 && pixels[i - edge] == fill || y + 1 < edge && pixels[i + edge] == fill)
                pixels[i] = outline;
        }
        return pixels;
    }
}
