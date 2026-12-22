using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>
/// Migration 106 brings tables written before 4.3.0 in line with what the code now writes: a double
/// walkover is a match both sides lost. The statements run exactly as the migration will run them.
/// </summary>
[TestFixture]
internal sealed class DoubleWalkoverBackfillTests() : PlayedMatchTestBase(postgres: true)
{
    [Test]
    public async Task SoloTable_GetsTheMissingLosses_AndIgnoresAnnulledMatches()
    {
        var h = NewHarness();
        var tid = await h.SeedSoloTournamentAsync(TournamentFormat.League, 4);
        await h.NewService().GenerateLeagueTournament(tid);
        var round1 = h.Matches(tid).Where(m => m.RoundNumber == 1).ToList();
        await h.NewService().ApplyDoubleWalkover(round1[0].Id!.Value);
        await h.NewService().UpdateMatchResult(Result(tid, round1[1].Id!.Value, 2, 0));
        var expected = h.Participants(tid).ToDictionary(p => p.Id!.Value, p => p.Losses);

        // An annulled no-show and an annulled defeat between the same two: history, not the table.
        await AddAnnulledCopyAsync(h, round1[0], MatchStatus.NoShow, winner: null);
        await AddAnnulledCopyAsync(h, round1[0], MatchStatus.Completed, winner: round1[0].AwayParticipantId);
        await ForgetNoShowLossesAsync(h, round1[0].HomeParticipantId!.Value, round1[0].AwayParticipantId!.Value);

        await RunMigrationAsync(h);
        Assert.That(h.Participants(tid).ToDictionary(p => p.Id!.Value, p => p.Losses), Is.EqualTo(expected));

        await RunMigrationAsync(h);
        Assert.That(h.Participants(tid).ToDictionary(p => p.Id!.Value, p => p.Losses), Is.EqualTo(expected), "set, not added");
    }

    [Test]
    public async Task TeamTable_GetsTheVoidedTie_EvenWithAnAnnulledGameInIt()
    {
        var h = NewHarness();
        var tid = await h.SeedTeamTournamentAsync(TournamentFormat.League, 4, teamSize: 2);
        await h.NewService().GenerateTeamLeagueTournament(tid);
        var tie = h.TeamMatches(tid).First();
        var games = h.Matches(tid).Where(m => m.TeamMatchId == tie.Id).ToList();
        foreach (var game in games) await h.NewService().ApplyDoubleWalkover(game.Id!.Value);
        var expected = h.Participants(tid).ToDictionary(p => p.Id!.Value, p => p.Losses);
        Assert.That(expected[tie.HomeTeamParticipantId!.Value], Is.EqualTo(1));

        await AddAnnulledCopyAsync(h, games[0], MatchStatus.Completed, winner: null);
        await ForgetNoShowLossesAsync(h, tie.HomeTeamParticipantId!.Value, tie.AwayTeamParticipantId!.Value);

        await RunMigrationAsync(h);
        Assert.That(h.Participants(tid).ToDictionary(p => p.Id!.Value, p => p.Losses), Is.EqualTo(expected));
    }

    // The table as every version before 4.3.0 left it.
    private static async Task ForgetNoShowLossesAsync(BracketTestHarness h, params Guid[] participants)
    {
        await using var context = h.ReadContext();
        await context.Set<TournamentParticipantEntity>().Where(p => participants.Contains(p.Id!.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Losses, 0));
    }

    private static async Task AddAnnulledCopyAsync(BracketTestHarness h, MatchEntity match, MatchStatus status, Guid? winner)
    {
        await using var context = h.ReadContext();
        context.Add(new MatchEntity
        {
            Id = Guid.NewGuid(),
            TournamentId = match.TournamentId,
            TournamentStageId = match.TournamentStageId,
            TeamMatchId = match.TeamMatchId,
            RoundNumber = match.RoundNumber,
            HomeParticipantId = match.HomeParticipantId,
            AwayParticipantId = match.AwayParticipantId,
            WinnerParticipantId = winner,
            Status = status,
            AnnulledOn = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();
    }

    private static async Task RunMigrationAsync(BracketTestHarness h)
    {
        var source = await File.ReadAllTextAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "Fixtures", "Migration_00106_Backfill_Double_Walkover_Losses.cs"));
        var parts = source.Split("\"\"\"");
        Assert.That(parts, Has.Length.EqualTo(5), "two statements");

        await using var context = h.ReadContext();
        await context.Database.ExecuteSqlRawAsync(parts[1]);
        await context.Database.ExecuteSqlRawAsync(parts[3]);
    }
}
