using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using SkiaSharp;

namespace GameHubz.Logic.Services
{
    /// <summary>
    /// A downloaded avatar that is known to draw, shared by all the Discord cards.
    /// <see cref="TryLoad"/> returns null for anything that will not, and the card shows its
    /// initial-letter placeholder instead.
    /// </summary>
    public sealed class DiscordAvatar
    {
        private readonly Image image;
        private readonly float aspectRatio;

        private DiscordAvatar(Image image, float aspectRatio)
        {
            this.image = image;
            this.aspectRatio = aspectRatio;
        }

        public static DiscordAvatar? TryLoad(byte[]? source)
        {
            if (source == null || source.Length == 0)
                return null;

            try
            {
                // QuestPDF only reads the header when it loads an image and draws a damaged one as a
                // black or empty circle without an error, so the bytes are decoded once here first.
                using var data = SKData.CreateCopy(source);
                using var bitmap = ImageDecoder.Decode(data);

                return new DiscordAvatar(Image.FromBinaryData(source), (float)bitmap.Width / bitmap.Height);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Draws the avatar as a circle of the given diameter. An image that is not square fills the
        /// circle and loses its longer sides evenly; it is never stretched.
        /// </summary>
        public void Draw(IContainer container, float diameter)
        {
            float width = diameter * Math.Max(1f, aspectRatio);
            float height = diameter * Math.Max(1f, 1f / aspectRatio);

            container.Width(diameter).Height(diameter).CornerRadius(diameter / 2)
                .Unconstrained()
                .TranslateX((diameter - width) / 2).TranslateY((diameter - height) / 2)
                .Width(width).Height(height)
                .Image(image).FitUnproportionally();
        }
    }
}
