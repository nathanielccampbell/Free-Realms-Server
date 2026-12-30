using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Sanctuary.Core.Configuration;
using Sanctuary.Database;
using Sanctuary.Game;
using Sanctuary.Game.Housing;
using Sanctuary.Packet.Common.Extensions;
using Sanctuary.Scripting;
using Sanctuary.UdpLibrary.Enumerations;

namespace Sanctuary.Gateway;

public class GatewayService : BackgroundService
{
    private static readonly TimeSpan MinLoginReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxLoginReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger;
    private readonly LoginClient _client;
    private readonly GatewayServer _server;
    private readonly IZoneManager _zoneManager;
    private readonly MainLoop _mainLoop;
    private readonly GatewayServerOptions _options;
    private readonly IServiceProvider _serviceProvider;
    private readonly IResourceManager _resourceManager;
    private readonly IScriptManager _scriptManager;
    private readonly IInteractionManager _interactionManager;
    private readonly IChatCommandManager _chatCommandManager;
    private readonly IHostApplicationLifetime _hostApplicationLifetime;
    private readonly IDbContextFactory<DatabaseContext> _dbContextFactory;

    public GatewayService(
        ILogger<GatewayService> logger,
        LoginClient client,
        GatewayServer server,
        IOptions<GatewayServerOptions> options,
        IZoneManager zoneManager,
        MainLoop mainLoop,
        IServiceProvider serviceProvider,
        IResourceManager resourceManager,
        IScriptManager scriptManager,
        IInteractionManager interactionManager,
        IChatCommandManager ChatCommandManager,
        IDbContextFactory<DatabaseContext> dbContextFactory,
        IHostApplicationLifetime hostApplicationLifetime)
    {
        _logger = logger;
        _client = client;
        _server = server;
        _options = options.Value;
        _zoneManager = zoneManager;
        _mainLoop = mainLoop;
        _serviceProvider = serviceProvider;
        _resourceManager = resourceManager;
        _scriptManager = scriptManager;
        _interactionManager = interactionManager;
        _chatCommandManager = ChatCommandManager;
        _dbContextFactory = dbContextFactory;
        _hostApplicationLifetime = hostApplicationLifetime;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _server.OnStopping();

        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);

        // Ends the main loop, and waits while it saves the players still online. Without this the loop ran on until
        // the UDP manager was disposed, which disconnects everyone without their logout save.
        await base.StopAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken cancellationToken)
    {
        // Check we can connect to the database.
        using var dbContext = _dbContextFactory.CreateDbContext();

        if (!dbContext.Database.CanConnect())
        {
            _logger.LogCritical("Cannot start {server}, failed to connect to database.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Load resources.
        if (!_resourceManager.Load() || !_resourceManager.LoadZoneGeometry())
        {
            _logger.LogCritical("Cannot start {server}, failed to load resources.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Load scripts.
        if (!_scriptManager.Load())
        {
            _logger.LogCritical("Cannot start {server}, failed to load scripts.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Load zones.
        if (!_zoneManager.Load())
        {
            _logger.LogCritical("Cannot start {server}, failed to load zones.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Load interactions.
        if (!_interactionManager.Load())
        {
            _logger.LogCritical("Cannot start {server}, failed to load interactions.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Load commands.
        if (!_chatCommandManager.Load())
        {
            _logger.LogCritical("Cannot start {server}, failed to load commands.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Build the creative housing catalog now rather than when the first player opens the house editor.
        var housingOptions = _serviceProvider.GetRequiredService<IOptions<HousingOptions>>().Value;
        var creativeFixtures = housingOptions.CreativeMode
            ? _serviceProvider.GetRequiredService<HousingCreativeCatalog>().Entries.Count
            : 0;

        _logger.LogInformation(
            "Housing: creative mode {CreativeMode} ({CreativeFixtures} fixtures, list limit {CreativeCatalogLimit}), free lots {FreeLots}.",
            housingOptions.CreativeMode ? "on" : "off",
            creativeFixtures,
            housingOptions.CreativeCatalogLimit,
            housingOptions.FreeLots ? "on" : "off");

        // The ranked-plot competition's settings. A time zone this machine doesn't know would stop every vote, so refuse
        // to start instead.
        var competitionOptions = _serviceProvider.GetRequiredService<IOptions<CompetitionOptions>>().Value;
        var competitionProblems = competitionOptions.Problems();

        if (competitionProblems.Count > 0)
        {
            foreach (var problem in competitionProblems)
                _logger.LogCritical("Cannot start {server}: {problem}", nameof(GatewayServer), problem);

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        var competitionWeek = competitionOptions.WeekContaining(DateTimeOffset.UtcNow);

        _logger.LogInformation(
            "Competition: weeks start {WeekStartDay} {WeekStartTime} {TimeZone} (this week {WeekStart:u} to {WeekEnd:u}); voters need an account {MinAccountAgeDays} days old and {MinPlaytimeMinutes} minutes played; m = {MinimumVotes}.",
            competitionOptions.WeekStartDay,
            competitionOptions.WeekStartTime,
            competitionOptions.TimeZone,
            competitionWeek.Start,
            competitionWeek.End,
            competitionOptions.MinAccountAgeDays,
            competitionOptions.MinPlaytimeMinutes,
            competitionOptions.MinimumVotes);

        // Register services on static packet handlers.
        _serviceProvider.ConfigurePacketHandlers();

        if (!_server.IsSocketBound)
        {
            _logger.LogCritical("Cannot start {server}. Port {port} could not be bound; is another instance still running?", nameof(GatewayServer), _options.Port);

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        // Connect to the Login Server.

        var clientConnection = _client.EstablishConnection(_options.LoginGatewayAddress);

        if (clientConnection is null)
        {
            _logger.LogCritical("Cannot start {client}. Failed to create client connection.", nameof(LoginClient));

            _hostApplicationLifetime.StopApplication();

            return Task.CompletedTask;
        }

        _logger.LogInformation($"{nameof(GatewayServer)} started and is listening on port '{_options.Port}'.");

        _server.OnStarted();

        // Main server loop. It used to end when the Login connection did (a Login restart), leaving a process that
        // looked up but served nobody. Now players stay connected and the Gateway reconnects; new logins wait for it.
        var loginConnected = false;
        var reconnectDelay = MinLoginReconnectDelay;
        var reconnectAt = 0L;
        var fishingTickAt = 0L;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var hadData = false;
                hadData |= _server.GiveTime();
                hadData |= _client.GiveTime();
                hadData |= _mainLoop.RunPosted();

                // Fishing's bite timers, the match-three clocks, and the pet requests and zone moves that wait their
                // turn, here on the packet thread like everything else that touches a player's items or moves them.
                var tickNow = Environment.TickCount64;

                if (tickNow >= fishingTickAt)
                {
                    fishingTickAt = tickNow + GatewayServer.FishingTickMs;
                    _server.TickFishing(tickNow);
                    _server.TickMinigames();
                    _server.TickPetRequests(tickNow);
                    _server.TickZoneTeleports(tickNow);
                }

                if (clientConnection.Status == Status.Connected)
                {
                    if (!loginConnected)
                    {
                        loginConnected = true;
                        reconnectDelay = MinLoginReconnectDelay;

                        // Login keeps its own list of who is online here, to refuse a second login of the same
                        // character. A new connection starts that list empty.
                        var online = _server.OnlineCharacterSessions();

                        foreach (var (id, session) in online)
                            _client.SendCharacterLogin(id, session);

                        if (online.Count > 0)
                            _logger.LogInformation("Told the Login server about {Count} players already online.", online.Count);
                    }
                }
                else if (clientConnection.Status == Status.Disconnected)
                {
                    var now = Environment.TickCount64;

                    if (loginConnected)
                    {
                        loginConnected = false;
                        reconnectAt = now + (long)reconnectDelay.TotalMilliseconds;

                        _logger.LogWarning("Lost the Login server. Players stay connected; reconnecting in {Delay}s.", reconnectDelay.TotalSeconds);
                    }
                    else if (reconnectAt == 0)
                    {
                        reconnectAt = now + (long)reconnectDelay.TotalMilliseconds;
                    }
                    else if (now >= reconnectAt)
                    {
                        reconnectAt = 0;
                        reconnectDelay = TimeSpan.FromTicks(Math.Min(reconnectDelay.Ticks * 2, MaxLoginReconnectDelay.Ticks));

                        clientConnection = _client.EstablishConnection(_options.LoginGatewayAddress) ?? clientConnection;

                        _logger.LogInformation("Reconnecting to the Login server at {Address}.", _options.LoginGatewayAddress);
                    }
                }

                if (!hadData)
                    Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            // the UDP library already drops any one connection that throws, so this is the loop itself failing
            _logger.LogCritical(ex, "The main loop stopped on an unexpected exception. Stopping {server} so it can be restarted.", nameof(GatewayServer));

            _hostApplicationLifetime.StopApplication();
        }
        finally
        {
            // Stopping or crashed: once the UDP manager is disposed, it disconnects everyone without OnTerminated, so
            // their logout save would never run. Their position, title, play time and tracked quest are saved here
            // instead, on the thread that handled their packets, now that none come in.
            _server.SaveOnlinePlayers();
        }

        return Task.CompletedTask;
    }
}