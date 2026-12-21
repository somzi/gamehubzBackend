using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GameHubz.Data.Context;
using GameHubz.Api.Controllers;
using GameHubz.Api.Share;
using GameHubz.DataModels.Config;
using GameHubz.Data.Repository;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Test.Bracket;
using GameHubz.Logic.Services;
using GameHubz.Logic.Utility;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Repositories;

[TestFixture]
public sealed class ProfileMatchQueryTests
{
    private SqliteConnection? connection;
    private ApplicationContext context = null!;
    private IDbContextTransaction? transaction;
    private readonly Dictionary<string, Guid> users = new();
    private CommandCounter commands = null!;

    [SetUp]
    public async Task SetUp()
    {
        commands = new CommandCounter();
        // Only an explicitly supplied disposable database is used for PostgreSQL tests.
        // Application connection strings are never read. Test rows are rolled back.
        var postgres = Environment.GetEnvironmentVariable("GAMEHUBZ_QUERY_TEST_POSTGRES");
        if (!string.IsNullOrEmpty(postgres))
        {
            context = new ApplicationContext(new DbContextOptionsBuilder<ApplicationContext>()
                .UseNpgsql(postgres).AddInterceptors(commands).Options);
        }
        else
        {
            connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            context = new TestApplicationContext(new DbContextOptionsBuilder<TestApplicationContext>()
                .UseSqlite(connection).AddInterceptors(commands).Options);
        }
        await context.Database.EnsureCreatedAsync();
        if (!string.IsNullOrEmpty(postgres))
            transaction = await context.Database.BeginTransactionAsync();
        await Seed();
    }

    [TearDown]
    public async Task TearDown()
    {
        try
        {
            if (transaction != null)
            {
                await using var rollbackTransaction = transaction;
                await rollbackTransaction.RollbackAsync();
            }
        }
        finally
        {
            transaction = null;
            await context.DisposeAsync();
            if (connection != null) await connection.DisposeAsync();
            connection = null;
            users.Clear();
        }
    }

    [TestCase("solo", 17)]
    [TestCase("opponent", 12)]
    [TestCase("team-only", 2)]
    [TestCase("deleted-participant", 2)]
    [TestCase("unrelated", 2)]
    [TestCase("missing", 0)]
    public async Task ProfileQueries_PreserveLegacyMembershipResultsOrderingAndPages(string user, int count)
    {
        var userId = users[user];
        // Keep the original navigation-based predicate as an independent SQL baseline.
        // Includes hydrate only reference navigations for expected DTOs. A removed entry keeps its
        // played matches; only a deleted match itself disappears.
        var legacy = await context.Set<MatchEntity>().AsNoTracking().IgnoreQueryFilters()
            .Where(m => !m.IsDeleted && m.Status == MatchStatus.Completed &&
                ((m.TeamMatchId == null && m.HomeParticipantId != null && m.AwayParticipantId != null &&
                    (m.HomeParticipant!.UserId == userId || m.AwayParticipant!.UserId == userId))
                || (m.TeamMatchId != null && m.HomeUserId != null && m.AwayUserId != null &&
                    (m.HomeUserId == userId || m.AwayUserId == userId))))
            .Include(m => m.HomeParticipant).ThenInclude(p => p!.User)
            .Include(m => m.AwayParticipant).ThenInclude(p => p!.User)
            .Include(m => m.HomeUser)
            .Include(m => m.AwayUser)
            .Include(m => m.Tournament).ThenInclude(t => t!.Hub)
            .ToListAsync();
        Assert.That(legacy, Has.Count.EqualTo(count), "Fixture must cover the intended membership cases.");

        var repo = new MatchRepository(context, new DateTimeProvider(), null!, null!, null!);
        var expectedStats = new PlayerStatsDto
        {
            TotalMatches = legacy.Count,
            Wins = legacy.Count(m => Outcome(m, userId) == "W"),
            Losses = legacy.Count(m => Outcome(m, userId) == "L")
        };
        EqualJson(await repo.GetStatsByUserId(userId), expectedStats);

        var ordered = legacy.OrderBy(m => m.ScheduledStartTime == null)
            .ThenByDescending(m => m.ScheduledStartTime).ThenByDescending(m => m.Id).ToList();
        var outcomes = ordered.Select(m => Outcome(m, userId)).ToList();
        Assert.That(await repo.GetOutcomesByUserId(userId), Is.EqualTo(outcomes));
        Assert.That((await repo.GetPerformanceByUserIdV2(userId)).Select(p => p.Outcome),
            Is.EqualTo(outcomes.Take(10)));
        Assert.That((await repo.GetPerformanceByUserId(userId)).Select(p => p.IsWin),
            Is.EqualTo(ordered.Take(10)
                .Select(m => Outcome(m, userId) == "W")));

        var history = ordered.Select(m => HistoryItem(m, userId)).ToList();
        // Check consecutive pages, the null scheduled date, and a page beyond the end.
        for (int page = 0; page <= (count + 3) / 4; page++)
            EqualJson(await repo.GetLastMatchesByUserId(userId, 4, page), history.Skip(page * 4).Take(4).ToList());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EqualAndMissingDates_KeepHistoryFormStreakAndLastMeetingInSync(bool allUndated)
    {
        var role = new UserRoleEntity { Id = Guid.NewGuid() };
        UserEntity Player(string name) => new()
        {
            Id = Guid.NewGuid(), UserRole = role, Username = name, Email = Guid.NewGuid() + "@example.invalid"
        };
        var a = Player("ordering-a");
        var b = Player("ordering-b");
        var hub = new HubEntity { Id = Guid.NewGuid(), Name = "Ordering", User = a };
        var cup = new TournamentEntity { Id = Guid.NewGuid(), Name = "Cup", Hub = hub };
        var home = new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = cup, User = a };
        var away = new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = cup, User = b };
        var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");
        void Add(int n, int? day, int x, int y)
        {
            context.Add(new MatchEntity
            {
                Id = Id(n), Tournament = cup, Status = MatchStatus.Completed,
                HomeParticipant = home, AwayParticipant = away, HomeUserScore = x, AwayUserScore = y,
                WinnerParticipant = x == y ? null : x > y ? home : away,
                ScheduledStartTime = allUndated || day == null ? null : date.AddDays(day.Value),
                ModifiedOn = date.AddDays(20 - n),
            });
        }
        Add(1, 1, 1, 0);
        Add(2, 2, 2, 0);
        Add(3, 2, 0, 3);
        Add(4, 1, 4, 0);
        Add(5, null, 5, 5);
        Add(6, null, 6, 0);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var factory = new TestUnitOfWorkFactory(context, null!);
        var repo = factory.CreateAppUnitOfWork().MatchRepository;
        var profile = new UserProfileService(null!, factory, null!, null!, new FakeCacheService(), null!);
        var ids = (allUndated ? new[] { 6, 5, 4, 3, 2, 1 } : new[] { 3, 2, 4, 1, 6, 5 }).Select(Id).ToList();
        foreach (var first in new[] { true, false })
        {
            var user = (first ? a : b).Id!.Value;
            var rival = (first ? b : a).Id!.Value;
            var expected = allUndated ? (first ? "WDWLWW" : "LDLWLL") : (first ? "LWWWWD" : "WLLLLD");
            var history = new List<MatchListItemDto>();
            for (var page = 0; page < 3; page++)
                history.AddRange(await repo.GetLastMatchesByUserId(user, 2, page));
            Assert.That(history.Select(m => m.MatchId), Is.EqualTo(ids));
            Assert.That(string.Concat(await repo.GetOutcomesByUserId(user)), Is.EqualTo(expected));
            Assert.That((await repo.GetPerformanceByUserId(user)).Select(p => p.IsWin),
                Is.EqualTo(expected.Select(c => c == 'W')));
            Assert.That(string.Concat((await repo.GetPerformanceByUserIdV2(user)).Select(p => p.Outcome)), Is.EqualTo(expected));
            var stats = await profile.GetStatsV2(user);
            Assert.That(stats.Stats!.TotalMatches, Is.EqualTo(6));
            Assert.That(stats.Stats.LongestWinStreak, Is.EqualTo(first ? (allUndated ? 2 : 4) : 1));
            Assert.That(string.Concat(stats.Performance.Select(p => p.Outcome)), Is.EqualTo(expected));
            var pair = await profile.GetHeadToHead(user, rival);
            Assert.That(pair.TotalMatches, Is.EqualTo(6));
            Assert.That(pair.LastOutcome, Is.EqualTo(expected[0].ToString()));
            Assert.That((pair.LastMyScore, pair.LastOpponentScore),
                Is.EqualTo((history[0].UserScore, history[0].OpponentScore)));
        }
    }

    [TestCase("solo", "opponent", 17)]
    [TestCase("team-only", "solo", 2)]
    public async Task DeletedHub_OnlyRemovesActiveFixtures_PreservesScoresStatsFormAndHeadToHead(
        string player, string rival, int count)
    {
        var id = users[player];
        var opponent = users[rival];
        var repo = new MatchRepository(context, new DateTimeProvider(), null!, null!, null!);
        var tournaments = new TournamentRepository(context, new DateTimeProvider(), null!, null!, null!);
        var cup = await context.Set<TournamentEntity>().Include(t => t.Hub).SingleAsync(t => t.Name == "Profile cup");
        cup.Status = TournamentStatus.InProgress;
        var liveHub = new HubEntity { Id = Guid.NewGuid(), Name = "Still here", UserId = id };
        var liveCup = new TournamentEntity { Id = Guid.NewGuid(), Name = "Other", Hub = liveHub, Status = TournamentStatus.InProgress };
        MatchEntity Scheduled(TournamentEntity tournament) => new()
        {
            Id = Guid.NewGuid(), Tournament = tournament, Status = MatchStatus.Scheduled,
            HomeUserId = id, AwayUserId = opponent,
            TeamMatch = new TeamMatchEntity { Id = Guid.NewGuid(), Tournament = tournament }
        };
        var live = Scheduled(liveCup);
        context.AddRange(live, Scheduled(cup));
        await context.SaveChangesAsync();

        var stats = await repo.GetStatsByUserId(id);
        var form = await repo.GetOutcomesByUserId(id);
        var history = await repo.GetLastMatchesByUserId(id, 100, 0);
        var h2h = await repo.GetHeadToHead(id, opponent);
        Assert.That(history.Count, Is.EqualTo(count));
        Assert.That(h2h.TotalMatches, Is.Positive);
        Assert.That((await repo.GetByUser(id)).Count, Is.GreaterThan(1));
        Assert.That(await tournaments.TryCancelForDeletedHub(cup.Id!.Value, cup.HubId!.Value, DateTime.UtcNow, default), Is.False);
        cup.Hub!.IsDeleted = true;
        await context.SaveChangesAsync();

        Assert.That((await repo.GetByUser(id)).Select(m => m.Id), Is.EqualTo(new[] { live.Id }));
        Assert.That((await repo.GetActiveForUserBadge(id)).Select(m => m.Id), Is.EqualTo(new[] { live.Id }));
        Assert.That(await tournaments.TryCancelForDeletedHub(cup.Id.Value, cup.HubId.Value, DateTime.UtcNow, default), Is.True);
        EqualJson(await repo.GetStatsByUserId(id), stats);
        Assert.That(await repo.GetOutcomesByUserId(id), Is.EqualTo(form));
        foreach (var row in history) row.HubName = string.Empty;
        h2h.LastHubName = string.Empty;
        EqualJson(await repo.GetLastMatchesByUserId(id, 100, 0), history);
        EqualJson(await repo.GetHeadToHead(id, opponent), h2h);
    }

    [Test]
    public async Task RemovedEntries_KeepTheirPlayedMatches()
    {
        var userId = users["solo"];
        var repo = new MatchRepository(context, new DateTimeProvider(), null!, null!, null!);
        Assert.That((await repo.GetStatsByUserId(userId)).TotalMatches, Is.EqualTo(17));
        await context.Set<TournamentParticipantEntity>().Where(p => p.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true));
        Assert.That((await repo.GetStatsByUserId(userId)).TotalMatches, Is.EqualTo(17),
            "Removing an entry never takes away the matches already played on it.");
    }

    [TestCase("solo", "opponent")]
    [TestCase("opponent", "solo")]
    [TestCase("solo", "team-only")]
    [TestCase("team-only", "solo")]
    [TestCase("solo", "deleted-participant")]
    [TestCase("solo", "missing")]
    [TestCase("missing", "team-only")]
    [TestCase("solo", "solo")]
    [TestCase("unrelated", "unrelated")]
    public async Task HeadToHead_PreservesLegacyResultsAndLastMeeting(string user, string opponent)
    {
        var userId = users[user];
        var opponentId = users[opponent];
        var legacy = await context.Set<MatchEntity>().AsNoTracking().IgnoreQueryFilters()
            .Where(m => !m.IsDeleted && m.Status == MatchStatus.Completed &&
                ((m.TeamMatchId == null && m.HomeParticipantId != null && m.AwayParticipantId != null &&
                    ((m.HomeParticipant!.UserId == userId && m.AwayParticipant!.UserId == opponentId)
                    || (m.HomeParticipant!.UserId == opponentId && m.AwayParticipant!.UserId == userId)))
                || (m.TeamMatchId != null && m.HomeUserId != null && m.AwayUserId != null &&
                    ((m.HomeUserId == userId && m.AwayUserId == opponentId)
                    || (m.HomeUserId == opponentId && m.AwayUserId == userId)))))
            .OrderBy(m => m.ScheduledStartTime == null)
            .ThenByDescending(m => m.ScheduledStartTime).ThenByDescending(m => m.Id)
            .Include(m => m.HomeParticipant)
            .Include(m => m.Tournament).ThenInclude(t => t!.Hub)
            .ToListAsync();
        var expected = new HeadToHeadDto { TotalMatches = legacy.Count };
        foreach (var match in legacy)
        {
            bool home = (match.HomeUserId ?? match.HomeParticipant?.UserId) == userId;
            string outcome = match.WinnerParticipantId == null ? "D"
                : match.WinnerParticipantId == (home ? match.HomeParticipantId : match.AwayParticipantId) ? "W" : "L";
            if (outcome == "W") expected.MyWins++;
            else if (outcome == "L") expected.OpponentWins++;
            else expected.Draws++;
            if (expected.LastOutcome != null) continue;
            expected.LastOutcome = outcome;
            expected.LastMatchTime = match.ScheduledStartTime ?? match.ModifiedOn;
            expected.LastMyScore = home ? match.HomeUserScore : match.AwayUserScore;
            expected.LastOpponentScore = home ? match.AwayUserScore : match.HomeUserScore;
            expected.LastTournamentName = match.Tournament!.Name;
            expected.LastHubName = match.Tournament.Hub!.Name;
        }
        var repo = new MatchRepository(context, new DateTimeProvider(), null!, null!, null!);
        EqualJson(await repo.GetHeadToHead(userId, opponentId), expected);
    }

    [TestCase("solo")]
    [TestCase("opponent")]
    [TestCase("team-only")]
    [TestCase("deleted-participant")]
    [TestCase("missing")]
    public async Task ProfileV2_PreservesStatsFormAndStreakWithFourQueriesAndCachedReads(string user)
    {
        var userId = users[user];
        var factory = new TestUnitOfWorkFactory(context, null!);
        var uow = factory.CreateAppUnitOfWork();
        var expectedStats = await uow.MatchRepository.GetStatsByUserId(userId);
        expectedStats.TournamentsWon = await uow.TournamentRepository.GetNumberOfTournamentsWonByUserId(userId);
        expectedStats.TournamentsPlayed = await uow.TournamentParticipantRepository.CountTournamentsByUserId(userId);
        var outcomes = await uow.MatchRepository.GetOutcomesByUserId(userId);
        expectedStats.LongestWinStreak = string.Concat(outcomes).Split('D', 'L').Max(run => run.Length);
        var service = new UserProfileService(null!, factory, null!, null!, new FakeCacheService(), null!);
        commands.Count = 0;
        var actual = await service.GetStatsV2(userId);
        EqualJson(actual.Stats, expectedStats);
        Assert.That(actual.Performance.Select(p => p.Outcome), Is.EqualTo(outcomes.Take(10)));
        Assert.That(commands.Count, Is.EqualTo(4), "An uncached profile should read its match history only once.");
        commands.Count = 0;
        EqualJson(await service.GetStatsV2(userId), actual);
        Assert.That(commands.Count, Is.Zero, "A cached profile should not query the database.");
    }

    [Test]
    public async Task UnreadCounts_PreserveReadBoundariesMissingAndDeletedCursorsAndMessageFilters()
    {
        var userId = users["solo"];
        var authorId = users["opponent"];
        var matches = await context.Set<MatchEntity>().OrderBy(m => m.ScheduledStartTime).Take(5).ToListAsync();
        var at = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        void Message(int match, Guid? author, DateTime? time, bool deleted = false) => context.Add(new MatchChatEntity
        {
            Id = Guid.NewGuid(), MatchId = matches[match].Id, UserId = author,
            CreatedOn = time, Content = "test", IsDeleted = deleted
        });
        void Cursor(int match, Guid user, bool deleted = false, bool muted = false) => context.Add(new MatchChatReadEntity
        {
            Id = Guid.NewGuid(), MatchId = matches[match].Id!.Value, UserId = user,
            LastReadAt = at, IsDeleted = deleted, IsMuted = muted
        });
        Cursor(0, userId);
        Cursor(1, authorId); // Another reader's cursor must not affect this user.
        Cursor(2, userId, deleted: true);
        Cursor(3, userId, muted: true); // Mute is handled by the caller, not by this count query.
        for (int i = 0; i < 5; i++)
        {
            Message(i, authorId, at.AddSeconds(-1));
            Message(i, authorId, at);
            Message(i, authorId, at.AddSeconds(1));
            Message(i, userId, at.AddSeconds(1));
            Message(i, null, at.AddSeconds(1));
            Message(i, authorId, null);
            Message(i, authorId, at.AddSeconds(1), deleted: true);
        }
        context.Add(new MatchChatEntity { Id = Guid.NewGuid(), UserId = authorId, CreatedOn = at, Content = "no match" });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var ids = matches.Take(4).Select(m => m.Id!.Value).ToList();
        ids.Add(ids[0]); // Duplicate input IDs must not multiply counts.
        ids.Add(Guid.NewGuid());
        var legacy = await context.Set<MatchChatEntity>().AsNoTracking()
            .Where(mc => mc.MatchId != null && ids.Contains(mc.MatchId.Value) && mc.UserId != userId)
            .Select(mc => new
            {
                MatchId = mc.MatchId!.Value, mc.CreatedOn,
                LastRead = context.Set<MatchChatReadEntity>()
                    .Where(r => r.MatchId == mc.MatchId!.Value && r.UserId == userId)
                    .Select(r => (DateTime?)r.LastReadAt).FirstOrDefault()
            })
            .Where(x => x.LastRead == null || x.CreatedOn > x.LastRead)
            .GroupBy(x => x.MatchId).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count);
        var repo = new MatchChatRepository(context, new DateTimeProvider(), null!, null!, null!);
        var actual = await repo.GetUnreadCountsByMatch(ids, userId);
        Assert.That(actual, Is.EquivalentTo(legacy));
        Assert.That(actual[matches[0].Id!.Value], Is.EqualTo(2));
        Assert.That(actual[matches[1].Id!.Value], Is.EqualTo(5));
        Assert.That(actual[matches[2].Id!.Value], Is.EqualTo(5));
        Assert.That(actual[matches[3].Id!.Value], Is.EqualTo(2));
        commands.Count = 0;
        Assert.That(await repo.GetUnreadCountsByMatch(new List<Guid>(), userId), Is.Empty);
        Assert.That(commands.Count, Is.Zero);
    }

    [TestCase("solo")]
    [TestCase("team-only")]
    [TestCase("missing")]
    public async Task TournamentMembership_PreservesLegacyCountPagesAndSoftDeleteRules(string user)
    {
        var hub = await context.Set<HubEntity>().SingleAsync();
        for (int i = 0; i < 7; i++)
        {
            var tournament = new TournamentEntity { Id = Guid.NewGuid(), Hub = hub, Name = "Membership " + i,
                StartDate = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i) };
            var team = new TournamentTeamEntity { Id = Guid.NewGuid(), Tournament = tournament, IsDeleted = i == 2 };
            context.Add(new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = tournament,
                Team = team, UserId = i == 0 ? users["solo"] : null, IsDeleted = i == 4 });
            context.Add(new TournamentTeamMemberEntity { Id = Guid.NewGuid(), Team = team,
                UserId = users[i == 1 ? "team-only" : i == 5 ? "unrelated" : "solo"],
                IsDeleted = i == 3, IsReserve = i == 1 });
        }
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var id = users[user];
        var legacy = context.Set<TournamentParticipantEntity>().AsNoTracking()
            .Where(p => p.UserId == id || (p.TeamId != null && p.Team!.Members.Any(m => m.UserId == id)));
        var repo = new TournamentParticipantRepository(context, new DateTimeProvider(), null!, null!, null!);
        Assert.That(await repo.CountTournamentsByUserId(id), Is.EqualTo(await legacy.Select(p => p.TournamentId).Distinct().CountAsync()));
        var count = await legacy.CountAsync();
        for (int page = 0; page <= count / 2 + 1; page++)
        {
            var expected = await legacy.OrderByDescending(p => p.Tournament!.StartDate).Skip(page * 2).Take(2)
                .Select(p => new { Id = p.Tournament!.Id!.Value, p.Tournament.Name,
                    StartDate = p.Tournament.StartDate ?? DateTime.MinValue,
                    Participants = p.Tournament.TournamentParticipants!.Count() }).ToListAsync();
            var actual = await repo.GetByUserIdPaged(id, page, 2);
            Assert.That(actual.Count, Is.EqualTo(count));
            EqualJson(actual.Items.Select(t => new { t.Id, t.Name, t.StartDate, Participants = t.NumberOfParticipants }).ToList(), expected);
        }
        // No stale membership cache on a reused repository instance.
        await context.Set<TournamentTeamMemberEntity>().Where(m => m.UserId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsDeleted, true));
        Assert.That(await repo.CountTournamentsByUserId(id), Is.EqualTo(await legacy.Select(p => p.TournamentId).Distinct().CountAsync()));
    }

    [TestCase("solo")]
    [TestCase("team-only")]
    [TestCase("deleted-participant")]
    public async Task ShareCard_PreservesProfileNumbersHtmlAndCache(string user)
    {
        var id = users[user];
        await context.Set<UserEntity>().Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, true));
        var factory = new TestUnitOfWorkFactory(context, null!);
        var stats = await factory.CreateAppUnitOfWork().MatchRepository.GetStatsByUserId(id);
        var config = new ShareLinksConfig();
        int draws = stats.TotalMatches - stats.Wins - stats.Losses;
        int rate = stats.TotalMatches > 0 ? (int)Math.Round(stats.Wins * 100.0 / stats.TotalMatches) : 0;
        string description = stats.TotalMatches > 0
            ? $"{stats.TotalMatches} matches · {stats.Wins}W {stats.Losses}L {draws}D · {rate}% win rate · 0 trophies on {config.AppName}"
            : $"Player profile on {config.AppName} — tournaments, match history and stats.";
        var expected = SharePageBuilder.BuildPage(new SharePageModel
        {
            Title = user, Description = description, CanonicalUrl = $"{config.BaseUrl.TrimEnd('/')}/user/{id}",
            DeepLink = $"{config.AppScheme}://player/{id}", EntityLabel = "Player", ImageUrl = user + ".png",
            AppName = config.AppName, AppStoreUrl = config.AppStoreUrl, PlayStoreUrl = config.PlayStoreUrl,
            Scoreboard = new PlayerScoreboard(stats.TotalMatches, rate, stats.Wins, draws, stats.Losses, 0)
        });
        var cache = new FakeCacheService();
        // Keep analytics outside the query-count assertion.
        await cache.SetAsync($"sharelog_ip:unknown:{DateTime.UtcNow:yyyyMMdd}", 200);
        var controller = new ShareController(context, Options.Create(config), NullLogger<ShareController>.Instance, cache,
            factory.CreateAppUnitOfWork().MatchRepository)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        Assert.That((await controller.UserProfile(id)).Content, Is.EqualTo(expected));
        commands.Count = 0;
        Assert.That((await controller.UserProfile(id)).Content, Is.EqualTo(expected));
        Assert.That(commands.Count, Is.Zero);
        Assert.That((await controller.UserProfile(users["missing"])).StatusCode, Is.EqualTo(404));
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private static bool IsHome(MatchEntity m, Guid userId) =>
        m.HomeUserId == userId || (m.TeamMatchId == null && m.HomeParticipant?.UserId == userId);

    private static string Outcome(MatchEntity m, Guid userId) => m.WinnerParticipantId == null ? "D"
        : m.WinnerParticipantId == (IsHome(m, userId) ? m.HomeParticipantId : m.AwayParticipantId) ? "W" : "L";

    private static MatchListItemDto HistoryItem(MatchEntity m, Guid userId)
    {
        bool home = IsHome(m, userId);
        var homeUser = m.HomeUser ?? m.HomeParticipant?.User;
        var awayUser = m.AwayUser ?? m.AwayParticipant?.User;
        var me = home ? homeUser : awayUser;
        var opponent = home ? awayUser : homeUser;
        return new MatchListItemDto
        {
            MatchId = m.Id!.Value,
            HubName = m.Tournament!.Hub!.Name,
            TournamentName = m.Tournament.Name,
            ScheduledTime = m.ScheduledStartTime,
            Username = me?.Username ?? "Unknown",
            UserAvatarUrl = me?.AvatarUrl,
            OpponentName = opponent?.Username ?? "Unknown",
            OpponentAvatarUrl = opponent?.AvatarUrl,
            UserScore = home ? m.HomeUserScore : m.AwayUserScore,
            OpponentScore = home ? m.AwayUserScore : m.HomeUserScore,
            IsWin = Outcome(m, userId) == "W"
        };
    }

    private static void EqualJson<T>(T actual, T expected) =>
        Assert.That(JsonSerializer.Serialize(actual), Is.EqualTo(JsonSerializer.Serialize(expected)));

    private async Task Seed()
    {
        var role = new UserRoleEntity { Id = Guid.NewGuid() };
        UserEntity User(string name)
        {
            var user = new UserEntity
            {
                Id = Guid.NewGuid(), UserRole = role, Username = name,
                Email = Guid.NewGuid() + "@example.invalid", AvatarUrl = name + ".png"
            };
            users[name] = user.Id.Value;
            context.Add(user);
            return user;
        }
        var soloUser = User("solo");
        var opponentUser = User("opponent");
        var teamUser = User("team-only");
        var deletedUser = User("deleted-participant");
        var unrelatedUser = User("unrelated");
        users["missing"] = Guid.NewGuid();
        var hub = new HubEntity { Id = Guid.NewGuid(), Name = "Profile hub", User = soloUser };
        var tournament = new TournamentEntity { Id = Guid.NewGuid(), Name = "Profile cup", Hub = hub };
        TournamentParticipantEntity Participant(UserEntity? user, bool deleted = false) => new()
        {
            Id = Guid.NewGuid(), Tournament = tournament, User = user, IsDeleted = deleted
        };
        var solo = Participant(soloUser);
        var secondSolo = Participant(soloUser);
        var opponent = Participant(opponentUser);
        var deletedSolo = Participant(soloUser, true);
        var deletedOpponent = Participant(deletedUser, true);
        var unrelated = Participant(unrelatedUser);
        var homeTeam = Participant(null);
        var awayTeam = Participant(null);
        var teamMatch = new TeamMatchEntity
        {
            Id = Guid.NewGuid(), Tournament = tournament, HomeTeamParticipant = homeTeam, AwayTeamParticipant = awayTeam
        };
        context.Add(teamMatch);
        int sequence = 0;
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        MatchEntity Match(TournamentParticipantEntity? home, TournamentParticipantEntity? away, int winner = 0)
        {
            sequence++;
            var match = new MatchEntity
            {
                Id = Guid.NewGuid(), Tournament = tournament, HomeParticipant = home, AwayParticipant = away,
                Status = MatchStatus.Completed, WinnerParticipant = winner == 1 ? home : winner == 2 ? away : null,
                ScheduledStartTime = start.AddHours(sequence), ModifiedOn = start.AddHours(200 - sequence),
                HomeUserScore = sequence, AwayUserScore = sequence + 1
            };
            context.Add(match);
            return match;
        }
        // More than ten outcomes, wins/losses/draws, both participant sides, multiple entries
        // for one user, and different ModifiedOn versus ScheduledStartTime ordering.
        for (int i = 0; i < 12; i++)
            Match(i % 2 == 0 ? solo : opponent, i % 2 == 0 ? opponent : secondSolo, i % 3);
        // A deleted opposing participant must not hide the live user's result.
        Match(solo, deletedOpponent, 1).ScheduledStartTime = null;
        // Both sides belonging to one user must still count as only one match.
        Match(solo, secondSolo, 1);
        // Team-only users have an empty solo participant list; direct user IDs still match.
        var teamHome = Match(homeTeam, awayTeam, 1);
        teamHome.TeamMatch = teamMatch;
        teamHome.HomeUser = teamUser;
        teamHome.AwayUser = soloUser;
        var teamAway = Match(null, null);
        teamAway.TeamMatch = teamMatch;
        teamAway.HomeUser = soloUser;
        teamAway.AwayUser = teamUser;

        Match(deletedSolo, deletedOpponent, 1); // Neither deleted participant can grant membership.
        Match(unrelated, unrelated, 1);
        Match(solo, opponent, 1).IsDeleted = true;
        Match(solo, opponent, 1).Status = MatchStatus.Pending;
        Match(solo, null, 1); // Solo bye/incomplete slot stays excluded.
        Match(null, solo, 2);
        var incompleteTeam = Match(homeTeam, awayTeam, 1);
        incompleteTeam.TeamMatch = teamMatch;
        incompleteTeam.HomeUser = soloUser; // Missing away user stays excluded.
        var otherIncompleteTeam = Match(homeTeam, awayTeam, 2);
        otherIncompleteTeam.TeamMatch = teamMatch;
        otherIncompleteTeam.AwayUser = soloUser;
        var strayDirectUser = Match(unrelated, unrelated);
        strayDirectUser.HomeUser = soloUser; // Direct users do not grant solo membership.
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }
}
