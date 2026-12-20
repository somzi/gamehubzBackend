using GameHubz.Data.Base;
using GameHubz.Data.Context;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Interfaces;
using GameHubz.Logic.Utility;
using Microsoft.EntityFrameworkCore;

namespace GameHubz.Data.Repository
{
    public class TournamentRepository : BaseRepository<ApplicationContext, TournamentEntity>, ITournamentRepository
    {
        public TournamentRepository(
            ApplicationContext context,
            DateTimeProvider dateTimeProvider,
            IFilterExpressionBuilder filterExpressionBuilder,
            ISortStringBuilder sortStringBuilder,
            ILocalizationService localizationService)
            : base(context, dateTimeProvider, filterExpressionBuilder, sortStringBuilder, localizationService)
        {
        }

        private IQueryable<TournamentEntity> ActiveTournaments() =>
            this.BaseDbSet().Where(t => t.Status == TournamentStatus.RegistrationOpen
                || t.Status == TournamentStatus.RegistrationClosed || t.Status == TournamentStatus.InProgress);

        public Task<bool> HasActiveTournaments(Guid hubId) =>
            ActiveTournaments().AnyAsync(t => t.HubId == hubId);

        // IgnoreQueryFilters also removes the tournament filter. Restore it explicitly and
        // require an actual soft-deleted hub, never infer deletion from a missing foreign key.
        private IQueryable<TournamentEntity> ActiveForDeletedHubs() =>
            ActiveTournaments().IgnoreQueryFilters()
                .Where(t => !t.IsDeleted && t.Hub != null && t.Hub.IsDeleted);

        public Task<Dictionary<Guid, Guid>> GetActiveTournamentsForDeletedHubs(int limit, CancellationToken ct) =>
            ActiveForDeletedHubs().OrderBy(t => t.Id).Take(limit)
                .Select(t => new { t.Id, t.HubId }).ToDictionaryAsync(t => t.Id!.Value, t => t.HubId!.Value, ct);

        public async Task<bool> TryCancelForDeletedHub(Guid tournamentId, Guid hubId, DateTime now, CancellationToken ct)
        {
            // Recheck the hub and status at write time. Keep participants, results and standings intact.
            int changed = await ActiveForDeletedHubs().Where(t => t.Id == tournamentId && t.HubId == hubId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TournamentStatus.Cancelled)
                    .SetProperty(t => t.EndedOn, t => t.EndedOn ?? now)
                    .SetProperty(t => t.ModifiedOn, now)
                    .SetProperty(t => t.ModifiedBy, (Guid?)null), ct);
            return changed == 1;
        }

        public async Task<TournamentEntity?> GetWithParticipents(Guid id)
        {
            return await this.BaseDbSet()
                .Include(x => x.TournamentParticipants)
                .FirstOrDefaultAsync(x => x.Id == id);
        }

        // Atomic CAS: exactly one request can move a tournament into InProgress and generate
        // its bracket — a concurrent or repeated CreateBracket sees 0 rows updated and bails.
        public async Task<bool> TryClaimBracketGeneration(Guid tournamentId)
        {
            // Cancelled and Deleted are endings too: a delete committing between CreateBracket's read
            // and this claim must not be brought back to life as a running tournament.
            int affected = await this.BaseDbSet()
                .Where(t => t.Id == tournamentId
                    && t.Hub != null
                    && t.Status != TournamentStatus.InProgress
                    && t.Status != TournamentStatus.Completed
                    && t.Status != TournamentStatus.Cancelled
                    && t.Status != TournamentStatus.Deleted)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TournamentStatus.InProgress));

            return affected > 0;
        }

        // Gives the claim back after a failed generation so the organizer can fix the config
        // (e.g. invalid qualifier count) and retry, instead of the tournament wedging in
        // InProgress with no bracket. Conditional on InProgress so a finished tournament is
        // never downgraded.
        public async Task RestoreBracketGenerationClaim(Guid tournamentId, TournamentStatus previousStatus)
        {
            await this.BaseDbSet()
                .Where(t => t.Id == tournamentId && t.Status == TournamentStatus.InProgress)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, previousStatus));
        }

        // Records how the bracket was drawn, right after generation succeeded. A targeted
        // ExecuteUpdate rather than a tracked save: the tournament entity in the caller's hand was
        // read no-tracking and still carries the pre-claim Status, so saving it would roll the
        // InProgress claim back.
        public async Task SetBracketSeedingMode(Guid tournamentId, BracketSeedingMode mode)
        {
            await this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.BracketSeedingMode, mode));
        }

        /// <summary>
        /// Serialises stage-advancement logic per tournament via a Postgres session advisory
        /// lock. Round-completion checks and next-round / knockout generation are check-then-act
        /// over multiple rows, so without this two concurrent "last results" of a round can both
        /// generate the next round. The connection is pinned open so every SaveChanges between
        /// acquire and release runs on the same session that owns the lock; Npgsql's pool reset
        /// (DISCARD ALL) releases the lock even if the request dies before the explicit unlock.
        /// </summary>
        public async Task AcquireAdvancementLock(Guid tournamentId)
        {
            await this.ContextBase.Database.OpenConnectionAsync();
            await this.ContextBase.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_lock({0})", ToAdvisoryKey(tournamentId));
        }

        public async Task ReleaseAdvancementLock(Guid tournamentId)
        {
            try
            {
                await this.ContextBase.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_unlock({0})", ToAdvisoryKey(tournamentId));
            }
            finally
            {
                // Balances the OpenConnection in Acquire — EF reopens on demand afterwards.
                await this.ContextBase.Database.CloseConnectionAsync();
            }
        }

        public async Task<bool> TryChangeStatus(Guid tournamentId, TournamentStatus expected, TournamentStatus newStatus, bool markEnded, DateTime now, Guid? modifiedBy)
        {
            var query = this.BaseDbSet().Where(t => t.Id == tournamentId && t.Status == expected);
            if (newStatus == TournamentStatus.RegistrationOpen)
                query = query.Where(t => t.Hub != null);

            int affected = markEnded
                ? await query.ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, newStatus)
                    .SetProperty(t => t.EndedOn, t => t.EndedOn ?? now)
                    .SetProperty(t => t.ModifiedOn, now)
                    .SetProperty(t => t.ModifiedBy, modifiedBy))
                : await query.ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, newStatus)
                    .SetProperty(t => t.ModifiedOn, now)
                    .SetProperty(t => t.ModifiedBy, modifiedBy));

            return affected == 1;
        }

        public void KeepLifecycleColumns(TournamentEntity entity)
        {
            var entry = this.ContextBase.Entry(entity);
            if (entry.State != EntityState.Modified) return;

            entry.Property(t => t.Status).IsModified = false;
            entry.Property(t => t.EndedOn).IsModified = false;
            entry.Property(t => t.WinnerUserId).IsModified = false;
            entry.Property(t => t.WinnerTeamId).IsModified = false;
        }

        // A legacy tournament can have a pre-start status despite already having fixtures. Keep the
        // participant rows referenced by those games, even if the status alone would allow removal.
        public Task<bool> CanRemoveEntrants(Guid tournamentId) =>
            this.BaseDbSet().AnyAsync(t => t.Id == tournamentId
                && (t.Status == TournamentStatus.Draft || t.Status == TournamentStatus.RegistrationOpen
                    || t.Status == TournamentStatus.RegistrationClosed)
                && t.WinnerTeamId == null && t.WinnerUserId == null
                && !t.TournamentStages!.Any()
                && !this.ContextBase.Set<MatchEntity>().Any(m => m.TournamentId == tournamentId));

        // Pending registrations can be processed after sign-up closes, until the draw.
        public Task<bool> CanApproveRegistrations(Guid tournamentId) =>
            this.BaseDbSet().AnyAsync(t => t.Id == tournamentId && t.Hub != null
                && (t.Status == TournamentStatus.RegistrationOpen || t.Status == TournamentStatus.RegistrationClosed)
                && !t.TournamentStages!.Any());

        public async Task LockEntry(Guid tournamentId)
        {
            // Its own key space (not the advancement lock's), so a sign-up never waits on bracket work.
            if (this.ContextBase.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                string key = $"tournament-entry:{tournamentId:D}";
                await this.ContextBase.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
            }
        }

        // Folds the Guid into the bigint key space pg_advisory_lock expects. A collision between
        // two tournaments only over-serialises them — never under-locks.
        private static long ToAdvisoryKey(Guid id)
        {
            var bytes = id.ToByteArray();
            return BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8);
        }

        /// <param name="includeUnscheduledDrafts">
        /// True only for hub managers. A Draft WITHOUT an opening time is a tournament the organiser
        /// is still writing, so members shouldn't see it; a Draft WITH one is a finished tournament
        /// waiting for its clock, announced publicly, and stays visible to everyone.
        /// </param>
        public async Task<List<TournamentOverview>> GetByHubPaged(Guid hubId, TournamentStatus status, int page, int pageSize, bool includeUnscheduledDrafts)
        {
            List<TournamentStatus> statuses = [];

            if (status == TournamentStatus.Draft || status == TournamentStatus.RegistrationOpen || status == TournamentStatus.RegistrationClosed)
            {
                statuses.Add(TournamentStatus.Draft);
                statuses.Add(TournamentStatus.RegistrationClosed);
                statuses.Add(TournamentStatus.RegistrationOpen);
            }
            else
            {
                statuses.Add(status);
            }

            var query = this.BaseDbSet()
                .Where(x => x.HubId == hubId && statuses.Contains(x.Status));

            if (!includeUnscheduledDrafts)
            {
                query = query.Where(x => x.Status != TournamentStatus.Draft || x.RegistrationOpensAt != null);
            }

            var items = await query
                .OrderByDescending(x => x.StartDate)
                .Skip(page * pageSize)
                .Take(pageSize)
                 .Select(x => new TournamentOverview
                 {
                     Name = x.Name,
                     Region = x.Region,
                     Countries = x.Countries,
                     StartDate = x.StartDate ?? DateTime.MinValue,
                     NumberOfParticipants = x.TournamentParticipants!.Count(),
                     Prize = x.Prize,
                     PrizeCurrency = x.PrizeCurrency,
                     Status = x.Status,
                     Id = x.Id!.Value!,
                     IsTeamTournament = x.IsTeamTournament,
                     IsExclusive = x.IsExclusive,
                     IsPrivate = x.IsPrivate,
                     IsInviteOnly = x.IsInviteOnly,
                     // Draft rows are listed on the hub page alongside open ones, so the card needs
                     // this to say "opens …" instead of looking like a tournament nobody can join.
                     RegistrationOpensAt = x.RegistrationOpensAt
                 })
                .ToListAsync();

            return items;
        }

        public async Task<List<TournamentOverview>> GetByHubsPaged(
            Guid userId,
            List<Guid> hubIds,
            List<Guid> exclusiveHubIds,
            TournamentUserStatus filter,
            RegionType region,
            string? userCountry,
            int page,
            int pageSize,
            bool includeScheduled)
        {
            var query = ApplyFilters(userId, hubIds, exclusiveHubIds, region, userCountry, filter, includeScheduled);

            return await query
                .OrderByDescending(x => x.StartDate)
                .Skip(page * pageSize)
                .Take(pageSize)
                .Select(x => new TournamentOverview
                {
                    Name = x.Name,
                    Region = x.Region,
                    Countries = x.Countries,
                    StartDate = x.StartDate ?? DateTime.MinValue,
                    NumberOfParticipants = x.TournamentParticipants!.Count(),
                    Prize = x.Prize,
                    Status = x.Status,
                    PrizeCurrency = x.PrizeCurrency,
                    Id = x.Id!.Value,
                    HubName = x.Hub!.Name,
                    HubAvatarUrl = x.Hub.AvatarUrl,
                    Format = x.Format,
                    RoundDurationMinutes = x.RoundDurationMinutes,
                    IsTeamTournament = x.IsTeamTournament,
                    TeamWinCondition = x.TeamWinCondition,
                    IsExclusive = x.IsExclusive,
                    IsPrivate = x.IsPrivate,
                    IsInviteOnly = x.IsInviteOnly,
                    // Additive for v1 (which never returns a scheduled row); v2 needs it to render
                    // "opens …" instead of a join-ready card.
                    RegistrationOpensAt = x.RegistrationOpensAt
                })
                .ToListAsync();
        }

        public async Task<int> GetCountByHubs(
            Guid userId,
            List<Guid> hubIds,
            List<Guid> exclusiveHubIds,
            RegionType region,
            string? userCountry,
            TournamentUserStatus filter,
            bool includeScheduled)
        {
            var query = ApplyFilters(userId, hubIds, exclusiveHubIds, region, userCountry, filter, includeScheduled);
            return await query.CountAsync();
        }

        public async Task<int> GetByHubCount(Guid hubId, TournamentStatus status, bool includeUnscheduledDrafts)
        {
            var query = this.BaseDbSet()
                .Where(x => x.HubId == hubId && x.Status == status);

            if (!includeUnscheduledDrafts)
            {
                query = query.Where(x => x.Status != TournamentStatus.Draft || x.RegistrationOpensAt != null);
            }

            return await query.CountAsync();
        }

        public async Task<TournamentEntity> GetWithPendingRegistration(Guid id)
        {
            return await this.BaseDbSet()
                // Avoid multiplying every participant by every pending registration.
                .AsSplitQuery()
                .Include(x => x.TournamentParticipants)
                .Include(x => x.TournamentRegistrations!
                    .Where(tr => tr.Status == TournamentRegistrationStatus.Pending))
                .SingleAsync(x => x.Id == id);
        }

        public async Task<TournamentEntity?> GetWithFullDetails(Guid tournamentId)
        {
            // Lightweight PK lookup to determine tournament type before building the heavy query
            var isTeam = await this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .Select(t => (bool?)t.IsTeamTournament)
                .FirstOrDefaultAsync();

            if (isTeam == null) return null;

            // AsSplitQuery prevents cartesian explosion — each Include path
            // becomes a separate SQL query instead of one massive LEFT JOIN product
            IQueryable<TournamentEntity> query = this.BaseDbSet()
                .AsNoTracking()
                .AsSplitQuery()
                .Include(t => t.Hub)
                .Include(t => t.TournamentStages!)
                    .ThenInclude(s => s.TournamentGroups)
                .Include(t => t.TournamentStages!)
                    .ThenInclude(s => s.Matches!)
                        .ThenInclude(m => m.HomeParticipant)
                            .ThenInclude(p => p!.User)
                .Include(t => t.TournamentStages!)
                    .ThenInclude(s => s.Matches!)
                        .ThenInclude(m => m.AwayParticipant)
                            .ThenInclude(p => p!.User)
                .Include(t => t.TournamentStages!)
                    .ThenInclude(s => s.Matches!)
                        .ThenInclude(m => m.MatchEvidences);

            if (isTeam.Value)
            {
                query = query
                    .Include(t => t.TournamentStages!)
                        .ThenInclude(s => s.TeamMatches!)
                            .ThenInclude(tm => tm.SubMatches)
                    .Include(t => t.TournamentStages!)
                        .ThenInclude(s => s.TeamMatches!)
                            .ThenInclude(tm => tm.HomeTeamParticipant)
                                .ThenInclude(p => p!.Team)
                    .Include(t => t.TournamentStages!)
                        .ThenInclude(s => s.TeamMatches!)
                            .ThenInclude(tm => tm.AwayTeamParticipant)
                                .ThenInclude(p => p!.Team);
            }

            return await query.FirstOrDefaultAsync(t => t.Id == tournamentId);
        }

        public async Task<TournamentOverview?> GetOverview(Guid tournamentId)
        {
            return await this.BaseDbSet()
                .Where(x => x.Id == tournamentId)
                  .Select(x => new TournamentOverview
                  {
                      Name = x.Name,
                      Region = x.Region,
                      Countries = x.Countries,
                      StartDate = x.StartDate ?? DateTime.MinValue,
                      NumberOfParticipants = x.TournamentParticipants!.Count(),
                      Prize = x.Prize,
                      Status = x.Status,
                      PrizeCurrency = x.PrizeCurrency,
                      Id = x.Id!.Value,
                      MaxPlayers = x.MaxPlayers!.Value,
                      Description = x.Description ?? string.Empty,
                      Rules = x.Rules ?? string.Empty,
                      CreatedBy = x.CreatedBy!.Value,
                      RegistrationDeadline = x.RegistrationDeadline,
                      RegistrationOpensAt = x.RegistrationOpensAt,
                      HubId = x.HubId!.Value,
                      Format = x.Format,
                      RoundDurationMinutes = x.RoundDurationMinutes,
                      SwissRoundsCount = x.SwissRoundsCount,
                      SwissKnockoutQualifiers = x.SwissKnockoutQualifiers,
                      SwissDirectQualifiers = x.SwissDirectQualifiers,
                      KnockoutEliminationType = x.KnockoutEliminationType,
                      HubName = x.Hub!.Name,
                      IsTeamTournament = x.IsTeamTournament,
                      TeamSize = x.TeamSize,
                      TeamWinCondition = x.TeamWinCondition,
                      BestOf = x.BestOf,
                      SeriesWinCondition = x.SeriesWinCondition,
                      TiebreakBestOf = x.TiebreakBestOf,
                      KnockoutBestOf = x.KnockoutBestOf,
                      AllowReserves = x.AllowReserves,
                      MaxReserves = x.MaxReserves,
                      HasThirdPlaceMatch = x.HasThirdPlaceMatch,
                      RequireResultApproval = x.RequireResultApproval,
                      RequireMatchCheckIn = x.RequireMatchCheckIn,
                      CheckInGraceMinutes = x.CheckInGraceMinutes,
                      RequireResultVerification = x.RequireResultVerification,
                      AllowScheduleOutsideApp = x.AllowScheduleOutsideApp,
                      RequireAvailabilityForChat = x.RequireAvailabilityForChat,
                      IsExclusive = x.IsExclusive,
                      IsPrivate = x.IsPrivate,
                      IsInviteOnly = x.IsInviteOnly,
                      DoubleRoundRobin = x.DoubleRoundRobin,
                      GroupsCount = x.GroupsCount,
                      QualifiersPerGroup = x.QualifiersPerGroup,
                      BracketSeedingMode = x.BracketSeedingMode
                  }).FirstOrDefaultAsync();
        }

        /// <param name="includeScheduled">
        /// v2 feed only. Adds tournaments that are waiting for their scheduled opening (Draft with an
        /// opening time) to the AvailableToJoin tab, where the client renders them as "opens …" with
        /// no join button. v1 leaves it false so pre-existing clients — which would offer a Join that
        /// the server rejects — keep seeing exactly what they saw before.
        /// </param>
        private IQueryable<TournamentEntity> ApplyFilters(
            Guid userId,
            List<Guid> hubIds,
            List<Guid> exclusiveHubIds,
            RegionType region,
            string? userCountry,
            TournamentUserStatus filter,
            bool includeScheduled)
        {
            // Visibility:
            //  - Region-scoped tournaments (Countries == null): match the user's region or GLOBAL.
            //  - Country-scoped tournaments (Countries set): visible only to users whose country is
            //    in the list (Npgsql translates Contains to "userCountry = ANY(\"Countries\")").
            // A user with no country sees only region/global tournaments. Codes are canonical ISO codes.
            IQueryable<TournamentEntity> query = this.BaseDbSet().AsNoTracking();

            // Discovery rules don't affect participation. Only history survives hub removal.
            if (filter != TournamentUserStatus.Completed)
                query = query.Where(x => x.Hub != null);

            if (filter == TournamentUserStatus.AvailableToJoin)
            {
                if (string.IsNullOrEmpty(userCountry))
                {
                    query = query.Where(x => hubIds.Contains(x.HubId!.Value)
                        && x.Countries == null
                        && (x.Region == region || x.Region == RegionType.GLOBAL));
                }
                else
                {
                    query = query.Where(x => hubIds.Contains(x.HubId!.Value)
                        && ((x.Countries == null && (x.Region == region || x.Region == RegionType.GLOBAL))
                            || (x.Countries != null && x.Countries.Contains(userCountry))));
                }

                // Exclusive tournaments are visible only in hubs where the user has exclusive-or-higher
                // access. Non-exclusive tournaments stay visible to every member of the hub.
                query = query.Where(x => !x.IsExclusive || exclusiveHubIds.Contains(x.HubId!.Value));
            }

            switch (filter)
            {
                case TournamentUserStatus.AvailableToJoin:
                    query = query.Where(x =>
                        (x.Status == TournamentStatus.RegistrationOpen
                            || (includeScheduled
                                && x.Status == TournamentStatus.Draft
                                && x.RegistrationOpensAt != null)) &&
                        !x.TournamentParticipants!.Any(tp =>
                            tp.UserId == userId ||
                            (tp.Team != null && tp.Team.Members.Any(tm => tm.UserId == userId))) &&
                        (x.RegistrationDeadline == null || x.RegistrationDeadline > DateTime.UtcNow)
                    );
                    break;

                case TournamentUserStatus.Upcoming:
                    query = query.Where(x =>
                        (x.Status == TournamentStatus.RegistrationOpen ||
                         x.Status == TournamentStatus.RegistrationClosed) &&
                        x.TournamentParticipants!.Any(tp =>
                            tp.UserId == userId ||
                            (tp.Team != null && tp.Team.Members.Any(tm => tm.UserId == userId)))
                    );
                    break;

                case TournamentUserStatus.Live:
                    query = query.Where(x =>
                        x.Status == TournamentStatus.InProgress &&
                        x.TournamentParticipants!.Any(tp =>
                            tp.UserId == userId ||
                            (tp.Team != null && tp.Team.Members.Any(tm => tm.UserId == userId)))
                    );
                    break;

                case TournamentUserStatus.Completed:
                    // A bye alone isn't a played match. Team games can carry the players directly.
                    var played = this.ContextBase.Set<MatchEntity>().Where(m => m.Status == MatchStatus.Completed &&
                        ((m.HomeParticipantId != null && m.AwayParticipantId != null) ||
                         (m.HomeUserId != null && m.AwayUserId != null)));
                    query = query.Where(x =>
                        (x.Status == TournamentStatus.Completed ||
                         (x.Status == TournamentStatus.Cancelled && x.Hub == null &&
                          played.Any(m => m.TournamentId == x.Id))) &&
                        x.TournamentParticipants!.Any(tp =>
                            tp.UserId == userId ||
                            (tp.Team != null && tp.Team.Members.Any(tm => tm.UserId == userId)))
                    );
                    break;

                default:
                    throw new ArgumentException($"Invalid filter: {filter}");
            }

            return query;
        }

        // Across soft-deleted rows as well: the unique index on JoinCode covers them, so a code that
        // only a deleted tournament holds is still taken.
        public async Task<bool> JoinCodeExists(string joinCode)
        {
            return await this.ContextBase.Set<TournamentEntity>()
                .IgnoreQueryFilters()
                .AnyAsync(t => t.JoinCode == joinCode);
        }

        // Targeted write for the same reason as SetBracketSeedingMode: a regenerated code must not
        // ride on a full-row UpdateEntity that could roll back a concurrent edit to the tournament.
        public async Task SetJoinCode(Guid tournamentId, string joinCode)
        {
            await this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.JoinCode, joinCode));
        }

        // Cancelled and deleted tournaments are gone as far as a code is concerned — the code then
        // answers exactly like one that never existed.
        public async Task<Guid?> GetIdByJoinCode(string joinCode)
        {
            return await this.BaseDbSet()
                .Where(t => t.JoinCode == joinCode
                    && t.Status != TournamentStatus.Cancelled
                    && t.Status != TournamentStatus.Deleted)
                .Select(t => t.Id)
                .FirstOrDefaultAsync();
        }

        public async Task<int> GetNumberOfTournamentsWonByUserId(Guid userId)
        {
            return await this.BaseDbSet()
                    .CountAsync(t => t.WinnerUserId == userId
                        || (t.WinnerTeamId != null && t.WinnerTeam!.Members.Any(m => m.UserId == userId)));
        }

        public async Task<bool> CheckIsUserIsRegistered(Guid id, Guid userId)
        {
            return await this.BaseDbSet()
                .AnyAsync(t => t.Id == id &&
                   (t.TournamentParticipants!.Any(tp => tp.UserId == userId) ||
                    t.TournamentRegistrations!.Any(tr => tr.UserId == userId && tr.Status == TournamentRegistrationStatus.Pending)));
        }

        public async Task<TournamentEntity> GetWithHubById(Guid id)
        {
            return await this.BaseDbSet()
                .Include(x => x.Hub)
                .FirstAsync(x => x.Id == id);
        }

        public Task<Guid?> GetHubId(Guid tournamentId)
        {
            return this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .Select(t => t.HubId)
                .FirstOrDefaultAsync();
        }

        public async Task<Guid?> GetHubOwnerUserId(Guid tournamentId)
        {
            return await this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .Select(t => t.Hub!.UserId)
                .FirstOrDefaultAsync();
        }

        public async Task<HubOwnershipInfo?> GetHubOwnership(Guid tournamentId)
        {
            return await this.BaseDbSet()
                .Where(t => t.Id == tournamentId && t.Hub != null)
                .Select(t => new HubOwnershipInfo
                {
                    HubId = t.Hub!.Id!.Value,
                    OwnerUserId = t.Hub!.UserId
                })
                .FirstOrDefaultAsync();
        }

        public async Task<TournamentApprovalContext?> GetApprovalContext(Guid tournamentId)
        {
            return await this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .Select(t => new TournamentApprovalContext
                {
                    // A soft-deleted hub is filtered out of the join, and reading its NULL into a
                    // Guid would throw — every match action on that tournament would 500.
                    HubOwnerUserId = t.Hub != null ? t.Hub.UserId : Guid.Empty,
                    CanModifyResults = t.Hub != null && t.Status != TournamentStatus.Cancelled
                        && t.Status != TournamentStatus.Deleted,
                    CanScheduleMatches = t.Hub != null && t.Status == TournamentStatus.InProgress,
                    RequireResultApproval = t.RequireResultApproval,
                    RequireMatchCheckIn = t.RequireMatchCheckIn,
                    CheckInGraceMinutes = t.CheckInGraceMinutes,
                    RequireResultVerification = t.RequireResultVerification,
                    AllowScheduleOutsideApp = t.AllowScheduleOutsideApp,
                    BestOf = t.BestOf,
                    SeriesWinCondition = t.SeriesWinCondition,
                    TiebreakBestOf = t.TiebreakBestOf,
                    KnockoutBestOf = t.KnockoutBestOf,
                    Format = t.Format
                })
                .FirstOrDefaultAsync();
        }

        // One column, no hub join: the chat asks this on every message of a pending match, and a
        // tournament whose hub was soft-deleted must still answer it.
        public async Task<bool> RequiresAvailabilityForChat(Guid tournamentId)
        {
            return await this.BaseDbSet()
                .Where(t => t.Id == tournamentId)
                .Select(t => t.RequireAvailabilityForChat)
                .FirstOrDefaultAsync();
        }
    }
}
