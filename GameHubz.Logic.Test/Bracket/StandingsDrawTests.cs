using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>
/// A bracket drawn from a Swiss table follows that table: its results are locked once it is drawn, and
/// resetting it lets the organizer correct any round and draw again.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class StandingsDrawTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private static List<MatchEntity> InStage(BracketTestHarness h, Guid tid, params StageType[] types)
    {
        var ids = h.Stages(tid).Where(s => types.Contains(s.Type)).Select(s => s.Id).ToHashSet();
        return h.Matches(tid).Where(m => ids.Contains(m.TournamentStageId)).OrderBy(m => m.RoundNumber).ThenBy(m => m.MatchOrder).ToList();
    }

    private static List<MatchEntity> Bracket(BracketTestHarness h, Guid tid) => InStage(h, tid, StageType.PlayIn,
        StageType.SingleEliminationBracket, StageType.DoubleEliminationWinnersBracket, StageType.DoubleEliminationLosersBracket);

    private static async Task PlayAsync(BracketTestHarness h, Guid tid, params StageType[] types)
    {
        for (int guard = 0; guard < 60; guard++)
        {
            await using (var context = h.ReadContext())
                await context.Set<MatchEntity>().Where(m => m.TournamentId == tid && m.RoundOpenAt != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.RoundOpenAt, (DateTime?)null));
            var next = InStage(h, tid, types).FirstOrDefault(m => m.IsUnreportedFixture && m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue);
            if (next == null) return;
            await h.NewService().UpdateMatchResult(Result(tid, next.Id!.Value, 2, 0));
        }

        Assert.Fail("The stage never finished.");
    }

    private async Task<(BracketTestHarness H, Guid Tid)> DrawnAsync(int players, int qualifiers, int direct, KnockoutEliminationType type = KnockoutEliminationType.Single)
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.Swiss, players, swissRoundsCount: 2,
            swissKnockoutQualifiers: qualifiers, swissDirectQualifiers: direct, knockoutEliminationType: type);
        await h.NewService().GenerateSwissTournament(tid);
        await PlayAsync(h, tid, StageType.Swiss);
        Assert.That(Bracket(h, tid), Is.Not.Empty, "precondition: drawn");
        return (h, tid);
    }

    [TestCase(8, 4, 4, KnockoutEliminationType.Single, 1)]
    [TestCase(8, 4, 4, KnockoutEliminationType.Single, 2)]
    [TestCase(8, 4, 4, KnockoutEliminationType.Double, 2)]
    [TestCase(8, 4, 2, KnockoutEliminationType.Single, 1)]
    [TestCase(8, 4, 2, KnockoutEliminationType.Double, 2)]
    public async Task DrawnBracket_LocksSwissResults_UntilItIsReset(int players, int qualifiers, int direct, KnockoutEliminationType type, int round)
    {
        var (h, tid) = await DrawnAsync(players, qualifiers, direct, type);
        var played = InStage(h, tid, StageType.Swiss).First(m => m.RoundNumber == round);
        var id = played.Id!.Value;
        var drawn = Bracket(h, tid).Select(m => m.Id).ToList();

        foreach (var cascade in new[] { false, true })
        {
            Assert.That((await RefusalAsync(h.NewService().UpdateMatchResult(Result(tid, id, 0, 5, cascade))))?.Message, Does.Contain("Swiss"));
            Assert.That((await RefusalAsync(h.NewService().RevertMatchResult(id, cascade)))?.Message, Does.Contain("Swiss"));
        }

        Assert.That(h.Match(id).HomeUserScore, Is.EqualTo(2));
        await h.NewService().ResetKnockoutStage(tid);
        Assert.That(Bracket(h, tid), Is.Empty);

        await h.NewService().UpdateMatchResult(Result(tid, id, 0, 5));

        var redrawn = Bracket(h, tid);
        Assert.That(redrawn, Has.Count.EqualTo(drawn.Count), "drawn again from the corrected table");
        Assert.That(redrawn.Select(m => m.Id).Intersect(drawn), Is.Empty);
        var byPoints = h.Participants(tid).OrderByDescending(p => p.Points).ToList();
        Assert.That(h.Participants(tid).Single(p => p.Seed == 1).Points, Is.EqualTo(byPoints[0].Points));
        await AssertBothProfilesAsync(h, id, played.HomeUserId!.Value, played.AwayUserId!.Value, 0, 5);
    }

    [Test]
    public async Task DeletedSwissResult_KeepsTheDrawWaiting_ThenTheOrganizerCanDraw()
    {
        var (h, tid) = await DrawnAsync(8, 4, 4);
        var first = InStage(h, tid, StageType.Swiss).First(m => m.RoundNumber == 1);
        await h.NewService().ResetKnockoutStage(tid);
        await h.NewService().RevertMatchResult(first.Id!.Value);

        await h.NewService().DrawKnockoutFromGroups(tid);
        Assert.That(Bracket(h, tid), Is.Empty, "the table is not final yet");
        var last = InStage(h, tid, StageType.Swiss).Last(m => m.RoundNumber == 2);
        await h.NewService().UpdateMatchResult(Result(tid, last.Id!.Value, 3, 0));
        Assert.That(Bracket(h, tid), Is.Empty);

        await h.NewService().UpdateMatchResult(Result(tid, first.Id!.Value, 1, 0));
        Assert.That(Bracket(h, tid), Is.Not.Empty);

        await h.NewService().ResetKnockoutStage(tid);
        await h.NewService().DrawKnockoutFromGroups(tid);
        Assert.That(Bracket(h, tid), Is.Not.Empty);
    }

    // A no-show is part of the table the bracket was drawn from, exactly like a score.
    [TestCase(TournamentFormat.Swiss)]
    [TestCase(TournamentFormat.GroupStageWithKnockout)]
    public async Task DrawnBracket_LocksNoShowsToo_AndPlayedKnockoutMatchesStay(TournamentFormat format)
    {
        var h = NewHarness();
        Guid tid;
        StageType table;
        if (format == TournamentFormat.Swiss)
        {
            table = StageType.Swiss;
            tid = await h.SeedSoloTournamentAsync(format, 8, swissRoundsCount: 1, swissKnockoutQualifiers: 4, swissDirectQualifiers: 4);
            await h.NewService().GenerateSwissTournament(tid);
        }
        else
        {
            table = StageType.GroupStage;
            tid = await h.SeedSoloTournamentAsync(format, 8);
            await h.NewService().GenerateGroupStageWithKnockout(tid, numberOfGroups: 2, qualifiersPerGroup: 2);
        }

        var missed = InStage(h, tid, table).First();
        await h.NewService().ApplyDoubleWalkover(missed.Id!.Value);
        await PlayAsync(h, tid, table);
        Assert.That(h.Match(missed.Id.Value).Status, Is.EqualTo(MatchStatus.NoShow));
        var field = Bracket(h, tid).Where(m => m.RoundNumber == 1).ToList();
        Assert.That(field, Is.Not.Empty, "precondition: drawn");
        await using (var context = h.ReadContext())
            await context.Set<MatchEntity>().Where(m => m.TournamentId == tid).ExecuteUpdateAsync(s => s.SetProperty(m => m.RoundOpenAt, (DateTime?)null));
        var knockout = field[0];
        await h.NewService().UpdateMatchResult(Result(tid, knockout.Id!.Value, 3, 1));

        Assert.That(await RefusalAsync(h.NewService().UpdateMatchResult(Result(tid, missed.Id.Value, 9, 0))), Is.Not.Null);

        Assert.That(h.Match(missed.Id.Value).Status, Is.EqualTo(MatchStatus.NoShow));
        var played = h.Match(knockout.Id.Value);
        await AssertBothProfilesAsync(h, knockout.Id.Value, played.HomeUserId!.Value, played.AwayUserId!.Value, 3, 1);
        Assert.That(Bracket(h, tid).Where(m => m.RoundNumber == 1).Select(m => (m.Id, m.HomeParticipantId, m.AwayParticipantId)),
            Is.EqualTo(field.Select(m => (m.Id, m.HomeParticipantId, m.AwayParticipantId))));
    }

    [Test]
    public async Task Reset_RefusesOnceAPlayInMatchWasPlayed()
    {
        var (h, tid) = await DrawnAsync(8, 4, 2);
        var playIn = InStage(h, tid, StageType.PlayIn).First();
        await using (var context = h.ReadContext())
            await context.Set<MatchEntity>().Where(m => m.Id == playIn.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.RoundOpenAt, (DateTime?)null));
        await h.NewService().UpdateMatchResult(Result(tid, playIn.Id!.Value, 1, 0));

        Assert.That(await RefusalAsync(h.NewService().ResetKnockoutStage(tid)), Is.Not.Null);
        Assert.That(h.Match(playIn.Id.Value).Status, Is.EqualTo(MatchStatus.Completed));
    }

    // Without a bracket the winner comes straight off the table, whichever round is corrected.
    [Test]
    public async Task PlainSwiss_FinishesAgainAfterAnEarlierResultIsCorrected()
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.Swiss, 4, swissRoundsCount: 2);
        await h.NewService().GenerateSwissTournament(tid);
        await PlayAsync(h, tid, StageType.Swiss);
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Completed));
        var first = InStage(h, tid, StageType.Swiss).First();

        await h.NewService().RevertMatchResult(first.Id!.Value);
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.InProgress));
        await h.NewService().UpdateMatchResult(Result(tid, first.Id.Value, 0, 9));

        var after = h.Tournament(tid);
        Assert.That(after.Status, Is.EqualTo(TournamentStatus.Completed));
        var top = h.Participants(tid).OrderByDescending(p => p.Points).First().Points;
        Assert.That(h.Participants(tid).Single(p => p.UserId == after.WinnerUserId).Points, Is.EqualTo(top));
    }

    // A correction read before the final Swiss result drew the bracket must not slip in behind it.
    [Test]
    public async Task Correction_WaitingWhileTheBracketIsDrawn_IsRefused()
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.Swiss, 4, swissRoundsCount: 1, swissKnockoutQualifiers: 2, swissDirectQualifiers: 2);
        await h.NewService().GenerateSwissTournament(tid);
        var round = InStage(h, tid, StageType.Swiss);
        await h.NewService().UpdateMatchResult(Result(tid, round[0].Id!.Value, 2, 0));

        var refusal = await RaceAsync(h,
            late: () => h.NewService().UpdateMatchResult(Result(tid, round[0].Id!.Value, 0, 4)),
            winner: () => h.NewService().UpdateMatchResult(Result(tid, round[1].Id!.Value, 1, 0)));

        Assert.That(refusal, Is.Not.Null);
        Assert.That(Bracket(h, tid), Is.Not.Empty);
        foreach (var (m, home) in new[] { (round[0], 2), (round[1], 1) })
        {
            var row = h.Match(m.Id!.Value);
            await AssertBothProfilesAsync(h, m.Id.Value, row.HomeUserId!.Value, row.AwayUserId!.Value, home, 0);
        }
    }

    // The tournament's own Best-of moved while a report waited: a Bo1 score is not a Bo3 result.
    [TestCase(false)]
    [TestCase(true)]
    public async Task InheritedFormat_ChangedWhileAReportWaits_RefusesIt(bool approval)
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 2, requireResultApproval: approval);
        await h.NewService().GenerateLeagueTournament(tid);
        var match = h.Matches(tid).First();
        var home = h.Participants(tid).Single(p => p.Id == match.HomeParticipantId).UserId!.Value;
        if (approval) await h.DenyManageFor(home, tid);

        var refusal = await RaceAsync(h,
            late: () => (approval ? h.NewServiceAsUser(home) : h.NewService()).UpdateMatchResult(Result(tid, match.Id!.Value, 1, 0)),
            winner: async () =>
            {
                await using var context = h.ReadContext();
                await context.Set<TournamentEntity>().Where(t => t.Id == tid).ExecuteUpdateAsync(s => s.SetProperty(t => t.BestOf, 3));
            });

        Assert.That(refusal, Is.Not.Null);
        var row = h.Match(match.Id!.Value);
        Assert.That((row.HomeUserScore, row.ProposedByUserId, row.BestOf), Is.EqualTo(((int?)null, (Guid?)null, (int?)null)));
    }
}
