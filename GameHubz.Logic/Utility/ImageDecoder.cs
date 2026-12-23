using SkiaSharp;

namespace GameHubz.Logic.Utility
{
    /// <summary>
    /// The one place that turns bytes we did not produce into pixels. The size is read from the header
    /// and checked before any pixel memory is allocated, and a file that does not decode completely
    /// (cut off, damaged, not an image) is refused instead of coming back half drawn.
    /// </summary>
    public static class ImageDecoder
    {
        // 4 bytes a pixel, so this is at most ~200 MB for one decode. A 48-megapixel phone photo fits.
        public const long MaxPixels = 50_000_000;

        public const int MaxSide = 16_384;

        /// <summary>Decodes the image upright, with its EXIF rotation already applied.</summary>
        /// <exception cref="InvalidDataException">Not an image, too large, or damaged.</exception>
        public static SKBitmap Decode(SKData data)
        {
            using SKCodec? codec = data.IsEmpty ? null : SKCodec.Create(data);

            if (codec == null)
                throw new InvalidDataException("The file is not a supported image.");

            int width = codec.Info.Width;
            int height = codec.Info.Height;

            if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels)
                throw new InvalidDataException($"The image dimensions {width}x{height} are not accepted.");

            using var colorSpace = SKColorSpace.CreateSrgb();
            var bitmap = new SKBitmap();

            try
            {
                var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace);

                if (!bitmap.TryAllocPixels(info) || codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
                    throw new InvalidDataException("The image is damaged or incomplete.");

                if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
                    return bitmap;

                SKBitmap upright = Upright(bitmap, codec.EncodedOrigin);
                bitmap.Dispose();
                return upright;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private static SKBitmap Upright(SKBitmap source, SKEncodedOrigin origin)
        {
            int w = source.Width;
            int h = source.Height;

            // Where the stored pixel (x, y) belongs in the upright picture, as x' = ax + by + c, y' = dx + ey + f.
            SKMatrix matrix = origin switch
            {
                SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
                SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
                SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
                SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
                SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
                _ => SKMatrix.Identity,
            };

            bool turned = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

            var upright = new SKBitmap(source.Info.WithSize(turned ? h : w, turned ? w : h));

            using var canvas = new SKCanvas(upright);
            canvas.Clear(SKColors.Transparent);
            canvas.SetMatrix(matrix);
            canvas.DrawBitmap(source, 0, 0);

            return upright;
        }
    }
}
