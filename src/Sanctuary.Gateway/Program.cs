using System;
using System.Globalization;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NLog.Extensions.Logging;

using Sanctuary.Core.Configuration;
using Sanctuary.Core.Extensions;
using Sanctuary.Database;
using Sanctuary.Game;
using Sanctuary.Game.Housing;
using Sanctuary.Game.Jobs;
using Sanctuary.Game.Minigames;
using Sanctuary.Game.Quests;
using Sanctuary.Game.Trading;
using Sanctuary.Gateway;
using Sanctuary.Scripting;
using Sanctuary.UdpLibrary.Configuration;
using Sanctuary.UdpLibrary.Enumerations;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

var builder = new HostBuilder();

builder.ConfigureHostConfiguration((configurationBuilder) =>
{
    configurationBuilder.AddEnvironmentVariables("DOTNET_");
});

builder.ConfigureAppConfiguration((hostBuilderContext, configurationBuilder) =>
{
    if (hostBuilderContext.HostingEnvironment.IsDevelopment())
        configurationBuilder.AddUserSecrets<Program>();
    else
        configurationBuilder.AddJsonFile("database.json", optional: true);

    configurationBuilder.AddJsonFile("gateway.json", optional: false, reloadOnChange: true);
    configurationBuilder.AddJsonFile("gateway.local.json", optional: true, reloadOnChange: true);

    configurationBuilder.AddEnvironmentVariables();
});

builder.ConfigureServices((hostBuilderContext, serviceCollection) =>
{
    // Options
    serviceCollection.AddOptions<DatabaseOptions>()
        .BindConfiguration(DatabaseOptions.Section)
        .ValidateOnStart();

    serviceCollection.AddOptions<GatewayServerOptions>()
        .BindConfiguration(ServerOptions.Section)
        .ValidateOnStart();

    serviceCollection.AddOptions<HousingOptions>()
        .BindConfiguration(HousingOptions.Section);

    serviceCollection.AddOptions<CompetitionOptions>()
        .BindConfiguration(CompetitionOptions.Section);

    // Database
    serviceCollection.AddDatabase(hostBuilderContext.Configuration);

    // Server Options
    var serverOptions = hostBuilderContext.Configuration.GetSection(ServerOptions.Section).Get<GatewayServerOptions>();

    ArgumentNullException.ThrowIfNull(serverOptions);

    // Limits for the player-facing socket (the "Udp" section; defaults are for a public server)
    var playerUdpOptions = hostBuilderContext.Configuration.GetSection(PlayerUdpOptions.Section).Get<PlayerUdpOptions>() ?? new PlayerUdpOptions();

    // The UDP library drops a connection whose packets throw, so an exception that still reaches the host is a bug
    // in the main loop itself: stop, so a supervisor (systemd) restarts the server, rather than run on without a loop.
    serviceCollection.Configure<HostOptions>(options => options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);

    // LoginGateway UDP Client
    serviceCollection.AddSingleton(serviceProvider =>
    {
        var udpParams = new UdpParams(ManagerRole.ExternalClient)
        {
            KeepAliveDelay = 10000,
            ProtocolName = "LoginGateway",
            // this side opens the connection, so it has nothing to tell a stranger, and its port faces the internet
            ReplyUnreachableConnection = false
        };

        return ActivatorUtilities.CreateInstance<LoginClient>(serviceProvider, udpParams);
    });

    // Gateway UDP Server
    serviceCollection.AddSingleton(serviceProvider =>
    {
        var udpParams = new UdpParams
        {
            CrcBytes = 2,
            NoDataTimeout = 30000,
            MaxConnections = 2000,
            KeepAliveDelay = 29000,
            Port = serverOptions.Port,
            ProtocolName = "CGAPI_527",
            // Upstream OSFR gives each due connection its time in parallel. Evergrove keeps it off for now: it changes
            // the UDP thread's timing under the fault isolation (GiveConnectionTimeGuarded) and the load-test baseline
            // (docs/performance/baseline.md) was measured without it. Turn it on after the load bot (src/Sanctuary.LoadTest)
            // has run against it and the numbers compare.
            ParallelConnectionGiveTime = false
        };

        playerUdpOptions.ApplyTo(udpParams);

        if (serverOptions.UseCompression)
        {
            udpParams.EncryptMethod[0] = EncryptMethod.UserSupplied;
            udpParams.UserSuppliedEncryptExpansionBytes = 1;
        }

        return ActivatorUtilities.CreateInstance<GatewayServer>(serviceProvider, udpParams);
    });

    serviceCollection.AddHostedService<GatewayService>();

    // Managers
    serviceCollection.AddSingleton<IZoneManager, ZoneManager>();
    serviceCollection.AddSingleton<IResourceManager, ResourceManager>();
    serviceCollection.AddSingleton<IScriptManager, ScriptManager>();
    serviceCollection.AddSingleton<IInteractionManager, InteractionManager>();
    serviceCollection.AddSingleton<IChatCommandManager, ChatCommandManager>();
    serviceCollection.AddSingleton<IQuestManager, QuestManager>();
    serviceCollection.AddSingleton<IJobManager, JobManager>();

    // A quest that teaches a job grants it through the job manager, which refreshes trainer badges through the quest
    // manager: the quest manager takes the job manager lazily, so neither has to be built before the other.
    serviceCollection.AddSingleton(serviceProvider => new Lazy<IJobManager>(() => serviceProvider.GetRequiredService<IJobManager>()));

    // The NPC who offers a quest step's game opens it through the Games menu's own code, here in the Gateway. The quest
    // manager takes the launcher as it is, not lazily, so the container builds it with the quest manager as the Gateway
    // starts (its zones and packet handlers take the quest manager): a registration missing here stops the Gateway then,
    // not at a player's click.
    serviceCollection.AddSingleton<IActivityLauncher, ActivityLauncher>();

    serviceCollection.AddSingleton<IHouseManager, HouseManager>();
    serviceCollection.AddSingleton<HouseInvites>();
    serviceCollection.AddSingleton<HousingCreativeCatalog>();
    serviceCollection.AddSingleton<MainLoop>();
    serviceCollection.AddSingleton<TradeOptions>();
    serviceCollection.AddSingleton<ITradeCommitter, TradeCommitter>();
    serviceCollection.AddSingleton<ITradeManager, TradeManager>();
    serviceCollection.AddSingleton<IRewardManager, RewardManager>();
});

builder.ConfigureLogging((hostBuilderContext, loggingBuilder) =>
{
    loggingBuilder.ClearProviders();

#if DEBUG
    loggingBuilder.SetMinimumLevel(LogLevel.Debug);
#endif

    var nlogConfigFile = hostBuilderContext.HostingEnvironment.IsDevelopment()
        ? "NLog.Development.config"
        : "NLog.config";

    loggingBuilder.AddNLog(nlogConfigFile);
});

var host = builder.Build();

#if DEBUG
const bool isDebugBuild = true;
#else
const bool isDebugBuild = false;
#endif

var configuration = host.Services.GetRequiredService<IConfiguration>();
var options = host.Services.GetRequiredService<IOptions<GatewayServerOptions>>().Value;

if (!StartupChecks.Passes(host.Services.GetRequiredService<ILogger<Program>>(), isDebugBuild,
    StartupChecks.CheckBuild(isDebugBuild, configuration),
    StartupChecks.CheckLoginGatewayChallenge(options.LoginGatewayChallenge)))
{
    return 1;
}

// Log files older than 30 days are deleted, at start and then daily (LogRetention).
using var logRetention = LogRetention.Start(configuration, host.Services.GetRequiredService<ILogger<Program>>());

await host.RunAsync();

return 0;
