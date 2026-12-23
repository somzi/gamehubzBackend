using System;
using System.Collections.Generic;
using System.Linq;
using GameHubz.Logic.Fonts;
using GameHubz.Logic.Services;
using NUnit.Framework;
using QuestPDF.Infrastructure;
using SkiaSharp;

namespace GameHubz.Logic.Test.Services
{
    /// <summary>
    /// Every Discord card with a good avatar, without one and with a broken one. The avatar is measured in
    /// the finished picture, because QuestPDF draws a damaged image as a black circle without an error.
    /// </summary>
    [TestFixture]
    public class DiscordCardRenderTests
    {
        private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

        // The diameters, in points, of the avatars each card draws.
        private static readonly Dictionary<string, (Func<byte[]?, byte[]> Render, int[] Diameters)> Cards = new()
        {
            ["HubInfo"] = (HubInfo, [64]),
            ["LastMatches"] = (LastMatches, [28]),
            ["Leaderboard"] = (Leaderboard, [52, 26]),
            ["Matches"] = (Matches, [64, 46]),
            ["NextMatch"] = (NextMatch, [84, 84]),
            ["Profile"] = (Profile, [64]),
            ["Vs"] = (Vs, [78, 78]),
        };

        private static IEnumerable<string> CardNames => Cards.Keys;

        [OneTimeSetUp]
        public void SetUpQuestPdf()
        {
            QuestPDF.Settings.License = LicenseType.Community;
            FontRegistration.RegisterEmbeddedFonts();
        }

        [Test]
        public void GoodAvatar_IsDrawnAsAFullCircle_CroppedFromTheCentre(
            [ValueSource(nameof(CardNames))] string card,
            [Values(SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png, SKEncodedImageFormat.Webp)] SKEncodedImageFormat format,
            [Values("400x400", "400x200", "200x400")] string size)
        {
            int[] sides = size.Split('x').Select(int.Parse).ToArray();
            (Func<byte[]?, byte[]> render, int[] diameters) = Cards[card];

            using SKBitmap image = Decode(render(TestImages.CentreMarked(sides[0], sides[1], format)));

            // Cards are rasterised at 144 dpi, two pixels a point, so a circle of diameter d covers pi * d^2.
            double expected = diameters.Sum(d => Math.PI * d * d);

            Assert.That(Count(image, TestImages.Kept), Is.EqualTo(expected).Within(6).Percent, "the circle is not full");
            Assert.That(Count(image, TestImages.CroppedAway), Is.Zero, "the sides were squeezed in instead of cropped");
        }

        [Test]
        public void WithoutAvatar_TheCardStillRenders([ValueSource(nameof(CardNames))] string card)
        {
            using SKBitmap image = Decode(Cards[card].Render(null));

            Assert.That(image.Width, Is.GreaterThan(0));
            Assert.That(Count(image, TestImages.Kept), Is.Zero);
        }

        [Test]
        public void BrokenAvatar_GivesTheSameCardAsNoAvatar([ValueSource(nameof(CardNames))] string card)
        {
            var broken = new Dictionary<string, byte[]>
            {
                ["empty"] = [],
                ["not an image"] = TestImages.NotAnImage(),
                ["half a PNG"] = TestImages.CutInHalf(TestImages.CentreMarked(400, 400, SKEncodedImageFormat.Png)),
                ["half a JPEG"] = TestImages.CutInHalf(TestImages.CentreMarked(400, 400, SKEncodedImageFormat.Jpeg)),
                ["half a WebP"] = TestImages.CutInHalf(TestImages.CentreMarked(400, 400, SKEncodedImageFormat.Webp)),
                ["huge dimensions"] = TestImages.PngClaiming(10_000, 10_000),
            };

            Func<byte[]?, byte[]> render = Cards[card].Render;
            using SKBitmap placeholder = Decode(render(null));

            Assert.Multiple(() =>
            {
                foreach ((string name, byte[] bytes) in broken)
                {
                    using SKBitmap actual = Decode(render(bytes));
                    Assert.That(actual.Bytes.AsSpan().SequenceEqual(placeholder.Bytes), Is.True, name);
                }
            });
        }

        private static SKBitmap Decode(byte[] png) => SKBitmap.Decode(png);

        private static int Count(SKBitmap image, SKColor colour)
            => image.Pixels.Count(p => Math.Abs(p.Red - colour.Red) < 60
                && Math.Abs(p.Green - colour.Green) < 60
                && Math.Abs(p.Blue - colour.Blue) < 60);

        private static byte[] HubInfo(byte[]? avatar) => DiscordHubInfoCard.Render(new HubInfoCardData
        {
            Name = "Arena", Avatar = avatar, OwnerName = "Owner", MembersCount = 10, EstablishedOn = Now, GeneratedAtUtc = Now,
        });

        private static byte[] LastMatches(byte[]? avatar) => DiscordLastMatchesCard.Render(new LastMatchesCardData
        {
            Name = "Player", Wins = 1, GeneratedAtUtc = Now,
            Rows = [new LastMatchesCardRow { Opponent = "Rival", Tournament = "Cup", Hub = "Arena", Outcome = "W", MyScore = 2, OpponentScore = 1, PlayedAt = Now, Avatar = avatar }],
        });

        private static byte[] Leaderboard(byte[]? avatar) => DiscordLeaderboardCard.Render(new LeaderboardCardData
        {
            HubName = "Arena", HubAvatar = avatar, GeneratedAtUtc = Now,
            Rows = [new LeaderboardCardRow { Rank = 1, Name = "Player", Avatar = avatar, Trophies = 1, Wins = 3, TotalMatches = 4, WinRate = 75 }],
        });

        private static byte[] Matches(byte[]? avatar) => DiscordMatchesCard.Render(new MatchesCardData
        {
            Name = "Player", Avatar = avatar, TotalActive = 1, GeneratedAtUtc = Now,
            Rows = [new MatchesCardRow { Opponent = "Rival", Tournament = "Cup", Hub = "Arena", ScheduledTime = Now, Avatar = avatar }],
        });

        private static byte[] NextMatch(byte[]? avatar) => DiscordNextMatchCard.Render(new NextMatchCardData
        {
            PlayerName = "Player", PlayerAvatar = avatar, HasMatch = true, Opponent = "Rival", OpponentAvatar = avatar,
            Tournament = "Cup", Hub = "Arena", ScheduledTime = Now, GeneratedAtUtc = Now,
        });

        private static byte[] Profile(byte[]? avatar) => DiscordProfileCard.Render(new ProfileCardData
        {
            Name = "Player", Matches = 4, Wins = 3, Losses = 1, WinRate = 75, Avatar = avatar, RecentForm = ["W", "L"], GeneratedAtUtc = Now,
        });

        private static byte[] Vs(byte[]? avatar) => DiscordVsCard.Render(new VsCardData
        {
            PlayerName = "Player", PlayerAvatar = avatar, OpponentName = "Rival", OpponentAvatar = avatar,
            TotalMatches = 2, MyWins = 1, OpponentWins = 1, GeneratedAtUtc = Now,
        });
    }
}
