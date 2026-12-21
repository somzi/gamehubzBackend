using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using GameHubz.Data.Repository;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Test.Factories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Bracket;

/// <summary>
/// Shared ground for the tests of one rule: a match that was really played stays under its ID, with its
/// result and its original players, in the history and statistics of BOTH of them.
/// Every fixture runs on SQLite and on a real PostgreSQL server.
/// </summary>
internal abstract class PlayedMatchTestBase(bool postgres)
{
    protected static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    protected bool UsesPostgres => postgres;

    protected BracketTestHarness NewHarness() => new(useSqlite: !postgres, usePostgres: postgres);

    /// <summary>Pauses a request once it has read its data and is about to take the tournament lock.</summary>
    protected sealed class LockGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("pg_advisory_lock("))
            {
                Entered.TrySetResult();
                await Resume.Task.WaitAsync(Patience, ct);
            }

            return result;
        }
    }

    /// <summary>
    /// Runs <paramref name="winner"/> completely while <paramref name="late"/> stands right before the
    /// lock with what it read earlier, then lets it through. Returns null when it was accepted, or the
    /// rule that refused it.
    /// </summary>
    protected static async Task<BusinessRuleException?> RaceAsync(BracketTestHarness h, Func<Task> late, Func<Task> winner)
    {
        var gate = new LockGate();
        h.NextInterceptor = gate;
        var waiting = late();
        await Task.WhenAny(gate.Entered.Task, waiting).WaitAsync(Patience);
        if (!gate.Entered.Task.IsCompleted)
        {
            await waiting;
            Assert.Fail("The operation never took the tournament lock.");
        }

        try { await winner(); }
        finally { gate.Resume.TrySetResult(); }

        return await RefusalAsync(waiting);
    }

    protected static async Task<BusinessRuleException?> RefusalAsync(Task operation)
    {
        try
        {
            await operation.WaitAsync(Patience);
            return null;
        }
        catch (BusinessRuleException ex)
        {
            return ex;
        }
    }

    protected static MatchResultDto Result(Guid tournamentId, Guid matchId, int home, int away, bool cascade = false) => new()
    {
        MatchId = matchId, TournamentId = tournamentId, HomeScore = home, AwayScore = away, Cascade = cascade,
    };

    protected static MatchRepository Matches(DbContext context) => (MatchRepository)new TestUnitOfWorkFactory(
        (GameHubz.Data.Context.ApplicationContext)context, new LocalizationServiceFactory().CreateService())
        .CreateAppUnitOfWork().MatchRepository;

    /// <summary>
    /// The match in history (whole and paged), statistics, form and head-to-head of both players, each
    /// from their own side.
    /// </summary>
    protected static async Task AssertBothProfilesAsync(
        BracketTestHarness h, Guid matchId, Guid home, Guid away, int homeScore, int awayScore)
    {
        await AssertProfileAsync(h, home, away, matchId, homeScore, awayScore);
        await AssertProfileAsync(h, away, home, matchId, awayScore, homeScore);
    }

    private static async Task AssertProfileAsync(
        BracketTestHarness h, Guid player, Guid opponent, Guid matchId, int own, int other)
    {
        await using var context = h.ReadContext();
        var repo = Matches(context);
        var history = await repo.GetLastMatchesByUserId(player, 100, 0);
        var row = history.SingleOrDefault(x => x.MatchId == matchId);
        Assert.That(row, Is.Not.Null, "the match is in the player's history, once");
        bool? win = own == other ? null : own > other;
        Assert.That((row!.UserScore, row.OpponentScore, row.IsWin), Is.EqualTo(((int?)own, (int?)other, win)));

        var paged = new List<Guid>();
        for (int page = 0; page < history.Count; page++)
            paged.AddRange((await repo.GetLastMatchesByUserId(player, 1, page)).Select(x => x.MatchId));
        Assert.That(paged, Is.EqualTo(history.Select(x => x.MatchId)), "pages keep the order, without gaps or repeats");

        var stats = await repo.GetStatsByUserId(player);
        Assert.That((stats.TotalMatches, stats.Wins, stats.Losses), Is.EqualTo(
            (history.Count, history.Count(x => x.IsWin == true), history.Count(x => x.IsWin == false))), "statistics match history");

        var outcome = own == other ? "D" : own > other ? "W" : "L";
        var form = await repo.GetOutcomesByUserId(player);
        Assert.That(form, Has.Count.EqualTo(history.Count));
        Assert.That(form[history.IndexOf(row)], Is.EqualTo(outcome));

        var meetings = await repo.GetHeadToHead(player, opponent);
        Assert.That(meetings.TotalMatches, Is.GreaterThanOrEqualTo(1), "the meeting is in head-to-head");
    }

    /// <summary>Not a single match in the player's history, statistics or form.</summary>
    protected static async Task AssertEmptyProfileAsync(BracketTestHarness h, Guid player)
    {
        await using var context = h.ReadContext();
        var repo = Matches(context);
        Assert.That((await repo.GetStatsByUserId(player)).TotalMatches, Is.Zero);
        Assert.That(await repo.GetLastMatchesByUserId(player, 100, 0), Is.Empty);
        Assert.That(await repo.GetOutcomesByUserId(player), Is.Empty);
    }

    protected static async Task SeedUsersAsync(BracketTestHarness h, params Guid[] ids)
    {
        await using var context = h.ReadContext();
        var role = new UserRoleEntity { Id = Guid.NewGuid() };
        foreach (var id in ids)
            context.Add(new UserEntity
            {
                Id = id, Username = "p" + id.ToString("N")[..10], Email = id + "@example.invalid", IsActive = true, UserRole = role,
            });
        await context.SaveChangesAsync();
    }
}
