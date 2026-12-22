using System;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>
/// A 1:1 team tie waits for its decider. When a correction makes it 2:0 there is nothing left to
/// decide: the tie closes on the games really played and the unplayed decider goes away.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class SpareDeciderTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private sealed record Tie(BracketTestHarness H, Guid Tid, Guid Fixture, MatchEntity Won, MatchEntity Lost, MatchEntity Decider);

    private async Task<Tie> WithDeciderAsync()
    {
        var h = NewHarness();
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.SingleElimination, 2, 2);
        var users = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        await SeedUsersAsync(h, users);
        var teams = h.Participants(tid);
        await h.SeedTeamRosterAsync(teams[0].TeamId!.Value, tid, users[0], users[1]);
        await h.SeedTeamRosterAsync(teams[1].TeamId!.Value, tid, users[2], users[3]);
        await h.NewService().GenerateTeamSingleEliminationBracket(tid);
        var fixture = h.TeamMatches(tid).Single().Id!.Value;
        var games = h.Matches(tid).OrderBy(m => m.MatchOrder).ToList();
        await h.NewService().UpdateMatchResult(Result(tid, games[0].Id!.Value, 1, 0));
        await h.NewService().UpdateMatchResult(Result(tid, games[1].Id!.Value, 0, 1));
        await NominateAsync(h, fixture, users[0]);
        var decider = await NominateAsync(h, fixture, users[2]);
        return new Tie(h, tid, fixture, h.Match(games[0].Id!.Value), h.Match(games[1].Id!.Value), h.Match(decider!.Value));
    }

    private static async Task<Guid?> NominateAsync(BracketTestHarness h, Guid fixture, Guid user) =>
        (await h.NewTeamMatchServiceAsUser(BracketTestHarness.OwnerUserId)
            .SubmitRepresentative(fixture, new SubmitRepresentativeRequest { UserId = user })).TieBreakMatchId;

    private static Task AssertGameAsync(Tie t, MatchEntity game, int home, int away) =>
        AssertBothProfilesAsync(t.H, game.Id!.Value, game.HomeUserId!.Value, game.AwayUserId!.Value, home, away);

    [Test]
    public async Task CorrectionThatSettlesTheTie_RemovesTheUnplayedDecider()
    {
        var t = await WithDeciderAsync();

        await t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Lost.Id!.Value, 3, 1));

        var tie = t.H.TeamMatches(t.Tid).Single();
        Assert.That((tie.Status, tie.WinnerTeamParticipantId), Is.EqualTo((TeamMatchStatus.Completed, tie.HomeTeamParticipantId)));
        Assert.That(t.H.Tournament(t.Tid).Status, Is.EqualTo(TournamentStatus.Completed));
        Assert.That(t.H.Matches(t.Tid).Any(m => m.Id == t.Decider.Id), Is.False);
        await AssertGameAsync(t, t.Won, 1, 0);
        await AssertGameAsync(t, t.Lost, 3, 1);

        // Level again: the captains nominate afresh, and that decider settles it.
        await t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Lost.Id!.Value, 0, 2));
        tie = t.H.TeamMatches(t.Tid).Single();
        Assert.That((tie.Status, tie.HomeTeamRepresentativeUserId, tie.AwayTeamRepresentativeUserId),
            Is.EqualTo((TeamMatchStatus.TieBreakRequired, (Guid?)null, (Guid?)null)));
        Assert.That(await NominateAsync(t.H, t.Fixture, t.Decider.AwayUserId!.Value), Is.Null);
        var next = await NominateAsync(t.H, t.Fixture, t.Decider.HomeUserId!.Value);
        await t.H.NewService().UpdateMatchResult(Result(t.Tid, next!.Value, 0, 1));
        tie = t.H.TeamMatches(t.Tid).Single();
        Assert.That(tie.WinnerTeamParticipantId, Is.EqualTo(tie.AwayTeamParticipantId));
        await AssertGameAsync(t, t.H.Match(next.Value), 0, 1);
        await AssertGameAsync(t, t.Lost, 0, 2);
    }

    [Test]
    public async Task CorrectionThatLeavesItLevel_KeepsTheDecider()
    {
        var t = await WithDeciderAsync();
        await t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Lost.Id!.Value, 1, 4));
        Assert.That(t.H.Match(t.Decider.Id!.Value).Status, Is.EqualTo(MatchStatus.Pending));
        Assert.That(t.H.TeamMatches(t.Tid).Single().Status, Is.EqualTo(TeamMatchStatus.Pending));
    }

    [Test]
    public async Task DeciderWithEvidence_IsNeverRemoved()
    {
        var t = await WithDeciderAsync();
        await using (var context = t.H.ReadContext())
        {
            context.Add(new MatchEvidenceEntity { Id = Guid.NewGuid(), MatchId = t.Decider.Id, Url = "https://example.invalid/x.png" });
            await context.SaveChangesAsync();
        }

        await t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Lost.Id!.Value, 3, 1));
        await t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Decider.Id!.Value, 0, 1));

        var tie = t.H.TeamMatches(t.Tid).Single();
        Assert.That((tie.Status, tie.WinnerTeamParticipantId), Is.EqualTo((TeamMatchStatus.Completed, tie.HomeTeamParticipantId)));
        await AssertGameAsync(t, t.Decider, 0, 1);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CorrectionAndDeciderResult_Together_LoseNoPlayedGame(bool deciderFirst)
    {
        var t = await WithDeciderAsync();
        Task Correct() => t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Lost.Id!.Value, 3, 1));
        Task Decide() => t.H.NewService().UpdateMatchResult(Result(t.Tid, t.Decider.Id!.Value, 0, 1));

        var refusal = deciderFirst ? await RaceAsync(t.H, Correct, Decide) : await RaceAsync(t.H, Decide, Correct);

        await AssertGameAsync(t, t.Won, 1, 0);
        await AssertGameAsync(t, t.Lost, 3, 1);
        var tie = t.H.TeamMatches(t.Tid).Single();
        Assert.That((tie.Status, tie.WinnerTeamParticipantId), Is.EqualTo((TeamMatchStatus.Completed, tie.HomeTeamParticipantId)));
        if (deciderFirst)
        {
            Assert.That(refusal, Is.Null);
            await AssertGameAsync(t, t.Decider, 0, 1);
        }
        else
        {
            Assert.That(refusal, Is.Not.Null, "the reporter hears that the game is gone");
        }
    }
}
