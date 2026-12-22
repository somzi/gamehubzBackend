using Microsoft.AspNetCore.Http;

namespace GameHubz.Logic.Services
{
    public class UserProfileService : AppBaseService
    {
        private readonly IMapper mapper;
        private readonly ICacheService cacheService;
        private readonly CloudinaryStorageService storageService;

        public UserProfileService(
            IMapper mapper,
            IUnitOfWorkFactory unitOfWorkFactory,
            IUserContextReader userContextReader,
            ILocalizationService localizationService,
            ICacheService cacheService,
            CloudinaryStorageService storageService)
            : base(unitOfWorkFactory.CreateAppUnitOfWork(), userContextReader, localizationService)
        {
            this.mapper = mapper;
            this.cacheService = cacheService;
            this.storageService = storageService;
        }

        // Rotate one key per affected player after commit. A read that started before the
        // write can only populate the old version, and paginated history needs no Redis scan.
        // Keep the version longer than every payload it names (at most one minute).
        internal static Task InvalidateResultsAsync(ICacheService cache, Guid userId) =>
            cache.SetAsync($"results_version:{userId}", Guid.NewGuid().ToString("N"), TimeSpan.FromMinutes(5));

        internal static async Task<string> GetResultsVersionAsync(ICacheService cache, Guid id) =>
            await cache.GetAsync<string>($"results_version:{id}") ?? "initial";

        private Task<string> ResultsVersion(Guid id) => GetResultsVersionAsync(cacheService, id);

        public async Task<List<MatchListItemDto>> GetMatches(Guid id, int pageNumber) =>
            (await GetMatchesPage(id, pageNumber)).Items;

        public async Task<(List<MatchListItemDto> Items, string Version)> GetMatchesPage(Guid id, int pageNumber)
        {
            const int pageSize = 10;
            // Return the version used for this exact cache read, including an empty last page.
            var version = await ResultsVersion(id);
            string key = $"user_matches:{id}:p:{pageNumber}:{version}";
            var cached = await cacheService.GetAsync<List<MatchListItemDto>>(key);
            if (cached != null) return (cached, version);

            var matches = await this.AppUnitOfWork.MatchRepository.GetLastMatchesByUserId(id, pageSize, pageNumber);

            await cacheService.SetAsync(key, matches, TimeSpan.FromSeconds(30));
            return (matches, version);
        }

        public async Task<PlayerMatchesDto> GetStats(Guid id)
        {
            string key = $"player_stats:{id}:{await ResultsVersion(id)}";

            var cachedStats = await cacheService.GetAsync<PlayerMatchesDto>(key);
            if (cachedStats != null) return cachedStats;

            var stats = await this.AppUnitOfWork.MatchRepository.GetStatsByUserId(id);
            var numberOfTournamentsWon = await this.AppUnitOfWork.TournamentRepository.GetNumberOfTournamentsWonByUserId(id);
            stats.TournamentsWon = numberOfTournamentsWon;

            var perforamance = await this.AppUnitOfWork.MatchRepository.GetPerformanceByUserId(id);

            var result = new PlayerMatchesDto
            {
                Stats = stats,
                Performance = perforamance
            };

            await cacheService.SetAsync(key, result, TimeSpan.FromSeconds(30));

            return result;
        }

        public async Task<EntityListDto<TournamentOverview>> GetTournaments(Guid id, int pageNumber)
        {
            const int pageSize = 10;

            string key = $"user_profile_tournaments:{id}:p:{pageNumber}:{await ResultsVersion(id)}";
            var cached = await cacheService.GetAsync<EntityListDto<TournamentOverview>>(key);
            if (cached != null) return cached;

            var tournaments = await this.AppUnitOfWork.TournamentParticipantRepository.GetByUserIdPaged(id, pageNumber, pageSize);

            await cacheService.SetAsync(key, tournaments, TimeSpan.FromMinutes(1));
            return tournaments;
        }

        public async Task<UserProfileDto> GetUserProfileAsync(Guid userId)
        {
            string key = $"user_profile:{userId}";

            var cachedProfile = await cacheService.GetAsync<UserProfileDto>(key);
            if (cachedProfile == null)
            {
                var userEntity = await this.AppUnitOfWork.UserRepository.GetWithSocials(userId);

                if (userEntity == null)
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.UserNotFoundNoDot"]);

                cachedProfile = this.mapper.Map<UserProfileDto>(userEntity);

                await cacheService.SetAsync(key, cachedProfile, TimeSpan.FromHours(1));
            }

            // The public Discord chip is gated on DiscordUserId (it builds the discord.com/users
            // link). Drop it whenever the owner hasn't opted in — for EVERYONE, so the owner's own
            // profile view matches what others see. Safe to mutate: the cache round-trips through
            // JSON, every read gets a fresh instance.
            if (!cachedProfile.DiscordShowOnProfile)
            {
                cachedProfile.DiscordUserId = null;
            }

            // Private link settings (username, DM + show-on-profile switches) never leave to other
            // viewers — they only prefill the owner's own Socials screen.
            var caller = await this.UserContextReader.GetTokenUserInfoFromContext();
            if (caller == null || caller.UserId != userId)
            {
                cachedProfile.DiscordUsername = null;
                cachedProfile.DiscordDmEnabled = true;
                cachedProfile.DiscordShowOnProfile = false;
            }

            return cachedProfile;
        }

        /// <summary>
        /// The caller's own notification preferences. Its own endpoint rather than a field on the
        /// profile DTO: the Settings screen needs it without pulling stats, socials and the rest.
        /// </summary>
        public async Task<NotificationSettingsDto> GetMyNotificationSettings()
        {
            var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            var user = await this.AppUnitOfWork.UserRepository.GetByIdOrThrowIfNull(caller.UserId);

            return NotificationSettingsDto.FromUser(user);
        }

        public async Task<NotificationSettingsDto> UpdateMyNotificationSettings(NotificationSettingsDto settings)
        {
            var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            var user = await this.AppUnitOfWork.UserRepository.GetByIdOrThrowIfNull(caller.UserId);

            settings.ApplyTo(user);

            await this.AppUnitOfWork.UserRepository.UpdateEntity(user, this.UserContextReader);
            await this.SaveAsync();

            return NotificationSettingsDto.FromUser(user);
        }

        public async Task<NotificationSourcePageDto> GetNotificationSources(string kind, int page, string? search)
        {
            var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();
            return await this.AppUnitOfWork.UserRepository.GetNotificationSources(caller.UserId, kind, page, search);
        }

        public async Task UploadAvatar(IFormFile file)
        {
            var userId = (await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull()).UserId;

            // Keyed by id, not by username. The storage layer strips everything outside
            // [a-zA-Z0-9_-] from a path, so two usernames could land on one folder ("a.b" and
            // "a_b"; every all-Cyrillic or all-emoji name on the bare "users/") and each upload
            // overwrote the other player's picture. An id cannot collide and survives a rename.
            // Avatars uploaded before this stay where they are — AvatarUrl still points at them,
            // and nothing writes to the old name-based folders any more.
            string fileName = $"avatar";
            string folderPath = $"users/{userId}";

            string? url = await storageService.UploadFileAsync(file, folderPath, fileName);

            // Read only now: the upload takes seconds, and saving a row read before it would undo a
            // profile change made in the meantime.
            var user = await this.AppUnitOfWork.UserRepository.GetByIdOrThrowIfNull(userId);
            user.AvatarUrl = url;

            await this.AppUnitOfWork.UserRepository.UpdateEntity(user, this.UserContextReader);

            await this.SaveAsync();

            await cacheService.RemoveAsync($"user_profile:{user.Id}");
        }

        public async Task<PlayerMatchesV2Dto> GetStatsV2(Guid id)
        {
            string key = $"player_stats_v2:{id}:{await ResultsVersion(id)}";

            var cachedStats = await cacheService.GetAsync<PlayerMatchesV2Dto>(key);
            if (cachedStats != null) return cachedStats;

            // The full newest-first history already supplies recent form and the win streak.
            // Count wins/losses from it too, avoiding a second participant lookup and match query.
            var outcomes = await this.AppUnitOfWork.MatchRepository.GetOutcomesByUserId(id);
            var stats = new PlayerStatsDto
            {
                TotalMatches = outcomes.Count,
                Wins = outcomes.Count(outcome => outcome == "W"),
                Losses = outcomes.Count(outcome => outcome == "L"),
                TournamentsWon = await this.AppUnitOfWork.TournamentRepository.GetNumberOfTournamentsWonByUserId(id),
                TournamentsPlayed = await this.AppUnitOfWork.TournamentParticipantRepository.CountTournamentsByUserId(id)
            };
            stats.LongestWinStreak = LongestWinStreak(outcomes);

            var result = new PlayerMatchesV2Dto
            {
                Stats = stats,
                Performance = outcomes
                    .Take(10)
                    .Select(outcome => new PerformanceV2Dto { Outcome = outcome })
                    .ToList()
            };

            await cacheService.SetAsync(key, result, TimeSpan.FromSeconds(30));

            return result;
        }

        private static int LongestWinStreak(List<string> outcomes)
        {
            int longest = 0;
            int current = 0;

            foreach (var outcome in outcomes)
            {
                current = outcome == "W" ? current + 1 : 0;
                longest = Math.Max(longest, current);
            }

            return longest;
        }

        /// <summary>
        /// Completed meetings between two players, expressed from <paramref name="id"/>'s
        /// perspective. Kept separate from the general profile payload because the matchup screen
        /// is opened far less often than a profile and should not make every profile request pair-
        /// specific. The short cache matches the existing form/stat snapshots.
        /// </summary>
        public async Task<HeadToHeadDto> GetHeadToHead(Guid id, Guid opponentId)
        {
            string key = $"head_to_head:{id}:{opponentId}:{await ResultsVersion(id)}:{await ResultsVersion(opponentId)}";

            var cached = await cacheService.GetAsync<HeadToHeadDto>(key);
            if (cached != null) return cached;

            var result = await this.AppUnitOfWork.MatchRepository.GetHeadToHead(id, opponentId);
            await cacheService.SetAsync(key, result, TimeSpan.FromSeconds(30));

            return result;
        }
    }
}
