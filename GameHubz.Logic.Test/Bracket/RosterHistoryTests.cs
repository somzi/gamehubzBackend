using System;
using System.Linq;
using System.Threading.Tasks;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Services;
using GameHubz.Logic.Test.Factories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

[TestFixture]
public class RosterHistoryTests
{
    private static TournamentParticipantService Participants(BracketTestHarness h, TestUnitOfWorkFactory factory)
    {
        var loc = new LocalizationServiceFactory().CreateService();
        var auth = new TournamentAuthorizationService(factory, h.UserContext, loc, h.Cache, null!);
        return new TournamentParticipantService(factory, null!, loc, null!, null!, null!,
            h.UserContext, h.Cache, auth, null!, h.Notifications, new ConfigurationBuilder().Build());
    }

    private static TournamentTeamService Teams(BracketTestHarness h, TestUnitOfWorkFactory factory) =>
        new(factory, h.UserContext, new LocalizationServiceFactory().CreateService(), h.Cache,
            h.Notifications, null!, null!, null!);

    [TestCase(TournamentStatus.Completed)]
    [TestCase(TournamentStatus.Cancelled)]
    [TestCase(TournamentStatus.InProgress)]
    [TestCase(TournamentStatus.RegistrationClosed)] // inconsistent legacy status with a real bracket
    public async Task RemovePlayer_PreservesFinalAndBothProfiles(TournamentStatus status)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.SingleElimination, 2);
        await h.NewService().GenerateSingleEliminationBracket(tid);
        var match = h.Matches(tid).Single();
        var winner = h.ParticipantUserId(match.HomeParticipantId!.Value);
        var opponent = h.ParticipantUserId(match.AwayParticipantId!.Value);
        await h.NewService().UpdateMatchResult(new MatchResultDto
        {
            MatchId = match.Id!.Value, TournamentId = tid, HomeScore = 2, AwayScore = 1,
        });
        Assert.That(h.Tournament(tid).Status, Is.EqualTo(TournamentStatus.Completed));

        using var ctx = h.ReadContext();
        if (status != TournamentStatus.Completed)
            await ctx.Set<TournamentEntity>().ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status)
                .SetProperty(t => t.WinnerUserId, (Guid?)null));
        await ctx.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=ON");
        var factory = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService());
        var service = Participants(h, factory);
        Assert.ThrowsAsync<BusinessRuleException>(() => service.RemoveUser(tid, winner));
        var repo = factory.CreateAppUnitOfWork().MatchRepository;
        Assert.That(h.Match(match.Id.Value).Status, Is.EqualTo(MatchStatus.Completed));
        Assert.That((await repo.GetStatsByUserId(winner)).Wins, Is.EqualTo(1));
        Assert.That((await repo.GetStatsByUserId(opponent)).Losses, Is.EqualTo(1));
        Assert.That((await repo.GetLastMatchesByUserId(winner, 10, 0)).Single().UserScore, Is.EqualTo(2));
        Assert.That((await repo.GetLastMatchesByUserId(opponent, 10, 0)).Single().UserScore, Is.EqualTo(1));
    }

    [TestCase("captain")]
    [TestCase("organizer")]
    [TestCase("leave")]
    [TestCase("kick")]
    [TestCase("kick-reserve")]
    public async Task WinnerRoster_PreservesTitleParticipationAndPlayedGames(string action)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.League, 2, teamSize: 2);
        await h.NewService().GenerateTeamLeagueTournament(tid);
        var fixture = h.TeamMatches(tid).Single();
        using var ctx = h.ReadContext();
        var team = (await ctx.Set<TournamentParticipantEntity>()
            .SingleAsync(p => p.Id == fixture.HomeTeamParticipantId)).TeamId!.Value;
        var players = new[] { BracketTestHarness.OwnerUserId, Guid.NewGuid() };
        var reserve = Guid.NewGuid();
        await h.SeedTeamRosterAsync(team, tid, players[0], players[1], reserve);
        await ctx.Set<TournamentTeamMemberEntity>().Where(m => m.UserId == reserve)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsReserve, true));
        var games = h.Matches(tid);
        Assert.That(games, Has.Count.EqualTo(2));
        for (int i = 0; i < games.Count; i++)
        {
            var id = games[i].Id!.Value;
            var home = players[i];
            var away = Guid.NewGuid();
            await ctx.Set<MatchEntity>().Where(m => m.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.HomeUserId, home).SetProperty(m => m.AwayUserId, away));
            await h.NewService().UpdateMatchResult(new MatchResultDto
                { MatchId = id, TournamentId = tid, HomeScore = 3, AwayScore = 1 });
        }
        Assert.That(h.Tournament(tid).WinnerTeamId, Is.EqualTo(team));
        var factory = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService());
        var teams = Teams(h, factory);
        Assert.ThrowsAsync<BusinessRuleException>(() => action switch
        {
            "captain" => teams.DeleteTeam(team),
            "organizer" => Participants(h, factory).RemoveTeam(tid, team),
            "leave" => teams.LeaveTeam(team),
            "kick" => teams.KickMember(team, players[1]),
            "kick-reserve" => teams.KickMember(team, reserve),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        });
        var uow = factory.CreateAppUnitOfWork();
        Assert.That(await ctx.Set<TournamentTeamMemberEntity>().CountAsync(m => m.TeamId == team), Is.EqualTo(3));
        foreach (var user in players)
        {
            Assert.That(await uow.TournamentRepository.GetNumberOfTournamentsWonByUserId(user), Is.EqualTo(1));
            Assert.That(await uow.TournamentParticipantRepository.CountTournamentsByUserId(user), Is.EqualTo(1));
            Assert.That((await uow.MatchRepository.GetStatsByUserId(user)).Wins, Is.EqualTo(1));
            Assert.That((await uow.MatchRepository.GetLastMatchesByUserId(user, 10, 0)).Single().UserScore, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task BeforeDraw_LeavingTransfersCaptaincyAndKickStillWorks()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.League, 2, 2);
        using var ctx = h.ReadContext();
        await ctx.Set<TournamentEntity>().ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TournamentStatus.RegistrationOpen));
        var team = Guid.NewGuid();
        var successor = Guid.NewGuid();
        var removed = Guid.NewGuid();
        await h.SeedTeamRosterAsync(team, tid, BracketTestHarness.OwnerUserId, successor, removed);
        var factory = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService());
        await Teams(h, factory).KickMember(team, removed);
        ctx.ChangeTracker.Clear();
        await Teams(h, factory).LeaveTeam(team);
        ctx.ChangeTracker.Clear();
        Assert.That((await ctx.Set<TournamentTeamEntity>().SingleAsync()).CaptainUserId, Is.EqualTo(successor));
        Assert.That((await ctx.Set<TournamentTeamMemberEntity>().SingleAsync()).UserId, Is.EqualTo(successor));
    }

    [Test]
    public async Task BeforeDraw_ManagerCanStillRemovePlayerAndCaptainCanDeleteTeam()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var solo = await h.SeedSoloTournamentAsync(TournamentFormat.League, 2);
        var teams = await h.SeedTeamTournamentAsync(TournamentFormat.League, 2, 2);
        using var ctx = h.ReadContext();
        await ctx.Set<TournamentEntity>().ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TournamentStatus.RegistrationOpen));
        var player = await ctx.Set<TournamentParticipantEntity>().Where(p => p.TournamentId == solo)
            .Select(p => p.UserId!.Value).FirstAsync();
        var team = Guid.NewGuid();
        await h.SeedTeamRosterAsync(team, teams, BracketTestHarness.OwnerUserId, Guid.NewGuid());
        var factory = new TestUnitOfWorkFactory(ctx, new LocalizationServiceFactory().CreateService());
        await Participants(h, factory).RemoveUser(solo, player);
        await Teams(h, factory).DeleteTeam(team);
        Assert.That(await ctx.Set<TournamentParticipantEntity>().AnyAsync(p => p.TournamentId == solo && p.UserId == player), Is.False);
        Assert.That(await ctx.Set<TournamentTeamEntity>().AnyAsync(t => t.Id == team), Is.False);
    }
}
