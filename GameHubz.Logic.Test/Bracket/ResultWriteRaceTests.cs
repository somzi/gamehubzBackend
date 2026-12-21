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
/// A request that read the match before its result was confirmed must never write that old row back:
/// the match would return to Pending and leave both profiles.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class ResultWriteRaceTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private sealed record Setup(BracketTestHarness H, Guid Tournament, MatchEntity Match, Guid Home, Guid Away)
    {
        public Guid Id => Match.Id!.Value;
    }

    private async Task<Setup> ApprovalMatchAsync()
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.SingleElimination, 4, requireResultApproval: true);
        await h.NewService().GenerateSingleEliminationBracket(tid);
        // An explicit round format: without one, completing the match also changes its Best-of, and the
        // format check would refuse the late write by accident.
        await h.NewTournamentService().SetRoundBestOf(tid, 1, 1, 1);
        var match = h.Matches(tid).First(m => m.RoundNumber == 1);
        var home = h.ParticipantUserId(match.HomeParticipantId!.Value);
        var away = h.ParticipantUserId(match.AwayParticipantId!.Value);
        await h.DenyManageFor(home, tid);
        await h.DenyManageFor(away, tid);
        return new Setup(h, tid, match, home, away);
    }

    private static async Task AssertConfirmedAsync(Setup s, int home, int away)
    {
        var row = s.H.Match(s.Id);
        Assert.That((row.Status, row.HomeUserScore, row.AwayUserScore), Is.EqualTo((MatchStatus.Completed, home, away)));
        Assert.That(row.HasPendingReport, Is.False);
        var next = s.H.Match(s.Match.NextMatchId!.Value);
        Assert.That(new[] { next.HomeParticipantId, next.AwayParticipantId }, Does.Contain(row.WinnerParticipantId));
        await AssertBothProfilesAsync(s.H, s.Id, s.Home, s.Away, home, away);
    }

    [Test]
    public async Task AmendedProposal_ArrivingAfterApproval_IsRefused()
    {
        var s = await ApprovalMatchAsync();
        await s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0));

        var refusal = await RaceAsync(s.H,
            () => s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 3, 0)),
            () => s.H.NewServiceAsUser(s.Away).ApproveProposedResult(s.Id));

        Assert.That(refusal, Is.Not.Null);
        await AssertConfirmedAsync(s, 2, 0);
    }

    [Test]
    public async Task FirstProposal_ArrivingAfterOrganizersResult_IsRefused()
    {
        var s = await ApprovalMatchAsync();

        var refusal = await RaceAsync(s.H,
            () => s.H.NewServiceAsUser(s.Away).UpdateMatchResult(Result(s.Tournament, s.Id, 2, 1)),
            () => s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0)));

        Assert.That(refusal, Is.Not.Null);
        await AssertConfirmedAsync(s, 2, 0);
    }

    // The other order: the approval waits, the proposal changes under it. The approver never saw 3:0.
    [Test]
    public async Task Approval_ArrivingAfterProposalChanged_NeverLosesAnEnteredResult()
    {
        var s = await ApprovalMatchAsync();
        await s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0));

        var refusal = await RaceAsync(s.H,
            () => s.H.NewServiceAsUser(s.Away).ApproveProposedResult(s.Id),
            () => s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 3, 0)));

        if (refusal == null)
        {
            await AssertConfirmedAsync(s, 2, 0);
            return;
        }

        Assert.That(s.H.Match(s.Id).ProposedHomeScore, Is.EqualTo(3), "the amended report still waits");
        await s.H.NewServiceAsUser(s.Away).ApproveProposedResult(s.Id);
        await AssertConfirmedAsync(s, 3, 0);
    }

    [Test]
    public async Task Rejection_ArrivingAfterApproval_IsRefused()
    {
        var s = await ApprovalMatchAsync();
        await s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0));

        var refusal = await RaceAsync(s.H,
            () => s.H.NewServiceAsUser(s.Away).RejectProposedResult(s.Id),
            () => s.H.NewService().ApproveProposedResult(s.Id));

        Assert.That(refusal, Is.Not.Null);
        await AssertConfirmedAsync(s, 2, 0);
    }

    [Test]
    public async Task Approval_ArrivingAfterRejection_IsRefused_AndTheResultCanBeEnteredAgain()
    {
        var s = await ApprovalMatchAsync();
        await s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0));

        var refusal = await RaceAsync(s.H,
            () => s.H.NewService().ApproveProposedResult(s.Id),
            () => s.H.NewServiceAsUser(s.Away).RejectProposedResult(s.Id));

        Assert.That(refusal, Is.Not.Null);
        Assert.That(s.H.Match(s.Id).IsUnreportedFixture, Is.True);
        await s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Id, 2, 1));
        await AssertConfirmedAsync(s, 2, 1);
    }

    // No gates: the requests really run at the same time and meet wherever they happen to.
    [Test]
    public async Task SimultaneousProposalRejectionAndResult_KeepTheConfirmedResult()
    {
        if (!UsesPostgres)
            Assert.Ignore("Needs independent database connections.");

        for (int round = 0; round < 12; round++)
        {
            var s = await ApprovalMatchAsync();
            await s.H.NewServiceAsUser(s.Home).UpdateMatchResult(Result(s.Tournament, s.Id, 1, 0));
            var amend = s.H.NewServiceAsUser(s.Home);
            var reject = s.H.NewServiceAsUser(s.Away);
            var direct = s.H.NewService();
            var outcomes = await Task.WhenAll(
                RefusalAsync(Task.Run(() => amend.UpdateMatchResult(Result(s.Tournament, s.Id, 3, 0)))),
                RefusalAsync(Task.Run(() => reject.RejectProposedResult(s.Id))),
                RefusalAsync(Task.Run(() => direct.UpdateMatchResult(Result(s.Tournament, s.Id, 2, 0)))));

            if (outcomes[2] == null) await AssertConfirmedAsync(s, 2, 0);
            else Assert.That(s.H.Match(s.Id).Status, Is.Not.EqualTo(MatchStatus.Completed));
        }
    }

    // ---- Lineup swap -------------------------------------------------------

    private sealed record TeamSetup(
        BracketTestHarness H, Guid Tournament, Guid Team, Guid Match, Guid Captain, Guid Starter, Guid Reserve, Guid Opponent)
    {
        public Task Swap() => H.NewTournamentTeamServiceAsUser(Captain).SwapLineupMember(
            Team, new SwapLineupMemberRequest { StarterUserId = Starter, ReserveUserId = Reserve });
    }

    private async Task<TeamSetup> TeamTieAsync(bool approval = false)
    {
        var h = NewHarness();
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.League, 2, teamSize: 2, requireResultApproval: approval);
        await h.NewService().GenerateTeamLeagueTournament(tid);
        var tie = h.TeamMatches(tid).Single();
        Guid captain = Guid.NewGuid(), starter = Guid.NewGuid(), reserve = Guid.NewGuid(), first = Guid.NewGuid(), second = Guid.NewGuid();
        await SeedUsersAsync(h, captain, starter, reserve, first, second);
        var team = h.Participants(tid).Single(p => p.Id == tie.HomeTeamParticipantId).TeamId!.Value;
        await h.SeedTeamRosterAsync(team, tid, captain, starter, reserve);
        var games = h.Matches(tid).OrderBy(m => m.MatchOrder).Select(m => m.Id!.Value).ToList();

        await using (var context = h.ReadContext())
        {
            await context.Set<TournamentEntity>().Where(t => t.Id == tid).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.AllowReserves, true).SetProperty(t => t.MaxReserves, 1));
            await context.Set<TournamentTeamMemberEntity>().Where(m => m.TeamId == team && m.UserId == reserve)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsReserve, true));
            Guid one = games[0], two = games[1];
            await context.Set<MatchEntity>().Where(m => m.Id == one).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.HomeUserId, starter).SetProperty(m => m.AwayUserId, first));
            await context.Set<MatchEntity>().Where(m => m.Id == two).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.HomeUserId, captain).SetProperty(m => m.AwayUserId, second));
        }

        foreach (var user in new[] { captain, starter, reserve, first, second }) await h.DenyManageFor(user, tid);
        return new TeamSetup(h, tid, team, games[0], captain, starter, reserve, first);
    }

    [Test]
    public async Task LineupSwap_ArrivingAfterTheResult_LeavesThePlayedGameToTheStarter()
    {
        var s = await TeamTieAsync();

        var refusal = await RaceAsync(s.H, s.Swap,
            () => s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Match, 3, 1)));

        Assert.That(refusal, Is.Null, "the bench change itself is fine: there is nothing left to re-point");
        Assert.That(s.H.Match(s.Match).HomeUserId, Is.EqualTo(s.Starter));
        await AssertBothProfilesAsync(s.H, s.Match, s.Starter, s.Opponent, 3, 1);
        await AssertEmptyProfileAsync(s.H, s.Reserve);
    }

    // The report was made for the starter's game, so it stays the starter's even when the bench change
    // commits a moment earlier.
    [Test]
    public async Task Result_ArrivingAfterTheLineupSwap_StaysWithTheReportedPlayer()
    {
        var s = await TeamTieAsync();

        var refusal = await RaceAsync(s.H,
            () => s.H.NewService().UpdateMatchResult(Result(s.Tournament, s.Match, 3, 1)), s.Swap);

        Assert.That(refusal, Is.Null);
        await AssertBothProfilesAsync(s.H, s.Match, s.Starter, s.Opponent, 3, 1);
        await AssertEmptyProfileAsync(s.H, s.Reserve);
    }

    // Whoever reported it, the waiting result was played by the starter.
    [TestCase(true)]
    [TestCase(false)]
    public async Task LineupSwap_WaitsForAReportedGameToBeSettled(bool reportedByStarter)
    {
        var s = await TeamTieAsync(approval: true);
        await s.H.NewServiceAsUser(reportedByStarter ? s.Starter : s.Opponent)
            .UpdateMatchResult(Result(s.Tournament, s.Match, 3, 1));

        Assert.That(await RefusalAsync(s.Swap()), Is.Not.Null);

        await s.H.NewService().ApproveProposedResult(s.Match);
        await s.Swap();
        await AssertBothProfilesAsync(s.H, s.Match, s.Starter, s.Opponent, 3, 1);
        await AssertEmptyProfileAsync(s.H, s.Reserve);
    }
}
