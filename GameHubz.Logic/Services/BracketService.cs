using GameHubz.Common.Consts;
using GameHubz.DataModels.Config;
using GameHubz.DataModels.Consts;
using GameHubz.DataModels.Enums;
using GameHubz.Logic.SignalR;
using Microsoft.Extensions.Options;

namespace GameHubz.Logic.Services
{
    public class BracketService : AppBaseService
    {
        private readonly HubActivityService hubActivityService;
        private readonly ICacheService cacheService;
        private readonly INotificationService notificationService;
        private readonly TournamentAuthorizationService tournamentAuth;
        private readonly BadgeService badgeService;
        private readonly TournamentNotifier tournamentNotifier;
        private readonly MatchNotifier matchNotifier;
        private readonly BracketNotifier bracketNotifier;
        private readonly IDiscordDmService discordDmService;
        private readonly ShareLinksConfig shareLinksConfig;
        private readonly MatchChatAccessRevoker chatAccessRevoker;

        public BracketService(
            IUnitOfWorkFactory unitOfWorkFactory,
            IUserContextReader userContextReader,
            ILocalizationService localizationService,
            HubActivityService hubActivityService,
            ICacheService cacheService,
            INotificationService notificationService,
            TournamentAuthorizationService tournamentAuth,
            BadgeService badgeService,
            TournamentNotifier tournamentNotifier,
            MatchNotifier matchNotifier,
            BracketNotifier bracketNotifier,
            IDiscordDmService discordDmService,
            IOptions<ShareLinksConfig> shareLinksOptions,
            MatchChatAccessRevoker chatAccessRevoker)
            : base(unitOfWorkFactory.CreateAppUnitOfWork(), userContextReader, localizationService)
        {
            this.hubActivityService = hubActivityService;
            this.cacheService = cacheService;
            this.notificationService = notificationService;
            this.tournamentAuth = tournamentAuth;
            this.badgeService = badgeService;
            this.tournamentNotifier = tournamentNotifier;
            this.matchNotifier = matchNotifier;
            this.bracketNotifier = bracketNotifier;
            this.discordDmService = discordDmService;
            this.shareLinksConfig = shareLinksOptions.Value;
            this.chatAccessRevoker = chatAccessRevoker;
        }

        public async Task<TournamentStructureDto> GetTournamentStructure(Guid tournamentId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContext();
            Guid currentUserId = currentUser?.UserId ?? Guid.Empty;
            bool isAdmin = currentUser?.RoleEnum == UserRoleEnum.Admin;

            // The cached payload carries localized round names, so the language is part of its identity.
            string cacheKey = $"bracket:{tournamentId}:{this.LocalizationService.CurrentLanguage}";
            var cachedBracket = await cacheService.GetAsync<TournamentStructureDto>(cacheKey);
            string cachePattern = $"bracket:{tournamentId}:*";
            string? cacheStamp = cachedBracket == null ? await cacheService.GetRemovalStampAsync(cachePattern) : null;

            var tournament = cachedBracket == null
                            ? await this.AppUnitOfWork.TournamentRepository.GetWithFullDetails(tournamentId)
                            : null;

            if (cachedBracket == null && tournament == null)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNotFound"]);

            Guid hubOwnerId = tournament?.Hub?.UserId ?? Guid.Empty;
            bool isPrivileged = isAdmin || currentUserId == hubOwnerId;

            if (cachedBracket != null)
            {
                // Patch CanRevert on the cached snapshot for the current user
                PatchCanRevert(cachedBracket, currentUserId, isPrivileged);
                return cachedBracket;
            }

            var response = await BuildStructureResponse(tournament!, currentUserId, isPrivileged, cacheKey, cachePattern, cacheStamp);

            // Patch CanRevert after caching so the cached copy stays user-agnostic
            PatchCanRevert(response, currentUserId, isPrivileged);

            return response;
        }

        /// <summary>
        /// v2 of the structure endpoint. Identical payload to v1 plus <see cref="TournamentStructureDto.CanManage"/>,
        /// and it recognises hub admins (not just the owner / platform admin) as privileged so they receive the
        /// same CanRevert flags. v1 is left untouched so the legacy client in review keeps its exact behaviour.
        /// </summary>
        public async Task<TournamentStructureDto> GetTournamentStructureV2(Guid tournamentId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContext();
            Guid currentUserId = currentUser?.UserId ?? Guid.Empty;

            // The cached payload carries localized round names, so the language is part of its identity.
            string cacheKey = $"bracket:{tournamentId}:{this.LocalizationService.CurrentLanguage}";
            var cachedBracket = await cacheService.GetAsync<TournamentStructureDto>(cacheKey);
            string cachePattern = $"bracket:{tournamentId}:*";
            string? cacheStamp = cachedBracket == null ? await cacheService.GetRemovalStampAsync(cachePattern) : null;

            var tournament = cachedBracket == null
                            ? await this.AppUnitOfWork.TournamentRepository.GetWithFullDetails(tournamentId)
                            : null;

            if (cachedBracket == null && tournament == null)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNotFound"]);

            bool canManage = currentUser != null
                && await this.tournamentAuth.CanManageTournamentAsync(tournamentId, currentUser);

            if (cachedBracket != null)
            {
                PatchCanRevert(cachedBracket, currentUserId, canManage);
                cachedBracket.CanManage = canManage;
                return cachedBracket;
            }

            var response = await BuildStructureResponse(tournament!, currentUserId, canManage, cacheKey, cachePattern, cacheStamp);

            PatchCanRevert(response, currentUserId, canManage);
            response.CanManage = canManage;

            return response;
        }

        /// <summary>
        /// v3 of the structure endpoint. Identical to v2 except group-stage matches in team
        /// tournaments are returned as one Team-vs-Team card per <see cref="TeamMatchEntity"/>
        /// (instead of the per-player sub-match cards v1/v2 emit). v1/v2 are left byte-identical so
        /// the live app keeps working until clients update. Cached under a separate key so the two
        /// group shapes never cross-pollute the shared bracket cache.
        /// </summary>
        public async Task<TournamentStructureDto> GetTournamentStructureV3(Guid tournamentId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContext();
            Guid currentUserId = currentUser?.UserId ?? Guid.Empty;

            // The cached payload carries localized round names, so the language is part of its identity.
            string cacheKey = $"bracket:v3:{tournamentId}:{this.LocalizationService.CurrentLanguage}";
            var cachedBracket = await cacheService.GetAsync<TournamentStructureDto>(cacheKey);
            string cachePattern = $"bracket:v3:{tournamentId}:*";
            string? cacheStamp = cachedBracket == null ? await cacheService.GetRemovalStampAsync(cachePattern) : null;

            var tournament = cachedBracket == null
                            ? await this.AppUnitOfWork.TournamentRepository.GetWithFullDetails(tournamentId)
                            : null;

            if (cachedBracket == null && tournament == null)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNotFound"]);

            bool canManage = currentUser != null
                && await this.tournamentAuth.CanManageTournamentAsync(tournamentId, currentUser);

            if (cachedBracket != null)
            {
                PatchCanRevert(cachedBracket, currentUserId, canManage);
                cachedBracket.CanManage = canManage;
                return cachedBracket;
            }

            var response = await BuildStructureResponse(tournament!, currentUserId, canManage, cacheKey, cachePattern, cacheStamp, teamGroupMatches: true);

            PatchCanRevert(response, currentUserId, canManage);
            response.CanManage = canManage;

            return response;
        }

        private async Task<TournamentStructureDto> BuildStructureResponse(
            TournamentEntity tournament, Guid currentUserId, bool isPrivileged,
            string cacheKey, string cachePattern, string? cacheStamp, bool teamGroupMatches = false)
        {
            var response = new TournamentStructureDto
            {
                TournamentId = tournament!.Id!.Value,
                Name = tournament.Name,
                Format = tournament.Format,
                Status = tournament.Status,
                IsTeamTournament = tournament.IsTeamTournament,
                Stages = new List<TournamentStageStructureDto>(),
                // Hub can be null here even though HubId is set: HubEntity has a soft-delete
                // query filter, so an Include of a soft-deleted hub resolves to null (and HubId
                // itself is nullable). Fall back to Empty so an orphaned tournament still renders
                // instead of 500-ing the whole structure endpoint.
                HubOwnerId = tournament.Hub?.UserId ?? Guid.Empty,
                QualifiersPerGroup = tournament.QualifiersPerGroup,
                RequireResultApproval = tournament.RequireResultApproval,
                RequireMatchCheckIn = tournament.RequireMatchCheckIn,
                CheckInGraceMinutes = tournament.RequireMatchCheckIn
                    ? MatchCheckInRules.ResolveGraceMinutes(tournament.CheckInGraceMinutes)
                    : null,
                BestOf = SeriesEvaluator.Normalize(tournament.BestOf),
                SeriesWinCondition = tournament.SeriesWinCondition,
                TiebreakBestOf = tournament.TiebreakBestOf,
                KnockoutBestOf = SeriesEvaluator.PlaysKnockoutAfterAnotherPhase(tournament.Format)
                    ? tournament.KnockoutBestOf
                    : null
            };

            foreach (var stageEntity in (tournament.TournamentStages ?? []).OrderBy(s => s.Order))
            {
                var stageDto = new TournamentStageStructureDto
                {
                    StageId = stageEntity.Id!.Value,
                    Type = stageEntity.Type,
                    Order = stageEntity.Order,
                    Name = stageEntity.Name ?? stageEntity.Type.ToString()
                };

                if (stageEntity.Type == StageType.SingleEliminationBracket
                    || stageEntity.Type == StageType.DoubleEliminationWinnersBracket
                    || stageEntity.Type == StageType.DoubleEliminationLosersBracket
                    || stageEntity.Type == StageType.PlayIn)
                {
                    // LB matches that the DE generator collapsed (no participants, no winner —
                    // both upstream feeders were byes) get filtered out of the structure so the
                    // UI doesn't render empty "TBD vs TBD" placeholders for bypassed rounds.
                    bool dropCollapsedByes = stageEntity.Type == StageType.DoubleEliminationLosersBracket;
                    stageDto.Rounds = tournament.IsTeamTournament
                        ? MapTeamBracketRounds(stageEntity.TeamMatches, dropCollapsedByes)
                        : MapBracketRounds(stageEntity.Matches, currentUserId, isPrivileged, dropCollapsedByes);
                }
                else if (stageEntity.Type == StageType.GroupStage || stageEntity.Type == StageType.League
                    || stageEntity.Type == StageType.Swiss)
                {
                    // Swiss renders like a league: one group with standings + matches grouped by round.
                    stageDto.Groups = await MapGroups(stageEntity, currentUserId, isPrivileged, teamGroupMatches);
                }

                response.Stages.Add(stageDto);
            }

            // Cards are mapped without tournament context, so they carry only their own override.
            // Resolve every one against the tournament default here, in one pass, so the client
            // never has to coalesce — and so the resolved format is what gets cached.
            ResolveSeriesFormat(response, tournament);
            ResolveCheckInWindows(response, tournament);
            await MarkExpiredEvidence(response, tournament);

            await cacheService.SetUnlessRemovedAsync(cacheKey, response, TimeSpan.FromMinutes(5), cachePattern, cacheStamp);

            return response;
        }

        /// <summary>
        /// Flags the cards whose evidence the retention sweep has already removed. Clips go a few
        /// days after their match is settled and screenshots at thirty days, both while a long
        /// tournament is still running — and a card with an empty evidence list is what the
        /// organizer's board marks "no evidence". The flag is what keeps a result that was proven
        /// at the time from being reported as unproven afterwards.
        /// </summary>
        private async Task MarkExpiredEvidence(TournamentStructureDto response, TournamentEntity tournament)
        {
            // Team cards never carry their games' evidence, so there is nothing to explain on them.
            if (tournament.IsTeamTournament) return;

            var expired = await this.AppUnitOfWork.MatchEvidenceRepository
                .GetMatchIdsWithExpiredEvidenceByTournament(tournament.Id!.Value);
            if (expired.Count == 0) return;

            foreach (var match in response.Stages
                .SelectMany(s => (s.Rounds ?? Enumerable.Empty<BracketRoundDto>()).SelectMany(r => r.Matches)
                    .Concat((s.Groups ?? Enumerable.Empty<GroupDto>()).SelectMany(g => g.Matches))))
            {
                if (expired.Contains(match.Id)) match.EvidenceExpired = true;
            }
        }

        /// <summary>
        /// Fills each card's effective series format. Mapped cards leave <c>BestOf</c> at 0 to mean
        /// "no override — inherit"; a real Best-of is always ≥ 1, so 0 is unambiguous.
        /// </summary>
        /// <remarks>
        /// Resolved per stage, not per tournament: a two-phase tournament can run its knockout over
        /// a different Best-of than the group stage or Swiss rounds that fed it.
        /// </remarks>
        /// <summary>
        /// Fills each card's ready-check window. Like <see cref="ResolveSeriesFormat"/>, this runs
        /// once over the mapped cards because the arithmetic needs the tournament (its grace) while
        /// the cards themselves are mapped without it. A card only gets a window when the check is
        /// on, the match has an agreed kick-off, and nothing has been decided yet — otherwise every
        /// finished match in a season-long bracket would carry a stale countdown.
        /// </summary>
        private static void ResolveCheckInWindows(TournamentStructureDto response, TournamentEntity tournament)
        {
            if (!tournament.RequireMatchCheckIn) return;

            int grace = MatchCheckInRules.ResolveGraceMinutes(tournament.CheckInGraceMinutes);

            foreach (var match in response.Stages
                .SelectMany(s => (s.Rounds ?? Enumerable.Empty<BracketRoundDto>()).SelectMany(r => r.Matches)
                    .Concat((s.Groups ?? Enumerable.Empty<GroupDto>()).SelectMany(g => g.Matches))))
            {
                if (match.StartTime == null) continue;
                if (match.Status != MatchStatus.Scheduled) continue;

                match.CheckInOpensAt = MatchCheckInRules.OpensAt(match.StartTime.Value);
                match.CheckInDeadline = MatchCheckInRules.Deadline(
                    match.StartTime.Value, match.HomeCheckedInOn, match.AwayCheckedInOn, grace);
            }
        }

        private static void ResolveSeriesFormat(TournamentStructureDto response, TournamentEntity tournament)
        {
            foreach (var stage in response.Stages)
            {
                var stageDefault = SeriesEvaluator.DefaultBestOfFor(
                    tournament.Format, stage.Type, tournament.BestOf, tournament.KnockoutBestOf);

                foreach (var match in (stage.Rounds ?? Enumerable.Empty<BracketRoundDto>()).SelectMany(r => r.Matches)
                    .Concat((stage.Groups ?? Enumerable.Empty<GroupDto>()).SelectMany(g => g.Matches)))
                {
                    if (match.BestOf <= 0) match.BestOf = stageDefault;
                    match.TiebreakBestOf ??= response.TiebreakBestOf;
                    match.SeriesWinCondition = response.SeriesWinCondition;
                }
            }
        }

        #region 1. Tournament Generation Entry Points

        public async Task CreateBracket(CreateBracketRequest request)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(request.TournamentId);

            if (tournament == null)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNotFound"]);

            if (tournament.TournamentParticipants == null || tournament.TournamentParticipants.Count < 2)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotEnoughParticipantsStart"]);

            // Every participating team must field a full lineup: sub-matches are created per lineup
            // slot, so a short side produces matches with no player that can never be played, which
            // permanently stalls the bracket. The frontend gates this, but enforce it here too.
            // Counted over starters, not the whole roster — bench players get no fixture, so a team
            // of 3 starters + 2 reserves is ready while 2 starters + 3 reserves is not.
            if (tournament.IsTeamTournament && tournament.TeamSize.HasValue)
            {
                int requiredSize = tournament.TeamSize.Value;
                var teams = await this.AppUnitOfWork.TournamentTeamRepository.GetFinalByTournamentId(request.TournamentId);

                var incompleteTeams = teams
                    .Select(t => new { t.TeamName, MemberCount = t.Members.Count(m => m.UserId.HasValue && !m.IsReserve) })
                    .Where(t => t.MemberCount < requiredSize)
                    .Select(t => $"{t.TeamName} ({t.MemberCount}/{requiredSize})")
                    .ToList();

                if (incompleteTeams.Count > 0)
                    throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.TeamsNotFull"], string.Join(", ", incompleteTeams)));
            }

            var tournamentId = request.TournamentId;

            // Seeding choice (random shuffle / hand-made / standard seeding / pot draw). Rejected up
            // front when the format doesn't offer it, before the generation claim is taken.
            var draw = BuildDraw(tournament, request, this.LocalizationService);

            TimeSpan? roundDuration = tournament.RoundDurationMinutes.HasValue
                ? TimeSpan.FromMinutes(tournament.RoundDurationMinutes.Value)
                : null;

            // Atomic claim (CAS on Status): exactly one request may generate the bracket.
            // Without this, a double-tap or client retry produced two complete brackets —
            // the InProgress flip used to happen only at the end of generation. Generators
            // no longer touch Status themselves.
            var previousStatus = tournament.Status;

            // The claim takes the entry lock, and checks the roster read above is still the roster: an
            // invite accepted (or a sign-up approved) after that read would otherwise be a participant
            // the draw never saw. Once the claim commits, every later entry sees InProgress and is refused.
            bool claimed = await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
            {
                await this.AppUnitOfWork.TournamentRepository.LockEntry(tournamentId);

                if (!await this.AppUnitOfWork.TournamentRepository.TryClaimBracketGeneration(tournamentId))
                    return false;

                int entrants = await this.AppUnitOfWork.TournamentParticipantRepository.CountByTournament(tournamentId);
                if (entrants != tournament.TournamentParticipants!.Count)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.RosterChangedWhileStarting"]);

                return true;
            });
            if (!claimed)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentAlreadyStarted"]);

            try
            {
                await GenerateBracketForFormat(tournament, tournamentId, roundDuration, draw);

                // Only recorded once generation actually succeeded, so a tournament that failed and
                // was retried with a different mode doesn't advertise the abandoned one.
                await this.AppUnitOfWork.TournamentRepository.SetBracketSeedingMode(tournamentId, draw.Mode);
            }
            catch
            {
                // Hand the claim back so a failed generation (e.g. invalid Swiss/group config
                // detected inside a generator) can be corrected and retried.
                await this.AppUnitOfWork.TournamentRepository.RestoreBracketGenerationClaim(tournamentId, previousStatus);
                throw;
            }

            await cacheService.RemoveAsync($"tournament:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"bracket:{tournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentId}:*");
            await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentLive);

            // Notify all participants that the tournament is now live (Expo push + Discord webhook)
            await this.bracketNotifier.TournamentStarted(tournament, tournamentId);
        }

        /// <summary>
        /// Tears the knockout bracket back down (admin only) so a group-stage result can be corrected
        /// and the bracket re-drawn. The group stage itself is left untouched — only the knockout stage
        /// (and, for double-elimination, its losers bracket) is cleared. Once empty, group results
        /// become editable again and the bracket re-draws either automatically (when the corrected
        /// group finishes) or on demand via <see cref="DrawKnockoutFromGroups"/>.
        /// </summary>
        public async Task ResetKnockoutStage(Guid tournamentId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (!await this.tournamentAuth.CanManageTournamentAsync(tournamentId, currentUser))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffResetBracket"]);

            await WithAdvancementLockAsync(tournamentId, async () =>
            {
                await EnsureTournamentStillRunningAsync(tournamentId);
                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);
                var groupStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 1);
                if (groupStage?.Type != StageType.GroupStage && groupStage?.Type != StageType.Swiss)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoGroupStageNoBracket"]);

                var knockoutStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 2);
                if (knockoutStage == null)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoKnockoutStage"]);

                await TearDownKnockoutMatchesAsync(tournament, knockoutStage);
                await this.SaveAsync();
            });
            await InvalidateTournamentBracketCaches(tournamentId);
        }

        /// <summary>
        /// Draws (or re-draws) the knockout bracket from the finished group standings on demand (admin
        /// only). Used after <see cref="ResetKnockoutStage"/> to re-seed without changing any result, or
        /// when the organiser wants to draw the bracket manually. No-op-safe: the underlying check
        /// refuses to draw twice or before the groups are complete.
        /// </summary>
        public async Task DrawKnockoutFromGroups(Guid tournamentId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (!await this.tournamentAuth.CanManageTournamentAsync(tournamentId, currentUser))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffDrawBracket"]);

            var groupStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 1);
            if (groupStage == null || (groupStage.Type != StageType.GroupStage && groupStage.Type != StageType.Swiss))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoGroupStageToDrawFrom"]);

            var knockoutStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 2);
            // A plain Swiss tournament ends on its standings: there is nothing to draw.
            if (knockoutStage == null && groupStage.Type == StageType.Swiss)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoKnockoutStage"]);
            if (knockoutStage != null && await this.AppUnitOfWork.MatchRepository.HasMatchesForStage(knockoutStage.Id!.Value))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.BracketAlreadyDrawn"]);

            // Serialised like the automatic draw: CheckAndAdvanceGroupStage is a check-then-act over
            // many rows and must not race a concurrent result finalise.
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(tournamentId);
            try
            {
                if (groupStage.Type == StageType.Swiss)
                {
                    var last = (await this.AppUnitOfWork.MatchRepository.GetByStageId(groupStage.Id!.Value))
                        .MaxBy(m => m.RoundNumber ?? 1);
                    if (last != null) await CheckAndAdvanceSwissStage(last);
                }
                else
                {
                    await CheckAndAdvanceGroupStage(tournamentId, groupStage.Id!.Value);
                }
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(tournamentId);
            }

            await InvalidateTournamentBracketCaches(tournamentId);
        }

        /// <summary>
        /// Manual re-seed (platform admin only): exchange the bracket positions of two first-round participants.
        /// Tournament staff are deliberately refused. The knockout after a group or Swiss phase is drawn by
        /// fixed rules — pots, group separation, standings — and an organizer who plays in the tournament
        /// could otherwise hand themselves an easier path than the draw gave them (it happened: an organizer
        /// who also played moved themselves off a group winner a minute after the draw). The draw is final
        /// for staff; a platform admin can still step in for support cases.
        ///
        /// Always surgical: the two trade places in every fixture that holds either of them — their
        /// first-round match, a bye's bookkeeping row and the match a bye already advanced them into —
        /// and nothing else in the bracket moves. Everyone else keeps their fixture, agreed time and chat,
        /// and a match played elsewhere in the bracket does not stand in the way.
        ///
        /// Every fixture the swap touches must still be open: no result, series game, proposal, evidence
        /// or verified recording on it (for a tie, on any of its games). A fixture whose pairing changes
        /// drops the old pair's arrangement and chat (<see cref="ResetFixtureArrangement"/>), and whoever
        /// left it is taken out of its live chat group.
        ///
        /// Runs in one transaction under the tournament's advancement lock. Every result write takes the
        /// same lock and re-checks the participants under it (<see cref="EnsureParticipantsUnchangedAsync"/>),
        /// so a report racing the swap is refused instead of landing on the old pairing.
        /// </summary>
        public async Task SwapBracketParticipants(Guid tournamentId, Guid participantAId, Guid participantBId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (currentUser.RoleEnum != UserRoleEnum.Admin)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyAdminEditSeeding"]);

            if (participantAId == participantBId)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.PickTwoDifferentTeams"]);

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);

            var knockoutStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 2);
            if (knockoutStage == null
                || (knockoutStage.Type != StageType.SingleEliminationBracket && knockoutStage.Type != StageType.DoubleEliminationWinnersBracket))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoKnockoutBracketToEdit"]);

            var stageIds = await KnockoutStageIdsAsync(tournamentId, knockoutStage);

            BracketSwapOutcome outcome;
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(tournamentId);
            try
            {
                outcome = await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
                {
                    var result = tournament.IsTeamTournament
                        ? await SwapTeamBracketSlotsAsync(tournament, knockoutStage.Id!.Value, stageIds, participantAId, participantBId)
                        : await SwapSoloBracketSlotsAsync(knockoutStage.Id!.Value, stageIds, participantAId, participantBId);

                    // Keep each team's Seed travelling with it so the bracket labels stay consistent.
                    await SwapParticipantSeedsAsync(participantAId, participantBId);

                    await this.SaveAsync();
                    return result;
                });
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(tournamentId);
            }

            foreach (var (matchId, userIds) in outcome.LeftChats)
                await this.chatAccessRevoker.RevokeAsync(matchId, userIds);

            // Fixtures, kick-offs and unread chat changed for everyone in a touched fixture.
            foreach (var userId in outcome.AffectedUserIds)
                await this.badgeService.PushAsync(userId);

            await InvalidateTournamentBracketCaches(tournamentId);
        }

        // What a committed swap still owes outside its transaction.
        private sealed class BracketSwapOutcome
        {
            /// <summary>Per re-paired fixture, the users who left it — to be taken out of its live chat group.</summary>
            public List<(Guid MatchId, List<Guid> UserIds)> LeftChats { get; } = new();

            /// <summary>Everyone who played in a touched fixture — their badges changed.</summary>
            public HashSet<Guid> AffectedUserIds { get; } = new();
        }

        private async Task<BracketSwapOutcome> SwapSoloBracketSlotsAsync(Guid knockoutStageId, List<Guid> stageIds, Guid aId, Guid bId)
        {
            var matches = new List<MatchEntity>();
            foreach (var stageId in stageIds)
                matches.AddRange(await this.AppUnitOfWork.MatchRepository.GetByStageId(stageId));

            var firstRound = matches.Where(m => m.TournamentStageId == knockoutStageId && (m.RoundNumber ?? 1) == 1).ToList();
            if (!firstRound.Any(m => m.HomeParticipantId == aId || m.AwayParticipantId == aId)
                || !firstRound.Any(m => m.HomeParticipantId == bId || m.AwayParticipantId == bId))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamsMustBeFirstRound"]);

            var affected = matches
                .Where(m => HoldsEither(m.HomeParticipantId, m.AwayParticipantId, m.WinnerParticipantId, aId, bId))
                .ToList();

            var openIds = new List<Guid>();
            foreach (var m in affected)
            {
                if (IsSoloByeRecord(m)) continue;
                if (!IsOpenMatch(m))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.SwapMatchAlreadyReported"]);
                openIds.Add(m.Id!.Value);
            }

            // Evidence or a verified recording means somebody is already reporting that fixture.
            if (await this.AppUnitOfWork.MatchEvidenceRepository.AnyForMatches(openIds, includeSoftDeleted: false)
                || await this.AppUnitOfWork.MatchResultVerificationRepository.AnyVerifiedForMatches(openIds))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.SwapMatchAlreadyReported"]);

            var userByParticipant = await ParticipantUserIdsAsync(
                affected.SelectMany(m => new[] { m.HomeParticipantId, m.AwayParticipantId }));

            var outcome = new BracketSwapOutcome();
            var droppedThreads = new List<Guid>();

            foreach (var m in affected)
            {
                bool isBye = IsSoloByeRecord(m);
                Guid? homeBefore = m.HomeParticipantId, awayBefore = m.AwayParticipantId;

                m.HomeParticipantId = Exchange(m.HomeParticipantId, aId, bId);
                m.AwayParticipantId = Exchange(m.AwayParticipantId, aId, bId);
                m.WinnerParticipantId = Exchange(m.WinnerParticipantId, aId, bId);

                if (homeBefore == m.AwayParticipantId && awayBefore == m.HomeParticipantId)
                {
                    // The same two players with sides exchanged: their arrangement still stands, and each
                    // side's part of it follows its player across.
                    FlipSideState(m);
                }
                else
                {
                    if (!isBye)
                        ResetFixtureArrangement(m, homeChanged: homeBefore != m.HomeParticipantId, awayChanged: awayBefore != m.AwayParticipantId);

                    droppedThreads.Add(m.Id!.Value);

                    var leftUserIds = new[] { homeBefore, awayBefore }
                        .Where(p => p.HasValue && p != m.HomeParticipantId && p != m.AwayParticipantId)
                        .Select(p => userByParticipant.GetValueOrDefault(p!.Value))
                        .Where(u => u.HasValue).Select(u => u!.Value)
                        .ToList();
                    if (leftUserIds.Count > 0) outcome.LeftChats.Add((m.Id!.Value, leftUserIds));
                }

                // A and B only trade places, so the players before the swap are the players after it.
                foreach (var p in new[] { homeBefore, awayBefore })
                    if (p.HasValue && userByParticipant.GetValueOrDefault(p.Value) is Guid userId)
                        outcome.AffectedUserIds.Add(userId);

                await this.AppUnitOfWork.MatchRepository.UpdateEntity(m, this.UserContextReader);
            }

            // A re-paired fixture's thread belonged to the old pair: the newcomer must not read it, and
            // the one who left must stop hearing from it (a new message notifies everyone who ever wrote
            // there). Its read cursors and mutes go with it.
            await this.AppUnitOfWork.MatchChatRepository.DeleteByMatchIds(droppedThreads);
            await this.AppUnitOfWork.MatchChatReadRepository.DeleteByMatchIds(droppedThreads);

            return outcome;
        }

        private async Task<BracketSwapOutcome> SwapTeamBracketSlotsAsync(
            TournamentEntity tournament, Guid knockoutStageId, List<Guid> stageIds, Guid aId, Guid bId)
        {
            var teamMatches = new List<TeamMatchEntity>();
            foreach (var stageId in stageIds)
                teamMatches.AddRange(await this.AppUnitOfWork.TeamMatchRepository.GetByStageId(stageId));

            var firstRound = teamMatches.Where(tm => tm.TournamentStageId == knockoutStageId && (tm.RoundNumber ?? 1) == 1).ToList();
            if (!firstRound.Any(tm => tm.HomeTeamParticipantId == aId || tm.AwayTeamParticipantId == aId)
                || !firstRound.Any(tm => tm.HomeTeamParticipantId == bId || tm.AwayTeamParticipantId == bId))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamsMustBeFirstRound"]);

            var affected = teamMatches
                .Where(tm => HoldsEither(tm.HomeTeamParticipantId, tm.AwayTeamParticipantId, tm.WinnerTeamParticipantId, aId, bId))
                .ToList();

            foreach (var tm in affected)
            {
                if (!IsTeamByeRecord(tm) && !IsOpenTeamMatch(tm))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.SwapMatchAlreadyReported"]);
            }

            // Every tie that changes hands gets its games rebuilt for the new line-ups, so the old games
            // are hard-deleted — and a soft-deleted evidence row blocks that delete as surely as a live one.
            var oldGames = affected.SelectMany(tm => tm.SubMatches ?? new List<MatchEntity>()).ToList();
            var oldGameIds = oldGames.Select(sm => sm.Id!.Value).ToList();
            if (await this.AppUnitOfWork.MatchEvidenceRepository.AnyForMatches(oldGameIds, includeSoftDeleted: true)
                || await this.AppUnitOfWork.MatchResultVerificationRepository.AnyVerifiedForMatches(oldGameIds))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.SwapMatchAlreadyReported"]);

            // The new games take over the round settings the old ones were stamped with.
            var templateByTie = affected
                .Where(tm => tm.SubMatches != null && tm.SubMatches.Count > 0)
                .ToDictionary(tm => tm.Id!.Value, tm => tm.SubMatches[0]);

            var outcome = new BracketSwapOutcome();
            foreach (var sm in oldGames)
            {
                if (sm.HomeUserId.HasValue) outcome.AffectedUserIds.Add(sm.HomeUserId.Value);
                if (sm.AwayUserId.HasValue) outcome.AffectedUserIds.Add(sm.AwayUserId.Value);
            }

            foreach (var tm in affected)
            {
                tm.HomeTeamParticipantId = Exchange(tm.HomeTeamParticipantId, aId, bId);
                tm.AwayTeamParticipantId = Exchange(tm.AwayTeamParticipantId, aId, bId);
                tm.WinnerTeamParticipantId = Exchange(tm.WinnerTeamParticipantId, aId, bId);

                // A tie-break representative is a player of the side's old team.
                tm.HomeTeamRepresentativeUserId = null;
                tm.AwayTeamRepresentativeUserId = null;

                await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(tm, this.UserContextReader);
            }

            // The old games' chat belonged to the old line-ups. Deleted here rather than left to the
            // cascade, so the swap does not depend on migration 86 having run.
            await this.AppUnitOfWork.MatchChatRepository.DeleteByMatchIds(oldGameIds);
            await this.AppUnitOfWork.MatchChatReadRepository.DeleteByMatchIds(oldGameIds);
            foreach (var sm in oldGames)
                await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(sm);

            // Flushed before the new games go in: they take the old games' (stage, round, order) slots,
            // which UX_Match_Slot_Ungrouped keeps unique. Still inside the caller's transaction.
            await this.SaveAsync();

            var rebuilt = affected
                .Where(tm => !IsTeamByeRecord(tm) && tm.HomeTeamParticipantId.HasValue && tm.AwayTeamParticipantId.HasValue)
                .ToList();
            if (rebuilt.Count == 0) return outcome;

            var participants = new List<TournamentParticipantEntity>();
            foreach (var pid in rebuilt.SelectMany(tm => new[] { tm.HomeTeamParticipantId!.Value, tm.AwayTeamParticipantId!.Value }).Distinct())
                participants.Add(await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(pid));
            var membersByParticipant = await BuildMembersByParticipantMap(participants);

            int teamSize = tournament.TeamSize ?? 1;
            var rand = new Random();
            foreach (var tm in rebuilt)
            {
                templateByTie.TryGetValue(tm.Id!.Value, out var template);
                DateTime? roundDeadline = template != null
                    ? template.RoundDeadline
                    : await GetRoundDeadline(tm.TournamentStageId!.Value, tm.RoundNumber ?? 1);

                foreach (var sm in BuildSubMatchesForTeamMatch(tm, teamSize, null, membersByParticipant, rand))
                {
                    sm.RoundDeadline = roundDeadline;
                    if (template != null)
                    {
                        sm.RoundOpenAt = template.RoundOpenAt;
                        sm.BestOf = template.BestOf;
                        sm.TiebreakBestOf = template.TiebreakBestOf;
                    }

                    await this.AppUnitOfWork.MatchRepository.AddEntity(sm, this.UserContextReader);

                    if (sm.HomeUserId.HasValue) outcome.AffectedUserIds.Add(sm.HomeUserId.Value);
                    if (sm.AwayUserId.HasValue) outcome.AffectedUserIds.Add(sm.AwayUserId.Value);
                }
            }

            return outcome;
        }

        // The knockout's stages: the single-elimination / winners bracket, plus the losers bracket that
        // sits at the next order for double elimination.
        private async Task<List<Guid>> KnockoutStageIdsAsync(Guid tournamentId, TournamentStageEntity knockoutStage)
        {
            var stageIds = new List<Guid> { knockoutStage.Id!.Value };

            // A Swiss play-in comes before the bracket it feeds; both come out of the same standings.
            if (knockoutStage.Type == StageType.PlayIn)
            {
                var bracket = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, knockoutStage.Order + 1);
                if (bracket != null)
                    stageIds.AddRange(await KnockoutStageIdsAsync(tournamentId, bracket));
            }

            if (knockoutStage.Type == StageType.DoubleEliminationWinnersBracket)
            {
                var lbStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, knockoutStage.Order + 1);
                if (lbStage != null && lbStage.Type == StageType.DoubleEliminationLosersBracket)
                    stageIds.Add(lbStage.Id!.Value);
            }

            return stageIds;
        }

        private static Guid? Exchange(Guid? id, Guid a, Guid b) => id == a ? b : id == b ? a : id;

        private static bool HoldsEither(Guid? home, Guid? away, Guid? winner, Guid a, Guid b)
            => home == a || home == b || away == a || away == b || winner == a || winner == b;

        // The row the draw leaves for a bye: one side, completed, won by that side, nothing played.
        private static bool IsSoloByeRecord(MatchEntity m)
            => m.HomeParticipantId.HasValue != m.AwayParticipantId.HasValue
               && m.Status == MatchStatus.Completed
               && m.WinnerParticipantId == (m.HomeParticipantId ?? m.AwayParticipantId)
               && !m.HasRecordedPlay && !m.HasPendingReport;

        private static bool IsOpenMatch(MatchEntity m) => m.IsUnreportedFixture;

        private static bool IsTeamByeRecord(TeamMatchEntity tm)
            => tm.HomeTeamParticipantId.HasValue != tm.AwayTeamParticipantId.HasValue
               && tm.Status == TeamMatchStatus.Completed
               && tm.WinnerTeamParticipantId == (tm.HomeTeamParticipantId ?? tm.AwayTeamParticipantId)
               && (tm.SubMatches == null || tm.SubMatches.Count == 0);

        // A tie stays Pending until every one of its games is in, so its own status says nothing about
        // the games already played: each of them has to be open too.
        private static bool IsOpenTeamMatch(TeamMatchEntity tm)
            => tm.Status == TeamMatchStatus.Pending
               && !tm.WinnerTeamParticipantId.HasValue
               && (tm.SubMatches ?? new List<MatchEntity>()).All(IsOpenMatch);

        /// <summary>
        /// A fixture whose pairing changed keeps nothing of the old pair's arrangement: the agreed
        /// kick-off and the ready check belonged to two players who no longer meet, and the side that
        /// changed hands takes its offered hours with it. The side that stayed keeps its hours, so the
        /// newcomer can simply pick one. The "your opponent is decided" push and the round-deadline
        /// reminders go out again, to the pair that will actually play.
        /// </summary>
        private static void ResetFixtureArrangement(MatchEntity m, bool homeChanged, bool awayChanged)
        {
            if (m.Status == MatchStatus.Scheduled) m.Status = MatchStatus.Pending;
            m.ScheduledStartTime = null;
            m.ScheduledOutsideAppByUserId = null;

            // Null, not "[]" — see MatchService.ClearSchedule.
            if (homeChanged)
            {
                m.HomeSlotsJson = null;
                m.HomeSlotsSetOn = null;
            }
            if (awayChanged)
            {
                m.AwaySlotsJson = null;
                m.AwaySlotsSetOn = null;
            }

            ResetCheckIn(m);
            m.OpponentNotifiedOn = null;
            m.RoundReminderStage = 0;
        }

        private static void FlipSideState(MatchEntity m)
        {
            (m.HomeSlotsJson, m.AwaySlotsJson) = (m.AwaySlotsJson, m.HomeSlotsJson);
            (m.HomeSlotsSetOn, m.AwaySlotsSetOn) = (m.AwaySlotsSetOn, m.HomeSlotsSetOn);
            (m.HomeCheckedInOn, m.AwayCheckedInOn) = (m.AwayCheckedInOn, m.HomeCheckedInOn);
            (m.HomeUserId, m.AwayUserId) = (m.AwayUserId, m.HomeUserId);
        }

        // participantId -> the player behind it; null for a team participant.
        private async Task<Dictionary<Guid, Guid?>> ParticipantUserIdsAsync(IEnumerable<Guid?> participantIds)
        {
            var userByParticipant = new Dictionary<Guid, Guid?>();
            foreach (var id in participantIds.Where(p => p.HasValue).Select(p => p!.Value).Distinct())
            {
                var participant = await this.AppUnitOfWork.TournamentParticipantRepository.GetById(id);
                userByParticipant[id] = participant?.UserId;
            }
            return userByParticipant;
        }

        private async Task SwapParticipantSeedsAsync(Guid aId, Guid bId)
        {
            var a = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(aId);
            var b = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(bId);
            (a.Seed, b.Seed) = (b.Seed, a.Seed);
            await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(a, this.UserContextReader);
            await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(b, this.UserContextReader);
        }

        // Validate and remove the unplayed knockout fixtures under the tournament lock.
        // Double elimination includes both the winners and losers brackets.
        private async Task TearDownKnockoutMatchesAsync(TournamentEntity tournament, TournamentStageEntity knockoutStage)
        {
            var stageIds = await KnockoutStageIdsAsync(tournament.Id!.Value, knockoutStage);

            var teamMatches = new List<TeamMatchEntity>();
            var matches = new List<MatchEntity>();
            foreach (var stageId in stageIds)
            {
                if (tournament.IsTeamTournament)
                {
                    var stageTeamMatches = await this.AppUnitOfWork.TeamMatchRepository.GetByStageId(stageId);
                    teamMatches.AddRange(stageTeamMatches);
                    matches.AddRange(stageTeamMatches.SelectMany(tm => tm.SubMatches ?? new List<MatchEntity>()));
                }
                else
                {
                    matches.AddRange(await this.AppUnitOfWork.MatchRepository.GetByStageId(stageId));
                }
            }

            // Validate precisely the rows being removed, including games of a pending team tie.
            // A one-sided bye can be Completed without a result. Never exempt recorded play.
            if (teamMatches.Count == 0 && matches.Count == 0)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.BracketNotDrawnYet"]);

            if (teamMatches.Any(tm => !IsTeamByeRecord(tm) && !IsOpenTeamMatch(tm))
                || matches.Any(m => !IsOpenMatch(m) && !IsSoloByeRecord(m)))
                throw new BusinessRuleException(tournament.Status == TournamentStatus.Completed
                    ? this.LocalizationService["BusinessRule.TournamentAlreadyCompleted"]
                    : this.LocalizationService["BusinessRule.KnockoutPlayedRevertFirst"]);

            // Chat and read cursors cascade with the match (migration 86); evidence deliberately does not.
            await EnsureNoEvidenceBeforeDeleteAsync(matches.Select(m => m.Id!.Value).ToList());

            foreach (var m in matches)
                await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(m);
            foreach (var tm in teamMatches)
                await this.AppUnitOfWork.TeamMatchRepository.HardDeleteEntity(tm);
        }

        /// <summary>
        /// Refuses to hard-delete matches that carry evidence. Its foreign key has no cascade on purpose
        /// — the row is the only handle on a stored file — so the delete would fail on the key anyway;
        /// this turns that into a clear 400. Soft-deleted rows count: they hold the key all the same.
        /// </summary>
        private async Task EnsureNoEvidenceBeforeDeleteAsync(IReadOnlyCollection<Guid> matchIds)
        {
            if (await this.AppUnitOfWork.MatchEvidenceRepository.AnyForMatches(matchIds, includeSoftDeleted: true))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchEvidenceBlocksRemoval"]);
        }

        private async Task InvalidateTournamentBracketCaches(Guid tournamentId)
        {
            await cacheService.RemoveByPatternAsync($"bracket:{tournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentId}:*");
            await cacheService.RemoveAsync($"tournament:{tournamentId}");
        }

        /// <summary>
        /// Everything the organiser's draw picker needs before the bracket exists: which seeding modes
        /// this format offers, the shape that has to be filled (bracket size + byes, or the group /
        /// pot counts) and the entrants to place. Manager-only — it lists the full field of a
        /// tournament whose bracket has not been drawn yet.
        /// </summary>
        public async Task<BracketDrawOptionsDto> GetDrawOptions(Guid tournamentId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (!await this.tournamentAuth.CanManageTournamentAsync(tournamentId, currentUser))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffSetUpDraw"]);

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);
            var participants = await this.AppUnitOfWork.TournamentParticipantRepository
                .GetEntitiesByTournamentIdWithNames(tournamentId);

            var entrants = OrderByRegistration(participants)
                .Select(p => new BracketDrawEntrantDto
                {
                    ParticipantId = p.Id!.Value,
                    UserId = p.UserId,
                    TeamId = p.TeamId,
                    // Username, not Nickname: a persisted-empty nickname would render a blank chip.
                    DisplayName = p.Team?.TeamName ?? p.User?.Username ?? "Unknown",
                    AvatarUrl = p.Team?.CaptainUser?.AvatarUrl ?? p.User?.AvatarUrl,
                    Seed = p.Seed,
                })
                .ToList();

            var options = new BracketDrawOptionsDto
            {
                TournamentId = tournamentId,
                Format = tournament.Format,
                IsTeamTournament = tournament.IsTeamTournament,
                EntrantCount = entrants.Count,
                SupportedModes = SupportedSeedingModes(tournament.Format),
                Entrants = entrants,
            };

            if (tournament.Format == TournamentFormat.SingleElimination
                || tournament.Format == TournamentFormat.DoubleElimination)
            {
                int bracketSize = entrants.Count >= 2 ? GetNextPowerOfTwo(entrants.Count) : 0;
                options.BracketSize = bracketSize;
                options.ByeCount = Math.Max(0, bracketSize - entrants.Count);
            }
            else if (tournament.Format == TournamentFormat.GroupStageWithKnockout)
            {
                int groups = tournament.GroupsCount ?? 0;
                options.GroupsCount = groups;
                options.QualifiersPerGroup = tournament.QualifiersPerGroup;
                options.PotCount = groups > 0 && entrants.Count > 0
                    ? (int)Math.Ceiling((double)entrants.Count / groups)
                    : null;
            }

            return options;
        }

        /// <summary>
        /// The seeding modes each format can actually honour. Random is always available; League and
        /// Swiss have no opening arrangement worth hand-picking (a round-robin plays every pairing
        /// anyway, and Swiss round 1 is derived from the standings order), so they stay random-only.
        /// </summary>
        /// <remarks>
        /// <see cref="BracketSeedingMode.Seeded"/> is deliberately offered nowhere. There is no
        /// player rating in the product yet, so "seed 1" would only ever mean "registered first" —
        /// and that would decide the pairings, who gets a bye and how the groups are split, on
        /// something that says nothing about strength. Manual and Pots cover the real need until a
        /// ranking exists. The engine side (<see cref="BuildEliminationSlots"/> /
        /// <see cref="BuildGroupAssignment"/>) still implements it and stays under test, so
        /// re-offering it is a one-line change here once seeds mean something.
        /// </remarks>
        public static List<BracketSeedingMode> SupportedSeedingModes(TournamentFormat format) => format switch
        {
            TournamentFormat.SingleElimination or TournamentFormat.DoubleElimination =>
                new List<BracketSeedingMode> { BracketSeedingMode.Random, BracketSeedingMode.Manual },

            TournamentFormat.GroupStageWithKnockout =>
                new List<BracketSeedingMode> { BracketSeedingMode.Random, BracketSeedingMode.Manual, BracketSeedingMode.Pots },

            _ => new List<BracketSeedingMode> { BracketSeedingMode.Random },
        };

        private static BracketDraw BuildDraw(TournamentEntity tournament, CreateBracketRequest request, ILocalizationService localization)
        {
            // Old clients send no mode at all — that's a random draw, exactly as before.
            var mode = request.SeedingMode ?? BracketSeedingMode.Random;

            if (!SupportedSeedingModes(tournament.Format).Contains(mode))
                throw new BusinessRuleException(string.Format(localization["BusinessRule.DrawModeUnsupported"], mode.ToString().ToLowerInvariant()));

            if ((mode == BracketSeedingMode.Manual || mode == BracketSeedingMode.Pots) && request.DrawPlan == null)
                throw new BusinessRuleException(localization["BusinessRule.DrawMissing"]);

            return new BracketDraw(mode, request.DrawPlan);
        }

        /// <summary>
        /// Entrants in the order they joined. This is the order the Seeded modes treat as the ranking
        /// (seed 1 = first in), and the order the draw picker shows.
        /// </summary>
        private static List<TournamentParticipantEntity> OrderByRegistration(List<TournamentParticipantEntity> participants)
            => participants
                .OrderBy(p => p.Seed ?? int.MaxValue)
                .ThenBy(p => p.CreatedOn ?? DateTime.MaxValue)
                .ThenBy(p => p.Id)
                .ToList();

        /// <summary>
        /// Lays the entrants out over the first round (index 2i / 2i+1 are the two sides of match i,
        /// null = bye) and stamps each entrant's Seed to match where it landed. Random shuffles the
        /// field, Seeded keeps registration order, Manual takes the organiser's exact placement — in
        /// all three cases the caller persists the participants afterwards.
        /// </summary>
        private static List<TournamentParticipantEntity?> BuildEliminationSlots(
            List<TournamentParticipantEntity> participants, BracketDraw draw, ILocalizationService localization)
        {
            int bracketSize = GetNextPowerOfTwo(participants.Count);
            var seedOrder = GetStandardSeedOrder(bracketSize);

            if (draw.Mode == BracketSeedingMode.Manual)
            {
                var planned = draw.Plan?.Slots
                    ?? throw new BusinessRuleException(localization["BusinessRule.ManualDrawMissingSlots"]);

                if (planned.Count != bracketSize)
                    throw new BusinessRuleException(string.Format(
                        localization["BusinessRule.BracketSlotCountMismatch"],
                        participants.Count, bracketSize, bracketSize - participants.Count, planned.Count));

                var byId = ResolvePlacedEntrants(
                    planned.Where(s => s.HasValue).Select(s => s!.Value), participants, "bracket", localization);

                var manualSlots = new List<TournamentParticipantEntity?>(bracketSize);
                for (int i = 0; i < bracketSize; i++)
                {
                    if (!planned[i].HasValue)
                    {
                        manualSlots.Add(null);
                        continue;
                    }

                    // Position dictates the seed: the entrant inherits the seed the standard spread
                    // puts in that slot, so seed labels and the swap tool still make sense on a
                    // hand-made bracket.
                    var participant = byId[planned[i]!.Value];
                    participant.Seed = seedOrder[i];
                    manualSlots.Add(participant);
                }

                // A first-round pair with nobody in it is not a bye — AutoAdvanceByes closes it with
                // no winner, so the match it feeds keeps waiting for a side that never arrives and the
                // bracket wedges. There are always fewer byes than matches, so spreading them out is
                // always possible.
                for (int i = 0; i + 1 < bracketSize; i += 2)
                {
                    if (manualSlots[i] == null && manualSlots[i + 1] == null)
                        throw new BusinessRuleException(string.Format(
                            localization["BusinessRule.MatchHasNobody"], (i / 2) + 1));
                }

                return manualSlots;
            }

            var ordered = draw.Mode == BracketSeedingMode.Seeded
                ? OrderByRegistration(participants)
                : participants.OrderBy(_ => Guid.NewGuid()).ToList();

            for (int i = 0; i < ordered.Count; i++)
                ordered[i].Seed = i + 1;

            var bySeed = ordered.ToDictionary(p => p.Seed!.Value, p => p);

            return seedOrder
                .Select(seed => bySeed.TryGetValue(seed, out var participant) ? participant : null)
                .ToList();
        }

        /// <summary>
        /// Splits the entrants into the group-stage groups (index 0 = Group A) and stamps their Seed.
        /// Random shuffles, Seeded snakes them in registration order (the historic behaviour), Manual
        /// takes the organiser's exact group sheets, and Pots draws one entrant per pot into each
        /// group. The caller persists the participants.
        /// </summary>
        private static List<List<TournamentParticipantEntity>> BuildGroupAssignment(
            List<TournamentParticipantEntity> participants, int numberOfGroups, BracketDraw draw, ILocalizationService localization)
        {
            var buckets = Enumerable.Range(0, numberOfGroups)
                .Select(_ => new List<TournamentParticipantEntity>())
                .ToList();

            switch (draw.Mode)
            {
                case BracketSeedingMode.Manual:
                {
                    var planned = draw.Plan?.Groups
                        ?? throw new BusinessRuleException(localization["BusinessRule.ManualDrawMissingGroups"]);

                    if (planned.Count != numberOfGroups)
                        throw new BusinessRuleException(string.Format(localization["BusinessRule.GroupCountMismatch"], numberOfGroups, planned.Count));

                    var byId = ResolvePlacedEntrants(planned.SelectMany(g => g), participants, "groups", localization);

                    for (int g = 0; g < numberOfGroups; g++)
                    {
                        // A one-entrant group generates no fixtures at all, which would leave the
                        // group stage permanently unfinishable.
                        if (planned[g].Count < 2)
                            throw new BusinessRuleException(string.Format(localization["BusinessRule.GroupNeedsTwoEntrants"], GroupNaming.Name(g, numberOfGroups)));

                        buckets[g].AddRange(planned[g].Select(id => byId[id]));
                    }

                    break;
                }

                case BracketSeedingMode.Pots:
                {
                    var pots = draw.Plan?.Pots
                        ?? throw new BusinessRuleException(localization["BusinessRule.PotDrawMissingPots"]);

                    int potCount = (int)Math.Ceiling((double)participants.Count / numberOfGroups);
                    if (pots.Count != potCount)
                        throw new BusinessRuleException(string.Format(
                            localization["BusinessRule.PotCountMismatch"],
                            participants.Count, numberOfGroups, potCount, pots.Count));

                    var byId = ResolvePlacedEntrants(pots.SelectMany(p => p), participants, "pots", localization);

                    for (int i = 0; i < pots.Count; i++)
                    {
                        // Every pot but the last holds one entrant per group; the last takes the
                        // remainder. Any other shape would leave the groups unbalanced by more than one.
                        int expected = Math.Min(numberOfGroups, participants.Count - (i * numberOfGroups));
                        if (pots[i].Count != expected)
                            throw new BusinessRuleException(string.Format(localization["BusinessRule.PotWrongSize"], i + 1, expected, pots[i].Count));
                    }

                    var potRand = new Random();
                    foreach (var pot in pots)
                    {
                        // Groups are picked at random per pot, so pot 1's top name doesn't always land
                        // in Group A and a short final pot doesn't always lighten the same groups.
                        var groupOrder = Enumerable.Range(0, numberOfGroups).OrderBy(_ => potRand.Next()).ToList();
                        var members = pot.Select(id => byId[id]).OrderBy(_ => potRand.Next()).ToList();

                        for (int i = 0; i < members.Count; i++)
                            buckets[groupOrder[i]].Add(members[i]);
                    }

                    break;
                }

                default:
                {
                    var ordered = draw.Mode == BracketSeedingMode.Seeded
                        ? OrderByRegistration(participants)
                        : participants.OrderBy(_ => Guid.NewGuid()).ToList();

                    // Snake: A B C D | D C B A | A B C D … group sizes stay within one of each other
                    // and, in Seeded mode, entrants adjacent in the order land in different groups.
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        int groupIndex = (i / numberOfGroups) % 2 == 0
                            ? i % numberOfGroups
                            : numberOfGroups - 1 - (i % numberOfGroups);

                        buckets[groupIndex].Add(ordered[i]);
                    }

                    break;
                }
            }

            // One seeding rule for every mode: reading the groups row by row (all group winners' slots
            // first, then the second row, …) numbers the field 1..N. For a pot draw that reproduces
            // the pots exactly; elsewhere it's just a stable, meaningful record of the draw.
            int maxRow = buckets.Count == 0 ? 0 : buckets.Max(b => b.Count);
            int seed = 1;
            for (int row = 0; row < maxRow; row++)
                for (int g = 0; g < buckets.Count; g++)
                    if (row < buckets[g].Count)
                        buckets[g][row].Seed = seed++;

            return buckets;
        }

        /// <summary>
        /// Checks a hand-made draw against the real field: no duplicates, no strangers, nobody left
        /// out. Returns the entrant lookup so the caller can turn ids into the entities it loaded.
        /// </summary>
        private static Dictionary<Guid, TournamentParticipantEntity> ResolvePlacedEntrants(
            IEnumerable<Guid> placedIds, List<TournamentParticipantEntity> participants, string what, ILocalizationService localization)
        {
            var byId = participants
                .Where(p => p.Id.HasValue)
                .ToDictionary(p => p.Id!.Value, p => p);

            var placed = placedIds.ToList();

            if (placed.Distinct().Count() != placed.Count)
                throw new BusinessRuleException(localization["BusinessRule.EntrantPlacedTwice"]);

            if (placed.Any(id => !byId.ContainsKey(id)))
                throw new BusinessRuleException(localization["BusinessRule.DrawHasStaleEntrant"]);

            if (placed.Count != byId.Count)
                throw new BusinessRuleException(string.Format(localization["BusinessRule.EntrantsUnplaced"], what, byId.Count - placed.Count));

            return byId;
        }

        private async Task GenerateBracketForFormat(TournamentEntity tournament, Guid tournamentId, TimeSpan? roundDuration, BracketDraw draw)
        {
            switch (tournament.Format)
            {
                case TournamentFormat.SingleElimination:
                    if (tournament.IsTeamTournament)
                        await GenerateTeamSingleEliminationBracket(tournamentId, draw);
                    else
                        await GenerateSingleEliminationBracket(tournamentId, draw);
                    break;

                case TournamentFormat.League:
                    if (tournament.IsTeamTournament)
                        await GenerateTeamLeagueTournament(tournamentId, doubleRoundRobin: tournament.DoubleRoundRobin, roundDuration: roundDuration);
                    else
                        await GenerateLeagueTournament(tournamentId, doubleRoundRobin: tournament.DoubleRoundRobin, roundDuration: roundDuration);
                    break;

                case TournamentFormat.DoubleElimination:
                    if (tournament.IsTeamTournament)
                        await GenerateTeamDoubleEliminationBracket(tournamentId, draw);
                    else
                        await GenerateDoubleEliminationBracket(tournamentId, draw);
                    break;

                case TournamentFormat.GroupStageWithKnockout:
                    if (!tournament.GroupsCount.HasValue || !tournament.QualifiersPerGroup.HasValue)
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.GroupsAndQualifiersRequired"]);
                    if (tournament.IsTeamTournament)
                        await GenerateTeamGroupStageWithKnockout(tournamentId, tournament.GroupsCount.Value, tournament.QualifiersPerGroup!.Value, roundDuration, tournament.DoubleRoundRobin, draw);
                    else
                        await GenerateGroupStageWithKnockout(tournamentId, tournament.GroupsCount.Value, tournament.QualifiersPerGroup!.Value, roundDuration, tournament.DoubleRoundRobin, draw);
                    break;

                case TournamentFormat.Swiss:
                    // Team Swiss is not wired up — round-by-round pairing would need TeamMatchEntity
                    // generation on every advance plus the team result pipeline. Solo only for now.
                    if (tournament.IsTeamTournament)
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamSwissUnsupported"]);
                    await GenerateSwissTournament(tournamentId, roundDuration);
                    break;

                default:
                    throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.TournamentFormatUnsupported"], tournament.Format));
            }
        }

        #endregion 1. Tournament Generation Entry Points

        #region 2. Generators

        public async Task GenerateSingleEliminationBracket(Guid tournamentId, BracketDraw? draw = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);

            var participants = tournament!.TournamentParticipants?.ToList();
            if (participants == null || participants.Count == 0)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoParticipants"]);

            var bracketSlots = BuildEliminationSlots(participants, draw ?? BracketDraw.RandomDraw, this.LocalizationService);

            foreach (var participant in participants)
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(participant, this.UserContextReader);

            var stage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.SingleEliminationBracket,
                Order = 1,
                Name = "Main Bracket"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(stage, this.UserContextReader);

            var allMatches = GenerateEliminationMatches(tournamentId, stage.Id.Value, bracketSlots, tournament.HasThirdPlaceMatch);

            foreach (var match in allMatches)
            {
                await this.AppUnitOfWork.MatchRepository.AddEntity(match, this.UserContextReader);
            }

            await this.SaveAsync();
        }

        public async Task GenerateLeagueTournament(Guid tournamentId, bool doubleRoundRobin = false, TimeSpan? roundDuration = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);

            var participants = tournament!.TournamentParticipants?
                .OrderBy(x => Guid.NewGuid())
                .ToList();

            var stage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.League,
                Order = 1,
                Name = "League Season"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(stage, this.UserContextReader);

            var group = new TournamentGroupEntity
            {
                Id = Guid.NewGuid(),
                TournamentStageId = stage.Id,
                Name = "League Table"
            };
            await this.AppUnitOfWork.TournamentGroupRepository.AddEntity(group, this.UserContextReader);

            foreach (var p in participants!)
            {
                p.TournamentGroupId = group.Id;
                p.Points = 0; p.Wins = 0; p.Draws = 0; p.Losses = 0; p.GoalsFor = 0; p.GoalsAgainst = 0;
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(p, this.UserContextReader);
            }

            var allMatches = GenerateRoundRobinMatches(tournamentId, stage.Id.Value, participants!, doubleRoundRobin);

            AssignAllRoundSchedules(allMatches, roundDuration);

            foreach (var match in allMatches)
            {
                match.TournamentGroupId = group.Id;
                await this.AppUnitOfWork.MatchRepository.AddEntity(match, this.UserContextReader);
            }

            await this.SaveAsync();
        }

        public async Task GenerateGroupStageWithKnockout(Guid tournamentId, int numberOfGroups, int qualifiersPerGroup, TimeSpan? roundDuration = null, bool doubleRoundRobin = false, BracketDraw? draw = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);
            var participants = tournament!.TournamentParticipants?.ToList();

            if (participants!.Count < numberOfGroups * 2)
                throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.NotEnoughPlayersForGroups"], numberOfGroups * 2, numberOfGroups));

            int totalQualifiers = numberOfGroups * qualifiersPerGroup;
            if (totalQualifiers < 2)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NeedTwoQualifiers"]);
            // Both single- and double-elimination pad the bracket up to the next power of two with byes
            // (e.g. 6 qualifiers → bracket of 8, top 2 seeds on a bye), so any qualifier count works.

            var groupStage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.GroupStage,
                Order = 1,
                Name = "Group Stage",
                QualifiedPlayersCount = qualifiersPerGroup
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(groupStage, this.UserContextReader);

            var groups = new List<TournamentGroupEntity>();
            for (int i = 0; i < numberOfGroups; i++)
            {
                var group = new TournamentGroupEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentStageId = groupStage.Id,
                    Name = GroupNaming.Name(i, numberOfGroups)
                };
                groups.Add(group);
                await this.AppUnitOfWork.TournamentGroupRepository.AddEntity(group, this.UserContextReader);
            }

            var assignment = BuildGroupAssignment(participants, numberOfGroups, draw ?? BracketDraw.RandomDraw, this.LocalizationService);
            var groupParticipants = groups.ToDictionary(g => g.Id!.Value, _ => new List<TournamentParticipantEntity>());

            for (int groupIndex = 0; groupIndex < numberOfGroups; groupIndex++)
            {
                var targetGroup = groups[groupIndex];

                foreach (var participant in assignment[groupIndex])
                {
                    participant.TournamentGroupId = targetGroup.Id;
                    participant.Points = 0;
                    participant.Wins = 0;
                    participant.Draws = 0;
                    participant.Losses = 0;
                    participant.GoalsFor = 0;
                    participant.GoalsAgainst = 0;

                    await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(participant, this.UserContextReader);
                    groupParticipants[targetGroup.Id!.Value].Add(participant);
                }
            }

            var allMatches = new List<MatchEntity>();
            foreach (var group in groups)
            {
                var participantsInGroup = groupParticipants[group.Id!.Value];

                if (participantsInGroup.Count < 2)
                    continue;

                var groupMatches = GenerateRoundRobinMatches(
                    tournamentId,
                    groupStage.Id.Value,
                    participantsInGroup,
                    doubleRoundRobin
                );

                foreach (var m in groupMatches)
                {
                    m.TournamentGroupId = group.Id;
                    m.Stage = MatchStage.GroupStage;
                    allMatches.Add(m);
                }
            }

            AssignAllRoundSchedules(allMatches, roundDuration);

            foreach (var match in allMatches)
            {
                await this.AppUnitOfWork.MatchRepository.AddEntity(match, this.UserContextReader);
            }

            // Knockout phase: single-elim by default, or Winners+Losers bracket stages when the
            // organizer chose double-elimination (solo only, and only when there are enough
            // qualifiers for a real losers bracket). Matches are filled in when the groups finish.
            bool useDoubleKnockout = UseDoubleEliminationKnockout(tournament) && totalQualifiers >= 4;
            await AddKnockoutStages(tournamentId, useDoubleKnockout, firstOrder: 2, qualifiedPlayersCount: totalQualifiers);

            await this.SaveAsync();
        }

        public async Task GenerateTeamLeagueTournament(Guid tournamentId, bool doubleRoundRobin = false, TimeSpan? roundDuration = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);

            if (!tournament!.TeamSize.HasValue)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamSizeRequired"]);

            int teamSize = tournament.TeamSize.Value;

            var participants = tournament.TournamentParticipants?
                .OrderBy(x => Guid.NewGuid())
                .ToList();

            if (participants == null || participants.Count < 2)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotEnoughTeamParticipants"]);

            var stage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.League,
                Order = 1,
                Name = "League Season"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(stage, this.UserContextReader);

            var group = new TournamentGroupEntity
            {
                Id = Guid.NewGuid(),
                TournamentStageId = stage.Id,
                Name = "League Table"
            };
            await this.AppUnitOfWork.TournamentGroupRepository.AddEntity(group, this.UserContextReader);

            foreach (var p in participants)
            {
                p.TournamentGroupId = group.Id;
                p.Points = 0; p.Wins = 0; p.Draws = 0; p.Losses = 0; p.GoalsFor = 0; p.GoalsAgainst = 0;
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(p, this.UserContextReader);
            }

            var teamMatches = GenerateRoundRobinTeamMatches(tournamentId, stage.Id.Value, participants, doubleRoundRobin);

            foreach (var tm in teamMatches)
                await this.AppUnitOfWork.TeamMatchRepository.AddEntity(tm, this.UserContextReader);

            var membersByParticipant = await BuildMembersByParticipantMap(participants);
            var rand = new Random();

            var allSubMatches = new List<MatchEntity>();
            foreach (var tm in teamMatches)
            {
                var subs = BuildSubMatchesForTeamMatch(tm, teamSize, group.Id, membersByParticipant, rand);
                allSubMatches.AddRange(subs);
            }

            AssignAllRoundSchedules(allSubMatches, roundDuration);

            foreach (var sm in allSubMatches)
                await this.AppUnitOfWork.MatchRepository.AddEntity(sm, this.UserContextReader);

            await this.SaveAsync();
        }

        public async Task GenerateTeamGroupStageWithKnockout(Guid tournamentId, int numberOfGroups, int qualifiersPerGroup, TimeSpan? roundDuration = null, bool doubleRoundRobin = false, BracketDraw? draw = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);

            if (!tournament!.TeamSize.HasValue)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamSizeRequired"]);

            int teamSize = tournament.TeamSize.Value;

            var participants = tournament.TournamentParticipants?.ToList();

            if (participants!.Count < numberOfGroups * 2)
                throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.NotEnoughTeamsForGroups"], numberOfGroups * 2, numberOfGroups));

            int totalQualifiers = numberOfGroups * qualifiersPerGroup;
            if (totalQualifiers < 2)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NeedTwoQualifiers"]);
            // Both single- and double-elimination pad the bracket up to the next power of two with byes
            // (e.g. 6 qualifiers → bracket of 8, top 2 seeds on a bye), so any qualifier count works.

            var groupStage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.GroupStage,
                Order = 1,
                Name = "Group Stage",
                QualifiedPlayersCount = qualifiersPerGroup
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(groupStage, this.UserContextReader);

            var groups = new List<TournamentGroupEntity>();
            for (int i = 0; i < numberOfGroups; i++)
            {
                var g = new TournamentGroupEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentStageId = groupStage.Id,
                    Name = GroupNaming.Name(i, numberOfGroups)
                };
                groups.Add(g);
                await this.AppUnitOfWork.TournamentGroupRepository.AddEntity(g, this.UserContextReader);
            }

            var assignment = BuildGroupAssignment(participants, numberOfGroups, draw ?? BracketDraw.RandomDraw, this.LocalizationService);
            var groupParticipants = groups.ToDictionary(g => g.Id!.Value, _ => new List<TournamentParticipantEntity>());

            for (int groupIndex = 0; groupIndex < numberOfGroups; groupIndex++)
            {
                var targetGroup = groups[groupIndex];

                foreach (var participant in assignment[groupIndex])
                {
                    participant.TournamentGroupId = targetGroup.Id;
                    participant.Points = 0;
                    participant.Wins = 0;
                    participant.Draws = 0;
                    participant.Losses = 0;
                    participant.GoalsFor = 0;
                    participant.GoalsAgainst = 0;

                    await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(participant, this.UserContextReader);
                    groupParticipants[targetGroup.Id!.Value].Add(participant);
                }
            }

            var allTeamMatches = new List<TeamMatchEntity>();
            var allSubMatches = new List<MatchEntity>();
            var membersByParticipant = await BuildMembersByParticipantMap(participants);
            var rand = new Random();

            foreach (var g in groups)
            {
                var ps = groupParticipants[g.Id!.Value];
                if (ps.Count < 2) continue;

                var tms = GenerateRoundRobinTeamMatches(tournamentId, groupStage.Id.Value, ps, doubleRoundRobin);
                allTeamMatches.AddRange(tms);

                foreach (var tm in tms)
                {
                    var subs = BuildSubMatchesForTeamMatch(tm, teamSize, g.Id, membersByParticipant, rand);
                    allSubMatches.AddRange(subs);
                }
            }

            foreach (var tm in allTeamMatches)
                await this.AppUnitOfWork.TeamMatchRepository.AddEntity(tm, this.UserContextReader);

            AssignAllRoundSchedules(allSubMatches, roundDuration);

            foreach (var sm in allSubMatches)
                await this.AppUnitOfWork.MatchRepository.AddEntity(sm, this.UserContextReader);

            // Knockout phase: single-elim by default, or Winners+Losers bracket stages when the
            // organizer chose double-elimination and there are enough qualifiers for a real LB.
            // Matches are filled in by CheckAndAdvanceGroupStage once the groups finish.
            bool useDoubleKnockout = UseDoubleEliminationKnockout(tournament) && totalQualifiers >= 4;
            await AddKnockoutStages(tournamentId, useDoubleKnockout, firstOrder: 2, qualifiedPlayersCount: totalQualifiers);

            await this.SaveAsync();
        }

        public async Task GenerateDoubleEliminationBracket(Guid tournamentId, BracketDraw? draw = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);
            var participants = tournament!.TournamentParticipants?.ToList();

            if (participants == null || participants.Count < 4)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.DoubleElimNeedsFour"]);

            // Solo-only generator. Team double-elimination has its own generator
            // (GenerateTeamDoubleEliminationBracket); GenerateBracketForFormat routes teams there.
            // Reaching this is a routing bug, not a user error — 500 + ErrorLog is correct.
            if (tournament.IsTeamTournament)
                throw new Exception("Use GenerateTeamDoubleEliminationBracket for team tournaments.");

            // Non-power-of-two counts are padded up to the next power of two — the standard
            // bracket-seeding spread leaves the bye slots on the top-seed side so the byes
            // get auto-advanced in WB R1 and the LB cascade below collapses any LB match
            // that would otherwise have nothing to play.
            var bracketSlots = BuildEliminationSlots(participants, draw ?? BracketDraw.RandomDraw, this.LocalizationService);

            foreach (var participant in participants)
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(participant, this.UserContextReader);

            // Two stages: Winners + Losers. The Grand Final lives in the Winners Bracket stage
            // as a separate match flagged with MatchStage.GrandFinal so the structure endpoint
            // can return both rounds cleanly without a dedicated "GF stage".
            var wbStage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.DoubleEliminationWinnersBracket,
                Order = 1,
                Name = "Winners Bracket"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(wbStage, this.UserContextReader);

            var lbStage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.DoubleEliminationLosersBracket,
                Order = 2,
                Name = "Losers Bracket"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(lbStage, this.UserContextReader);

            var allMatches = GenerateDoubleEliminationMatches(
                tournamentId, wbStage.Id!.Value, lbStage.Id!.Value, bracketSlots);

            foreach (var match in allMatches)
                await this.AppUnitOfWork.MatchRepository.AddEntity(match, this.UserContextReader);

            await this.SaveAsync();
        }

        /// <summary>
        /// Team variant of <see cref="GenerateDoubleEliminationBracket"/>: same Winners/Losers
        /// bracket shape and Grand Final, but built on <see cref="TeamMatchEntity"/> with per-roster
        /// sub-matches created for every fixture that already has both teams.
        /// </summary>
        public async Task GenerateTeamDoubleEliminationBracket(Guid tournamentId, BracketDraw? draw = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);
            var participants = tournament!.TournamentParticipants?.ToList();

            if (participants == null || participants.Count < 4)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.DoubleElimNeedsFour"]);

            if (!tournament.TeamSize.HasValue)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamSizeRequired"]);

            int teamSize = tournament.TeamSize.Value;

            var bracketSlots = BuildEliminationSlots(participants, draw ?? BracketDraw.RandomDraw, this.LocalizationService);

            foreach (var participant in participants)
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(participant, this.UserContextReader);

            // Two stages mirror the solo layout: Winners + Losers. The Grand Final lives in the
            // Winners stage flagged IsGrandFinal so the structure endpoint can pull it out cleanly.
            var wbStage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.DoubleEliminationWinnersBracket,
                Order = 1,
                Name = "Winners Bracket"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(wbStage, this.UserContextReader);

            var lbStage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.DoubleEliminationLosersBracket,
                Order = 2,
                Name = "Losers Bracket"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(lbStage, this.UserContextReader);

            var allTeamMatches = GenerateTeamDoubleEliminationMatches(
                tournamentId, wbStage.Id!.Value, lbStage.Id!.Value, bracketSlots);

            foreach (var tm in allTeamMatches)
                await this.AppUnitOfWork.TeamMatchRepository.AddEntity(tm, this.UserContextReader);

            // Sub-matches for every fixture that already has both teams (single batched member
            // lookup avoids per-match N+1) — same pattern as GenerateTeamSingleEliminationBracket.
            var membersByParticipant = await BuildMembersByParticipantMap(participants);
            var rand = new Random();

            foreach (var tm in allTeamMatches)
            {
                if (!tm.HomeTeamParticipantId.HasValue || !tm.AwayTeamParticipantId.HasValue)
                    continue;
                if (tm.Status == TeamMatchStatus.Completed)
                    continue;

                var subs = BuildSubMatchesForTeamMatch(tm, teamSize, null, membersByParticipant, rand);
                foreach (var sm in subs)
                    await this.AppUnitOfWork.MatchRepository.AddEntity(sm, this.UserContextReader);
            }

            await this.SaveAsync();
        }

        /// <summary>
        /// Builds a double-elimination bracket: Winners Bracket (single-elim tree), Losers Bracket
        /// (with WB losers dropping in a round-by-round order that delays rematches), and a
        /// single-match Grand Final fed by the WB champion (home) and the LB champion (away).
        /// </summary>
        /// <remarks>
        /// LB shape for bracket size C = 2^k (k ≥ 2):
        ///   • LB Round 1 (major, takes WB R1 losers):           C/4 matches
        ///   • LB Round 2 (major, takes WB R2 losers + LB R1):   C/4 matches
        ///   • LB Round 3 (minor, LB R2 winners):                C/8 matches
        ///   • LB Round 4 (major, takes WB R3 losers + LB R3):   C/8 matches
        ///   • ... alternating minor/major down to a single LB Final fed by the WB Final loser.
        /// Total LB rounds = 2(k-1).
        ///
        /// Non-power-of-two participant counts pad up to bracket size 2^k with bye slots in
        /// WB R1. WB R1 byes auto-advance their lone participant to WB R2 (no loser produced),
        /// and any LB match that would otherwise have nothing to play (both upstream WB sources
        /// were byes) is collapsed: its single live upstream is re-routed to skip past it, so
        /// at runtime the bracket plays without spurious 1-player matches.
        /// </remarks>
        private List<MatchEntity> GenerateDoubleEliminationMatches(
            Guid tournamentId, Guid wbStageId, Guid lbStageId,
            List<TournamentParticipantEntity?> bracketSlots)
        {
            int bracketSize = bracketSlots.Count;
            int wbRounds = (int)Math.Log2(bracketSize);

            // -- Winners Bracket --
            var wbByRound = new Dictionary<int, List<MatchEntity>>();
            int matchesInRound = bracketSize / 2;

            var firstRoundWb = new List<MatchEntity>();
            for (int i = 0; i < matchesInRound; i++)
            {
                var m = CreateMatch(tournamentId, wbStageId, 1, GetMatchStage(bracketSize, 1), i);
                m.HomeParticipantId = bracketSlots[i * 2]?.Id;
                m.AwayParticipantId = bracketSlots[i * 2 + 1]?.Id;
                firstRoundWb.Add(m);
            }
            wbByRound[1] = firstRoundWb;

            var current = firstRoundWb;
            for (int r = 2; r <= wbRounds; r++)
            {
                matchesInRound /= 2;
                var next = new List<MatchEntity>();
                for (int i = 0; i < matchesInRound; i++)
                {
                    var m = CreateMatch(tournamentId, wbStageId, r, GetMatchStage(bracketSize, r), i);
                    current[i * 2].NextMatchId = m.Id;
                    current[i * 2 + 1].NextMatchId = m.Id;
                    next.Add(m);
                }
                wbByRound[r] = next;
                current = next;
            }

            // -- Losers Bracket --
            int lbRoundCount = 2 * (wbRounds - 1);
            var lbByRound = new Dictionary<int, List<MatchEntity>>();
            for (int l = 1; l <= lbRoundCount; l++)
            {
                int count = LosersBracketMatchCount(bracketSize, l);
                var list = new List<MatchEntity>();
                for (int i = 0; i < count; i++)
                {
                    var m = CreateMatch(tournamentId, lbStageId, l, MatchStage.LosersBracket, i);
                    m.IsUpperBracket = false;
                    list.Add(m);
                }
                lbByRound[l] = list;
            }

            // Wire LB → LB forward links.
            for (int l = 1; l < lbRoundCount; l++)
            {
                var currentLb = lbByRound[l];
                var nextLb = lbByRound[l + 1];

                if (nextLb.Count == currentLb.Count)
                {
                    // Same-count step: previous round is the minor consolidation feeding a
                    // major round (or LB R1 → LB R2 at the start). Winner takes home; the WB
                    // drop fills away later.
                    for (int i = 0; i < currentLb.Count; i++)
                    {
                        currentLb[i].NextMatchId = nextLb[i].Id;
                        currentLb[i].NextMatchHomeAwaySlot = 0;
                    }
                }
                else
                {
                    // Halving step: a major round feeds the next minor round — matches pair up
                    // in the standard bracket-pair convention.
                    for (int i = 0; i < currentLb.Count; i++)
                    {
                        currentLb[i].NextMatchId = nextLb[i / 2].Id;
                        currentLb[i].NextMatchHomeAwaySlot = i % 2;
                    }
                }
            }

            // Wire WB losers → LB. WB R1 losers pair into LB R1 in the natural order
            // (no rematch risk since they just played each other). Later WB rounds drop into
            // their LB round in an order that changes from round to round (LoserDropIndex), so
            // a player who beat you in the WB and loses the next WB round lands in the other
            // half of the LB from you.
            var wbR1 = wbByRound[1];
            var lbR1 = lbByRound[1];
            for (int i = 0; i < wbR1.Count; i++)
            {
                wbR1[i].NextMatchLoserBracketId = lbR1[i / 2].Id;
                wbR1[i].NextMatchLoserBracketHomeAwaySlot = i % 2;
            }

            for (int r = 2; r <= wbRounds; r++)
            {
                int targetLbRound = 2 * r - 2;
                var wbRound = wbByRound[r];
                var lbRound = lbByRound[targetLbRound];
                int count = lbRound.Count; // matches WB round count by construction

                for (int i = 0; i < count; i++)
                {
                    wbRound[i].NextMatchLoserBracketId = lbRound[LoserDropIndex(r, i, count)].Id;
                    wbRound[i].NextMatchLoserBracketHomeAwaySlot = 1; // away — LB winner already holds home
                }
            }

            // -- Grand Final --
            // Lives in the WB stage but flagged so the UI can pull it out and render separately.
            // WB champion → home, LB champion → away.
            var grandFinal = CreateMatch(tournamentId, wbStageId, wbRounds + 1, MatchStage.GrandFinal, 0);

            var wbFinal = wbByRound[wbRounds].Single();
            wbFinal.NextMatchId = grandFinal.Id;
            wbFinal.NextMatchHomeAwaySlot = 0;

            var lbFinal = lbByRound[lbRoundCount].Single();
            lbFinal.NextMatchId = grandFinal.Id;
            lbFinal.NextMatchHomeAwaySlot = 1;

            var allMatches = new List<MatchEntity>();
            foreach (var list in wbByRound.Values) allMatches.AddRange(list);
            foreach (var list in lbByRound.Values) allMatches.AddRange(list);
            allMatches.Add(grandFinal);

            // WB R1 byes: auto-advance the lone participant to WB R2 (no loser is produced —
            // the matching LB R1 slot stays empty and gets handled by the cascade below).
            // We scope the auto-advance to WB matches because the shared AutoAdvanceByes()
            // helper matches by RoundNumber and would otherwise mark every freshly-created
            // LB R1 match (also RoundNumber=1, both slots null) as Completed prematurely.
            var wbMatchesList = wbByRound.Values.SelectMany(x => x).Concat(new[] { grandFinal }).ToList();
            AutoAdvanceByes(wbMatchesList);

            // LB cascade: bypass any LB match whose upstream feeders won't both deliver a
            // participant. 0 live sources → mark it Completed (empty); 1 live source → re-route
            // that source's downstream pointer to skip this match. This keeps the runtime
            // advance logic free of bye-special-casing — every match that's still Pending after
            // generation is guaranteed to receive both participants once its feeders resolve.
            CollapseLbByeCascade(allMatches, lbByRound);

            return allMatches;
        }

        private static void CollapseLbByeCascade(
            List<MatchEntity> allMatches,
            Dictionary<int, List<MatchEntity>> lbByRound)
        {
            foreach (var lbRound in lbByRound.Keys.OrderBy(k => k))
            {
                foreach (var lbMatch in lbByRound[lbRound].OrderBy(m => m.MatchOrder))
                {
                    if (lbMatch.Status == MatchStatus.Completed) continue;

                    var liveSources = new List<(MatchEntity Src, bool WinnerEdge)>();
                    foreach (var s in allMatches)
                    {
                        if (s.NextMatchId == lbMatch.Id && SourceProducesWinner(s))
                            liveSources.Add((s, true));
                        if (s.NextMatchLoserBracketId == lbMatch.Id && SourceProducesLoser(s))
                            liveSources.Add((s, false));
                    }

                    if (liveSources.Count >= 2)
                        continue;

                    if (liveSources.Count == 0)
                    {
                        // Both upstream feeders are dead — nothing to play, never will play.
                        lbMatch.Status = MatchStatus.Completed;
                        continue;
                    }

                    // Exactly one live source — re-route it past lbMatch so the participant
                    // lands directly in lbMatch's downstream slot, preserving the bracket shape
                    // for everything beyond this point.
                    var (src, winnerEdge) = liveSources[0];
                    if (winnerEdge)
                    {
                        src.NextMatchId = lbMatch.NextMatchId;
                        src.NextMatchHomeAwaySlot = lbMatch.NextMatchHomeAwaySlot;
                    }
                    else
                    {
                        src.NextMatchLoserBracketId = lbMatch.NextMatchId;
                        src.NextMatchLoserBracketHomeAwaySlot = lbMatch.NextMatchHomeAwaySlot;
                    }
                    lbMatch.Status = MatchStatus.Completed;
                }
            }
        }

        // A "live" winner source is any match that will eventually have a winner — either a
        // bye that already has one (Status=Completed with WinnerParticipantId) or a Pending
        // match (which by construction will be played and yield a winner).
        private static bool SourceProducesWinner(MatchEntity src) =>
            src.Status != MatchStatus.Completed || src.WinnerParticipantId.HasValue;

        // A "live" loser source is any Pending match (Completed ones are either byes — which
        // don't produce a loser — or already-collapsed LB matches, which produce nothing).
        // WB R(≥2) matches are always Pending at generation time and always end up with two
        // participants once R(r-1) winners advance, so they're guaranteed loser producers.
        private static bool SourceProducesLoser(MatchEntity src) =>
            src.Status != MatchStatus.Completed;

        // Match count for LB round l with bracket size C: pairs of rounds share a count.
        //   l=1,2 → C/4 ; l=3,4 → C/8 ; l=5,6 → C/16 ; …
        private static int LosersBracketMatchCount(int bracketSize, int lbRound)
        {
            int exponent = ((lbRound - 1) / 2) + 2;
            return Math.Max(1, bracketSize >> exponent);
        }

        /// <summary>
        /// Which match of its LB round (2r−2) the loser of WB round <paramref name="wbRound"/> (r ≥ 2),
        /// match <paramref name="index"/>, drops into — <paramref name="count"/> matches on each side.
        /// </summary>
        /// <remarks>
        /// The order cycles through four patterns, round by round: reverse, reverse within each half,
        /// swap the halves, natural. That is the drop order Battlefy uses — read off a live 64-player
        /// bracket: WB R2 reversed, WB R3 reversed within halves, WB R4 halves swapped, WB R5 natural.
        ///
        /// What it buys: which half of the LB a drop lands in flips from one WB round to the next.
        /// So a player who beat you in WB round r and loses WB round r+1 lands in the other half of
        /// the LB from you, and the two of you can meet again at the LB semifinal at the earliest.
        /// Reversing every round (the old order) undid itself across the LB's halving rounds and
        /// sent that player straight back to your path: a guaranteed rematch in LB round 2r.
        /// Rounds further apart can't all be kept on opposite halves (there are only two), so the
        /// cycle also alternates the order inside the halves to push those meetings late too.
        /// </remarks>
        internal static int LoserDropIndex(int wbRound, int index, int count)
        {
            if (count <= 1) return 0;

            int half = count / 2;
            return ((wbRound - 2) % 4) switch
            {
                0 => count - 1 - index,                                       // reverse
                1 => index < half ? half - 1 - index : half + (count - 1 - index), // reverse within halves
                2 => (index + half) % count,                                  // swap halves
                _ => index,                                                   // natural
            };
        }

        /// <summary>
        /// Team variant of <see cref="GenerateDoubleEliminationMatches"/> — identical bracket shape
        /// and routing, expressed with <see cref="TeamMatchEntity"/> links (NextTeamMatch* + slot
        /// overrides) and the IsUpperBracket / IsGrandFinal flags. See that method's remarks for the
        /// LB round structure and the bye-collapse rationale.
        /// </summary>
        private List<TeamMatchEntity> GenerateTeamDoubleEliminationMatches(
            Guid tournamentId, Guid wbStageId, Guid lbStageId,
            List<TournamentParticipantEntity?> bracketSlots)
        {
            int bracketSize = bracketSlots.Count;
            int wbRounds = (int)Math.Log2(bracketSize);

            TeamMatchEntity NewTeamMatch(Guid stageId, int round, int order, bool isUpper) => new()
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                TournamentStageId = stageId,
                RoundNumber = round,
                MatchOrder = order,
                Status = TeamMatchStatus.Pending,
                IsUpperBracket = isUpper
            };

            // -- Winners Bracket --
            var wbByRound = new Dictionary<int, List<TeamMatchEntity>>();
            int matchesInRound = bracketSize / 2;

            var firstRoundWb = new List<TeamMatchEntity>();
            for (int i = 0; i < matchesInRound; i++)
            {
                var m = NewTeamMatch(wbStageId, 1, i, true);
                m.HomeTeamParticipantId = bracketSlots[i * 2]?.Id;
                m.AwayTeamParticipantId = bracketSlots[i * 2 + 1]?.Id;
                firstRoundWb.Add(m);
            }
            wbByRound[1] = firstRoundWb;

            var current = firstRoundWb;
            for (int r = 2; r <= wbRounds; r++)
            {
                matchesInRound /= 2;
                var next = new List<TeamMatchEntity>();
                for (int i = 0; i < matchesInRound; i++)
                {
                    var m = NewTeamMatch(wbStageId, r, i, true);
                    current[i * 2].NextTeamMatchId = m.Id;
                    current[i * 2 + 1].NextTeamMatchId = m.Id;
                    next.Add(m);
                }
                wbByRound[r] = next;
                current = next;
            }

            // -- Losers Bracket --
            int lbRoundCount = 2 * (wbRounds - 1);
            var lbByRound = new Dictionary<int, List<TeamMatchEntity>>();
            for (int l = 1; l <= lbRoundCount; l++)
            {
                int count = LosersBracketMatchCount(bracketSize, l);
                var list = new List<TeamMatchEntity>();
                for (int i = 0; i < count; i++)
                    list.Add(NewTeamMatch(lbStageId, l, i, false));
                lbByRound[l] = list;
            }

            // Wire LB → LB forward links (same-count step: minor → major, winner takes home; the
            // WB drop fills away later. Halving step: major → minor, standard bracket-pair).
            for (int l = 1; l < lbRoundCount; l++)
            {
                var currentLb = lbByRound[l];
                var nextLb = lbByRound[l + 1];

                if (nextLb.Count == currentLb.Count)
                {
                    for (int i = 0; i < currentLb.Count; i++)
                    {
                        currentLb[i].NextTeamMatchId = nextLb[i].Id;
                        currentLb[i].NextTeamMatchHomeAwaySlot = 0;
                    }
                }
                else
                {
                    for (int i = 0; i < currentLb.Count; i++)
                    {
                        currentLb[i].NextTeamMatchId = nextLb[i / 2].Id;
                        currentLb[i].NextTeamMatchHomeAwaySlot = i % 2;
                    }
                }
            }

            // Wire WB losers → LB. WB R1 losers pair naturally into LB R1; later WB rounds drop
            // into the away slot (LB winner already holds home) in the order LoserDropIndex gives.
            var wbR1 = wbByRound[1];
            var lbR1 = lbByRound[1];
            for (int i = 0; i < wbR1.Count; i++)
            {
                wbR1[i].NextTeamMatchLoserBracketId = lbR1[i / 2].Id;
                wbR1[i].NextTeamMatchLoserBracketHomeAwaySlot = i % 2;
            }

            for (int r = 2; r <= wbRounds; r++)
            {
                int targetLbRound = 2 * r - 2;
                var wbRound = wbByRound[r];
                var lbRound = lbByRound[targetLbRound];
                int count = lbRound.Count; // matches WB round count by construction

                for (int i = 0; i < count; i++)
                {
                    wbRound[i].NextTeamMatchLoserBracketId = lbRound[LoserDropIndex(r, i, count)].Id;
                    wbRound[i].NextTeamMatchLoserBracketHomeAwaySlot = 1; // away — LB winner holds home
                }
            }

            // -- Grand Final -- lives in the WB stage, flagged so the UI renders it separately.
            var grandFinal = NewTeamMatch(wbStageId, wbRounds + 1, 0, true);
            grandFinal.IsGrandFinal = true;

            var wbFinal = wbByRound[wbRounds].Single();
            wbFinal.NextTeamMatchId = grandFinal.Id;
            wbFinal.NextTeamMatchHomeAwaySlot = 0;

            var lbFinal = lbByRound[lbRoundCount].Single();
            lbFinal.NextTeamMatchId = grandFinal.Id;
            lbFinal.NextTeamMatchHomeAwaySlot = 1;

            var allMatches = new List<TeamMatchEntity>();
            foreach (var list in wbByRound.Values) allMatches.AddRange(list);
            foreach (var list in lbByRound.Values) allMatches.AddRange(list);
            allMatches.Add(grandFinal);

            // WB R1 byes: auto-advance the lone team to WB R2. Scope to WB matches so the shared
            // AutoAdvanceTeamByes (matches by RoundNumber==1) doesn't mark fresh LB R1 as Completed.
            var wbMatchesList = wbByRound.Values.SelectMany(x => x).Concat(new[] { grandFinal }).ToList();
            AutoAdvanceTeamByes(wbMatchesList);

            // LB cascade: bypass any LB match whose upstream feeders won't both deliver a team.
            CollapseLbTeamByeCascade(allMatches, lbByRound);

            return allMatches;
        }

        // Team mirror of CollapseLbByeCascade: 0 live sources → mark Completed (empty); 1 live
        // source → re-route its downstream pointer to skip this match, preserving bracket shape.
        private static void CollapseLbTeamByeCascade(
            List<TeamMatchEntity> allMatches,
            Dictionary<int, List<TeamMatchEntity>> lbByRound)
        {
            foreach (var lbRound in lbByRound.Keys.OrderBy(k => k))
            {
                foreach (var lbMatch in lbByRound[lbRound].OrderBy(m => m.MatchOrder))
                {
                    if (lbMatch.Status == TeamMatchStatus.Completed) continue;

                    var liveSources = new List<(TeamMatchEntity Src, bool WinnerEdge)>();
                    foreach (var s in allMatches)
                    {
                        if (s.NextTeamMatchId == lbMatch.Id && TeamSourceProducesWinner(s))
                            liveSources.Add((s, true));
                        if (s.NextTeamMatchLoserBracketId == lbMatch.Id && TeamSourceProducesLoser(s))
                            liveSources.Add((s, false));
                    }

                    if (liveSources.Count >= 2)
                        continue;

                    if (liveSources.Count == 0)
                    {
                        lbMatch.Status = TeamMatchStatus.Completed;
                        continue;
                    }

                    var (src, winnerEdge) = liveSources[0];
                    if (winnerEdge)
                    {
                        src.NextTeamMatchId = lbMatch.NextTeamMatchId;
                        src.NextTeamMatchHomeAwaySlot = lbMatch.NextTeamMatchHomeAwaySlot;
                    }
                    else
                    {
                        src.NextTeamMatchLoserBracketId = lbMatch.NextTeamMatchId;
                        src.NextTeamMatchLoserBracketHomeAwaySlot = lbMatch.NextTeamMatchHomeAwaySlot;
                    }
                    lbMatch.Status = TeamMatchStatus.Completed;
                }
            }
        }

        private static bool TeamSourceProducesWinner(TeamMatchEntity src) =>
            src.Status != TeamMatchStatus.Completed || src.WinnerTeamParticipantId.HasValue;

        private static bool TeamSourceProducesLoser(TeamMatchEntity src) =>
            src.Status != TeamMatchStatus.Completed;

        /// <summary>
        /// Swiss format: everyone plays every round against an opponent on a similar score,
        /// nobody is eliminated. Rounds are paired lazily — each next round is generated by
        /// <see cref="CheckAndAdvanceSwissStage"/> only once the current one fully completes,
        /// because its matchups depend on the standings. Odd participant counts give one player
        /// per round a bye (a pre-completed free win, stored as a match with no away side).
        /// </summary>
        public async Task GenerateSwissTournament(Guid tournamentId, TimeSpan? roundDuration = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);

            var participants = tournament!.TournamentParticipants?.ToList();
            if (participants == null || participants.Count < 2)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotEnoughParticipantsShort"]);

            // Optional post-Swiss knockout: validate against the real participant count now,
            // at generation time (mirrors how GroupStageWithKnockout validates its config).
            var (knockoutSize, directBerths) = GetSwissKnockoutConfig(tournament);
            if (knockoutSize.HasValue)
            {
                int n = participants.Count;
                int size = knockoutSize.Value;
                int direct = directBerths!.Value;

                if (size < 2 || !IsPowerOfTwo(size))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.QualifiersPowerOfTwo"]);
                if (size > n)
                    throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.QualifiersExceedParticipants"], size, n));
                if (direct < 0 || direct > size)
                    throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.DirectQualifiersRange"], size));
                if (direct < size && direct + 2 * (size - direct) > n)
                    throw new BusinessRuleException(string.Format(
                        this.LocalizationService["BusinessRule.NotEnoughForPlayIn"],
                        direct, 2 * (size - direct), direct + 2 * (size - direct), n));
            }

            var stage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.Swiss,
                Order = 1,
                Name = "Swiss Rounds"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(stage, this.UserContextReader);

            // Pre-create the post-Swiss stages (empty, filled when the Swiss rounds finish) so
            // the client shows the full tournament shape from day one — same pattern as the
            // knockout stage in GenerateGroupStageWithKnockout.
            if (knockoutSize.HasValue)
            {
                int nextOrder = 2;
                if (directBerths!.Value < knockoutSize.Value)
                {
                    await this.AppUnitOfWork.TournamentStageRepository.AddEntity(new TournamentStageEntity
                    {
                        Id = Guid.NewGuid(),
                        TournamentId = tournamentId,
                        Type = StageType.PlayIn,
                        Order = nextOrder++,
                        Name = "Play-In",
                        QualifiedPlayersCount = knockoutSize.Value - directBerths.Value
                    }, this.UserContextReader);
                }

                // Single-elim by default, or Winners+Losers bracket stages for double-elimination
                // (solo only — Swiss is always solo — and only with >= 4 qualifiers).
                bool useDoubleKnockout = UseDoubleEliminationKnockout(tournament) && knockoutSize.Value >= 4;
                await AddKnockoutStages(tournamentId, useDoubleKnockout, firstOrder: nextOrder, qualifiedPlayersCount: knockoutSize.Value);
            }

            // Single group so the league-style standings/resync machinery applies as-is.
            var group = new TournamentGroupEntity
            {
                Id = Guid.NewGuid(),
                TournamentStageId = stage.Id,
                Name = "Standings"
            };
            await this.AppUnitOfWork.TournamentGroupRepository.AddEntity(group, this.UserContextReader);

            // Random order doubles as the round-1 pairing order and as the last-resort
            // standings tiebreaker (Seed) for later rounds.
            var shuffled = participants.OrderBy(_ => Guid.NewGuid()).ToList();
            for (int i = 0; i < shuffled.Count; i++)
            {
                var p = shuffled[i];
                p.Seed = i + 1;
                p.TournamentGroupId = group.Id;
                p.Points = 0; p.Wins = 0; p.Draws = 0; p.Losses = 0; p.GoalsFor = 0; p.GoalsAgainst = 0;
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(p, this.UserContextReader);
            }

            var (matches, byeParticipant) = BuildSwissRoundMatches(
                tournamentId,
                stage.Id!.Value,
                group.Id,
                roundNumber: 1,
                orderedParticipants: shuffled,
                playedPairs: new HashSet<(Guid, Guid)>(),
                byeCounts: new Dictionary<Guid, int>(),
                roundDuration);

            foreach (var m in matches)
                await this.AppUnitOfWork.MatchRepository.AddEntity(m, this.UserContextReader);

            // Persist the eager bye credit explicitly — same pattern as CheckAndAdvanceSwissStage.
            // The participant is already EF-tracked here, but the explicit call documents intent
            // and keeps the two round-paths symmetric.
            if (byeParticipant != null)
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(byeParticipant, this.UserContextReader);

            await this.SaveAsync();
        }

        /// <summary>
        /// Builds the matches for one Swiss round from a standings-ordered pool: best-vs-next
        /// pairing that avoids rematches (backtracking), with plain adjacent pairing as the
        /// fallback when the played-graph admits no rematch-free matching. With an odd pool the
        /// lowest-ranked player among those with the fewest byes sits out and banks a free win
        /// (3 points, no goals) — applied to the participant entity immediately so standings are
        /// fresh, and re-derivable from the bye match row by the stats resync.
        /// </summary>
        private (List<MatchEntity> Matches, TournamentParticipantEntity? ByeParticipant) BuildSwissRoundMatches(
            Guid tournamentId,
            Guid stageId,
            Guid? groupId,
            int roundNumber,
            List<TournamentParticipantEntity> orderedParticipants,
            HashSet<(Guid, Guid)> playedPairs,
            Dictionary<Guid, int> byeCounts,
            TimeSpan? roundDuration)
        {
            var pool = new List<TournamentParticipantEntity>(orderedParticipants);

            TournamentParticipantEntity? byeParticipant = null;
            if (pool.Count % 2 != 0)
            {
                int fewestByes = pool.Min(p => byeCounts.GetValueOrDefault(p.Id!.Value));
                byeParticipant = Enumerable.Reverse(pool)
                    .First(p => byeCounts.GetValueOrDefault(p.Id!.Value) == fewestByes);
                pool.Remove(byeParticipant);
            }

            var pairs = PairSwissPlayers(pool, playedPairs);

            DateTime openAt = DateTime.UtcNow;
            DateTime? deadline = roundDuration.HasValue ? openAt + roundDuration.Value : null;

            var matches = new List<MatchEntity>();
            int order = 0;
            foreach (var (home, away) in pairs)
            {
                var m = CreateMatch(tournamentId, stageId, roundNumber, MatchStage.GroupStage, order++);
                m.TournamentGroupId = groupId;
                m.HomeParticipantId = home.Id;
                m.AwayParticipantId = away.Id;
                m.RoundOpenAt = openAt;
                m.RoundDeadline = deadline;
                matches.Add(m);
            }

            if (byeParticipant != null)
            {
                var bye = CreateMatch(tournamentId, stageId, roundNumber, MatchStage.GroupStage, order);
                bye.TournamentGroupId = groupId;
                bye.HomeParticipantId = byeParticipant.Id;
                bye.WinnerParticipantId = byeParticipant.Id;
                bye.Status = MatchStatus.Completed;
                bye.RoundOpenAt = openAt;
                bye.RoundDeadline = deadline;
                matches.Add(bye);

                // Mirror of the bye branch in ApplyMatchStats — keep the two in sync.
                byeParticipant.Wins++;
                byeParticipant.Points += 3;
            }

            return (matches, byeParticipant);
        }

        private static List<(TournamentParticipantEntity Home, TournamentParticipantEntity Away)> PairSwissPlayers(
            List<TournamentParticipantEntity> orderedPool,
            HashSet<(Guid, Guid)> playedPairs)
        {
            var result = new List<(TournamentParticipantEntity, TournamentParticipantEntity)>();
            int probeBudget = 200_000;
            if (TryPairAvoidingRematches(orderedPool, playedPairs, result, ref probeBudget))
                return result;

            // No rematch-free perfect matching (dense played-graph in late rounds, or the
            // probe budget ran out) — fall back to adjacent pairing and accept rematches.
            result.Clear();
            for (int i = 0; i + 1 < orderedPool.Count; i += 2)
                result.Add((orderedPool[i], orderedPool[i + 1]));
            return result;
        }

        // Depth-first search over pairings: the top remaining player tries opponents in
        // standings order, recursing on the rest. The probe budget bounds worst-case time;
        // exhausting it reports failure and lets the caller fall back.
        private static bool TryPairAvoidingRematches(
            List<TournamentParticipantEntity> pool,
            HashSet<(Guid, Guid)> playedPairs,
            List<(TournamentParticipantEntity, TournamentParticipantEntity)> result,
            ref int probeBudget)
        {
            if (pool.Count == 0) return true;
            if (--probeBudget <= 0) return false;

            var first = pool[0];
            for (int i = 1; i < pool.Count; i++)
            {
                var candidate = pool[i];
                if (HasPlayed(playedPairs, first.Id!.Value, candidate.Id!.Value)) continue;

                var rest = new List<TournamentParticipantEntity>(pool);
                rest.RemoveAt(i);
                rest.RemoveAt(0);

                result.Add((first, candidate));
                if (TryPairAvoidingRematches(rest, playedPairs, result, ref probeBudget)) return true;
                result.RemoveAt(result.Count - 1);
            }

            return false;
        }

        private static bool HasPlayed(HashSet<(Guid, Guid)> playedPairs, Guid a, Guid b)
            => playedPairs.Contains((a, b)) || playedPairs.Contains((b, a));

        // Normalised knockout config: (null, null) = pure Swiss; otherwise bracket size N plus
        // direct berths D, where D == N means every slot is a direct berth (no play-in).
        private static (int? KnockoutSize, int? DirectBerths) GetSwissKnockoutConfig(TournamentEntity tournament)
        {
            if (!tournament.SwissKnockoutQualifiers.HasValue || tournament.SwissKnockoutQualifiers.Value <= 0)
                return (null, null);

            int size = tournament.SwissKnockoutQualifiers.Value;
            int direct = tournament.SwissDirectQualifiers ?? size;
            return (size, Math.Min(direct, size));
        }

        // The post-group / post-swiss knockout phase runs as double-elimination when the organizer
        // opted in. Callers additionally require a bracket of >= 4 so a real losers bracket exists.
        // (Team Swiss is unsupported, so for teams this only ever applies to the group-stage path.)
        private static bool UseDoubleEliminationKnockout(TournamentEntity tournament)
            => tournament.KnockoutEliminationType == KnockoutEliminationType.Double;

        // Creates the knockout-phase stage(s) up-front (matches are filled in once the feeding
        // stage finishes). Double-elimination needs two stages — Winners + Losers brackets — laid
        // out at consecutive orders; single-elimination is one stage. The created stage type is
        // the single source of truth the population code later reads to pick the bracket shape.
        private async Task AddKnockoutStages(Guid tournamentId, bool useDouble, int firstOrder, int qualifiedPlayersCount)
        {
            if (useDouble)
            {
                await this.AppUnitOfWork.TournamentStageRepository.AddEntity(new TournamentStageEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentId = tournamentId,
                    Type = StageType.DoubleEliminationWinnersBracket,
                    Order = firstOrder,
                    Name = "Winners Bracket",
                    QualifiedPlayersCount = qualifiedPlayersCount
                }, this.UserContextReader);

                await this.AppUnitOfWork.TournamentStageRepository.AddEntity(new TournamentStageEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentId = tournamentId,
                    Type = StageType.DoubleEliminationLosersBracket,
                    Order = firstOrder + 1,
                    Name = "Losers Bracket"
                }, this.UserContextReader);
            }
            else
            {
                await this.AppUnitOfWork.TournamentStageRepository.AddEntity(new TournamentStageEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentId = tournamentId,
                    Type = StageType.SingleEliminationBracket,
                    Order = firstOrder,
                    Name = "Knockout Stage",
                    QualifiedPlayersCount = qualifiedPlayersCount
                }, this.UserContextReader);
            }
        }

        // Effective Swiss round count: organizer override (clamped) or ceil(log2(n)) — the
        // smallest count that can isolate a single perfect-score winner.
        private static int GetSwissTotalRounds(int participantCount, int? configuredRounds)
        {
            if (participantCount < 2) return 0;

            // With rematch avoidance the schedule cannot exceed a full round robin:
            // n-1 rounds for even n, n for odd n (one bye per round).
            int maxRounds = participantCount % 2 == 0 ? participantCount - 1 : participantCount;

            int rounds = configuredRounds ?? (int)Math.Ceiling(Math.Log2(participantCount));
            return Math.Clamp(rounds, 1, maxRounds);
        }

        public async Task GenerateTeamSingleEliminationBracket(Guid tournamentId, BracketDraw? draw = null)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);
            var participants = tournament!.TournamentParticipants?.ToList();

            if (participants == null || participants.Count < 2)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotEnoughTeamParticipants"]);

            if (!tournament.TeamSize.HasValue)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamSizeRequired"]);

            int teamSize = tournament.TeamSize.Value;

            var bracketSlots = BuildEliminationSlots(participants, draw ?? BracketDraw.RandomDraw, this.LocalizationService);

            foreach (var participant in participants)
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(participant, this.UserContextReader);

            var stage = new TournamentStageEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                Type = StageType.SingleEliminationBracket,
                Order = 1,
                Name = "Main Bracket"
            };
            await this.AppUnitOfWork.TournamentStageRepository.AddEntity(stage, this.UserContextReader);

            // Generate TeamMatchEntity bracket tree
            int playerCount = bracketSlots.Count;
            int totalRounds = (int)Math.Log2(playerCount);
            var allTeamMatches = new List<TeamMatchEntity>();
            var currentRoundTeamMatches = new List<TeamMatchEntity>();
            int matchesInRound = playerCount / 2;

            for (int i = 0; i < matchesInRound; i++)
            {
                var tm = new TeamMatchEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentId = tournamentId,
                    TournamentStageId = stage.Id,
                    HomeTeamParticipantId = bracketSlots[i * 2]?.Id,
                    AwayTeamParticipantId = bracketSlots[i * 2 + 1]?.Id,
                    RoundNumber = 1,
                    MatchOrder = i,
                    Status = TeamMatchStatus.Pending
                };
                currentRoundTeamMatches.Add(tm);
                allTeamMatches.Add(tm);
            }

            for (int round = 2; round <= totalRounds; round++)
            {
                matchesInRound /= 2;
                var nextRoundTeamMatches = new List<TeamMatchEntity>();
                for (int i = 0; i < matchesInRound; i++)
                {
                    var tm = new TeamMatchEntity
                    {
                        Id = Guid.NewGuid(),
                        TournamentId = tournamentId,
                        TournamentStageId = stage.Id,
                        RoundNumber = round,
                        MatchOrder = i,
                        Status = TeamMatchStatus.Pending
                    };
                    currentRoundTeamMatches[i * 2].NextTeamMatchId = tm.Id;
                    currentRoundTeamMatches[i * 2 + 1].NextTeamMatchId = tm.Id;
                    nextRoundTeamMatches.Add(tm);
                    allTeamMatches.Add(tm);
                }
                currentRoundTeamMatches = nextRoundTeamMatches;
            }

            // Auto-advance byes for TeamMatches
            AutoAdvanceTeamByes(allTeamMatches);

            if (tournament.HasThirdPlaceMatch)
                BuildThirdPlaceTeamMatchIfApplicable(allTeamMatches, totalRounds, participants.Count, tournamentId, stage.Id);

            // Save all TeamMatchEntities
            foreach (var tm in allTeamMatches)
            {
                await this.AppUnitOfWork.TeamMatchRepository.AddEntity(tm, this.UserContextReader);
            }

            // Create sub-matches with a single batched member lookup (avoids per-match N+1)
            var membersByParticipant = await BuildMembersByParticipantMap(participants);
            var rand = new Random();

            foreach (var tm in allTeamMatches)
            {
                if (!tm.HomeTeamParticipantId.HasValue || !tm.AwayTeamParticipantId.HasValue)
                    continue;
                if (tm.Status == TeamMatchStatus.Completed)
                    continue;

                var subs = BuildSubMatchesForTeamMatch(tm, teamSize, null, membersByParticipant, rand);
                foreach (var sm in subs)
                    await this.AppUnitOfWork.MatchRepository.AddEntity(sm, this.UserContextReader);
            }

            await this.SaveAsync();
        }

        private static void AutoAdvanceTeamByes(List<TeamMatchEntity> allTeamMatches)
        {
            var matchesById = allTeamMatches
                .Where(m => m.Id.HasValue)
                .ToDictionary(m => m.Id!.Value, m => m);

            var firstRound = allTeamMatches
                .Where(m => (m.RoundNumber ?? 1) == 1)
                .OrderBy(m => m.MatchOrder)
                .ToList();

            foreach (var tm in firstRound)
            {
                bool hasHome = tm.HomeTeamParticipantId.HasValue;
                bool hasAway = tm.AwayTeamParticipantId.HasValue;

                if (hasHome == hasAway)
                {
                    if (!hasHome) tm.Status = TeamMatchStatus.Completed;
                    continue;
                }

                var winnerId = tm.HomeTeamParticipantId ?? tm.AwayTeamParticipantId;
                tm.WinnerTeamParticipantId = winnerId;
                tm.Status = TeamMatchStatus.Completed;

                if (winnerId.HasValue && tm.NextTeamMatchId.HasValue && matchesById.TryGetValue(tm.NextTeamMatchId.Value, out var nextTm))
                {
                    bool isHomeSlot = (tm.MatchOrder % 2) == 0;
                    if (isHomeSlot) nextTm.HomeTeamParticipantId = winnerId;
                    else nextTm.AwayTeamParticipantId = winnerId;
                }
            }
        }

        #endregion 2. Generators

        #region 3. Result Processing & Updates

        /// <summary>
        /// v1 result path: one score line for one game. Unchanged for every tournament that runs at
        /// the default Best-of 1, which is all of them until an organizer opts into a series.
        /// A series match is refused here rather than half-reported — see the guard in the core.
        /// </summary>
        public Task UpdateMatchResult(MatchResultDto request)
            => UpdateMatchResultCore(request, submittedGames: null);

        /// <summary>
        /// v2 result path: the whole series, game by game. The headline score, the goal totals and
        /// the winner are all re-derived here from <paramref name="request"/>.Games — the client's
        /// local clinch calculation is only there to keep the entry form responsive, never trusted.
        /// </summary>
        public Task UpdateMatchSeriesResult(MatchSeriesResultDto request)
            => UpdateMatchResultCore(
                new MatchResultDto
                {
                    MatchId = request.MatchId,
                    TournamentId = request.TournamentId,
                    Cascade = request.Cascade,
                    AsOrganizer = request.AsOrganizer
                },
                request.Games ?? new List<SeriesGame>());

        // Hold the tournament lock across validation and commit. A failed multi-step
        // correction must roll back all earlier saves, including downstream reopens.
        private async Task WithAdvancementLockAsync(Guid tournamentId, Func<Task> write, bool transactional = true)
        {
            var tournaments = this.AppUnitOfWork.TournamentRepository;
            await tournaments.AcquireAdvancementLock(tournamentId);
            try
            {
                if (transactional)
                    await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
                    {
                        await write();
                        return true;
                    });
                else
                    await write();
            }
            finally
            {
                await tournaments.ReleaseAdvancementLock(tournamentId);
            }
        }

        // Check before a cascade can reopen downstream matches or undo standings.
        private async Task<TournamentApprovalContext> GetWritableResultContext(Guid tournamentId)
        {
            var settings = await this.AppUnitOfWork.TournamentRepository.GetApprovalContext(tournamentId)
                ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNotFound"]);
            if (!settings.CanModifyResults)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNoLongerRunning"]);
            return settings;
        }

        private async Task UpdateMatchResultCore(MatchResultDto request, List<SeriesGame>? submittedGames)
        {
            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(request.MatchId);

            if (match == null) throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
            if (match.TournamentId != request.TournamentId) throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchWrongTournament"]);
            if (match.RoundOpenAt.HasValue && match.RoundOpenAt.Value > DateTime.UtcNow)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RoundNotOpen"]);

            // A solo match without both sides can't take a result — covers Swiss byes
            // (pre-completed free wins) and TBD elimination slots still awaiting feeders.
            // Team sub-matches always carry both participant ids, so they pass through.
            if (!match.TeamMatchId.HasValue && (!match.HomeParticipantId.HasValue || !match.AwayParticipantId.HasValue))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasNoOpponent"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();

            var approvalCtx = await GetWritableResultContext(match.TournamentId);
            bool isPrivileged = await this.tournamentAuth.CanManageTournamentAsync(match.TournamentId, currentUser);

            // Ready check only owns the match once its window has opened. Before that, a result is
            // evidence that the pair played earlier than the scheduled kick-off, so it must not be
            // rejected merely because neither side could check in yet. Organizers are the manual
            // escape hatch throughout.
            bool checkInWindowOpen = approvalCtx.RequireMatchCheckIn
                && !isPrivileged
                && match.Status == MatchStatus.Scheduled
                && match.ScheduledStartTime.HasValue
                && DateTime.UtcNow >= MatchCheckInRules.OpensAt(match.ScheduledStartTime.Value)
                && match.CheckInResolvedOn == null;

            // A direct report decides the match on one player's word, so both sides must be in.
            if (checkInWindowOpen
                && !approvalCtx.RequireResultApproval
                && (match.HomeCheckedInOn == null || match.AwayCheckedInOn == null))
            {
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.CheckInRequiredToReport"]);
            }

            // An approval-mode report is only a proposal — the opponent still has to confirm it, so the
            // opponent need not be in yet. The proposer must be: a proposal closes the ready check, and a
            // player who never turned up could otherwise file any score before the deadline, dodge the
            // forfeit that was coming, and leave the rejected fixture for the organizer to untangle.
            if (checkInWindowOpen
                && approvalCtx.RequireResultApproval
                && IsMatchParticipant(match, currentUser.UserId)
                && !HasCallerSideCheckedIn(match, currentUser.UserId))
            {
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.CheckInRequiredToPropose"]);
            }

            // Result verification: a participant's report — a direct result or a proposal alike — is only
            // taken once that participant holds a verified record of every game they report (biometric
            // proof from a registered phone plus that game's recording; see MatchVerificationService).
            // Games already on the recorded result, unchanged, stand on the proofs they came with — a
            // tiebreak report repeats the level series before it. Organizers stay outside it, as with the
            // ready check: they are the escape hatch when a phone cannot verify at all. One who plays the
            // match is outside it only when entering it from the bracket as the organizer; from the match
            // sheet they report as the player they are.
            bool reportsOwnMatch = IsMatchParticipant(match, currentUser.UserId);
            bool asOrganizer = isPrivileged && (!reportsOwnMatch || request.AsOrganizer);
            if (approvalCtx.RequireResultVerification && !asOrganizer)
            {
                // Only a participant can ever start a verification, so with the setting on nobody else
                // can reach the report below — refused here with the reason that actually applies.
                if (!reportsOwnMatch)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotAMatchParticipant"]);

                var gamesToProve = submittedGames == null
                    ? new List<(int Series, int Game)> { (1, 1) }
                    : VerificationGames.ToProve(submittedGames, match.Games);

                if (!await this.AppUnitOfWork.MatchResultVerificationRepository.HasVerifiedGames(match.Id!.Value, currentUser.UserId, gamesToProve))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.VerificationRequiredToReport"]);
            }

            // Resolve the series format in force for this match and read the submission through it.
            // Everything downstream works off `series` instead of the raw request scores, so the v1
            // and v2 paths converge here and only differ in what they were allowed to send.
            var series = ResolveSubmittedSeries(match, approvalCtx, request, submittedGames, this.LocalizationService);

            // When the tournament requires result approval and the caller is a participant
            // (not a tournament manager — platform admin, hub owner, or hub admin),
            // persist a proposal instead of completing the match.
            if (approvalCtx.RequireResultApproval && !isPrivileged)
            {
                if (!IsMatchParticipant(match, currentUser.UserId))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotAMatchParticipant"]);

                // Once a result is confirmed in approval mode, only an admin / hub owner can change it.
                // Otherwise the approval gate could be bypassed via the edit path.
                if (match.Status == MatchStatus.Completed)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.ResultFinalAmend"]);

                await SaveProposal(match, series, currentUser, approvalCtx.RequireMatchCheckIn);
                return;
            }

            await CommitResultAsync(match, series, request.Cascade, isPrivileged);
        }

        // Read the onward fixtures only after the lock. A correction can save several rounds
        // before the replacement score is applied, so roll them all back on any later failure.
        private async Task CommitResultAsync(MatchEntity match, SubmittedSeries series, bool cascade = false, bool isPrivileged = false)
        {
            bool correcting = match.Status == MatchStatus.Completed || (match.TeamMatchId.HasValue && match.Status == MatchStatus.NoShow);
            bool hadProposal = match.ProposedByUserId.HasValue;
            bool parked = IsPendingSoloTieBreak(match, series);
            bool inPlace = false;
            var reopened = new List<MatchEntity>();

            await WithAdvancementLockAsync(match.TournamentId, async () =>
            {
                var current = await EnsureParticipantsUnchangedAsync(match);
                if (current.Status != match.Status || current.WinnerParticipantId != match.WinnerParticipantId
                    || current.ProposedByUserId != match.ProposedByUserId)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);
                await EnsureInheritedFormatUnchangedAsync(match, series);

                var (nextMatch, loserBracketMatch) = await LoadDownstreamRefsAsync(match);
                if (match.Status == MatchStatus.Completed)
                {
                    // The same individual winner can still change an aggregate-score team tie.
                    if (IsElimination(match.TournamentStage?.Type)
                        && (match.TeamMatchId.HasValue
                            ? await TeamWinnerUnchangedAsync(match, series)
                            : match.WinnerParticipantId.HasValue && match.WinnerParticipantId == SeriesWinner(match, series)))
                    {
                        await UpdateScoreInPlaceAsync(match, series);
                        inPlace = true;
                        return;
                    }

                    var lockReason = await GetDownstreamLockReasonAsync(match, nextMatch, loserBracketMatch, forEdit: true);
                    if (lockReason != null)
                    {
                        // Default (and every existing client): refuse, naming the downstream match to revert
                        // first. Opt-in cascade reverts that chain automatically (owner/admin only, solo
                        // brackets only) so the winner-changing edit can go through.
                        if (!cascade || FeedsDrawByStandings(match.TournamentStage?.Type))
                            throw new BusinessRuleException(lockReason);
                        if (!isPrivileged)
                            throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffChangeResultDownstream"]);
                        if (match.TeamMatchId.HasValue)
                            throw new BusinessRuleException(this.LocalizationService["BusinessRule.ChangeResultUndoesTeamMatches"]);

                        await CascadeRevertDownstream(match, reopened);

                        // The chain below is reopened now; reload the target and its links from committed state.
                        match = await this.AppUnitOfWork.MatchRepository.GetWithStage(match.Id!.Value)
                            ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
                        (nextMatch, loserBracketMatch) = await LoadDownstreamRefsAsync(match);
                    }

                    if (match.TournamentStage?.Type == StageType.League || match.TournamentStage?.Type == StageType.GroupStage)
                    {
                        // Solo group/league stats are resynced from scratch at the end of FinalizeMatchResult,
                        // so no explicit revert is needed here. Team matches still revert in place because
                        // their stats path hasn't been migrated to the resync model yet.
                        if (match.TeamMatchId.HasValue)
                            await RevertTeamLeagueMatchStats(match);
                    }
                    else if (IsElimination(match.TournamentStage?.Type))
                    {
                        if (match.TeamMatchId.HasValue)
                            await RevertTeamMatchResult(match);
                        else
                            await RevertEliminationResult(match, nextMatch, loserBracketMatch);
                    }
                }

                // A solo no-show closed its group or Swiss fixture and the draw counted it that way: a score
                // entered over it now would change the table under a drawn bracket, like any correction.
                if (match.Status == MatchStatus.NoShow && !match.TeamMatchId.HasValue
                    && FeedsDrawByStandings(match.TournamentStage?.Type))
                {
                    var drawnReason = await GetDownstreamLockReasonAsync(match, nextMatch, loserBracketMatch, forEdit: true);
                    if (drawnReason != null) throw new BusinessRuleException(drawnReason);
                }

                await ReopenVoidedTeamParentForRereportAsync(match, nextMatch, loserBracketMatch);
                if (parked)
                    await SaveSoloTieBreakPendingAsync(match, series);
                else
                    await FinalizeMatchResult(match, nextMatch, loserBracketMatch, series);
            }, transactional: correcting);

            foreach (var item in reopened)
                await InvalidateMatchCachesAsync(item);
            if (inPlace || parked)
                await InvalidateMatchCachesAsync(match);
            else
                await PublishFinalResultAsync(match, hadProposal);
        }

        /// <summary>
        /// True when a level series must wait for a tiebreak rather than stand as a draw: solo
        /// knockout only. League / group / Swiss keep a level series as a genuine draw, and a level
        /// team sub-match is simply worth no win to either side — the tie is settled one level up by
        /// <see cref="TeamMatchStatus.TieBreakRequired"/>.
        /// </summary>
        private bool IsPendingSoloTieBreak(MatchEntity match, SubmittedSeries series)
            => series.AllowsTieBreak
            && series.Outcome.IsLevel
            && !match.TeamMatchId.HasValue
            && IsElimination(match.TournamentStage?.Type);

        /// <summary>
        /// A reported submission, read through the series format that applies to the match: the games
        /// themselves, the derived outcome, and the format to freeze onto the match.
        /// </summary>
        private sealed class SubmittedSeries
        {
            public required List<SeriesGame> Games { get; init; }
            public required SeriesEvaluator.SeriesOutcome Outcome { get; init; }

            /// <summary>Effective Best-of, resolved from the match override or the tournament default.</summary>
            public required int BestOf { get; init; }

            public required int? TiebreakBestOf { get; init; }

            /// <summary>What the outcome was decided by.</summary>
            public required TeamWinCondition Condition { get; init; }

            /// <summary>
            /// False for legacy single-score submissions. v1 clients cannot render
            /// <see cref="MatchStatus.TieBreakRequired"/>, so a level knockout result from them keeps
            /// the original "draws not allowed" refusal instead of parking the match in a state they
            /// would show as blank.
            /// </summary>
            public required bool AllowsTieBreak { get; init; }

            public int HomeScore => Outcome.HomeHeadline;
            public int AwayScore => Outcome.AwayHeadline;
        }

        /// <summary>
        /// Reads a submission through the match's effective series format. The match override wins
        /// over the tournament default, which is what makes a round-level (or single-match) Best-of
        /// possible — and what keeps an already-played match on the format it was played under.
        /// </summary>
        private static SubmittedSeries ResolveSubmittedSeries(
            MatchEntity match,
            TournamentApprovalContext approvalCtx,
            MatchResultDto request,
            List<SeriesGame>? submittedGames,
            ILocalizationService localization)
        {
            var condition = approvalCtx.SeriesWinCondition;
            // The match's own override wins; without one it inherits its PHASE default, so the
            // knockout of a groups/Swiss tournament can be played over a different length than the
            // phase that fed it.
            var bestOf = SeriesEvaluator.BestOfFor(match, approvalCtx);
            var tiebreakBestOf = SeriesEvaluator.TiebreakBestOfFor(match, approvalCtx);

            if (submittedGames == null)
            {
                // Legacy single-score submission. It cannot describe a multi-game series, so rather
                // than silently record a Bo3 as one game, refuse and tell the client to update.
                if (bestOf > 1)
                    throw new BusinessRuleException(localization["BusinessRule.BestOfNeedsNewerApp"]);

                var single = new List<SeriesGame>
                {
                    new() { HomeScore = request.HomeScore, AwayScore = request.AwayScore, SeriesNumber = 1 }
                };

                return new SubmittedSeries
                {
                    Games = single,
                    Outcome = SeriesEvaluator.Evaluate(single, condition, 1, null),
                    BestOf = 1,
                    TiebreakBestOf = tiebreakBestOf,
                    Condition = condition,
                    AllowsTieBreak = false,
                };
            }

            return new SubmittedSeries
            {
                // Copied, never aliased: the caller's list is request-bound and the entity keeps this one.
                Games = submittedGames
                    .Select(g => new SeriesGame { HomeScore = g.HomeScore, AwayScore = g.AwayScore, SeriesNumber = g.SeriesNumber })
                    .ToList(),
                Outcome = SeriesEvaluator.ValidateAndEvaluate(submittedGames, condition, bestOf, tiebreakBestOf, localization),
                BestOf = bestOf,
                TiebreakBestOf = tiebreakBestOf,
                Condition = condition,
                AllowsTieBreak = true,
            };
        }

        /// <summary>
        /// Writes a resolved series onto the match: the games, the headline score the whole app
        /// already reads, and the real goal totals standings are built from.
        /// </summary>
        /// <remarks>
        /// The inherited format is frozen onto the match here. Once a match has a recorded game its
        /// Best-of can no longer move — editing the tournament (or round) default later re-formats
        /// only matches that have not been played, never one already in progress.
        /// </remarks>
        private static void ApplySeriesToMatch(MatchEntity match, SubmittedSeries series)
        {
            match.Games = series.Games;
            match.HomeUserScore = series.HomeScore;
            match.AwayUserScore = series.AwayScore;
            match.HomeGoalsTotal = series.Outcome.HomeGoals;
            match.AwayGoalsTotal = series.Outcome.AwayGoals;

            match.BestOf ??= series.BestOf;
            match.TiebreakBestOf ??= series.TiebreakBestOf;
        }

        /// <summary>
        /// Rebuilds the series a pending proposal carries. Proposals saved before the series feature
        /// (and any Bo1 proposal from a v1 client) hold only a score line, so they read back as the
        /// one game they describe.
        /// </summary>
        private static SubmittedSeries ResolveProposedSeries(MatchEntity match, TournamentApprovalContext approvalCtx, ILocalizationService localization)
        {
            var proposedGames = match.ProposedGames;

            if (proposedGames.Count > 0)
                return ResolveSubmittedSeries(match, approvalCtx, new MatchResultDto(), proposedGames, localization);

            return ResolveSubmittedSeries(
                match,
                approvalCtx,
                new MatchResultDto
                {
                    HomeScore = match.ProposedHomeScore!.Value,
                    AwayScore = match.ProposedAwayScore!.Value
                },
                submittedGames: null,
                localization);
        }

        private static void ClearProposal(MatchEntity match)
        {
            match.ProposedHomeScore = null;
            match.ProposedAwayScore = null;
            match.ProposedGamesJson = null;
            match.ProposedByUserId = null;
        }

        /// <summary>
        /// Wipes everything a reported result left on the match — headline score, goal totals, the
        /// played games and the winner — plus any pending proposal. Clearing the games also lifts the
        /// format lock, so the round editor can re-format a reopened match before it is replayed; the
        /// frozen BestOf itself is kept as the default it will be replayed under.
        /// The caller sets the status it wants the match reopened (or closed) in.
        /// </summary>
        private static void ClearSeriesResult(MatchEntity match)
        {
            match.HomeUserScore = null;
            match.AwayUserScore = null;
            match.HomeGoalsTotal = null;
            match.AwayGoalsTotal = null;
            match.GamesJson = null;
            match.WinnerParticipantId = null;
            ClearProposal(match);
            ClearSoloPlayedBy(match);
        }

        /// <summary>
        /// A completed solo match carries its players on the row (HomeUserId / AwayUserId): they record
        /// who actually played it, so the result stays on that player's profile whatever happens to
        /// the spot later (see <see cref="StampSoloPlayedBy"/>). Once the result is wiped the match
        /// is played again by whoever holds the spots now, so the record goes with it. Team
        /// sub-matches keep theirs: there the row's players ARE the lineup.
        /// </summary>
        private static void ClearSoloPlayedBy(MatchEntity match)
        {
            if (match.TeamMatchId.HasValue) return;

            match.HomeUserId = null;
            match.AwayUserId = null;
        }

        // A correction keeps the players already on the row. A no-show that got a real result after all
        // was played by whoever holds the spots now, even if a swap had stamped it before.
        private static void StampSoloPlayedBy(MatchEntity match, bool playedBefore)
        {
            if (match.TeamMatchId.HasValue
                || (playedBefore && match.HomeUserId.HasValue && match.AwayUserId.HasValue)
                || match.HomeParticipant?.UserId is not Guid home
                || match.AwayParticipant?.UserId is not Guid away)
                return;

            match.HomeUserId = home;
            match.AwayUserId = away;
        }

        /// <summary>
        /// A result played before one of its players was swapped out can be corrected, never deleted:
        /// entering it again would credit it to the player who took the spot over.
        /// </summary>
        private void EnsurePlayedByCurrentHolders(MatchEntity match)
        {
            if (match.TeamMatchId.HasValue || match.HomeUserId == null || match.AwayUserId == null
                || (match.WinnerParticipantId == null && !match.HasRecordedPlay))
                return;

            if (match.HomeUserId != match.HomeParticipant?.UserId || match.AwayUserId != match.AwayParticipant?.UserId)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.PlayedBeforeSwapCorrectOnly"]);
        }

        /// <summary>
        /// Records a level knockout series without deciding the match: the games stand, the winner
        /// stays open, and the match waits in <see cref="MatchStatus.TieBreakRequired"/> until the
        /// tiebreak series is appended and the whole list is re-reported.
        /// </summary>
        private async Task SaveSoloTieBreakPendingAsync(MatchEntity match, SubmittedSeries series)
        {
            ApplySeriesToMatch(match, series);
            match.WinnerParticipantId = null;
            match.Status = MatchStatus.TieBreakRequired;
            match.ScheduledStartTime ??= DateTime.UtcNow;
            ClearProposal(match);

            await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);
            await this.SaveAsync();
        }

        /// <summary>
        /// Refuses a result write when the match's participants are no longer the ones this request
        /// loaded. Runs under the tournament's advancement lock, which a bracket swap (and a participant
        /// swap) holds for its whole transaction: without the re-check, a report that waited on the lock
        /// would write the pre-swap pairing back over the row and advance a player who was swapped out
        /// of the fixture. A team game the swap rebuilt no longer exists at all.
        /// Returns the row as committed, for a caller with more to check under the same lock.
        /// </summary>
        private async Task<MatchSidesRow> EnsureParticipantsUnchangedAsync(MatchEntity match)
        {
            var current = await this.AppUnitOfWork.MatchRepository.GetSides(match.Id!.Value)
                ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);

            // Cancelling takes this same lock (TournamentService.ChangeTournamentStatus): a result that
            // waited for it would otherwise finish the cancelled tournament as Completed.
            if (current.TournamentStatus is null or TournamentStatus.Cancelled or TournamentStatus.Deleted)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNoLongerRunning"]);

            // The request was interpreted before acquiring the lock. Never commit those games
            // (including a proposal) under a different series or tiebreak format.
            if (current.BestOf != match.BestOf || current.TiebreakBestOf != match.TiebreakBestOf)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RoundFormatChanged"]);

            // Result writes save the entire row. Carry forward a concurrent schedule edit and
            // refuse a report if the organizer has in the meantime postponed the round.
            if (current.RoundOpenAt != match.RoundOpenAt && current.RoundOpenAt > DateTime.UtcNow)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RoundNotOpen"]);
            match.RoundOpenAt = current.RoundOpenAt;
            match.RoundDeadline = current.RoundDeadline;
            match.RoundReminderStage = current.RoundReminderStage;

            if (current.HomeParticipantId != match.HomeParticipantId || current.AwayParticipantId != match.AwayParticipantId)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchParticipantsChanged"]);

            // A participant swap keeps the spots and changes who holds them, under this same lock
            // (TournamentParticipantService.RunSwapLocked). Solo only: a team sub-match's players are
            // its lineup, which the swap never touches.
            if (!match.TeamMatchId.HasValue)
            {
                // It also writes the players who played the spot's finished matches onto those rows
                // (StampPlayedMatches). A row loaded before that and saved now would write them back out.
                // A result entered meanwhile writes them too, and that is what the caller should hear.
                if (IsFinished(current.Status) && !IsFinished(match.Status))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchAlreadyCompleted"]);
                if (current.HomeUserId != match.HomeUserId || current.AwayUserId != match.AwayUserId)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchParticipantsChanged"]);

                // And a result (or proposal) this request read for the previous holder of a spot must
                // not land on the new one, who never played it. Every result path loads the match with
                // its participants (GetWithStage); a caller without them skips only this part.
                if ((match.HomeParticipant != null && current.HomeParticipantUserId != match.HomeParticipant.UserId)
                    || (match.AwayParticipant != null && current.AwayParticipantUserId != match.AwayParticipant.UserId))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchParticipantsChanged"]);
            }

            return current;
        }

        /// <summary>
        /// Second half of the format check in <see cref="EnsureParticipantsUnchangedAsync"/>: a match
        /// without its own Best-of plays the tournament's, which the organizer can change while a report
        /// waits for the lock.
        /// </summary>
        private async Task EnsureInheritedFormatUnchangedAsync(MatchEntity match, SubmittedSeries series)
        {
            var now = await GetWritableResultContext(match.TournamentId);
            if (SeriesEvaluator.BestOfFor(match, now) != series.BestOf
                || SeriesEvaluator.TiebreakBestOfFor(match, now) != series.TiebreakBestOf
                || now.SeriesWinCondition != series.Condition)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RoundFormatChanged"]);
        }

        /// <summary>
        /// For the organizer's walkover tools, under the advancement lock: a tournament cancelled (or
        /// deleted) while the request waited takes no more results — closing its last match would
        /// otherwise finish it as Completed. Result reports get the same check from
        /// <see cref="EnsureParticipantsUnchangedAsync"/>.
        /// </summary>
        private async Task EnsureTournamentStillRunningAsync(Guid tournamentId)
        {
            await GetWritableResultContext(tournamentId);
        }

        // A report may have landed while this single-fixture walkover waited for the same lock.
        // Revalidate the current row before clearing anything, just like the round-wide operation.
        private async Task<MatchEntity> ReloadForWalkoverAsync(MatchEntity expected)
        {
            await EnsureTournamentStillRunningAsync(expected.TournamentId);
            var current = await this.AppUnitOfWork.MatchRepository.GetWithStage(expected.Id!.Value)
                ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
            if (current.TournamentId != expected.TournamentId || current.TournamentStageId != expected.TournamentStageId
                || current.HomeParticipantId != expected.HomeParticipantId || current.AwayParticipantId != expected.AwayParticipantId
                || current.HomeUserId != expected.HomeUserId || current.AwayUserId != expected.AwayUserId
                || current.HomeParticipant?.UserId != expected.HomeParticipant?.UserId
                || current.AwayParticipant?.UserId != expected.AwayParticipant?.UserId)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchParticipantsChanged"]);

            var error = GetDoubleWalkoverValidationError(current);
            if (error != null) throw new BusinessRuleException(error);
            return current;
        }

        // A real result landing on a NoShow (double-walkover) team game: if the closed game already
        // finalized the parent team match (a void, a winner decided from the other games, or a
        // tie-break), reopen the parent first — the same revert primitives the completed-sub edit
        // path uses — so FinalizeMatchResult re-aggregates cleanly instead of silently failing the
        // Pending→Processing claim. No-op for solo NoShow fixtures (their standings resync from the
        // Match table) and while the parent is still open. The downstream lock refuses when the void
        // has already settled matches onward — revert those first, like any other edit.
        private async Task ReopenVoidedTeamParentForRereportAsync(MatchEntity match, MatchEntity? nextMatch, MatchEntity? loserBracketMatch)
        {
            if (match.Status != MatchStatus.NoShow || !match.TeamMatchId.HasValue) return;

            var lockReason = await GetDownstreamLockReasonAsync(match, nextMatch, loserBracketMatch, forEdit: true);
            if (lockReason != null)
                throw new BusinessRuleException(lockReason);

            if (match.TournamentStage?.Type == StageType.League || match.TournamentStage?.Type == StageType.GroupStage)
                await RevertTeamLeagueMatchStats(match);
            else if (IsElimination(match.TournamentStage?.Type))
                await RevertTeamMatchResult(match);
        }

        /// <summary>
        /// Deletes a completed match's result and reopens the match (status back to Scheduled,
        /// scores and winner cleared). Used when a result was entered by mistake / on the wrong
        /// match. Reuses the same downstream-lock guards and revert primitives as the edit path
        /// in <see cref="UpdateMatchResult"/>, so the bracket / standings stay consistent.
        /// Caller must be a match participant or a tournament manager (platform admin / hub owner /
        /// hub admin). When <paramref name="cascade"/> is set, an owner/admin can also delete a
        /// result whose downstream matches were already played: every already-played match below it
        /// (next round + loser-bracket drop, transitively) is reverted first, deepest-first.
        /// </summary>
        public async Task RevertMatchResult(Guid matchId, bool cascade = false)
        {
            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId);
            if (match == null) throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);

            // NoShow is deletable too — that's the undo for a mistakenly applied group/league/Swiss
            // double walkover (the core reopens the match to Scheduled and re-derives the table,
            // which takes the loss back off both sides). TieBreakRequired likewise: the series was
            // reported but decided nothing, so deleting it just discards the games played so far.
            if (match.Status != MatchStatus.Completed
                && match.Status != MatchStatus.NoShow
                && match.Status != MatchStatus.TieBreakRequired)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasNoResult"]);

            // Byes / one-sided completions (Swiss free wins, elimination walkovers) carry no
            // real reported result — nothing to delete.
            if (!match.TeamMatchId.HasValue && (!match.HomeParticipantId.HasValue || !match.AwayParticipantId.HasValue))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasNoResult"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            var approvalCtx = await GetWritableResultContext(match.TournamentId);
            bool isPrivileged = await this.tournamentAuth.CanManageTournamentAsync(match.TournamentId, currentUser);

            // Trust boundary matches UpdateMatchResult: the controller [Authorize] plus the
            // mobile client (which only surfaces delete via the CanRevert flag — i.e. to match
            // participants and tournament managers) gate who can act, so the non-approval path
            // intentionally does not re-check match participation here. In approval mode a
            // confirmed result is locked to managers, mirroring how UpdateMatchResult refuses a
            // participant edit of a confirmed result.
            if (!isPrivileged && approvalCtx.RequireResultApproval)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.ResultFinalDelete"]);

            var reopened = new List<MatchEntity>();
            int? revertedHomeScore = match.HomeUserScore;
            int? revertedAwayScore = match.AwayUserScore;
            await WithAdvancementLockAsync(match.TournamentId, async () =>
            {
                await EnsureParticipantsUnchangedAsync(match);
                var fresh = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId)
                    ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
                if (fresh.Status != match.Status || fresh.HomeUserScore != revertedHomeScore
                    || fresh.AwayUserScore != revertedAwayScore || fresh.GamesJson != match.GamesJson)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);

                match = fresh;
                EnsurePlayedByCurrentHolders(match);
                var (nextMatch, loserBracketMatch) = await LoadDownstreamRefsAsync(match);
                var lockReason = await GetDownstreamLockReasonAsync(match, nextMatch, loserBracketMatch, forEdit: false);
                if (lockReason != null)
                {
                    // Default (and every existing client): refuse, naming the downstream match to revert
                    // first. Opt-in cascade reverts that whole chain automatically (owner/admin only, solo
                    // brackets only) so this result can then be deleted.
                    if (!cascade || FeedsDrawByStandings(match.TournamentStage?.Type))
                        throw new BusinessRuleException(lockReason);
                    if (!isPrivileged)
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffDeleteResultDownstream"]);
                    if (match.TeamMatchId.HasValue)
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.DeleteResultUndoesTeamMatches"]);

                    await CascadeRevertDownstream(match, reopened);

                    // The chain below is reopened now; reload the target and its links from committed state.
                    match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId)
                        ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
                    (nextMatch, loserBracketMatch) = await LoadDownstreamRefsAsync(match);
                }
                await RevertMatchResultCore(match, nextMatch, loserBracketMatch, reopened);
            });

            foreach (var item in reopened)
                await InvalidateMatchCachesAsync(item);
            await this.matchNotifier.MatchReverted(match, revertedHomeScore, revertedAwayScore);
        }

        // Core of a single-match revert: undo this match's own advancement / stats, clear its result,
        // reopen it, and queue cache invalidation for after commit. Split out of RevertMatchResult so the cascade path can
        // reuse the exact, tested behaviour on each downstream match without re-running the auth and
        // downstream-lock checks (the cascade walks deepest-first, so each step's downstream is already
        // reopened by the time it runs).
        private async Task RevertMatchResultCore(MatchEntity match, MatchEntity? nextMatch, MatchEntity? loserBracketMatch, List<MatchEntity> reopened)
        {
            // 1. Revert downstream advancement / stats, reusing the same primitives as the edit
            //    path. Solo league/group/Swiss stats are derived from the Match table, so they are
            //    re-synced below once this match drops out of "Completed" (mirrors how
            //    FinalizeMatchResult re-derives them).
            bool reSyncSoloStats = false;
            if (match.TournamentStage?.Type == StageType.League
                || match.TournamentStage?.Type == StageType.GroupStage
                || match.TournamentStage?.Type == StageType.Swiss)
            {
                if (match.TeamMatchId.HasValue)
                    await RevertTeamLeagueMatchStats(match);
                else
                    reSyncSoloStats = true;
            }
            else if (IsElimination(match.TournamentStage?.Type))
            {
                if (match.TeamMatchId.HasValue)
                    await RevertTeamMatchResult(match);
                else
                    await RevertEliminationResult(match, nextMatch, loserBracketMatch);
            }

            // 2. Clear the result and reopen the match. Solo matches return to Scheduled — they
            //    keep their opponents and scheduled time and can be re-reported. Team sub-matches
            //    return to Pending instead, the only non-completed state the team flow uses, so the
            //    team-match detail screen shows them as "awaiting result" again (and re-aggregates
            //    the parent team match on the next report).
            match.Status = match.TeamMatchId.HasValue ? MatchStatus.Pending : MatchStatus.Scheduled;
            ClearSeriesResult(match);
            await ApplyRoundFormatToReopenedMatchAsync(match);
            await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);

            if (reSyncSoloStats)
            {
                await ResyncSoloLeagueStatistics(match);

                // League and Swiss publish a tournament winner once every match is played;
                // deleting a result means the competition is no longer fully played, so roll
                // the published winner / Completed status back. (A group stage only seeds the
                // knockout — it never completes the tournament — so there is nothing to undo.)
                if (match.TournamentStage?.Type == StageType.League || match.TournamentStage?.Type == StageType.Swiss)
                {
                    var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(match.TournamentId);
                    if (tournament.Status == TournamentStatus.Completed)
                    {
                        tournament.Status = TournamentStatus.InProgress;
                        // Reverted out of a finish: the tournament has no ending any more, and its evidence goes
                        // back to being live material.
                        tournament.EndedOn = null;
                        tournament.WinnerUserId = null;
                        tournament.WinnerTeamId = null;
                        await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                    }
                }
            }

            await this.SaveAsync();
            reopened.Add(match);
        }

        /// <summary>
        /// Puts a reopened match back on the format its round is played under now.
        /// </summary>
        /// <remarks>
        /// A match freezes its Best-of the moment a result lands (see ApplySeriesToMatch), and the
        /// round editor deliberately skips matches that already have games. Between those two rules
        /// a fixture played as a Bo3 would be replayed as a Bo3 forever, even after the organizer
        /// moved the round to Bo5 — nothing else ever revisits it. Deleting the result is exactly
        /// the moment that lock should lift, so the match rejoins its round.
        ///
        /// A round stores nothing of its own (it is just matches sharing a RoundNumber), so the
        /// live format is read off the siblings that are still unreported — the same set
        /// SetRoundBestOf writes to. With no open sibling to read there is nothing better than the
        /// frozen value, and it stays.
        /// </remarks>
        private async Task ApplyRoundFormatToReopenedMatchAsync(MatchEntity match)
        {
            if (match.RoundNumber == null) return;

            // Stage-scoped where possible: winners and losers rounds share RoundNumber, and team
            // sub-matches inherit their parent's stage, so this is the same scoping the round
            // editor uses.
            var siblings = match.TournamentStageId.HasValue
                ? await this.AppUnitOfWork.MatchRepository.GetByStageAndRound(match.TournamentStageId.Value, match.RoundNumber.Value)
                : await this.AppUnitOfWork.MatchRepository.GetByTournamentAndRound(match.TournamentId, match.RoundNumber.Value);

            var open = siblings
                .Where(m => m.Id != match.Id && string.IsNullOrEmpty(m.GamesJson) && m.ProposedByUserId == null)
                .ToList();
            if (open.Count == 0) return;

            // Open siblings are uniform in practice (every write covers the whole round); the
            // grouping only decides a round left mixed by older data.
            var format = open
                .GroupBy(m => new { m.BestOf, m.TiebreakBestOf })
                .OrderByDescending(g => g.Count())
                .First().Key;

            match.BestOf = format.BestOf;
            match.TiebreakBestOf = format.TiebreakBestOf;
        }

        // Drop the caches a result change touches (mirrors FinalizeMatchResult): per-player stats for
        // everyone in the match plus the tournament's bracket / standings / PDF snapshots.
        private async Task InvalidateMatchCachesAsync(MatchEntity match)
        {
            var affectedUserIds = new HashSet<Guid>();
            if (match.HomeParticipant?.UserId != null) affectedUserIds.Add(match.HomeParticipant.UserId.Value);
            if (match.AwayParticipant?.UserId != null) affectedUserIds.Add(match.AwayParticipant.UserId.Value);
            if (match.HomeUserId.HasValue) affectedUserIds.Add(match.HomeUserId.Value);
            if (match.AwayUserId.HasValue) affectedUserIds.Add(match.AwayUserId.Value);

            if (match.HomeParticipant?.Team?.Members != null)
                foreach (var m in match.HomeParticipant.Team.Members.Where(m => m.UserId.HasValue))
                    affectedUserIds.Add(m.UserId!.Value);

            if (match.AwayParticipant?.Team?.Members != null)
                foreach (var m in match.AwayParticipant.Team.Members.Where(m => m.UserId.HasValue))
                    affectedUserIds.Add(m.UserId!.Value);

            foreach (var userId in affectedUserIds)
                await UserProfileService.InvalidateResultsAsync(cacheService, userId);

            await cacheService.RemoveByPatternAsync($"bracket:{match.TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{match.TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{match.TournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{match.TournamentId}:*");
        }

        // Returns the lock message when this completed match can't be reverted/edited in place because
        // something downstream has already progressed (next round, third-place play-off, or the
        // loser-bracket match its loser dropped into); null when it is safe. <paramref name="forEdit"/>
        // only varies the wording so the existing edit vs delete messages stay byte-identical.
        // True once the bracket (or the play-in) fed by a group or Swiss stage has been drawn (its matches exist).
        // These results feed that bracket through the standings, not a Next* link, so reverting or
        // editing one after the draw would desync the seeding — callers lock the result until reset.
        private async Task<bool> GroupKnockoutAlreadyDrawnAsync(Guid tournamentId)
        {
            var knockoutStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 2);
            return knockoutStage != null
                && (knockoutStage.Type == StageType.SingleEliminationBracket || knockoutStage.Type == StageType.DoubleEliminationWinnersBracket
                    || knockoutStage.Type == StageType.PlayIn)
                && await this.AppUnitOfWork.MatchRepository.HasMatchesForStage(knockoutStage.Id!.Value);
        }

        // Stages whose results reach the bracket only through the standings.
        private static bool FeedsDrawByStandings(StageType? type) => type == StageType.GroupStage || type == StageType.Swiss;

        private async Task<string?> GetDownstreamLockReasonAsync(MatchEntity match, MatchEntity? nextMatch, MatchEntity? loserBracketMatch, bool forEdit)
        {
            string verb = forEdit
                ? this.LocalizationService["BusinessRule.LockVerbEdit"]
                : this.LocalizationService["BusinessRule.LockVerbDelete"];

            // Group results feed the knockout draw through the standings, not a Next* link, so the
            // checks below never catch them. Once the bracket is drawn, changing a group result would
            // desync the seeding from the standings — lock it until the bracket is reset.
            if (FeedsDrawByStandings(match.TournamentStage?.Type) && await GroupKnockoutAlreadyDrawnAsync(match.TournamentId))
                return this.LocalizationService[match.TournamentStage!.Type == StageType.Swiss
                    ? "BusinessRule.LockSwissBracketDrawn"
                    : "BusinessRule.LockGroupBracketDrawn"];

            if (match.TeamMatchId.HasValue)
            {
                var parentTeamMatch = await this.AppUnitOfWork.TeamMatchRepository.ShallowGetByIdOrThrowIfNull(match.TeamMatchId.Value);

                if (parentTeamMatch.NextTeamMatchId.HasValue)
                {
                    var nextTeamMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(parentTeamMatch.NextTeamMatchId.Value);
                    if (nextTeamMatch == null || !IsOpenTeamMatch(nextTeamMatch))
                        return string.Format(this.LocalizationService["BusinessRule.LockNextRoundProgressed"], verb);
                }

                if (parentTeamMatch.NextTeamMatchLoserBracketId.HasValue)
                {
                    // Single-elim → third-place play-off; double-elim → the LB match the loser dropped into.
                    var loserBracketTeamMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(parentTeamMatch.NextTeamMatchLoserBracketId.Value);
                    if (loserBracketTeamMatch == null || !IsOpenTeamMatch(loserBracketTeamMatch))
                        return string.Format(this.LocalizationService["BusinessRule.LockLoserFeedProgressed"], verb);
                }

                return null;
            }

            // Scheduled = both players agreed on a time but the match hasn't actually been played
            // (no Live/Completed/NoShow yet), so reverting is still safe. The downstream advancement
            // step clears the participant from the next match and resets it to Pending so the new
            // matchup can be re-scheduled.
            if (nextMatch != null && !IsOpenMatch(nextMatch))
                return string.Format(this.LocalizationService["BusinessRule.LockNextRoundProgressed"], verb);

            if (loserBracketMatch != null && !IsOpenMatch(loserBracketMatch))
            {
                // Single-elim → third-place play-off. DE → the Losers Bracket match that received this
                // WB match's loser. Same lock applies in both cases.
                bool isThirdPlace = loserBracketMatch.Stage == MatchStage.ThirdPlace;
                var label = isThirdPlace
                    ? this.LocalizationService["BusinessRule.LockLabelThirdPlace"]
                    : this.LocalizationService["BusinessRule.LockLabelLoserBracket"];
                return string.Format(this.LocalizationService["BusinessRule.LockLabelProgressed"], verb, label);
            }

            return null;
        }

        private static bool IsOpenCard(MatchStructureDto card)
            => card.Status is MatchStatus.Pending or MatchStatus.Scheduled
               && card.TeamGamesDecided.GetValueOrDefault() == 0
               && card.Home?.Score == null && card.Away?.Score == null && card.Games?.Count is not > 0
               && !card.ProposedByUserId.HasValue && !card.ProposedHomeScore.HasValue
               && !card.ProposedAwayScore.HasValue && card.ProposedGames?.Count is not > 0;

        private static Guid? SeriesWinner(MatchEntity match, SubmittedSeries series)
            => series.HomeScore == series.AwayScore ? null
                : series.HomeScore > series.AwayScore ? match.HomeParticipantId : match.AwayParticipantId;

        // Correct only this game when the same participant or team advances.
        private async Task UpdateScoreInPlaceAsync(MatchEntity match, SubmittedSeries series)
        {
            ApplySeriesToMatch(match, series);
            match.WinnerParticipantId = SeriesWinner(match, series);
            match.ScheduledStartTime ??= DateTime.UtcNow;
            ClearProposal(match);
            await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);
            await this.SaveAsync();
        }

        private static IEnumerable<Guid> DownstreamIds(MatchEntity m)
        {
            if (m.NextMatchId.HasValue) yield return m.NextMatchId.Value;
            if (m.NextMatchLoserBracketId.HasValue) yield return m.NextMatchLoserBracketId.Value;
        }

        // Every already-played match downstream of <paramref name="matchId"/>, ordered deepest-first
        // (a match appears only after everything below it), following both the winner edge (NextMatchId)
        // and the loser edge (NextMatchLoserBracketId) across stages. An unplayed match stops the walk —
        // nothing below it can be played. Solo brackets only; team links live on TeamMatchEntity. Read
        // from the no-tracking snapshot, so callers reload tracked entities before mutating them.
        private async Task<List<MatchEntity>> ComputeDownstreamCompletedChain(Guid tournamentId, Guid matchId)
        {
            var all = await this.AppUnitOfWork.MatchRepository.GetAllByTournamentId(tournamentId);
            var byId = all.Where(m => m.Id.HasValue).ToDictionary(m => m.Id!.Value, m => m);

            var collected = new Dictionary<Guid, MatchEntity>();
            var queue = new Queue<Guid>();
            if (byId.TryGetValue(matchId, out var start))
                foreach (var d in DownstreamIds(start)) queue.Enqueue(d);

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (collected.ContainsKey(id)) continue;
                if (!byId.TryGetValue(id, out var m))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
                if (m.Status != MatchStatus.Completed)
                {
                    // A cascade only reopens completed results. Never drop a participant
                    // from a parked series, a live match or a pending report.
                    if (!IsOpenMatch(m))
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);
                    continue;
                }
                collected[id] = m;
                foreach (var d in DownstreamIds(m)) queue.Enqueue(d);
            }

            // Topological order, leaves first (Kahn): repeatedly take the matches whose own downstream
            // is no longer in the remaining set. The bracket is a DAG, so this always drains.
            var ordered = new List<MatchEntity>();
            var remaining = new HashSet<Guid>(collected.Keys);
            while (remaining.Count > 0)
            {
                var leaves = remaining
                    .Where(id => DownstreamIds(collected[id]).All(d => !remaining.Contains(d)))
                    .ToList();
                if (leaves.Count == 0)
                {
                    ordered.AddRange(remaining.Select(id => collected[id])); // safety net; unreachable for a DAG
                    break;
                }
                foreach (var id in leaves) ordered.Add(collected[id]);
                foreach (var id in leaves) remaining.Remove(id);
            }

            return ordered;
        }

        // Reverts every already-played match downstream of the target (deepest-first) so the target can
        // then be deleted or re-finalised. Each step reuses the proven single-match revert core; because
        // we go deepest-first, each match's own downstream is already reopened when its turn comes, so no
        // downstream-lock is violated. The matches themselves really were played: each one stays, with its
        // ID, result and players, as annulled history, and an open copy of it goes back into the bracket.
        private async Task CascadeRevertDownstream(MatchEntity match, List<MatchEntity> reopened)
        {
            var chain = await ComputeDownstreamCompletedChain(match.TournamentId, match.Id!.Value);
            foreach (var snapshot in chain)
            {
                // Reload fresh (reads are no-tracking) and skip anything a prior step already reopened.
                var dm = await this.AppUnitOfWork.MatchRepository.GetWithStage(snapshot.Id!.Value);
                if (dm == null || dm.Status != MatchStatus.Completed) continue;
                if (IsPlayedByTwoSides(dm))
                {
                    var replacementId = await KeepAsAnnulledAsync(dm);
                    // The players' own caches: the played match is the one on their profiles.
                    reopened.Add(dm);
                    dm = await this.AppUnitOfWork.MatchRepository.GetWithStage(replacementId)
                        ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);
                }

                var (dnext, dlb) = await LoadDownstreamRefsAsync(dm);
                await RevertMatchResultCore(dm, dnext, dlb, reopened);

                // RevertMatchResultCore attaches everything it saved (UpdateEntity sets state Modified),
                // and a downstream match can be another match's next/loser link, so drop the tracked
                // instances before the next reload to avoid an identity collision — same save-then-reload
                // discipline as the double-walkover settle pass. Leaves the tracker clean for the caller's
                // post-cascade reload of the target.
                this.AppUnitOfWork.MatchRepository.DetachAll();
            }
        }

        // A bye or a double no-show has no result to keep; it just reopens in place.
        private static bool IsPlayedByTwoSides(MatchEntity match)
            => match.HomeParticipantId.HasValue && match.AwayParticipantId.HasValue
                && (match.WinnerParticipantId.HasValue || match.HasRecordedPlay);

        // Chat, evidence, verified recordings and streams belong to the played match and stay on it.
        private async Task<Guid> KeepAsAnnulledAsync(MatchEntity played)
        {
            var replacement = this.AppUnitOfWork.MatchRepository.CopyRow(played);
            replacement.AdminHelpRequested = false;
            replacement.AdminHelpRequestedByUserId = null;
            replacement.AdminHelpRequestedOn = null;
            await this.AppUnitOfWork.MatchRepository.AddEntity(replacement, this.UserContextReader);
            await this.SaveAsync();

            await this.AppUnitOfWork.MatchRepository.Annul(
                played.Id!.Value,
                replacement.Id!.Value,
                played.HomeUserId ?? played.HomeParticipant?.UserId,
                played.AwayUserId ?? played.AwayParticipant?.UserId,
                DateTime.UtcNow);
            this.AppUnitOfWork.MatchRepository.DetachAll();

            return replacement.Id.Value;
        }

        private async Task<(MatchEntity? nextMatch, MatchEntity? loserBracketMatch)> LoadDownstreamRefsAsync(MatchEntity match)
        {
            MatchEntity? nextMatch = null;
            if (match.NextMatchId.HasValue)
                nextMatch = match.NextMatch ?? await this.AppUnitOfWork.MatchRepository.GetByIdOrThrowIfNull(match.NextMatchId.Value);

            MatchEntity? loserBracketMatch = null;
            if (match.NextMatchLoserBracketId.HasValue)
                loserBracketMatch = match.NextMatchLoserBracket ?? await this.AppUnitOfWork.MatchRepository.GetByIdOrThrowIfNull(match.NextMatchLoserBracketId.Value);

            return (nextMatch, loserBracketMatch);
        }

        /// <summary>
        /// Read-only preview of what a cascade delete/edit on this match would reopen: every
        /// already-played downstream match, in the order it would be reverted (deepest-first). Lets the
        /// client list the collateral before the user confirms. Owner/admin only; returns an empty list
        /// when nothing downstream has been played (no cascade needed).
        /// </summary>
        public async Task<List<CascadeAffectedMatchDto>> GetCascadeRevertPreview(Guid matchId)
        {
            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId);
            if (match == null) throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (!await this.tournamentAuth.CanManageTournamentAsync(match.TournamentId, currentUser))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffPreviewRevert"]);

            var chain = await ComputeDownstreamCompletedChain(match.TournamentId, matchId);

            return chain.Select(m => new CascadeAffectedMatchDto
            {
                MatchId = m.Id!.Value,
                Round = m.RoundNumber ?? 1,
                Stage = m.Stage,
                IsUpperBracket = m.IsUpperBracket,
                HomeScore = m.HomeUserScore ?? 0,
                AwayScore = m.AwayUserScore ?? 0,
            }).ToList();
        }

        /// <summary>
        /// Approves the pending proposal stored on the match: commits the proposed scores,
        /// clears proposal fields, advances the bracket. Caller must be the opposing participant
        /// or an admin / hub owner.
        /// </summary>
        public async Task ApproveProposedResult(Guid matchId)
        {
            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId);
            if (match == null) throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);

            if (match.ProposedByUserId == null || match.ProposedHomeScore == null || match.ProposedAwayScore == null)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoPendingResultApprove"]);

            if (match.Status == MatchStatus.Completed)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchAlreadyCompleted"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            bool isPrivileged = await this.tournamentAuth.CanManageTournamentAsync(match.TournamentId, currentUser);

            if (!isPrivileged)
            {
                if (!IsMatchParticipant(match, currentUser.UserId))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotAMatchParticipant"]);

                // The proposer cannot also be the approver — the opponent (or a tournament manager) confirms.
                if (match.ProposedByUserId == currentUser.UserId)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.OpponentMustApprove"]);
            }

            var approvalCtx = await GetWritableResultContext(match.TournamentId);

            var series = ResolveProposedSeries(match, approvalCtx, this.LocalizationService);
            int homeScore = series.HomeScore;
            int awayScore = series.AwayScore;
            await CommitResultAsync(match, series);
            if (match.Status == MatchStatus.TieBreakRequired)
            {
                await BumpMatchBadgesAsync(match);
                return;
            }

            // Discord-only announcement of the confirmed result (participants already have badges/pushes).
            await this.matchNotifier.MatchApproved(match, homeScore, awayScore);
        }

        /// <summary>
        /// Rejects the pending proposal: clears proposal fields and notifies the proposer so they
        /// can submit a corrected result. Match stays in its pre-proposal state.
        /// </summary>
        public async Task RejectProposedResult(Guid matchId)
        {
            var match = await this.AppUnitOfWork.MatchRepository.ShallowGetById(matchId);
            if (match == null) throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);

            if (match.ProposedByUserId == null)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoPendingResultReject"]);

            if (match.Status == MatchStatus.Completed)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchAlreadyCompleted"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            bool isPrivileged = await this.tournamentAuth.CanManageTournamentAsync(match.TournamentId, currentUser);

            if (!isPrivileged)
            {
                var fullMatch = await this.AppUnitOfWork.MatchRepository.GetWithParticipants(matchId);
                if (fullMatch == null || !IsMatchParticipant(fullMatch, currentUser.UserId))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.NotAMatchParticipant"]);

                if (match.ProposedByUserId == currentUser.UserId)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.CannotRejectOwnProposal"]);
            }

            // A confirmation of the same report may be finishing right now. Wait for it, then clear only
            // the proposal columns, and only while the match is still undecided: writing back the row
            // read above would wipe a result confirmed in between.
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(match.TournamentId);
            try
            {
                if (!await this.AppUnitOfWork.MatchRepository.TryClearProposal(
                        matchId, match.ProposedByUserId.Value, currentUser.UserId, DateTime.UtcNow))
                    throw await UndecidedMatchLostAsync(matchId, "BusinessRule.NoPendingResultReject");
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(match.TournamentId);
            }

            await cacheService.RemoveByPatternAsync($"bracket:{match.TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{match.TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{match.TournamentId}");

            // Proposal cleared → the opponent's "result to confirm" badge drops. Refresh both
            // sides (participants weren't loaded above, so fetch them just for the badge bump).
            var participantsMatch = await this.AppUnitOfWork.MatchRepository.GetWithParticipants(matchId);
            if (participantsMatch != null) await BumpMatchBadgesAsync(participantsMatch);

            // The rejected proposal also sat in the managers' pending-approvals count — refresh
            // their bracket-tab pill live (a non-playing organizer gets no participant push).
            await this.badgeService.PushToTournamentManagersAsync(match.TournamentId);
        }

        // Why a conditional proposal write found nothing to change.
        private async Task<BusinessRuleException> UndecidedMatchLostAsync(Guid matchId, string otherwise)
        {
            var current = await this.AppUnitOfWork.MatchRepository.GetSides(matchId);
            return new BusinessRuleException(this.LocalizationService[
                current == null ? "BusinessRule.MatchNotFound"
                : IsFinished(current.Status) ? "BusinessRule.MatchAlreadyCompleted"
                : otherwise]);
        }

        /// <summary>
        /// Admin/owner action for a match that was never played because BOTH sides failed to show.
        /// Elimination brackets: the match is closed with no winner (both eliminated) and the
        /// opponent coming from the sibling matchup advances unopposed — a walkover into the next
        /// round; works whether or not the sibling has been decided yet (the settle hook covers the
        /// late case). A terminal third-place play-off is closed as <see cref="MatchStatus.NoShow"/>
        /// and, once the final is already decided, completes the tournament without recording a
        /// result for either play-off participant. League / group / Swiss: the fixture is closed as <see cref="MatchStatus.NoShow"/>
        /// — a double forfeit awarding NOTHING to either player (deliberately not a draw): it goes
        /// into the table as a match both of them played and lost, with no points and no goals, while
        /// the round still completes, unlocks and pairs as if the match had been played. Team sub-matches
        /// close as a NoShow game contributing nothing to the tie (see
        /// <see cref="ApplyTeamSubMatchWalkover"/> — if NO game of the tie ends up played, the whole
        /// team match is voided, which in a league / group is likewise a loss for both teams). Caller must be able to manage the tournament. Play-in matches are
        /// rejected because every play-in slot must produce a qualifier for the knockout draw.
        /// </summary>
        public async Task ApplyDoubleWalkover(Guid matchId)
        {
            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId)
                ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchNotFound"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (!await this.tournamentAuth.CanManageTournamentAsync(match.TournamentId, currentUser))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffDoubleWalkover"]);

            await ApplyDoubleWalkoverCore(match);
        }

        /// <summary>
        /// The double walkover itself, with no opinion about who asked for it. Split out so the
        /// ready-check sweep can void a fixture nobody turned up to without an HTTP caller to
        /// authorize — there, the expired deadline IS the authority.
        /// </summary>
        private async Task ApplyDoubleWalkoverCore(MatchEntity match)
        {
            var validationError = GetDoubleWalkoverValidationError(match);
            if (validationError != null)
                throw new BusinessRuleException(validationError);

            if (match.TeamMatchId.HasValue)
            {
                await ApplyTeamSubMatchWalkover(match);
                return;
            }

            var stageType = match.TournamentStage?.Type;
            bool isGroupMachinery = stageType == StageType.League
                || stageType == StageType.GroupStage
                || stageType == StageType.Swiss;
            bool isTerminalThirdPlace = match.Stage == MatchStage.ThirdPlace
                && !match.NextMatchId.HasValue
                && !match.NextMatchLoserBracketId.HasValue;

            if (isTerminalThirdPlace)
            {
                await ApplyTerminalThirdPlaceNoShow(match);
            }
            else if (isGroupMachinery)
            {
                await ApplyGroupNoShowWalkover(match);
            }
            else
            {
                // Serialised per tournament, exactly like FinalizeMatchResult: the settle pass is
                // check-then-act over many rows and must not race a concurrent result report.
                await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(match.TournamentId);
                try
                {
                    match = await ReloadForWalkoverAsync(match);

                    // Close the match with no winner. A Completed elimination match with no
                    // WinnerParticipantId is the codebase's existing "dead feeder" signal (see
                    // SourceProducesWinner) — both players are out, nothing advances from here.
                    match.Status = MatchStatus.Completed;
                    ClearSeriesResult(match);
                    match.ScheduledStartTime ??= DateTime.UtcNow;
                    await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);
                    await this.SaveAsync();

                    // Now that the void is committed, advance the surviving opponent(s) through every
                    // match the void forces (winner and loser edges, cascading across rounds / stages).
                    await SettleForcedWalkovers(match.TournamentId);
                }
                finally
                {
                    await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(match.TournamentId);
                }
            }

            // Cache / badge invalidation — mirrors FinalizeMatchResult.
            var affectedUserIds = new HashSet<Guid>();
            if (match.HomeParticipant?.UserId != null) affectedUserIds.Add(match.HomeParticipant.UserId.Value);
            if (match.AwayParticipant?.UserId != null) affectedUserIds.Add(match.AwayParticipant.UserId.Value);

            foreach (var userId in affectedUserIds)
            {
                await UserProfileService.InvalidateResultsAsync(cacheService, userId);
                await this.badgeService.PushAsync(userId);
            }

            await cacheService.RemoveByPatternAsync($"bracket:{match.TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{match.TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{match.TournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{match.TournamentId}:*");

            // Discord-only announcement (no Expo equivalent exists for double walkovers).
            await this.matchNotifier.DoubleWalkover(
                match,
                opponentAdvances: !isGroupMachinery && !isTerminalThirdPlace);
        }

        /// <summary>
        /// Returns the same business-rule error the organizer action would raise when this fixture
        /// cannot be voided. The check-in sweep calls this before claiming the row, so an unsupported
        /// final / play-in / incomplete fixture stays Scheduled and available for manual resolution.
        /// </summary>
        private string? GetDoubleWalkoverValidationError(MatchEntity match)
        {
            var stageType = match.TournamentStage?.Type;
            bool isLeagueOrGroup = stageType == StageType.League || stageType == StageType.GroupStage;
            bool isGroupMachinery = isLeagueOrGroup || stageType == StageType.Swiss;

            // Team tournaments do not support Swiss/play-in sub-matches. Preserve the team-specific
            // error returned by the existing manual action.
            if (match.TeamMatchId.HasValue)
            {
                if (!isLeagueOrGroup && !IsElimination(stageType))
                    return this.LocalizationService["BusinessRule.DoubleWalkoverUnavailable"];
            }
            else
            {
                // A voided play-in match would leave a knockout slot without a qualifier and the
                // bracket draw expects an exact count — the organizer must enter a result instead.
                if (stageType == StageType.PlayIn)
                    return this.LocalizationService["BusinessRule.DoubleWalkoverNotForPlayIn"];

                if (!isGroupMachinery && !IsElimination(stageType))
                    return this.LocalizationService["BusinessRule.DoubleWalkoverEliminationOnly"];
            }

            if (match.Status == MatchStatus.Completed)
                return this.LocalizationService["BusinessRule.MatchAlreadyCompleted"];

            if (match.Status == MatchStatus.NoShow)
                return this.LocalizationService["BusinessRule.MatchClosedNoShow"];

            if (match.HasRecordedPlay || match.ProposedByUserId.HasValue)
                return this.LocalizationService["BusinessRule.MatchHasRecordedPlay"];

            if (!match.HomeParticipantId.HasValue || !match.AwayParticipantId.HasValue)
                return this.LocalizationService["BusinessRule.DoubleWalkoverNeedsBoth"];

            // An elimination match needs somewhere to advance the surviving sibling into. The
            // exception is the third-place play-off: nobody advances from it, so it can close as a
            // no-stats NoShow once neither participant will play. A championship final still stays
            // open because closing it this way would leave the tournament without a champion.
            if (!match.TeamMatchId.HasValue
                && !isGroupMachinery
                && !match.NextMatchId.HasValue
                && !match.NextMatchLoserBracketId.HasValue
                && match.Stage != MatchStage.ThirdPlace)
                return this.LocalizationService["BusinessRule.WalkoverNoNextRound"];

            return null;
        }

        /// <summary>
        /// Ready check, ruled: one side confirmed it was there and the other never did, so the
        /// match is awarded to whoever turned up. System-invoked from the deadline sweep — there is
        /// no HTTP caller to authorize, and the expired deadline is the authority.
        ///
        /// The award goes through the ordinary result path (<see cref="FinalizeMatchResult"/>), so
        /// the bracket advances, standings resync and the tie of a team game re-aggregates exactly
        /// as they would for a played match. It is an ordinary result afterwards too: an organizer
        /// who learns the pair actually played can delete it and enter the real score.
        ///
        /// Returns false when the match slipped out of reach first — a result landed, an organizer
        /// ruled on it, or another instance's sweep got there — so the caller can stay quiet.
        /// </summary>
        public async Task<bool> ApplyCheckInForfeit(Guid matchId, bool homeWins)
        {
            // The sweep rules many matches on one unit of work, and the standings resync of a
            // league / group ruling leaves every participant of that group tracked. Without this
            // the next ruling in the same group throws on "already being tracked" AFTER its claim
            // committed — leaving the fixture Scheduled, ruled, and unreportable forever.
            this.AppUnitOfWork.MatchRepository.DetachAll();

            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId);
            if (match == null) return false;
            if (match.Status != MatchStatus.Scheduled
                || match.HasRecordedPlay
                || match.CheckInResolvedOn.HasValue
                || match.ProposedByUserId.HasValue)
                return false;

            var approvalCtx = await this.AppUnitOfWork.TournamentRepository.GetApprovalContext(match.TournamentId);
            if (approvalCtx?.CanModifyResults != true) return false;

            // Re-read the stamps off the row we just loaded rather than trusting the verdict we
            // were handed: the sweep listed this match a moment ago, and a player who checked in
            // since then must not be forfeited. Awarding a match against someone who did turn up
            // is the one mistake this feature cannot make.
            bool homeIn = match.HomeCheckedInOn.HasValue;
            bool awayIn = match.AwayCheckedInOn.HasValue;
            if (homeIn == awayIn) return false;
            if (homeWins != homeIn) return false;

            // Claim the match before acting, so a failure further down leaves the fixture for the
            // organizer instead of handing out the same win every minute — and so a second
            // instance's sweep can't award it in parallel.
            if (!await ClaimCheckInResolutionAsync(match)) return false;

            var series = BuildForfeitSeries(match, approvalCtx, homeWins);
            await CommitResultAsync(match, series);
            return true;
        }

        /// <summary>
        /// Ready check, ruled the other way: nobody turned up, so the fixture is voided exactly as
        /// the organizer's own double-walkover button would (both out of an elimination, a
        /// no-points NoShow in a league / group / Swiss, a nothing-game inside a team tie).
        /// System-invoked from the sweep; see <see cref="ApplyCheckInForfeit"/> on why the match is
        /// claimed before it is acted on.
        /// </summary>
        public async Task<bool> ApplyCheckInDoubleWalkover(Guid matchId)
        {
            // Same reason as ApplyCheckInForfeit: committed state only, one ruling per sweep tick
            // must not collide with what the previous one left in the tracker.
            this.AppUnitOfWork.MatchRepository.DetachAll();

            var match = await this.AppUnitOfWork.MatchRepository.GetWithStage(matchId);
            if (match == null) return false;
            if (match.Status != MatchStatus.Scheduled
                || match.CheckInResolvedOn.HasValue
                || match.ProposedByUserId.HasValue)
                return false;

            // Same re-read as the forfeit path: somebody arriving between the sweep's query and
            // this call turns "nobody came" into a fixture that still has a live check to run.
            if (match.HomeCheckedInOn.HasValue || match.AwayCheckedInOn.HasValue) return false;

            // Unsupported fixtures (notably play-ins and finals) need an organizer's explicit
            // result. Do not claim them: stamping CheckInResolvedOn here would make the sweep think
            // a verdict landed even though ApplyDoubleWalkoverCore cannot close the match.
            if (GetDoubleWalkoverValidationError(match) != null) return false;

            if (!await ClaimCheckInResolutionAsync(match)) return false;

            await ApplyDoubleWalkoverCore(match);
            return true;
        }

        /// <summary>
        /// Takes ownership of the ruling. The database decides: whoever's conditional update lands
        /// first rules the match, everyone else walks away. The in-memory mirror matters — the
        /// finalize path writes the whole entity back, and would otherwise null the claim it just won.
        /// </summary>
        private async Task<bool> ClaimCheckInResolutionAsync(MatchEntity match)
        {
            var now = DateTime.UtcNow;
            if (!await this.AppUnitOfWork.MatchRepository.TryClaimCheckInResolution(
                    match.Id!.Value, now, match.HomeCheckedInOn.HasValue, match.AwayCheckedInOn.HasValue))
                return false;

            match.CheckInResolvedOn = now;
            return true;
        }

        /// <summary>
        /// The scoreline a forfeit is recorded as: the minimum number of games the winner needs,
        /// each 1-0. A Bo1 reads 1-0, a Bo3 2-0, a Bo5 3-0 — the convention players already expect
        /// from a walkover, and honest arithmetic rather than a fixed number that would invent
        /// games a Bo1 never had. Total-score tournaments need every game of the series to settle
        /// it (a series is only over there once it is fully played), so those get the full Best-of.
        /// </summary>
        private static SubmittedSeries BuildForfeitSeries(MatchEntity match, TournamentApprovalContext approvalCtx, bool homeWins)
        {
            var condition = approvalCtx.SeriesWinCondition;
            var bestOf = SeriesEvaluator.BestOfFor(match, approvalCtx);
            var tiebreakBestOf = SeriesEvaluator.TiebreakBestOfFor(match, approvalCtx);

            int gamesToWrite = bestOf <= 1 || condition == TeamWinCondition.AggregateScore
                ? bestOf
                : bestOf / 2 + 1;

            var games = Enumerable.Range(0, gamesToWrite)
                .Select(_ => new SeriesGame
                {
                    HomeScore = homeWins ? 1 : 0,
                    AwayScore = homeWins ? 0 : 1,
                    SeriesNumber = 1
                })
                .ToList();

            return new SubmittedSeries
            {
                Games = games,
                Outcome = SeriesEvaluator.Evaluate(games, condition, bestOf, tiebreakBestOf),
                BestOf = bestOf,
                TiebreakBestOf = tiebreakBestOf,
                Condition = condition,
                // A forfeit is decided by definition: there is nothing here that could finish level
                // and ask for a tiebreak.
                AllowsTieBreak = false,
            };
        }

        // Group-machinery double forfeit (League / GroupStage / Swiss): the fixture closes as
        // NoShow — an explicit "administratively closed, nobody played" signal. Deliberately NOT
        // the elimination path's Completed-with-no-winner: ResyncSoloLeagueStatistics scores a
        // completed no-winner match as a DRAW (a point each), and a double no-show must award
        // nothing. In the table a NoShow row is a fixture both sides LOST — played, no points, no
        // goals (see ApplyDoubleNoShowStats) — so nobody is left a match short of the rest of the
        // group. It still registers the pairing for Swiss rematch avoidance and counts as terminal
        // for round-completeness — so the round unlocks / pairs / completes exactly as if the
        // fixture had been played. Undo: delete-result reopens it, or a late real result simply
        // overwrites it through the normal report path; both re-derive the table.
        private async Task ApplyGroupNoShowWalkover(MatchEntity match)
        {
            // Serialised per tournament like FinalizeMatchResult — the advancement hooks below are
            // check-then-act over the whole round and must not race a concurrent result report.
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(match.TournamentId);
            try
            {
                match = await ReloadForWalkoverAsync(match);

                match.Status = MatchStatus.NoShow;
                ClearSeriesResult(match);
                match.ScheduledStartTime ??= DateTime.UtcNow;
                await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);

                // Both sides take the fixture as a loss — re-derive the table, exactly as a
                // reported result does, and commit it with the match.
                await ResyncSoloLeagueStatistics(match);
                await this.SaveAsync();

                // The closed fixture may have been the round's (or the competition's) last open
                // one — run the same advancement hooks a reported result runs.
                if (match.TournamentStage?.Type == StageType.Swiss)
                {
                    await CheckAndAdvanceSwissStage(match);
                }
                else if (match.TournamentStage?.Type == StageType.GroupStage)
                {
                    await CheckAndAdvanceGroupStage(match.TournamentId, match.TournamentStageId!.Value);
                    await CheckAndUnlockNextRound(match.TournamentId, match.TournamentStageId!.Value, match.RoundNumber ?? 1);
                }
                else
                {
                    await CheckAndCompleteLeague(match.TournamentId);
                    await CheckAndUnlockNextRound(match.TournamentId, match.TournamentStageId!.Value, match.RoundNumber ?? 1);
                }
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(match.TournamentId);
            }
        }

        // A third-place play-off is terminal but does not decide the champion. When neither side
        // will play it, close it as NoShow (rather than Completed-with-no-winner, which profile
        // statistics interpret as a draw), then finish the tournament from the already-decided
        // championship final. The all-matches check keeps this safe if another fixture is still open.
        private async Task ApplyTerminalThirdPlaceNoShow(MatchEntity match)
        {
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(match.TournamentId);
            try
            {
                match = await ReloadForWalkoverAsync(match);

                match.Status = MatchStatus.NoShow;
                ClearSeriesResult(match);
                match.ScheduledStartTime ??= DateTime.UtcNow;
                await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);
                await this.SaveAsync();

                if (!await this.AppUnitOfWork.MatchRepository.AreAllMatchesFinishedInTournament(match.TournamentId))
                    return;

                var stageMatches = await this.AppUnitOfWork.MatchRepository.GetByStageId(match.TournamentStageId!.Value);
                var finalMatch = stageMatches.FirstOrDefault(m => m.Stage == MatchStage.Final);
                if (finalMatch?.Status != MatchStatus.Completed || !finalMatch.WinnerParticipantId.HasValue)
                    return;

                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(match.TournamentId);
                bool wasCompleted = tournament.Status == TournamentStatus.Completed;

                tournament.WinnerUserId = await ResolveParticipantUserId(finalMatch.WinnerParticipantId);
                tournament.Status = TournamentStatus.Completed;
                tournament.EndedOn ??= DateTime.UtcNow;
                await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                await this.SaveAsync();

                if (!wasCompleted)
                {
                    await this.hubActivityService.LogActivity(
                        tournament.HubId!.Value,
                        tournament.Id!.Value,
                        HubActivityType.TournamentCompleted);
                    await NotifyTournamentWinnerAsync(tournament);
                    await this.tournamentNotifier.TournamentFinished(tournament);
                }
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(match.TournamentId);
            }
        }

        // Double walkover for one game of a team tie: neither player showed, so the game closes as
        // NoShow — no winner, no score, contributing nothing to the tie's aggregation. The parent
        // team match re-aggregates the moment every game is terminal (Completed or NoShow): with at
        // least one game actually played the tie resolves from the played games alone (winner, draw
        // or tie-break per the win condition); with NO game played the whole tie is voided — see
        // ProcessTeamMatchResultInner. Undo: delete-result on the game reopens it (and the tie).
        private async Task ApplyTeamSubMatchWalkover(MatchEntity match)
        {
            var stageType = match.TournamentStage?.Type;
            bool isLeagueOrGroup = stageType == StageType.League || stageType == StageType.GroupStage;

            // Team tournaments only run league / groups / elimination; refuse anything else
            // (a hypothetical team play-in slot must always produce a qualifier, like solo).
            if (!isLeagueOrGroup && !IsElimination(stageType))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.DoubleWalkoverUnavailable"]);

            if (match.Status == MatchStatus.Completed)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchAlreadyCompleted"]);

            if (match.Status == MatchStatus.NoShow)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchClosedNoShow"]);

            if (!match.HomeParticipantId.HasValue || !match.AwayParticipantId.HasValue)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.DoubleWalkoverNeedsBoth"]);

            // Serialised per tournament, exactly like FinalizeMatchResult: the aggregation (and the
            // settle pass it may trigger) is check-then-act over many rows and must not race a
            // concurrent result report.
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(match.TournamentId);
            try
            {
                match = await ReloadForWalkoverAsync(match);

                match.Status = MatchStatus.NoShow;
                ClearSeriesResult(match);
                match.ScheduledStartTime ??= DateTime.UtcNow;
                await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);
                await this.SaveAsync();

                // Mirror FinalizeMatchResult's team branches: re-aggregate the parent (a no-op until
                // every game is terminal), and in group machinery let the round unlock / complete
                // exactly as if the game had been played.
                await ProcessTeamMatchResult(match);
                if (isLeagueOrGroup)
                    await CheckAndUnlockNextRound(match.TournamentId, match.TournamentStageId!.Value, match.RoundNumber ?? 1);
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(match.TournamentId);
            }

            // Cache / badge invalidation — sub players live on HomeUserId/AwayUserId (the participant
            // rows belong to the teams); roster members' stats can change when the tie completes.
            var affectedUserIds = new HashSet<Guid>();
            if (match.HomeUserId.HasValue) affectedUserIds.Add(match.HomeUserId.Value);
            if (match.AwayUserId.HasValue) affectedUserIds.Add(match.AwayUserId.Value);

            if (match.HomeParticipant?.Team?.Members != null)
                foreach (var m in match.HomeParticipant.Team.Members.Where(m => m.UserId.HasValue))
                    affectedUserIds.Add(m.UserId!.Value);

            if (match.AwayParticipant?.Team?.Members != null)
                foreach (var m in match.AwayParticipant.Team.Members.Where(m => m.UserId.HasValue))
                    affectedUserIds.Add(m.UserId!.Value);

            foreach (var userId in affectedUserIds)
            {
                await UserProfileService.InvalidateResultsAsync(cacheService, userId);
                await this.badgeService.PushAsync(userId);
            }

            await cacheService.RemoveByPatternAsync($"bracket:{match.TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{match.TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{match.TournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{match.TournamentId}:*");
            await cacheService.RemoveAsync($"tournament:{match.TournamentId}");

            // Discord-only, "closed with nothing awarded" copy — a single game of a tie never
            // advances anyone by itself (the names resolve to the two teams).
            await this.matchNotifier.DoubleWalkover(match, opponentAdvances: false);
        }

        /// <summary>
        /// Round-wide sibling of <see cref="ApplyDoubleWalkover"/>: closes EVERY fixture of one round
        /// that is still owed, in a single pass. This is the organizer action for a deadline that has
        /// come and gone with ten — or a hundred — fixtures never played; the alternative is opening
        /// each one by hand. A round is scoped to its stage, so Winners-Bracket round 2 and
        /// Losers-Bracket round 2 are different rounds.
        /// <para>
        /// Semantically identical to applying <see cref="ApplyDoubleWalkover"/> to each qualifying
        /// fixture: League / GroupStage / Swiss rows close as <see cref="MatchStatus.NoShow"/> (nothing
        /// awarded to either side) and elimination rows close Completed-with-no-winner so the surviving
        /// opponent advances. What differs is the tail: the advancement hooks and the cache / badge
        /// invalidation run ONCE for the whole round rather than once per fixture — nineteen closed
        /// fixtures must not mean nineteen bracket settle passes.
        /// </para>
        /// <para>
        /// SOLO tournaments only. A team fixture is a tie of several games, each closable on its own,
        /// and voiding a whole tie in bulk is a different decision from voiding a solo match — the
        /// organizer does those game by game through <see cref="ApplyDoubleWalkover"/>. Team games in
        /// the round are left untouched and reported as skipped.
        /// </para>
        /// Deliberately left open, and counted in <see cref="RoundWalkoverResultDto.Skipped"/>:
        /// <list type="bullet">
        /// <item>a fixture carrying a pending result proposal, or parked in TieBreakRequired — a result
        /// WAS reported there, so it is the organizer's to approve, reject or resolve; a bulk action
        /// must never silently throw one away;</item>
        /// <item>a bracket slot still missing a side — nobody to forfeit;</item>
        /// <item>every game of a team tie — see above;</item>
        /// <item>an elimination fixture with no downstream (the final) — a walkover there would advance
        /// nobody, the same guard the single-match action applies.</item>
        /// </list>
        /// Caller must be able to manage the tournament; play-in stages are rejected outright, exactly
        /// as they are for a single walkover.
        /// </summary>
        public async Task<RoundWalkoverResultDto> ApplyRoundWalkover(Guid stageId, int roundNumber)
        {
            var stage = await this.AppUnitOfWork.TournamentStageRepository.GetById(stageId);
            var tournamentId = stage?.TournamentId
                ?? throw new BusinessRuleException(this.LocalizationService["BusinessRule.RoundNotFound"]);

            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            if (!await this.tournamentAuth.CanManageTournamentAsync(tournamentId, currentUser))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.OnlyStaffDoubleWalkover"]);

            // A voided play-in match would leave a knockout slot without a qualifier.
            if (stage!.Type == StageType.PlayIn)
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.DoubleWalkoverNotForPlayIn"]);

            bool isGroupMachinery = stage.Type == StageType.League
                || stage.Type == StageType.GroupStage
                || stage.Type == StageType.Swiss;

            if (!isGroupMachinery && !IsElimination(stage.Type))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.DoubleWalkoverEliminationOnly"]);

            // Determine eligibility only after any earlier result writer has committed and released
            // the lock. An unplayed fixture from a pre-lock snapshot may now carry a real score.
            List<MatchEntity> eligible;
            RoundWalkoverResultDto result;
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(tournamentId);
            try
            {
                await EnsureTournamentStillRunningAsync(tournamentId);

                // Committed state only: the tracker may still hold instances from an earlier call on this
                // unit of work, and every row below is about to be attached and rewritten.
                this.AppUnitOfWork.MatchRepository.DetachAll();
                var roundMatches = await this.AppUnitOfWork.MatchRepository
                    .GetByStageAndRoundWithParticipants(stageId, roundNumber);

                var open = roundMatches
                    .Where(m => m.Status != MatchStatus.Completed && m.Status != MatchStatus.NoShow)
                    .ToList();
                eligible = open.Where(m => IsRoundWalkoverCandidate(m, isGroupMachinery)).ToList();

                // Skipped counts what the organizer SEES, so the games of an untouched team tie collapse
                // back into the one fixture they belong to.
                var closedIds = eligible.Select(m => m.Id!.Value).ToHashSet();
                result = new RoundWalkoverResultDto
                {
                    Closed = eligible.Count,
                    Skipped = open.Where(m => !closedIds.Contains(m.Id!.Value))
                        .Select(m => m.TeamMatchId ?? m.Id!.Value)
                        .Distinct()
                        .Count(),
                };

                if (eligible.Count == 0) return result;

                foreach (var match in eligible)
                {
                    // Elimination rows close Completed-with-no-winner — the "dead feeder" signal
                    // SettleForcedWalkovers reads. Group machinery closes NoShow, which awards
                    // nothing; a completed no-winner row would score as a DRAW in the standings
                    // resync (see ApplyGroupNoShowWalkover).
                    match.Status = isGroupMachinery ? MatchStatus.NoShow : MatchStatus.Completed;
                    ClearSeriesResult(match);
                    match.ScheduledStartTime ??= DateTime.UtcNow;
                    await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);
                }

                await this.SaveAsync();

                // Swiss pairs its next round off one closed match. Captured before the detach,
                // which drops the instances the loop attached so every hook below reads committed
                // state through its own query.
                var anchor = eligible[0];
                this.AppUnitOfWork.MatchRepository.DetachAll();

                // The same advancement hooks a single walkover runs — once, for the whole round.
                if (isGroupMachinery)
                {
                    // Both sides of every closed fixture take it as a loss. The rows are committed,
                    // so each touched group (or the one league / Swiss table) is re-derived once
                    // from the Match table — before the hooks, which rank and pair off it.
                    foreach (var groupId in eligible.Select(m => m.TournamentGroupId).Distinct().ToList())
                        await ResyncSoloLeagueStatistics(tournamentId, stageId, groupId, current: null);

                    await this.SaveAsync();
                    this.AppUnitOfWork.MatchRepository.DetachAll();

                    if (stage.Type == StageType.Swiss)
                    {
                        await CheckAndAdvanceSwissStage(anchor);
                    }
                    else
                    {
                        if (stage.Type == StageType.GroupStage)
                            await CheckAndAdvanceGroupStage(tournamentId, stageId);
                        else
                            await CheckAndCompleteLeague(tournamentId);

                        await CheckAndUnlockNextRound(tournamentId, stageId, roundNumber);
                    }
                }
                else
                {
                    // Advance every survivor the voids force, cascading across rounds and stages.
                    await SettleForcedWalkovers(tournamentId);
                }
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(tournamentId);
            }

            // Cache / badge invalidation — the same set the single-match walkover clears, once for the
            // whole round. The rows are detached by now, but their loaded sides are still in memory.
            var affectedUserIds = new HashSet<Guid>();
            foreach (var match in eligible)
            {
                if (match.HomeParticipant?.UserId != null) affectedUserIds.Add(match.HomeParticipant.UserId.Value);
                if (match.AwayParticipant?.UserId != null) affectedUserIds.Add(match.AwayParticipant.UserId.Value);
            }

            foreach (var userId in affectedUserIds)
            {
                await UserProfileService.InvalidateResultsAsync(cacheService, userId);
                await this.badgeService.PushAsync(userId);
            }

            await cacheService.RemoveByPatternAsync($"bracket:{tournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentId}:*");
            await cacheService.RemoveAsync($"tournament:{tournamentId}");

            return result;
        }

        // The per-match gate ApplyDoubleWalkover applies, minus what the round-level caller has already
        // checked (stage type, permission). A fixture qualifies only when NOTHING has been reported on
        // it: a pending proposal or a TieBreakRequired parking slot means a result exists, and closing
        // it in bulk would throw away a played series behind the organizer's back.
        private bool IsRoundWalkoverCandidate(MatchEntity match, bool isGroupMachinery)
        {
            if (match.Status == MatchStatus.Completed || match.Status == MatchStatus.NoShow) return false;
            if (match.HasRecordedPlay) return false;
            if (match.ProposedByUserId.HasValue) return false;
            if (!match.HomeParticipantId.HasValue || !match.AwayParticipantId.HasValue) return false;

            // Solo only: a team game is one of several in a tie, and voiding a whole tie in bulk is
            // the organizer's call to make game by game through the single-match action.
            if (match.TeamMatchId.HasValue) return false;

            // Elimination: the surviving opponent needs somewhere to advance into. A final has
            // nowhere, so it stays open — the same guard the single-match action applies.
            return isGroupMachinery || match.NextMatchId.HasValue || match.NextMatchLoserBracketId.HasValue;
        }

        /// <summary>
        /// Settles every elimination match whose outcome is now forced by a "dead feeder" — a
        /// Completed-with-no-winner match (a double walkover, or a void left by an upstream one).
        /// A match is forced when its empty slot(s) have no live feeder left to fill them:
        /// <list type="bullet">
        /// <item>one participant present, no live feeder for the other slot → that participant wins by
        /// walkover and is advanced (via the shared terminal / Grand-Final logic);</item>
        /// <item>no participant, no live feeder → the match is itself void.</item>
        /// </list>
        /// Runs as a fixpoint over freshly-committed state: each settle is saved before the next scan,
        /// so the cascade (winner edges, loser-bracket drops, voids — across rounds and stages) reads a
        /// consistent bracket and never relies on the repository's no-tracking snapshots being in sync.
        /// Idempotent: a tournament with no dead feeders settles nothing. Caller holds the advancement lock.
        /// </summary>
        private async Task SettleForcedWalkovers(Guid tournamentId)
        {
            // Bounded by the match count; each productive pass marks one more match Completed. Each
            // pass reloads committed state, so the change tracker is cleared first (and after every
            // save) to drop the caller's / the previous pass's instances and avoid identity collisions.
            for (int guard = 0; guard < 1000; guard++)
            {
                this.AppUnitOfWork.MatchRepository.DetachAll();
                var all = await this.AppUnitOfWork.MatchRepository.GetAllByTournamentId(tournamentId);
                if (!await SettleOneForcedWalkover(all)) break;
            }
        }

        // Finds and settles a single forced match, saving the change. Returns false when none remain.
        private async Task<bool> SettleOneForcedWalkover(List<MatchEntity> all)
        {
            foreach (var n in all)
            {
                // Team sub-matches advance through the TeamMatch flow, not these Next* links.
                if (n.Status == MatchStatus.Completed || n.TeamMatchId.HasValue) continue;

                int filled = (n.HomeParticipantId.HasValue ? 1 : 0) + (n.AwayParticipantId.HasValue ? 1 : 0);
                if (filled == 2) continue;                  // a real match still to be played
                if (LiveFeederCount(n, all) > 0) continue;  // an opponent can still arrive — wait

                if (filled == 0)
                {
                    // No one is coming from either side → the match is void; mark it and let the next
                    // pass propagate the emptiness onward.
                    n.Status = MatchStatus.Completed;
                    n.WinnerParticipantId = null;
                    await this.AppUnitOfWork.MatchRepository.UpdateEntity(n, this.UserContextReader);
                    await this.SaveAsync();
                    return true;
                }

                // Exactly one participant and no opponent will ever arrive → walkover.
                Guid winnerId = n.HomeParticipantId ?? n.AwayParticipantId!.Value;
                Guid? winnerUserId = await ResolveParticipantUserId(winnerId);

                n.WinnerParticipantId = winnerId;
                n.Status = MatchStatus.Completed;
                await this.AppUnitOfWork.MatchRepository.UpdateEntity(n, this.UserContextReader);

                // Advance through the shared path (next-slot placement, Grand Final, tournament
                // completion). A walkover has no loser, so nothing drops to the loser bracket; the next
                // pass picks up any match that this one's missing loser now leaves forced.
                MatchEntity? nNext = n.NextMatchId.HasValue
                    ? all.FirstOrDefault(m => m.Id == n.NextMatchId.Value)
                    : null;
                await AdvanceWinnerToNextMatch(n, winnerId, winnerUserId, nNext);
                await this.SaveAsync();
                return true;
            }

            return false;
        }

        // Count of feeders that will still deliver a participant into <paramref name="n"/>: any
        // not-yet-Completed match pointing here on its winner edge (NextMatchId) or loser edge
        // (NextMatchLoserBracketId). Completed feeders have already deposited (or are dead ends and
        // never will), so they don't count.
        private static int LiveFeederCount(MatchEntity n, List<MatchEntity> all)
            => all.Count(f => f.Id != n.Id
                && f.Status != MatchStatus.Completed
                && (f.NextMatchId == n.Id || f.NextMatchLoserBracketId == n.Id));

        /// <summary>
        /// Team mirror of <see cref="SettleForcedWalkovers"/>: settles every team match whose outcome
        /// is forced by a dead feeder — a Completed team match with no winner (an all-walkover void,
        /// or a void left by an upstream one). One team present + no live feeder for the other slot →
        /// that team wins by walkover and advances through the shared downstream path; no team + no
        /// live feeders → the match is itself void. Settled walkovers never get sub-matches — they
        /// close directly, like generation-time byes. Fixpoint over freshly-committed state;
        /// idempotent; caller holds the advancement lock.
        /// </summary>
        private async Task SettleForcedTeamWalkovers(Guid tournamentId)
        {
            // Bounded by the team-match count; each productive pass marks one more match Completed.
            // DetachAll clears the WHOLE change tracker (matches, team matches, tournament) so each
            // pass reloads committed state without identity collisions.
            for (int guard = 0; guard < 1000; guard++)
            {
                this.AppUnitOfWork.MatchRepository.DetachAll();
                var all = await this.AppUnitOfWork.TeamMatchRepository.GetByTournamentId(tournamentId);
                if (!await SettleOneForcedTeamWalkover(all)) break;
            }
        }

        // Finds and settles a single forced team match, saving the change. Returns false when none remain.
        private async Task<bool> SettleOneForcedTeamWalkover(List<TeamMatchEntity> all)
        {
            foreach (var n in all)
            {
                if (n.Status == TeamMatchStatus.Completed) continue;

                // TieBreakRequired / Processing ties always have both teams — skipped here.
                int filled = (n.HomeTeamParticipantId.HasValue ? 1 : 0) + (n.AwayTeamParticipantId.HasValue ? 1 : 0);
                if (filled == 2) continue;                      // a real tie still to be played
                if (LiveTeamFeederCount(n, all) > 0) continue;  // an opponent can still arrive — wait

                if (filled == 0)
                {
                    // No one is coming from either side → the match is void; mark it and let the
                    // next pass propagate the emptiness onward.
                    n.Status = TeamMatchStatus.Completed;
                    n.WinnerTeamParticipantId = null;
                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(n, this.UserContextReader);
                    await this.SaveAsync();
                    return true;
                }

                // Exactly one team and no opponent will ever arrive → walkover.
                var winnerId = n.HomeTeamParticipantId ?? n.AwayTeamParticipantId!.Value;
                n.WinnerTeamParticipantId = winnerId;
                n.Status = TeamMatchStatus.Completed;
                await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(n, this.UserContextReader);

                // Advance through the shared path (next-slot placement, Grand Final, tournament
                // completion). A walkover has no loser, so nothing drops to the loser bracket; the
                // next pass picks up any match this one's missing loser now leaves forced.
                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(n.TournamentId);
                await AdvanceTeamMatchDownstream(tournament, n, winnerId);
                await this.SaveAsync();
                return true;
            }

            return false;
        }

        // Count of feeders that will still deliver a team into <paramref name="n"/>: any
        // not-yet-Completed team match pointing here on its winner or loser edge. Completed feeders
        // have already deposited (or are dead ends and never will), so they don't count.
        private static int LiveTeamFeederCount(TeamMatchEntity n, List<TeamMatchEntity> all)
            => all.Count(f => f.Id != n.Id
                && f.Status != TeamMatchStatus.Completed
                && (f.NextTeamMatchId == n.Id || f.NextTeamMatchLoserBracketId == n.Id));

        private async Task FinalizeMatchResult(
            MatchEntity match,
            MatchEntity? nextMatch,
            MatchEntity? loserBracketMatch,
            SubmittedSeries series)
        {
            int homeScore = series.HomeScore;
            int awayScore = series.AwayScore;

            bool playedBefore = match.WinnerParticipantId.HasValue || match.HasRecordedPlay;
            ApplySeriesToMatch(match, series);
            match.Status = MatchStatus.Completed;
            StampSoloPlayedBy(match, playedBefore);

            // Result entered straight through the bracket without ever scheduling — stamp the
            // entry time so the match doesn't show without a date. A real scheduled time is kept.
            match.ScheduledStartTime ??= DateTime.UtcNow;

            // Clear any proposal — the result is now official.
            ClearProposal(match);

            // 3. Determine Winner
            Guid? winnerParticipientId = null;
            Guid? winnerUserId = null;

            if (homeScore > awayScore)
            {
                winnerParticipientId = match.HomeParticipantId;
                winnerUserId = match.HomeParticipant!.UserId;
            }
            else if (awayScore > homeScore)
            {
                winnerParticipientId = match.AwayParticipantId;
                winnerUserId = match.AwayParticipant!.UserId;
            }

            match.WinnerParticipantId = winnerParticipientId;

            Guid? loserParticipantId = null;
            if (winnerParticipientId.HasValue)
            {
                loserParticipantId = winnerParticipientId.Value == match.HomeParticipantId
                    ? match.AwayParticipantId
                    : match.HomeParticipantId;
            }

            // 4. Update match entity
            await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);

            if (match.TournamentStage?.Type == StageType.League || match.TournamentStage?.Type == StageType.GroupStage
                || match.TournamentStage?.Type == StageType.Swiss)
            {
                if (match.TeamMatchId.HasValue)
                {
                    // Team sub-match: defer participant stats to team-match completion in ProcessTeamMatchResult
                    await this.SaveAsync();
                    await ProcessTeamMatchResult(match);
                    await CheckAndUnlockNextRound(match.TournamentId, match.TournamentStageId!.Value, match.RoundNumber ?? 1);
                }
                else
                {
                    // Single source of truth: derive participant stats from the Match table.
                    // Replaces the increment/revert pattern, which drifted under concurrent updates
                    // or any path that applied/reverted inconsistently. Idempotent by construction.
                    await ResyncSoloLeagueStatistics(match);
                    await this.SaveAsync();

                    if (match.TournamentStage?.Type == StageType.GroupStage)
                    {
                        await CheckAndAdvanceGroupStage(match.TournamentId, match.TournamentStageId!.Value);
                        await CheckAndUnlockNextRound(match.TournamentId, match.TournamentStageId!.Value, match.RoundNumber ?? 1);
                    }
                    if (match.TournamentStage?.Type == StageType.League)
                    {
                        await CheckAndCompleteLeague(match.TournamentId);
                        await CheckAndUnlockNextRound(match.TournamentId, match.TournamentStageId!.Value, match.RoundNumber ?? 1);
                    }
                    if (match.TournamentStage?.Type == StageType.Swiss)
                    {
                        // Swiss rounds don't pre-exist, so there is no CheckAndUnlockNextRound here —
                        // the next round is paired and opened by the advance itself.
                        await CheckAndAdvanceSwissStage(match);
                    }
                }
            }
            else if (IsElimination(match.TournamentStage?.Type))
            {
                if (match.TeamMatchId.HasValue)
                {
                    // Persist the sub-match result before reading team match state
                    await this.SaveAsync();
                    await ProcessTeamMatchResult(match);
                }
                else
                {
                    // Solo elimination
                    if (winnerParticipientId == null)
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.NoDrawsInElimination"]);

                    await AdvanceWinnerToNextMatch(match, winnerParticipientId.Value, winnerUserId, nextMatch);

                    if (loserBracketMatch != null && loserParticipantId.HasValue)
                        await AdvanceLoserToThirdPlace(match, loserParticipantId.Value, loserBracketMatch);

                    await this.SaveAsync();

                    // Swiss play-in: once the round is fully played, draw the knockout bracket
                    // from the direct berths + play-in winners.
                    if (match.TournamentStage?.Type == StageType.PlayIn)
                        await CheckAndAdvancePlayInStage(match);

                    // If this result placed a participant opposite a slot whose feeder was earlier
                    // double-walkover'd, that participant now advances by walkover. No-op unless a
                    // dead feeder exists. Runs last, on committed state (it clears the change tracker).
                    await SettleForcedWalkovers(match.TournamentId);
                }
            }
        }

        private async Task PublishFinalResultAsync(MatchEntity match, bool hadProposal)
        {
            var tournamentId = match.TournamentId;
            // Include the actual players even if they are no longer on the current roster.
            var affectedUserIds = new HashSet<Guid>();
            if (match.HomeUserId.HasValue) affectedUserIds.Add(match.HomeUserId.Value);
            if (match.AwayUserId.HasValue) affectedUserIds.Add(match.AwayUserId.Value);
            if (match.HomeParticipant?.UserId != null) affectedUserIds.Add(match.HomeParticipant.UserId.Value);
            if (match.AwayParticipant?.UserId != null) affectedUserIds.Add(match.AwayParticipant.UserId.Value);

            if (match.HomeParticipant?.Team?.Members != null)
                foreach (var m in match.HomeParticipant.Team.Members.Where(m => m.UserId.HasValue))
                    affectedUserIds.Add(m.UserId!.Value);

            if (match.AwayParticipant?.Team?.Members != null)
                foreach (var m in match.AwayParticipant.Team.Members.Where(m => m.UserId.HasValue))
                    affectedUserIds.Add(m.UserId!.Value);

            foreach (var userId in affectedUserIds)
                await UserProfileService.InvalidateResultsAsync(cacheService, userId);

            // Result is now official → any "result to confirm" badge on these participants
            // clears, and the schedule badge may change. Refresh both sides live.
            foreach (var userId in affectedUserIds)
                await this.badgeService.PushAsync(userId);

            await cacheService.RemoveByPatternAsync($"bracket:{tournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentId}:*");

            // Approving (or a privileged result overriding) a proposal removes it from the
            // managers' pending-approvals count, but the pushes above only reach the match
            // participants — an organizer who isn't playing kept a stale bracket-tab pill
            // until the next full refetch. Push the managers too.
            if (hadProposal)
                await this.badgeService.PushToTournamentManagersAsync(tournamentId);
        }

        private async Task SaveProposal(
            MatchEntity match,
            SubmittedSeries series,
            TokenUserInfo currentUser,
            bool requireMatchCheckIn)
        {
            // A proposal in approval mode is two-sided once the opponent confirms it, so the ready
            // check must no longer auto-rule the fixture while that confirmation is pending. Store
            // the proposal and marker atomically against the sweep: whichever update reaches the row
            // first wins. This path also upgrades a proposal filed before the window opened: once
            // edited inside the window it claims the marker with the same conditional write.
            // Only once the ready-check window is actually open. Without this condition a proposal
            // filed hours before kick-off still stamped CheckInResolvedOn, and because the caller's
            // CheckInRequiredToPropose guard is itself gated on the window being open, nothing stopped
            // a player who had no intention of turning up from filing one early. The marker then locked
            // the opponent out of checking in at all (MatchService throws CheckInClosed on it), and
            // rejecting the proposal did not undo it — ClearProposal only clears the four proposal
            // columns — so the sweep's "CheckInResolvedOn == null" filter dropped the fixture for good
            // and the no-show dodged the forfeit. Before the window there is no ready check to close,
            // so the proposal takes the ordinary path below.
            //
            // Both writes are serialised with a bracket swap and re-checked under the lock, like
            // FinalizeMatchResult: a proposal must not land on a fixture whose players were swapped
            // while this request was running.
            await this.AppUnitOfWork.TournamentRepository.AcquireAdvancementLock(match.TournamentId);
            try
            {
                var committed = await EnsureParticipantsUnchangedAsync(match);

                // A report that is already waiting belongs to whoever filed it: they may amend it, the
                // other side confirms or rejects it. Without this the opponent's own report — sent from
                // a screen opened before the first one landed, or in the same second — silently replaced
                // it and swapped the roles: the first reporter kept seeing "waiting for the opponent",
                // the second now saw the same, and neither had anything left to confirm. Read under the
                // lock, so two reports racing for an open match cannot both get through.
                if (committed.ProposedByUserId.HasValue && committed.ProposedByUserId.Value != currentUser.UserId)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.OpponentAlreadyReported"]);

                // A result confirmed (or a level series parked for its tiebreak) while this request
                // waited is recorded play. A kick-off agreed in the meantime is not: that changes only
                // Pending to Scheduled, and the write below leaves the schedule alone.
                if (IsFinished(committed.Status))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchAlreadyCompleted"]);
                if (committed.Status != match.Status
                    && (committed.Status == MatchStatus.TieBreakRequired || match.Status == MatchStatus.TieBreakRequired))
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);
                await EnsureInheritedFormatUnchangedAsync(match, series);

                match.ProposedHomeScore = series.HomeScore;
                match.ProposedAwayScore = series.AwayScore;
                // The whole series travels with the proposal, so approving replays exactly what the
                // participant reported instead of re-deriving a headline score into a single game.
                match.ProposedGames = series.Games;
                match.ProposedByUserId = currentUser.UserId;

                if (requireMatchCheckIn
                    && match.Status == MatchStatus.Scheduled
                    && match.ScheduledStartTime.HasValue
                    && DateTime.UtcNow >= MatchCheckInRules.OpensAt(match.ScheduledStartTime.Value)
                    && !match.CheckInResolvedOn.HasValue)
                {
                    DateTime resolvedOn = DateTime.UtcNow;
                    bool proposalSaved = await this.AppUnitOfWork.MatchRepository.TrySaveCheckInProposal(
                        match.Id!.Value,
                        series.HomeScore,
                        series.AwayScore,
                        match.ProposedGamesJson,
                        currentUser.UserId,
                        resolvedOn);

                    if (!proposalSaved)
                    {
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.CheckInClosed"]);
                    }

                    // ExecuteUpdate bypasses this context's tracker; mirror audit values used by callers.
                    match.CheckInResolvedOn = resolvedOn;
                    match.ModifiedOn = resolvedOn;
                    match.ModifiedBy = currentUser.UserId;
                }
                else
                {
                    DateTime savedOn = DateTime.UtcNow;
                    if (!await this.AppUnitOfWork.MatchRepository.TrySaveProposal(
                            match.Id!.Value,
                            series.HomeScore,
                            series.AwayScore,
                            match.ProposedGamesJson,
                            currentUser.UserId,
                            savedOn))
                        throw await UndecidedMatchLostAsync(match.Id.Value, "BusinessRule.OpponentAlreadyReported");

                    match.ModifiedOn = savedOn;
                    match.ModifiedBy = currentUser.UserId;
                }
            }
            finally
            {
                await this.AppUnitOfWork.TournamentRepository.ReleaseAdvancementLock(match.TournamentId);
            }

            await PublishProposalSavedAsync(match, currentUser);
        }

        private async Task PublishProposalSavedAsync(MatchEntity match, TokenUserInfo currentUser)
        {
            await cacheService.RemoveByPatternAsync($"bracket:{match.TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{match.TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{match.TournamentId}");

            // The opponent now has a result waiting for them — bump their badge and push.
            await NotifyResultProposedAsync(match, currentUser);

            // A new proposal enters the managers' pending-approvals count the moment it's saved —
            // push them too so the bracket-tab pill appears without waiting for a refetch.
            await this.badgeService.PushToTournamentManagersAsync(match.TournamentId);
        }

        // Notifies the participant who did NOT propose the result that one is awaiting their
        // confirmation. Badge bump first (works even without a push token), then a fire-and-forget
        // push with already-resolved data so the background send never touches this DbContext.
        private async Task NotifyResultProposedAsync(MatchEntity match, TokenUserInfo proposer)
        {
            var homeUserId = match.HomeUserId ?? match.HomeParticipant?.UserId;
            var awayUserId = match.AwayUserId ?? match.AwayParticipant?.UserId;

            Guid? opponentUserId =
                homeUserId == proposer.UserId ? awayUserId :
                awayUserId == proposer.UserId ? homeUserId : null;

            if (opponentUserId == null) return;

            await this.badgeService.PushAsync(opponentUserId.Value);

            var opponent = await this.AppUnitOfWork.UserRepository.GetById(opponentUserId.Value);
            if (opponent == null) return;

            var matchId = match.Id!.Value;
            var proposerName = proposer.Username;

            // Sent even without a push token: the opponent still gets it in their inbox.
            var recipient = PushRecipient.ForUser(opponentUserId.Value, opponent.PushToken, opponent.Language);
            _ = Task.Run(async () =>
            {
                try
                {
                    await notificationService.SendLocalizedToOneAsync(
                        recipient,
                        PushText.FromKey("Push.ResultToConfirm.Title"),
                        PushText.FromKey("Push.ResultToConfirm.Body", proposerName),
                        new { matchId = matchId.ToString(), type = "resultProposed" });
                }
                catch { /* fire-and-forget */ }
            });

            // Additive Discord DM (push stays the primary channel).
            if (opponent.DiscordDmEnabled)
            {
                this.discordDmService.SendDmInBackground(
                    opponent.DiscordUserId,
                    $"⚠️ **{proposerName}** reported a result for your match — confirm or dispute it in the app.\n[Open in GameHubz](<{shareLinksConfig.BaseUrl}/tournament/{match.TournamentId}>)", match.TournamentId);
            }
        }

        // Refreshes both sides' badges after a proposal is confirmed or rejected (the opponent's
        // "results to confirm" count drops). Team sub-matches carry the player ids on the columns.
        private async Task BumpMatchBadgesAsync(MatchEntity match)
        {
            var homeUserId = match.HomeUserId ?? match.HomeParticipant?.UserId;
            var awayUserId = match.AwayUserId ?? match.AwayParticipant?.UserId;
            if (homeUserId.HasValue) await this.badgeService.PushAsync(homeUserId.Value);
            if (awayUserId.HasValue) await this.badgeService.PushAsync(awayUserId.Value);
        }

        // Fire-and-forget "pick your representative" push to both captains when a team tie parks in
        // TieBreakRequired. The payload deep-links into the team-match screen where the picker lives
        // (mobile routes type=teamTieBreak → TournamentDetails with focusTeamMatchId → team modal).
        // Additive Discord DM for captains who linked their account. Runs on every transition into
        // TieBreakRequired — including a re-tie after a voided tie-break game — because the captains
        // must act again each time. Never breaks the aggregation.
        private async Task NotifyTieBreakCaptainsAsync(TeamMatchEntity teamMatch)
        {
            try
            {
                var homeTeam = teamMatch.HomeTeamParticipant?.Team;
                var awayTeam = teamMatch.AwayTeamParticipant?.Team;

                var captainIds = new List<Guid>();
                if (homeTeam?.CaptainUserId.HasValue == true) captainIds.Add(homeTeam.CaptainUserId.Value);
                if (awayTeam?.CaptainUserId.HasValue == true && !captainIds.Contains(awayTeam.CaptainUserId.Value))
                    captainIds.Add(awayTeam.CaptainUserId.Value);
                if (captainIds.Count == 0) return;

                var tournamentId = teamMatch.TournamentId;
                var teamMatchId = teamMatch.Id!.Value;
                var homeName = homeTeam?.TeamName ?? "Home team";
                var awayName = awayTeam?.TeamName ?? "Away team";
                // Team names are data; only the sentence around them is translated.
                var tieBreakBody = PushText.FromKey("Push.TieBreak.Body", homeName, awayName);

                // Push tokens + linked Discord accounts in one query — push is the primary channel.
                var targets = await this.AppUnitOfWork.UserRepository.GetNotificationTargetsByUserIds(captainIds);

                // Captains without a push token stay in: they get the inbox row instead of the push.
                var recipients = targets
                    .Select(t => PushRecipient.ForUser(t.UserId, t.PushToken, t.Language))
                    .ToList();
                if (recipients.Count > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await notificationService.SendLocalizedToManyAsync(
                                recipients,
                                PushText.FromKey("Push.TieBreak.Title"),
                                tieBreakBody,
                                new { type = "teamTieBreak", tournamentId = tournamentId.ToString(), teamMatchId = teamMatchId.ToString() });
                        }
                        catch { /* fire-and-forget */ }
                    });
                }

                foreach (var t in targets.Where(t => t.DiscordDmEnabled && t.DiscordUserId != null))
                {
                    this.discordDmService.SendDmInBackground(
                        t.DiscordUserId,
                        $"⚔️ **{homeName} vs {awayName}** ended level — pick your player for the tie-break in the app.\n[Open in GameHubz](<{shareLinksConfig.BaseUrl}/tournament/{tournamentId}>)", tournamentId);
                }
            }
            catch { /* notifications must never break team-match aggregation */ }
        }

        // Fire-and-forget "you won" push to the champion (solo) or every member of the winning
        // team. Tokens are resolved here in the request scope and handed to the background send.
        private async Task NotifyTournamentWinnerAsync(TournamentEntity tournament)
        {
            try
            {
                List<Guid> winnerUserIds;

                if (tournament.WinnerUserId.HasValue && tournament.WinnerUserId.Value != Guid.Empty)
                {
                    winnerUserIds = new List<Guid> { tournament.WinnerUserId.Value };
                }
                else if (tournament.WinnerTeamId.HasValue)
                {
                    var team = await this.AppUnitOfWork.TournamentTeamRepository.GetByIdWithMembers(tournament.WinnerTeamId.Value);
                    winnerUserIds = team?.Members
                        .Where(m => m.UserId.HasValue)
                        .Select(m => m.UserId!.Value)
                        .ToList() ?? new List<Guid>();
                }
                else
                {
                    return;
                }

                if (winnerUserIds.Count == 0) return;

                // Push tokens + linked Discord accounts in one query — push stays the primary
                // channel, the bot DM is additive for winners who linked Discord.
                var targets = await this.AppUnitOfWork.UserRepository.GetNotificationTargetsByUserIds(winnerUserIds);
                // Winners without a push token stay in: they get the inbox row instead of the push.
                var winnerRecipients = targets
                    .Select(t => PushRecipient.ForUser(t.UserId, t.PushToken, t.Language))
                    .ToList();
                var discordUserIds = targets
                    .Where(t => t.DiscordDmEnabled && !string.IsNullOrEmpty(t.DiscordUserId))
                    .Select(t => t.DiscordUserId!)
                    .Distinct()
                    .ToList();

                if (winnerRecipients.Count == 0 && discordUserIds.Count == 0) return;

                var tournamentId = tournament.Id!.Value;
                var title = tournament.Name;

                if (winnerRecipients.Count > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await notificationService.SendLocalizedToManyAsync(
                                winnerRecipients,
                                PushText.FromLiteral(title),
                                PushText.FromKey("Push.TournamentWon.Body"),
                                new { tournamentId, type = "tournamentWon" });
                        }
                        catch { /* fire-and-forget */ }
                    });
                }

                string dmContent = $"🏆 Congratulations — you won **{title}**!\n[Open in GameHubz](<{shareLinksConfig.BaseUrl}/tournament/{tournamentId}>)";
                foreach (var discordUserId in discordUserIds)
                {
                    this.discordDmService.SendDmInBackground(discordUserId, dmContent, tournamentId);
                }
            }
            catch { /* never let a win-notification failure break tournament completion */ }
        }

        // Internal so result verification decides "who may verify" with the very rule this gate uses
        // to decide "who may report" — two copies would drift, and a player able to report but not to
        // verify (or the reverse) would be stuck in a verification-required tournament.
        internal static bool IsMatchParticipant(MatchEntity match, Guid userId)
        {
            // Team sub-matches carry the player ids on the match itself; solo matches use the participants.
            if (match.TeamMatchId.HasValue)
                return match.HomeUserId == userId || match.AwayUserId == userId;

            if (match.HomeParticipant?.UserId == userId || match.AwayParticipant?.UserId == userId)
                return true;

            // Team-tournament finals/group matches with a captain-led team can have the team members
            // registered against the participant via the Team relationship.
            if (match.HomeParticipant?.Team?.Members?.Any(m => m.UserId == userId) == true) return true;
            if (match.AwayParticipant?.Team?.Members?.Any(m => m.UserId == userId) == true) return true;

            return false;
        }

        /// <summary>
        /// Whether the side the caller plays for has checked in. Solo: the participant themselves. Team game:
        /// the side is the team, so a captain or teammate reporting counts the nominated player's check-in —
        /// the same stamp the forfeit sweep rules on.
        /// </summary>
        private static bool HasCallerSideCheckedIn(MatchEntity match, Guid userId)
        {
            bool home = match.HomeUserId == userId
                || match.HomeParticipant?.UserId == userId
                || match.HomeParticipant?.Team?.Members?.Any(m => m.UserId == userId) == true;

            bool away = match.AwayUserId == userId
                || match.AwayParticipant?.UserId == userId
                || match.AwayParticipant?.Team?.Members?.Any(m => m.UserId == userId) == true;

            return (home && match.HomeCheckedInOn.HasValue) || (away && match.AwayCheckedInOn.HasValue);
        }

        public async Task<bool> GetCanRevert(Guid matchId)
        {
            var currentUser = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();

            var match = await this.AppUnitOfWork.MatchRepository.GetByIdOrThrowIfNull(matchId);

            if (match.Status != MatchStatus.Completed)
                return false;

            // Byes (Swiss) and other one-sided completions have no opponent — nothing to revert.
            if (!match.TeamMatchId.HasValue && (!match.HomeParticipantId.HasValue || !match.AwayParticipantId.HasValue))
                return false;

            // Group results feed the knockout draw via standings; once the bracket is drawn a revert
            // would desync the seeding. Mirrors the server-side lock in RevertMatchResult.
            if (match.Stage == MatchStage.GroupStage && await GroupKnockoutAlreadyDrawnAsync(match.TournamentId))
                return false;

            bool isParticipant = match.TeamMatchId.HasValue
                ? match.HomeUserId == currentUser.UserId || match.AwayUserId == currentUser.UserId
                : match.HomeParticipant?.UserId == currentUser.UserId || match.AwayParticipant?.UserId == currentUser.UserId;

            if (!isParticipant)
                return false;

            // In approval-required tournaments, confirmed results are locked to participants.
            // Only admin / hub owner can revert (the structure endpoint's CanRevert is the
            // authoritative source for the UI; this is the matching guard for direct callers).
            var approvalCtx = await this.AppUnitOfWork.TournamentRepository.GetApprovalContext(match.TournamentId);
            if (approvalCtx?.CanModifyResults != true || approvalCtx.RequireResultApproval)
                return false;

            var (next, loser) = await LoadDownstreamRefsAsync(match);
            return await GetDownstreamLockReasonAsync(match, next, loser, forEdit: false) == null;
        }

        #endregion 3. Result Processing & Updates

        #region 4. Data Access (Standings)

        public async Task<List<LeagueStandingDto>> GetLeagueStandings(Guid tournamentId)
        {
            // Cache key intentionally mirrors the bracket: any write path that invalidates
            // `bracket:{tournamentId}` also invalidates `league_standings:{tournamentId}`.
            string cacheKey = $"league_standings:{tournamentId}";
            var cached = await cacheService.GetAsync<List<LeagueStandingDto>>(cacheKey);
            if (cached != null) return cached;

            // The bracket's stamp stands for the standings too: every write clears the bracket first.
            string cachePattern = $"bracket:{tournamentId}:*";
            string? cacheStamp = await cacheService.GetRemovalStampAsync(cachePattern);

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetWithParticipents(tournamentId);
            if (tournament == null) throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentNotFound"]);

            var standings = tournament.TournamentParticipants?
                .Select(p => new LeagueStandingDto
                {
                    ParticipantId = p.Id!.Value,
                    // Team participants have no UserId — see BuildGroupStandings.
                    UserId = p.UserId ?? Guid.Empty,
                    Points = p.Points,
                    Wins = p.Wins,
                    Draws = p.Draws,
                    Losses = p.Losses,
                    GoalsFor = p.GoalsFor,
                    GoalsAgainst = p.GoalsAgainst,
                    GoalDifference = p.GoalsFor - p.GoalsAgainst,
                    MatchesPlayed = p.Wins + p.Draws + p.Losses
                })
                .OrderByDescending(s => s.Points)
                .ThenByDescending(s => s.GoalDifference)
                .ThenByDescending(s => s.GoalsFor)
                .ToList();

            for (int i = 0; i < standings!.Count; i++) standings[i].Position = i + 1;

            await cacheService.SetUnlessRemovedAsync(cacheKey, standings, TimeSpan.FromMinutes(5), cachePattern, cacheStamp);

            return standings;
        }

        #endregion 4. Data Access (Standings)

        #region 5. Private Helpers (Core Logic)

        // Single source of truth for solo group / league stats: derives Wins/Draws/Losses/GF/GA/Points
        // from the Match table. Idempotent — running it any number of times converges on the same
        // result — so it is immune to drift from concurrent UpdateMatchResult / ApproveProposedResult
        // calls, double-applied increments, or any other inconsistent revert/apply path.
        //
        // Cost per call (scoped to a single group, or to the whole league):
        //   1 DB read — settled matches in scope (played, or closed as a double walkover),
        //               projected to a tiny no-tracking row (excludes the current match: we apply
        //               its in-memory state instead so we don't need an intermediate SaveAsync to
        //               make the new score visible to the query).
        //   1 DB read — participants in scope (tracked, since we update them).
        //   1 DB write — batched in the caller's SaveAsync alongside the match update.
        private Task ResyncSoloLeagueStatistics(MatchEntity match)
            => match.TournamentStageId.HasValue
                ? ResyncSoloLeagueStatistics(match.TournamentId, match.TournamentStageId.Value, match.TournamentGroupId, match)
                : Task.CompletedTask;

        // Scope-level form: one group of a stage, or the whole league / Swiss when groupId is null.
        // Pass `current` when the caller holds a match whose new state is not saved yet; pass null
        // when everything in scope is already committed (the round-wide walkover).
        private async Task ResyncSoloLeagueStatistics(Guid tournamentId, Guid stageId, Guid? groupId, MatchEntity? current)
        {
            var otherMatchStats = await this.AppUnitOfWork.MatchRepository.GetSettledSoloMatchStatsForGroup(
                stageId,
                groupId,
                excludeMatchId: current?.Id);

            var participants = groupId.HasValue
                ? await this.AppUnitOfWork.TournamentParticipantRepository.GetByGroupId(groupId.Value)
                : await this.AppUnitOfWork.TournamentParticipantRepository.GetForLeagueResync(tournamentId);

            if (participants.Count == 0) return;

            var byId = participants.Where(p => p.Id.HasValue).ToDictionary(p => p.Id!.Value, p => p);

            foreach (var p in participants)
            {
                p.Points = 0; p.Wins = 0; p.Draws = 0; p.Losses = 0;
                p.GoalsFor = 0; p.GoalsAgainst = 0;
            }

            foreach (var m in otherMatchStats)
            {
                if (m.IsDoubleNoShow)
                    ApplyDoubleNoShowStats(byId, m.HomeParticipantId, m.AwayParticipantId);
                else
                    ApplyMatchStats(byId, m.HomeParticipantId, m.AwayParticipantId, m.HomeGoals, m.AwayGoals, m.WinnerParticipantId);
            }

            // Fold in the current match using its in-memory state — fresher than the DB.
            if (current != null
                && current.TeamMatchId == null
                && current.HomeParticipantId.HasValue
                && current.AwayParticipantId.HasValue)
            {
                if (current.Status == MatchStatus.Completed)
                {
                    ApplyMatchStats(
                        byId,
                        current.HomeParticipantId.Value,
                        current.AwayParticipantId.Value,
                        // Goal difference counts goals, not the headline: a Bo3 won 2–1 under MatchWins
                        // posts the goals from all three games, not "2". Null on pre-series matches,
                        // where the headline is the score.
                        current.HomeGoalsTotal ?? current.HomeUserScore ?? 0,
                        current.AwayGoalsTotal ?? current.AwayUserScore ?? 0,
                        current.WinnerParticipantId);
                }
                else if (current.Status == MatchStatus.NoShow)
                {
                    ApplyDoubleNoShowStats(byId, current.HomeParticipantId.Value, current.AwayParticipantId);
                }
            }

            foreach (var p in participants)
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(p, this.UserContextReader);
        }

        // A double walkover in a league / group / Swiss: the fixture counts as played and LOST by
        // both sides — no points, no goals. Left out of the table entirely, the two no-shows sat one
        // match short of everyone else in the "played" column (W + D + L) for the rest of the stage.
        // A loss rather than a draw, because a draw is a point neither of them turned up to earn.
        private static void ApplyDoubleNoShowStats(
            Dictionary<Guid, TournamentParticipantEntity> byId,
            Guid homeId,
            Guid? awayId)
        {
            if (byId.TryGetValue(homeId, out var home)) home.Losses++;
            if (awayId.HasValue && byId.TryGetValue(awayId.Value, out var away)) away.Losses++;
        }

        // homeGoals/awayGoals are REAL goals across every game of the series, never the headline
        // score — under MatchWins the headline is a games-won tally, which would make goal
        // difference meaningless. Win/draw/loss and points come from winnerId, which the series
        // evaluator already derived under whichever criterion the tournament uses.
        private static void ApplyMatchStats(
            Dictionary<Guid, TournamentParticipantEntity> byId,
            Guid homeId,
            Guid? awayId,
            int homeGoals,
            int awayGoals,
            Guid? winnerId)
        {
            if (!byId.TryGetValue(homeId, out var home)) return;

            // Swiss bye: no opponent — the sitting player banks a free win, no goals involved.
            // Mirror of the eager bye credit in BuildSwissRoundMatches — keep the two in sync.
            if (!awayId.HasValue)
            {
                if (winnerId == home.Id) { home.Wins++; home.Points += 3; }
                return;
            }

            if (!byId.TryGetValue(awayId.Value, out var away)) return;

            home.GoalsFor += homeGoals; home.GoalsAgainst += awayGoals;
            away.GoalsFor += awayGoals; away.GoalsAgainst += homeGoals;

            if (winnerId == home.Id) { home.Wins++; home.Points += 3; away.Losses++; }
            else if (winnerId == away.Id) { away.Wins++; away.Points += 3; home.Losses++; }
            else { home.Draws++; home.Points += 1; away.Draws++; away.Points += 1; }
        }

        private async Task RevertTeamLeagueMatchStats(MatchEntity subMatch)
        {
            var teamMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(subMatch.TeamMatchId!.Value);
            if (teamMatch == null) return;
            if (teamMatch.Status != TeamMatchStatus.Completed) return;

            // A voided fixture (every game closed as a no-show double walkover) put a loss on both
            // teams when it completed and nothing else — no points, no goals.
            // (The game being reverted is still NoShow here; the core clears it afterwards.)
            bool nothingPlayed = teamMatch.SubMatches.All(sm => sm.Status == MatchStatus.NoShow);

            var homePart = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(teamMatch.HomeTeamParticipantId!.Value);
            var awayPart = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(teamMatch.AwayTeamParticipantId!.Value);

            if (nothingPlayed)
            {
                // Floored at zero: a tie voided before the loss was recorded has none to give back.
                if (homePart.Losses > 0) homePart.Losses--;
                if (awayPart.Losses > 0) awayPart.Losses--;
            }
            else
            {
                int homeTotal = 0, awayTotal = 0;
                foreach (var sm in teamMatch.SubMatches)
                {
                    // Mirrors the goals ProcessTeamMatchResult credited — subtracting the headline
                    // instead would leave a Bo-series tie's GF/GA drifting on every revert.
                    homeTotal += sm.HomeGoalsTotal ?? sm.HomeUserScore ?? 0;
                    awayTotal += sm.AwayGoalsTotal ?? sm.AwayUserScore ?? 0;
                }

                var winnerId = teamMatch.WinnerTeamParticipantId;

                homePart.GoalsFor -= homeTotal; homePart.GoalsAgainst -= awayTotal;
                awayPart.GoalsFor -= awayTotal; awayPart.GoalsAgainst -= homeTotal;

                if (winnerId == teamMatch.HomeTeamParticipantId)
                { homePart.Wins--; homePart.Points -= 3; awayPart.Losses--; }
                else if (winnerId == teamMatch.AwayTeamParticipantId)
                { awayPart.Wins--; awayPart.Points -= 3; homePart.Losses--; }
                else
                { homePart.Draws--; homePart.Points -= 1; awayPart.Draws--; awayPart.Points -= 1; }
            }

            await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(homePart, this.UserContextReader);
            await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(awayPart, this.UserContextReader);

            teamMatch.Status = TeamMatchStatus.Pending;
            teamMatch.WinnerTeamParticipantId = null;
            await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);

            bool revertedTournament = false;
            if (subMatch.TournamentStage?.Type == StageType.League)
            {
                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(teamMatch.TournamentId);
                if (tournament.Status == TournamentStatus.Completed)
                {
                    tournament.Status = TournamentStatus.InProgress;
                    // Reverted out of a finish: the tournament has no ending any more, and its evidence goes
                    // back to being live material.
                    tournament.EndedOn = null;
                    tournament.WinnerUserId = null;
                    tournament.WinnerTeamId = null;
                    await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                    revertedTournament = true;
                }
            }

            await this.SaveAsync();

            // Detach AFTER SaveAsync. Detaching a Modified entry BEFORE save drops the change
            // (the previous tournament DetachEntity above silently lost the InProgress revert),
            // and leaving teamMatch tracked after save crashes the downstream
            // ProcessTeamMatchResult -> ProcessTeamMatchResultInner reload+UpdateEntity at the
            // "another instance with the same key is already tracked" check.
            await this.AppUnitOfWork.TournamentParticipantRepository.DetachEntity(homePart);
            await this.AppUnitOfWork.TournamentParticipantRepository.DetachEntity(awayPart);
            await this.AppUnitOfWork.TeamMatchRepository.DetachEntity(teamMatch);
            if (revertedTournament)
                await this.AppUnitOfWork.TournamentRepository.DetachById(teamMatch.TournamentId);
        }

        private async Task RevertEliminationResult(MatchEntity match, MatchEntity? nextMatch, MatchEntity? loserBracketMatch)
        {
            if ((nextMatch != null && !IsOpenMatch(nextMatch)) || (loserBracketMatch != null && !IsOpenMatch(loserBracketMatch)))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);

            // DE Grand Final with a reset child: reverting the GF removes the reset final entirely
            // (it only exists because the LB champion won this match). The caller's downstream lock
            // already refuses this when the reset has progressed, so here the reset is still Pending.
            if (match.Stage == MatchStage.GrandFinal && nextMatch != null && nextMatch.Stage == MatchStage.GrandFinalReset)
            {
                await EnsureNoEvidenceBeforeDeleteAsync(new[] { nextMatch.Id!.Value });
                await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(nextMatch);
                match.NextMatchId = null;
                match.NextMatchHomeAwaySlot = null;
                await this.AppUnitOfWork.MatchRepository.UpdateEntity(match, this.UserContextReader);

                // The reset being Pending means the tournament is still in progress, so there is
                // normally nothing to roll back — but cover the edge where it was completed anyway.
                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(match.TournamentId);
                if (tournament.Status == TournamentStatus.Completed)
                {
                    tournament.Status = TournamentStatus.InProgress;
                    // Reverted out of a finish: the tournament has no ending any more, and its evidence goes
                    // back to being live material.
                    tournament.EndedOn = null;
                    tournament.WinnerUserId = null;
                    await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                    await this.SaveAsync();
                    await this.AppUnitOfWork.TournamentRepository.DetachEntity(tournament);
                }
                return;
            }

            if (nextMatch == null)
            {
                // Reverting either terminal match (the final or the third-place play-off) means the
                // tournament is no longer fully played, so roll back a previously-published winner/status.
                if (match.WinnerParticipantId.HasValue)
                {
                    var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(match.TournamentId);
                    if (tournament.Status == TournamentStatus.Completed)
                    {
                        tournament.Status = TournamentStatus.InProgress;
                        // Reverted out of a finish: the tournament has no ending any more, and its evidence goes
                        // back to being live material.
                        tournament.EndedOn = null;
                        tournament.WinnerUserId = null;
                        await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                        // Save+detach NOW. The previous detach-without-save dropped the Modified
                        // state before the caller's SaveAsync ran, silently losing the revert.
                        // The detach is still required so AdvanceWinnerToNextMatch's terminal branch
                        // can reload the tournament without a tracking-key conflict.
                        await this.SaveAsync();
                        await this.AppUnitOfWork.TournamentRepository.DetachEntity(tournament);
                    }
                }
                return;
            }

            if (match.WinnerParticipantId.HasValue)
            {
                bool changed = false;
                if (nextMatch.HomeParticipantId == match.WinnerParticipantId)
                {
                    nextMatch.HomeParticipantId = null;
                    changed = true;
                }
                else if (nextMatch.AwayParticipantId == match.WinnerParticipantId)
                {
                    nextMatch.AwayParticipantId = null;
                    changed = true;
                }

                if (changed)
                {
                    if (nextMatch.Status == MatchStatus.Completed)
                    {
                        nextMatch.Status = MatchStatus.Pending;
                        nextMatch.HomeUserScore = 0;
                        nextMatch.AwayUserScore = 0;
                        nextMatch.WinnerParticipantId = null;
                        ClearSoloPlayedBy(nextMatch);
                    }
                    else if (nextMatch.Status == MatchStatus.Scheduled)
                    {
                        // Both players had agreed on a time; pulling one of them out invalidates that
                        // schedule, so the slot returns to Pending and any agreed-on time is dropped.
                        // Players can re-agree once the upstream re-finalises and the slot is filled.
                        nextMatch.Status = MatchStatus.Pending;
                        nextMatch.ScheduledStartTime = null;
                        nextMatch.ScheduledOutsideAppByUserId = null;
                    }

                    ResetCheckIn(nextMatch);
                    await this.AppUnitOfWork.MatchRepository.UpdateEntity(nextMatch, this.UserContextReader);
                }
            }

            // Reverting a semi-final must also pull its loser back out of the third-place play-off.
            if (loserBracketMatch != null && match.WinnerParticipantId.HasValue)
            {
                Guid? loserId = match.WinnerParticipantId.Value == match.HomeParticipantId
                    ? match.AwayParticipantId
                    : match.HomeParticipantId;

                if (loserId.HasValue)
                {
                    bool loserChanged = false;
                    if (loserBracketMatch.HomeParticipantId == loserId)
                    {
                        loserBracketMatch.HomeParticipantId = null;
                        loserChanged = true;
                    }
                    else if (loserBracketMatch.AwayParticipantId == loserId)
                    {
                        loserBracketMatch.AwayParticipantId = null;
                        loserChanged = true;
                    }

                    if (loserChanged)
                    {
                        if (loserBracketMatch.Status == MatchStatus.Completed)
                        {
                            loserBracketMatch.Status = MatchStatus.Pending;
                            loserBracketMatch.HomeUserScore = 0;
                            loserBracketMatch.AwayUserScore = 0;
                            loserBracketMatch.WinnerParticipantId = null;
                            ClearSoloPlayedBy(loserBracketMatch);
                        }
                        else if (loserBracketMatch.Status == MatchStatus.Scheduled)
                        {
                            // Same logic as the winner side above: agreed time is no longer valid once
                            // a participant is pulled out, so reset to Pending.
                            loserBracketMatch.Status = MatchStatus.Pending;
                            loserBracketMatch.ScheduledStartTime = null;
                            loserBracketMatch.ScheduledOutsideAppByUserId = null;
                        }

                        ResetCheckIn(loserBracketMatch);
                        await this.AppUnitOfWork.MatchRepository.UpdateEntity(loserBracketMatch, this.UserContextReader);
                    }
                }
            }
        }

        /// <summary>
        /// A downstream slot that loses a participant loses its ready check with it, exactly as
        /// ClearSchedule drops it. A stamp left behind belongs to a kick-off (and possibly a player)
        /// that no longer exists: once the pair re-agree a time, it would count as already checked
        /// in and hand the opponent's forfeit to someone who never pressed anything — and a kept
        /// CheckInResolvedOn would silently exempt the fixture from the check for good.
        /// </summary>
        private static void ResetCheckIn(MatchEntity match)
        {
            match.HomeCheckedInOn = null;
            match.AwayCheckedInOn = null;
            match.CheckInResolvedOn = null;
        }

        private async Task RevertTeamMatchResult(MatchEntity subMatch)
        {
            var teamMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(subMatch.TeamMatchId!.Value);
            if (teamMatch == null) return;

            if (teamMatch.Status != TeamMatchStatus.Completed && teamMatch.Status != TeamMatchStatus.TieBreakRequired)
                return;

            var oldWinner = teamMatch.WinnerTeamParticipantId;

            teamMatch.WinnerTeamParticipantId = null;
            teamMatch.Status = TeamMatchStatus.Pending;
            await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);

            // DE Grand Final with a reset child: reverting the GF deletes the reset final entirely
            // (it exists only because the LB champion won). The caller's downstream lock already
            // refuses this once the reset has progressed, so here the reset is still Pending.
            if (teamMatch.IsGrandFinal && teamMatch.NextTeamMatchId.HasValue)
            {
                var resetMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(teamMatch.NextTeamMatchId.Value);
                if (resetMatch != null && resetMatch.IsGrandFinalReset)
                {
                    if (!IsOpenTeamMatch(resetMatch))
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);
                    await EnsureNoEvidenceBeforeDeleteAsync(resetMatch.SubMatches.Select(sm => sm.Id!.Value).ToList());
                    foreach (var sm in resetMatch.SubMatches)
                        await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(sm);
                    await this.AppUnitOfWork.TeamMatchRepository.HardDeleteEntity(resetMatch);

                    teamMatch.NextTeamMatchId = null;
                    teamMatch.NextTeamMatchHomeAwaySlot = null;
                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);
                }
            }
            else if (teamMatch.NextTeamMatchId.HasValue && oldWinner.HasValue)
            {
                var nextTeamMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(teamMatch.NextTeamMatchId.Value);
                if (nextTeamMatch != null)
                {
                    if (!IsOpenTeamMatch(nextTeamMatch))
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);
                    bool isHomeSlot = teamMatch.NextTeamMatchHomeAwaySlot.HasValue
                        ? teamMatch.NextTeamMatchHomeAwaySlot.Value == 0
                        : (teamMatch.MatchOrder % 2) == 0;
                    if (isHomeSlot)
                        nextTeamMatch.HomeTeamParticipantId = null;
                    else
                        nextTeamMatch.AwayTeamParticipantId = null;

                    await EnsureNoEvidenceBeforeDeleteAsync(nextTeamMatch.SubMatches.Select(sm => sm.Id!.Value).ToList());
                    foreach (var sm in nextTeamMatch.SubMatches)
                    {
                        await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(sm);
                    }

                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(nextTeamMatch, this.UserContextReader);
                }
            }

            // Reverting a match must also pull its loser back out of the drop-in target —
            // the third-place play-off (single-elim) or the Losers Bracket match (double-elim).
            if (teamMatch.NextTeamMatchLoserBracketId.HasValue && oldWinner.HasValue)
            {
                var loserId = oldWinner.Value == teamMatch.HomeTeamParticipantId
                    ? teamMatch.AwayTeamParticipantId
                    : teamMatch.HomeTeamParticipantId;

                var loserBracketMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(teamMatch.NextTeamMatchLoserBracketId.Value);
                if (loserBracketMatch != null && loserId.HasValue)
                {
                    if (!IsOpenTeamMatch(loserBracketMatch))
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.MatchHasRecordedPlay"]);
                    bool loserIsHomeSlot = teamMatch.NextTeamMatchLoserBracketHomeAwaySlot.HasValue
                        ? teamMatch.NextTeamMatchLoserBracketHomeAwaySlot.Value == 0
                        : (teamMatch.MatchOrder % 2) == 0;
                    if (loserIsHomeSlot)
                        loserBracketMatch.HomeTeamParticipantId = null;
                    else
                        loserBracketMatch.AwayTeamParticipantId = null;

                    await EnsureNoEvidenceBeforeDeleteAsync(loserBracketMatch.SubMatches.Select(sm => sm.Id!.Value).ToList());
                    foreach (var sm in loserBracketMatch.SubMatches)
                        await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(sm);

                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(loserBracketMatch, this.UserContextReader);
                }
            }

            // Reverting any completed elimination result means the tournament is no longer fully played,
            // so roll back a previously-published winner/Completed status (covers final, third-place and
            // semi-final cascades alike). Deliberately NOT gated on oldWinner: a voided third-place
            // play-off (all games double-walkover'd, no winner) can be the match that completed the
            // tournament, and reopening it must un-complete it too.
            bool revertedTournament = false;
            {
                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(teamMatch.TournamentId);
                if (tournament.Status == TournamentStatus.Completed)
                {
                    tournament.Status = TournamentStatus.InProgress;
                    // Reverted out of a finish: the tournament has no ending any more, and its evidence goes
                    // back to being live material.
                    tournament.EndedOn = null;
                    tournament.WinnerUserId = null;
                    tournament.WinnerTeamId = null;
                    await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                    revertedTournament = true;
                }
            }

            await this.SaveAsync();

            // Detach AFTER SaveAsync. The previous in-place DetachEntity calls (teamMatch above,
            // tournament here) ran BEFORE this save and dropped their Modified state — so
            // teamMatch.Status=Pending and tournament.Status=InProgress were silently never
            // written. Leaving nextTeamMatch / thirdPlaceMatch tracked through the function
            // return ALSO crashes the downstream ProcessTeamMatchResultInner reload+UpdateEntity
            // at "another instance with the same key is already tracked".
            await this.AppUnitOfWork.TeamMatchRepository.DetachEntity(teamMatch);
            if (teamMatch.NextTeamMatchId.HasValue && oldWinner.HasValue)
                await this.AppUnitOfWork.TeamMatchRepository.DetachById(teamMatch.NextTeamMatchId.Value);
            if (teamMatch.NextTeamMatchLoserBracketId.HasValue && oldWinner.HasValue)
                await this.AppUnitOfWork.TeamMatchRepository.DetachById(teamMatch.NextTeamMatchLoserBracketId.Value);
            if (revertedTournament)
                await this.AppUnitOfWork.TournamentRepository.DetachById(teamMatch.TournamentId);
        }

        private async Task AdvanceWinnerToNextMatch(MatchEntity match, Guid winnerId, Guid? winnerUserId, MatchEntity? nextMatch)
        {
            // Grand Final handling comes first: the GF never feeds a normal next match, and a stale
            // nextMatch reference can survive a revert that deleted the reset final — ignore it here.
            if (match.Stage == MatchStage.GrandFinal)
            {
                // Home = WB champion (entered undefeated); away = LB champion (one loss). If the WB
                // champion wins, the title is decided. If the LB champion wins, both now hold one
                // loss → a single reset Grand Final is created and played to decide the title.
                bool lbChampionWon = match.WinnerParticipantId.HasValue
                    && match.WinnerParticipantId == match.AwayParticipantId;

                if (lbChampionWon)
                    await CreateGrandFinalReset(match);
                else
                    await CompleteSoloTournament(match.TournamentId, winnerUserId);
            }
            else if (match.Stage == MatchStage.GrandFinalReset)
            {
                // Reset final: its winner is the champion.
                await CompleteSoloTournament(match.TournamentId, winnerUserId);
            }
            else if (nextMatch != null)
            {
                // DE pre-computes the destination slot to handle LB drop-ins (WB-loser → away,
                // LB-winner → home) where the legacy MatchOrder%2 pairing doesn't hold. Single
                // elimination leaves the override null and falls through to MatchOrder%2.
                bool isHomeSlot = match.NextMatchHomeAwaySlot.HasValue
                    ? match.NextMatchHomeAwaySlot.Value == 0
                    : (match.MatchOrder % 2) == 0;

                if (isHomeSlot)
                    nextMatch.HomeParticipantId = winnerId;
                else
                    nextMatch.AwayParticipantId = winnerId;

                await this.AppUnitOfWork.MatchRepository.UpdateEntity(nextMatch, this.UserContextReader);
            }
            else
            {
                // Single-elim terminal: the championship final or the third-place play-off. With a
                // third-place play-off the tournament is finished only once BOTH are played, and the
                // champion is always the winner of the final (never the third-place match).
                var stageMatches = await this.AppUnitOfWork.MatchRepository.GetByStageId(match.TournamentStageId!.Value);
                var finalMatch = stageMatches.FirstOrDefault(m => m.Stage == MatchStage.Final);
                var thirdPlaceMatch = stageMatches.FirstOrDefault(m => m.Stage == MatchStage.ThirdPlace);

                // The in-flight match isn't saved as Completed yet, so treat it as done via the Id shortcut.
                bool finalDone = finalMatch != null && (finalMatch.Id == match.Id || finalMatch.Status == MatchStatus.Completed);
                bool thirdPlaceDone = thirdPlaceMatch == null || thirdPlaceMatch.Id == match.Id || thirdPlaceMatch.Status == MatchStatus.Completed;

                if (finalDone && thirdPlaceDone)
                {
                    var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(match.TournamentId);
                    bool wasCompleted = tournament.Status == TournamentStatus.Completed;

                    tournament.WinnerUserId = finalMatch!.Id == match.Id
                        ? winnerUserId
                        : await ResolveParticipantUserId(finalMatch.WinnerParticipantId);
                    tournament.Status = TournamentStatus.Completed;
                    // Retention clock for match evidence starts here. Left alone if it is already set, so a
                    // re-finalize of an already-completed tournament cannot slide the window forward.
                    tournament.EndedOn ??= DateTime.UtcNow;
                    await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);

                    if (!wasCompleted)
                    {
                        await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentCompleted);
                        await NotifyTournamentWinnerAsync(tournament);
                        // Public "Tournament Finished" Discord announcement — separate from the
                        // personal "you won" push above.
                        await this.tournamentNotifier.TournamentFinished(tournament);
                    }
                }
            }
        }

        private async Task CompleteSoloTournament(Guid tournamentId, Guid? winnerUserId)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);
            bool wasCompleted = tournament.Status == TournamentStatus.Completed;
            tournament.WinnerUserId = winnerUserId;
            tournament.Status = TournamentStatus.Completed;
            // Retention clock for match evidence starts here. Left alone if it is already set, so a
            // re-finalize of an already-completed tournament cannot slide the window forward.
            tournament.EndedOn ??= DateTime.UtcNow;
            await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
            if (!wasCompleted)
            {
                await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentCompleted);
                await NotifyTournamentWinnerAsync(tournament);
                // Public "Tournament Finished" Discord announcement — separate from the
                // personal "you won" push above.
                await this.tournamentNotifier.TournamentFinished(tournament);
            }
        }

        // Lazily creates the reset Grand Final when the Losers Bracket champion wins the first one.
        // Idempotent (a re-finalize that didn't first revert is a no-op). Links GF1.NextMatchId →
        // reset so the existing downstream-lock + revert machinery treats the reset as the round
        // that progressed past the Grand Final.
        private async Task CreateGrandFinalReset(MatchEntity grandFinal)
        {
            if (grandFinal.NextMatchId.HasValue) return;

            var reset = CreateMatch(
                grandFinal.TournamentId,
                grandFinal.TournamentStageId!.Value,
                (grandFinal.RoundNumber ?? 1) + 1,
                MatchStage.GrandFinalReset,
                0,
                DateTime.UtcNow);
            reset.HomeParticipantId = grandFinal.HomeParticipantId; // WB champion
            reset.AwayParticipantId = grandFinal.AwayParticipantId; // LB champion
            await this.AppUnitOfWork.MatchRepository.AddEntity(reset, this.UserContextReader);

            grandFinal.NextMatchId = reset.Id;
            grandFinal.NextMatchHomeAwaySlot = 0;
            await this.AppUnitOfWork.MatchRepository.UpdateEntity(grandFinal, this.UserContextReader);
        }

        private async Task<Guid?> ResolveParticipantUserId(Guid? participantId)
        {
            if (!participantId.HasValue) return null;
            var participant = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(participantId.Value);
            return participant.UserId;
        }

        private async Task AdvanceLoserToThirdPlace(MatchEntity match, Guid loserId, MatchEntity thirdPlaceMatch)
        {
            // Default (single-elim 3rd-place): semi-final order 0 loser → home, order 1 loser → away.
            // DE overrides this via NextMatchLoserBracketHomeAwaySlot — the WB loser always takes
            // the away slot of its target LB match (the home slot is reserved for the LB winner).
            bool isHomeSlot = match.NextMatchLoserBracketHomeAwaySlot.HasValue
                ? match.NextMatchLoserBracketHomeAwaySlot.Value == 0
                : (match.MatchOrder % 2) == 0;

            if (isHomeSlot)
                thirdPlaceMatch.HomeParticipantId = loserId;
            else
                thirdPlaceMatch.AwayParticipantId = loserId;

            await this.AppUnitOfWork.MatchRepository.UpdateEntity(thirdPlaceMatch, this.UserContextReader);
        }

        private async Task CheckAndCompleteLeague(Guid tournamentId)
        {
            var allMatchesFinished = await this.AppUnitOfWork.MatchRepository.AreAllMatchesFinishedInTournament(tournamentId);

            if (!allMatchesFinished)
                return;

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);

            // For team leagues, also require all team matches to be Completed (sub-matches can be done before team-match finalization)
            if (tournament.IsTeamTournament)
            {
                var leagueStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 1);
                var teamMatches = await this.AppUnitOfWork.TeamMatchRepository.GetByStageId(leagueStage.Id!.Value);
                if (teamMatches.Any(tm => tm.Status != TeamMatchStatus.Completed))
                    return;
            }

            // The 5-minute standings cache may predate the result that just finished the league
            // (the bracket-wide invalidation in FinalizeMatchResult only runs after this method),
            // so drop it first — the winner must come from fresh data.
            await cacheService.RemoveAsync($"league_standings:{tournamentId}");

            var tournamentStandings = await this.GetLeagueStandings(tournamentId);
            var winnerStanding = tournamentStandings.FirstOrDefault();

            if (tournament.IsTeamTournament)
            {
                if (winnerStanding != null)
                {
                    var winnerParticipant = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(winnerStanding.ParticipantId);
                    tournament.WinnerTeamId = winnerParticipant.TeamId;
                }
            }
            else
            {
                tournament.WinnerUserId = winnerStanding?.UserId ?? Guid.Empty;
            }

            // Re-edits of an already-completed tournament refresh the winner but must not
            // emit a second "tournament completed" activity / notification.
            bool wasCompleted = tournament.Status == TournamentStatus.Completed;
            tournament.Status = TournamentStatus.Completed;
            // Retention clock for match evidence starts here. Left alone if it is already set, so a
            // re-finalize of an already-completed tournament cannot slide the window forward.
            tournament.EndedOn ??= DateTime.UtcNow;

            await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
            if (!wasCompleted)
            {
                await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentCompleted);
                await NotifyTournamentWinnerAsync(tournament);
                // Public "Tournament Finished" Discord announcement — separate from the
                // personal "you won" push above.
                await this.tournamentNotifier.TournamentFinished(tournament);
            }
        }

        /// <summary>
        /// Swiss advance, called after every completed Swiss match (stats already resynced and
        /// saved): once the current round fully completes, either pairs the next round from the
        /// fresh standings or — after the configured number of rounds — completes the tournament
        /// with the standings leader as winner. Re-edits of older rounds are a no-op (the later
        /// round already exists), matching how league edits behave.
        /// </summary>
        private async Task CheckAndAdvanceSwissStage(MatchEntity completedMatch)
        {
            Guid tournamentId = completedMatch.TournamentId;
            Guid stageId = completedMatch.TournamentStageId!.Value;
            int completedRound = completedMatch.RoundNumber ?? 1;

            var stageMatches = await this.AppUnitOfWork.MatchRepository.GetByStageId(stageId);

            var currentRound = stageMatches.Where(m => (m.RoundNumber ?? 1) == completedRound).ToList();
            if (currentRound.Count == 0 || !currentRound.All(m => IsFinished(m.Status)))
                return;

            // Re-editing an old result must not pair a new round — later rounds already exist.
            // (Also narrows the race window when the round's last two results land concurrently.)
            // The one thing it can still finish is the whole stage: with every round played, the winner
            // or the draw has to follow the corrected standings.
            int lastRound = stageMatches.Max(m => m.RoundNumber ?? 1);
            bool allPlayed = stageMatches.All(m => IsFinished(m.Status));
            if (lastRound > completedRound && !allPlayed)
                return;

            var participants = completedMatch.TournamentGroupId.HasValue
                ? await this.AppUnitOfWork.TournamentParticipantRepository.GetByGroupId(completedMatch.TournamentGroupId.Value)
                : await this.AppUnitOfWork.TournamentParticipantRepository.GetForLeagueResync(tournamentId);

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);
            int totalRounds = GetSwissTotalRounds(participants.Count, tournament.SwissRoundsCount);

            if (lastRound > completedRound)
            {
                if (lastRound < totalRounds) return;
                completedRound = lastRound;
            }

            // Buchholz from the freshly-resynced participant Points and the full match list of
            // this stage. Shared by the final-round branch (winner / post-stage seeding) and the
            // next-round pairing branch below.
            var opponentPointsSum = ComputeSwissOpponentPointsSum(participants, stageMatches);

            if (completedRound >= totalRounds)
            {
                // An earlier result was deleted and is still to be re-entered: the standings are not final.
                if (!allPlayed) return;

                var (knockoutSize, directBerths) = GetSwissKnockoutConfig(tournament);
                if (knockoutSize.HasValue)
                    await AdvanceSwissToPostStage(tournament, participants, knockoutSize.Value, directBerths!.Value, opponentPointsSum, stageMatches);
                else
                    await CompleteSwissTournament(tournament, participants, opponentPointsSum, stageMatches);
                return;
            }

            // Opponents already faced and byes already granted, derived from the match table.
            var playedPairs = new HashSet<(Guid, Guid)>();
            var byeCounts = new Dictionary<Guid, int>();
            foreach (var m in stageMatches)
            {
                if (m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue)
                    playedPairs.Add((m.HomeParticipantId.Value, m.AwayParticipantId.Value));
                else if (m.HomeParticipantId.HasValue)
                    byeCounts[m.HomeParticipantId.Value] = byeCounts.GetValueOrDefault(m.HomeParticipantId.Value) + 1;
            }

            var ordered = OrderForSwissStandings(participants, opponentPointsSum, stageMatches);

            var roundDuration = CalculateRoundDuration(tournament.RoundDurationMinutes);
            var (nextRoundMatches, byeParticipant) = BuildSwissRoundMatches(
                tournamentId,
                stageId,
                completedMatch.TournamentGroupId,
                completedRound + 1,
                ordered,
                playedPairs,
                byeCounts,
                roundDuration);

            foreach (var m in nextRoundMatches)
                await this.AppUnitOfWork.MatchRepository.AddEntity(m, this.UserContextReader);

            if (byeParticipant != null)
            {
                // ResyncSoloLeagueStatistics ran earlier in this request and left every group
                // participant tracked. byeParticipant is a no-tracking reload, so clear the live
                // tracked instance by Id before attaching it — otherwise EF throws "another
                // instance with the same key is already tracked" and the next round never pairs.
                // (Same idiom as the group-stage seed-update path.)
                await this.AppUnitOfWork.TournamentParticipantRepository.DetachById(byeParticipant.Id!.Value);
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(byeParticipant, this.UserContextReader);
            }

            await this.SaveAsync();
        }

        /// <summary>
        /// Swiss rounds are done and a knockout is configured: freezes the final standings into
        /// Seed (1..n) and seeds the next stage — either the play-in round (ranks D+1 .. D+2K
        /// paired best-vs-worst) or, with no play-in, the knockout bracket itself (1 vs N,
        /// 2 vs N-1, …). Idempotent: once the post stage has matches it is never drawn again. Swiss
        /// results are locked from then on (<see cref="GetDownstreamLockReasonAsync"/>) until the
        /// bracket is reset, exactly like group results.
        /// </summary>
        private async Task AdvanceSwissToPostStage(
            TournamentEntity tournament,
            List<TournamentParticipantEntity> participants,
            int knockoutSize,
            int directBerths,
            Dictionary<Guid, int> opponentPointsSum,
            IEnumerable<MatchEntity> matches)
        {
            Guid tournamentId = tournament.Id!.Value;
            bool hasPlayIn = directBerths < knockoutSize;

            var postStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 2);
            if (postStage == null) return;
            if (hasPlayIn)
            {
                if (postStage.Type != StageType.PlayIn) return;
            }
            else if (postStage.Type != StageType.SingleEliminationBracket
                     && postStage.Type != StageType.DoubleEliminationWinnersBracket)
            {
                // Direct-to-knockout: single-elim or the Winners-Bracket stage of a double-elim knockout.
                return;
            }

            if (await this.AppUnitOfWork.MatchRepository.HasMatchesForStage(postStage.Id!.Value)) return;

            // Freeze the qualification rank into Seed — it drives the play-in pairs and the
            // bracket slots, and the UI shows it next to every player.
            var ordered = OrderForSwissStandings(participants, opponentPointsSum, matches);
            for (int i = 0; i < ordered.Count; i++)
            {
                if (ordered[i].Seed != i + 1)
                {
                    ordered[i].Seed = i + 1;
                    // ResyncSoloLeagueStatistics left these participants tracked earlier in the
                    // request; ordered[i] is a no-tracking reload, so detach the live instance by
                    // Id before attaching it (else EF's identity-conflict check throws and the
                    // post-Swiss stage never seeds). Same idiom as the group-stage seed update.
                    await this.AppUnitOfWork.TournamentParticipantRepository.DetachById(ordered[i].Id!.Value);
                    await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(ordered[i], this.UserContextReader);
                }
            }

            if (hasPlayIn)
            {
                int playInPairs = knockoutSize - directBerths;
                var pool = ordered.Skip(directBerths).Take(playInPairs * 2).ToList();

                // Guarded at bracket creation, but participants are the source of truth here — a
                // mismatch means corrupted state, not user input, so keep it a 500 + ErrorLog row.
                if (pool.Count < playInPairs * 2)
                    throw new Exception($"Play-in needs {playInPairs * 2} players below rank {directBerths}, found {pool.Count}.");

                DateTime openAt = DateTime.UtcNow;
                TimeSpan? duration = CalculateRoundDuration(tournament.RoundDurationMinutes);
                DateTime? deadline = duration.HasValue ? openAt + duration.Value : null;

                for (int i = 0; i < playInPairs; i++)
                {
                    var m = CreateMatch(tournamentId, postStage.Id!.Value, 1, MatchStage.PlayIn, i);
                    m.HomeParticipantId = pool[i].Id;
                    m.AwayParticipantId = pool[pool.Count - 1 - i].Id;
                    m.RoundOpenAt = openAt;
                    m.RoundDeadline = deadline;
                    await this.AppUnitOfWork.MatchRepository.AddEntity(m, this.UserContextReader);
                }
            }
            else
            {
                await GenerateSwissKnockoutMatches(tournament, postStage, ordered.Take(knockoutSize).ToList(), playInMatches: null);
            }

            await this.SaveAsync();
        }

        /// <summary>
        /// All play-in matches are done: the direct berths (standings 1..D) and the play-in
        /// winners (ordered by their own standings rank) form the knockout field, bracketed
        /// 1 vs N, 2 vs N-1, … Idempotent via the empty-knockout check.
        /// </summary>
        private async Task CheckAndAdvancePlayInStage(MatchEntity completedMatch)
        {
            Guid tournamentId = completedMatch.TournamentId;
            Guid playInStageId = completedMatch.TournamentStageId!.Value;

            var playInMatches = await this.AppUnitOfWork.MatchRepository.GetByStageId(playInStageId);
            if (playInMatches.Count == 0 || playInMatches.Any(m => m.Status != MatchStatus.Completed)) return;

            var knockoutStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 3);
            if (knockoutStage == null) return;
            if (knockoutStage.Type != StageType.SingleEliminationBracket
                && knockoutStage.Type != StageType.DoubleEliminationWinnersBracket) return;
            if (await this.AppUnitOfWork.MatchRepository.HasMatchesForStage(knockoutStage.Id!.Value)) return;

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);
            var (knockoutSize, directBerths) = GetSwissKnockoutConfig(tournament);
            if (!knockoutSize.HasValue) return;

            // All participants (they live in the Swiss group); Seed holds the frozen
            // final-standings rank assigned by AdvanceSwissToPostStage.
            var participants = await this.AppUnitOfWork.TournamentParticipantRepository.GetEntitiesByTournamentId(tournamentId);
            var bySeed = participants.OrderBy(p => p.Seed ?? int.MaxValue).ToList();

            var winnerIds = playInMatches
                .Where(m => m.WinnerParticipantId.HasValue)
                .Select(m => m.WinnerParticipantId!.Value)
                .ToHashSet();

            var qualifiers = bySeed.Take(directBerths!.Value)
                .Concat(bySeed.Where(p => p.Id.HasValue && winnerIds.Contains(p.Id.Value)))
                .ToList();

            // Invariant during automatic advancement — nothing the reporting user did wrong, so
            // keep it a server fault (500 + ErrorLog) rather than a confusing 400.
            if (qualifiers.Count != knockoutSize.Value)
                throw new Exception($"Play-in produced {qualifiers.Count} qualifiers, expected {knockoutSize.Value}.");

            await GenerateSwissKnockoutMatches(tournament, knockoutStage, qualifiers, playInMatches);
            await this.SaveAsync();
        }

        // qualifiers[0] is the top seed. Standard bracket spread (1 vs N, 2 vs N-1, …), then each
        // play-in match gets its NextMatchId pointed at the R1 match its winner landed in, so the
        // ordinary revert / re-advance machinery covers play-in edits with no special-casing.
        private async Task GenerateSwissKnockoutMatches(
            TournamentEntity tournament,
            TournamentStageEntity knockoutStage,
            List<TournamentParticipantEntity> qualifiersInSeedOrder,
            List<MatchEntity>? playInMatches)
        {
            var seedOrder = GetStandardSeedOrder(qualifiersInSeedOrder.Count);
            var slots = seedOrder
                .Select(s => (TournamentParticipantEntity?)qualifiersInSeedOrder[s - 1])
                .ToList();

            // The knockout style is encoded in the stage created up-front: a Winners-Bracket stage
            // means the organizer chose double-elimination, with a Losers-Bracket stage right after it.
            bool useDouble = knockoutStage.Type == StageType.DoubleEliminationWinnersBracket;

            List<MatchEntity> matches;
            if (useDouble)
            {
                var lbStage = await this.AppUnitOfWork.TournamentStageRepository
                    .GetByOrder(tournament.Id!.Value, knockoutStage.Order + 1);
                if (lbStage == null || lbStage.Type != StageType.DoubleEliminationLosersBracket) return;

                matches = GenerateDoubleEliminationMatches(
                    tournament.Id!.Value, knockoutStage.Id!.Value, lbStage.Id!.Value, slots);
            }
            else
            {
                matches = GenerateEliminationMatches(
                    tournament.Id!.Value, knockoutStage.Id!.Value, slots, tournament.HasThirdPlaceMatch);
            }

            foreach (var m in matches)
                await this.AppUnitOfWork.MatchRepository.AddEntity(m, this.UserContextReader);

            if (playInMatches == null) return;

            // Play-in winners feed round 1 of the (winners) bracket. Restrict to the knockout stage
            // so LB round-1 matches (also RoundNumber 1, different stage) are never picked up.
            var firstRound = matches
                .Where(m => m.RoundNumber == 1 && m.TournamentStageId == knockoutStage.Id!.Value)
                .OrderBy(m => m.MatchOrder)
                .ToList();

            foreach (var playInMatch in playInMatches)
            {
                if (!playInMatch.WinnerParticipantId.HasValue) continue;

                for (int slot = 0; slot < slots.Count; slot++)
                {
                    if (slots[slot]?.Id != playInMatch.WinnerParticipantId) continue;

                    playInMatch.NextMatchId = firstRound[slot / 2].Id;
                    playInMatch.NextMatchHomeAwaySlot = slot % 2;
                    // playInMatch is a no-tracking reload, but the play-in result that triggered
                    // this advance is still tracked from UpdateMatchResult earlier in the request —
                    // detach the live instance by Id before attaching this copy, or EF's identity
                    // conflict throws and the knockout is never drawn. Same idiom as the Swiss bye
                    // and post-stage seeding paths.
                    await this.AppUnitOfWork.MatchRepository.DetachById(playInMatch.Id!.Value);
                    await this.AppUnitOfWork.MatchRepository.UpdateEntity(playInMatch, this.UserContextReader);
                    break;
                }
            }
        }

        // Winner comes straight from the freshly-resynced participant entities — deliberately
        // not GetLeagueStandings, whose 5-minute cache may predate the final result.
        private async Task CompleteSwissTournament(
            TournamentEntity tournament,
            List<TournamentParticipantEntity> participants,
            Dictionary<Guid, int> opponentPointsSum,
            IEnumerable<MatchEntity> matches)
        {
            var winner = OrderForSwissStandings(participants, opponentPointsSum, matches).FirstOrDefault();
            if (winner == null) return;

            // Re-edits of the final round refresh the winner but must not emit a second
            // "tournament completed" activity.
            bool wasCompleted = tournament.Status == TournamentStatus.Completed;

            tournament.WinnerUserId = winner.UserId;
            tournament.Status = TournamentStatus.Completed;
            // Retention clock for match evidence starts here. Left alone if it is already set, so a
            // re-finalize of an already-completed tournament cannot slide the window forward.
            tournament.EndedOn ??= DateTime.UtcNow;
            await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
            await this.SaveAsync();

            if (!wasCompleted)
            {
                await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentCompleted);
                await NotifyTournamentWinnerAsync(tournament);
                // Public "Tournament Finished" Discord announcement — separate from the
                // personal "you won" push above.
                await this.tournamentNotifier.TournamentFinished(tournament);
            }
        }

        // Standings order shared by Swiss pairing and winner selection. Tiebreaker chain:
        //   points → Buchholz (sum of opponents' points) → goal difference → head-to-head → goals for → random seed.
        // Buchholz is the standard Swiss-tournament tiebreaker — rewards facing tougher schedules.
        // Head-to-head (applied among rows tied on points+Buchholz+GD) is threaded in so the actual
        // qualification/winner order matches the displayed standings table — see BuildGroupStandings.
        // Byes contribute 0 (no opponent). `opponentPointsSum`/`matches` may be null for legacy callers
        // that don't have the stage's data at hand (those fall back to the shorter chain).
        private static List<TournamentParticipantEntity> OrderForSwissStandings(
            List<TournamentParticipantEntity> participants,
            Dictionary<Guid, int>? opponentPointsSum = null,
            IEnumerable<MatchEntity>? matches = null)
        {
            var ordered = participants
                .OrderByDescending(p => p.Points)
                .ThenByDescending(p => opponentPointsSum != null && p.Id.HasValue
                    ? opponentPointsSum.GetValueOrDefault(p.Id.Value)
                    : 0)
                .ThenByDescending(p => p.GoalsFor - p.GoalsAgainst)
                .ThenByDescending(p => p.GoalsFor)
                .ThenBy(p => p.Seed ?? 999)
                .ToList();

            // Head-to-head among players tied on points+Buchholz+GD — mirrors the displayed table.
            // Rows still tied after H2H keep their inbound order, so goals-for → seed remain the
            // final word (matching BuildGroupStandings, which falls back to goals-for → name).
            if (matches != null)
            {
                ResolveHeadToHeadInTiedChunks(
                    ordered,
                    p => p.Id!.Value,
                    p => (p.Points,
                          opponentPointsSum != null && p.Id.HasValue ? opponentPointsSum.GetValueOrDefault(p.Id.Value) : 0,
                          p.GoalsFor - p.GoalsAgainst),
                    BuildSoloH2HGames(matches));
            }

            return ordered;
        }

        // Buchholz score for every participant: sum of Points of every opponent actually played
        // (one contribution per completed match, so a forced rematch counts twice — standard
        // Buchholz). Byes (no away side) and still-pending matches contribute nothing: counting
        // a freshly-paired but unplayed opponent would bump everyone's OPP the moment a round is
        // drawn. In the advance path all stage matches are completed, so the filter is a no-op
        // there — it only corrects the mid-round standings display. O(matches + participants).
        private static Dictionary<Guid, int> ComputeSwissOpponentPointsSum(
            List<TournamentParticipantEntity> participants,
            IEnumerable<MatchEntity> matches)
        {
            var pointsById = participants
                .Where(p => p.Id.HasValue)
                .ToDictionary(p => p.Id!.Value, p => p.Points);

            var result = new Dictionary<Guid, int>(participants.Count);
            foreach (var p in participants)
                if (p.Id.HasValue) result[p.Id.Value] = 0;

            foreach (var m in matches)
            {
                if (m.Status != MatchStatus.Completed) continue;
                if (!m.HomeParticipantId.HasValue || !m.AwayParticipantId.HasValue) continue;
                var home = m.HomeParticipantId.Value;
                var away = m.AwayParticipantId.Value;
                if (pointsById.TryGetValue(away, out int awayPoints) && result.ContainsKey(home))
                    result[home] += awayPoints;
                if (pointsById.TryGetValue(home, out int homePoints) && result.ContainsKey(away))
                    result[away] += homePoints;
            }
            return result;
        }

        private async Task ProcessTeamMatchResult(MatchEntity completedSubMatch)
        {
            var teamMatch = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(completedSubMatch.TeamMatchId!.Value);
            if (teamMatch == null) return;

            var subMatches = teamMatch.SubMatches;

            // Check if all sub-matches are terminal: played (Completed) or administratively voided
            // (NoShow — a double walkover; contributes nothing to the aggregation).
            var spareDecider = await FindSpareDeciderAsync(completedSubMatch, teamMatch);
            if (!subMatches.All(sm => sm == spareDecider || IsFinished(sm.Status)))
                return;

            // Atomic CAS: only one concurrent request can flip Status from Pending to Processing.
            // The losing request sees affected == 0 and exits without double-finalizing.
            bool claimed = await this.AppUnitOfWork.TeamMatchRepository.TryClaimForProcessing(teamMatch.Id!.Value);
            if (!claimed) return;

            // Sync local tracker with the value just written by ExecuteUpdate, so the next
            // SaveChanges doesn't try to write a stale Pending back.
            teamMatch.Status = TeamMatchStatus.Processing;

            try
            {
                if (spareDecider != null)
                {
                    // Saved together with the finalized tie below. The nominations were for this game
                    // only: should the tie ever finish level again, the captains choose anew.
                    teamMatch.SubMatches.Remove(spareDecider);
                    teamMatch.HomeTeamRepresentativeUserId = null;
                    teamMatch.AwayTeamRepresentativeUserId = null;
                    await this.AppUnitOfWork.MatchRepository.HardDeleteEntity(spareDecider);
                }

                await ProcessTeamMatchResultInner(completedSubMatch, teamMatch);
            }
            catch
            {
                // Release the claim so a retry (or revert + re-submit) can re-finalize this fixture.
                // Best-effort — if even the release fails the row stays in Processing, but that's
                // strictly safer than swallowing the original exception.
                try
                {
                    teamMatch.Status = TeamMatchStatus.Pending;
                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);
                    await this.SaveAsync();
                }
                catch { /* let the original exception surface */ }

                throw;
            }
        }

        /// <summary>
        /// The tie-break game of a knockout tie that no longer needs one: a correction settled the tie
        /// while the decider was still waiting to be played, and nobody is going to play it. Null while
        /// the tie is level, and for a decider with anything on it (a report, a verified recording,
        /// evidence) — that one was played, or is being played, and its result still counts.
        /// </summary>
        private async Task<MatchEntity?> FindSpareDeciderAsync(MatchEntity reported, TeamMatchEntity teamMatch)
        {
            if (!IsElimination(reported.TournamentStage?.Type)) return null;

            var open = teamMatch.SubMatches.Where(sm => !IsFinished(sm.Status)).ToList();
            if (open.Count != 1) return null;

            // Same rule the team-match screen tells a decider by (TeamMatchService).
            var decider = open[0];
            if ((decider.MatchOrder ?? 0) < (teamMatch.MatchOrder ?? 0) + 1000 || !IsOpenMatch(decider)) return null;

            // An open game has no winner and no goals, so it weighs nothing here.
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(teamMatch.TournamentId);
            if (EvaluateTeamResult(teamMatch, tournament.TeamWinCondition).Winner == null) return null;

            var id = new List<Guid> { decider.Id!.Value };
            return await this.AppUnitOfWork.MatchEvidenceRepository.AnyForMatches(id, includeSoftDeleted: true)
                || await this.AppUnitOfWork.MatchResultVerificationRepository.AnyVerifiedForMatches(id)
                ? null
                : decider;
        }

        private async Task<bool> TeamWinnerUnchangedAsync(MatchEntity match, SubmittedSeries series)
        {
            // Evaluate the proposed score on a detached snapshot using the same rules as advancement.
            var parent = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(match.TeamMatchId!.Value);
            if (parent == null || parent.Status != TeamMatchStatus.Completed || !parent.WinnerTeamParticipantId.HasValue)
                return false;

            var game = parent.SubMatches.SingleOrDefault(m => m.Id == match.Id);
            if (game == null) return false;
            ApplySeriesToMatch(game, series);
            game.WinnerParticipantId = SeriesWinner(game, series);
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(parent.TournamentId);
            return EvaluateTeamResult(parent, tournament.TeamWinCondition).Winner == parent.WinnerTeamParticipantId;
        }

        private static (Guid? Winner, int HomeGoals, int AwayGoals, bool NothingPlayed) EvaluateTeamResult(
            TeamMatchEntity teamMatch, TeamWinCondition condition)
        {
            var subMatches = teamMatch.SubMatches;
            // Count wins per team and aggregate scores. NoShow (double-walkover) games carry no
            // winner and null scores, so they contribute nothing here by construction.
            int homeWins = 0, awayWins = 0;
            int homeTotalScore = 0, awayTotalScore = 0;

            foreach (var sm in subMatches)
            {
                if (sm.WinnerParticipantId == sm.HomeParticipantId)
                    homeWins++;
                else if (sm.WinnerParticipantId == sm.AwayParticipantId)
                    awayWins++;

                // Real goals, not the headline: a Bo3 sub-match won 2–1 under MatchWins carries a
                // headline of 2, which would turn the tie's aggregate score into a second win tally.
                // Null on pre-series sub-matches, where the headline IS the score.
                homeTotalScore += sm.HomeGoalsTotal ?? sm.HomeUserScore ?? 0;
                awayTotalScore += sm.AwayGoalsTotal ?? sm.AwayUserScore ?? 0;
            }

            // Every game voided as a double walkover → the whole tie is void: closed with no winner,
            // nothing awarded. Deliberately NOT a draw (league would hand each team a point they
            // never played for) and NOT a tie-break (there is nobody to tie-break between).
            bool nothingPlayed = subMatches.All(sm => sm.Status == MatchStatus.NoShow);

            Guid? winnerTeamParticipantId = null;

            if (condition == TeamWinCondition.AggregateScore)
            {
                // Primary: aggregate score, tiebreaker: match wins
                if (homeTotalScore != awayTotalScore)
                {
                    winnerTeamParticipantId = homeTotalScore > awayTotalScore
                        ? teamMatch.HomeTeamParticipantId
                        : teamMatch.AwayTeamParticipantId;
                }
                else if (homeWins != awayWins)
                {
                    winnerTeamParticipantId = homeWins > awayWins
                        ? teamMatch.HomeTeamParticipantId
                        : teamMatch.AwayTeamParticipantId;
                }
            }
            else
            {
                // MatchWins: winner is determined solely by match wins — ties go straight to TieBreakRequired
                if (homeWins != awayWins)
                {
                    winnerTeamParticipantId = homeWins > awayWins
                        ? teamMatch.HomeTeamParticipantId
                        : teamMatch.AwayTeamParticipantId;
                }
            }
            return (winnerTeamParticipantId, homeTotalScore, awayTotalScore, nothingPlayed);
        }

        private async Task ProcessTeamMatchResultInner(MatchEntity completedSubMatch, TeamMatchEntity teamMatch)
        {
            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(teamMatch.TournamentId);
            var stageType = completedSubMatch.TournamentStage?.Type;
            bool isLeagueOrGroup = stageType == StageType.League || stageType == StageType.GroupStage;
            var (winnerTeamParticipantId, homeTotalScore, awayTotalScore, nothingPlayed) =
                EvaluateTeamResult(teamMatch, tournament.TeamWinCondition);
            // League/Group: draws are allowed, never TieBreakRequired
            if (isLeagueOrGroup)
            {
                teamMatch.WinnerTeamParticipantId = winnerTeamParticipantId;
                teamMatch.Status = TeamMatchStatus.Completed;
                await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);

                var homePart = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(teamMatch.HomeTeamParticipantId!.Value);
                var awayPart = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(teamMatch.AwayTeamParticipantId!.Value);

                if (nothingPlayed)
                {
                    // A voided fixture (all games double-walkover'd) awards NOTHING — no points, no
                    // draw, no goals — but it is still a fixture both teams played and lost, so
                    // neither sits a match short of the rest of the table. The round completes as
                    // if it had been played. Mirror of ApplyDoubleNoShowStats on the solo side.
                    homePart.Losses++;
                    awayPart.Losses++;
                }
                else
                {
                    homePart.GoalsFor += homeTotalScore; homePart.GoalsAgainst += awayTotalScore;
                    awayPart.GoalsFor += awayTotalScore; awayPart.GoalsAgainst += homeTotalScore;

                    if (winnerTeamParticipantId == teamMatch.HomeTeamParticipantId)
                    { homePart.Wins++; homePart.Points += 3; awayPart.Losses++; }
                    else if (winnerTeamParticipantId == teamMatch.AwayTeamParticipantId)
                    { awayPart.Wins++; awayPart.Points += 3; homePart.Losses++; }
                    else
                    { homePart.Draws++; homePart.Points += 1; awayPart.Draws++; awayPart.Points += 1; }
                }

                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(homePart, this.UserContextReader);
                await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(awayPart, this.UserContextReader);

                await this.SaveAsync();

                await this.AppUnitOfWork.TournamentParticipantRepository.DetachEntity(homePart);
                await this.AppUnitOfWork.TournamentParticipantRepository.DetachEntity(awayPart);

                if (stageType == StageType.GroupStage)
                    await CheckAndAdvanceGroupStage(teamMatch.TournamentId, teamMatch.TournamentStageId!.Value);
                else
                    await CheckAndCompleteLeague(teamMatch.TournamentId);

                await cacheService.RemoveByPatternAsync($"bracket:{teamMatch.TournamentId}:*");
                await cacheService.RemoveByPatternAsync($"bracket:v3:{teamMatch.TournamentId}:*");
                await cacheService.RemoveAsync($"league_standings:{teamMatch.TournamentId}");
                await cacheService.RemoveByPatternAsync($"pdf:bracket:{teamMatch.TournamentId}:*");
                await cacheService.RemoveAsync($"tournament:{teamMatch.TournamentId}");
                return;
            }

            if (winnerTeamParticipantId == null && !nothingPlayed)
            {
                // Both primary and tiebreaker are tied
                teamMatch.Status = TeamMatchStatus.TieBreakRequired;
                await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);
                await this.SaveAsync();
                await cacheService.RemoveByPatternAsync($"bracket:{teamMatch.TournamentId}:*");
                await cacheService.RemoveByPatternAsync($"bracket:v3:{teamMatch.TournamentId}:*");
                await cacheService.RemoveAsync($"league_standings:{teamMatch.TournamentId}");
                await cacheService.RemoveByPatternAsync($"pdf:bracket:{teamMatch.TournamentId}:*");
                await cacheService.RemoveAsync($"tournament:{teamMatch.TournamentId}");

                // Both captains must now nominate a representative — tell them, with a deep link
                // straight into the team-match screen where the picker lives.
                await NotifyTieBreakCaptainsAsync(teamMatch);
                return;
            }

            // Winner determined — or an all-walkover void (winner null): a Completed team match with
            // no WinnerTeamParticipantId is the codebase's dead-feeder signal (TeamSourceProducesWinner)
            // — both teams are out, nothing advances from here and no loser drops anywhere; the settle
            // pass below walks the sibling opponent (and any forced chain) onward.
            teamMatch.WinnerTeamParticipantId = winnerTeamParticipantId;
            teamMatch.Status = TeamMatchStatus.Completed;
            await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(teamMatch, this.UserContextReader);

            await AdvanceTeamMatchDownstream(tournament, teamMatch, winnerTeamParticipantId);

            await this.SaveAsync();

            // A result (or void) landing next to a slot whose feeder was earlier voided means that
            // team now advances by walkover — no-op unless a dead feeder exists. Runs last, on
            // committed state (it clears the change tracker). Mirrors the solo settle hook.
            await SettleForcedTeamWalkovers(teamMatch.TournamentId);

            await cacheService.RemoveByPatternAsync($"bracket:{teamMatch.TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{teamMatch.TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{teamMatch.TournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{teamMatch.TournamentId}:*");
            await cacheService.RemoveAsync($"tournament:{teamMatch.TournamentId}");
        }

        // Downstream half of a decided (or voided) elimination team match: loser drop-in routing,
        // next-slot placement, Grand Final / reset handling and terminal tournament completion.
        // Shared by the aggregation path (ProcessTeamMatchResultInner) and the settle pass
        // (SettleOneForcedTeamWalkover). winnerTeamParticipantId == null means the match was voided:
        // nothing advances and no loser drops — only the terminal completion check still runs, so a
        // voided third-place play-off can finish a tournament whose final is already played (a voided
        // FINAL declares no champion and deliberately leaves the tournament in progress — recoverable
        // by delete-result on its games).
        private async Task AdvanceTeamMatchDownstream(TournamentEntity tournament, TeamMatchEntity teamMatch, Guid? winnerTeamParticipantId)
        {
            // Route the loser into its drop-in target: the third-place play-off (single-elim) or
            // the Losers Bracket match (double-elim). The slot override pins the DE destination
            // (a WB loser always lands in the away slot); single-elim leaves it null → MatchOrder%2.
            // A void has no loser to route (a null winner must NOT make "the other side" a loser).
            if (teamMatch.NextTeamMatchLoserBracketId.HasValue && winnerTeamParticipantId.HasValue)
            {
                var loserTeamParticipantId = winnerTeamParticipantId == teamMatch.HomeTeamParticipantId
                    ? teamMatch.AwayTeamParticipantId
                    : teamMatch.HomeTeamParticipantId;

                if (loserTeamParticipantId.HasValue)
                {
                    var loserBracketMatch = await this.AppUnitOfWork.TeamMatchRepository.ShallowGetByIdOrThrowIfNull(teamMatch.NextTeamMatchLoserBracketId.Value);

                    bool loserIsHomeSlot = teamMatch.NextTeamMatchLoserBracketHomeAwaySlot.HasValue
                        ? teamMatch.NextTeamMatchLoserBracketHomeAwaySlot.Value == 0
                        : (teamMatch.MatchOrder % 2) == 0;
                    if (loserIsHomeSlot)
                        loserBracketMatch.HomeTeamParticipantId = loserTeamParticipantId;
                    else
                        loserBracketMatch.AwayTeamParticipantId = loserTeamParticipantId;

                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(loserBracketMatch, this.UserContextReader);

                    // Once both sides are in, create the drop-in target's sub-matches.
                    if (loserBracketMatch.HomeTeamParticipantId.HasValue && loserBracketMatch.AwayTeamParticipantId.HasValue)
                        await CreateSubMatchesForTeamMatch(loserBracketMatch);
                }
            }

            // Advance or complete
            if (teamMatch.NextTeamMatchId.HasValue)
            {
                // Void: nothing to place — the settle pass handles the now-forced downstream match.
                if (winnerTeamParticipantId.HasValue)
                {
                    var nextTeamMatch = await this.AppUnitOfWork.TeamMatchRepository.ShallowGetByIdOrThrowIfNull(teamMatch.NextTeamMatchId.Value);

                    bool isHomeSlot = teamMatch.NextTeamMatchHomeAwaySlot.HasValue
                        ? teamMatch.NextTeamMatchHomeAwaySlot.Value == 0
                        : (teamMatch.MatchOrder % 2) == 0;
                    if (isHomeSlot)
                        nextTeamMatch.HomeTeamParticipantId = winnerTeamParticipantId;
                    else
                        nextTeamMatch.AwayTeamParticipantId = winnerTeamParticipantId;

                    await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(nextTeamMatch, this.UserContextReader);

                    // If next team match now has both participants, create sub-matches for it
                    if (nextTeamMatch.HomeTeamParticipantId.HasValue && nextTeamMatch.AwayTeamParticipantId.HasValue)
                    {
                        await CreateSubMatchesForTeamMatch(nextTeamMatch);
                    }
                }
            }
            else if (teamMatch.IsGrandFinal)
            {
                // DE Grand Final. Home = WB champion (undefeated); away = LB champion (one loss). If
                // the LB champion wins, both now hold one loss → a single reset final decides the title.
                // A voided Grand Final declares no champion — the tournament stays in progress.
                if (winnerTeamParticipantId.HasValue)
                {
                    bool lbChampionWon = winnerTeamParticipantId == teamMatch.AwayTeamParticipantId;
                    if (lbChampionWon)
                        await CreateTeamGrandFinalReset(teamMatch);
                    else
                        await CompleteTeamTournament(tournament, winnerTeamParticipantId);
                }
            }
            else if (teamMatch.IsGrandFinalReset)
            {
                // Reset final: its winner is the champion. (A voided reset declares none.)
                if (winnerTeamParticipantId.HasValue)
                    await CompleteTeamTournament(tournament, winnerTeamParticipantId);
            }
            else
            {
                // Terminal team match: the championship final or the third-place play-off. With a third-place
                // play-off the tournament is finished only once BOTH are played, and the champion is always
                // the winner of the final (never the third-place match).
                var stageMatches = await this.AppUnitOfWork.TeamMatchRepository.GetByStageId(teamMatch.TournamentStageId!.Value);
                var finalTeamMatch = stageMatches.FirstOrDefault(tm => !tm.NextTeamMatchId.HasValue && !tm.IsThirdPlace);
                var thirdPlaceTeamMatch = stageMatches.FirstOrDefault(tm => tm.IsThirdPlace);

                // The in-flight match isn't saved as Completed yet, so treat it as done via the Id shortcut.
                bool finalDone = finalTeamMatch != null && (finalTeamMatch.Id == teamMatch.Id || finalTeamMatch.Status == TeamMatchStatus.Completed);
                bool thirdPlaceDone = thirdPlaceTeamMatch == null || thirdPlaceTeamMatch.Id == teamMatch.Id || thirdPlaceTeamMatch.Status == TeamMatchStatus.Completed;

                if (finalDone && thirdPlaceDone)
                {
                    var championParticipantId = finalTeamMatch!.Id == teamMatch.Id
                        ? winnerTeamParticipantId
                        : finalTeamMatch.WinnerTeamParticipantId;

                    // A voided final produces no champion — leave the tournament in progress
                    // (mirrors the solo settle pass, which never completes a tournament off a void).
                    if (championParticipantId.HasValue)
                    {
                        var winnerParticipant = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(championParticipantId.Value);

                        if (winnerParticipant.TeamId.HasValue)
                        {
                            tournament.WinnerTeamId = winnerParticipant.TeamId;
                        }

                        bool wasCompleted = tournament.Status == TournamentStatus.Completed;
                        tournament.Status = TournamentStatus.Completed;
                        // Retention clock for match evidence starts here. Left alone if it is already set, so a
                        // re-finalize of an already-completed tournament cannot slide the window forward.
                        tournament.EndedOn ??= DateTime.UtcNow;
                        await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
                        if (!wasCompleted)
                        {
                            await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentCompleted);
                            await NotifyTournamentWinnerAsync(tournament);
                            // Public "Tournament Finished" Discord announcement — separate from the
                            // personal "you won" push above.
                            await this.tournamentNotifier.TournamentFinished(tournament);
                        }
                    }
                }
            }
        }

        private async Task CompleteTeamTournament(TournamentEntity tournament, Guid? championParticipantId)
        {
            if (championParticipantId.HasValue)
            {
                var winnerParticipant = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(championParticipantId.Value);
                if (winnerParticipant.TeamId.HasValue)
                    tournament.WinnerTeamId = winnerParticipant.TeamId;
            }

            bool wasCompleted = tournament.Status == TournamentStatus.Completed;
            tournament.Status = TournamentStatus.Completed;
            // Retention clock for match evidence starts here. Left alone if it is already set, so a
            // re-finalize of an already-completed tournament cannot slide the window forward.
            tournament.EndedOn ??= DateTime.UtcNow;
            await this.AppUnitOfWork.TournamentRepository.UpdateEntity(tournament, this.UserContextReader);
            if (!wasCompleted)
            {
                await this.hubActivityService.LogActivity(tournament.HubId!.Value, tournament.Id!.Value, HubActivityType.TournamentCompleted);
                await NotifyTournamentWinnerAsync(tournament);
                // Public "Tournament Finished" Discord announcement — separate from the
                // personal "you won" push above.
                await this.tournamentNotifier.TournamentFinished(tournament);
            }
        }

        // Team mirror of CreateGrandFinalReset: lazily creates the reset Grand Final when the LB
        // champion wins the first one. Idempotent. Links GF1.NextTeamMatchId → reset so the existing
        // downstream-lock + revert machinery treats the reset as the round past the Grand Final, then
        // builds the reset's sub-matches (both finalists are already known).
        private async Task CreateTeamGrandFinalReset(TeamMatchEntity grandFinal)
        {
            if (grandFinal.NextTeamMatchId.HasValue) return;

            var reset = new TeamMatchEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = grandFinal.TournamentId,
                TournamentStageId = grandFinal.TournamentStageId,
                HomeTeamParticipantId = grandFinal.HomeTeamParticipantId, // WB champion
                AwayTeamParticipantId = grandFinal.AwayTeamParticipantId, // LB champion
                RoundNumber = (grandFinal.RoundNumber ?? 1) + 1,
                MatchOrder = 0,
                Status = TeamMatchStatus.Pending,
                IsUpperBracket = true,
                IsGrandFinalReset = true
            };
            await this.AppUnitOfWork.TeamMatchRepository.AddEntity(reset, this.UserContextReader);

            grandFinal.NextTeamMatchId = reset.Id;
            grandFinal.NextTeamMatchHomeAwaySlot = 0;
            await this.AppUnitOfWork.TeamMatchRepository.UpdateEntity(grandFinal, this.UserContextReader);

            await CreateSubMatchesForTeamMatch(reset);
        }

        private async Task CreateSubMatchesForTeamMatch(TeamMatchEntity teamMatch, int? teamSizeOverride = null)
        {
            var existing = await this.AppUnitOfWork.TeamMatchRepository.GetByIdWithSubMatches(teamMatch.Id!.Value);
            if (existing != null && existing.SubMatches.Count > 0)
                return;

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(teamMatch.TournamentId);
            int teamSize = teamSizeOverride ?? tournament.TeamSize ?? 1;

            var homeMembers = await GetShuffledTeamMembers(teamMatch.HomeTeamParticipantId);
            var awayMembers = await GetShuffledTeamMembers(teamMatch.AwayTeamParticipantId);

            // A tie's games are only created once both teams are known — normally long after the
            // organizer set that round's deadline, and SetRoundDeadline can only stamp rows that
            // already exist. Born with no RoundDeadline they show "no deadline" in the app and are
            // skipped by the reminder sweep, so inherit whatever the rest of the round plays to.
            int roundNumber = teamMatch.RoundNumber ?? 1;
            var roundDeadline = await GetRoundDeadline(teamMatch.TournamentStageId!.Value, roundNumber);

            for (int j = 0; j < teamSize; j++)
            {
                var subMatch = CreateMatch(
                    teamMatch.TournamentId,
                    teamMatch.TournamentStageId!.Value,
                    roundNumber,
                    MatchStage.GroupStage,
                    (teamMatch.MatchOrder ?? 0) * teamSize + j);
                subMatch.TeamMatchId = teamMatch.Id;
                subMatch.RoundDeadline = roundDeadline;
                subMatch.HomeParticipantId = teamMatch.HomeTeamParticipantId;
                subMatch.AwayParticipantId = teamMatch.AwayTeamParticipantId;
                subMatch.HomeUserId = j < homeMembers.Count ? homeMembers[j].UserId : null;
                subMatch.AwayUserId = j < awayMembers.Count ? awayMembers[j].UserId : null;

                await this.AppUnitOfWork.MatchRepository.AddEntity(subMatch, this.UserContextReader);
            }
        }

        // The deadline the rest of this round is already playing to. Max ignores rows that never
        // got one; null means the round genuinely has no deadline set.
        private async Task<DateTime?> GetRoundDeadline(Guid stageId, int roundNumber)
        {
            var roundMatches = await this.AppUnitOfWork.MatchRepository.GetByStageAndRound(stageId, roundNumber);
            return roundMatches.Count == 0 ? null : roundMatches.Max(m => m.RoundDeadline);
        }

        private async Task<List<TournamentTeamMemberEntity>> GetShuffledTeamMembers(Guid? teamParticipantId)
        {
            if (!teamParticipantId.HasValue)
                return new List<TournamentTeamMemberEntity>();

            var participant = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(teamParticipantId.Value);
            if (!participant.TeamId.HasValue)
                return new List<TournamentTeamMemberEntity>();

            // Starters only — see ShuffleMembersFromMap. A team that benched someone since the last
            // round fields the current lineup here, which is exactly the point of the bench.
            var members = await this.AppUnitOfWork.TournamentTeamMemberRepository.GetByTeamId(participant.TeamId.Value);
            return members.Where(m => m.UserId.HasValue && !m.IsReserve).OrderBy(_ => Guid.NewGuid()).ToList();
        }

        private async Task CheckAndAdvanceGroupStage(Guid tournamentId, Guid groupStageId)
        {
            var allGroupMatches = await this.AppUnitOfWork.MatchRepository.GetByStageId(groupStageId);

            if (allGroupMatches == null || !allGroupMatches.Any()) return;
            if (!allGroupMatches.All(m => IsFinished(m.Status))) return;

            var knockoutStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 2);
            if (knockoutStage == null) return;

            // A Winners-Bracket stage at the knockout slot means the organizer chose double-elim
            // (solo only — the team path always creates a single-elim knockout stage).
            bool useDoubleKnockout = knockoutStage.Type == StageType.DoubleEliminationWinnersBracket;
            if (!useDoubleKnockout && knockoutStage.Type != StageType.SingleEliminationBracket) return;

            bool hasMatches = await this.AppUnitOfWork.MatchRepository.HasMatchesForStage(knockoutStage.Id!.Value);
            if (hasMatches) return;

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);

            // Team matches feed the team-vs-team H2H tiebreaker below; loaded once and reused. For team
            // tournaments every team match must also be finalized before the bracket can be drawn.
            var stageTeamMatches = tournament.IsTeamTournament
                ? await this.AppUnitOfWork.TeamMatchRepository.GetByStageId(groupStageId)
                : new List<TeamMatchEntity>();
            if (tournament.IsTeamTournament && stageTeamMatches.Any(tm => tm.Status != TeamMatchStatus.Completed))
                return;

            var groupStage = await this.AppUnitOfWork.TournamentStageRepository.GetWithGroupsAndMatches(groupStageId);
            if (groupStage == null || groupStage.TournamentGroups == null) return;

            var qualifiers = new List<(TournamentParticipantEntity participant, int groupRank, string groupName)>();
            int qualifiersPerGroup = groupStage.QualifiedPlayersCount ?? 1;

            foreach (var group in groupStage.TournamentGroups.OrderBy(g => GroupNaming.SortKey(g.Name)))
            {
                var groupParticipants = await this.AppUnitOfWork.TournamentParticipantRepository.GetByGroupIdWithNames(group.Id!.Value);

                var sorted = groupParticipants
                    .OrderByDescending(p => p.Points)
                    .ThenByDescending(p => p.GoalsFor - p.GoalsAgainst)
                    .ThenByDescending(p => p.GoalsFor)
                    .ThenBy(p => p.Team?.TeamName ?? p.User?.Username ?? p.UserId!.Value.ToString(), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // H2H between rows tied on (Points, GD): mini-table from the games played strictly
                // between the tied participants — team groups use the team-vs-team results, solo groups
                // the per-match scores. Decides knockout qualification before the alphabetical fallback.
                var groupParticipantIds = groupParticipants.Select(gp => gp.Id!.Value).ToHashSet();
                var h2hGames = tournament.IsTeamTournament
                    ? BuildTeamH2HGames(stageTeamMatches.Where(tm =>
                        tm.HomeTeamParticipantId.HasValue && groupParticipantIds.Contains(tm.HomeTeamParticipantId.Value)))
                    : BuildSoloH2HGames(allGroupMatches.Where(m => m.TournamentGroupId == group.Id));
                ResolveHeadToHeadInTiedChunks(
                    sorted,
                    p => p.Id!.Value,
                    p => (p.Points, 0, p.GoalsFor - p.GoalsAgainst),
                    h2hGames);

                for (int rank = 0; rank < Math.Min(qualifiersPerGroup, sorted.Count); rank++)
                {
                    qualifiers.Add((sorted[rank], rank + 1, group.Name));
                }
            }

            // Invariant during automatic stage advancement (qualifier config was validated at
            // creation) — a server fault, not something the reporting user can fix.
            if (qualifiers.Count < 2) throw new Exception("Not enough qualifiers to create knockout bracket.");

            int totalQualifiers = qualifiers.Count;
            var rand = new Random();

            // The knockout bracket is padded up to the next power of two; the empty slots become byes
            // that the generators auto-advance. Seeds are handed out pot by pot (group winners first),
            // so the strongest qualifiers take the top seeds — and therefore the byes.
            int bracketSize = GetNextPowerOfTwo(totalQualifiers);
            var seedOrder = GetStandardSeedOrder(bracketSize);

            // Pots by group finish: pot 1 = group winners, pot 2 = runners-up, ... Within a pot every
            // team is from a different group, so the only same-group risk is a round-1 meeting between
            // teams of a different rank from the same group.
            var pots = qualifiers
                .GroupBy(q => q.groupRank)
                .OrderBy(g => g.Key)
                .Select(g => g.ToList())
                .ToList();

            // Try several random within-pot orderings and keep the bracket with the fewest round-1
            // same-group meetings (primary) and the best spread of each group's teams across the two
            // halves (secondary). Pot order is preserved, so winners always outrank runners-up.
            Dictionary<Guid, int> seedMap = null!;
            List<TournamentParticipantEntity?> bracketSlots = null!;
            int bestScore = int.MaxValue;

            for (int attempt = 0; attempt < 500; attempt++)
            {
                var seedToParticipant = new Dictionary<int, TournamentParticipantEntity>();
                int seed = 1;
                foreach (var pot in pots)
                    foreach (var q in pot.OrderBy(_ => rand.Next()))
                        seedToParticipant[seed++] = q.participant;

                var slots = seedOrder
                    .Select(s => seedToParticipant.TryGetValue(s, out var p) ? p : (TournamentParticipantEntity?)null)
                    .ToList();

                int round1Clashes = 0;
                for (int i = 0; i + 1 < slots.Count; i += 2)
                {
                    var home = slots[i];
                    var away = slots[i + 1];
                    if (home != null && away != null && home.TournamentGroupId == away.TournamentGroupId)
                        round1Clashes++;
                }

                int half = slots.Count / 2;
                var topGroups = slots.Take(half).Where(p => p != null).Select(p => p!.TournamentGroupId).ToList();
                var bottomGroups = slots.Skip(half).Where(p => p != null).Select(p => p!.TournamentGroupId).ToList();
                int halfClashes = (topGroups.Count - topGroups.Distinct().Count())
                                + (bottomGroups.Count - bottomGroups.Distinct().Count());

                // Round-1 separation dominates; the half spread only breaks ties between clean draws.
                int score = round1Clashes * 1000 + halfClashes;
                if (score < bestScore)
                {
                    bestScore = score;
                    bracketSlots = slots;
                    seedMap = seedToParticipant.ToDictionary(kv => kv.Value.Id!.Value, kv => kv.Key);
                }

                if (bestScore == 0) break;
            }

            foreach (var q in qualifiers)
            {
                var participantId = q.participant.Id!.Value;
                if (seedMap.TryGetValue(participantId, out int newSeed))
                {
                    // ResyncSoloLeagueStatistics ran earlier in this request and left
                    // the participants of the just-completed group tracked. DetachEntity
                    // by reference detaches the no-tracking copy, not the live tracked
                    // instance — so we have to clear by Id before attaching `fresh`.
                    await this.AppUnitOfWork.TournamentParticipantRepository.DetachById(participantId);
                    var fresh = await this.AppUnitOfWork.TournamentParticipantRepository.GetByIdOrThrowIfNull(participantId);
                    fresh.Seed = newSeed;
                    await this.AppUnitOfWork.TournamentParticipantRepository.UpdateEntity(fresh, this.UserContextReader);
                    q.participant.Seed = newSeed;
                }
            }

            await PopulateKnockoutFromSlots(tournament, tournamentId, knockoutStage, useDoubleKnockout, bracketSlots, rand);

            await this.SaveAsync();
        }

        // Builds the knockout fixtures (team or solo, single- or double-elim) from an ordered slot list
        // (nulls = byes) into the prepared knockout stage(s). Shared by the automatic group→knockout draw
        // and the manual re-seed regenerate path. The caller is responsible for SaveChanges.
        private async Task PopulateKnockoutFromSlots(
            TournamentEntity tournament,
            Guid tournamentId,
            TournamentStageEntity knockoutStage,
            bool useDoubleKnockout,
            List<TournamentParticipantEntity?> bracketSlots,
            Random rand)
        {
            int bracketSize = bracketSlots.Count;
            var realQualifiers = bracketSlots.Where(s => s != null).Select(s => s!).ToList();
            int totalQualifiers = realQualifiers.Count;

            if (tournament.IsTeamTournament)
            {
                int teamSize = tournament.TeamSize ?? 1;

                List<TeamMatchEntity> teamMatches;
                if (useDoubleKnockout)
                {
                    // Double-elim knockout: fill the WB + LB team stages created up-front (LB sits at the
                    // order right after the WB). bracketSlots may carry byes (non-power-of-two qualifier
                    // counts) — GenerateTeamDoubleEliminationMatches auto-advances the WB byes and
                    // collapses the orphaned LB matches.
                    var lbStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 3);
                    if (lbStage == null || lbStage.Type != StageType.DoubleEliminationLosersBracket) return;

                    teamMatches = GenerateTeamDoubleEliminationMatches(
                        tournamentId, knockoutStage.Id!.Value, lbStage.Id!.Value, bracketSlots);
                }
                else
                {
                    // bracketSlots already carries null bye slots; GenerateEliminationTeamMatches
                    // auto-advances them so the top seeds walk into the next round.
                    teamMatches = GenerateEliminationTeamMatches(tournamentId, knockoutStage.Id!.Value, bracketSlots);

                    if (tournament.HasThirdPlaceMatch)
                        BuildThirdPlaceTeamMatchIfApplicable(teamMatches, (int)Math.Log2(bracketSize), totalQualifiers, tournamentId, knockoutStage.Id);
                }

                foreach (var tm in teamMatches)
                    await this.AppUnitOfWork.TeamMatchRepository.AddEntity(tm, this.UserContextReader);

                var membersByParticipant = await BuildMembersByParticipantMap(realQualifiers);

                foreach (var tm in teamMatches)
                {
                    if (!tm.HomeTeamParticipantId.HasValue || !tm.AwayTeamParticipantId.HasValue) continue;
                    if (tm.Status == TeamMatchStatus.Completed) continue;

                    var subs = BuildSubMatchesForTeamMatch(tm, teamSize, null, membersByParticipant, rand);
                    foreach (var sm in subs)
                        await this.AppUnitOfWork.MatchRepository.AddEntity(sm, this.UserContextReader);
                }
            }
            else if (useDoubleKnockout)
            {
                // Solo double-elimination knockout: fill the Winners + Losers bracket stages that were
                // created up-front (LB sits at the order right after the WB). bracketSlots may carry byes
                // — GenerateDoubleEliminationMatches auto-advances the WB byes and collapses orphaned LB matches.
                var lbStage = await this.AppUnitOfWork.TournamentStageRepository.GetByOrder(tournamentId, 3);
                if (lbStage == null || lbStage.Type != StageType.DoubleEliminationLosersBracket) return;

                var matches = GenerateDoubleEliminationMatches(
                    tournamentId, knockoutStage.Id!.Value, lbStage.Id!.Value, bracketSlots);

                foreach (var m in matches)
                    await this.AppUnitOfWork.MatchRepository.AddEntity(m, this.UserContextReader);
            }
            else
            {
                // Single-elim: bracketSlots already includes null bye slots; GenerateEliminationMatches
                // auto-advances them (leaving real first-round matches Pending), so don't reset status.
                var matches = GenerateEliminationMatches(tournamentId, knockoutStage.Id!.Value, bracketSlots, tournament.HasThirdPlaceMatch);

                foreach (var m in matches)
                    await this.AppUnitOfWork.MatchRepository.AddEntity(m, this.UserContextReader);
            }
        }

        private List<MatchEntity> GenerateEliminationMatches(Guid tournamentId, Guid stageId, List<TournamentParticipantEntity?> participants, bool includeThirdPlace = false)
        {
            int playerCount = participants.Count;
            int totalRounds = (int)Math.Log2(playerCount);
            var allMatches = new List<MatchEntity>();
            var currentRoundMatches = new List<MatchEntity>();
            int matchesInRound = playerCount / 2;

            for (int i = 0; i < matchesInRound; i++)
            {
                var match = CreateMatch(tournamentId, stageId, 1, GetMatchStage(playerCount, 1), i);
                match.HomeParticipantId = participants[i * 2]?.Id;
                match.AwayParticipantId = participants[i * 2 + 1]?.Id;
                currentRoundMatches.Add(match);
                allMatches.Add(match);
            }

            for (int round = 2; round <= totalRounds; round++)
            {
                matchesInRound /= 2;
                var nextRoundMatches = new List<MatchEntity>();
                for (int i = 0; i < matchesInRound; i++)
                {
                    var match = CreateMatch(tournamentId, stageId, round, GetMatchStage(playerCount, round), i);
                    currentRoundMatches[i * 2].NextMatchId = match.Id;
                    currentRoundMatches[i * 2 + 1].NextMatchId = match.Id;
                    nextRoundMatches.Add(match);
                    allMatches.Add(match);
                }
                currentRoundMatches = nextRoundMatches;
            }

            AutoAdvanceByes(allMatches);

            if (includeThirdPlace)
            {
                // A meaningful third-place play-off needs two semi-finals that each produce a real loser.
                // With fewer than 4 actual participants a semi-final would be a bye (no loser), so skip it.
                int realCount = participants.Count(p => p != null);
                var semiFinals = allMatches.Where(m => m.Stage == MatchStage.SemiFinal).ToList();
                var final = allMatches.FirstOrDefault(m => m.Stage == MatchStage.Final);

                if (realCount >= 4 && semiFinals.Count == 2 && final != null)
                {
                    // Shares the final's round, ordered after it; semi-final losers feed in via the loser-bracket link.
                    var thirdPlace = CreateMatch(tournamentId, stageId, final.RoundNumber!.Value, MatchStage.ThirdPlace, 1);
                    foreach (var sf in semiFinals)
                        sf.NextMatchLoserBracketId = thirdPlace.Id;
                    allMatches.Add(thirdPlace);
                }
            }

            return allMatches;
        }

        private List<MatchEntity> GenerateRoundRobinMatches(Guid tournamentId, Guid stageId, List<TournamentParticipantEntity> participants, bool doubleRoundRobin)
        {
            var allMatches = new List<MatchEntity>();
            int n = participants.Count;

            if (n == 2)
            {
                var m = CreateMatch(tournamentId, stageId, 1, MatchStage.GroupStage, 0);
                m.HomeParticipantId = participants[0].Id;
                m.AwayParticipantId = participants[1].Id;
                allMatches.Add(m);

                if (doubleRoundRobin)
                {
                    var ret = CreateMatch(tournamentId, stageId, 2, MatchStage.GroupStage, 1);
                    ret.HomeParticipantId = participants[1].Id;
                    ret.AwayParticipantId = participants[0].Id;
                    allMatches.Add(ret);
                }

                return allMatches;
            }

            bool hasBye = n % 2 != 0;
            if (hasBye) n++;

            int totalRounds = n - 1;
            int matchesPerRound = n / 2;

            // Cleaner initialization of circle list
            var circle = new List<TournamentParticipantEntity>(participants);
            if (hasBye) circle.Add(null!);

            int matchOrder = 0;

            for (int round = 1; round <= totalRounds; round++)
            {
                for (int match = 0; match < matchesPerRound; match++)
                {
                    var homeP = circle[match];
                    var awayP = circle[n - 1 - match];

                    if (homeP != null && awayP != null)
                    {
                        var m = CreateMatch(tournamentId, stageId, round, MatchStage.GroupStage, matchOrder++);
                        m.HomeParticipantId = homeP.Id;
                        m.AwayParticipantId = awayP.Id;
                        allMatches.Add(m);
                    }
                }

                if (round < totalRounds)
                {
                    var temp = circle[n - 1];
                    for (int i = n - 1; i > 1; i--)
                        circle[i] = circle[i - 1];
                    circle[1] = temp;
                }
            }

            if (doubleRoundRobin)
            {
                int firstRoundMatchCount = allMatches.Count;
                for (int i = 0; i < firstRoundMatchCount; i++)
                {
                    var orig = allMatches[i];
                    var ret = CreateMatch(tournamentId, stageId, orig.RoundNumber!.Value + totalRounds, MatchStage.GroupStage, matchOrder++);
                    ret.HomeParticipantId = orig.AwayParticipantId;
                    ret.AwayParticipantId = orig.HomeParticipantId;
                    allMatches.Add(ret);
                }
            }

            return allMatches;
        }

        private List<TeamMatchEntity> GenerateRoundRobinTeamMatches(Guid tournamentId, Guid stageId, List<TournamentParticipantEntity> participants, bool doubleRoundRobin)
        {
            var all = new List<TeamMatchEntity>();
            int n = participants.Count;

            if (n == 2)
            {
                var tm = CreateTeamMatch(tournamentId, stageId, 1, 0);
                tm.HomeTeamParticipantId = participants[0].Id;
                tm.AwayTeamParticipantId = participants[1].Id;
                all.Add(tm);

                if (doubleRoundRobin)
                {
                    var ret = CreateTeamMatch(tournamentId, stageId, 2, 1);
                    ret.HomeTeamParticipantId = participants[1].Id;
                    ret.AwayTeamParticipantId = participants[0].Id;
                    all.Add(ret);
                }

                return all;
            }

            bool hasBye = n % 2 != 0;
            if (hasBye) n++;

            int totalRounds = n - 1;
            int matchesPerRound = n / 2;

            var circle = new List<TournamentParticipantEntity>(participants);
            if (hasBye) circle.Add(null!);

            int matchOrder = 0;

            for (int round = 1; round <= totalRounds; round++)
            {
                for (int match = 0; match < matchesPerRound; match++)
                {
                    var homeP = circle[match];
                    var awayP = circle[n - 1 - match];

                    if (homeP != null && awayP != null)
                    {
                        var tm = CreateTeamMatch(tournamentId, stageId, round, matchOrder++);
                        tm.HomeTeamParticipantId = homeP.Id;
                        tm.AwayTeamParticipantId = awayP.Id;
                        all.Add(tm);
                    }
                }

                if (round < totalRounds)
                {
                    var temp = circle[n - 1];
                    for (int i = n - 1; i > 1; i--)
                        circle[i] = circle[i - 1];
                    circle[1] = temp;
                }
            }

            if (doubleRoundRobin)
            {
                int firstRoundCount = all.Count;
                for (int i = 0; i < firstRoundCount; i++)
                {
                    var orig = all[i];
                    var ret = CreateTeamMatch(tournamentId, stageId, orig.RoundNumber!.Value + totalRounds, matchOrder++);
                    ret.HomeTeamParticipantId = orig.AwayTeamParticipantId;
                    ret.AwayTeamParticipantId = orig.HomeTeamParticipantId;
                    all.Add(ret);
                }
            }

            return all;
        }

        private List<TeamMatchEntity> GenerateEliminationTeamMatches(Guid tournamentId, Guid stageId, List<TournamentParticipantEntity?> participants)
        {
            int playerCount = participants.Count;
            int totalRounds = (int)Math.Log2(playerCount);
            var all = new List<TeamMatchEntity>();
            var currentRound = new List<TeamMatchEntity>();
            int matchesInRound = playerCount / 2;

            for (int i = 0; i < matchesInRound; i++)
            {
                var tm = new TeamMatchEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentId = tournamentId,
                    TournamentStageId = stageId,
                    HomeTeamParticipantId = participants[i * 2]?.Id,
                    AwayTeamParticipantId = participants[i * 2 + 1]?.Id,
                    RoundNumber = 1,
                    MatchOrder = i,
                    Status = TeamMatchStatus.Pending
                };
                currentRound.Add(tm);
                all.Add(tm);
            }

            for (int round = 2; round <= totalRounds; round++)
            {
                matchesInRound /= 2;
                var next = new List<TeamMatchEntity>();
                for (int i = 0; i < matchesInRound; i++)
                {
                    var tm = new TeamMatchEntity
                    {
                        Id = Guid.NewGuid(),
                        TournamentId = tournamentId,
                        TournamentStageId = stageId,
                        RoundNumber = round,
                        MatchOrder = i,
                        Status = TeamMatchStatus.Pending
                    };
                    currentRound[i * 2].NextTeamMatchId = tm.Id;
                    currentRound[i * 2 + 1].NextTeamMatchId = tm.Id;
                    next.Add(tm);
                    all.Add(tm);
                }
                currentRound = next;
            }

            AutoAdvanceTeamByes(all);
            return all;
        }

        private TeamMatchEntity CreateTeamMatch(Guid tournamentId, Guid stageId, int round, int order)
        {
            return new TeamMatchEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                TournamentStageId = stageId,
                RoundNumber = round,
                MatchOrder = order,
                Status = TeamMatchStatus.Pending
            };
        }

        private List<MatchEntity> BuildSubMatchesForTeamMatch(
            TeamMatchEntity teamMatch,
            int teamSize,
            Guid? groupId,
            Dictionary<Guid, List<TournamentTeamMemberEntity>> membersByParticipant,
            Random rand)
        {
            var homeMembers = ShuffleMembersFromMap(teamMatch.HomeTeamParticipantId, membersByParticipant, rand);
            var awayMembers = ShuffleMembersFromMap(teamMatch.AwayTeamParticipantId, membersByParticipant, rand);

            var list = new List<MatchEntity>();
            for (int j = 0; j < teamSize; j++)
            {
                var sm = CreateMatch(
                    teamMatch.TournamentId,
                    teamMatch.TournamentStageId!.Value,
                    teamMatch.RoundNumber ?? 1,
                    MatchStage.GroupStage,
                    (teamMatch.MatchOrder ?? 0) * teamSize + j);
                sm.TeamMatchId = teamMatch.Id;
                sm.HomeParticipantId = teamMatch.HomeTeamParticipantId;
                sm.AwayParticipantId = teamMatch.AwayTeamParticipantId;
                sm.HomeUserId = j < homeMembers.Count ? homeMembers[j].UserId : null;
                sm.AwayUserId = j < awayMembers.Count ? awayMembers[j].UserId : null;
                if (groupId.HasValue) sm.TournamentGroupId = groupId;
                list.Add(sm);
            }
            return list;
        }

        // Starters only: reserves are on the roster but out of the lineup, so they must never be
        // drawn into a sub-match. The shuffle over the remaining starters is what randomizes who
        // faces whom, and it is deliberately the only thing that decides the pairing — a captain's
        // later substitution takes the outgoing starter's exact slot rather than choosing one.
        private static List<TournamentTeamMemberEntity> ShuffleMembersFromMap(
            Guid? participantId,
            Dictionary<Guid, List<TournamentTeamMemberEntity>> map,
            Random rand)
        {
            if (!participantId.HasValue) return new List<TournamentTeamMemberEntity>();
            return map.TryGetValue(participantId.Value, out var members)
                ? members.Where(m => m.UserId.HasValue && !m.IsReserve).OrderBy(_ => rand.Next()).ToList()
                : new List<TournamentTeamMemberEntity>();
        }

        private async Task<Dictionary<Guid, List<TournamentTeamMemberEntity>>> BuildMembersByParticipantMap(IEnumerable<TournamentParticipantEntity> participants)
        {
            // participantId -> teamId
            var teamIdByParticipant = participants
                .Where(p => p.Id.HasValue && p.TeamId.HasValue)
                .ToDictionary(p => p.Id!.Value, p => p.TeamId!.Value);

            var teamIds = teamIdByParticipant.Values.Distinct().ToList();
            if (teamIds.Count == 0)
                return new Dictionary<Guid, List<TournamentTeamMemberEntity>>();

            var allMembers = await this.AppUnitOfWork.TournamentTeamMemberRepository.GetByTeamIds(teamIds);
            var membersByTeam = allMembers
                .Where(m => m.TeamId.HasValue)
                .GroupBy(m => m.TeamId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

            var result = new Dictionary<Guid, List<TournamentTeamMemberEntity>>();
            foreach (var (participantId, teamId) in teamIdByParticipant)
            {
                result[participantId] = membersByTeam.TryGetValue(teamId, out var list) ? list : new List<TournamentTeamMemberEntity>();
            }
            return result;
        }

        private List<TournamentParticipantEntity> GetStandardBracketSeeding(List<TournamentParticipantEntity> participants)
        {
            var sorted = participants.OrderBy(x => x.Seed ?? 999).ToList();
            int n = sorted.Count;
            var bracketOrder = new List<int> { 0 };
            int count = 1;
            while (count < n)
            {
                var newOrder = new List<int>();
                for (int i = 0; i < count; i++)
                {
                    newOrder.Add(bracketOrder[i]);
                    newOrder.Add(count * 2 - 1 - bracketOrder[i]);
                }
                bracketOrder = newOrder;
                count *= 2;
            }
            // F12: when n isn't a power of two, bracketOrder grows to the next power of two and contains
            // indices >= n. Those positions are byes — skip them instead of indexing sorted[i] out of
            // range (the previous behaviour threw). Callers pad the remaining slots with byes.
            return bracketOrder.Where(i => i < n).Select(i => sorted[i]).ToList();
        }

        private MatchEntity CreateMatch(Guid tournamentId, Guid stageId, int round, MatchStage stage, int order, DateTime? roundOpenAt = null)
        {
            return new MatchEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                TournamentStageId = stageId,
                RoundNumber = round,
                Stage = stage,
                MatchOrder = order,
                Status = MatchStatus.Pending,
                IsUpperBracket = true,
                RoundOpenAt = roundOpenAt
            };
        }

        private static MatchStage GetMatchStage(int totalPlayers, int roundNumber)
            => StageFromRoundsFromEnd((int)Math.Log2(totalPlayers) - roundNumber + 1);

        // Creates the optional third-place TeamMatch and links both semi-finals' loser pointer into it.
        // Shared between pure single-elimination and groups-then-knockout team paths to keep generation logic in one place.
        // Returns null when the play-off is not applicable (too few real teams, or no two semi-finals).
        private static TeamMatchEntity? BuildThirdPlaceTeamMatchIfApplicable(
            List<TeamMatchEntity> allTeamMatches,
            int totalRounds,
            int realParticipantCount,
            Guid tournamentId,
            Guid? stageId)
        {
            // A meaningful third-place play-off needs two semi-finals that each produce a real loser (no bye).
            if (realParticipantCount < 4 || totalRounds < 2) return null;

            var semiFinals = allTeamMatches.Where(tm => tm.RoundNumber == totalRounds - 1).ToList();
            var final = allTeamMatches.FirstOrDefault(tm => tm.RoundNumber == totalRounds);

            if (semiFinals.Count != 2 || final == null) return null;

            var thirdPlace = new TeamMatchEntity
            {
                Id = Guid.NewGuid(),
                TournamentId = tournamentId,
                TournamentStageId = stageId,
                RoundNumber = totalRounds,
                MatchOrder = 1,
                Status = TeamMatchStatus.Pending,
                IsThirdPlace = true
            };
            foreach (var sf in semiFinals)
                sf.NextTeamMatchLoserBracketId = thirdPlace.Id;

            allTeamMatches.Add(thirdPlace);
            return thirdPlace;
        }

        // Shared between solo (stage stored on MatchEntity at generation) and team (derived at DTO mapping,
        // since TeamMatchEntity has no Stage column). Keeps the mapping in one place.
        private static MatchStage StageFromRoundsFromEnd(int roundsFromEnd) => roundsFromEnd switch
        {
            1 => MatchStage.Final,
            2 => MatchStage.SemiFinal,
            3 => MatchStage.QuarterFinal,
            4 => MatchStage.RoundOf16,
            5 => MatchStage.RoundOf32,
            6 => MatchStage.RoundOf64,
            7 => MatchStage.RoundOf128,
            8 => MatchStage.RoundOf256,
            9 => MatchStage.RoundOf512,
            _ => MatchStage.RoundOf1024
        };

        private static bool IsPowerOfTwo(int n) => n > 0 && (n & (n - 1)) == 0;

        private static int GetNextPowerOfTwo(int n)
        {
            int power = 1;
            while (power < n) power <<= 1;
            return power;
        }

        private static List<int> GetStandardSeedOrder(int bracketSize)
        {
            var order = new List<int> { 1 };
            int count = 1;

            while (count < bracketSize)
            {
                var next = new List<int>();
                for (int i = 0; i < count; i++)
                {
                    next.Add(order[i]);
                    next.Add((count * 2) + 1 - order[i]);
                }
                order = next;
                count *= 2;
            }

            return order;
        }

        private static void AutoAdvanceByes(List<MatchEntity> allMatches)
        {
            var matchesById = allMatches
                .Where(m => m.Id.HasValue)
                .ToDictionary(m => m.Id!.Value, m => m);

            var firstRound = allMatches
                .Where(m => (m.RoundNumber ?? 1) == 1)
                .OrderBy(m => m.MatchOrder)
                .ToList();

            foreach (var match in firstRound)
            {
                bool hasHome = match.HomeParticipantId.HasValue;
                bool hasAway = match.AwayParticipantId.HasValue;

                if (hasHome == hasAway)
                {
                    if (!hasHome) match.Status = MatchStatus.Completed;
                    continue;
                }

                var winnerId = match.HomeParticipantId ?? match.AwayParticipantId;
                match.WinnerParticipantId = winnerId;
                match.Status = MatchStatus.Completed;

                if (winnerId.HasValue && match.NextMatchId.HasValue && matchesById.TryGetValue(match.NextMatchId.Value, out var nextMatch))
                {
                    bool isHomeSlot = (match.MatchOrder % 2) == 0;
                    if (isHomeSlot) nextMatch.HomeParticipantId = winnerId;
                    else nextMatch.AwayParticipantId = winnerId;
                }
            }
        }

        private async Task CheckAndUnlockNextRound(Guid tournamentId, Guid stageId, int completedRound)
        {
            var stageMatches = await this.AppUnitOfWork.MatchRepository.GetByStageId(stageId);

            var currentRound = stageMatches.Where(m => m.RoundNumber == completedRound).ToList();
            if (!currentRound.All(m => IsFinished(m.Status))) return;

            var nextRoundMatches = stageMatches.Where(m => m.RoundNumber == completedRound + 1).ToList();
            if (nextRoundMatches.Count == 0) return;

            var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(tournamentId);
            var roundDuration = CalculateRoundDuration(tournament.RoundDurationMinutes);

            foreach (var m in nextRoundMatches)
            {
                m.RoundOpenAt = DateTime.UtcNow;

                if (roundDuration.HasValue && !m.RoundDeadline.HasValue)
                    m.RoundDeadline = DateTime.UtcNow + roundDuration.Value;

                await this.AppUnitOfWork.MatchRepository.UpdateEntity(m, this.UserContextReader);
            }

            await this.SaveAsync();
        }

        private static TimeSpan? CalculateRoundDuration(int? minutes)
            => minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value) : null;

        /// <summary>
        /// Assigns RoundOpenAt and RoundDeadline for all rounds upfront at generation time.
        /// If roundDuration is null: Round 1 opens immediately, all other rounds are locked (DateTime.MaxValue).
        /// If roundDuration has value: Each round opens sequentially based on duration * roundIndex.
        /// </summary>
        private static void AssignAllRoundSchedules(List<MatchEntity> matches, TimeSpan? roundDuration)
        {
            if (!roundDuration.HasValue)
            {
                foreach (var m in matches)
                    m.RoundOpenAt = (m.RoundNumber ?? 1) == 1 ? DateTime.UtcNow : DateTime.MaxValue;
                return;
            }

            var roundGroups = matches
                .GroupBy(m => m.RoundNumber ?? 1)
                .OrderBy(g => g.Key);

            foreach (var group in roundGroups)
            {
                int roundIndex = group.Key - 1;
                DateTime openAt = DateTime.UtcNow.AddMinutes(roundDuration.Value.TotalMinutes * roundIndex);
                DateTime deadline = openAt + roundDuration.Value;

                foreach (var m in group)
                {
                    m.RoundOpenAt = openAt;
                    m.RoundDeadline = deadline;
                }
            }
        }

        private bool IsElimination(StageType? type)
            => type == StageType.SingleEliminationBracket
            || type == StageType.DoubleEliminationWinnersBracket
            || type == StageType.DoubleEliminationLosersBracket
            || type == StageType.PlayIn;

        // Terminal for round/stage completeness: played (Completed) or administratively closed
        // with no result (NoShow double forfeit). A NoShow must never block the round from
        // unlocking / pairing / completing — that's the whole point of closing it.
        private static bool IsFinished(MatchStatus status)
            => status == MatchStatus.Completed || status == MatchStatus.NoShow;

        private List<BracketRoundDto> MapTeamBracketRounds(List<TeamMatchEntity>? teamMatches, bool dropCollapsedByes = false)
        {
            var rounds = new List<BracketRoundDto>();
            if (teamMatches == null || !teamMatches.Any()) return rounds;

            if (dropCollapsedByes)
            {
                // A collapsed LB bye is a Completed team match with no participants and no winner —
                // the DE LB cascade flips its status when both upstream feeders turned out to be byes.
                // Strip them so the LB tab shows only matches that actually get played.
                teamMatches = teamMatches
                    .Where(m => !(m.Status == TeamMatchStatus.Completed
                                  && !m.HomeTeamParticipantId.HasValue
                                  && !m.AwayTeamParticipantId.HasValue
                                  && !m.WinnerTeamParticipantId.HasValue))
                    .ToList();

                if (teamMatches.Count == 0) return rounds;
            }

            // Exclude the Grand Final (one round past the WB final) so WB rounds keep their
            // Final/Semi/... labels — the GF is mapped explicitly via IsGrandFinal. The third-place
            // play-off shares the final's RoundNumber, so Max over the rest gives the true tree depth.
            int totalRounds = teamMatches.Where(m => !m.IsGrandFinal && !m.IsGrandFinalReset)
                                         .Select(m => m.RoundNumber ?? 1)
                                         .DefaultIfEmpty(1)
                                         .Max();

            var grouped = teamMatches.GroupBy(m => m.RoundNumber ?? 1).OrderBy(g => g.Key);

            foreach (var grp in grouped)
            {
                rounds.Add(new BracketRoundDto
                {
                    RoundNumber = grp.Key,
                    RoundDeadline = grp.SelectMany(m => m.SubMatches).Max(sm => sm.RoundDeadline),
                    Name = string.Format(this.LocalizationService["Bracket.RoundN"], grp.Key),
                    Matches = grp.OrderBy(m => m.MatchOrder)
                                 .Select(tm => MapTeamMatchToDto(tm, totalRounds))
                                 .ToList()
                });
            }
            return rounds;
        }

        private MatchStructureDto MapTeamMatchToDto(TeamMatchEntity tm, int totalRounds)
        {
            int round = tm.RoundNumber ?? 1;
            var (homeScore, awayScore) = ComputeTeamAggregateScore(tm);
            var progress = ComputeTeamProgress(tm);
            var teamFormat = SubMatchFormat(tm);
            return new MatchStructureDto
            {
                Id = tm.Id!.Value,
                Round = round,
                TeamGamesTotal = progress.Total,
                TeamGamesDecided = progress.Decided,
                TeamLiveHomeScore = progress.HomeWins,
                TeamLiveAwayScore = progress.AwayWins,
                Order = tm.MatchOrder ?? 0,
                Stage = tm.IsGrandFinalReset ? MatchStage.GrandFinalReset
                    : tm.IsGrandFinal ? MatchStage.GrandFinal
                    : !tm.IsUpperBracket ? MatchStage.LosersBracket
                    : tm.IsThirdPlace ? MatchStage.ThirdPlace
                    : StageFromRoundsFromEnd(totalRounds - round + 1),
                Status = MapTeamMatchStatus(tm.Status),
                TeamMatchId = tm.Id,
                IsUpperBracket = tm.IsUpperBracket,
                NextTeamMatchId = tm.NextTeamMatchId,
                NextTeamMatchLoserBracketId = tm.NextTeamMatchLoserBracketId,
                // A team card is a tie, not a series — this is the format each of its individual
                // sub-matches is played over, taken from the lineup (they all share one format).
                BestOf = teamFormat.BestOf,
                TiebreakBestOf = teamFormat.TiebreakBestOf,
                Evidences = [],
                Home = tm.HomeTeamParticipant == null ? null : new MatchParticipantDto
                {
                    ParticipantId = tm.HomeTeamParticipant.Id!.Value,
                    UserId = tm.HomeTeamParticipant.UserId ?? Guid.Empty,
                    Username = tm.HomeTeamParticipant.Team?.TeamName ?? "Unknown",
                    TeamName = tm.HomeTeamParticipant.Team?.TeamName,
                    Score = homeScore,
                    IsWinner = tm.WinnerTeamParticipantId == tm.HomeTeamParticipant.Id
                },
                Away = tm.AwayTeamParticipant == null ? null : new MatchParticipantDto
                {
                    ParticipantId = tm.AwayTeamParticipant.Id!.Value,
                    UserId = tm.AwayTeamParticipant.UserId ?? Guid.Empty,
                    Username = tm.AwayTeamParticipant.Team?.TeamName ?? "Unknown",
                    TeamName = tm.AwayTeamParticipant.Team?.TeamName,
                    Score = awayScore,
                    IsWinner = tm.WinnerTeamParticipantId == tm.AwayTeamParticipant.Id
                }
            };
        }

        // Team match score = sub-matches won by each side (same tally the match-details
        // AggregateScore uses). Only surfaced once the team match is decided, so unplayed
        // cards keep showing "—" instead of a misleading 0 : 0. A completed match with no
        // winner and nothing played (double walkover) also stays score-less — the client
        // relies on "no winner + no score" to label those cards.
        private static (int? Home, int? Away) ComputeTeamAggregateScore(TeamMatchEntity tm)
        {
            if (tm.Status != TeamMatchStatus.Completed) return (null, null);

            int h = 0, a = 0;
            foreach (var sm in tm.SubMatches ?? new List<MatchEntity>())
            {
                if (sm.Status == MatchStatus.Completed && sm.WinnerParticipantId.HasValue)
                {
                    if (sm.WinnerParticipantId == tm.HomeTeamParticipantId) h++;
                    else if (sm.WinnerParticipantId == tm.AwayTeamParticipantId) a++;
                }
            }

            if (!tm.WinnerTeamParticipantId.HasValue && h == 0 && a == 0) return (null, null);
            return (h, a);
        }

        // Best-of override shared by a tie's sub-matches, or 0 when they inherit the tournament
        // default (ResolveSeriesFormat fills that in). Both halves come from the same sub-match:
        // reading Best-of from one row and the tiebreak from another can describe a format that
        // exists nowhere.
        //
        // A played sub-match freezes its format, and the round editor skips it, so a half-played
        // tie can hold two different ones at the same time. The card reports the format of the
        // games still to be played — the one that answers "what am I about to play" — and falls
        // back to the frozen value once nothing is left open.
        private static (int BestOf, int? TiebreakBestOf) SubMatchFormat(TeamMatchEntity tm)
        {
            var subs = tm.SubMatches;
            if (subs == null || subs.Count == 0) return (0, null);

            var source = subs.FirstOrDefault(s => string.IsNullOrEmpty(s.GamesJson)) ?? subs[0];
            return (source.BestOf ?? 0, source.TiebreakBestOf);
        }

        // Running progress of a team fixture, surfaced while it is still being played so the
        // bracket card can show "1 : 0, 1/2 done" instead of a dash until the very end.
        // Decided = played to a result OR closed as a double walkover (NoShow) — a voided game is
        // done, it just counts for neither side, which is why the tally only follows real winners.
        private static (int Total, int Decided, int HomeWins, int AwayWins) ComputeTeamProgress(TeamMatchEntity tm)
        {
            int total = 0, decided = 0, h = 0, a = 0;

            foreach (var sm in tm.SubMatches ?? new List<MatchEntity>())
            {
                total++;

                if (sm.Status == MatchStatus.NoShow) { decided++; continue; }
                if (sm.Status != MatchStatus.Completed) continue;

                decided++;
                if (sm.WinnerParticipantId == tm.HomeTeamParticipantId) h++;
                else if (sm.WinnerParticipantId == tm.AwayTeamParticipantId) a++;
            }

            return (total, decided, h, a);
        }

        private static MatchStatus MapTeamMatchStatus(TeamMatchStatus status)
            => status switch
            {
                TeamMatchStatus.Completed => MatchStatus.Completed,
                _ => MatchStatus.Pending
            };

        // Group-stage team match → card. Like MapTeamMatchToDto but tags Stage as GroupStage and
        // pulls per-match schedule (start / deadline / round lock) from the sub-matches, which is
        // where a team match's round timing actually lives (TeamMatchEntity has no schedule columns).
        private MatchStructureDto MapGroupTeamMatchToDto(TeamMatchEntity tm)
        {
            var subs = tm.SubMatches ?? new List<MatchEntity>();
            var anySub = subs.FirstOrDefault();

            var (homeScore, awayScore) = ComputeTeamAggregateScore(tm);
            var progress = ComputeTeamProgress(tm);
            var teamFormat = SubMatchFormat(tm);

            return new MatchStructureDto
            {
                Id = tm.Id!.Value,
                Round = tm.RoundNumber ?? 1,
                Order = tm.MatchOrder ?? 0,
                Stage = MatchStage.GroupStage,
                Status = MapTeamMatchStatus(tm.Status),
                TeamMatchId = tm.Id,
                BestOf = teamFormat.BestOf,
                TiebreakBestOf = teamFormat.TiebreakBestOf,
                TeamGamesTotal = progress.Total,
                TeamGamesDecided = progress.Decided,
                TeamLiveHomeScore = progress.HomeWins,
                TeamLiveAwayScore = progress.AwayWins,
                StartTime = anySub?.ScheduledStartTime,
                RoundDeadline = subs.Count > 0 ? subs.Max(s => s.RoundDeadline) : null,
                IsRoundLocked = anySub?.RoundOpenAt.HasValue == true && anySub.RoundOpenAt!.Value > DateTime.UtcNow,
                MatchOpensAt = anySub?.RoundOpenAt,
                Evidences = [],
                Home = tm.HomeTeamParticipant == null ? null : new MatchParticipantDto
                {
                    ParticipantId = tm.HomeTeamParticipant.Id!.Value,
                    UserId = tm.HomeTeamParticipant.UserId ?? Guid.Empty,
                    Username = tm.HomeTeamParticipant.Team?.TeamName ?? "Unknown",
                    TeamName = tm.HomeTeamParticipant.Team?.TeamName,
                    Score = homeScore,
                    IsWinner = tm.WinnerTeamParticipantId == tm.HomeTeamParticipant.Id
                },
                Away = tm.AwayTeamParticipant == null ? null : new MatchParticipantDto
                {
                    ParticipantId = tm.AwayTeamParticipant.Id!.Value,
                    UserId = tm.AwayTeamParticipant.UserId ?? Guid.Empty,
                    Username = tm.AwayTeamParticipant.Team?.TeamName ?? "Unknown",
                    TeamName = tm.AwayTeamParticipant.Team?.TeamName,
                    Score = awayScore,
                    IsWinner = tm.WinnerTeamParticipantId == tm.AwayTeamParticipant.Id
                }
            };
        }

        private List<BracketRoundDto> MapBracketRounds(List<MatchEntity>? matches, Guid currentUserId, bool isPrivileged, bool dropCollapsedByes = false)
        {
            var rounds = new List<BracketRoundDto>();
            if (matches == null || !matches.Any()) return rounds;

            if (dropCollapsedByes)
            {
                // A collapsed bye is a Completed match with no participants and no winner —
                // the DE LB cascade flips its status when both upstream feeders turned out to
                // be byes. We strip them here so the LB tab shows only matches that actually
                // get played; the cascade has already re-routed the routing for what remains.
                matches = matches
                    .Where(m => !(m.Status == MatchStatus.Completed
                                  && !m.HomeParticipantId.HasValue
                                  && !m.AwayParticipantId.HasValue
                                  && !m.WinnerParticipantId.HasValue))
                    .ToList();

                if (matches.Count == 0) return rounds;
            }

            var matchById = matches
                .Where(m => m.Id.HasValue)
                .ToDictionary(m => m.Id!.Value, m => m);

            var grouped = matches.GroupBy(m => m.RoundNumber ?? 1).OrderBy(g => g.Key);

            foreach (var grp in grouped)
            {
                rounds.Add(new BracketRoundDto
                {
                    RoundNumber = grp.Key,
                    Name = string.Format(this.LocalizationService["Bracket.RoundN"], grp.Key),
                    RoundDeadline = grp.Max(m => m.RoundDeadline),
                    Matches = grp.OrderBy(m => m.MatchOrder)
                                 .Select(m => MapMatchToDto(m, currentUserId, isPrivileged, matchById))
                                 .ToList()
                });
            }
            return rounds;
        }

        private async Task<List<GroupDto>> MapGroups(TournamentStageEntity stage, Guid currentUserId, bool isPrivileged, bool teamGroupMatches = false)
        {
            var groupDtos = new List<GroupDto>();

            // Explicit order: Include() gives no ordering guarantee, and a numbered stage sorts
            // "Group 1", "Group 10", "Group 2" alphabetically — see GroupNaming.SortKey.
            var groups = (stage.TournamentGroups ?? new List<TournamentGroupEntity>())
                .OrderBy(g => GroupNaming.SortKey(g.Name))
                .ToList();

            if (groups.Count == 0)
                return groupDtos;

            // Single query for all participants across all groups (eliminates N+1)
            var groupIds = groups.Select(g => g.Id!.Value).ToList();
            var allParticipants = await this.AppUnitOfWork.TournamentParticipantRepository.GetByGroupIdsWithNames(groupIds);
            var participantsByGroup = allParticipants
                .GroupBy(p => p.TournamentGroupId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

            // Team group stages keep the team-vs-team matches in TeamMatches; the per-player
            // sub-matches in stage.Matches are only used here for standings/deadline timing.
            // Gated behind teamGroupMatches (v3 only) so v1/v2 keep emitting per-player sub-match
            // cards byte-identically for the live app.
            bool isTeamGroup = teamGroupMatches && stage.TeamMatches != null && stage.TeamMatches.Count > 0;

            foreach (var group in groups)
            {
                var groupMatches = stage.Matches?
                    .Where(m => m.TournamentGroupId == group.Id)
                    .OrderBy(m => m.RoundNumber)
                    .ThenBy(m => m.MatchOrder)
                    .ToList() ?? new List<MatchEntity>();

                var matchById = groupMatches
                    .Where(m => m.Id.HasValue)
                    .ToDictionary(m => m.Id!.Value, m => m);

                // For team tournaments show one card per team match (Team vs Team). TeamMatchEntity
                // has no group column, so a match belongs to this group when its participants do.
                // Skip matches that touch an orphan participant (TeamId & UserId both null) — those
                // are leftover placeholder slots that would render as "Unknown vs X" otherwise.
                var groupMatchDtos = isTeamGroup
                    ? stage.TeamMatches!
                        .Where(tm => tm.HomeTeamParticipant != null
                            && tm.HomeTeamParticipant.TournamentGroupId == group.Id
                            && !IsOrphanParticipant(tm.HomeTeamParticipant)
                            && (tm.AwayTeamParticipant == null || !IsOrphanParticipant(tm.AwayTeamParticipant)))
                        .OrderBy(tm => tm.RoundNumber)
                        .ThenBy(tm => tm.MatchOrder)
                        .Select(MapGroupTeamMatchToDto)
                        .ToList()
                    : groupMatches.Select(m => MapMatchToDto(m, currentUserId, isPrivileged, matchById)).ToList();

                var dto = new GroupDto
                {
                    GroupId = group.Id!.Value,
                    Name = group.Name,
                    Matches = groupMatchDtos,
                    RoundDeadlines = groupMatches
                        .GroupBy(m => m.RoundNumber ?? 1)
                        .OrderBy(g => g.Key)
                        .ToDictionary(
                            g => g.Key,
                            g => g.Max(m => m.RoundDeadline))
                };

                var participants = participantsByGroup.TryGetValue(group.Id!.Value, out var p) ? p : new List<TournamentParticipantEntity>();

                // Swiss standings: rank with Buchholz (sum-of-opponents'-points) as the primary
                // tiebreaker, then expose it on each row so the UI can render it next to the table.
                Dictionary<Guid, int>? opponentPointsSum = stage.Type == StageType.Swiss
                    ? ComputeSwissOpponentPointsSum(participants, groupMatches)
                    : null;

                // H2H tiebreaker source: team groups use the team-vs-team results, solo/Swiss the
                // per-match scores. Keeps display order identical to the qualification order computed
                // in CheckAndAdvanceGroupStage.
                var h2hGames = isTeamGroup
                    ? BuildTeamH2HGames(stage.TeamMatches!.Where(tm =>
                        tm.HomeTeamParticipant != null && tm.HomeTeamParticipant.TournamentGroupId == group.Id))
                    : BuildSoloH2HGames(groupMatches);

                dto.Standings = BuildGroupStandings(participants, h2hGames, opponentPointsSum);
                groupDtos.Add(dto);
            }
            return groupDtos;
        }

        private MatchStructureDto MapMatchToDto(MatchEntity m, Guid currentUserId, bool isPrivileged, Dictionary<Guid, MatchEntity> matchById)
        {
            bool canRevert = false;
            // Byes (one-sided completions) are excluded — there is no result to revert.
            if (m.Status == MatchStatus.Completed
                && (m.TeamMatchId.HasValue || (m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue)))
            {
                bool isParticipant = m.TeamMatchId.HasValue
                    ? m.HomeUserId == currentUserId || m.AwayUserId == currentUserId
                    : m.HomeParticipant?.UserId == currentUserId || m.AwayParticipant?.UserId == currentUserId;

                // "Pending" here is the broader sense — anything not yet Live/Completed/NoShow,
                // which covers both Pending (no participants assigned) and Scheduled (participants
                // agreed on a time but haven't played). Recorded games and proposals block the revert.
                bool isNextMatchPending = !m.NextMatchId.HasValue ||
                    (matchById.TryGetValue(m.NextMatchId.Value, out var nextMatch) && IsOpenMatch(nextMatch));

                // Loser-side downstream lock — third-place play-off for single-elim, LB drop
                // for DE. Mirrors the server-side guard in UpdateMatchResult so the UI doesn't
                // offer a revert that will be rejected. Loser-bracket targets may live in a
                // different stage (LB stage for DE), so a missing entry in this stage's map
                // means the lookup just couldn't see it — treat as pending (cross-stage).
                bool isLoserBracketPending = !m.NextMatchLoserBracketId.HasValue
                    || !matchById.TryGetValue(m.NextMatchLoserBracketId.Value, out var lbMatch)
                    || IsOpenMatch(lbMatch);

                canRevert = isNextMatchPending && isLoserBracketPending && (isPrivileged || isParticipant);
            }

            return new MatchStructureDto
            {
                Id = m.Id!.Value,
                Round = m.RoundNumber ?? 1,
                Order = m.MatchOrder ?? 0,
                Stage = m.Stage,
                Status = m.Status,
                StartTime = m.ScheduledStartTime,
                RoundDeadline = m.RoundDeadline,
                NextMatchId = m.NextMatchId,
                NextMatchLoserBracketId = m.NextMatchLoserBracketId,
                IsUpperBracket = m.IsUpperBracket,
                IsRoundLocked = m.RoundOpenAt.HasValue && m.RoundOpenAt.Value > DateTime.UtcNow,
                MatchOpensAt = m.RoundOpenAt,
                CanRevert = canRevert,
                Evidences = m.MatchEvidences?.Select(x => x.Url!).ToList() ?? [],
                EvidenceItems = m.MatchEvidences?
                    .Select(x => new MatchEvidenceItemDto { Url = x.Url!, MediaType = x.MediaType })
                    .ToList() ?? [],
                ProposedHomeScore = m.ProposedHomeScore,
                ProposedAwayScore = m.ProposedAwayScore,
                ProposedByUserId = m.ProposedByUserId,
                ProposedGames = m.ProposedGamesJson == null ? null : m.ProposedGames,
                // Raw stamps only — the window around them is computed once the tournament (and
                // its grace) is in scope. See ResolveCheckInWindows.
                HomeCheckedInOn = m.HomeCheckedInOn,
                AwayCheckedInOn = m.AwayCheckedInOn,
                // 0 = "no override" — ResolveSeriesFormat swaps in the tournament default.
                BestOf = m.BestOf ?? 0,
                TiebreakBestOf = m.TiebreakBestOf,
                Games = m.GamesJson == null ? null : m.Games,
                Home = m.HomeParticipant == null ? null : new MatchParticipantDto
                {
                    ParticipantId = m.HomeParticipant.Id!.Value,
                    UserId = m.HomeParticipant.UserId ?? Guid.Empty,
                    Username = m.HomeParticipant.User?.Username ?? m.HomeParticipant.Team?.TeamName ?? "Unknown",
                    Score = m.HomeUserScore,
                    Seed = m.HomeParticipant.Seed,
                    IsWinner = m.WinnerParticipantId == m.HomeParticipant.Id,
                    TeamName = m.HomeParticipant.Team?.TeamName,
                    // Null on team slots (User is null there) — the client draws its team icon then.
                    AvatarUrl = m.HomeParticipant.User?.AvatarUrl
                },
                Away = m.AwayParticipant == null ? null : new MatchParticipantDto
                {
                    ParticipantId = m.AwayParticipant.Id!.Value,
                    UserId = m.AwayParticipant.UserId ?? Guid.Empty,
                    Username = m.AwayParticipant.User?.Username ?? m.AwayParticipant.Team?.TeamName ?? "Unknown",
                    Score = m.AwayUserScore,
                    Seed = m.AwayParticipant.Seed,
                    IsWinner = m.WinnerParticipantId == m.AwayParticipant.Id,
                    TeamName = m.AwayParticipant.Team?.TeamName,
                    AvatarUrl = m.AwayParticipant.User?.AvatarUrl
                }
            };
        }

        private static void PatchCanRevert(TournamentStructureDto structure, Guid currentUserId, bool isPrivileged)
        {
            if (currentUserId == Guid.Empty) return;

            var allMatches = structure.Stages
                .SelectMany(s => s.Rounds ?? Enumerable.Empty<BracketRoundDto>())
                .SelectMany(r => r.Matches)
                .Concat(structure.Stages
                    .SelectMany(s => s.Groups ?? Enumerable.Empty<GroupDto>())
                    .SelectMany(g => g.Matches))
                .ToList();

            var matchById = allMatches.ToDictionary(m => m.Id, m => m);

            // Group results feed the knockout draw via standings; once the bracket has matches,
            // reverting a group result would desync the seeding. Hide revert on group matches so the
            // UI matches the server-side lock (GetDownstreamLockReasonAsync / GetCanRevert).
            bool groupKnockoutDrawn =
                structure.Stages.Any(s => FeedsDrawByStandings(s.Type))
                && structure.Stages.Any(s =>
                    (s.Type == StageType.SingleEliminationBracket || s.Type == StageType.DoubleEliminationWinnersBracket
                        || s.Type == StageType.PlayIn)
                    && (s.Rounds?.Any(r => r.Matches != null && r.Matches.Count > 0) ?? false));

            foreach (var match in allMatches)
            {
                if (match.Status != MatchStatus.Completed || structure.HubOwnerId == Guid.Empty
                    || structure.Status is TournamentStatus.Cancelled or TournamentStatus.Deleted)
                {
                    match.CanRevert = false;
                    continue;
                }

                // A completed match missing a side is a bye (Swiss free win or an elimination
                // walkover) — there is no result to revert.
                if (match.Home == null || match.Away == null)
                {
                    match.CanRevert = false;
                    continue;
                }

                // Group result with the knockout already drawn → locked (see groupKnockoutDrawn above).
                if (groupKnockoutDrawn && match.Stage == MatchStage.GroupStage)
                {
                    match.CanRevert = false;
                    continue;
                }

                bool isParticipant = match.Home?.UserId == currentUserId || match.Away?.UserId == currentUserId;

                bool downstreamPending;
                if (match.TeamMatchId.HasValue)
                {
                    // Team matches link forward via NextTeamMatchId (next round) and
                    // NextTeamMatchLoserBracketId (third-place play-off) instead of NextMatchId.
                    bool nextPending = match.NextTeamMatchId == null ||
                        (matchById.TryGetValue(match.NextTeamMatchId.Value, out var nextTm) && IsOpenCard(nextTm));
                    bool thirdPlacePending = match.NextTeamMatchLoserBracketId == null ||
                        (matchById.TryGetValue(match.NextTeamMatchLoserBracketId.Value, out var thirdTm) && IsOpenCard(thirdTm));
                    downstreamPending = nextPending && thirdPlacePending;
                }
                else
                {
                    // Downstream counts as "unplayed" while Pending or Scheduled — Scheduled just
                    // means players agreed on a time, not that the match was actually played, so the
                    // server (GetDownstreamLockReasonAsync) treats it the same and we mirror that here.
                    bool nextPending = match.NextMatchId == null ||
                        (matchById.TryGetValue(match.NextMatchId.Value, out var nextM) && IsOpenCard(nextM));
                    // Loser-side downstream — third-place play-off (single-elim) or LB drop (DE).
                    // A miss in matchById means the target is in another stage we couldn't see
                    // from this match's vantage; treat as pending and let the server enforce.
                    bool loserDownstreamPending = match.NextMatchLoserBracketId == null
                        || !matchById.TryGetValue(match.NextMatchLoserBracketId.Value, out var lbM)
                        || IsOpenCard(lbM);
                    downstreamPending = nextPending && loserDownstreamPending;
                }

                // In approval-required tournaments, only privileged users (admin / hub owner / hub admin)
                // can revert a confirmed result. Participants must contact an admin to dispute it,
                // otherwise the approval gate could be bypassed via the edit flow.
                bool participantCanRevert = isParticipant && !structure.RequireResultApproval;
                match.CanRevert = downstreamPending && (isPrivileged || participantCanRevert);
            }
        }

        // A TournamentParticipant row with neither a team nor a user attached — orphan placeholder
        // left over from team-tournament setups where the team was deleted or the slot was never
        // assigned. Filtered out of standings & matches so it doesn't render as "Unknown" / GUID.
        private static bool IsOrphanParticipant(TournamentParticipantEntity p)
            => p.TeamId == null && p.UserId == null;

        // Pass `opponentPointsSum` (Buchholz) for Swiss; the chain becomes
        // points → Buchholz → GD → H2H → GF → name. Non-Swiss callers pass null, falling
        // back to (points → GD → H2H → GF → name) — Buchholz is not meaningful in
        // round-robin groups where everyone faces everyone.
        private static List<LeagueStandingDto> BuildGroupStandings(
            List<TournamentParticipantEntity> participants,
            IReadOnlyList<H2HGame> h2hGames,
            Dictionary<Guid, int>? opponentPointsSum = null)
        {
            var standings = participants
                .Where(p => !IsOrphanParticipant(p))
                .Select(p => new LeagueStandingDto
                {
                    ParticipantId = p.Id ?? Guid.Empty,
                    // Team participants have no UserId — fall back to empty so standings don't crash.
                    // The client treats an empty UserId as "not a player" and disables the row tap.
                    UserId = p.UserId ?? Guid.Empty,
                    Name = p.Team?.TeamName ?? p.User?.Username ?? p.UserId?.ToString() ?? "",
                    Points = p.Points,
                    Wins = p.Wins,
                    Draws = p.Draws,
                    Losses = p.Losses,
                    GoalsFor = p.GoalsFor,
                    GoalsAgainst = p.GoalsAgainst,
                    GoalDifference = p.GoalsFor - p.GoalsAgainst,
                    MatchesPlayed = p.Wins + p.Draws + p.Losses,
                    OpponentPointsSum = opponentPointsSum != null && p.Id.HasValue
                        ? opponentPointsSum.GetValueOrDefault(p.Id.Value)
                        : (int?)null
                })
                .OrderByDescending(s => s.Points)
                .ThenByDescending(s => s.OpponentPointsSum ?? 0)
                .ThenByDescending(s => s.GoalDifference)
                .ThenByDescending(s => s.GoalsFor)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            ResolveHeadToHeadInTiedChunks(
                standings,
                s => s.ParticipantId,
                s => (s.Points, s.OpponentPointsSum ?? 0, s.GoalDifference),
                h2hGames);

            for (int i = 0; i < standings.Count; i++) standings[i].Position = i + 1;
            return standings;
        }

        // One head-to-head game between two tied participants. Winner == null means a draw (each
        // gets 1 h2h point); HomeScore/AwayScore feed the h2h GD/GF refinement.
        private readonly record struct H2HGame(Guid Home, Guid Away, int HomeScore, int AwayScore, Guid? Winner);

        // Solo group/league matches → h2h games. Byes and unscored/unfinished matches are dropped.
        private static List<H2HGame> BuildSoloH2HGames(IEnumerable<MatchEntity> matches) =>
            matches
                .Where(m => !m.TeamMatchId.HasValue
                    && m.Status == MatchStatus.Completed
                    && m.HomeParticipantId.HasValue && m.AwayParticipantId.HasValue
                    && m.HomeUserScore.HasValue && m.AwayUserScore.HasValue)
                .Select(m =>
                {
                    int hs = m.HomeUserScore!.Value, aw = m.AwayUserScore!.Value;
                    Guid? winner = hs > aw ? m.HomeParticipantId : aw > hs ? m.AwayParticipantId : null;
                    return new H2HGame(m.HomeParticipantId!.Value, m.AwayParticipantId!.Value, hs, aw, winner);
                })
                .ToList();

        // Team group matches → h2h games. Points come from the team-match winner (3/1/0, matching the
        // standings), GD/GF from the aggregated sub-match scores (the same totals the standings use).
        private static List<H2HGame> BuildTeamH2HGames(IEnumerable<TeamMatchEntity> teamMatches) =>
            teamMatches
                .Where(tm => tm.Status == TeamMatchStatus.Completed
                    && tm.HomeTeamParticipantId.HasValue && tm.AwayTeamParticipantId.HasValue)
                .Select(tm =>
                {
                    int home = 0, away = 0;
                    if (tm.SubMatches != null)
                        foreach (var sm in tm.SubMatches)
                        {
                            home += sm.HomeUserScore ?? 0;
                            away += sm.AwayUserScore ?? 0;
                        }
                    return new H2HGame(tm.HomeTeamParticipantId!.Value, tm.AwayTeamParticipantId!.Value, home, away, tm.WinnerTeamParticipantId);
                })
                .ToList();

        // Head-to-head tiebreaker applied within chunks of rows tied on (Points, OPS, GD).
        // For each tied subset, builds a mini-table from the games played *between* exactly those
        // participants and re-orders by (h2h points → h2h GD → h2h GF). Rows still tied after the
        // mini-table preserve their inbound order, so the outer chain's remaining tiebreakers
        // (GF → name) keep acting as the final word. Solo and team groups both feed in via H2HGame.
        private static void ResolveHeadToHeadInTiedChunks<T>(
            List<T> ordered,
            Func<T, Guid> participantIdOf,
            Func<T, (int Points, int Ops, int Gd)> tieKeyOf,
            IReadOnlyList<H2HGame> games)
        {
            if (ordered.Count < 2 || games.Count == 0) return;

            int i = 0;
            while (i < ordered.Count)
            {
                var key = tieKeyOf(ordered[i]);
                int j = i + 1;
                while (j < ordered.Count && tieKeyOf(ordered[j]).Equals(key)) j++;

                int chunkSize = j - i;
                if (chunkSize > 1)
                {
                    var tiedIds = new HashSet<Guid>();
                    for (int k = i; k < j; k++) tiedIds.Add(participantIdOf(ordered[k]));

                    var h2hPts = new Dictionary<Guid, int>(chunkSize);
                    var h2hGd = new Dictionary<Guid, int>(chunkSize);
                    var h2hGf = new Dictionary<Guid, int>(chunkSize);
                    foreach (var id in tiedIds) { h2hPts[id] = 0; h2hGd[id] = 0; h2hGf[id] = 0; }

                    foreach (var g in games)
                    {
                        if (!tiedIds.Contains(g.Home) || !tiedIds.Contains(g.Away)) continue;

                        h2hGf[g.Home] += g.HomeScore; h2hGf[g.Away] += g.AwayScore;
                        h2hGd[g.Home] += g.HomeScore - g.AwayScore; h2hGd[g.Away] += g.AwayScore - g.HomeScore;

                        if (g.Winner == g.Home) h2hPts[g.Home] += 3;
                        else if (g.Winner == g.Away) h2hPts[g.Away] += 3;
                        else { h2hPts[g.Home] += 1; h2hPts[g.Away] += 1; }
                    }

                    // Stable sort: rows tied on all three h2h criteria keep incoming order
                    // so the outer GF → name fallback applies as last resort.
                    var withIdx = new (T Item, int Idx)[chunkSize];
                    for (int k = 0; k < chunkSize; k++) withIdx[k] = (ordered[i + k], k);
                    Array.Sort(withIdx, (a, b) =>
                    {
                        var ida = participantIdOf(a.Item);
                        var idb = participantIdOf(b.Item);
                        int cmp = h2hPts[idb].CompareTo(h2hPts[ida]);
                        if (cmp != 0) return cmp;
                        cmp = h2hGd[idb].CompareTo(h2hGd[ida]);
                        if (cmp != 0) return cmp;
                        cmp = h2hGf[idb].CompareTo(h2hGf[ida]);
                        if (cmp != 0) return cmp;
                        return a.Idx.CompareTo(b.Idx);
                    });
                    for (int k = 0; k < chunkSize; k++) ordered[i + k] = withIdx[k].Item;
                }

                i = j;
            }
        }

        #endregion 5. Private Helpers (Core Logic)
    }
}
