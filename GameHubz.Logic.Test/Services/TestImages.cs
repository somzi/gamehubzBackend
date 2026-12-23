using System;
using System.Buffers.Binary;
using SkiaSharp;

namespace GameHubz.Logic.Test.Services
{
    /// <summary>Small images made on the spot, so the tests carry no binary files.</summary>
    internal static class TestImages
    {
        public static readonly SKColor Kept = new(0, 255, 0);
        public static readonly SKColor CroppedAway = new(255, 0, 255);

        /// <summary>
        /// Green in the centred square, magenta everywhere a centred crop has to remove.
        /// The green reaches a little past the square so that resampling cannot bleed magenta in.
        /// </summary>
        public static byte[] CentreMarked(int width, int height, SKEncodedImageFormat format)
        {
            using var bitmap = new SKBitmap(width, height);
            using (var canvas = new SKCanvas(bitmap))
            using (var paint = new SKPaint { Color = Kept })
            {
                canvas.Clear(CroppedAway);
                float side = Math.Min(width, height) * 1.06f;
                canvas.DrawRect(SKRect.Create((width - side) / 2, (height - side) / 2, side, side), paint);
            }

            return Encode(bitmap, format);
        }

        /// <summary>Red top-left quarter, blue top-right quarter, white bottom half.</summary>
        public static byte[] Quarters(int width, int height, SKEncodedImageFormat format)
        {
            using var bitmap = new SKBitmap(width, height);
            using (var canvas = new SKCanvas(bitmap))
            using (var red = new SKPaint { Color = SKColors.Red })
            using (var blue = new SKPaint { Color = SKColors.Blue })
            {
                canvas.Clear(SKColors.White);
                canvas.DrawRect(SKRect.Create(0, 0, width / 2f, height / 2f), red);
                canvas.DrawRect(SKRect.Create(width / 2f, 0, width / 2f, height / 2f), blue);
            }

            return Encode(bitmap, format);
        }

        public static byte[] CutInHalf(byte[] image) => image[..(image.Length / 2)];

        public static byte[] NotAnImage() => System.Text.Encoding.UTF8.GetBytes("<html>502 Bad Gateway</html>");

        /// <summary>A PNG whose header claims the given size; there are no pixels behind it.</summary>
        public static byte[] PngClaiming(int width, int height)
        {
            byte[] png = Quarters(8, 8, SKEncodedImageFormat.Png);

            // 8 bytes signature, 4 length, then "IHDR" + 13 bytes of header, then its checksum.
            BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), width);
            BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), height);
            BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), Crc32(png.AsSpan(12, 17)));

            return png;
        }

        /// <summary>The same JPEG with an EXIF orientation tag, the way a phone camera stores a rotated photo.</summary>
        public static byte[] WithExifOrientation(byte[] jpeg, byte orientation)
        {
            byte[] exif =
            [
                0xFF, 0xE1, 0x00, 0x22,
                (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
                (byte)'I', (byte)'I', 0x2A, 0, 8, 0, 0, 0,
                1, 0,
                0x12, 0x01, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0,
                0, 0, 0, 0,
            ];

            return [.. jpeg[..2], .. exif, .. jpeg[2..]];
        }

        private static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format)
        {
            using SKData data = bitmap.Encode(format, 95);
            return data.ToArray();
        }

        private static uint Crc32(ReadOnlySpan<byte> bytes)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }

            return ~crc;
        }
    }
}
