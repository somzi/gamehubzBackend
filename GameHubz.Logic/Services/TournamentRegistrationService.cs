using FluentValidation;
using GameHubz.DataModels.Enums;
using System.Runtime.InteropServices;

namespace GameHubz.Logic.Services
{
    public class TournamentRegistrationService : AppBaseServiceGeneric<TournamentRegistrationEntity, TournamentRegistrationDto, TournamentRegistrationPost, TournamentRegistrationEdit>
    {
        private readonly TournamentParticipantService tournamentParticipantService;
        private readonly ICacheService cacheService;
        private readonly BadgeService badgeService;
        private readonly TournamentAuthorizationService tournamentAuth;
        private readonly UserHubRequestService userHubRequestService;

        public TournamentRegistrationService(
            IUnitOfWorkFactory factory,
            IMapper mapper,
            ILocalizationService localizationService,
            IValidator<TournamentRegistrationEntity> validator,
            SearchService searchService,
            ServiceFunctions serviceFunctions,
            IUserContextReader userContextReader,
            TournamentParticipantService tournamentParticipantService,
            ICacheService cacheService,
            BadgeService badgeService,
            TournamentAuthorizationService tournamentAuth,
            UserHubRequestService userHubRequestService) : base(
                factory.CreateAppUnitOfWork(),
                userContextReader,
                localizationService,
                searchService,
                validator,
                mapper,
                serviceFunctions)
        {
            this.tournamentParticipantService = tournamentParticipantService;
            this.cacheService = cacheService;
            this.badgeService = badgeService;
            this.tournamentAuth = tournamentAuth;
            this.userHubRequestService = userHubRequestService;
        }

        /// <summary>
        /// Creates the registration through the generic pipeline, then bumps the hub managers'
        /// "pending registrations" badge. Badge-only by design — no push. Both solo registration
        /// (generic POST) and <see cref="RegisterTeam"/> funnel through here.
        /// </summary>
        public override async Task<TournamentRegistrationDto> SaveEntity(TournamentRegistrationPost inputDto, bool doSave = true)
        {
            // Create-only. A registration is never edited through this door: its status moves only
            // through Approve/Reject (manager-checked), and nothing else about it is the sender's to
            // change. With an Id the generic POST became an update of ANY registration — no owner
            // check, and every rule in BeforeSave runs for new rows only — so a registration from a
            // public tournament could be re-pointed at a private one without its code (review
            // 2026-09-27). No client has ever sent an Id here; the app posts TournamentId/UserId/Status.
            if (inputDto.Id.HasValue)
            {
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RegistrationCannotBeEdited"]);
            }

            var dto = await base.SaveEntity(inputDto, doSave);

            // New rows are always Pending (set in BeforeDtoMapToEntity). Edits keep their status;
            // bumping on a Pending row is the only case the managers' queue cares about.
            if (doSave && inputDto.TournamentId.HasValue && inputDto.Status == TournamentRegistrationStatus.Pending)
                await this.badgeService.PushToTournamentManagersAsync(inputDto.TournamentId.Value);

            // Signing up follows the hub (solo: the player; team: the captain — both the caller).
            // Last, after the registration is saved: following never fails the sign-up.
            if (doSave && inputDto.TournamentId.HasValue)
                await this.userHubRequestService.FollowHubOfTournament(inputDto.TournamentId.Value);

            return dto;
        }

        protected override async Task BeforeDtoMapToEntity(TournamentRegistrationPost inputDto, bool isNew)
        {
            inputDto.Status = TournamentRegistrationStatus.Pending;

            await Task.CompletedTask;
        }

        /// <summary>
        /// Enforces region/country eligibility for solo registrations so the loophole of reaching a
        /// tournament via the hub (which doesn't apply the feed's visibility filter) can't be used to
        /// join a tournament the user isn't eligible for. Team registrations have no single country,
        /// so the country gate is skipped for them.
        /// </summary>
        protected override async Task BeforeSave(TournamentRegistrationEntity entity, TournamentRegistrationPost inputDto, bool isNew)
        {
            // F37: a solo registration is always for the authenticated caller. Never trust a body
            // UserId — otherwise a user could register (and have eligibility evaluated as) someone else.
            // Team registrations carry no UserId and go through the captain-checked RegisterTeam path.
            if (isNew && !entity.TeamId.HasValue)
            {
                var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
                entity.UserId = caller.UserId;
            }

            // Team registrations. RegisterTeam is the intended door and checks the captain, but the
            // generic POST lands here too, so a team's rules are enforced here for both. The team has
            // to belong to this tournament: teams are created inside one, and the private-tournament
            // code check below exempts team registrations precisely because creating a team there
            // took the code — a team from another (say, public) tournament used to walk into a private
            // one without it. Only the captain registers a team, and a team registration carries no
            // UserId (F37: a body UserId is never trusted).
            if (isNew && entity.TeamId.HasValue)
            {
                var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
                var team = await this.AppUnitOfWork.TournamentTeamRepository.ShallowGetByIdOrThrowIfNull(entity.TeamId.Value);

                if (team.TournamentId != entity.TournamentId)
                {
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.TeamNotFound"]);
                }

                if (team.CaptainUserId != caller.UserId)
                {
                    throw new UnauthorizedAccessToServiceException(this.LocalizationService);
                }

                entity.UserId = null;
            }

            if (isNew && entity.TournamentId.HasValue && (entity.UserId.HasValue || entity.TeamId.HasValue))
            {
                // F41: registrations are only accepted while the tournament's registration is open.
                var tournamentForStatus = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(entity.TournamentId.Value);
                if (tournamentForStatus.Status != TournamentStatus.RegistrationOpen)
                {
                    // A scheduled tournament sits in Draft until its opening sweep runs. Saying so
                    // matters for clients that predate the feature and still offer a Join button —
                    // "not open" reads as "you missed it", which is the opposite of the truth.
                    throw new BusinessRuleException(
                        tournamentForStatus.Status == TournamentStatus.Draft && tournamentForStatus.RegistrationOpensAt != null
                            ? this.LocalizationService["BusinessRule.RegistrationNotOpenedYet"]
                            : this.LocalizationService["BusinessRule.RegistrationNotOpen"]);
                }

                // Block duplicate sign-ups. An entrant that already has a non-rejected registration,
                // or is already a confirmed participant, must not be able to create a second row.
                // Repeated rows were the root cause of duplicate participants that later broke the
                // players list and couldn't be cleanly removed.
                bool alreadyRegistered = await this.AppUnitOfWork.TournamentRegistrationRepository
                    .ExistsNonRejected(entity.TournamentId.Value, entity.UserId, entity.TeamId);

                bool alreadyParticipant = entity.TeamId.HasValue
                    ? await this.AppUnitOfWork.TournamentParticipantRepository.ExistsForTeam(entity.TournamentId.Value, entity.TeamId.Value)
                    : await this.AppUnitOfWork.TournamentParticipantRepository.ExistsForUser(entity.TournamentId.Value, entity.UserId!.Value);

                if (alreadyRegistered || alreadyParticipant)
                {
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.AlreadyRegistered"]);
                }

                // Nobody banned from the hub plays in its tournaments (HubBans): the one signing up —
                // the player, or the captain registering a team — and every member of that team. Ahead
                // of the private-code check below, which spends one of the caller's attempts.
                var signingUp = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
                await HubBans.EnsureCallerNotBannedAsync(this.AppUnitOfWork, this.LocalizationService, tournamentForStatus.HubId, signingUp.UserId);
                if (entity.TeamId.HasValue)
                {
                    await HubBans.EnsureTeamNotBannedAsync(this.AppUnitOfWork, this.LocalizationService, tournamentForStatus.HubId, entity.TeamId.Value);
                }
            }

            if (isNew && entity.UserId.HasValue && entity.TournamentId.HasValue)
            {
                var tournament = await this.AppUnitOfWork.TournamentRepository.GetByIdOrThrowIfNull(entity.TournamentId.Value);
                var user = await this.AppUnitOfWork.UserRepository.ShallowGetByIdOrThrowIfNull(entity.UserId.Value);

                // Invite-only: a player gets in by accepting an invite (TournamentInviteService), never
                // by signing up. Managers are exempt, as with the code: they run it and may play in it.
                if (tournament.IsInviteOnly
                    && !await this.tournamentAuth.CanManageTournamentAsync(entity.TournamentId.Value))
                {
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentInviteOnly"]);
                }

                if (!IsEligibleToJoin(tournament, user))
                {
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentRegionRestricted"]);
                }

                // Exclusive tournaments require an Exclusive-or-higher role in the owning hub.
                if (tournament.IsExclusive && tournament.HubId.HasValue)
                {
                    var role = await this.AppUnitOfWork.UserHubRepository.GetRole(entity.UserId.Value, tournament.HubId.Value);
                    bool hasExclusiveAccess = role == HubRole.HubOwner
                        || role == HubRole.HubAdmin
                        || role == HubRole.HubExclusive;

                    if (!hasExclusiveAccess)
                    {
                        throw new BusinessRuleException(this.LocalizationService["BusinessRule.TournamentExclusiveOnly"]);
                    }
                }

                // Private tournament: a solo sign-up has to carry the join code. Checked last, once
                // every other reason to refuse is ruled out — each check spends one of the caller's
                // few attempts (TournamentJoinCodes). Team registrations never get here (they carry
                // no UserId): the team was checked above to belong to this tournament, and creating
                // or joining it there took the code. Managers are exempt: they hold the code anyway.
                if (tournament.IsPrivate
                    && !await this.tournamentAuth.CanManageTournamentAsync(entity.TournamentId.Value))
                {
                    await TournamentJoinCodes.EnsureCanEnterAsync(
                        tournament,
                        inputDto.JoinCode,
                        entity.UserId.Value,
                        this.cacheService,
                        this.LocalizationService);
                }
            }

            await Task.CompletedTask;
        }

        /// <summary>
        /// Mirrors the tournament-feed visibility rules: country-scoped tournaments require the user's
        /// country to be in the list; region-scoped tournaments require the user's region (or GLOBAL).
        /// </summary>
        private static bool IsEligibleToJoin(TournamentEntity tournament, UserEntity user)
        {
            if (tournament.Countries != null && tournament.Countries.Count > 0)
            {
                return !string.IsNullOrEmpty(user.Country) && tournament.Countries.Contains(user.Country!);
            }

            return tournament.Region == RegionType.GLOBAL || tournament.Region == user.Region;
        }

        private async Task LockForApprovalAsync(Guid tournamentId)
        {
            // Read after acquiring the same entry lock as cancellation and the draw.
            await this.AppUnitOfWork.TournamentRepository.LockEntry(tournamentId);
            if (!await this.AppUnitOfWork.TournamentRepository.CanApproveRegistrations(tournamentId))
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RegistrationNotOpen"]);
        }

        public async Task ApproveRegistration(Guid registrationId)
        {
            var tournamentRegistration = await this.AppUnitOfWork.TournamentRegistrationRepository.GetWithTournament(registrationId);

            // F35: approving a registration injects a participant into the roster — managers only.
            await this.EnsureCanManageTournament(tournamentRegistration.TournamentId);

            // If this entrant is already a participant (e.g. a stale/duplicate registration row, or
            // this row was approved before), only flip the status — creating a second participant is
            // exactly the bug that produced duplicate players, and it shouldn't count against capacity.
            bool isTeamRegistration = tournamentRegistration.TeamId.HasValue;
            bool alreadyParticipant = tournamentRegistration.Tournament?.TournamentParticipants?.Any(p =>
                isTeamRegistration
                    ? p.TeamId == tournamentRegistration.TeamId
                    : p.UserId == tournamentRegistration.UserId) ?? false;

            // A ban placed after the sign-up still keeps the player — or any member of the team — out
            // (HubBans). Someone already in the tournament stays: approving only flips a stale row then.
            if (!alreadyParticipant)
            {
                var hubId = await this.AppUnitOfWork.TournamentRepository.GetHubId(tournamentRegistration.TournamentId!.Value);
                if (isTeamRegistration)
                    await HubBans.EnsureTeamNotBannedAsync(this.AppUnitOfWork, this.LocalizationService, hubId, tournamentRegistration.TeamId!.Value);
                else if (tournamentRegistration.UserId.HasValue)
                    await HubBans.EnsureNoneBannedAsync(this.AppUnitOfWork, this.LocalizationService, hubId, [tournamentRegistration.UserId.Value]);
            }

            // Under the entry lock with a fresh count: the roster loaded above can already be stale
            // when a player accepts an invite (or a second manager approves) at the same moment.
            await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
            {
                await LockForApprovalAsync(tournamentRegistration.TournamentId!.Value);

                if (!alreadyParticipant)
                {
                    await this.EnsureRoomFor(tournamentRegistration.TournamentId!.Value, tournamentRegistration.Tournament?.MaxPlayers, 1);
                }

                await SetRegistrationStatus(tournamentRegistration, TournamentRegistrationStatus.Approved);

                if (!alreadyParticipant)
                {
                    await CreateTournamentParticipant(tournamentRegistration);
                }

                await this.SaveAsync();
                return true;
            });

            if (tournamentRegistration.UserId.HasValue)
            {
                await UserProfileService.InvalidateResultsAsync(cacheService, tournamentRegistration.UserId.Value);
                // Approving registration affects this user's feed across every status / page.
                await cacheService.RemoveByPatternAsync($"user_feed:{tournamentRegistration.UserId}:*");
                await cacheService.RemoveAsync($"tournament:{tournamentRegistration.TournamentId}");
                await cacheService.RemoveByPatternAsync($"bracket:{tournamentRegistration.TournamentId}:*");
                await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentRegistration.TournamentId}:*");
                await cacheService.RemoveAsync($"league_standings:{tournamentRegistration.TournamentId}");
                await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentRegistration.TournamentId}:*");
            }
            // Post-commit invalidation of the participants list — BeforeSave in the participant
            // service runs before the DB commit, so this catches the rare race where a concurrent
            // read between BeforeSave and SaveAsync could re-cache the stale list.
            await cacheService.RemoveAsync($"tournament_participants:{tournamentRegistration.TournamentId}");

            // The pending-registrations queue shrank — refresh the managers' badge.
            await this.badgeService.PushToTournamentManagersAsync(tournamentRegistration.TournamentId!.Value);
        }

        public async Task ApproveRegistrations(List<Guid> registrationId)
        {
            List<TournamentRegistrationEntity> tournamentRegistration = await this.AppUnitOfWork.TournamentRegistrationRepository.GetByIds(registrationId);

            if (tournamentRegistration.Count == 0)
            {
                return;
            }

            // F35: bulk approval is a manager action.
            //
            // Everything below reads the batch as one tournament's worth of work — the authorization
            // above, the capacity check, all five cache keys and the manager badge push are keyed off
            // First(). Authorizing only First() therefore did not just leave a hole (a manager of A
            // could approve rows belonging to B by putting one of their own A rows at the head of the
            // list); it also meant a mixed batch was capacity-checked against the wrong tournament and
            // left the other one's caches stale. Enforce the assumption the method already makes
            // instead of authorizing per row: the approvals screen is per-tournament, so a mixed batch
            // is never a legitimate request.
            var tournamentIds = tournamentRegistration
                .Select(r => r.TournamentId)
                .Distinct()
                .ToList();

            if (tournamentIds.Count > 1)
            {
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.BulkApprovalSingleTournament"]);
            }

            await this.EnsureCanManageTournament(tournamentIds[0]);

            var tournament = tournamentRegistration.First().Tournament;

            // Teams / solo users that are already participants of this tournament. Re-approving a
            // stale pending row for one of them must neither create a second participant nor count
            // against the capacity check below.
            var existingTeamIds = new HashSet<Guid>();
            var existingUserIds = new HashSet<Guid>();
            if (tournament?.TournamentParticipants != null)
            {
                foreach (var participant in tournament.TournamentParticipants)
                {
                    if (participant.TeamId.HasValue) existingTeamIds.Add(participant.TeamId.Value);
                    else if (participant.UserId.HasValue) existingUserIds.Add(participant.UserId.Value);
                }
            }

            // A team can have more than one pending registration row, and a row can belong to a
            // team/user that is already in. We mark every selected row as approved, but materialize
            // exactly one participant per genuinely-new team or solo user. This both avoids attaching
            // the same TournamentTeamEntity twice to the shared DbContext (EF tracking conflict) and
            // gives an accurate incoming-participant count for the capacity check, instead of the raw
            // batch size which over-counts duplicate-team rows.
            var newTeamIds = new HashSet<Guid>();
            var newUserIds = new HashSet<Guid>();
            var registrationsToMaterialize = new List<TournamentRegistrationEntity>();

            foreach (var registration in tournamentRegistration)
            {
                if (registration.TeamId.HasValue)
                {
                    if (!existingTeamIds.Contains(registration.TeamId.Value) && newTeamIds.Add(registration.TeamId.Value))
                    {
                        registrationsToMaterialize.Add(registration);
                    }
                }
                else if (registration.UserId.HasValue)
                {
                    if (!existingUserIds.Contains(registration.UserId.Value) && newUserIds.Add(registration.UserId.Value))
                    {
                        registrationsToMaterialize.Add(registration);
                    }
                }
                else
                {
                    // A registration is normally either team- or user-bound; if somehow neither,
                    // fall back to the original behavior and still create a participant for it.
                    registrationsToMaterialize.Add(registration);
                }
            }

            // Same ban rule as a single approval, for everyone this batch would let in. One banned
            // entrant refuses the batch and is named, so the organizer can reject that row.
            var batchHubId = await this.AppUnitOfWork.TournamentRepository.GetHubId(tournamentIds[0]!.Value);
            await HubBans.EnsureNoneBannedAsync(
                this.AppUnitOfWork,
                this.LocalizationService,
                batchHubId,
                registrationsToMaterialize
                    .Where(r => !r.TeamId.HasValue && r.UserId.HasValue)
                    .Select(r => r.UserId!.Value)
                    .ToList());
            foreach (var registration in registrationsToMaterialize.Where(r => r.TeamId.HasValue))
            {
                await HubBans.EnsureTeamNotBannedAsync(this.AppUnitOfWork, this.LocalizationService, batchHubId, registration.TeamId!.Value);
            }

            // Same entry lock and fresh count as a single approval (see ApproveRegistration).
            await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
            {
                await LockForApprovalAsync(tournamentIds[0]!.Value);
                await this.EnsureRoomFor(tournamentIds[0]!.Value, tournament?.MaxPlayers, registrationsToMaterialize.Count);

                foreach (var registration in tournamentRegistration)
                {
                    await SetRegistrationStatus(registration, TournamentRegistrationStatus.Approved);
                }

                foreach (var registration in registrationsToMaterialize)
                {
                    await CreateTournamentParticipant(registration);
                }

                await this.SaveAsync();
                return true;
            });

            foreach (var registration in tournamentRegistration)
            {
                if (registration.UserId.HasValue)
                {
                    await UserProfileService.InvalidateResultsAsync(cacheService, registration.UserId.Value);
                    // Approval changes which feeds this user sees the tournament under.
                    await cacheService.RemoveByPatternAsync($"user_feed:{registration.UserId}:*");
                }
            }

            await cacheService.RemoveAsync($"tournament:{tournamentRegistration.First().TournamentId}");
            await cacheService.RemoveByPatternAsync($"bracket:{tournamentRegistration.First().TournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentRegistration.First().TournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{tournamentRegistration.First().TournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentRegistration.First().TournamentId}:*");
            // Post-commit safety net — see ApproveRegistration above.
            await cacheService.RemoveAsync($"tournament_participants:{tournamentRegistration.First().TournamentId}");

            // The pending-registrations queue shrank — refresh the managers' badge.
            await this.badgeService.PushToTournamentManagersAsync(tournamentRegistration.First().TournamentId!.Value);
        }

        public async Task RejectRegistration(Guid registrationId)
        {
            var tournamentRegistration = await this.AppUnitOfWork.TournamentRegistrationRepository.ShallowGetByIdOrThrowIfNull(registrationId);

            // F35: rejecting a registration is a manager action.
            await this.EnsureCanManageTournament(tournamentRegistration.TournamentId);

            // Under the entry lock, on a fresh read: a second manager can approve the same row at this
            // moment, and the player would then be in the tournament with a rejected registration.
            await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
            {
                await this.AppUnitOfWork.TournamentRepository.LockEntry(tournamentRegistration.TournamentId!.Value);

                var current = await this.AppUnitOfWork.TournamentRegistrationRepository.ShallowGetByIdOrThrowIfNull(registrationId);
                if (current.Status == TournamentRegistrationStatus.Approved)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.RegistrationAlreadyApproved"]);

                await SetRegistrationStatus(current, TournamentRegistrationStatus.Rejected);
                await this.SaveAsync();
                return true;
            });

            await cacheService.RemoveAsync($"tournament:{tournamentRegistration.TournamentId}");

            // The pending-registrations queue shrank — refresh the managers' badge.
            await this.badgeService.PushToTournamentManagersAsync(tournamentRegistration.TournamentId!.Value);
        }

        public async Task<List<TournamentRegistrationOverview>> GetPendingByTournamentId(Guid tournamentId)
        {
            // Pending registrations contain applicant data and are an organiser workflow, not a
            // public tournament view. Never trust possession of a tournament id as authorization.
            await this.EnsureCanManageTournament(tournamentId);

            var registrations = await this.AppUnitOfWork.TournamentRegistrationRepository.GetPendingByTournamenId(tournamentId);

            return registrations;
        }

        public async Task RegisterTeam(Guid tournamentId, Guid teamId)
        {
            // F35/F37: registering a team is a participant action performed by the team captain — not a
            // manager action and not something a user may do for a team they don't own. Verify the
            // caller is the captain of this team before creating the registration.
            var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            var team = await this.AppUnitOfWork.TournamentTeamRepository.ShallowGetByIdOrThrowIfNull(teamId);
            if (team.CaptainUserId != caller.UserId)
            {
                throw new UnauthorizedAccessToServiceException(this.LocalizationService);
            }

            // Idempotent: this is exposed as a GET, which HTTP clients (OkHttp, etc.) freely retry
            // on a flaky connection. If the first call already created the registration but the
            // response was lost, the retry would otherwise hit BeforeSave's duplicate guard and
            // surface a confusing "already registered" error for something that actually succeeded.
            // Treat an existing non-rejected registration / participant as success instead.
            bool alreadyRegistered = await this.AppUnitOfWork.TournamentRegistrationRepository
                .ExistsNonRejected(tournamentId, null, teamId);
            bool alreadyParticipant = await this.AppUnitOfWork.TournamentParticipantRepository
                .ExistsForTeam(tournamentId, teamId);

            if (alreadyRegistered || alreadyParticipant)
                return;

            var tournamentRegistrationPost = new TournamentRegistrationPost
            {
                Status = TournamentRegistrationStatus.Pending,
                TeamId = teamId,
                TournamentId = tournamentId,
                UserId = null
            };

            await this.SaveEntity(tournamentRegistrationPost);
        }

        private async Task CreateTournamentParticipant(TournamentRegistrationEntity tournamentRegistration)
        {
            try
            {
                if (tournamentRegistration.TeamId.HasValue)
                {
                    // Team tournament: create participant linked to team
                    var tournamentParticipants = new TournamentParticipantPost
                    {
                        TournamentId = tournamentRegistration.TournamentId,
                        UserId = tournamentRegistration.UserId,
                        TeamId = tournamentRegistration.TeamId
                    };

                    var dto = await this.tournamentParticipantService.SaveEntity(tournamentParticipants);

                    // Link the team to the participant
                    var team = await this.AppUnitOfWork.TournamentTeamRepository.ShallowGetByIdOrThrowIfNull(tournamentRegistration.TeamId.Value);
                    team.TournamentParticipantId = dto.Id;
                    await this.AppUnitOfWork.TournamentTeamRepository.UpdateEntity(team, this.UserContextReader);
                }
                else
                {
                    // Solo tournament: existing behavior
                    var tournamentParticipants = new TournamentParticipantPost
                    {
                        TournamentId = tournamentRegistration.TournamentId,
                        UserId = tournamentRegistration.UserId
                    };

                    await this.tournamentParticipantService.SaveEntity(tournamentParticipants);
                }
            }
            catch (Exception ex) when (IsDuplicateParticipantViolation(ex))
            {
                // The unique index on TournamentParticipant rejected this insert because a
                // concurrent approval (e.g. two admins approving at the same moment) already
                // created the participant. The entrant is in — the desired end state — so surface
                // a clear message instead of a raw DB error. The in-memory "already a participant"
                // guard can't catch this; only the DB sees the other transaction's pending row.
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.RegistrationAlreadyApproved"]);
            }
        }

        // Detects a Postgres unique-violation (SqlState 23505) anywhere in the exception chain
        // without taking a compile-time dependency on Npgsql in this layer.
        private static bool IsDuplicateParticipantViolation(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e.GetType().Name == "PostgresException"
                    && e.GetType().GetProperty("SqlState")?.GetValue(e) as string == "23505")
                {
                    return true;
                }
            }

            return false;
        }

        private async Task SetRegistrationStatus(TournamentRegistrationEntity tournamentRegistration, TournamentRegistrationStatus status)
        {
            tournamentRegistration.Status = status;

            await this.AppUnitOfWork.TournamentRegistrationRepository.UpdateEntity(tournamentRegistration, this.UserContextReader);
        }

        /// <summary>
        /// Refuses when the tournament has no room for <paramref name="incoming"/> more entrants. Counts
        /// fresh from the database: call it under ITournamentRepository.LockEntry, so the count can't
        /// change between this check and the insert.
        /// </summary>
        internal async Task EnsureRoomFor(Guid tournamentId, int? maxPlayers, int incoming, string fullMessageKey = "BusinessRule.TournamentFull")
        {
            if (!maxPlayers.HasValue || incoming <= 0)
            {
                return;
            }

            int current = await this.AppUnitOfWork.TournamentParticipantRepository.CountByTournament(tournamentId);
            if (maxPlayers.Value < current + incoming)
            {
                throw new BusinessRuleException(this.LocalizationService[fullMessageKey]);
            }
        }

        /// <summary>
        /// Makes an invited player a participant: their registration row is approved (their own earlier
        /// sign-up is reused when there is one, so the registrations list never shows them twice) and the
        /// participant is created. The caller (TournamentInviteService) holds the entry lock and its
        /// transaction, and has already checked the room, the ban and the invite itself.
        /// </summary>
        internal async Task AdmitInvitedPlayer(Guid tournamentId, Guid userId)
        {
            var existing = await this.AppUnitOfWork.TournamentRegistrationRepository.GetAllByTournamentAndUser(tournamentId, userId);

            TournamentRegistrationEntity registration;
            if (existing.Count > 0)
            {
                registration = existing[0];
                await SetRegistrationStatus(registration, TournamentRegistrationStatus.Approved);

                foreach (var extra in existing.Skip(1))
                {
                    await this.AppUnitOfWork.TournamentRegistrationRepository.HardDeleteEntity(extra);
                }
            }
            else
            {
                registration = new TournamentRegistrationEntity
                {
                    TournamentId = tournamentId,
                    UserId = userId,
                    Status = TournamentRegistrationStatus.Approved,
                };
                await this.AppUnitOfWork.TournamentRegistrationRepository.AddEntity(registration, this.UserContextReader);
            }

            await CreateTournamentParticipant(registration);
            await this.SaveAsync();
        }

        /// <summary>The caches an approval flushes (see ApproveRegistration), for a player admitted by invite.</summary>
        internal async Task InvalidateAfterAdmission(Guid tournamentId, Guid userId)
        {
            await UserProfileService.InvalidateResultsAsync(cacheService, userId);
            await cacheService.RemoveByPatternAsync($"user_feed:{userId}:*");
            await cacheService.RemoveAsync($"tournament:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"bracket:{tournamentId}:*");
            await cacheService.RemoveByPatternAsync($"bracket:v3:{tournamentId}:*");
            await cacheService.RemoveAsync($"league_standings:{tournamentId}");
            await cacheService.RemoveByPatternAsync($"pdf:bracket:{tournamentId}:*");
            await cacheService.RemoveAsync($"tournament_participants:{tournamentId}");

            // A pending sign-up of theirs may just have been approved: refresh the managers' badge.
            await this.badgeService.PushToTournamentManagersAsync(tournamentId);
        }

        protected override IRepository<TournamentRegistrationEntity> GetRepository()
            => this.AppUnitOfWork.TournamentRegistrationRepository;

        private async Task EnsureCanManageTournament(Guid? tournamentId)
        {
            if (!tournamentId.HasValue || !await this.tournamentAuth.CanManageTournamentAsync(tournamentId.Value))
            {
                throw new UnauthorizedAccessToServiceException(this.LocalizationService);
            }
        }
    }
}
