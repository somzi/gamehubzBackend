using GameHubz.Data.Base;
using GameHubz.Data.Context;
using GameHubz.DataModels.Consts;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Interfaces;
using GameHubz.Logic.Services;
using GameHubz.Logic.Utility;
using Microsoft.EntityFrameworkCore;

namespace GameHubz.Data.Repository
{
    public class MatchRepository : BaseRepository<ApplicationContext, MatchEntity>, IMatchRepository
    {
        public MatchRepository(
            ApplicationContext context,
            DateTimeProvider dateTimeProvider,
            IFilterExpressionBuilder filterExpressionBuilder,
            ISortStringBuilder sortStringBuilder,
            ILocalizationService localizationService)
            : base(context, dateTimeProvider, filterExpressionBuilder, sortStringBuilder, localizationService)
        {
        }

        /// <summary>
        /// Stages only help-request fields. A concurrent result or check-in must not be overwritten
        /// by the older match snapshot used to authorize this request. Saved with its chat note.
        /// </summary>
        public void UpdateAdminHelp(MatchEntity match, Guid modifiedBy)
        {
            var entry = this.ContextBase.Entry(match);
            entry.State = EntityState.Unchanged;
            entry.Property(m => m.AdminHelpRequested).IsModified = true;
            entry.Property(m => m.AdminHelpRequestedByUserId).IsModified = true;
            entry.Property(m => m.AdminHelpRequestedOn).IsModified = true;
            entry.Property(m => m.ModifiedBy).CurrentValue = modifiedBy;
            entry.Property(m => m.ModifiedBy).IsModified = true;
            entry.Property(m => m.ModifiedOn).CurrentValue = DateTime.UtcNow;
            entry.Property(m => m.ModifiedOn).IsModified = true;
        }

        public async Task<bool> AreAllMatchesFinishedInTournament(Guid tournamentId)
        {
            // NoShow (a double forfeit an admin closed) is terminal — it must not keep a league
            // from completing just because nobody played that fixture.
            var hasUnfinished = await this.BaseDbSet()
                .AnyAsync(m => m.TournamentId == tournamentId
                    && m.Status != MatchStatus.Completed
                    && m.Status != MatchStatus.NoShow);

            return !hasUnfinished;
        }

        public async Task<MatchAvailabilityDto?> GetAvailability(Guid id, Guid userId)
        {
            return await this.BaseDbSet()
                .Where(x => x.Id == id)
                .Select(x => new MatchAvailabilityDto
                {
                    MatchId = x.Id!.Value,
                    MySlotsJson = x.HomeParticipant!.UserId == userId
                         ? x.HomeSlotsJson
                         : x.AwaySlotsJson,
                    OpponentSlotsJson = x.HomeParticipant!.UserId == userId
                         ? x.AwaySlotsJson
                         : x.HomeSlotsJson,
                    MatchDeadline = x.RoundDeadline
                })
                .FirstOrDefaultAsync();
        }

        // Organizer view of the same data: both sides named, so a manager who is neither player
        // can see who answered and when. Team fixtures fall back to the team name — their slots
        // are set by whichever member answers for the side.
        public async Task<MatchAvailabilityAdminDto?> GetAvailabilityForAdmin(Guid id)
        {
            return await this.BaseDbSet()
                .Where(x => x.Id == id)
                .Select(x => new MatchAvailabilityAdminDto
                {
                    MatchId = x.Id!.Value,
                    ConfirmedTime = x.ScheduledStartTime,
                    MatchDeadline = x.RoundDeadline,
                    AgreedOutsideAppByUserId = x.ScheduledOutsideAppByUserId,
                    // Same nickname-or-username as the side rows, so the presser reads as they do above.
                    AgreedOutsideAppByName = x.ScheduledOutsideAppByUserId == null
                        ? null
                        : this.ContextBase.Set<UserEntity>()
                            .Where(u => u.Id == x.ScheduledOutsideAppByUserId)
                            .Select(u => string.IsNullOrWhiteSpace(u.Nickname) ? u.Username : u.Nickname)
                            .FirstOrDefault(),
                    Home = new MatchAvailabilitySideDto
                    {
                        UserId = x.HomeParticipant!.UserId,
                        // Nickname is persisted as "" when never set, so blank falls through to the
                        // username — same normalisation GetWithEvidence applies.
                        Name = x.HomeParticipant!.User != null
                            ? (string.IsNullOrWhiteSpace(x.HomeParticipant!.User!.Nickname)
                                ? x.HomeParticipant!.User!.Username
                                : x.HomeParticipant!.User!.Nickname)
                            : (x.HomeParticipant!.Team != null ? x.HomeParticipant!.Team!.TeamName : null),
                        AvatarUrl = x.HomeParticipant!.User != null ? x.HomeParticipant!.User!.AvatarUrl : null,
                        SlotsJson = x.HomeSlotsJson,
                        SubmittedOn = x.HomeSlotsSetOn,
                    },
                    Away = new MatchAvailabilitySideDto
                    {
                        UserId = x.AwayParticipant!.UserId,
                        Name = x.AwayParticipant!.User != null
                            ? (string.IsNullOrWhiteSpace(x.AwayParticipant!.User!.Nickname)
                                ? x.AwayParticipant!.User!.Username
                                : x.AwayParticipant!.User!.Nickname)
                            : (x.AwayParticipant!.Team != null ? x.AwayParticipant!.Team!.TeamName : null),
                        AvatarUrl = x.AwayParticipant!.User != null ? x.AwayParticipant!.User!.AvatarUrl : null,
                        SlotsJson = x.AwaySlotsJson,
                        SubmittedOn = x.AwaySlotsSetOn,
                    },
                })
                .FirstOrDefaultAsync();
        }

        public Task<List<MatchEntity>> GetByStageId(Guid groupStageId)
        {
            return this.BaseDbSet()
                .Where(m => m.TournamentStageId == groupStageId)
                .ToListAsync();
        }

        public Task<MatchSidesRow?> GetSides(Guid matchId)
        {
            return this.BaseDbSet()
                .Where(m => m.Id == matchId)
                .Select(m => new MatchSidesRow
                {
                    Status = m.Status,
                    BestOf = m.BestOf,
                    TiebreakBestOf = m.TiebreakBestOf,
                    RoundOpenAt = m.RoundOpenAt,
                    RoundDeadline = m.RoundDeadline,
                    RoundReminderStage = m.RoundReminderStage,
                    WinnerParticipantId = m.WinnerParticipantId,
                    HomeParticipantId = m.HomeParticipantId,
                    AwayParticipantId = m.AwayParticipantId,
                    HomeUserId = m.HomeUserId,
                    AwayUserId = m.AwayUserId,
                    HomeParticipantUserId = m.HomeParticipant != null ? m.HomeParticipant.UserId : null,
                    AwayParticipantUserId = m.AwayParticipant != null ? m.AwayParticipant.UserId : null,
                    ProposedByUserId = m.ProposedByUserId,
                    TournamentStatus = m.Tournament != null && m.Tournament.Hub != null ? m.Tournament.Status : null,
                })
                .FirstOrDefaultAsync();
        }

        // All matches in a tournament (BaseDbSet is no-tracking). The settle pass reloads this between
        // saves to read committed state; it crosses stages (DE WB ↔ LB feeders).
        public Task<List<MatchEntity>> GetAllByTournamentId(Guid tournamentId)
        {
            return this.BaseDbSet()
                .Where(m => m.TournamentId == tournamentId)
                .ToListAsync();
        }

        public void DetachAll() => this.ContextBase.ChangeTracker.Clear();

        // Every fixture that counts in the table: the played ones (Completed) and the double
        // walkovers (NoShow), which both sides lose without a point or a goal.
        public Task<List<GroupMatchStatsRow>> GetSettledSoloMatchStatsForGroup(Guid stageId, Guid? groupId, Guid? excludeMatchId)
        {
            return this.BaseDbSet()
                .AsNoTracking()
                .Where(m =>
                    m.TournamentStageId == stageId &&
                    m.TournamentGroupId == groupId &&
                    m.TeamMatchId == null &&
                    (m.Status == MatchStatus.Completed
                        || (m.Status == MatchStatus.NoShow && m.AwayParticipantId.HasValue)) &&
                    // Away may be null only for Swiss byes (home gets the free win);
                    // league/group matches always carry both participants.
                    m.HomeParticipantId.HasValue &&
                    (excludeMatchId == null || m.Id != excludeMatchId))
                .Select(m => new GroupMatchStatsRow
                {
                    HomeParticipantId = m.HomeParticipantId!.Value,
                    AwayParticipantId = m.AwayParticipantId,
                    HomeScore = m.HomeUserScore ?? 0,
                    AwayScore = m.AwayUserScore ?? 0,
                    // Goal difference must count real goals, not the headline. Under MatchWins the
                    // headline is the games-won tally, so a Bo3 won 2–1 would otherwise post 2 GF
                    // instead of the goals actually scored. Null on pre-series rows, where the
                    // headline IS the score — hence the fallback.
                    HomeGoals = m.HomeGoalsTotal ?? m.HomeUserScore ?? 0,
                    AwayGoals = m.AwayGoalsTotal ?? m.AwayUserScore ?? 0,
                    WinnerParticipantId = m.WinnerParticipantId,
                    IsDoubleNoShow = m.Status == MatchStatus.NoShow
                })
                .ToListAsync();
        }

        public Task<List<MatchEntity>> GetRoundForUpdate(Guid tournamentId, int roundNumber, Guid? stageId)
        {
            // Track original values so SaveChanges only writes fields changed by the round editor.
            var query = this.BaseDbSet().AsTracking()
                .Where(m => m.TournamentId == tournamentId && m.RoundNumber == roundNumber);
            if (stageId.HasValue) query = query.Where(m => m.TournamentStageId == stageId.Value);
            return query.ToListAsync();
        }

        public Task<List<MatchEntity>> GetByTournamentAndRound(Guid tournamentId, int roundNumber)
        {
            return this.BaseDbSet()
                .Where(m => m.TournamentId == tournamentId && m.RoundNumber == roundNumber)
                .ToListAsync();
        }

        // Round scoped to a single stage. Used by the round-schedule editor so a deadline set on,
        // say, Losers-Bracket round 2 doesn't also hit Winners-Bracket round 2 (separate stages,
        // shared RoundNumber). Team sub-matches inherit their parent's TournamentStageId, so this
        // works for team tournaments too where IsUpperBracket/Stage on the sub-match aren't set.
        public Task<List<MatchEntity>> GetByStageAndRound(Guid stageId, int roundNumber)
        {
            return this.BaseDbSet()
                .Where(m => m.TournamentStageId == stageId && m.RoundNumber == roundNumber)
                .ToListAsync();
        }

        // Same round, with both sides resolved. The round-wide walkover rewrites every unplayed row
        // of a round and then has to refresh the badge / stats cache of the players behind them, so
        // it needs the participants in one query instead of N GetWithStage calls.
        public Task<List<MatchEntity>> GetByStageAndRoundWithParticipants(Guid stageId, int roundNumber)
        {
            return this.BaseDbSet()
                .Include(x => x.HomeParticipant)
                .Include(x => x.AwayParticipant)
                .Where(m => m.TournamentStageId == stageId && m.RoundNumber == roundNumber)
                .ToListAsync();
        }

        // The user's own participant rows. A solo match is keyed by HomeParticipantId /
        // AwayParticipantId rather than by user, so this is the only way in from a user id.
        //
        // It is a separate round trip on purpose. Resolved inline as a join, the disjunction
        // "mine as home OR mine as away" crosses an outer-join boundary, and Postgres cannot
        // build a BitmapOr through that: it loses every participant-side path and falls back to
        // the Status index, reading every active match in the database and probing
        // TournamentParticipant by primary key for each survivor. Measured against production
        // data that plan read 4,497 index entries and did 376 PK probes to return 4 rows, at
        // 1,490 buffer hits. Keeping all four OR operands on Match's own columns reads 134 and
        // probes none, at 132 — and the join shape grew as O(active matches) per call against
        // O(calls) growth, so it was quadratic even though both fit in cache today.
        private async Task<List<Guid>> GetMyParticipantIds(Guid userId, bool includeRemoved = false)
        {
            var participants = this.ContextBase.Set<TournamentParticipantEntity>().AsNoTracking();
            if (includeRemoved) participants = participants.IgnoreQueryFilters();

            return await participants
                .Where(p => p.UserId == userId)
                .Select(p => p.Id!.Value)
                .ToListAsync();
        }

        // The set of "active" matches for a user — in-progress tournament, not yet finished,
        // round open, and the user is one of the two sides (solo participant or team sub-match
        // player). Shared by the My-Matches list and the Tournaments-tab badge projection.
        // myParticipantIds must come from GetMyParticipantIds — see the note there for why the
        // solo side is matched by id set instead of joined.
        private static System.Linq.Expressions.Expression<Func<MatchEntity, bool>> ActiveForUserPredicate(
            Guid userId, List<Guid> myParticipantIds, DateTime now)
            => x =>
                // Only actionable matches need a live hub. Completed match queries below
                // must keep results even after the hub is removed or the tournament cancelled.
                x.Tournament!.Status == TournamentStatus.InProgress && x.Tournament.Hub != null &&
                // TieBreakRequired is still an active match: the series was reported but finished
                // level, so the match is reported but undecided and awaiting a tiebreak. Leaving
                // it out would drop the match off "My Matches" (and the badge) exactly when the
                // players need to act on it.
                (x.Status == MatchStatus.Pending || x.Status == MatchStatus.Scheduled
                    || x.Status == MatchStatus.TieBreakRequired) &&
                // Round must have started: no RoundOpenAt set is fine, but if set it must not be in the future
                (x.RoundOpenAt == null || x.RoundOpenAt <= now) &&
                (
                    // SOLO matches: HomeUserId/AwayUserId are null, so match on the user's own
                    // participant ids. Both sides must be set — a half-filled slot is not playable.
                    (x.TeamMatchId == null && x.HomeParticipantId != null && x.AwayParticipantId != null &&
                        (myParticipantIds.Contains(x.HomeParticipantId.Value)
                            || myParticipantIds.Contains(x.AwayParticipantId.Value)))
                    ||
                    // TEAM sub-matches: use the explicit user columns
                    (x.TeamMatchId != null && (x.HomeUserId == userId || x.AwayUserId == userId))
                );

        public async Task<List<MatchBadgeRow>> GetActiveForUserBadge(Guid userId)
        {
            var now = DateTime.UtcNow;
            var myParticipantIds = await GetMyParticipantIds(userId);

            return await this.BaseDbSet()
                .AsNoTracking()
                .Where(ActiveForUserPredicate(userId, myParticipantIds, now))
                .Select(x => new MatchBadgeRow
                {
                    Id = x.Id!.Value,
                    Status = x.Status,
                    ProposedByUserId = x.ProposedByUserId,
                })
                .ToListAsync();
        }

        // Open "admin help" requests across every tournament owned by the given hubs.
        // Drives the organizer AdminHelpRequests badge. Indexed on AdminHelpRequested.
        public async Task<int> CountAdminHelpForHubs(List<Guid> hubIds)
        {
            if (hubIds == null || hubIds.Count == 0) return 0;

            return await this.BaseDbSet()
                .CountAsync(m => m.AdminHelpRequested
                    && m.Tournament!.HubId != null
                    && hubIds.Contains(m.Tournament.HubId.Value)
                    && m.Tournament.Status == TournamentStatus.InProgress);
        }

        // Per-tournament open admin-help counts across the given hubs — feeds the cascade badge.
        public async Task<List<TournamentCountRow>> GetAdminHelpCountsByTournament(List<Guid> hubIds)
        {
            if (hubIds == null || hubIds.Count == 0) return new List<TournamentCountRow>();

            return await this.BaseDbSet()
                .Where(m => m.AdminHelpRequested
                    && m.Tournament!.HubId != null
                    && hubIds.Contains(m.Tournament.HubId.Value)
                    && m.Tournament.Status == TournamentStatus.InProgress)
                .GroupBy(m => new { m.TournamentId, HubId = m.Tournament!.HubId!.Value, Status = (int)m.Tournament!.Status })
                .Select(g => new TournamentCountRow
                {
                    TournamentId = g.Key.TournamentId,
                    HubId = g.Key.HubId,
                    Status = g.Key.Status,
                    Count = g.Count()
                })
                .ToListAsync();
        }

        // Matches awaiting result approval (a result was proposed but not yet confirmed) across every
        // tournament owned by the given hubs. Mirrors the admin-help counts so the organizer's pending
        // result approvals cascade to the hub / tournament badges the same way. A proposal only exists
        // in approval mode, so ProposedByUserId != null already scopes this to approval-mode tournaments.
        public async Task<int> CountPendingApprovalsForHubs(List<Guid> hubIds)
        {
            if (hubIds == null || hubIds.Count == 0) return 0;

            return await this.BaseDbSet()
                .CountAsync(m => m.ProposedByUserId != null
                    && m.Tournament!.HubId != null
                    && hubIds.Contains(m.Tournament.HubId.Value)
                    && m.Tournament.Status == TournamentStatus.InProgress);
        }

        // Per-tournament pending result-approval counts across the given hubs — feeds the cascade badge.
        public async Task<List<TournamentCountRow>> GetPendingApprovalCountsByTournament(List<Guid> hubIds)
        {
            if (hubIds == null || hubIds.Count == 0) return new List<TournamentCountRow>();

            return await this.BaseDbSet()
                .Where(m => m.ProposedByUserId != null
                    && m.Tournament!.HubId != null
                    && hubIds.Contains(m.Tournament.HubId.Value)
                    && m.Tournament.Status == TournamentStatus.InProgress)
                .GroupBy(m => new { m.TournamentId, HubId = m.Tournament!.HubId!.Value, Status = (int)m.Tournament!.Status })
                .Select(g => new TournamentCountRow
                {
                    TournamentId = g.Key.TournamentId,
                    HubId = g.Key.HubId,
                    Status = g.Key.Status,
                    Count = g.Count()
                })
                .ToListAsync();
        }

        /// <summary>Whether this match is currently running a ready check the user can act on.</summary>
        private static bool RunsCheckIn(MatchEntity match)
            => match.Tournament!.RequireMatchCheckIn
            && match.ScheduledStartTime.HasValue
            && match.Status == MatchStatus.Scheduled
            && match.CheckInResolvedOn == null;

        public async Task<List<MatchOverviewDto>> GetByUser(Guid userId)
        {
            var now = DateTime.UtcNow;
            var myParticipantIds = await GetMyParticipantIds(userId);

            var matches = await this.BaseDbSet()
                .AsNoTracking()
                .Where(ActiveForUserPredicate(userId, myParticipantIds, now))
                .Include(x => x.Tournament).ThenInclude(t => t!.Hub)
                // Needed to tell a knockout match from a group one — they can be played over
                // different lengths in a two-phase tournament.
                .Include(x => x.TournamentStage)
                .Include(x => x.HomeParticipant).ThenInclude(p => p!.User)
                .Include(x => x.AwayParticipant).ThenInclude(p => p!.User)
                .Include(x => x.HomeUser)
                .Include(x => x.AwayUser)
                .OrderByDescending(x => x.ModifiedOn)
                .ToListAsync();

            var result = new List<MatchOverviewDto>();

            foreach (var match in matches)
            {
                // Resolve actual user IDs: prefer explicit columns, fall back to participant
                Guid? homeUserId = match.HomeUserId ?? match.HomeParticipant?.UserId;
                Guid? awayUserId = match.AwayUserId ?? match.AwayParticipant?.UserId;

                if (homeUserId != userId && awayUserId != userId)
                    continue;

                bool iAmHome = homeUserId == userId;

                // Resolve user info: prefer HomeUser/AwayUser, fall back to Participant.User
                var homeUser = match.HomeUser ?? match.HomeParticipant?.User;
                var awayUser = match.AwayUser ?? match.AwayParticipant?.User;

                var me = iAmHome ? homeUser : awayUser;
                var opponent = iAmHome ? awayUser : homeUser;

                result.Add(new MatchOverviewDto
                {
                    Id = match.Id!.Value,
                    HubName = match.Tournament!.Hub?.Name ?? string.Empty,
                    TournamentName = match.Tournament.Name,
                    TournamentId = match.TournamentId,
                    Status = match.Status,
                    ScheduledTime = match.ScheduledStartTime,
                    RoundDeadline = match.RoundDeadline,
                    UserNickname = me?.Nickname ?? me?.Username ?? "Unknown",
                    OpponentName = opponent?.Username ?? "Unknown",
                    OpponentNickname = opponent?.Nickname ?? opponent?.Username ?? "Unknown",
                    OpponentAvatarUrl = opponent?.AvatarUrl,
                    // Match override wins over the tournament default, matching how the result
                    // path resolves it — the card must name the format the match will be played in.
                    BestOf = match.BestOf ?? SeriesEvaluator.DefaultBestOfFor(
                        match.Tournament!.Format, match.TournamentStage?.Type,
                        match.Tournament.BestOf, match.Tournament.KnockoutBestOf),
                    SeriesWinCondition = match.Tournament!.SeriesWinCondition,
                    IsHome = iAmHome,
                    RequireMatchCheckIn = match.Tournament!.RequireMatchCheckIn,
                    CheckInGraceMinutes = match.Tournament!.RequireMatchCheckIn
                        ? MatchCheckInRules.ResolveGraceMinutes(match.Tournament.CheckInGraceMinutes)
                        : null,
                    HomeCheckedInOn = match.HomeCheckedInOn,
                    AwayCheckedInOn = match.AwayCheckedInOn,
                    // Only a match that can still be turned up for carries a window; a played or
                    // already-ruled one would otherwise hand the card a stale countdown.
                    CheckInOpensAt = RunsCheckIn(match) ? MatchCheckInRules.OpensAt(match.ScheduledStartTime!.Value) : null,
                    CheckInDeadline = RunsCheckIn(match)
                        ? MatchCheckInRules.Deadline(
                            match.ScheduledStartTime!.Value,
                            match.HomeCheckedInOn,
                            match.AwayCheckedInOn,
                            MatchCheckInRules.ResolveGraceMinutes(match.Tournament.CheckInGraceMinutes))
                        : null,
                });
            }

            return result;
        }

        public Task<MatchUploadDto> GetForMatchEvidence(Guid matchId)
        {
            return this.BaseDbSet()
                .Where(x => x.Id == matchId)
                .Select(x => new MatchUploadDto
                {
                    Id = x.Id!.Value,
                    HubName = x.Tournament!.Hub != null ? x.Tournament.Hub.Name : string.Empty,
                    TournamentName = x.Tournament!.Name
                })
                .FirstAsync();
        }

        // A double no-show in solo elimination is a completed feeder for the bracket only.
        // A legacy score (including 0-0), a winner or even one stored game is still a result.
        // Only the match's own IsDeleted counts: removing a tournament, a hub or one player's entry
        // later must not take a played match away from the players who played it.
        private IQueryable<MatchEntity> ProfileResults() => this.BaseDbSet()
            .IgnoreQueryFilters()
            .Where(m => !m.IsDeleted && m.Status == MatchStatus.Completed &&
                (m.TeamMatchId != null || m.WinnerParticipantId != null ||
                 m.HomeUserScore != null || m.AwayUserScore != null ||
                 m.HomeGoalsTotal != null || m.AwayGoalsTotal != null ||
                 (!string.IsNullOrEmpty(m.GamesJson) && m.GamesJson != "[]") ||
                 m.TournamentStage == null ||
                 (m.TournamentStage.Type != StageType.SingleEliminationBracket &&
                  m.TournamentStage.Type != StageType.DoubleEliminationWinnersBracket &&
                  m.TournamentStage.Type != StageType.DoubleEliminationLosersBracket)));

        // The one place that applies AnnulledMatchRules to the profile numbers.
        private static IQueryable<MatchEntity> Counted(IQueryable<MatchEntity> matches)
            => AnnulledMatchRules.CountInStatistics ? matches : matches.Where(m => m.AnnulledOn == null);

        private async Task<IQueryable<MatchEntity>> GetCountedMatchesByUserId(Guid userId)
            => Counted(await GetCompletedMatchesByUserId(userId));

        // History lists annulled matches as well; every number goes through GetCountedMatchesByUserId.
        private async Task<IQueryable<MatchEntity>> GetCompletedMatchesByUserId(Guid userId)
        {
            // Resolve the participant rows first, as in the badge query. Keeping the
            // membership filter on Match's own columns lets PostgreSQL use the participant
            // and user indexes instead of filtering all completed matches after two joins.
            var myParticipantIds = await GetMyParticipantIds(userId, includeRemoved: true);

            // Who played a match: the two players on the row when it carries both, otherwise whoever
            // holds the spots. A team sub-match always carries its lineup; a solo match carries its
            // players from the moment it is completed (older rows since migration 104), so a played
            // match stays with the player who played it — not the spot's later holder.
            // Every "am I home" below follows the same rule, so a player who later takes over the
            // opponent's spot can't turn their own old loss into a win.
            return ProfileResults()
                .Where(m => ((m.TeamMatchId == null && (m.HomeUserId == null || m.AwayUserId == null) && m.HomeParticipantId != null && m.AwayParticipantId != null &&
                        (myParticipantIds.Contains(m.HomeParticipantId.Value)
                            || myParticipantIds.Contains(m.AwayParticipantId.Value)))
                    || (m.HomeUserId != null && m.AwayUserId != null &&
                        (m.HomeUserId == userId || m.AwayUserId == userId))));
        }

        // One stable order for history pages, form, streaks and the last meeting.
        // Undated games stay in history. Editing a score must never move a game to the front.
        private static IOrderedQueryable<MatchEntity> NewestFirst(IQueryable<MatchEntity> matches) =>
            matches
                .OrderBy(m => m.ScheduledStartTime == null)
                .ThenByDescending(m => m.ScheduledStartTime)
                .ThenByDescending(m => m.Id);

        public async Task<List<MatchListItemDto>> GetLastMatchesByUserId(Guid userId, int pageSize, int pageNumber)
        {
            var matches = await GetCompletedMatchesByUserId(userId);
            return await NewestFirst(matches)
                .Skip(pageNumber * pageSize)
                .Take(pageSize)
                .Select(m => new MatchListItemDto
                {
                    MatchId = m.Id!.Value,
                    IsAnnulled = m.AnnulledOn != null,
                    HubName = m.Tournament!.Hub != null && !m.Tournament.Hub.IsDeleted ? m.Tournament.Hub.Name : string.Empty,
                    TournamentName = m.Tournament!.Name,
                    ScheduledTime = m.ScheduledStartTime,
                    OpponentName = (m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? (m.AwayUser != null && !m.AwayUser.IsDeleted ? m.AwayUser.Username
                            : (m.AwayParticipant != null && m.AwayParticipant.User != null && !m.AwayParticipant.User.IsDeleted ? m.AwayParticipant.User.Username : "Unknown"))
                        : (m.HomeUser != null && !m.HomeUser.IsDeleted ? m.HomeUser.Username
                            : (m.HomeParticipant != null && m.HomeParticipant.User != null && !m.HomeParticipant.User.IsDeleted ? m.HomeParticipant.User.Username : "Unknown")),
                    OpponentAvatarUrl = (m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? (m.AwayUser != null && !m.AwayUser.IsDeleted ? m.AwayUser.AvatarUrl
                            : (m.AwayParticipant != null && m.AwayParticipant.User != null && !m.AwayParticipant.User.IsDeleted ? m.AwayParticipant.User.AvatarUrl : null))
                        : (m.HomeUser != null && !m.HomeUser.IsDeleted ? m.HomeUser.AvatarUrl
                            : (m.HomeParticipant != null && m.HomeParticipant.User != null && !m.HomeParticipant.User.IsDeleted ? m.HomeParticipant.User.AvatarUrl : null)),
                    OpponentScore = (m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? m.AwayUserScore
                        : m.HomeUserScore,
                    UserScore = (m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? m.HomeUserScore
                        : m.AwayUserScore,
                    UserAvatarUrl = (m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? (m.HomeUser != null && !m.HomeUser.IsDeleted ? m.HomeUser.AvatarUrl
                            : (m.HomeParticipant != null && m.HomeParticipant.User != null && !m.HomeParticipant.User.IsDeleted ? m.HomeParticipant.User.AvatarUrl : null))
                        : (m.AwayUser != null && !m.AwayUser.IsDeleted ? m.AwayUser.AvatarUrl
                            : (m.AwayParticipant != null && m.AwayParticipant.User != null && !m.AwayParticipant.User.IsDeleted ? m.AwayParticipant.User.AvatarUrl : null)),
                    Username = (m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? (m.HomeUser != null && !m.HomeUser.IsDeleted ? m.HomeUser.Username
                            : (m.HomeParticipant != null && m.HomeParticipant.User != null && !m.HomeParticipant.User.IsDeleted ? m.HomeParticipant.User.Username : "Unknown"))
                        : (m.AwayUser != null && !m.AwayUser.IsDeleted ? m.AwayUser.Username
                            : (m.AwayParticipant != null && m.AwayParticipant.User != null && !m.AwayParticipant.User.IsDeleted ? m.AwayParticipant.User.Username : "Unknown")),
                    IsWin = m.WinnerParticipantId != null &&
                        ((m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                            ? m.WinnerParticipantId == m.HomeParticipantId
                            : m.WinnerParticipantId == m.AwayParticipantId),
                })
                .ToListAsync();
        }

        public async Task<List<PerformanceDto>> GetPerformanceByUserId(Guid userId)
        {
            var matches = await GetCountedMatchesByUserId(userId);
            return await NewestFirst(matches)
                .Take(10)
                .Select(m => new PerformanceDto
                {
                    IsWin = m.WinnerParticipantId != null &&
                        ((m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                            ? m.WinnerParticipantId == m.HomeParticipantId
                            : m.WinnerParticipantId == m.AwayParticipantId),
                })
                .ToListAsync();
        }

        public async Task<List<PerformanceV2Dto>> GetPerformanceByUserIdV2(Guid userId)
        {
            // Keep the ten most recent outcomes in newest-first order.
            var matches = await GetCountedMatchesByUserId(userId);
            var recent = await NewestFirst(matches)
                .Take(10)
                .Select(m => new PerformanceV2Dto
                {
                    Outcome = m.WinnerParticipantId == null
                        ? "D"
                        : ((m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                            ? m.HomeParticipantId
                            : m.AwayParticipantId) == m.WinnerParticipantId
                            ? "W"
                            : "L",
                })
                .ToListAsync();

            return recent;
        }

        // GetPerformanceByUserIdV2 without its Take(10): every completed match's outcome, newest
        // first. The profile takes Recent Form (the first ten) and the longest win streak from this
        // one list, so the streak costs no second scan of the user's matches.
        public async Task<List<string>> GetOutcomesByUserId(Guid userId)
        {
            var matches = await GetCountedMatchesByUserId(userId);
            return await NewestFirst(matches)
                .Select(m => m.WinnerParticipantId == null
                    ? "D"
                    : ((m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? m.HomeParticipantId
                        : m.AwayParticipantId) == m.WinnerParticipantId
                        ? "W"
                        : "L")
                .ToListAsync();
        }

        // Head-to-head between two users. Filters on the same participant/team-match dual model
        // GetLastMatchesByUserId uses, aggregates outcomes in memory (typical H2H count is small
        // enough that the trip is cheaper than mirrored SQL branches), and snapshots the most
        // recent match for the "Last meeting" card.
        public async Task<HeadToHeadDto> GetHeadToHead(Guid userId, Guid opponentId)
        {
            // Resolve both players' solo participant IDs in one round trip. The
            // membership predicate then uses Match's indexed columns on both sides.
            var participants = await this.ContextBase.Set<TournamentParticipantEntity>()
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(p => p.UserId == userId || p.UserId == opponentId)
                .Select(p => new { Id = p.Id!.Value, p.UserId })
                .ToListAsync();
            var myIds = participants.Where(p => p.UserId == userId).Select(p => p.Id).ToList();
            var opponentIds = participants.Where(p => p.UserId == opponentId).Select(p => p.Id).ToList();

            // Same "players on the row first, then the spots" rule as GetCompletedMatchesByUserId.
            var meetings = ProfileResults()
                .AsNoTracking()
                .Where(m => ((m.TeamMatchId == null && (m.HomeUserId == null || m.AwayUserId == null) && m.HomeParticipantId != null && m.AwayParticipantId != null
                            && ((myIds.Contains(m.HomeParticipantId.Value) && opponentIds.Contains(m.AwayParticipantId.Value))
                                || (opponentIds.Contains(m.HomeParticipantId.Value) && myIds.Contains(m.AwayParticipantId.Value))))
                        || (m.HomeUserId != null && m.AwayUserId != null
                            && ((m.HomeUserId == userId && m.AwayUserId == opponentId)
                                || (m.HomeUserId == opponentId && m.AwayUserId == userId)))));
            var rows = await NewestFirst(Counted(meetings))
                .Select(m => new
                {
                    m.WinnerParticipantId,
                    m.HomeParticipantId,
                    m.AwayParticipantId,
                    m.HomeUserId,
                    HomeUserFromParticipant = m.HomeParticipant != null ? m.HomeParticipant.UserId : (Guid?)null,
                    m.HomeUserScore,
                    m.AwayUserScore,
                    m.ScheduledStartTime,
                    m.ModifiedOn,
                    TournamentName = m.Tournament!.Name,
                    HubName = m.Tournament!.Hub != null && !m.Tournament.Hub.IsDeleted ? m.Tournament.Hub.Name : string.Empty,
                })
                .ToListAsync();

            var dto = new HeadToHeadDto { TotalMatches = rows.Count };

            for (int i = 0; i < rows.Count; i++)
            {
                var m = rows[i];
                Guid? homeUserId = m.HomeUserId ?? m.HomeUserFromParticipant;
                bool iAmHome = homeUserId == userId;

                if (m.WinnerParticipantId == null)
                    dto.Draws++;
                else
                {
                    Guid? myParticipant = iAmHome ? m.HomeParticipantId : m.AwayParticipantId;
                    if (m.WinnerParticipantId == myParticipant) dto.MyWins++;
                    else dto.OpponentWins++;
                }

                // Rows are ordered newest-first, so the 0th row is the last meeting.
                if (i == 0)
                {
                    dto.LastMatchTime = m.ScheduledStartTime ?? m.ModifiedOn;
                    dto.LastMyScore = iAmHome ? m.HomeUserScore : m.AwayUserScore;
                    dto.LastOpponentScore = iAmHome ? m.AwayUserScore : m.HomeUserScore;
                    dto.LastOutcome = m.WinnerParticipantId == null
                        ? "D"
                        : m.WinnerParticipantId == (iAmHome ? m.HomeParticipantId : m.AwayParticipantId) ? "W" : "L";
                    dto.LastTournamentName = m.TournamentName;
                    dto.LastHubName = m.HubName;
                }
            }

            return dto;
        }

        public async Task<PlayerStatsDto> GetStatsByUserId(Guid userId)
        {
            var matches = await GetCountedMatchesByUserId(userId);
            var stats = await matches
            .GroupBy(_ => 1)
            .Select(g => new PlayerStatsDto
            {
                TotalMatches = g.Count(),
                Wins = g.Count(m => m.WinnerParticipantId != null &&
                    ((m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? m.WinnerParticipantId == m.HomeParticipantId
                        : m.WinnerParticipantId == m.AwayParticipantId)),
                Losses = g.Count(m => m.WinnerParticipantId != null &&
                    ((m.HomeUserId != null && m.AwayUserId != null ? m.HomeUserId == userId : m.HomeParticipant!.UserId == userId)
                        ? m.WinnerParticipantId != m.HomeParticipantId
                        : m.WinnerParticipantId != m.AwayParticipantId))
            })
             .FirstOrDefaultAsync();

            return stats ?? new PlayerStatsDto();
        }

        public async Task<MatchResultDetailDto?> GetWithEvidence(Guid id)
        {
            var result = await this.BaseDbSet()
                .Where(x => x.Id == id)
                .Select(x => new MatchResultDetailDto
                {
                    TournamentStatus = x.Tournament!.Status,
                    Status = x.Status,
                    // Nickname is persisted as "" (entity default) when the user never set one,
                    // so ?? alone leaks the empty string and the mobile modal falls back to its
                    // "Home"/"Away" placeholders. Treat blank as unset and use Username.
                    AwayUser = string.IsNullOrWhiteSpace(x.AwayParticipant!.User!.Nickname)
                        ? x.AwayParticipant!.User!.Username
                        : x.AwayParticipant!.User!.Nickname!,
                    HomeUser = string.IsNullOrWhiteSpace(x.HomeParticipant!.User!.Nickname)
                        ? x.HomeParticipant!.User!.Username
                        : x.HomeParticipant!.User!.Nickname!,
                    // Both identities separately, so the client can label which is which. Same
                    // blank-nickname normalization as above, here surfacing as null.
                    HomeUsername = x.HomeParticipant!.User!.Username,
                    AwayUsername = x.AwayParticipant!.User!.Username,
                    HomeNickname = string.IsNullOrWhiteSpace(x.HomeParticipant!.User!.Nickname)
                        ? null
                        : x.HomeParticipant!.User!.Nickname,
                    AwayNickname = string.IsNullOrWhiteSpace(x.AwayParticipant!.User!.Nickname)
                        ? null
                        : x.AwayParticipant!.User!.Nickname,
                    AwayUserId = x.AwayParticipant!.UserId,
                    HomeUserId = x.HomeParticipant!.UserId,
                    AwayUserScore = x.AwayUserScore ?? 0,
                    HomeUserScore = x.HomeUserScore ?? 0,
                    EvidenceItems = x.MatchEvidences!
                        .Select(e => new MatchEvidenceItemDto { Url = e.Url!, MediaType = e.MediaType })
                        .ToList(),
                    ScheduledTime = x.ScheduledStartTime,
                    HomeUserAvatarUrl = x.HomeParticipant.User.AvatarUrl,
                    AwayUserAvatarUrl = x.AwayParticipant.User.AvatarUrl,
                    // Raw ISO codes only — the flag and the country name are catalog lookups on the
                    // DTO, which do not translate to SQL.
                    HomeUserCountry = x.HomeParticipant.User.Country,
                    AwayUserCountry = x.AwayParticipant.User.Country,
                    RequireResultApproval = x.Tournament!.RequireResultApproval,
                    // Ready check: the setting plus the raw stamps. The window around them is
                    // arithmetic (MatchCheckInRules) the service applies after materialization —
                    // it does not translate to SQL.
                    RequireMatchCheckIn = x.Tournament!.RequireMatchCheckIn,
                    CheckInGraceMinutes = x.Tournament!.CheckInGraceMinutes,
                    HomeCheckedInOn = x.HomeCheckedInOn,
                    AwayCheckedInOn = x.AwayCheckedInOn,
                    RequireResultVerification = x.Tournament!.RequireResultVerification,
                    AllowScheduleOutsideApp = x.Tournament!.AllowScheduleOutsideApp,
                    RequireAvailabilityForChat = x.Tournament!.RequireAvailabilityForChat,
                    HasResultVerifications = x.ResultVerifications!.Any(v =>
                        v.Status == MatchVerificationStatus.Verified || v.Status == MatchVerificationStatus.Failed),
                    ProposedHomeScore = x.ProposedHomeScore,
                    ProposedAwayScore = x.ProposedAwayScore,
                    ProposedByUserId = x.ProposedByUserId,
                    HubOwnerUserId = x.Tournament!.Hub!.UserId,
                    AdminHelpRequested = x.AdminHelpRequested,
                    AdminHelpRequestedByUserId = x.AdminHelpRequestedByUserId,
                    // Series format, already resolved: the match override wins, else the tournament
                    // default — so the caller never has to coalesce the two.
                    // Inherits the PHASE default: a two-phase tournament (groups or Swiss, then a
                    // bracket) can run its knockout over a different length. Spelled out inline
                    // because this has to translate to SQL.
                    BestOf = x.BestOf ?? (
                        x.Tournament!.KnockoutBestOf != null
                        && (x.Tournament.Format == TournamentFormat.GroupsThenSingleElimination
                            || x.Tournament.Format == TournamentFormat.GroupsThenDoubleElimination
                            || x.Tournament.Format == TournamentFormat.GroupStageWithKnockout
                            || x.Tournament.Format == TournamentFormat.Swiss)
                        && x.TournamentStage != null
                        && (x.TournamentStage.Type == StageType.SingleEliminationBracket
                            || x.TournamentStage.Type == StageType.DoubleEliminationWinnersBracket
                            || x.TournamentStage.Type == StageType.DoubleEliminationLosersBracket
                            || x.TournamentStage.Type == StageType.PlayIn)
                            ? x.Tournament.KnockoutBestOf!.Value
                            : x.Tournament.BestOf),
                    TiebreakBestOf = x.TiebreakBestOf ?? x.Tournament!.TiebreakBestOf,
                    SeriesWinCondition = x.Tournament!.SeriesWinCondition,
                    GamesJson = x.GamesJson,
                    ProposedGamesJson = x.ProposedGamesJson,
                    // Mirrors BracketService.IsPendingSoloTieBreak so the client only offers a
                    // tiebreak where the server would accept one.
                    AllowsTieBreak = x.TeamMatchId == null
                        && x.TournamentStage != null
                        && (x.TournamentStage.Type == StageType.SingleEliminationBracket
                            || x.TournamentStage.Type == StageType.DoubleEliminationWinnersBracket
                            || x.TournamentStage.Type == StageType.DoubleEliminationLosersBracket
                            || x.TournamentStage.Type == StageType.PlayIn),
                })
                .FirstOrDefaultAsync();

            // Both API fields describe the same evidence. Build the legacy URL list after
            // materialization so SQL does not join the evidence collection to itself.
            if (result != null)
                result.Evidences = result.EvidenceItems.Select(e => e.Url).ToList();

            return result;
        }

        public async Task<List<MatchAdminHelpItemDto>> GetAdminHelpRequests(Guid tournamentId)
        {
            // Direct HomeUserId/AwayUserId cover team sub-matches; solo matches resolve through participants.
            return await this.BaseDbSet()
                .Where(x => x.TournamentId == tournamentId && x.AdminHelpRequested)
                .OrderBy(x => x.AdminHelpRequestedOn)
                .Select(x => new MatchAdminHelpItemDto
                {
                    MatchId = x.Id!.Value,
                    TeamMatchId = x.TeamMatchId,
                    RoundNumber = x.RoundNumber,
                    GroupName = x.TournamentGroup != null ? x.TournamentGroup.Name : null,
                    HomeTeamName = x.TeamMatch != null && x.TeamMatch.HomeTeamParticipant != null && x.TeamMatch.HomeTeamParticipant.Team != null
                        ? x.TeamMatch.HomeTeamParticipant.Team.TeamName : null,
                    AwayTeamName = x.TeamMatch != null && x.TeamMatch.AwayTeamParticipant != null && x.TeamMatch.AwayTeamParticipant.Team != null
                        ? x.TeamMatch.AwayTeamParticipant.Team.TeamName : null,
                    Status = x.Status,
                    ScheduledStartTime = x.ScheduledStartTime,
                    RequestedByUserId = x.AdminHelpRequestedByUserId,
                    RequestedOn = x.AdminHelpRequestedOn,
                    RequestedByUsername =
                        x.AdminHelpRequestedByUserId == null ? null
                        : x.HomeUser != null && x.HomeUserId == x.AdminHelpRequestedByUserId ? x.HomeUser.Username
                        : x.AwayUser != null && x.AwayUserId == x.AdminHelpRequestedByUserId ? x.AwayUser.Username
                        : x.HomeParticipant != null && x.HomeParticipant.UserId == x.AdminHelpRequestedByUserId ? x.HomeParticipant.User!.Username
                        : x.AwayParticipant != null && x.AwayParticipant.UserId == x.AdminHelpRequestedByUserId ? x.AwayParticipant.User!.Username
                        : null,
                    HomeUserId = x.HomeUserId ?? (x.HomeParticipant != null ? x.HomeParticipant.UserId : null),
                    HomeUsername = x.HomeUser != null ? x.HomeUser.Username
                        : x.HomeParticipant != null && x.HomeParticipant.User != null ? x.HomeParticipant.User.Username : null,
                    HomeAvatarUrl = x.HomeUser != null ? x.HomeUser.AvatarUrl
                        : x.HomeParticipant != null && x.HomeParticipant.User != null ? x.HomeParticipant.User.AvatarUrl : null,
                    AwayUserId = x.AwayUserId ?? (x.AwayParticipant != null ? x.AwayParticipant.UserId : null),
                    AwayUsername = x.AwayUser != null ? x.AwayUser.Username
                        : x.AwayParticipant != null && x.AwayParticipant.User != null ? x.AwayParticipant.User.Username : null,
                    AwayAvatarUrl = x.AwayUser != null ? x.AwayUser.AvatarUrl
                        : x.AwayParticipant != null && x.AwayParticipant.User != null ? x.AwayParticipant.User.AvatarUrl : null,
                })
                .ToListAsync();
        }

        public async Task<List<MatchPendingApprovalItemDto>> GetPendingApprovalMatches(Guid tournamentId)
        {
            // A match awaits approval when a result has been proposed but not yet applied
            // (ProposedByUserId is cleared on approve/reject). Direct HomeUserId/AwayUserId
            // cover team sub-matches; solo matches resolve through participants.
            return await this.BaseDbSet()
                .Where(x => x.TournamentId == tournamentId && x.ProposedByUserId != null)
                .OrderBy(x => x.RoundNumber)
                .Select(x => new MatchPendingApprovalItemDto
                {
                    MatchId = x.Id!.Value,
                    RoundNumber = x.RoundNumber,
                    GroupName = x.TournamentGroup != null ? x.TournamentGroup.Name : null,
                    HomeTeamName = x.TeamMatch != null && x.TeamMatch.HomeTeamParticipant != null && x.TeamMatch.HomeTeamParticipant.Team != null
                        ? x.TeamMatch.HomeTeamParticipant.Team.TeamName : null,
                    AwayTeamName = x.TeamMatch != null && x.TeamMatch.AwayTeamParticipant != null && x.TeamMatch.AwayTeamParticipant.Team != null
                        ? x.TeamMatch.AwayTeamParticipant.Team.TeamName : null,
                    Status = x.Status,
                    ScheduledStartTime = x.ScheduledStartTime,
                    ProposedHomeScore = x.ProposedHomeScore,
                    ProposedAwayScore = x.ProposedAwayScore,
                    ProposedByUserId = x.ProposedByUserId,
                    ProposedByUsername =
                        x.ProposedByUserId == null ? null
                        : x.HomeUser != null && x.HomeUserId == x.ProposedByUserId ? x.HomeUser.Username
                        : x.AwayUser != null && x.AwayUserId == x.ProposedByUserId ? x.AwayUser.Username
                        : x.HomeParticipant != null && x.HomeParticipant.UserId == x.ProposedByUserId ? x.HomeParticipant.User!.Username
                        : x.AwayParticipant != null && x.AwayParticipant.UserId == x.ProposedByUserId ? x.AwayParticipant.User!.Username
                        : null,
                    HomeUserId = x.HomeUserId ?? (x.HomeParticipant != null ? x.HomeParticipant.UserId : null),
                    HomeUsername = x.HomeUser != null ? x.HomeUser.Username
                        : x.HomeParticipant != null && x.HomeParticipant.User != null ? x.HomeParticipant.User.Username : null,
                    HomeAvatarUrl = x.HomeUser != null ? x.HomeUser.AvatarUrl
                        : x.HomeParticipant != null && x.HomeParticipant.User != null ? x.HomeParticipant.User.AvatarUrl : null,
                    AwayUserId = x.AwayUserId ?? (x.AwayParticipant != null ? x.AwayParticipant.UserId : null),
                    AwayUsername = x.AwayUser != null ? x.AwayUser.Username
                        : x.AwayParticipant != null && x.AwayParticipant.User != null ? x.AwayParticipant.User.Username : null,
                    AwayAvatarUrl = x.AwayUser != null ? x.AwayUser.AvatarUrl
                        : x.AwayParticipant != null && x.AwayParticipant.User != null ? x.AwayParticipant.User.AvatarUrl : null,
                })
                .ToListAsync();
        }

        public async Task<MatchEntity?> GetWithParticipants(Guid matchId)
        {
            return await this.BaseDbSet()
                .Include(x => x.TournamentStage)
                .Include(x => x.HomeParticipant)
                    .ThenInclude(p => p!.Team)
                        .ThenInclude(t => t!.Members)
                .Include(x => x.AwayParticipant)
                    .ThenInclude(p => p!.Team)
                        .ThenInclude(t => t!.Members)
                .Where(x => x.Id == matchId)
                .FirstOrDefaultAsync();
        }

        /// <summary>
        /// Claims a scheduled match for a ready-check ruling: stamps CheckInResolvedOn, but only
        /// while it is still null and the match is still scheduled. The stamp doubles as the claim,
        /// so a second API instance sweeping the same tick updates 0 rows and stands down instead
        /// of awarding the same forfeit twice. Callers holding the entity must mirror the stamp in
        /// memory — ExecuteUpdate goes straight to the database, past the change tracker.
        /// </summary>
        public async Task<bool> TryClaimCheckInResolution(Guid matchId, DateTime resolvedOn, bool homeIn, bool awayIn)
        {
            var query = this.BaseDbSet()
                .Where(m => m.Id == matchId
                    && m.CheckInResolvedOn == null
                    && m.ProposedByUserId == null
                    && m.Status == MatchStatus.Scheduled);

            // The stamps the ruling was decided on must still be the stamps in the row. A check-in
            // landing between the sweep's re-read and this claim would otherwise be overwritten by
            // the full-entity write of the forfeit that follows — against the player who pressed.
            query = homeIn ? query.Where(m => m.HomeCheckedInOn != null) : query.Where(m => m.HomeCheckedInOn == null);
            query = awayIn ? query.Where(m => m.AwayCheckedInOn != null) : query.Where(m => m.AwayCheckedInOn == null);

            int affected = await query
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.CheckInResolvedOn, resolvedOn));

            return affected > 0;
        }

        // A proposal must never write a whole Match row: the row was read before the caller got the
        // tournament lock, and a result confirmed in between would be written back out with it.
        public async Task<bool> TrySaveProposal(
            Guid matchId,
            int homeScore,
            int awayScore,
            string? gamesJson,
            Guid proposedByUserId,
            DateTime modifiedOn)
        {
            int affected = await this.BaseDbSet()
                .Where(m => m.Id == matchId
                    && m.Status != MatchStatus.Completed
                    && m.Status != MatchStatus.NoShow
                    && (m.ProposedByUserId == null || m.ProposedByUserId == proposedByUserId))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ProposedHomeScore, homeScore)
                    .SetProperty(m => m.ProposedAwayScore, awayScore)
                    .SetProperty(m => m.ProposedGamesJson, gamesJson)
                    .SetProperty(m => m.ProposedByUserId, proposedByUserId)
                    .SetProperty(m => m.ModifiedOn, modifiedOn)
                    .SetProperty(m => m.ModifiedBy, proposedByUserId));

            return affected > 0;
        }

        public async Task<bool> TryClearProposal(Guid matchId, Guid proposedByUserId, Guid modifiedBy, DateTime modifiedOn)
        {
            int affected = await this.BaseDbSet()
                .Where(m => m.Id == matchId
                    && m.Status != MatchStatus.Completed
                    && m.Status != MatchStatus.NoShow
                    && m.ProposedByUserId == proposedByUserId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ProposedHomeScore, (int?)null)
                    .SetProperty(m => m.ProposedAwayScore, (int?)null)
                    .SetProperty(m => m.ProposedGamesJson, (string?)null)
                    .SetProperty(m => m.ProposedByUserId, (Guid?)null)
                    .SetProperty(m => m.ModifiedOn, modifiedOn)
                    .SetProperty(m => m.ModifiedBy, modifiedBy));

            return affected > 0;
        }

        /// <summary>
        /// Saves the proposal and claims the same check-in marker in one write. The proposal path and
        /// deadline sweep race through conditional updates on this row, so a proposal awaiting
        /// confirmation can never be overwritten by a forfeit or double walkover.
        /// </summary>
        public async Task<bool> TrySaveCheckInProposal(
            Guid matchId,
            int homeScore,
            int awayScore,
            string? gamesJson,
            Guid proposedByUserId,
            DateTime resolvedOn)
        {
            int affected = await this.BaseDbSet()
                .Where(m => m.Id == matchId
                    && m.Status == MatchStatus.Scheduled
                    && m.CheckInResolvedOn == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.CheckInResolvedOn, resolvedOn)
                    .SetProperty(m => m.ProposedHomeScore, homeScore)
                    .SetProperty(m => m.ProposedAwayScore, awayScore)
                    .SetProperty(m => m.ProposedGamesJson, gamesJson)
                    .SetProperty(m => m.ProposedByUserId, proposedByUserId)
                    .SetProperty(m => m.ModifiedOn, resolvedOn)
                    .SetProperty(m => m.ModifiedBy, proposedByUserId));

            return affected > 0;
        }

        /// <summary>
        /// Writes one side's check-in stamp and nothing else. Both players are invited to press at
        /// the same instant, so this cannot go through UpdateEntity: that writes every column from
        /// the snapshot the request read, and the second save would null the first player's stamp.
        /// Conditional on the fixture still being the one the caller validated — same kick-off,
        /// still scheduled, not yet ruled — so a late press can't land on a match the sweep has
        /// already decided or an organizer has moved.
        /// </summary>
        public async Task<bool> TryStampCheckIn(Guid matchId, bool home, DateTime scheduledStart, DateTime checkedInOn)
        {
            var query = this.BaseDbSet()
                .Where(m => m.Id == matchId
                    && m.Status == MatchStatus.Scheduled
                    && m.ScheduledStartTime == scheduledStart
                    && m.CheckInResolvedOn == null);

            int affected = home
                ? await query
                    .Where(m => m.HomeCheckedInOn == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.HomeCheckedInOn, checkedInOn))
                : await query
                    .Where(m => m.AwayCheckedInOn == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.AwayCheckedInOn, checkedInOn));

            return affected > 0;
        }

        /// <summary>
        /// Closes the ready check on every still-unruled scheduled fixture of a tournament whose
        /// window was already open (or over) when the organizer switched the check on. Those
        /// players never had a button to press; left unruled, the next sweep would forfeit or void
        /// every one of them. Stamping CheckInResolvedOn is the same "not part of the check" marker
        /// SetScheduled uses. Returns the number of fixtures exempted.
        /// </summary>
        public Task<int> ExemptOpenCheckIns(Guid tournamentId, DateTime windowOpenedBefore, DateTime resolvedOn)
        {
            return this.BaseDbSet()
                .Where(m => m.TournamentId == tournamentId
                    && m.Status == MatchStatus.Scheduled
                    && m.CheckInResolvedOn == null
                    && m.ScheduledStartTime != null
                    && m.ScheduledStartTime <= windowOpenedBefore)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.CheckInResolvedOn, resolvedOn));
        }

        // Repeat the service's HasRecordedPlay guard in the UPDATE itself. The row may have
        // acquired a result or entered a tiebreak since the caller read it.
        private IQueryable<MatchEntity> SchedulableMatch(Guid matchId) =>
            this.BaseDbSet().Where(m => m.Id == matchId
                && m.Status != MatchStatus.Completed && m.Status != MatchStatus.NoShow
                && m.Status != MatchStatus.TieBreakRequired
                && m.HomeUserScore == null && m.AwayUserScore == null
                && (m.GamesJson == null || m.GamesJson == "" || m.GamesJson == "[]"));

        /// <summary>
        /// Writes one side's offered hours and nothing else. The two players answer the picker
        /// independently, often at the same time, and the ready check stamps the same row near
        /// kick-off — a full-entity write from this request's snapshot would erase the opponent's
        /// hours or a check-in that landed in between. Refused on a decided match.
        /// </summary>
        public async Task<bool> TrySaveAvailabilitySlots(Guid matchId, bool home, string slotsJson, DateTime setOn)
        {
            var query = SchedulableMatch(matchId);

            int affected = home
                ? await query.ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.HomeSlotsJson, slotsJson)
                    .SetProperty(m => m.HomeSlotsSetOn, setOn)
                    .SetProperty(m => m.ModifiedOn, setOn))
                : await query.ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.AwaySlotsJson, slotsJson)
                    .SetProperty(m => m.AwaySlotsSetOn, setOn)
                    .SetProperty(m => m.ModifiedOn, setOn));

            return affected > 0;
        }

        /// <summary>
        /// Confirms the kick-off the two availability lists met on — only while the match is still
        /// Pending, so a stale picker can neither move a time the pair already agreed nor pull a
        /// played, forfeited or tie-break match back to Scheduled. A new kick-off starts a new
        /// ready check: any stamp or verdict left from an earlier time is dropped with it.
        /// </summary>
        public async Task<bool> TryScheduleFromAvailability(Guid matchId, DateTime scheduledStart, DateTime modifiedOn)
        {
            int affected = await SchedulableMatch(matchId)
                .Where(m => m.Status == MatchStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ScheduledStartTime, scheduledStart)
                    .SetProperty(m => m.ScheduledOutsideAppByUserId, (Guid?)null)
                    .SetProperty(m => m.Status, MatchStatus.Scheduled)
                    .SetProperty(m => m.HomeCheckedInOn, (DateTime?)null)
                    .SetProperty(m => m.AwayCheckedInOn, (DateTime?)null)
                    .SetProperty(m => m.CheckInResolvedOn, (DateTime?)null)
                    .SetProperty(m => m.ModifiedOn, modifiedOn));

            return affected > 0;
        }

        public async Task<bool> TrySetScheduled(Guid matchId, DateTime scheduledStart, Guid modifiedByUserId)
        {
            int affected = await SchedulableMatch(matchId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ScheduledStartTime, scheduledStart)
                    .SetProperty(m => m.ScheduledOutsideAppByUserId, modifiedByUserId)
                    .SetProperty(m => m.Status, MatchStatus.Scheduled)
                    .SetProperty(m => m.CheckInResolvedOn, scheduledStart)
                    .SetProperty(m => m.ModifiedOn, scheduledStart)
                    .SetProperty(m => m.ModifiedBy, modifiedByUserId));

            return affected > 0;
        }

        public async Task<bool> TryClearSchedule(Guid matchId, DateTime modifiedOn, Guid modifiedByUserId)
        {
            int affected = await SchedulableMatch(matchId)
                .Where(m => m.Status == MatchStatus.Scheduled)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ScheduledStartTime, (DateTime?)null)
                    .SetProperty(m => m.ScheduledOutsideAppByUserId, (Guid?)null)
                    .SetProperty(m => m.Status, MatchStatus.Pending)
                    .SetProperty(m => m.HomeSlotsJson, (string?)null)
                    .SetProperty(m => m.AwaySlotsJson, (string?)null)
                    .SetProperty(m => m.HomeSlotsSetOn, (DateTime?)null)
                    .SetProperty(m => m.AwaySlotsSetOn, (DateTime?)null)
                    .SetProperty(m => m.HomeCheckedInOn, (DateTime?)null)
                    .SetProperty(m => m.AwayCheckedInOn, (DateTime?)null)
                    .SetProperty(m => m.CheckInResolvedOn, (DateTime?)null)
                    .SetProperty(m => m.ModifiedOn, modifiedOn)
                    .SetProperty(m => m.ModifiedBy, modifiedByUserId));

            return affected > 0;
        }

        public async Task<bool> TryStampPlayedBy(Guid matchId, Guid homeUserId, Guid awayUserId)
        {
            // Solo, and never overwriting: a match already stamped by an earlier swap keeps the
            // players who really played it.
            int updated = await this.BaseDbSet()
                .Where(m => m.Id == matchId && m.TeamMatchId == null && m.HomeUserId == null && m.AwayUserId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.HomeUserId, homeUserId)
                    .SetProperty(m => m.AwayUserId, awayUserId));

            return updated == 1;
        }

        public MatchEntity CopyRow(MatchEntity match)
        {
            var copy = (MatchEntity)this.ContextBase.Entry(match).CurrentValues.ToObject();
            copy.Id = Guid.NewGuid();
            return copy;
        }

        public async Task Annul(Guid matchId, Guid replacementId, Guid? homeUserId, Guid? awayUserId, DateTime annulledOn)
        {
            // Whatever led to the played match now leads to its replacement.
            await this.BaseDbSet()
                .Where(m => m.NextMatchId == matchId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.NextMatchId, replacementId));
            await this.BaseDbSet()
                .Where(m => m.NextMatchLoserBracketId == matchId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.NextMatchLoserBracketId, replacementId));

            await this.BaseDbSet()
                .Where(m => m.Id == matchId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.AnnulledOn, annulledOn)
                    .SetProperty(m => m.HomeUserId, homeUserId)
                    .SetProperty(m => m.AwayUserId, awayUserId)
                    .SetProperty(m => m.NextMatchId, (Guid?)null)
                    .SetProperty(m => m.NextMatchLoserBracketId, (Guid?)null));
        }

        // Everything that would be left without its player if this spot were removed or handed over.
        public Task<bool> HasRecordedMatches(Guid participantId)
        {
            return this.BaseDbSet()
                .AnyAsync(m => (m.HomeParticipantId == participantId || m.AwayParticipantId == participantId)
                    && (m.Status == MatchStatus.Completed || m.Status == MatchStatus.NoShow
                        || m.Status == MatchStatus.TieBreakRequired
                        || m.HomeUserScore != null || m.AwayUserScore != null || m.ProposedByUserId != null));
        }

        public async Task<MatchEntity?> GetWithStage(Guid id)
        {
            return await this.BaseDbSet()
                .Include(x => x.TournamentStage)
                .Include(x => x.HomeParticipant)
                    .ThenInclude(p => p!.Team)
                        .ThenInclude(t => t!.Members)
                .Include(x => x.AwayParticipant)
                    .ThenInclude(p => p!.Team)
                        .ThenInclude(t => t!.Members)
                .Where(x => x.Id == id)
                .FirstOrDefaultAsync();
        }

        public Task<MatchEntity?> GetWithTournamentStage(Guid id)
        {
            return this.BaseDbSet().Include(x => x.TournamentStage)
                .FirstOrDefaultAsync(x => x.Id == id);
        }

        public async Task<bool> HasMatchesForStage(Guid stageId)
        {
            return await this.BaseDbSet()
                .AnyAsync(m => m.TournamentStageId == stageId);
        }

        public async Task<bool> IsExistingByStageId(Guid? bracketStageId)
        {
            return await this.BaseDbSet()
                .AnyAsync(m => m.TournamentStageId == bracketStageId);
        }
    }
}
