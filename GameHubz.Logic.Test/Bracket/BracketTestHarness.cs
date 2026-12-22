using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using AutoMapper;
using FluentValidation;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Npgsql;
using NUnit.Framework;

using GameHubz.Common.Interfaces;
using GameHubz.Common.Models;
using GameHubz.Data.Context;
using GameHubz.DataModels.Config;
using GameHubz.DataModels.Consts;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Enums;
using GameHubz.Logic.Interfaces;
using GameHubz.Logic.Services;
using GameHubz.Logic.SignalR;
using GameHubz.Logic.Test.Factories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace GameHubz.Logic.Test.Bracket
{
    /// <summary>
    /// Builds a real <see cref="BracketService"/> wired over an EF Core database. Two backends:
    /// <list type="bullet">
    /// <item>In-memory (default) — fast, used for generation + structure-read tests.</item>
    /// <item>SQLite in-memory (<c>useSqlite: true</c>) — a real relational provider, needed for the
    /// result/advancement path because it calls <c>pg_advisory_lock</c> via raw SQL (relational-only)
    /// and uses relational query features. The Postgres advisory-lock functions are registered as
    /// no-ops on the connection so the production locking code runs unchanged.</item>
    /// </list>
    /// Auxiliary collaborators (cache, notifications) are lightweight fakes; the authorization service
    /// is real but never reaches its UserHubService because the test token is an Admin, which
    /// short-circuits CanManageTournamentAsync.
    ///
    /// Each call to <see cref="NewService"/> gets a fresh context (clean change-tracker) over the same
    /// store, mirroring a new request scope — call once per logical operation when chaining
    /// generate -> report -> revert. Reads for assertions go through <see cref="ReadContext"/>.
    /// </summary>
    internal sealed class BracketTestHarness
    {
        private readonly Func<ApplicationContext> newContext;
        private readonly SqliteConnection? sqliteConnection;
        private readonly ILocalizationService localization;
        private readonly IMapper mapper;
        private readonly SearchService searchService;
        private readonly ServiceFunctions serviceFunctions;
        private BracketService? lazyService;

        public FakeCacheService Cache { get; } = new();
        public FakeNotificationService Notifications { get; } = new();
        public IUserContextReader UserContext { get; }

        /// <summary>The Admin/owner user id the mocked token resolves to.</summary>
        public static Guid OwnerUserId => Guid.Parse(Consts.TestUserId);

        /// <summary>Attached to the next context only, so a race test can pause one request at a chosen point.</summary>
        public IInterceptor? NextInterceptor { get; set; }

        /// <summary>
        /// Variable holding the connection string of a disposable PostgreSQL database. Tests that need a
        /// real server are skipped without it, so the release check (test-release.ps1, CI) sets it.
        /// </summary>
        public const string PostgresVariable = "GAMEHUBZ_QUERY_TEST_POSTGRES";

        public BracketTestHarness(bool useSqlite = false, bool usePostgres = false)
        {
            localization = new LocalizationServiceFactory().CreateService();
            UserContext = new UserContextReaderFactory().CreateService();
            mapper = new MapperFactory().CreateService();
            searchService = new SearchServiceFactory().CreateService();
            serviceFunctions = new ServiceFunctionsFactory().CreateService();

            if (usePostgres)
            {
                var connectionString = Environment.GetEnvironmentVariable(PostgresVariable);
                if (string.IsNullOrEmpty(connectionString))
                    Assert.Ignore($"Requires a disposable PostgreSQL database in {PostgresVariable}.");

                var schemaConnection = PostgresSchema(connectionString);
                newContext = () => new ApplicationContext(
                    Intercepted(new DbContextOptionsBuilder<ApplicationContext>().UseNpgsql(schemaConnection)).Options);
            }
            else if (useSqlite)
            {
                // Foreign Keys=False: these tests exercise bracket math, not referential integrity.
                // Disabling FK enforcement keeps seeding identical to the in-memory provider (no need to
                // seed the whole User graph behind every participant/hub-owner FK).
                sqliteConnection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
                sqliteConnection.Open();

                // Make the Postgres advisory-lock calls in TournamentRepository.AcquireAdvancementLock
                // resolve to harmless no-ops instead of "no such function".
                sqliteConnection.CreateFunction("pg_advisory_lock", (long key) => 1L);
                sqliteConnection.CreateFunction("pg_advisory_unlock", (long key) => 1L);

                newContext = () => new TestApplicationContext(
                    Intercepted(new DbContextOptionsBuilder<TestApplicationContext>().UseSqlite(sqliteConnection)).Options);

                using var init = newContext();
                init.Database.EnsureCreated();
            }
            else
            {
                var inMemoryOptions = new DbContextOptionsBuilder<ApplicationContext>()
                    .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                    .Options;

                newContext = () => new ApplicationContext(inMemoryOptions);
            }
        }

        private static string? preparedPostgres;

        // The harness never cleans up after itself, while the other PostgreSQL tests expect to be alone
        // in the public schema. So it works in a schema of its own, recreated once per test run.
        private static string PostgresSchema(string connectionString)
        {
            if (preparedPostgres != null) return preparedPostgres;

            // First, because EnsureCreated does nothing once any schema of the database has tables.
            using var shared = new ApplicationContext(
                new DbContextOptionsBuilder<ApplicationContext>().UseNpgsql(connectionString).Options);
            shared.Database.EnsureCreated();
            shared.Database.ExecuteSqlRaw("DROP SCHEMA IF EXISTS bracket_harness CASCADE; CREATE SCHEMA bracket_harness;");

            var builder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = "bracket_harness",
                // Same as Foreign Keys=False below: the seeds leave out the user graph.
                Options = "-c session_replication_role=replica",
            };
            using var own = new ApplicationContext(
                new DbContextOptionsBuilder<ApplicationContext>().UseNpgsql(builder.ConnectionString).Options);
            own.Database.ExecuteSqlRaw(own.Database.GenerateCreateScript());

            return preparedPostgres = builder.ConnectionString;
        }

        private DbContextOptionsBuilder<T> Intercepted<T>(DbContextOptionsBuilder<T> builder)
            where T : DbContext
        {
            if (NextInterceptor != null)
            {
                builder.AddInterceptors(NextInterceptor);
                NextInterceptor = null;
            }

            return builder;
        }

        /// <summary>
        /// A BracketService over a FRESH context (clean change-tracker) that shares the same store,
        /// cache and notification sink. Mirrors a new request scope in production — call once per
        /// logical operation when chaining generate -> report -> revert, so accumulated tracked
        /// entities from one step don't collide with the next. Uses the default Admin token.
        /// </summary>
        public BracketService NewService() => BuildService(UserContext);

        /// <summary>
        /// A BracketService acting as a specific (typically non-privileged) user — used to exercise
        /// the result-approval / proposal path. NOTE: for a non-Admin, non-owner caller you must also
        /// pre-seed the authz cache (see <see cref="DenyManageFor"/>) so CanManageTournamentAsync
        /// resolves to false without dereferencing the (null) UserHubService.
        /// </summary>
        public BracketService NewServiceAsUser(Guid userId, string role = "User")
            => BuildService(BuildReader(userId, role));

        /// <summary>
        /// A BracketService acting as a platform admin: the default identity with RoleEnum set, as
        /// AccessTokenReader does from the JWT. The default token carries only the "Admin" role string,
        /// so it acts as the hub owner and is refused admin-only operations such as the bracket swap.
        /// </summary>
        public BracketService NewServiceAsPlatformAdmin()
            => BuildService(BuildReader(OwnerUserId, "Admin", GameHubz.Common.Consts.UserRoleEnum.Admin));

        private BracketService BuildService(IUserContextReader userContext)
        {
            var factory = new TestUnitOfWorkFactory(newContext(), localization);

            var hubActivityService = new HubActivityService(
                factory, mapper, localization, new Mock<IValidator<HubActivityEntity>>().Object,
                searchService, serviceFunctions, userContext, Cache);

            // userHubService is null!: the Admin token short-circuits CanManageTournamentAsync, and
            // for non-Admin callers the test pre-seeds the authz cache so the null is never reached.
            var tournamentAuth = new TournamentAuthorizationService(
                factory, userContext, localization, Cache, userHubService: null!);

            // Bracket tests enqueue refreshes without starting the worker. Queue delivery and
            // fresh-scope computation are covered independently by BadgeRefreshQueueTests.
            var badgeService = new BadgeService(
                factory, userContext, localization,
                new Mock<IHubContext<UserHub>>().Object,
                new BadgeRefreshQueue(new Mock<IServiceScopeFactory>().Object, NullLogger<BadgeRefreshQueue>.Instance));

            // Real notifiers over the shared store: test hubs never carry a DiscordWebhookUrl, so the
            // Discord branch resolves to "not configured" and only the mocked transport would be hit.
            var discordNotifications = new Mock<IDiscordNotificationService>().Object;
            var tournamentNotifier = new TournamentNotifier(factory, Notifications, discordNotifications);
            var matchNotifier = new MatchNotifier(factory, discordNotifications);
            var bracketNotifier = new BracketNotifier(factory, Notifications, discordNotifications);

            // Personal bot DMs (phase 2): mocked transport — test users never link Discord, so the
            // DM branches no-op before ever reaching it.
            var discordDm = new Mock<IDiscordDmService>().Object;
            var shareLinks = Options.Create(new ShareLinksConfig());

            // No test connection ever joins a chat group, so the registry stays empty and the mocked
            // hub context is never reached.
            var chatAccessRevoker = new MatchChatAccessRevoker(
                new Mock<IHubContext<MatchChatHub>>().Object, new MatchChatConnectionRegistry());

            return new BracketService(
                factory, userContext, localization,
                hubActivityService, Cache, Notifications, tournamentAuth, badgeService,
                tournamentNotifier, matchNotifier, bracketNotifier,
                discordDm, shareLinks, chatAccessRevoker);
        }

        /// <summary>
        /// TeamMatchService acting as a specific user — drives the tie-break representative flow.
        /// Same fresh-context-per-operation rule as NewService. Pass role "Admin" to exercise the
        /// tournament-manager path; for a non-manager caller that is not a captain picking off
        /// their own roster, pre-seed the authz cache with <see cref="DenyManageFor"/> (same
        /// null-UserHubService caveat as <see cref="BuildService"/>).
        /// </summary>
        public TeamMatchService NewTeamMatchServiceAsUser(Guid userId, string role = "User")
        {
            var factory = new TestUnitOfWorkFactory(newContext(), localization);
            var userContext = BuildReader(userId, role);

            return new TeamMatchService(
                factory,
                userContext,
                localization,
                Cache,
                new TournamentAuthorizationService(factory, userContext, localization, Cache, userHubService: null!));
        }

        /// <summary>
        /// MatchService acting as a specific user — drives the scheduling flow (availability,
        /// clear-schedule). Storage and the two streaming collaborators are inert stand-ins:
        /// nothing on the scheduling path reaches them. Same fresh-context-per-operation rule as
        /// <see cref="NewService"/>; for a caller who must NOT be a manager, pre-seed the authz
        /// cache with <see cref="DenyManageFor"/> (same null-UserHubService caveat as
        /// <see cref="BuildService"/>).
        /// </summary>
        public MatchService NewMatchServiceAsUser(
            Guid userId, string role = "User", DbCommandInterceptor? interceptor = null)
        {
            // Per-request interception lets race tests pause immediately before taking the lock,
            // without intercepting the separate request that performs the competing swap.
            var context = interceptor == null
                ? newContext()
                : new TestApplicationContext(new DbContextOptionsBuilder<TestApplicationContext>()
                    .UseSqlite(sqliteConnection ?? throw new InvalidOperationException("Interception requires SQLite."))
                    .AddInterceptors(interceptor)
                    .Options);
            var factory = new TestUnitOfWorkFactory(context, localization);
            var userContext = BuildReader(userId, role);

            IConfiguration configuration = new ConfigurationBuilder().Build();

            var badgeService = new BadgeService(
                factory, userContext, localization,
                new Mock<IHubContext<UserHub>>().Object,
                new BadgeRefreshQueue(new Mock<IServiceScopeFactory>().Object, NullLogger<BadgeRefreshQueue>.Instance));

            return new MatchService(
                factory,
                mapper,
                localization,
                new Mock<IValidator<MatchEntity>>().Object,
                searchService,
                serviceFunctions,
                userContext,
                new Mock<IStorageService>().Object,
                Notifications,
                new TournamentAuthorizationService(factory, userContext, localization, Cache, userHubService: null!),
                new StreamVodResolver(Array.Empty<IStreamPlatformClient>(), configuration, NullLogger<StreamVodResolver>.Instance),
                new YouTubeStreamClient(new Mock<IHttpClientFactory>().Object, configuration, NullLogger<YouTubeStreamClient>.Instance),
                badgeService,
                new Mock<IDiscordDmService>().Object,
                Cache,
                Options.Create(new ShareLinksConfig()));
        }

        /// <summary>
        /// MatchVerificationService acting as a specific user — drives the "Verify Result" flow. Storage
        /// is whatever the test hands in (a mock that "stores" the clip), since the final step uploads
        /// one. Same fresh-context-per-operation rule and the same authz-cache caveat as
        /// <see cref="NewMatchServiceAsUser"/>.
        /// </summary>
        public MatchVerificationService NewMatchVerificationServiceAsUser(
            Guid userId,
            IStorageService storage,
            string role = "User",
            ICacheService? cache = null)
        {
            var factory = new TestUnitOfWorkFactory(newContext(), localization);
            var userContext = BuildReader(userId, role);

            // A test may hand in its own cache to steer the key-issue counter; authorization keeps the
            // shared one, where DenyManageFor pre-seeds its answers.
            return new MatchVerificationService(
                factory,
                userContext,
                localization,
                storage,
                new TournamentAuthorizationService(factory, userContext, localization, Cache, userHubService: null!),
                cache ?? Cache,
                BuildVerificationPhoneService(factory, userContext));
        }

        public TournamentVerificationPhoneService NewVerificationPhoneServiceAsUser(Guid userId, string role = "User") =>
            BuildVerificationPhoneService(new TestUnitOfWorkFactory(newContext(), localization), BuildReader(userId, role));

        public BadgeService NewBadgeServiceAsUser(Guid userId) => new(
            new TestUnitOfWorkFactory(newContext(), localization), BuildReader(userId, "User"), localization,
            new Mock<IHubContext<UserHub>>().Object,
            new BadgeRefreshQueue(new Mock<IServiceScopeFactory>().Object, NullLogger<BadgeRefreshQueue>.Instance));

        private TournamentVerificationPhoneService BuildVerificationPhoneService(IUnitOfWorkFactory factory, IUserContextReader reader) =>
            new(factory, reader, localization,
                new TournamentAuthorizationService(factory, reader, localization, Cache, userHubService: null!),
                Notifications, new BadgeService(factory, reader, localization,
                    new Mock<IHubContext<UserHub>>().Object,
                    new BadgeRefreshQueue(new Mock<IServiceScopeFactory>().Object, NullLogger<BadgeRefreshQueue>.Instance)), Cache);

        /// <summary>
        /// TournamentService over a fresh request-like context. The round scheduling path exercised
        /// by cache tests only needs authorization, persistence and the shared cache; the notification
        /// collaborators are intentionally inert.
        /// </summary>
        public TournamentService NewTournamentService()
        {
            var factory = new TestUnitOfWorkFactory(newContext(), localization);
            var tournamentAuth = new TournamentAuthorizationService(
                factory, UserContext, localization, Cache, userHubService: null!);

            return new TournamentService(
                factory,
                mapper,
                localization,
                new Mock<IValidator<TournamentEntity>>().Object,
                searchService,
                serviceFunctions,
                UserContext,
                hubActivityService: null!,
                Cache,
                tournamentNotifier: null!,
                tournamentAuth,
                userHubService: null!,
                evidenceRetention: null!);
        }

        /// <summary>
        /// TournamentService able to run lifecycle transitions (open / cancel / delete): hub activity,
        /// the tournament notifier and the evidence purge are real (with inert outer edges). Runs on
        /// <paramref name="context"/> when given, so a test can put interceptors on it.
        /// </summary>
        public TournamentService NewLifecycleTournamentService(ApplicationContext? context = null)
        {
            var factory = new TestUnitOfWorkFactory(context ?? newContext(), localization);
            var tournamentAuth = new TournamentAuthorizationService(
                factory, UserContext, localization, Cache, userHubService: null!);
            var hubActivityService = new HubActivityService(
                factory, mapper, localization, new Mock<IValidator<HubActivityEntity>>().Object,
                searchService, serviceFunctions, UserContext, Cache);
            var notifier = new TournamentNotifier(factory, Notifications, new Mock<IDiscordNotificationService>().Object);
            var evidenceRetention = new EvidenceRetentionService(
                factory,
                new Mock<IStorageService>().Object,
                UserContext,
                NullLogger<EvidenceRetentionService>.Instance,
                new ConfigurationBuilder().Build());

            return new TournamentService(
                factory,
                mapper,
                localization,
                new Mock<IValidator<TournamentEntity>>().Object,
                searchService,
                serviceFunctions,
                UserContext,
                hubActivityService,
                Cache,
                notifier,
                tournamentAuth,
                userHubService: null!,
                evidenceRetention);
        }

        /// <summary>
        /// Leaves a match in the state SetAvailability produces once both sides overlap: a confirmed
        /// kick-off, Scheduled, and both slot columns filled.
        /// </summary>
        public void MarkScheduled(Guid matchId, DateTime kickOff)
        {
            using var ctx = ReadContext();
            var match = ctx.Set<MatchEntity>().Single(m => m.Id == matchId);

            match.Status = MatchStatus.Scheduled;
            match.ScheduledStartTime = kickOff;
            match.HomeSlots = new List<DateTime> { kickOff, kickOff.AddHours(1) };
            match.AwaySlots = new List<DateTime> { kickOff };
            match.HomeSlotsSetOn = DateTime.UtcNow;
            match.AwaySlotsSetOn = DateTime.UtcNow;

            ctx.SaveChanges();
        }

        /// <summary>Account writes as a specific user. Nothing here sends mail or reaches the tournament service.</summary>
        public UserService NewUserServiceAsUser(Guid userId)
        {
            var hasher = new Mock<IPasswordHasher>();
            hasher.Setup(x => x.HashPassword(It.IsAny<string>(), It.IsAny<string>())).Returns("hash");

            return new UserService(
                new TestUnitOfWorkFactory(newContext(), localization), mapper,
                new GameHubz.Logic.Validators.UserValidator(new TestUnitOfWorkFactory(newContext(), localization), localization),
                localization, null!, searchService, BuildReader(userId, "User"), serviceFunctions,
                new AnonymousUserContextReader(), new GameHubz.Logic.Utility.DateTimeProvider(), hasher.Object, null!, null!, Cache);
        }

        /// <summary>TournamentTeamService acting as a specific user — drives the captain's lineup swap.</summary>
        public TournamentTeamService NewTournamentTeamServiceAsUser(Guid userId)
        {
            var factory = new TestUnitOfWorkFactory(newContext(), localization);
            var reader = BuildReader(userId, "User");

            return new TournamentTeamService(
                factory, reader, localization, Cache, Notifications, BuildBadgeService(factory, reader),
                new TournamentAuthorizationService(factory, reader, localization, Cache, userHubService: null!),
                // Following the hub after an entry never fails the entry; here it has nothing to follow with.
                new UserHubRequestService(factory, null!, localization, null!, null!, null!, reader,
                    Cache, null!, null!, null!, NullLogger<UserHubRequestService>.Instance));
        }

        /// <summary>TournamentParticipantService as the default (admin) user — drives the player swap.</summary>
        public TournamentParticipantService NewTournamentParticipantService()
        {
            var factory = new TestUnitOfWorkFactory(newContext(), localization);

            return new TournamentParticipantService(
                factory, mapper, localization, new Mock<IValidator<TournamentParticipantEntity>>().Object,
                searchService, serviceFunctions, UserContext, Cache,
                new TournamentAuthorizationService(factory, UserContext, localization, Cache, userHubService: null!),
                BuildBadgeService(factory, UserContext), Notifications,
                new ConfigurationBuilder().AddInMemoryCollection().Build());
        }

        private BadgeService BuildBadgeService(IUnitOfWorkFactory factory, IUserContextReader reader) => new(
            factory, reader, localization, new Mock<IHubContext<UserHub>>().Object,
            new BadgeRefreshQueue(new Mock<IServiceScopeFactory>().Object, NullLogger<BadgeRefreshQueue>.Instance));

        public HubService NewHubService() => new HubService(
            new TestUnitOfWorkFactory(newContext(), localization), mapper,
            new Mock<IValidator<HubEntity>>().Object, localization, searchService, UserContext, serviceFunctions,
            NewTournamentService(), Cache, null!, null!, null!, null!);

        private static IUserContextReader BuildReader(Guid userId, string role,
            GameHubz.Common.Consts.UserRoleEnum? roleEnum = null)
        {
            var token = new TokenUserInfo { UserId = userId, Role = role, RoleEnum = roleEnum };
            var reader = new Mock<IUserContextReader>();
            reader.Setup(x => x.GetTokenUserInfoFromContext()).Returns(Task.FromResult<TokenUserInfo?>(token));
            reader.Setup(x => x.GetTokenUserInfoFromContextThrowIfNull()).Returns(Task.FromResult(token));
            reader.Setup(x => x.GetRequestData())
                .Returns(Task.FromResult(new UserRequestData(token, Languages.Serbian)));
            return reader.Object;
        }

        /// <summary>
        /// Pre-seeds the authorization cache so <paramref name="userId"/> is treated as NOT a tournament
        /// manager — lets the proposal path run for a participant without a real UserHubService.
        /// </summary>
        public Task DenyManageFor(Guid userId, Guid tournamentId)
            => Cache.SetAsync<bool?>($"tournament_authz:{userId}:{tournamentId}", false);

        /// <summary>The opposite of <see cref="DenyManageFor"/>: <paramref name="userId"/> manages the tournament, like a hub owner.</summary>
        public Task AllowManageFor(Guid userId, Guid tournamentId)
            => Cache.SetAsync<bool?>($"tournament_authz:{userId}:{tournamentId}", true);

        /// <summary>Convenience single-operation service (generation / single-read tests). Built once.</summary>
        public BracketService Service => lazyService ??= NewService();

        public ApplicationContext ReadContext() => newContext();

        /// <summary>Mirror of the generator's bracket-size rule, for computing expected counts.</summary>
        public static int NextPowerOfTwo(int n)
        {
            int power = 1;
            while (power < n) power <<= 1;
            return power;
        }

        // ---- Seeding -------------------------------------------------------

        /// <summary>
        /// Seeds a hub-owned tournament with <paramref name="participantCount"/> participants
        /// (Seed = 1..N in creation order). Returns the tournament id.
        ///
        /// Seeding goes through a dedicated context (not the service's), so the service loads
        /// the data fresh on its own context — exactly as it would against a real database. Sharing
        /// the service's context here would leave the seeded rows tracked and make the generators'
        /// UpdateEntity calls throw an identity conflict.
        /// </summary>
        public Task<Guid> SeedSoloTournamentAsync(
            TournamentFormat format,
            int participantCount,
            bool hasThirdPlaceMatch = false,
            bool requireResultApproval = false,
            bool doubleRoundRobin = false,
            int? qualifiersPerGroup = null,
            int? groupsCount = null,
            KnockoutEliminationType? knockoutEliminationType = null,
            int? swissRoundsCount = null,
            int? swissKnockoutQualifiers = null,
            int? swissDirectQualifiers = null,
            int bestOf = 1,
            TeamWinCondition seriesWinCondition = TeamWinCondition.MatchWins,
            int? tiebreakBestOf = null)
            => SeedTournamentAsync(
                format, participantCount, isTeam: false, teamSize: null,
                hasThirdPlaceMatch, requireResultApproval, doubleRoundRobin,
                qualifiersPerGroup, groupsCount, knockoutEliminationType,
                swissRoundsCount, swissKnockoutQualifiers, swissDirectQualifiers,
                bestOf, seriesWinCondition, tiebreakBestOf);

        /// <summary>
        /// Seeds a team tournament. Participants stand in for team entries (no roster rows are
        /// created — sub-match generation tolerates an empty roster, filling the per-player slots
        /// with null user ids, which is enough to assert the sub-match count and shape).
        /// </summary>
        public Task<Guid> SeedTeamTournamentAsync(
            TournamentFormat format,
            int teamCount,
            int teamSize,
            bool hasThirdPlaceMatch = false,
            bool requireResultApproval = false,
            bool doubleRoundRobin = false,
            int? qualifiersPerGroup = null,
            int? groupsCount = null,
            int bestOf = 1,
            TeamWinCondition seriesWinCondition = TeamWinCondition.MatchWins,
            int? tiebreakBestOf = null)
            => SeedTournamentAsync(
                format, teamCount, isTeam: true, teamSize,
                hasThirdPlaceMatch, requireResultApproval, doubleRoundRobin,
                qualifiersPerGroup, groupsCount, knockoutEliminationType: null,
                swissRoundsCount: null, swissKnockoutQualifiers: null, swissDirectQualifiers: null,
                bestOf, seriesWinCondition, tiebreakBestOf);

        private async Task<Guid> SeedTournamentAsync(
            TournamentFormat format,
            int participantCount,
            bool isTeam,
            int? teamSize,
            bool hasThirdPlaceMatch,
            bool requireResultApproval,
            bool doubleRoundRobin,
            int? qualifiersPerGroup,
            int? groupsCount,
            KnockoutEliminationType? knockoutEliminationType,
            int? swissRoundsCount,
            int? swissKnockoutQualifiers,
            int? swissDirectQualifiers,
            int bestOf,
            TeamWinCondition seriesWinCondition,
            int? tiebreakBestOf)
        {
            var hubId = Guid.NewGuid();
            var tournamentId = Guid.NewGuid();

            using var ctx = ReadContext();

            ctx.Add(new HubEntity { Id = hubId, UserId = OwnerUserId, Name = "Test Hub", IsDeleted = false });

            ctx.Add(new TournamentEntity
            {
                Id = tournamentId,
                HubId = hubId,
                Name = "Test Tournament",
                Status = TournamentStatus.InProgress,
                Format = format,
                IsTeamTournament = isTeam,
                TeamSize = teamSize,
                HasThirdPlaceMatch = hasThirdPlaceMatch,
                RequireResultApproval = requireResultApproval,
                DoubleRoundRobin = doubleRoundRobin,
                QualifiersPerGroup = qualifiersPerGroup,
                GroupsCount = groupsCount,
                KnockoutEliminationType = knockoutEliminationType,
                SwissRoundsCount = swissRoundsCount,
                SwissKnockoutQualifiers = swissKnockoutQualifiers,
                SwissDirectQualifiers = swissDirectQualifiers,
                BestOf = bestOf,
                SeriesWinCondition = seriesWinCondition,
                TiebreakBestOf = tiebreakBestOf,
                IsDeleted = false,
            });

            for (int i = 0; i < participantCount; i++)
            {
                ctx.Add(new TournamentParticipantEntity
                {
                    Id = Guid.NewGuid(),
                    TournamentId = tournamentId,
                    UserId = isTeam ? null : Guid.NewGuid(),
                    TeamId = isTeam ? Guid.NewGuid() : null,
                    Seed = i + 1,
                    IsDeleted = false,
                });
            }

            await ctx.SaveChangesAsync();
            return tournamentId;
        }

        /// <summary>
        /// Creates the TournamentTeam + member rows behind a seeded participant's TeamId. The
        /// default team seeding leaves TeamId dangling (enough for generation-shape tests); flows
        /// that read the roster — captain checks, the tie-break representative submission — need
        /// the real rows. FKs are off in the SQLite harness, so no User rows are required.
        /// </summary>
        public async Task SeedTeamRosterAsync(Guid teamId, Guid tournamentId, Guid captainUserId, params Guid[] otherMemberUserIds)
        {
            using var ctx = ReadContext();

            ctx.Add(new TournamentTeamEntity
            {
                Id = teamId,
                TournamentId = tournamentId,
                TeamName = "Team " + teamId.ToString("N").Substring(0, 6),
                CaptainUserId = captainUserId,
                IsDeleted = false,
            });

            foreach (var userId in new[] { captainUserId }.Concat(otherMemberUserIds))
            {
                ctx.Add(new TournamentTeamMemberEntity
                {
                    Id = Guid.NewGuid(),
                    TeamId = teamId,
                    UserId = userId,
                    IsDeleted = false,
                });
            }

            await ctx.SaveChangesAsync();
        }

        // ---- Reads for assertions -----------------------------------------

        public List<MatchEntity> Matches(Guid tournamentId)
        {
            using var ctx = ReadContext();
            return ctx.Set<MatchEntity>()
                .AsNoTracking()
                .Where(m => m.TournamentId == tournamentId)
                .ToList();
        }

        public List<TeamMatchEntity> TeamMatches(Guid tournamentId)
        {
            using var ctx = ReadContext();
            return ctx.Set<TeamMatchEntity>()
                .AsNoTracking()
                .Where(m => m.TournamentId == tournamentId)
                .ToList();
        }

        public List<TournamentStageEntity> Stages(Guid tournamentId)
        {
            using var ctx = ReadContext();
            return ctx.Set<TournamentStageEntity>()
                .AsNoTracking()
                .Where(s => s.TournamentId == tournamentId)
                .ToList();
        }

        public List<TournamentGroupEntity> Groups(Guid tournamentId)
        {
            using var ctx = ReadContext();
            var stageIds = ctx.Set<TournamentStageEntity>()
                .AsNoTracking()
                .Where(s => s.TournamentId == tournamentId)
                .Select(s => s.Id)
                .ToList();

            return ctx.Set<TournamentGroupEntity>()
                .AsNoTracking()
                .Where(g => stageIds.Contains(g.TournamentStageId))
                .ToList();
        }

        public List<TournamentParticipantEntity> Participants(Guid tournamentId)
        {
            using var ctx = ReadContext();
            return ctx.Set<TournamentParticipantEntity>()
                .AsNoTracking()
                .Where(p => p.TournamentId == tournamentId)
                .ToList();
        }

        public TournamentEntity Tournament(Guid tournamentId)
        {
            using var ctx = ReadContext();
            return ctx.Set<TournamentEntity>().AsNoTracking().Single(t => t.Id == tournamentId);
        }

        public MatchEntity Match(Guid matchId)
        {
            using var ctx = ReadContext();
            return ctx.Set<MatchEntity>().AsNoTracking().Single(m => m.Id == matchId);
        }

        /// <summary>The seeded UserId of a participant (used to act as that participant in approval tests).</summary>
        public Guid ParticipantUserId(Guid participantId)
        {
            using var ctx = ReadContext();
            return ctx.Set<TournamentParticipantEntity>().AsNoTracking()
                .Where(p => p.Id == participantId)
                .Select(p => p.UserId!.Value)
                .Single();
        }
    }
}
