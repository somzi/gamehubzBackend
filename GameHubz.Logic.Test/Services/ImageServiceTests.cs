using System;
using System.IO;
using GameHubz.Logic.Services;
using GameHubz.Logic.Utility;
using NUnit.Framework;
using SkiaSharp;

namespace GameHubz.Logic.Test.Services
{
    [TestFixture]
    public class ImageServiceTests
    {
        [TestCase(4000, 3000, 100, 75, TestName = "Resize_Large_Landscape")]
        [TestCase(1500, 3000, 50, 100, TestName = "Resize_Large_Portrait")]
        [TestCase(100, 100, 100, 100, TestName = "Resize_AlreadyThatSize")]
        // A small image is enlarged to the same box, as it always has been.
        [TestCase(16, 8, 100, 50, TestName = "Resize_Small")]
        [TestCase(1000, 4, 100, 1, TestName = "Resize_Strip_KeepsAtLeastOnePixel")]
        public void Resize_FitsTheBox_AndKeepsProportions(int width, int height, int expectedWidth, int expectedHeight)
        {
            using SKBitmap result = Resize(TestImages.Quarters(width, height, SKEncodedImageFormat.Png), out SKEncodedImageFormat format);

            Assert.That(format, Is.EqualTo(SKEncodedImageFormat.Jpeg));
            Assert.That((result.Width, result.Height), Is.EqualTo((expectedWidth, expectedHeight)));
        }

        [TestCase(SKEncodedImageFormat.Jpeg)]
        [TestCase(SKEncodedImageFormat.Png)]
        [TestCase(SKEncodedImageFormat.Webp)]
        public void Resize_KeepsThePicture(SKEncodedImageFormat source)
        {
            using SKBitmap result = Resize(TestImages.Quarters(400, 200, source), out _);

            AssertColour(result, 25, 12, SKColors.Red);
            AssertColour(result, 75, 12, SKColors.Blue);
            AssertColour(result, 50, 40, SKColors.White);
        }

        // Where the stored top-left (red) and top-right (blue) quarters end up once the photo is upright.
        [TestCase(1, "TL", "TR")]
        [TestCase(2, "TR", "TL")]
        [TestCase(3, "BR", "BL")]
        [TestCase(4, "BL", "BR")]
        [TestCase(5, "TL", "BL")]
        [TestCase(6, "TR", "BR")]
        [TestCase(7, "BR", "TR")]
        [TestCase(8, "BL", "TL")]
        public void Resize_TurnsPhonePhotosUpright(int orientation, string red, string blue)
        {
            byte[] photo = TestImages.WithExifOrientation(
                TestImages.Quarters(400, 200, SKEncodedImageFormat.Jpeg), (byte)orientation);

            using SKBitmap result = Resize(photo, out _);

            Assert.That((result.Width, result.Height), Is.EqualTo(orientation >= 5 ? (50, 100) : (100, 50)));
            AssertCorner(result, red, SKColors.Red);
            AssertCorner(result, blue, SKColors.Blue);
        }

        [Test]
        public void Resize_RefusesWhatIsNotACompleteImage()
        {
            byte[][] broken =
            [
                [],
                TestImages.NotAnImage(),
                TestImages.CutInHalf(TestImages.Quarters(400, 400, SKEncodedImageFormat.Png)),
                TestImages.CutInHalf(TestImages.Quarters(400, 400, SKEncodedImageFormat.Jpeg)),
                TestImages.CutInHalf(TestImages.Quarters(400, 400, SKEncodedImageFormat.Webp)),
            ];

            Assert.Multiple(() =>
            {
                for (int i = 0; i < broken.Length; i++)
                {
                    byte[] bytes = broken[i];
                    Assert.Throws<InvalidDataException>(
                        () => ImageService.ResizeImage(new MemoryStream(bytes)), $"case {i}");
                }
            });
        }

        [TestCase(ImageDecoder.MaxSide + 1, 1)]
        [TestCase(1, ImageDecoder.MaxSide + 1)]
        [TestCase(10_000, 10_000)]
        public void Resize_RefusesHugeDimensions_FromTheHeaderAlone(int width, int height)
        {
            // The message names the size, so it was this check that refused it and not the missing pixels.
            Assert.That(
                () => ImageService.ResizeImage(new MemoryStream(TestImages.PngClaiming(width, height))),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains($"{width}x{height}"));
        }

        private static SKBitmap Resize(byte[] source, out SKEncodedImageFormat format)
        {
            using var input = new MemoryStream(source);
            using MemoryStream output = ImageService.ResizeImage(input);
            byte[] bytes = output.ToArray();

            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            format = codec.EncodedFormat;

            return SKBitmap.Decode(bytes);
        }

        private static void AssertCorner(SKBitmap image, string corner, SKColor expected)
            => AssertColour(
                image,
                corner[1] == 'L' ? image.Width / 4 : image.Width * 3 / 4,
                corner[0] == 'T' ? image.Height / 4 : image.Height * 3 / 4,
                expected);

        private static void AssertColour(SKBitmap image, int x, int y, SKColor expected)
        {
            SKColor actual = image.GetPixel(x, y);
            int distance = Math.Abs(actual.Red - expected.Red) + Math.Abs(actual.Green - expected.Green)
                + Math.Abs(actual.Blue - expected.Blue);

            Assert.That(distance, Is.LessThan(40), $"({x},{y}) is {actual}, expected {expected}");
        }
    }
}
