using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Test.Factories;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>
/// A place in a team: one player per place, one team per player, and nobody walks into a roster that a
/// finished tournament is already credited to.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class TeamEntryRaceTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private const int Rounds = 8;

    private async Task<(BracketTestHarness H, Guid Tournament)> CupAsync(
        TournamentStatus status = TournamentStatus.RegistrationOpen, int reserves = 0)
    {
        var h = NewHarness();
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.League, 0, teamSize: 2);
        await SetTournamentAsync(h, tid, status, reserves);
        return (h, tid);
    }

    private static async Task SetTournamentAsync(BracketTestHarness h, Guid tid, TournamentStatus status, int reserves)
    {
        await using var context = h.ReadContext();
        await context.Set<TournamentEntity>().Where(t => t.Id == tid).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, status)
            .SetProperty(t => t.AllowReserves, reserves > 0)
            .SetProperty(t => t.MaxReserves, reserves));
    }

    private static async Task<Guid[]> PlayersAsync(BracketTestHarness h, int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await SeedUsersAsync(h, ids);
        return ids;
    }

    private static async Task<Guid> TeamAsync(BracketTestHarness h, Guid tid, Guid captain, bool approval = false)
    {
        var team = Guid.NewGuid();
        await h.SeedTeamRosterAsync(team, tid, captain);
        if (approval)
        {
            await using var context = h.ReadContext();
            await context.Set<TournamentTeamEntity>().Where(t => t.Id == team)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RequiresApproval, true));
        }

        return team;
    }

    private static List<Guid?> Roster(BracketTestHarness h, Guid team)
    {
        using var context = h.ReadContext();
        return context.Set<TournamentTeamMemberEntity>().Where(m => m.TeamId == team).Select(m => m.UserId).ToList();
    }

    private static List<TeamJoinRequestEntity> Requests(BracketTestHarness h, Guid team)
    {
        using var context = h.ReadContext();
        return context.Set<TeamJoinRequestEntity>().AsNoTracking().Where(r => r.TeamId == team).ToList();
    }

    // At the same moment on PostgreSQL, one after the other on SQLite (a single connection).
    private async Task<BusinessRuleException?[]> TogetherAsync(params Func<Task>[] operations)
    {
        if (UsesPostgres) return await Task.WhenAll(operations.Select(o => Task.Run(() => RefusalAsync(o()))));

        var results = new List<BusinessRuleException?>();
        foreach (var operation in operations) results.Add(await RefusalAsync(operation()));
        return results.ToArray();
    }

    [Test]
    public async Task LastPlace_GoesToOnePlayer()
    {
        var (h, tid) = await CupAsync();
        for (int i = 0; i < Rounds; i++)
        {
            var p = await PlayersAsync(h, 3);
            var team = await TeamAsync(h, tid, p[0]);

            var refused = await TogetherAsync(
                () => h.NewTournamentTeamServiceAsUser(p[1]).JoinTeam(team),
                () => h.NewTournamentTeamServiceAsUser(p[2]).JoinTeam(team));

            Assert.That(refused.Count(r => r != null), Is.EqualTo(1));
            Assert.That(Roster(h, team), Has.Count.EqualTo(2));
        }
    }

    [Test]
    public async Task OnePlayer_EntersOneTeam()
    {
        var (h, tid) = await CupAsync();
        for (int i = 0; i < Rounds; i++)
        {
            var p = await PlayersAsync(h, 3);
            var first = await TeamAsync(h, tid, p[0]);
            var second = await TeamAsync(h, tid, p[1]);

            var refused = await TogetherAsync(
                () => h.NewTournamentTeamServiceAsUser(p[2]).JoinTeam(first),
                () => h.NewTournamentTeamServiceAsUser(p[2]).JoinTeam(second),
                () => h.NewTournamentTeamServiceAsUser(p[2]).CreateTeam(new CreateTeamRequest { TournamentId = tid, TeamName = "Own" }));

            Assert.That(refused.Count(r => r != null), Is.EqualTo(2));
            await using var context = h.ReadContext();
            Assert.That(await context.Set<TournamentTeamMemberEntity>().CountAsync(m => m.UserId == p[2]), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DoubleTap_FilesOneRequest_AndAnswersItOnce()
    {
        var (h, tid) = await CupAsync();
        for (int i = 0; i < Rounds; i++)
        {
            var p = await PlayersAsync(h, 2);
            var team = await TeamAsync(h, tid, p[0], approval: true);

            await TogetherAsync(
                () => h.NewTournamentTeamServiceAsUser(p[1]).RequestJoin(team),
                () => h.NewTournamentTeamServiceAsUser(p[1]).RequestJoin(team));
            var request = Requests(h, team).Single();

            var refused = await TogetherAsync(
                () => h.NewTournamentTeamServiceAsUser(p[0]).ApproveRequest(request.Id!.Value),
                () => h.NewTournamentTeamServiceAsUser(p[0]).RejectRequest(request.Id!.Value));

            Assert.That(refused.Count(r => r != null), Is.EqualTo(1), "the first answer stands");
            bool approved = Requests(h, team).Single().Status == JoinRequestStatus.Approved;
            Assert.That(Roster(h, team).Contains(p[1]), Is.EqualTo(approved), "the roster agrees with the answer");
        }
    }

    [Test]
    public async Task TwoRequests_ForTheLastPlace_FitOnePlayer()
    {
        var (h, tid) = await CupAsync();
        for (int i = 0; i < Rounds; i++)
        {
            var p = await PlayersAsync(h, 3);
            var team = await TeamAsync(h, tid, p[0], approval: true);
            await h.NewTournamentTeamServiceAsUser(p[1]).RequestJoin(team);
            await h.NewTournamentTeamServiceAsUser(p[2]).RequestJoin(team);

            var refused = await TogetherAsync(Requests(h, team)
                .Select(r => (Func<Task>)(() => h.NewTournamentTeamServiceAsUser(p[0]).ApproveRequest(r.Id!.Value))).ToArray());

            Assert.That(refused.Count(r => r != null), Is.EqualTo(1));
            Assert.That(Roster(h, team), Has.Count.EqualTo(2));
            Assert.That(Requests(h, team).Count(r => r.Status == JoinRequestStatus.Pending), Is.EqualTo(1), "still waiting, not lost");
        }
    }

    [TestCase(TournamentStatus.Completed)]
    [TestCase(TournamentStatus.Cancelled)]
    public async Task ClosedTournament_TakesNobodyIn(TournamentStatus closed)
    {
        var (h, tid) = await CupAsync();
        var p = await PlayersAsync(h, 4);
        var open = await TeamAsync(h, tid, p[0]);
        var byRequest = await TeamAsync(h, tid, p[1], approval: true);
        await h.NewTournamentTeamServiceAsUser(p[2]).RequestJoin(byRequest);
        await SetTournamentAsync(h, tid, closed, reserves: 2);

        string expected = new LocalizationServiceFactory().CreateService()["BusinessRule.TournamentClosedLineup"];
        Assert.That((await RefusalAsync(h.NewTournamentTeamServiceAsUser(p[3]).JoinTeam(open)))?.Message, Is.EqualTo(expected));
        Assert.That((await RefusalAsync(h.NewTournamentTeamServiceAsUser(p[3]).RequestJoin(byRequest)))?.Message, Is.EqualTo(expected));
        Assert.That((await RefusalAsync(h.NewTournamentTeamServiceAsUser(p[1]).ApproveRequest(Requests(h, byRequest).Single().Id!.Value)))?.Message, Is.EqualTo(expected));
        Assert.That((Roster(h, open).Count, Roster(h, byRequest).Count), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task RunningTournament_StillFillsTheBench()
    {
        var (h, tid) = await CupAsync(TournamentStatus.InProgress, reserves: 1);
        var p = await PlayersAsync(h, 4);
        var team = Guid.NewGuid();
        await h.SeedTeamRosterAsync(team, tid, p[0], p[1]);

        var joined = await h.NewTournamentTeamServiceAsUser(p[2]).JoinTeam(team);
        Assert.That((joined.MemberCount, joined.StarterCount, joined.ReserveCount), Is.EqualTo((3, 2, 1)));
        Assert.That(async () => await h.NewTournamentTeamServiceAsUser(p[3]).JoinTeam(team), Throws.TypeOf<BusinessRuleException>());
    }

    [Test]
    public async Task JoiningTheWinners_WhileTheLastResultIsSaved_EarnsNoTrophy()
    {
        var h = NewHarness();
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.League, 2, teamSize: 2);
        await SetTournamentAsync(h, tid, TournamentStatus.InProgress, reserves: 1);
        var p = await PlayersAsync(h, 5);
        var entries = h.Participants(tid);
        await h.SeedTeamRosterAsync(entries[0].TeamId!.Value, tid, p[0], p[1]);
        await h.SeedTeamRosterAsync(entries[1].TeamId!.Value, tid, p[2], p[3]);
        await h.NewService().GenerateTeamLeagueTournament(tid);
        var tie = h.TeamMatches(tid).Single();
        bool firstIsHome = tie.HomeTeamParticipantId == entries[0].Id;
        var games = h.Matches(tid).Where(m => m.TeamMatchId == tie.Id).ToList();
        MatchResultDto Win(MatchEntity game) => Result(tid, game.Id!.Value, firstIsHome ? 2 : 0, firstIsHome ? 0 : 2);
        await h.NewService().UpdateMatchResult(Win(games[0]));

        var refusal = await RaceAsync(h,
            () => h.NewTournamentTeamServiceAsUser(p[4]).JoinTeam(entries[0].TeamId!.Value),
            () => h.NewService().UpdateMatchResult(Win(games[1])));

        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Completed));
        Assert.That(refusal, Is.Not.Null);
        await using var context = h.ReadContext();
        var tournaments = new TestUnitOfWorkFactory(context, new LocalizationServiceFactory().CreateService())
            .CreateAppUnitOfWork().TournamentRepository;
        Assert.That(await tournaments.GetNumberOfTournamentsWonByUserId(p[0]), Is.EqualTo(1));
        Assert.That(await tournaments.GetNumberOfTournamentsWonByUserId(p[4]), Is.Zero);
    }
}
