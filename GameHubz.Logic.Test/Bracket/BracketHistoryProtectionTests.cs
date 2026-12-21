using System;
using System.Linq;
using System.Threading.Tasks;
using GameHubz.Data.Repository;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Utility;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

[TestFixture]
internal sealed class BracketHistoryProtectionTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task PartiallyPlayedTeamRound_PreservesBothPlayersAndOriginalGame(bool thirdPlace, bool correctScore)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.SingleElimination, 4, teamSize: 2,
            hasThirdPlaceMatch: thirdPlace);
        foreach (var p in h.Participants(tid))
            await h.SeedTeamRosterAsync(p.TeamId!.Value, tid, Guid.NewGuid(), Guid.NewGuid());
        await h.NewService().GenerateTeamSingleEliminationBracket(tid);

        Task Score(Guid id, int home, int away) => h.NewService().UpdateMatchResult(new MatchResultDto
        {
            MatchId = id, TournamentId = tid, HomeScore = home, AwayScore = away,
        });

        var semi = h.TeamMatches(tid).First(tm => tm.RoundNumber == 1);
        var games = h.Matches(tid).Where(m => m.RoundNumber == 1).ToList();
        foreach (var game in games) await Score(game.Id!.Value, 2, 0);
        var target = games.First(m => m.TeamMatchId == semi.Id).Id!.Value;
        var nextId = thirdPlace ? semi.NextTeamMatchLoserBracketId : semi.NextTeamMatchId;
        var next = h.Matches(tid).Where(m => m.TeamMatchId == nextId).ToList();
        Assert.That(next, Has.Count.EqualTo(2));
        var played = next.First();
        await Score(played.Id!.Value, 3, 1);
        Assert.That(h.TeamMatches(tid).Single(tm => tm.Id == nextId).Status, Is.EqualTo(TeamMatchStatus.Pending));

        async Task VerifyHistory()
        {
            using var db = h.ReadContext();
            var repo = new MatchRepository(db, new DateTimeProvider(), null!, null!, null!);
            var home = played.HomeUserId!.Value;
            var away = played.AwayUserId!.Value;
            foreach (var user in new[] { home, away })
            {
                var rows = await repo.GetLastMatchesByUserId(user, 10, 0);
                var row = rows.Single(m => m.MatchId == played.Id);
                Assert.That(row.UserScore, Is.EqualTo(user == home ? 3 : 1));
                Assert.That(row.OpponentScore, Is.EqualTo(user == home ? 1 : 3));
                var stats = await repo.GetStatsByUserId(user);
                Assert.That(stats.TotalMatches, Is.EqualTo(2));
                Assert.That(stats.Wins, Is.EqualTo((thirdPlace ? 0 : 1) + (user == home ? 1 : 0)));
                Assert.That(stats.Losses, Is.EqualTo(2 - stats.Wins));
                Assert.That((await repo.GetOutcomesByUserId(user)).Count, Is.EqualTo(2));
                Assert.That((await repo.GetHeadToHead(user, user == home ? away : home)).TotalMatches, Is.EqualTo(1));
            }
        }

        await VerifyHistory();
        var bracket = await h.NewService().GetTournamentStructureV3(tid);
        var card = bracket.Stages.SelectMany(s => s.Rounds ?? []).SelectMany(r => r.Matches).Single(m => m.Id == semi.Id);
        Assert.That(card.CanRevert, Is.False);
        if (correctScore)
        {
            await Score(target, 3, 0);
            Assert.That(h.Match(target).HomeUserScore, Is.EqualTo(3));
        }
        else
        {
            Assert.ThrowsAsync<BusinessRuleException>(() => h.NewService().RevertMatchResult(target));
            Assert.ThrowsAsync<BusinessRuleException>(() => Score(target, 0, 3));
            Assert.That(h.Match(target).HomeUserScore, Is.EqualTo(2));
        }
        Assert.That(h.Matches(tid).Where(m => m.TeamMatchId == nextId).Select(m => m.Id),
            Is.EquivalentTo(next.Select(m => m.Id)));
        await VerifyHistory();
    }

    [Test]
    public async Task SameIndividualWinner_CannotFlipAggregateWinnerAfterFinalStarts()
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.SingleElimination, 4, teamSize: 2);
        using (var ctx = h.ReadContext())
        {
            var tournament = ctx.Set<TournamentEntity>().Single(t => t.Id == tid);
            tournament.TeamWinCondition = TeamWinCondition.AggregateScore;
            ctx.Update(tournament);
            await ctx.SaveChangesAsync();
        }
        foreach (var p in h.Participants(tid))
            await h.SeedTeamRosterAsync(p.TeamId!.Value, tid, Guid.NewGuid(), Guid.NewGuid());
        await h.NewService().GenerateTeamSingleEliminationBracket(tid);
        Task Score(Guid id, int home, int away) => h.NewService().UpdateMatchResult(new MatchResultDto
        {
            MatchId = id, TournamentId = tid, HomeScore = home, AwayScore = away, Cascade = true,
        });

        var semi = h.TeamMatches(tid).First(tm => tm.RoundNumber == 1);
        var games = h.Matches(tid).Where(m => m.RoundNumber == 1).ToList();
        var target = games.First(m => m.TeamMatchId == semi.Id).Id!.Value;
        foreach (var game in games)
        {
            if (game.Id == target) await Score(target, 3, 0);
            else await Score(game.Id!.Value, 0, 2);
        }

        var final = h.Matches(tid).First(m => m.TeamMatchId == semi.NextTeamMatchId);
        await Score(final.Id!.Value, 1, 0);
        await Score(target, 4, 0);
        Assert.ThrowsAsync<BusinessRuleException>(() => Score(target, 1, 0));
        Assert.That(h.Match(target).HomeUserScore, Is.EqualTo(4));
        Assert.That(h.Match(final.Id.Value).Status, Is.EqualTo(MatchStatus.Completed));
        Assert.That(h.TeamMatches(tid).Single(t => t.Id == semi.Id).WinnerTeamParticipantId,
            Is.EqualTo(semi.HomeTeamParticipantId));

        // Flipping only the second individual winner still leaves the home team ahead.
        var second = games.Single(m => m.TeamMatchId == semi.Id && m.Id != target);
        await Score(second.Id!.Value, 1, 0);
        Assert.That(h.Match(second.Id.Value).WinnerParticipantId, Is.EqualTo(second.HomeParticipantId));
        Assert.That(h.Match(final.Id.Value).HomeUserScore, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CascadeChecksLoserBranchBeforeReopeningCompletedFinal(bool proposal)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.SingleElimination, 4, hasThirdPlaceMatch: true);
        await h.NewService().GenerateSingleEliminationBracket(tid);
        var semis = h.Matches(tid).Where(m => m.RoundNumber == 1).ToList();
        var finalId = semis[0].NextMatchId!.Value;
        var thirdId = semis[0].NextMatchLoserBracketId!.Value;
        foreach (var id in semis.Select(s => s.Id!.Value).Append(finalId))
            await h.NewService().UpdateMatchResult(new MatchResultDto
            {
                MatchId = id, TournamentId = tid, HomeScore = 2, AwayScore = 1,
            });

        using (var ctx = h.ReadContext())
        {
            var third = ctx.Set<MatchEntity>().Single(m => m.Id == thirdId);
            third.Status = MatchStatus.Scheduled;
            if (proposal)
            {
                third.ProposedHomeScore = 2;
                third.ProposedAwayScore = 0;
                third.ProposedByUserId = h.ParticipantUserId(third.HomeParticipantId!.Value);
            }
            else
            {
                // Older rows can carry games without a matching terminal status.
                third.Games = [new SeriesGame { SeriesNumber = 1, HomeScore = 1, AwayScore = 1 }];
            }
            ctx.Update(third);
            await ctx.SaveChangesAsync();
        }

        var before = h.Match(thirdId);
        Assert.ThrowsAsync<BusinessRuleException>(() => h.NewService().RevertMatchResult(semis[0].Id!.Value, cascade: true));
        var after = h.Match(thirdId);
        Assert.That(after.HomeParticipantId, Is.EqualTo(before.HomeParticipantId));
        Assert.That(after.AwayParticipantId, Is.EqualTo(before.AwayParticipantId));
        Assert.That(after.ProposedByUserId, Is.EqualTo(before.ProposedByUserId));
        Assert.That(after.GamesJson, Is.EqualTo(before.GamesJson));
        Assert.That(h.Match(finalId).Status, Is.EqualTo(MatchStatus.Completed));
        Assert.That(h.Match(semis[0].Id!.Value).Status, Is.EqualTo(MatchStatus.Completed));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CascadeRefusesParkedSeriesBeforeReopeningEvenOneMatch(bool edit)
    {
        var h = new BracketTestHarness(useSqlite: true);
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.SingleElimination, 8, bestOf: 3);
        await h.NewService().GenerateSingleEliminationBracket(tid);
        SeriesGame Game(int home, int away) => new() { HomeScore = home, AwayScore = away, SeriesNumber = 1 };
        var first = h.Matches(tid).First(m => m.RoundNumber == 1);
        for (int round = 1; round <= 2; round++)
        {
            foreach (var m in h.Matches(tid).Where(m => m.RoundNumber == round))
                await h.NewService().UpdateMatchSeriesResult(new MatchSeriesResultDto
                {
                    MatchId = m.Id!.Value, TournamentId = tid, Games = [Game(2, 0), Game(1, 0)],
                });
        }

        var final = h.Matches(tid).Single(m => m.RoundNumber == 3);
        await h.NewService().UpdateMatchSeriesResult(new MatchSeriesResultDto
        {
            MatchId = final.Id!.Value, TournamentId = tid, Games = [Game(1, 1), Game(0, 0), Game(2, 2)],
        });
        var parked = h.Match(final.Id.Value);
        Assert.That(parked.Status, Is.EqualTo(MatchStatus.TieBreakRequired));
        var before = h.Matches(tid).Where(m => m.Status == MatchStatus.Completed).Select(m => m.Id).ToList();
        Assert.That(before, Has.Count.EqualTo(6));
        if (edit)
            Assert.ThrowsAsync<BusinessRuleException>(() => h.NewService().UpdateMatchSeriesResult(new MatchSeriesResultDto
            {
                MatchId = first.Id!.Value, TournamentId = tid, Games = [Game(0, 2), Game(0, 1)], Cascade = true,
            }));
        else
            Assert.ThrowsAsync<BusinessRuleException>(() => h.NewService().RevertMatchResult(first.Id!.Value, cascade: true));

        var after = h.Match(final.Id.Value);
        Assert.That(after.HomeParticipantId, Is.EqualTo(parked.HomeParticipantId));
        Assert.That(after.AwayParticipantId, Is.EqualTo(parked.AwayParticipantId));
        Assert.That(after.GamesJson, Is.EqualTo(parked.GamesJson));
        Assert.That(after.Status, Is.EqualTo(parked.Status));
        Assert.That(h.Matches(tid).Where(m => m.Status == MatchStatus.Completed).Select(m => m.Id), Is.EquivalentTo(before));
    }
}
