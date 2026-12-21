using GameHubz.Api.BackgroundTasks;
using GameHubz.Api.Json;
using GameHubz.Api.Middleware;
using GameHubz.Api.Startup;
using GameHubz.Common.Interfaces;
using GameHubz.Data.Context;
using GameHubz.Data.Repository;
using GameHubz.Data.UnitOfWork;
using GameHubz.DataModels.Config;
using GameHubz.DataModels.Config.RabbitMqConfig;
using GameHubz.Localization;
using GameHubz.Logic;
using GameHubz.Logic.Fonts;
using GameHubz.Logic.Interfaces;
using GameHubz.Logic.Mappings;
using GameHubz.Logic.Services;
using GameHubz.Logic.SignalR;
using Microsoft.EntityFrameworkCore;
using NLog.Web;

namespace GameHubz.Api
{
    public class Program
    {
        public static void Main(params string[] args)
        {
            AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
            FontRegistration.RegisterEmbeddedFonts();

            WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

            builder.WebHost.UseNLog();

            builder.Services.AddLogicServices(builder.Configuration);

            ConfigureAutomapper(builder.Services);
            AuthenticationStartup.ConfigureAuthentication(builder, builder.Services);

            ConfigureServices(builder.Services);
            SwaggerStartup.ConfigureSwagger(builder);
            ConfigureDataContext(builder);

            // Add services to the container.
            builder.Services.AddControllers().AddJsonOptions(opts =>
            {
                // Always emit DateTime values with an explicit UTC marker ("Z") so the
                // client knows to parse as UTC and render in the user's local timezone.
                opts.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
                opts.JsonSerializerOptions.Converters.Add(new UtcNullableDateTimeJsonConverter());
            });

            builder.Configuration.AddEnvironmentVariables();

            builder.Services.AddEndpointsApiExplorer();

            builder.Services.AddHttpContextAccessor();

            builder.Services.AddHostedService<SendEmailTask>();

            // Approaching-deadline push reminders (registration closing / round deadline). The
            // hosted task runs the sweep on a fresh scope each tick; the runner does the work.
            builder.Services.AddScoped<DeadlineNotificationRunner>();
            builder.Services.AddHostedService<DeadlineNotificationTask>();

            // Retires match video once its tournament is settled, plus an age backstop for
            // tournaments that are abandoned rather than finished.
            builder.Services.AddHostedService<EvidenceRetentionTask>();

            // Deletes match chat on the same shape of rules. Separate task rather than a second
            // pass inside the evidence one, so either can be switched off without the other.
            builder.Services.AddScoped<MatchChatRetentionRunner>();
            builder.Services.AddHostedService<MatchChatRetentionTask>();

            // Clears notification inbox rows past their retention window (60 days by default).
            builder.Services.AddScoped<NotificationRetentionRunner>();
            builder.Services.AddHostedService<NotificationRetentionTask>();

            builder.Services.AddHttpClient("ExpoPush", client =>
            {
                client.BaseAddress = new Uri("https://exp.host");
                // Bounded like the Discord clients below. At HttpClient's 100 s default one stalled Expo
                // batch held up every batch after it and the inbox counter push that follows them.
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            });

            // Discord webhook announcements. No BaseAddress — each hub stores its own absolute
            // webhook URL. Short timeout: the sends are fire-and-forget, nothing should linger.
            builder.Services.AddHttpClient("DiscordWebhook", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            });

            // ─── Discord bot (phase 2): HTTP-only — REST DMs + slash commands, no gateway ───
            IConfigurationSection discordSettings = builder.Configuration.GetSection("Discord");
            builder.Services.Configure<DiscordConfig>(discordSettings);

            // Bot-authorized client for DM sending and command registration. The Authorization
            // header is only attached when a token is configured — DiscordDmService treats a
            // client without it as "integration off".
            string? discordBotToken = discordSettings["BotToken"];
            builder.Services.AddHttpClient("DiscordBot", client =>
            {
                client.BaseAddress = new Uri("https://discord.com/api/v10/");
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.Add("Accept", "application/json");
                if (!string.IsNullOrWhiteSpace(discordBotToken))
                {
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bot", discordBotToken);
                }
            });

            // Unauthenticated client for the OAuth code exchange (the token endpoint must never
            // see the Bot header; it authenticates via client_id/client_secret form fields).
            builder.Services.AddHttpClient("DiscordOAuth", client =>
            {
                client.BaseAddress = new Uri("https://discord.com/api/v10/");
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            });

            // One-shot idempotent slash-command registration (opt-in via config).
            builder.Services.AddHostedService<DiscordCommandRegistrationTask>();

            // One-shot guild-id backfill for hubs whose webhook URL predates migration 68 (opt-in).
            builder.Services.AddHostedService<DiscordGuildIdBackfillTask>();

            // ─── In-app broadcast to linked Twitch / Kick channels ───
            builder.Services.Configure<StreamingConfig>(builder.Configuration.GetSection("Streaming"));

            // OAuth token endpoints + the channel-owner API calls. Bounded: a broadcast prepare waits on them.
            builder.Services.AddHttpClient("StreamOAuth", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            });

            // Times out silent broadcasts and stops the ones left running after the match.
            builder.Services.AddScoped<StreamBroadcastRunner>();
            builder.Services.AddHostedService<StreamBroadcastTask>();

            // Share a single ConnectionMultiplexer between IDistributedCache (used for GET/SET)
            // and the pattern-based delete path in RedisCacheService (used for invalidating
            // every page of a paginated key family at once).
            var redisConnectionString = builder.Configuration.GetConnectionString("Redis")!;
            var sharedMultiplexer = StackExchange.Redis.ConnectionMultiplexer.Connect(redisConnectionString);
            builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(sharedMultiplexer);

            builder.Services.AddStackExchangeRedisCache(options =>
            {
                options.ConnectionMultiplexerFactory = () => Task.FromResult<StackExchange.Redis.IConnectionMultiplexer>(sharedMultiplexer);
                options.InstanceName = "GameHubz_";
            });

            builder.Services.AddScoped<ICacheService, RedisCacheService>();

            IConfigurationSection rabbitMqSettings = builder.Configuration.GetSection(nameof(RabbitMq));
            builder.Services.Configure<RabbitMq>(rabbitMqSettings);

            IConfigurationSection shareLinksSettings = builder.Configuration.GetSection(nameof(ShareLinksConfig));
            builder.Services.Configure<ShareLinksConfig>(shareLinksSettings);
            builder.Services.AddSignalR().AddJsonProtocol(opts =>
            {
                // Same UTC marker treatment for messages pushed through SignalR hubs
                // (chat, DM, live updates) — otherwise client-side timestamps drift.
                opts.PayloadSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
                opts.PayloadSerializerOptions.Converters.Add(new UtcNullableDateTimeJsonConverter());
            });

            builder.Services.AddCors(options =>
            {
                options.AddPolicy("AllowAll",
                    policy =>
                    {
                        policy.AllowAnyOrigin()
                              .AllowAnyMethod()
                              .AllowAnyHeader()
                              .WithExposedHeaders("X-Results-Version");
                    });
            });

            WebApplication app = builder.Build();

            RabbitMqStartup.ConfigureRabbitMqConsumers(app.Services);

            ConfigurePipeline(app, builder.Configuration);

            app.MapHub<MatchChatHub>("/hubs/chat");
            app.MapHub<DirectChatHub>("/hubs/dm");
            app.MapHub<UserHub>("/hubs/user");

            app.Run();
        }

        private static void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<ILocalizationService, LocalizationService>();
            services.AddTransient<IUserContextReader, UserContextReader>();
            services.AddScoped<IUnitOfWorkFactory, UnitOfWorkFactory>();
            services.AddScoped<IMatchRepository, MatchRepository>();
            services.AddScoped<CloudinaryStorageService>();
            // Everything new goes through the interface; the concrete registration stays for the
            // avatar call sites that still take it directly. Both resolve to the same instance,
            // so swapping the implementation later is a one-line change here.
            services.AddScoped<IStorageService>(sp => sp.GetRequiredService<CloudinaryStorageService>());
            services.AddScoped<EvidenceRetentionService>();
        }

        private static void ConfigureAutomapper(IServiceCollection services)
        {
            services.AddAutoMapper(
                (provider, mapperConfiguration) =>
                {
                    var localizationService = provider.GetRequiredService<ILocalizationService>();
                    var configuration = provider.GetRequiredService<IConfiguration>();
                    MapperRegistrator.Register(mapperConfiguration, localizationService, configuration);
                },
                new[] { typeof(Program).Assembly },
                ServiceLifetime.Singleton);
        }

        private static void ConfigureDataContext(WebApplicationBuilder builder)
        {
            ConfigurationManager configuration = builder.Configuration;
            builder.Services.AddDbContext<ApplicationContext>(
                options => options.UseNpgsql(configuration.GetConnectionString("DatabaseConnection")!),
                ServiceLifetime.Transient,
                ServiceLifetime.Transient);
        }

        private static void ConfigurePipeline(WebApplication app, ConfigurationManager configurationManager)
        {
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseMiddleware<ExceptionHandlingMiddlware>();

            // PRAVILAN REDOSLED ZA CORS
            app.UseRouting();

            // Aktiviramo CORS polisu koju smo gore definisali
            app.UseCors("AllowAll");

            // Swagger publishes every route, body shape and auth scheme in the app — a finished map
            // for anyone probing it — and the UI below is additionally handed the Azure client
            // secret whenever IsAzureLoginEnabled is on, which lands in a client-side config any
            // visitor can read. Development behaves exactly as before; production stays dark unless
            // Swagger:EnableInProduction is explicitly set, so it can be turned back on from config
            // alone if it's ever needed, without a code change.
            bool exposeSwagger = app.Environment.IsDevelopment()
                || configurationManager.GetValue<bool>("Swagger:EnableInProduction");

            if (exposeSwagger)
            {
                app.UseSwagger();
                app.UseSwaggerUI(c =>
                {
                    c.SwaggerEndpoint("/swagger/v1/swagger.json", "GameHubz API");

                    if (configurationManager.GetValue<bool>("IsAzureLoginEnabled"))
                    {
                        var secret = configurationManager.GetValue<string>("AzureAd:ClientSecret");
                        var clientId = configurationManager.GetValue<string>("AzureAd:ClientId");

                        c.OAuthClientId(clientId);
                        c.OAuthClientSecret(secret);
                    }
                });
            }

            // app.UseHttpsRedirection(); // Isključeno za rad preko IP adrese

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapControllers();
        }
    }
}
