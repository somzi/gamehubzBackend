using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameHubz.Data.Context;
using GameHubz.Data.Repository;
using GameHubz.Logic.Utility;
using Microsoft.Extensions.Configuration;
using GameHubz.DataModels.Config;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Interfaces;
using GameHubz.Logic.Services;
using GameHubz.Logic.SignalR;
using GameHubz.Logic.Test.Factories;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

// Lifecycle transitions (open / cancel / delete, TournamentService.ChangeTournamentStatus), the start
// and tournament edits racing each other. SQLite gates hold one request at a chosen point while the
// other one commits, so the ordering is forced around real service writes; PostgreSQL's own locking
// is not exercised here.
[TestFixture]
public class TournamentStatusRaceTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancelledTournament_RejectsScheduleChangesAndPreservesPlayedHistory(bool deletedHub)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        await h.NewService().GenerateLeagueTournament(tid);
        var games = h.Matches(tid).Where(m => m.RoundNumber == 1).ToList();
        var played = games[0];
        var home = h.ParticipantUserId(played.HomeParticipantId!.Value);
        var away = h.ParticipantUserId(played.AwayParticipantId!.Value);
        using var ctx = h.ReadContext();
        var factory = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService());
        var profile = new UserProfileService(null!, factory, null!, null!, h.Cache, null!);
        var before = await profile.GetMatchesPage(home, 0);
        foreach (var id in new[] { home, away })
        {
            Assert.That((await profile.GetStatsV2(id)).Stats?.TotalMatches, Is.Zero);
            Assert.That((await profile.GetStats(id)).Stats?.TotalMatches, Is.Zero);
            Assert.That(await profile.GetMatches(id, 0), Is.Empty);
        }
        await h.NewService().UpdateMatchResult(new MatchResultDto
            { MatchId = played.Id!.Value, TournamentId = tid, HomeScore = 3, AwayScore = 1 });
        var after = await profile.GetMatchesPage(home, 0);
        Assert.That(after.Version, Is.Not.EqualTo(before.Version));
        Assert.That((await profile.GetMatchesPage(home, 1)).Version, Is.EqualTo(after.Version));
        Assert.That((await profile.GetStatsV2(home)).Stats?.Wins, Is.EqualTo(1));
        Assert.That((await profile.GetStatsV2(away)).Stats?.Losses, Is.EqualTo(1));
        Assert.That((await profile.GetStats(home)).Stats?.Wins, Is.EqualTo(1));
        Assert.That((await profile.GetTournaments(home, 0)).Items.Single().Status, Is.EqualTo(TournamentStatus.InProgress));
        Assert.That((await profile.GetMatches(away, 0)).Single().UserScore, Is.EqualTo(1));

        var other = games[1];
        var user = h.ParticipantUserId(other.HomeParticipantId!.Value);
        var matchId = other.Id!.Value;
        await h.NewMatchServiceAsUser(user).SetScheduled(matchId);
        var original = h.Match(matchId);
        if (deletedHub)
        {
            await ctx.Set<HubEntity>().ExecuteUpdateAsync(s => s.SetProperty(hub => hub.IsDeleted, true));
            await h.NewTournamentService().CancelTournamentsForDeletedHubs(default);
        }
        else await h.NewLifecycleTournamentService().CancelTournament(tid);
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Cancelled));
        Assert.That((await profile.GetTournaments(home, 0)).Items.Single().Status, Is.EqualTo(TournamentStatus.Cancelled));
        var detail = await factory.CreateAppUnitOfWork().MatchRepository.GetWithEvidence(played.Id.Value);
        Assert.That(detail?.TournamentStatus, Is.EqualTo(TournamentStatus.Cancelled));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewMatchServiceAsUser(user).SetScheduled(matchId));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewMatchServiceAsUser(user).SetAvailability(matchId, [DateTime.UtcNow.AddHours(1)]));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewMatchServiceAsUser(BracketTestHarness.OwnerUserId, "Admin").ClearSchedule(matchId));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewMatchServiceAsUser(user).CheckIn(matchId));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewTournamentService().SetRoundDeadline(tid, 1, DateTime.UtcNow, null));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewTournamentService().SetRoundBestOf(tid, 1, 3, null));
        Assert.That(h.Match(matchId).ScheduledStartTime, Is.EqualTo(original.ScheduledStartTime));
        Assert.That(h.Match(matchId).HomeSlotsJson, Is.EqualTo(original.HomeSlotsJson));
        var fresh = new UserProfileService(null!, factory, null!, null!, new FakeCacheService(), null!);
        foreach (var id in new[] { home, away })
        {
            Assert.That((await fresh.GetMatches(id, 0)).Single().MatchId, Is.EqualTo(played.Id));
            Assert.That((await fresh.GetStatsV2(id)).Stats?.TotalMatches, Is.EqualTo(1));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task WalkoverWaitingForLock_PreservesCommittedScoreAndBothProfiles(bool wholeRound)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        await h.NewService().GenerateLeagueTournament(tid);
        var match = h.Matches(tid).First(m => m.RoundNumber == 1);
        var id = match.Id!.Value;
        var gate = new ResultGate();
        using var intercepted = Intercepted(h, gate);
        var service = ResultService(h, intercepted);
        var round = wholeRound ? service.ApplyRoundWalkover(match.TournamentStageId!.Value, 1) : null;
        Task close = (Task?)round ?? service.ApplyDoubleWalkover(id);
        try
        {
            await Task.WhenAny(gate.Entered.Task, close).WaitAsync(TimeSpan.FromSeconds(15));
            if (close.IsCompleted) await close;
            Assert.That(gate.Entered.Task.IsCompleted, Is.True);
            await h.NewService().UpdateMatchResult(new MatchResultDto
            {
                MatchId = id, TournamentId = tid, HomeScore = 3, AwayScore = 1,
            });
        }
        finally { gate.Resume.TrySetResult(); }

        if (round != null)
            Assert.That((await round).Closed, Is.EqualTo(1), "only the other fixture is unplayed");
        else
            Assert.ThrowsAsync<BusinessRuleException>(async () => await close);

        Assert.That(h.Match(id).Status, Is.EqualTo(MatchStatus.Completed));
        using var ctx = h.ReadContext();
        var repo = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService())
            .CreateAppUnitOfWork().MatchRepository;
        foreach (var home in new[] { true, false })
        {
            var userId = h.ParticipantUserId((home ? match.HomeParticipantId : match.AwayParticipantId)!.Value);
            var stats = await repo.GetStatsByUserId(userId);
            var row = (await repo.GetLastMatchesByUserId(userId, 10, 0)).Single();
            Assert.That((stats.TotalMatches, stats.Wins, stats.Losses), Is.EqualTo(home ? (1, 1, 0) : (1, 0, 1)));
            Assert.That((row.UserScore, row.OpponentScore), Is.EqualTo(home ? (3, 1) : (1, 3)));
        }
    }

    [Test]
    public async Task OpenRegistrationLoadedBeforeStart_IsRefused_AndTheStartStands()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 8);
        SetStatus(h, tid, TournamentStatus.RegistrationClosed);

        var gate = new TransactionGate();
        using var intercepted = Intercepted(h, gate);
        var open = h.NewLifecycleTournamentService(intercepted).OpenRegistration(tid);
        try
        {
            await Task.WhenAny(gate.Entered.Task, open).WaitAsync(TimeSpan.FromSeconds(15));
            if (open.IsCompleted) await open;
            Assert.That(gate.Entered.Task.IsCompleted, Is.True, "open must be held at its transaction");

            await h.NewService().CreateBracket(new CreateBracketRequest { TournamentId = tid });
            Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.InProgress));
        }
        finally { gate.Resume.TrySetResult(); }

        Assert.That(async () => await open.WaitAsync(TimeSpan.FromSeconds(15)), Throws.InstanceOf<BusinessRuleException>(),
            "the open read the closed status before the start; on fresh data it must refuse");
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.InProgress),
            "a started tournament must not be turned back into 'registration open'");
    }

    [Test]
    public async Task ResultLoadedBeforeCancel_IsRefused_AndTheTournamentStaysCancelled()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        await h.NewService().GenerateLeagueTournament(tid);
        var match = h.Matches(tid).First(m => m.RoundOpenAt == null || m.RoundOpenAt <= DateTime.UtcNow);

        var gate = new ResultGate();
        using var intercepted = Intercepted(h, gate);
        var report = ResultService(h, intercepted).UpdateMatchResult(new MatchResultDto
        {
            MatchId = match.Id!.Value, TournamentId = tid, HomeScore = 2, AwayScore = 0,
        });
        try
        {
            await Task.WhenAny(gate.Entered.Task, report).WaitAsync(TimeSpan.FromSeconds(15));
            if (report.IsCompleted) await report;
            Assert.That(gate.Entered.Task.IsCompleted, Is.True, "the report must be held at the advancement lock");

            await h.NewLifecycleTournamentService().CancelTournament(tid);
            Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Cancelled));
        }
        finally { gate.Resume.TrySetResult(); }

        Assert.That(async () => await report.WaitAsync(TimeSpan.FromSeconds(15)), Throws.InstanceOf<BusinessRuleException>(),
            "a result that waited for the cancel must be refused");
        Assert.Multiple(() =>
        {
            Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Cancelled));
            Assert.That(h.Match(match.Id.Value).Status, Is.Not.EqualTo(MatchStatus.Completed));
        });
    }

    [Test]
    public async Task ResultOnACancelledTournament_IsRefused()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        await h.NewService().GenerateLeagueTournament(tid);
        await h.NewLifecycleTournamentService().CancelTournament(tid);
        var match = h.Matches(tid).First(m => m.RoundOpenAt == null || m.RoundOpenAt <= DateTime.UtcNow);

        Assert.That(async () => await h.NewService().UpdateMatchResult(new MatchResultDto
        {
            MatchId = match.Id!.Value, TournamentId = tid, HomeScore = 1, AwayScore = 0,
        }), Throws.InstanceOf<BusinessRuleException>());
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Cancelled));
    }

    [Test]
    public async Task EditFromAStaleForm_DoesNotRewriteTheStatus()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 8);
        var seeded = h.Tournament(tid);
        Assert.That(seeded.Status, Is.EqualTo(TournamentStatus.InProgress));

        // The edit form was opened while registration was open and still says so.
        await h.NewTournamentService().SaveEntity(new TournamentPost
        {
            Id = tid,
            HubId = null, // Older edit forms can omit the hub.
            Name = "Renamed cup",
            Status = TournamentStatus.RegistrationOpen,
            MaxPlayers = seeded.MaxPlayers ?? 8,
            Format = seeded.Format,
            Region = seeded.Region,
        });

        var after = h.Tournament(tid);
        Assert.Multiple(() =>
        {
            Assert.That(after.Name, Is.EqualTo("Renamed cup"), "the edit itself must go through");
            Assert.That(after.HubId, Is.EqualTo(seeded.HubId));
            Assert.That(after.Status, Is.EqualTo(TournamentStatus.InProgress), "an edit must never move the lifecycle");
        });
    }

    [Test]
    public async Task DeletedTournament_CannotBeStarted()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 8);
        SetStatus(h, tid, TournamentStatus.Deleted);

        Assert.That(async () => await h.NewService().CreateBracket(new CreateBracketRequest { TournamentId = tid }),
            Throws.InstanceOf<BusinessRuleException>());
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Deleted));
    }

    [Test]
    public async Task SoloDoubleNoShow_IsOnlyABracketResult_AndLegacyScoresStillCount()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.SingleElimination, 4);
        await h.NewService().GenerateSingleEliminationBracket(tid);
        var semi = h.Matches(tid).First(m => m.RoundNumber == 1);
        var id = semi.Id!.Value;
        var home = h.ParticipantUserId(semi.HomeParticipantId!.Value);
        var away = h.ParticipantUserId(semi.AwayParticipantId!.Value);
        await h.NewService().ApplyDoubleWalkover(id);
        Assert.That(h.Match(id).Status, Is.EqualTo(MatchStatus.Completed));

        using var db = h.ReadContext();
        var repo = new TestUnitOfWorkFactory(db, new LocalizationServiceFactory().CreateService())
            .CreateAppUnitOfWork().MatchRepository;
        foreach (var user in new[] { home, away })
        {
            Assert.That(await repo.GetLastMatchesByUserId(user, 10, 0), Is.Empty);
            Assert.That((await repo.GetStatsByUserId(user)).TotalMatches, Is.Zero);
            Assert.That(await repo.GetOutcomesByUserId(user), Is.Empty);
            Assert.That((await repo.GetHeadToHead(user, user == home ? away : home)).TotalMatches, Is.Zero);
        }

        var legacy = db.Set<MatchEntity>().Single(m => m.Id == id);
        legacy.HomeUserScore = legacy.AwayUserScore = 0;
        await db.SaveChangesAsync();
        foreach (var user in new[] { home, away })
        {
            var row = (await repo.GetLastMatchesByUserId(user, 10, 0)).Single();
            Assert.That((row.MatchId, row.UserScore, row.OpponentScore), Is.EqualTo((id, 0, 0)));
            Assert.That((await repo.GetStatsByUserId(user)).Draws, Is.EqualTo(1));
            Assert.That(await repo.GetOutcomesByUserId(user), Is.EqualTo(new[] { "D" }));
            Assert.That((await repo.GetHeadToHead(user, user == home ? away : home)).TotalMatches, Is.EqualTo(1));
        }
    }

    [TestCase("cancel")]
    [TestCase("hub")]
    [TestCase("duplicate")]
    public async Task TieBreakNomination_RechecksFixtureAfterWaiting(string scenario)
    {
        var (h, tid, fixture, home, away) = await TieBreakRepresentativeTests.SeedTiedFixtureAsync();
        var original = h.Matches(tid).Select(m => m.Id).ToArray();
        if (scenario != "hub")
            await h.NewTeamMatchServiceAsUser(home.CaptainId).SubmitRepresentative(fixture,
                new SubmitRepresentativeRequest { UserId = home.MemberId });

        var gate = new ResultGate();
        using var intercepted = Intercepted(h, gate);
        var loc = new LocalizationServiceFactory().CreateService();
        var factory = new TestUnitOfWorkFactory(intercepted, loc);
        var auth = new TournamentAuthorizationService(factory, h.UserContext, loc, h.Cache, null!);
        var service = new TeamMatchService(factory, h.UserContext, loc, h.Cache, auth);
        var request = new SubmitRepresentativeRequest { UserId = away.MemberId };
        var waiting = service.SubmitRepresentative(fixture, request);
        try
        {
            await Task.WhenAny(gate.Entered.Task, waiting).WaitAsync(TimeSpan.FromSeconds(15));
            if (waiting.IsCompleted) await waiting;
            Assert.That(gate.Entered.Task.IsCompleted, Is.True);
            if (scenario == "cancel")
                await h.NewLifecycleTournamentService().CancelTournament(tid);
            else if (scenario == "hub")
            {
                using var db = h.ReadContext();
                db.Set<HubEntity>().Single().IsDeleted = true;
                await db.SaveChangesAsync();
            }
            else
                await h.NewTeamMatchServiceAsUser(away.CaptainId).SubmitRepresentative(fixture, request);
        }
        finally { gate.Resume.TrySetResult(); }

        Assert.ThrowsAsync<BusinessRuleException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(15)));
        var saved = h.TeamMatches(tid).Single();
        Assert.That(saved.AwayTeamRepresentativeUserId, Is.EqualTo(scenario == "duplicate" ? away.MemberId : (Guid?)null));
        Assert.That(h.Matches(tid).Count, Is.EqualTo(scenario == "duplicate" ? 3 : 2));
        Assert.That(h.Matches(tid).Where(m => m.Status == MatchStatus.Completed).Select(m => m.Id),
            Is.EquivalentTo(original));
    }

    private static void SetStatus(BracketTestHarness h, Guid tournamentId, TournamentStatus status)
    {
        using var ctx = h.ReadContext();
        ctx.Set<TournamentEntity>().Single(t => t.Id == tournamentId).Status = status;
        ctx.SaveChanges();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ResetAndScore_OnlyFirstWriterSucceedsAndAllPlayedGamesSurvive(bool resetWaits)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.GroupStageWithKnockout, 8);
        await h.NewService().GenerateGroupStageWithKnockout(tid, numberOfGroups: 2, qualifiersPerGroup: 2);
        var group = h.Stages(tid).Single(s => s.Type == StageType.GroupStage);
        Task Score(BracketService service, Guid id) => service.UpdateMatchResult(new MatchResultDto
        {
            MatchId = id, TournamentId = tid, HomeScore = 2, AwayScore = 1,
        });
        var groups = h.Matches(tid).Where(m => m.TournamentStageId == group.Id).OrderBy(m => m.RoundNumber).ToList();
        foreach (var m in groups) await Score(h.NewService(), m.Id!.Value);
        var ko = h.Matches(tid).First(m => m.TournamentStageId != group.Id &&
            m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue);

        var gate = new ResultGate();
        using var intercepted = Intercepted(h, gate);
        var service = ResultService(h, intercepted);
        Task waiting = resetWaits ? service.ResetKnockoutStage(tid) : Score(service, ko.Id!.Value);
        try
        {
            await Task.WhenAny(gate.Entered.Task, waiting).WaitAsync(TimeSpan.FromSeconds(15));
            if (waiting.IsCompleted) await waiting;
            Assert.That(gate.Entered.Task.IsCompleted, Is.True);
            if (resetWaits)
                await Score(h.NewService(), ko.Id!.Value);
            else
                await h.NewService().ResetKnockoutStage(tid);
        }
        finally { gate.Resume.TrySetResult(); }

        Assert.ThrowsAsync<BusinessRuleException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(15)));
        var saved = h.Matches(tid);
        Assert.That(saved.Where(m => m.TournamentStageId == group.Id && m.Status == MatchStatus.Completed)
            .Select(m => m.Id), Is.EquivalentTo(groups.Select(m => m.Id)));
        Assert.That(saved.Any(m => m.Id == ko.Id), Is.EqualTo(resetWaits));

        using var ctx = h.ReadContext();
        var repo = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService())
            .CreateAppUnitOfWork().MatchRepository;
        foreach (var home in new[] { true, false })
        {
            var participantId = (home ? ko.HomeParticipantId : ko.AwayParticipantId)!.Value;
            var userId = h.ParticipantUserId(participantId);
            var expected = groups.Count(m => m.HomeParticipantId == participantId || m.AwayParticipantId == participantId)
                + (resetWaits ? 1 : 0);
            var history = await repo.GetLastMatchesByUserId(userId, 10, 0);
            Assert.That(history.Count, Is.EqualTo(expected));
            Assert.That((await repo.GetStatsByUserId(userId)).TotalMatches, Is.EqualTo(expected));
            if (resetWaits)
            {
                var row = history.Single(m => m.MatchId == ko.Id);
                Assert.That((row.UserScore, row.OpponentScore), Is.EqualTo(home ? (2, 1) : (1, 2)));
            }
        }
    }

    [Test]
    public async Task RoundFormat_OnlyChangesUnreportedFixtures_AndPreservesHistoryOrder()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 14);
        await h.NewService().GenerateLeagueTournament(tid);
        using var db = h.ReadContext();
        var round = db.Set<MatchEntity>().Where(m => m.TournamentId == tid && m.RoundNumber == 1).ToArray();
        foreach (var m in round)
        {
            m.BestOf = 1;
            m.RoundReminderStage = 2;
        }
        round[0].Status = MatchStatus.Completed;
        round[1].Status = MatchStatus.TieBreakRequired;
        round[2].HomeUserScore = 2;
        round[2].AwayUserScore = 1;
        round[3].ProposedByUserId = h.ParticipantUserId(round[3].HomeParticipantId!.Value);
        round[4].ProposedHomeScore = 1;
        round[5].Games = [new SeriesGame { HomeScore = 1, AwayScore = 1, SeriesNumber = 1 }];
        await db.SaveChangesAsync();

        var result = await h.NewTournamentService().SetRoundBestOf(tid, 1, 3, 5);
        Assert.That((result.UpdatedMatches, result.SkippedLockedMatches), Is.EqualTo((1, 6)));
        var deadline = DateTime.UtcNow.AddDays(2);
        await h.NewTournamentService().SetRoundDeadline(tid, 1, deadline, null);
        foreach (var original in round.Take(6))
        {
            var saved = h.Match(original.Id!.Value);
            Assert.That(saved.BestOf, Is.EqualTo(1));
            Assert.That(saved.TiebreakBestOf, Is.EqualTo(original.TiebreakBestOf));
            Assert.That(saved.ModifiedOn, Is.EqualTo(original.ModifiedOn));
            Assert.That(saved.RoundDeadline, Is.EqualTo(deadline));
            Assert.That(saved.RoundReminderStage, Is.Zero);
            Assert.That(saved.GamesJson, Is.EqualTo(original.GamesJson));
            Assert.That(saved.ProposedByUserId, Is.EqualTo(original.ProposedByUserId));
        }
        var open = h.Match(round[6].Id!.Value);
        Assert.That((open.BestOf, open.TiebreakBestOf), Is.EqualTo((3, 5)));

        await h.NewTournamentService().SetRoundBestOf(tid, 1, null, null, clearBestOf: true);
        await h.NewTournamentService().SetRoundDeadline(tid, 1, deadline, null, clearDeadline: true);
        open = h.Match(open.Id!.Value);
        Assert.That(open.BestOf, Is.Null);
        Assert.That(open.TiebreakBestOf, Is.Null);
        Assert.That(open.RoundDeadline, Is.Null);
    }

    [Test]
    public async Task RoundSettings_CannotEditAnotherTournamentsStage()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        var other = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        await h.NewService().GenerateLeagueTournament(tid);
        await h.NewService().GenerateLeagueTournament(other);
        var stage = h.Stages(other).Single().Id!.Value;
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewTournamentService().SetRoundDeadline(tid, 1, DateTime.UtcNow, null, stage));
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewTournamentService().SetRoundBestOf(tid, 1, 3, null, stage));
    }

    public enum BracketChange { Reset, Deadline, Format, DeadlineWithSwap }

    // Only run against the explicitly supplied disposable database used by the query tests.
    // The competing request must be waiting in PostgreSQL before the first one writes.
    [TestCase(BracketChange.Reset, true)]
    [TestCase(BracketChange.Reset, false)]
    [TestCase(BracketChange.Deadline, true)]
    [TestCase(BracketChange.Deadline, false)]
    [TestCase(BracketChange.Format, true)]
    [TestCase(BracketChange.Format, false)]
    [TestCase(BracketChange.DeadlineWithSwap, true)]
    [TestCase(BracketChange.DeadlineWithSwap, false)]
    public async Task Postgres_BracketWrites_SerializeOnTheSameTournament(BracketChange change, bool changeWaits)
    {
        var postgres = Environment.GetEnvironmentVariable("GAMEHUBZ_QUERY_TEST_POSTGRES");
        if (string.IsNullOrEmpty(postgres)) Assert.Ignore("Requires disposable PostgreSQL database");
        var options = new DbContextOptionsBuilder<ApplicationContext>().UseNpgsql(postgres).Options;
        await using var seed = new ApplicationContext(options);
        await seed.Database.EnsureCreatedAsync();
        var role = new UserRoleEntity { Id = Guid.NewGuid() };
        UserEntity Player(Guid id) => new()
        {
            Id = id, UserRole = role, Username = id.ToString("N"), Email = id + "@example.invalid",
        };
        var owner = Player(BracketTestHarness.OwnerUserId);
        var other = Player(Guid.NewGuid());
        var tid = Guid.NewGuid();
        var cup = new TournamentEntity
        {
            Id = tid, Name = "Reset race", Status = TournamentStatus.InProgress, BestOf = 1,
            Hub = new HubEntity { Id = Guid.NewGuid(), Name = "Reset hub", User = owner },
            Format = TournamentFormat.GroupStageWithKnockout,
        };
        var group = new TournamentStageEntity { Id = Guid.NewGuid(), Tournament = cup, Type = StageType.GroupStage, Order = 1 };
        var knockout = new TournamentStageEntity
        {
            Id = Guid.NewGuid(), Tournament = cup, Type = StageType.SingleEliminationBracket, Order = 2,
        };
        var final = new MatchEntity
        {
            Id = Guid.NewGuid(), Tournament = cup, TournamentStage = knockout, Stage = MatchStage.Final,
            RoundNumber = 2, MatchOrder = 0, Status = MatchStatus.Pending, BestOf = 1,
        };
        var id = Guid.NewGuid();
        var match = new MatchEntity
        {
            Id = id, Tournament = cup, TournamentStage = knockout, Stage = MatchStage.SemiFinal, NextMatch = final,
            RoundNumber = 1, MatchOrder = 0, Status = MatchStatus.Scheduled, BestOf = 1,
            HomeParticipant = new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = cup, User = owner },
            AwayParticipant = new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = cup, User = other },
        };
        var sibling = new MatchEntity
        {
            Id = Guid.NewGuid(), Tournament = cup, TournamentStage = knockout, Stage = MatchStage.SemiFinal,
            NextMatch = final, RoundNumber = 1, MatchOrder = 1, Status = MatchStatus.Scheduled, BestOf = 1,
            HomeParticipant = new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = cup, User = Player(Guid.NewGuid()) },
            AwayParticipant = new TournamentParticipantEntity { Id = Guid.NewGuid(), Tournament = cup, User = Player(Guid.NewGuid()) },
        };
        var incoming = Guid.NewGuid();
        if (change == BracketChange.DeadlineWithSwap)
        {
            var player = Player(incoming);
            player.IsActive = true;
            seed.Add(player);
            seed.Add(new UserHubEntity
            {
                Id = Guid.NewGuid(), UserId = incoming, HubId = cup.Hub.Id, HubRole = HubRole.HubExclusive,
            });
        }
        seed.AddRange(group, match, sibling);
        await seed.SaveChangesAsync();
        try
        {
            var h = new BracketTestHarness();
            await using var first = new ApplicationContext(options);
            await using var second = new ApplicationContext(options);
            var lockRepo = new TestUnitOfWorkFactory(first, new LocalizationServiceFactory().CreateService())
                .CreateAppUnitOfWork().TournamentRepository;
            var deadline = new DateTime(2031, 2, 3, 12, 0, 0, DateTimeKind.Utc);
            Task Score(ApplicationContext ctx) => ResultService(h, ctx).UpdateMatchResult(new MatchResultDto
            {
                MatchId = id, TournamentId = tid, HomeScore = 3, AwayScore = 1,
            });

            // The swap must compete with a deadline edit on an already played match.
            if (change == BracketChange.DeadlineWithSwap)
            {
                await using var scoring = new ApplicationContext(options);
                await Score(scoring);
            }

            Task Run(ApplicationContext ctx, bool edit)
            {
                if (!edit)
                    return change == BracketChange.DeadlineWithSwap
                        ? SwapWinner(h, ctx, tid, owner.Id!.Value, incoming)
                        : Score(ctx);
                return change switch
                {
                    BracketChange.Reset => ResultService(h, ctx).ResetKnockoutStage(tid),
                    BracketChange.Format => h.NewLifecycleTournamentService(ctx).SetRoundBestOf(tid, 1, 3, 1, knockout.Id),
                    _ => h.NewLifecycleTournamentService(ctx).SetRoundDeadline(tid, 1, deadline, null, knockout.Id),
                };
            }

            // Session locks are reentrant. Hold the first service's lock until its write commits.
            await lockRepo.AcquireAdvancementLock(tid);
            var waiting = Run(second, changeWaits);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!await first.Database.SqlQueryRaw<bool>(
                    "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted " +
                    "AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS \"Value\"").SingleAsync(timeout.Token))
                {
                    if (waiting.IsCompleted) { await waiting; Assert.Fail("The second operation bypassed the lock"); }
                    await Task.Delay(20, timeout.Token);
                }
                await Run(first, !changeWaits);
            }
            finally { await lockRepo.ReleaseAdvancementLock(tid); }

            bool staleScore = change == BracketChange.Format && !changeWaits;
            if (change == BracketChange.Reset || staleScore)
                Assert.ThrowsAsync<BusinessRuleException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(15)));
            else
                await waiting.WaitAsync(TimeSpan.FromSeconds(15));

            var rows = seed.Set<MatchEntity>().AsNoTracking();
            if (change == BracketChange.Reset && !changeWaits)
            {
                Assert.That(await rows.AnyAsync(m => m.Id == id), Is.False);
                return;
            }

            var saved = await rows.SingleAsync(m => m.Id == id);
            var next = await rows.SingleAsync(m => m.Id == final.Id);
            if (change == BracketChange.Format)
            {
                Assert.That((await rows.SingleAsync(m => m.Id == sibling.Id)).BestOf, Is.EqualTo(3));
                if (staleScore)
                {
                    Assert.That((saved.BestOf, saved.TiebreakBestOf, saved.Status), Is.EqualTo((3, 1, MatchStatus.Scheduled)));
                    Assert.That(saved.Games, Is.Empty);
                    Assert.That(next.HomeParticipantId, Is.Null);
                    return;
                }
            }
            else if (change != BracketChange.Reset)
                Assert.That(saved.RoundDeadline, Is.EqualTo(deadline));

            Assert.That((saved.Status, saved.HomeUserScore, saved.AwayUserScore), Is.EqualTo((MatchStatus.Completed, 3, 1)));
            Assert.That(saved.BestOf, Is.EqualTo(1));
            Assert.That(saved.Games.Count, Is.EqualTo(1));
            Assert.That(next.HomeParticipantId, Is.EqualTo(match.HomeParticipantId));
            var repo = new MatchRepository(seed, new DateTimeProvider(), null!, null!, null!);
            await AssertPlayerHistory(repo, id, owner.Id!.Value, other.Id!.Value, "W");
            await AssertPlayerHistory(repo, id, other.Id.Value, owner.Id.Value, "L");
            if (change == BracketChange.DeadlineWithSwap)
            {
                Assert.That(saved.HomeUserId, Is.EqualTo(owner.Id));
                Assert.That(saved.AwayUserId, Is.EqualTo(other.Id));
                var slot = await seed.Set<TournamentParticipantEntity>().AsNoTracking().SingleAsync(p => p.Id == saved.HomeParticipantId);
                Assert.That(slot.UserId, Is.EqualTo(incoming));
                Assert.That((await repo.GetStatsByUserId(incoming)).TotalMatches, Is.Zero);
                Assert.That(await repo.GetLastMatchesByUserId(incoming, 10, 0), Is.Empty);
            }
        }
        finally
        {
            // The seed context tracks only this test's rows. A successful reset already removed the fixture.
            if (!await seed.Set<MatchEntity>().AnyAsync(m => m.Id == id))
            {
                seed.Entry(match).State = EntityState.Detached;
                seed.Entry(sibling).State = EntityState.Detached;
                seed.Entry(final).State = EntityState.Detached;
            }
            seed.RemoveRange(seed.ChangeTracker.Entries().Select(e => e.Entity).ToArray());
            await seed.SaveChangesAsync();
        }
    }

    private static async Task AssertPlayerHistory(MatchRepository repo, Guid matchId, Guid player, Guid other, string outcome)
    {
        var history = await repo.GetLastMatchesByUserId(player, 10, 0);
        Assert.That(history.Select(m => m.MatchId), Is.EqualTo(new[] { matchId }));
        var stats = await repo.GetStatsByUserId(player);
        Assert.That(stats.TotalMatches, Is.EqualTo(1));
        Assert.That(stats.Wins, Is.EqualTo(outcome == "W" ? 1 : 0));
        Assert.That(stats.Losses, Is.EqualTo(outcome == "L" ? 1 : 0));
        Assert.That(await repo.GetOutcomesByUserId(player), Is.EqualTo(new[] { outcome }));
        Assert.That((await repo.GetHeadToHead(player, other)).TotalMatches, Is.EqualTo(1));
    }

    private static Task SwapWinner(BracketTestHarness h, ApplicationContext ctx, Guid tournamentId, Guid outgoing, Guid incoming)
    {
        var loc = new LocalizationServiceFactory().CreateService();
        var factory = new TestUnitOfWorkFactory(ctx, loc);
        var auth = new TournamentAuthorizationService(factory, h.UserContext, loc, h.Cache, null!);
        var badge = new BadgeService(factory, h.UserContext, loc, Mock.Of<IHubContext<UserHub>>(),
            new BadgeRefreshQueue(Mock.Of<IServiceScopeFactory>(), NullLogger<BadgeRefreshQueue>.Instance));
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        // The player has won the semifinal and still has the final to play.
        config["Tournaments:ParticipantSwapMaxPlayedPercent"] = "75";
        var service = new TournamentParticipantService(factory, null!, loc, null!, null!, null!, h.UserContext,
            h.Cache, auth, badge, h.Notifications, config);
        return service.SwapParticipant(tournamentId, new ParticipantSwapRequest
        {
            OutgoingUserId = outgoing, IncomingUserId = incoming,
        });
    }

    private static BracketService ResultService(BracketTestHarness h, ApplicationContext context)
    {
        var loc = new LocalizationServiceFactory().CreateService();
        var factory = new TestUnitOfWorkFactory(context, loc);
        var auth = new TournamentAuthorizationService(factory, h.UserContext, loc, h.Cache, null!);
        var badge = new BadgeService(factory, h.UserContext, loc, Mock.Of<IHubContext<UserHub>>(),
            new BadgeRefreshQueue(Mock.Of<IServiceScopeFactory>(), NullLogger<BadgeRefreshQueue>.Instance));
        return new BracketService(factory, h.UserContext, loc, null!, h.Cache, h.Notifications,
            auth, badge, null!, null!, null!, Mock.Of<IDiscordDmService>(),
            Options.Create(new ShareLinksConfig()), null!);
    }

    private static TestApplicationContext Intercepted(BracketTestHarness h, IInterceptor interceptor)
    {
        using var context = h.ReadContext();
        return new TestApplicationContext(new DbContextOptionsBuilder<TestApplicationContext>()
            .UseSqlite(context.Database.GetDbConnection()).AddInterceptors(interceptor).Options);
    }

    // Holds the request at its first advancement-lock call.
    private sealed class ResultGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_lock("))
            {
                Entered.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    // Holds the request at the start of its transaction.
    private sealed class TransactionGate : DbTransactionInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }
}
