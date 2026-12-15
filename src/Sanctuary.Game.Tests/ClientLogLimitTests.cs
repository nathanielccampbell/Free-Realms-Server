using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Core.Logging;
using Sanctuary.Packet.Common.Extensions;

namespace Sanctuary.Game.Tests;

/// <summary>
/// One client must not be able to fill the log: the files take a fixed number of lines a minute for everyone together.
/// Packet handlers get loggers whose lines count against the connection whose packet is being handled
/// (<see cref="ClientLogAllowance"/>, <see cref="ClientLogScope"/>, <see cref="ClientLogLimitingLoggerFactory"/>).
/// </summary>
[TestClass]
public class ClientLogLimitTests
{
    private sealed class Clock
    {
        public long Now;
    }

    private sealed class RecordingFactory : ILoggerFactory
    {
        public readonly List<(string Category, LogLevel Level, string Message)> Lines = [];

        public LogLevel Minimum = LogLevel.Information;

        public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(RecordingFactory factory, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= factory.Minimum;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    factory.Lines.Add((category, logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class Owner
    {
        public override string ToString() => "Connection 7";
    }

    [TestMethod]
    public void AConnectionMayCauseTheBurstThenOneLineEveryInterval()
    {
        var clock = new Clock();
        var allowance = new ClientLogAllowance(() => clock.Now);

        for (var i = 0; i < ClientLogAllowance.Burst; i++)
            Assert.IsTrue(allowance.TryUse(out _), $"line {i} of the burst");

        Assert.IsFalse(allowance.TryUse(out _));
        Assert.IsFalse(allowance.TryUse(out _));
        Assert.AreEqual(2, allowance.HeldBack);

        clock.Now += ClientLogAllowance.RefillMilliseconds - 1;
        Assert.IsFalse(allowance.TryUse(out _));

        clock.Now += 1;
        Assert.IsTrue(allowance.TryUse(out var heldBack));
        Assert.AreEqual(3, heldBack, "the line written says how many were held back before it");
        Assert.AreEqual(0, allowance.HeldBack);
        Assert.IsFalse(allowance.TryUse(out _));
    }

    [TestMethod]
    public void AnIdleConnectionEarnsBackNoMoreThanTheBurst()
    {
        var clock = new Clock();
        var allowance = new ClientLogAllowance(() => clock.Now);

        for (var i = 0; i < ClientLogAllowance.Burst; i++)
            allowance.TryUse(out _);

        clock.Now += 1000L * ClientLogAllowance.RefillMilliseconds;

        var written = 0;

        while (allowance.TryUse(out _))
            written++;

        Assert.AreEqual(ClientLogAllowance.Burst, written);
    }

    [TestMethod]
    public void WithNoConnectionInScopeEveryLineIsWritten()
    {
        var inner = new RecordingFactory();
        var logger = new ClientLogLimitingLoggerFactory(inner).CreateLogger("SomeHandler");

        for (var i = 0; i < 3 * ClientLogAllowance.Burst; i++)
            logger.LogWarning("line {i}", i);

        Assert.AreEqual(3 * ClientLogAllowance.Burst, inner.Lines.Count);
    }

    [TestMethod]
    public void AConnectionsPacketsCauseNoMoreThanItsAllowanceAndTheNextLineSaysHowManyWereHeldBack()
    {
        var clock = new Clock();
        var inner = new RecordingFactory();
        var logger = new ClientLogLimitingLoggerFactory(inner).CreateLogger("SomeHandler");
        var allowance = new ClientLogAllowance(() => clock.Now);

        using (ClientLogScope.Enter(allowance, new Owner()))
        {
            for (var i = 0; i < 256; i++)
                logger.LogWarning("Unknown item definition. {id}", i);
        }

        Assert.AreEqual(ClientLogAllowance.Burst, inner.Lines.Count);

        clock.Now += ClientLogAllowance.RefillMilliseconds;

        using (ClientLogScope.Enter(allowance, new Owner()))
            logger.LogError("Failed to deserialize {packet}.", "SomePacket");

        Assert.AreEqual(ClientLogAllowance.Burst + 2, inner.Lines.Count);

        var heldBackLine = inner.Lines[^2];
        Assert.AreEqual(LogLevel.Information, heldBackLine.Level);
        StringAssert.Contains(heldBackLine.Message, $"{256 - ClientLogAllowance.Burst} log lines caused by Connection 7's packets were held back");
        Assert.AreEqual("Failed to deserialize SomePacket.", inner.Lines[^1].Message);
    }

    [TestMethod]
    public void LinesTheLoggerWouldNotWriteUseNothingUp()
    {
        var inner = new RecordingFactory { Minimum = LogLevel.Warning };
        var logger = new ClientLogLimitingLoggerFactory(inner).CreateLogger("SomeHandler");
        var allowance = new ClientLogAllowance(() => 0);

        using (ClientLogScope.Enter(allowance, new Owner()))
        {
            for (var i = 0; i < 100; i++)
            {
                logger.LogDebug("debug {i}", i);
                logger.LogInformation("information {i}", i);
            }

            logger.LogWarning("the first line written");
        }

        Assert.AreEqual(1, inner.Lines.Count);
        Assert.AreEqual(0, allowance.HeldBack);
    }

    [TestMethod]
    public void ARecordLineIsWrittenWhateverIsLeftAndUsesNothing()
    {
        var inner = new RecordingFactory();
        var logger = new ClientLogLimitingLoggerFactory(inner).CreateLogger("FlashMinigameHandler");
        var allowance = new ClientLogAllowance(() => 0);

        using (ClientLogScope.Enter(allowance, new Owner()))
        {
            for (var i = 0; i < 2 * ClientLogAllowance.Burst; i++)
                logger.LogInformation("junk {i}", i);

            logger.LogInformation(ClientLogLimitingLogger.Record, "Minigame: {player} won and was paid {coins} coins.", 1, 50);
        }

        Assert.AreEqual("Minigame: 1 won and was paid 50 coins.", inner.Lines[^1].Message);
        Assert.AreEqual(ClientLogAllowance.Burst, allowance.HeldBack, "the record was not counted among the held back");
    }

    [TestMethod]
    public void TheHeldBackLineIsInformationNotAnError()
    {
        var inner = new RecordingFactory();
        var logger = new ClientLogLimitingLoggerFactory(inner).CreateLogger("SomeHandler");
        var clock = new Clock();
        var allowance = new ClientLogAllowance(() => clock.Now);

        using (ClientLogScope.Enter(allowance, new Owner()))
        {
            for (var i = 0; i <= ClientLogAllowance.Burst; i++)
                logger.LogError("refused {i}", i);

            clock.Now += ClientLogAllowance.RefillMilliseconds;
            logger.LogError("refused again");
        }

        Assert.AreEqual(LogLevel.Information, inner.Lines[^2].Level);
        StringAssert.Contains(inner.Lines[^2].Message, "1 log lines caused by Connection 7");
    }

    [TestMethod]
    public void LeaveChargesNoConnectionUntilItEnds()
    {
        var inner = new RecordingFactory();
        var logger = new ClientLogLimitingLoggerFactory(inner).CreateLogger("CharacterLoginRequestHandler");
        var allowance = new ClientLogAllowance(() => 0);

        using (ClientLogScope.Enter(allowance, new Owner()))
        {
            using (ClientLogScope.Leave())
            {
                Assert.IsNull(ClientLogScope.Current);

                for (var i = 0; i < 2 * ClientLogAllowance.Burst; i++)
                    logger.LogInformation("someone else's held login {i}", i);
            }

            Assert.AreSame(allowance, ClientLogScope.Current);
        }

        Assert.AreEqual(2 * ClientLogAllowance.Burst, inner.Lines.Count);
        Assert.AreEqual(0, allowance.HeldBack);
    }

    [TestMethod]
    public void ChatAndAuditAreNeverLimited()
    {
        var inner = new RecordingFactory();
        var factory = new ClientLogLimitingLoggerFactory(inner);
        var chat = factory.CreateLogger("Chat");
        var audit = factory.CreateLogger("Audit");
        var allowance = new ClientLogAllowance(() => 0);

        using (ClientLogScope.Enter(allowance, new Owner()))
        {
            for (var i = 0; i < 2 * ClientLogAllowance.Burst; i++)
            {
                chat.LogInformation("Say|{i}", i);
                audit.LogInformation("ban|{i}", i);
            }
        }

        Assert.AreEqual(4 * ClientLogAllowance.Burst, inner.Lines.Count);
        Assert.AreEqual(0, allowance.HeldBack);
    }

    [TestMethod]
    public void TheScopeEndsWithThePacketAndRestoresTheOneAround()
    {
        var outer = new ClientLogAllowance(() => 0);
        var innerAllowance = new ClientLogAllowance(() => 0);

        Assert.IsNull(ClientLogScope.Current);

        using (ClientLogScope.Enter(outer, new Owner()))
        {
            using (ClientLogScope.Enter(innerAllowance, new Owner()))
                Assert.AreSame(innerAllowance, ClientLogScope.Current);

            Assert.AreSame(outer, ClientLogScope.Current);
        }

        Assert.IsNull(ClientLogScope.Current);
        Assert.IsNull(ClientLogScope.CurrentOwner);
    }

    [TestMethod]
    public void HandlersAreGivenTheLimitingFactoryAndEveryOtherServiceAsIs()
    {
        var inner = new RecordingFactory();
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(inner)
            .AddSingleton(new Owner())
            .BuildServiceProvider();

        var handlerServices = new PacketHandlerServiceProvider(services);

        var factory = handlerServices.GetRequiredService<ILoggerFactory>();
        Assert.IsInstanceOfType<ClientLogLimitingLoggerFactory>(factory);
        Assert.AreSame(factory, handlerServices.GetRequiredService<ILoggerFactory>());
        Assert.AreSame(services.GetRequiredService<Owner>(), handlerServices.GetRequiredService<Owner>());
    }

    // The servers' connection classes and handlers aren't unit-tested, so the wiring is read from their source.

    private static string FindSource()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Sanctuary.Gateway", "Handlers"))
                && Directory.Exists(Path.Combine(directory.FullName, "Sanctuary.Login", "Handlers")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("src not found above the test output.");
    }

    [TestMethod]
    [DataRow("Sanctuary.Gateway/GatewayConnection.cs")]
    [DataRow("Sanctuary.Login/LoginConnection.cs")]
    public void PlayerConnectionsHandleEachPacketInsideTheirOwnScope(string file)
    {
        var source = File.ReadAllText(Path.Combine(FindSource(), file)).Replace("\r\n", "\n");

        StringAssert.Contains(source, "private readonly ClientLogAllowance _logAllowance = new();");
        StringAssert.Matches(source, new Regex(@"using \(ClientLogScope\.Enter\(_logAllowance, this\)\)\s*\n\s*OnHandlePacket\(data\.Slice\(0, finalLength\)\);"));
        Assert.AreEqual(1, Regex.Matches(source, @"\bOnHandlePacket\(data\.Slice").Count, "every packet goes through the scope");
    }

    [TestMethod]
    [DataRow("Sanctuary.Gateway/GatewayConnection.cs")]
    [DataRow("Sanctuary.Login/LoginConnection.cs")]
    public void ADisconnectSaysHowManyLinesWereStillHeldBack(string file)
    {
        var source = File.ReadAllText(Path.Combine(FindSource(), file)).Replace("\r\n", "\n");

        StringAssert.Contains(source, "if (_logAllowance.HeldBack is var heldBack and > 0)\n            _logger.LogInformation(\"{connection}'s packets caused {count} more log lines that were held back.\", this, heldBack);");
    }

    [TestMethod]
    [DataRow("Sanctuary.Gateway/Handlers/Minigames/FlashMinigameHandler.cs", "ClientLogLimitingLogger.Record, \"Minigame: {player} won {game}")]
    [DataRow("Sanctuary.Gateway/Handlers/Minigames/DailyWheelHandler.cs", "ClientLogLimitingLogger.Record, \"Player {player} spun the daily wheel")]
    [DataRow("Sanctuary.Gateway/Handlers/Minigames/MimicHandler.cs", "MinigameLog.ForMimicResult(result), \"Minigame: {player} {result} {recipe} with {score}")]
    public void PayoutLinesAreRecords(string file, string line)
    {
        StringAssert.Contains(File.ReadAllText(Path.Combine(FindSource(), file)), line);
    }

    [TestMethod]
    [DataRow("Sanctuary.Gateway/Handlers/Minigames/FlashMinigameHandler.cs", "_logger.LogInformation(\"Minigame: {player} {result} {game} on level")]
    [DataRow("Sanctuary.Gateway/Handlers/Minigames/FlashMinigameHandler.cs", "_logger.LogWarning(\"Minigame: {player} won {game} in {seconds:0.0} s, under")]
    [DataRow("Sanctuary.Gateway/Handlers/Minigames/MimicHandler.cs", "_logger.LogWarning(\"Minigame: {player} reported a win of {recipe}")]
    public void LinesAClientCanRepeatByOpeningGamesStayLimited(string file, string line)
    {
        // A client can close a game and open the next at once, so a line every game writes is not a record.
        StringAssert.Contains(File.ReadAllText(Path.Combine(FindSource(), file)), line);
    }

    [TestMethod]
    public void AClientsCharacterLoginDoesNotPayForOtherPlayersHeldLogins()
    {
        var source = File.ReadAllText(Path.Combine(FindSource(), "Sanctuary.Login", "Handlers", "CharacterLoginRequestHandler.cs")).Replace("\r\n", "\n");

        StringAssert.Contains(source, "using (ClientLogScope.Leave())\n                ProcessPendingLogins();");
    }

    [TestMethod]
    public void ConfigurePacketHandlersGivesHandlersTheLimitingServices()
    {
        var source = File.ReadAllText(Path.Combine(FindSource(), "Sanctuary.Packet.Common", "Extensions", "ServiceCollectionExtensions.cs"));

        StringAssert.Contains(source, "var handlerServices = new PacketHandlerServiceProvider(serviceProvider);");
        StringAssert.Contains(source, "Invoke(null, [handlerServices])");
    }

    [TestMethod]
    public void EveryHandlerLoggerComesFromTheFactoryItIsGiven()
    {
        // A handler that took a typed ILogger<T>, or a factory from anywhere else, would log around the limit.
        var source = FindSource();
        var files = new[] { "Sanctuary.Gateway", "Sanctuary.Login" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(source, project, "Handlers"), "*.cs", SearchOption.AllDirectories))
            .ToList();

        Assert.IsTrue(files.Count > 100, "the handlers were found");

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);

            Assert.IsFalse(Regex.IsMatch(text, @"ILogger<\w+>"), $"{Path.GetFileName(file)} takes a typed logger");

            if (text.Contains("CreateLogger(", StringComparison.Ordinal))
                StringAssert.Contains(text, "GetRequiredService<ILoggerFactory>()", Path.GetFileName(file));
        }
    }
}
