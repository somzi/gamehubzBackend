using Microsoft.AspNetCore.Http;
using GameHubz.DataModels.Config;
using SkiaSharp;

namespace GameHubz.Logic.Services
{
    public class ImageService
    {
        private readonly BlobService blobService;

        public ImageService(BlobService blobService)
        {
            this.blobService = blobService;
        }

        public async Task<BlobInfo?> ResizeAndUploadThumbnail(IFormFile formFile, string blobName)
        {
            using Stream fileStream = formFile.OpenReadStream();

            var resizedFileStream = ResizeImage(fileStream);
            resizedFileStream.Position = 0;

            var blobInfo = await this.blobService.Upload(
                resizedFileStream,
                containerName: BlobContainers.Thumbnails,
                blobName: BlobUrlHelper.GetThumbnailName(blobName));

            return blobInfo;
        }

        /// <summary>
        /// The image as a JPEG (quality 90) whose longer side is <paramref name="maxSize"/>, same proportions.
        /// </summary>
        /// <exception cref="InvalidDataException">Not an image, too large, or damaged.</exception>
        public static MemoryStream ResizeImage(Stream file, int maxSize = 100)
        {
            using SKData data = SKData.Create(file) ?? throw new InvalidDataException("The file is empty.");
            using SKBitmap image = ImageDecoder.Decode(data);

            double ratio = image.Width > image.Height
                ? (double)maxSize / image.Width
                : (double)maxSize / image.Height;

            int width = Math.Max(1, (int)(image.Width * ratio));
            int height = Math.Max(1, (int)(image.Height * ratio));

            // Mipmaps, so that a large photo is averaged down instead of having pixels skipped.
            using SKBitmap resized = image.Resize(
                new SKSizeI(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                ?? throw new InvalidDataException("The image could not be resized.");
            using SKData jpeg = resized.Encode(SKEncodedImageFormat.Jpeg, 90);

            var outStream = new MemoryStream();
            jpeg.SaveTo(outStream);

            return outStream;
        }
    }
}
