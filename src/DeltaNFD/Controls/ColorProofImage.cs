using Windows.Graphics.Imaging;

namespace DeltaNFD.Controls;

/// <summary>An SDR, sRGB, premultiplied BGRA8 preview. Never opens a monitor or a capture session.</summary>
internal sealed record ColorProofImage(int Width, int Height, uint SourceWidth, uint SourceHeight, byte[] Pixels)
{
    internal const int MaxFileBytes = 32 * 1024 * 1024;
    internal const int MaxSourceSide = 16384;
    internal const long MaxSourcePixels = 48_000_000;
    internal const int MaxPreviewSide = 1440;
    internal const int MaxPreviewPixels = 1_100_000;

    internal static async Task<ColorProofImage> LoadAsync(string path, CancellationToken token)
    {
        var codec = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => BitmapDecoder.JpegDecoderId,
            ".png" => BitmapDecoder.PngDecoderId,
            _ => throw new InvalidDataException("请选择 JPEG 或 PNG 图片。")
        };
        token.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (input.Length is <= 0 or > MaxFileBytes) throw new InvalidDataException("图片须非空且不超过 32 MiB。");
        using var stream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(token).ConfigureAwait(false);
        uint w = decoder.PixelWidth, h = decoder.PixelHeight;
        if (w == 0 || h == 0 || w > MaxSourceSide || h > MaxSourceSide || (long)w * h > MaxSourcePixels)
            throw new InvalidDataException("原图超过限制：最长边 16,384 像素，总计最多 4,800 万像素。");
        if (decoder.FrameCount != 1) throw new InvalidDataException("请选择单帧静态图片。");
        // Scale in the decoder, before EXIF orientation. Honoring metadata is important when the same
        // file is later viewed by another editor; both sides share precisely this one decoded buffer.
        var factor = Math.Min(1, Math.Min((double)MaxPreviewSide / Math.Max(w, h), Math.Sqrt((double)MaxPreviewPixels / ((long)w * h))));
        var sw = (uint)Math.Max(1, Math.Floor(w * factor));
        var sh = (uint)Math.Max(1, Math.Floor(h * factor));
        var transform = new BitmapTransform { ScaledWidth = sw, ScaledHeight = sh, InterpolationMode = BitmapInterpolationMode.Fant };
        var ow = decoder.OrientedPixelWidth; var oh = decoder.OrientedPixelHeight;
        bool rotated = ow == h && oh == w && w != h;
        int width = checked((int)(rotated ? sh : sw)), height = checked((int)(rotated ? sw : sh));
        token.ThrowIfCancellationRequested();
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var bytes = data.DetachPixelData();
        if (bytes.Length != checked(width * height * 4)) throw new InvalidDataException("解码器返回的预览尺寸不一致。");
        return new(width, height, ow, oh, bytes);
    }
}
