using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>A played match belongs to the two people who played it, whatever later happens to their entries.</summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class PlayedMatchAttributionTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private sealed record Setup(BracketTestHarness H, Guid Tournament, MatchEntity Match, Guid Home, Guid Away, Guid Newcomer)
    {
        public Guid Id => Match.Id!.Value;

        public Task Swap() => H.NewTournamentParticipantService().SwapParticipant(
            Tournament, new ParticipantSwapRequest { OutgoingUserId = Home, IncomingUserId = Newcomer });
    }

    private async Task<Setup> LeagueAsync(bool played = true, bool legacy = false)
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 6);
        await h.NewService().GenerateLeagueTournament(tid);
        var match = h.Matches(tid).First(m => m.RoundNumber == 1);
        var newcomer = Guid.NewGuid();
        await SeedUsersAsync(h, newcomer);
        await using (var context = h.ReadContext())
        {
            context.Add(new UserHubEntity
            {
                Id = Guid.NewGuid(), UserId = newcomer, HubId = h.Tournament(tid).HubId!.Value, HubRole = HubRole.HubExclusive,
            });
            await context.SaveChangesAsync();
        }

        if (played) await h.NewService().UpdateMatchResult(Result(tid, match.Id!.Value, 2, 0));
        if (legacy) await ForgetPlayersAsync(h, match.Id!.Value);
        return new Setup(h, tid, match,
            h.ParticipantUserId(match.HomeParticipantId!.Value), h.ParticipantUserId(match.AwayParticipantId!.Value), newcomer);
    }

    // What a result entered before 4.3.0 looks like until migration 104 runs.
    private static async Task ForgetPlayersAsync(BracketTestHarness h, Guid matchId)
    {
        await using var context = h.ReadContext();
        await context.Set<MatchEntity>().Where(m => m.Id == matchId).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.HomeUserId, (Guid?)null).SetProperty(m => m.AwayUserId, (Guid?)null));
    }

    private static async Task RemoveEntryAsync(BracketTestHarness h, Guid participantId)
    {
        await using var context = h.ReadContext();
        await context.Set<TournamentParticipantEntity>().Where(p => p.Id == participantId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RemovedEntry_KeepsTheMatchForBothPlayers(bool legacy)
    {
        var s = await LeagueAsync(legacy: legacy);
        Assert.That(s.H.Match(s.Id).HomeUserId, legacy ? Is.Null : Is.EqualTo(s.Home));

        await RemoveEntryAsync(s.H, s.Match.HomeParticipantId!.Value);
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
        await RemoveEntryAsync(s.H, s.Match.AwayParticipantId!.Value);
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);

        await using var context = s.H.ReadContext();
        var board = await new TestUnitOfWorkFactory(context, new Factories.LocalizationServiceFactory().CreateService())
            .CreateAppUnitOfWork().HubRepository.GetHubLeaderboard(s.H.Tournament(s.Tournament).HubId!.Value);
        Assert.That(board.Where(x => x.UserId == s.Home || x.UserId == s.Away).Select(x => x.TotalMatches), Is.EqualTo(new[] { 1, 1 }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RemovedTournament_KeepsTheMatchInHistoryAndStatistics(bool legacy)
    {
        var s = await LeagueAsync(legacy: legacy);
        await using (var context = s.H.ReadContext())
        {
            await context.Set<TournamentEntity>().Where(t => t.Id == s.Tournament)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.IsDeleted, true));
        }

        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
    }

    [Test]
    public async Task PlayedEntry_CannotBeDeletedOrReassigned()
    {
        var s = await LeagueAsync();
        Guid entry = s.Match.HomeParticipantId!.Value;

        Assert.ThrowsAsync<BusinessRuleException>(() => s.H.NewTournamentParticipantService().DeleteEntity(entry));
        Assert.ThrowsAsync<BusinessRuleException>(() => s.H.NewTournamentParticipantService().SaveEntity(
            new TournamentParticipantPost { Id = entry, TournamentId = s.Tournament, UserId = s.Newcomer }));

        Assert.That(s.H.ParticipantUserId(entry), Is.EqualTo(s.Home));
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
        await AssertEmptyProfileAsync(s.H, s.Newcomer);
    }

    // Both orders of an entry deletion meeting the result of one of its matches.
    [TestCase(true)]
    [TestCase(false)]
    public async Task EntryDeletion_AndAResult_NeverLeaveAMatchWithoutItsPlayer(bool resultFirst)
    {
        var s = await LeagueAsync(played: false);
        Task Delete() => s.H.NewTournamentParticipantService().DeleteEntity(s.Match.HomeParticipantId!.Value);
        Task Play() => s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0));

        var refusal = resultFirst ? await RaceAsync(s.H, Delete, Play) : await RaceAsync(s.H, Play, Delete);

        Assert.That(refusal, Is.Not.Null);
        if (resultFirst) await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
        else Assert.That(s.H.Match(s.Id).IsUnreportedFixture, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Swap_WithTheOpponentsEntryRemoved_LeavesTheMatchToThePlayerWhoPlayedIt(bool legacy)
    {
        var s = await LeagueAsync(legacy: legacy);
        await RemoveEntryAsync(s.H, s.Match.AwayParticipantId!.Value);

        await s.Swap();

        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
        await AssertEmptyProfileAsync(s.H, s.Newcomer);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AfterASwap_TheResultIsCorrectedInPlace_ButNotDeleted(bool legacy)
    {
        var s = await LeagueAsync(legacy: legacy);
        await s.Swap();

        Assert.ThrowsAsync<BusinessRuleException>(() => s.H.NewService().RevertMatchResult(s.Id));
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);

        // Even turned around, it is still the outgoing player's match.
        await s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 1, 3));
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 1, 3);
        await AssertEmptyProfileAsync(s.H, s.Newcomer);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Swap_AndAResultEnteredAtTheSameTime_CreditTheOutgoingPlayerOrNobody(bool resultFirst)
    {
        var s = await LeagueAsync(played: false);
        Task Play() => s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0));

        var refusal = resultFirst ? await RaceAsync(s.H, s.Swap, Play) : await RaceAsync(s.H, Play, s.Swap);

        await AssertEmptyProfileAsync(s.H, s.Newcomer);
        if (resultFirst)
        {
            Assert.That(refusal, Is.Null);
            await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
        }
        else
        {
            Assert.That(refusal, Is.Not.Null);
            Assert.That(s.H.Match(s.Id).IsUnreportedFixture, Is.True);
        }
    }

    // Nothing was played under the no-show, so a result entered later is the newcomer's own.
    [Test]
    public async Task ResultReplacingANoShowAfterASwap_BelongsToTheNewcomer()
    {
        var s = await LeagueAsync(played: false);
        await s.H.NewService().ApplyDoubleWalkover(s.Id);
        await s.Swap();

        await s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 2, 1));

        await AssertBothProfilesAsync(s.H, s.Id, s.Newcomer, s.Away, 2, 1);
        await AssertEmptyProfileAsync(s.H, s.Home);
    }

    [Test]
    public async Task DeletedResult_WithoutASwap_CanBeEnteredAgainForTheSamePlayers()
    {
        var s = await LeagueAsync();
        await s.H.NewService().RevertMatchResult(s.Id);
        await AssertEmptyProfileAsync(s.H, s.Home);
        await AssertEmptyProfileAsync(s.H, s.Away);

        await s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 0, 1));
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 0, 1);
    }

    [Test]
    public async Task Migration104_StoresBothPlayers_IncludingRemovedEntries()
    {
        if (!UsesPostgres) Assert.Ignore("Runs the PostgreSQL statement of the migration.");
        var s = await LeagueAsync(legacy: true);
        await RemoveEntryAsync(s.H, s.Match.HomeParticipantId!.Value);
        // The statement exactly as the migration will run it.
        var source = await File.ReadAllTextAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "Fixtures", "Migration_00104_Backfill_Solo_Match_Players.cs"));
        var sql = source.Split("\"\"\"")[1];

        await using (var context = s.H.ReadContext())
        {
            await context.Database.ExecuteSqlRawAsync(sql);
        }

        var row = s.H.Match(s.Id);
        Assert.That((row.HomeUserId, row.AwayUserId), Is.EqualTo(((Guid?)s.Home, (Guid?)s.Away)));
        Assert.That(s.H.Matches(s.Tournament).Where(m => m.Id != s.Id).All(m => m.HomeUserId == null && m.AwayUserId == null));
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, 2, 0);
    }
}
