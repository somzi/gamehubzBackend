using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.Data.Context;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>
/// Changing an early result reopens the bracket below it. The matches played there were still played:
/// same ID, result and players in both histories, while open copies take their places in the bracket.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class CascadeKeepsPlayedMatchesTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private sealed record Played(Guid Id, Guid Home, Guid Away, int HomeScore, int AwayScore, string? Games);

    private static Dictionary<Guid, Played> Snapshot(BracketTestHarness h, Guid tid)
    {
        var users = h.Participants(tid).ToDictionary(p => p.Id!.Value, p => p.UserId!.Value);
        return h.Matches(tid)
            .Where(m => m.Status == MatchStatus.Completed && m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue)
            .ToDictionary(m => m.Id!.Value, m => new Played(m.Id!.Value, m.HomeUserId ?? users[m.HomeParticipantId!.Value],
                m.AwayUserId ?? users[m.AwayParticipantId!.Value], m.HomeUserScore!.Value, m.AwayUserScore!.Value, m.GamesJson));
    }

    private static List<MatchEntity> Annulled(BracketTestHarness h, Guid tid)
    {
        using var context = h.ReadContext();
        return context.Set<MatchEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TournamentId == tid && m.AnnulledOn != null).ToList();
    }

    private static async Task PlayAllAsync(BracketTestHarness h, Guid tid, bool homeWins = true)
    {
        for (int guard = 0; guard < 60; guard++)
        {
            await using (var context = h.ReadContext())
            {
                await context.Set<MatchEntity>().Where(m => m.TournamentId == tid && m.RoundOpenAt != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.RoundOpenAt, (DateTime?)null));
            }

            var next = h.Matches(tid)
                .Where(m => m.IsUnreportedFixture && m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue)
                .OrderBy(m => m.RoundNumber).ThenBy(m => m.MatchOrder).FirstOrDefault();
            if (next == null) return;
            await h.NewService().UpdateMatchResult(homeWins
                ? Result(tid, next.Id!.Value, 2, 0) : Result(tid, next.Id!.Value, 0, 1));
        }

        Assert.Fail("The bracket never finished.");
    }

    private async Task<(BracketTestHarness H, Guid Tournament)> FinishedAsync(TournamentFormat format, int players, bool thirdPlace = false, bool lowerWins = false)
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(format, players, hasThirdPlaceMatch: thirdPlace);
        if (format == TournamentFormat.DoubleElimination) await h.NewService().GenerateDoubleEliminationBracket(tid);
        else await h.NewService().GenerateSingleEliminationBracket(tid);
        await PlayAllAsync(h, tid, homeWins: !lowerWins);
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Completed));
        return (h, tid);
    }

    private static async Task AssertKeptAsync(BracketTestHarness h, Guid tid, IEnumerable<Played> played)
    {
        await using var context = h.ReadContext();
        foreach (var p in played)
        {
            var row = await context.Set<MatchEntity>().IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Id == p.Id);
            Assert.That((row.Status, row.HomeUserId, row.AwayUserId, row.HomeUserScore, row.AwayUserScore, row.GamesJson), Is.EqualTo(
                (MatchStatus.Completed, (Guid?)p.Home, (Guid?)p.Away, (int?)p.HomeScore, (int?)p.AwayScore, p.Games)));
            await AssertBothProfilesAsync(h, p.Id, p.Home, p.Away, p.HomeScore, p.AwayScore);
        }

        // No live match may still lead into one that left the bracket.
        var live = h.Matches(tid);
        var ids = live.Select(m => m.Id).ToHashSet();
        Assert.That(live.SelectMany(m => new[] { m.NextMatchId, m.NextMatchLoserBracketId }).Where(id => id != null).Distinct(), Is.SubsetOf(ids));
    }

    [TestCase(TournamentFormat.SingleElimination, 8, true, false)]
    [TestCase(TournamentFormat.SingleElimination, 8, true, true)]
    [TestCase(TournamentFormat.DoubleElimination, 4, false, false)]
    [TestCase(TournamentFormat.DoubleElimination, 4, false, true)]
    [TestCase(TournamentFormat.DoubleElimination, 8, false, false)]
    public async Task Cascade_KeepsEveryPlayedMatch_AndTheBracketCanBeFinishedAgain(
        TournamentFormat format, int players, bool thirdPlace, bool edit)
    {
        var (h, tid) = await FinishedAsync(format, players, thirdPlace);
        var before = Snapshot(h, tid);
        int size = h.Matches(tid).Count;
        var target = h.Matches(tid).Where(m => m.RoundNumber == 1 && m.IsUpperBracket).OrderBy(m => m.MatchOrder).First();

        if (edit) await h.NewService().UpdateMatchResult(Result(tid, target.Id!.Value, 0, 3, cascade: true));
        else await h.NewService().RevertMatchResult(target.Id!.Value, cascade: true);

        var annulled = Annulled(h, tid);
        Assert.That(annulled, Is.Not.Empty);
        Assert.That(h.Matches(tid), Has.Count.EqualTo(size), "every slot of the bracket is still there, once");
        await AssertKeptAsync(h, tid, before.Values.Where(p => p.Id != target.Id));
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.InProgress));

        await PlayAllAsync(h, tid, homeWins: false);
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Completed));
        await AssertKeptAsync(h, tid, before.Values.Where(p => p.Id != target.Id).Concat(Snapshot(h, tid).Values.Where(p => !before.ContainsKey(p.Id))));
        Assert.That(Annulled(h, tid), Has.Count.EqualTo(annulled.Count));
    }

    // The reset final exists only because of the first one, so reopening removes it from the bracket.
    [Test]
    public async Task Cascade_KeepsAPlayedGrandFinalReset()
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.DoubleElimination, 4);
        await h.NewService().GenerateDoubleEliminationBracket(tid);
        while (h.Matches(tid).Where(m => m.IsUnreportedFixture && m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue)
            .OrderBy(m => m.RoundNumber).FirstOrDefault() is { } next)
        {
            bool grandFinal = next.Stage == MatchStage.GrandFinal;
            await using (var context = h.ReadContext())
            {
                await context.Set<MatchEntity>().Where(m => m.Id == next.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.RoundOpenAt, (DateTime?)null));
            }
            await h.NewService().UpdateMatchResult(grandFinal ? Result(tid, next.Id!.Value, 0, 1) : Result(tid, next.Id!.Value, 2, 0));
        }

        var before = Snapshot(h, tid);
        var reset = h.Matches(tid).Single(m => m.Stage == MatchStage.GrandFinalReset);
        var first = h.Matches(tid).Where(m => m.RoundNumber == 1 && m.IsUpperBracket).OrderBy(m => m.MatchOrder).First();
        await using (var context = h.ReadContext())
        {
            context.Add(new MatchChatEntity { Id = Guid.NewGuid(), MatchId = reset.Id, UserId = before[reset.Id!.Value].Home, Content = "gg", CreatedOn = DateTime.UtcNow });
            context.Add(new MatchEvidenceEntity { Id = Guid.NewGuid(), MatchId = reset.Id, Url = "https://example.invalid/x.png" });
            await context.SaveChangesAsync();
        }

        await h.NewService().RevertMatchResult(first.Id!.Value, cascade: true);

        Assert.That(h.Matches(tid).Any(m => m.Stage == MatchStage.GrandFinalReset), Is.False);
        await AssertKeptAsync(h, tid, before.Values.Where(p => p.Id != first.Id));
        await using (var context = h.ReadContext())
        {
            Assert.That(await context.Set<MatchChatEntity>().CountAsync(c => c.MatchId == reset.Id), Is.EqualTo(1));
            Assert.That(await context.Set<MatchEvidenceEntity>().CountAsync(c => c.MatchId == reset.Id), Is.EqualTo(1));
        }

        await PlayAllAsync(h, tid);
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Completed));
    }

    // A correction of the final waits while the cascade takes that final out of the bracket, and the reverse.
    [TestCase(true)]
    [TestCase(false)]
    public async Task Cascade_AndACorrectionBelowIt_KeepOneConsistentResult(bool cascadeFirst)
    {
        var (h, tid) = await FinishedAsync(TournamentFormat.SingleElimination, 4);
        var before = Snapshot(h, tid);
        var semi = h.Matches(tid).Where(m => m.RoundNumber == 1).OrderBy(m => m.MatchOrder).First();
        var final = before[semi.NextMatchId!.Value];
        Task Cascade() => h.NewService().RevertMatchResult(semi.Id!.Value, cascade: true);
        Task Correct() => h.NewService().UpdateMatchResult(Result(tid, final.Id, 5, 4));

        var refusal = cascadeFirst ? await RaceAsync(h, Correct, Cascade) : await RaceAsync(h, Cascade, Correct);

        if (cascadeFirst) Assert.That(refusal, Is.Not.Null);
        else Assert.That(refusal, Is.Null);
        var kept = cascadeFirst ? final : final with { HomeScore = 5, AwayScore = 4 };
        await using var context = h.ReadContext();
        var row = await context.Set<MatchEntity>().IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Id == final.Id);
        Assert.That(row.AnnulledOn, Is.Not.Null);
        await AssertBothProfilesAsync(h, final.Id, kept.Home, kept.Away, kept.HomeScore, kept.AwayScore);
        Assert.That(h.Matches(tid).Count(m => m.RoundNumber == 2), Is.EqualTo(1));
    }

    [Test]
    public async Task History_MarksAnnulledMatches_AndTheOldFixtureTakesNoMoreWrites()
    {
        var (h, tid) = await FinishedAsync(TournamentFormat.SingleElimination, 4);
        var before = Snapshot(h, tid);
        var semi = h.Matches(tid).Where(m => m.RoundNumber == 1).OrderBy(m => m.MatchOrder).First();
        var final = before[semi.NextMatchId!.Value];
        await h.NewService().RevertMatchResult(semi.Id!.Value, cascade: true);

        await using var context = h.ReadContext();
        var history = await Matches(context).GetLastMatchesByUserId(final.Away, 10, 0);
        Assert.That(history.Single(m => m.MatchId == final.Id).IsAnnulled, Is.True);
        Assert.That(history.Where(m => m.MatchId != final.Id).All(m => !m.IsAnnulled), Is.True);
        Assert.That(await RefusalAsync(h.NewService().UpdateMatchResult(Result(tid, final.Id, 9, 0))), Is.Not.Null);
        Assert.That(await RefusalAsync(h.NewService().RevertMatchResult(final.Id, cascade: true)), Is.Not.Null);
        await AssertBothProfilesAsync(h, final.Id, final.Home, final.Away, final.HomeScore, final.AwayScore);
    }
}
