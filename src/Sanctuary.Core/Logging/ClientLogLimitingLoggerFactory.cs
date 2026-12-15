using System;
using System.Collections.Generic;

using Microsoft.Extensions.Logging;

namespace Sanctuary.Core.Logging;

/// <summary>
/// The logger factory packet handlers are given. Its loggers write a line at Information or above only while the
/// connection whose packet is being handled (<see cref="ClientLogScope"/>) has some of its <see cref="ClientLogAllowance"/>
/// left; with no connection in scope (work queued to run later, say), every line is written. The categories in
/// <see cref="Records"/> are never limited.
/// </summary>
public sealed class ClientLogLimitingLoggerFactory : ILoggerFactory
{
    /// <summary>
    /// Categories that are records rather than diagnostics: what players said, and what staff did. A player's chat is
    /// paced by its own allowance, and nothing a client does should take a line out of either.
    /// </summary>
    public static readonly IReadOnlySet<string> Records = new HashSet<string>(StringComparer.Ordinal) { "Chat", "Audit" };

    private readonly ILoggerFactory _inner;

    public ClientLogLimitingLoggerFactory(ILoggerFactory inner)
    {
        _inner = inner;
    }

    public ILogger CreateLogger(string categoryName)
    {
        var logger = _inner.CreateLogger(categoryName);

        return Records.Contains(categoryName) ? logger : new ClientLogLimitingLogger(logger);
    }

    public void AddProvider(ILoggerProvider provider) => _inner.AddProvider(provider);

    /// <summary>The factory belongs to the host; this one only lends it out.</summary>
    public void Dispose()
    {
    }
}

/// <summary>
/// A logger that writes a line only if the connection in <see cref="ClientLogScope"/> has some allowance left. A line
/// logged with <see cref="Record"/> as its event id is always written.
/// </summary>
public sealed class ClientLogLimitingLogger : ILogger
{
    /// <summary>
    /// The event id of a line that is a record, not a diagnostic: coins or stars paid. A player must not be able to use
    /// up his own allowance with junk and have his payouts reduced to a count. Only for lines the server itself paces (a
    /// paid win, a daily spin), never for one a client can repeat at will: "once a game" isn't paced, since a client can
    /// close a game and open the next at once.
    /// </summary>
    public static readonly EventId Record = new(9100, "Record");

    private readonly ILogger _inner;

    public ClientLogLimitingLogger(ILogger inner)
    {
        _inner = inner;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var allowance = ClientLogScope.Current;

        // Debug and Trace aren't written in a release build; a line the logger wouldn't write uses nothing up.
        if (allowance is null || logLevel < LogLevel.Information || eventId.Id == Record.Id || !_inner.IsEnabled(logLevel))
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
            return;
        }

        if (!allowance.TryUse(out var heldBack))
            return;

        // Information, not Warning: the lines held back may be of any level, and a count isn't an error.
        if (heldBack > 0)
        {
            _inner.LogInformation("{count} log lines caused by {connection}'s packets were held back: a connection may cause {burst} at once, then one every {seconds} s.",
                heldBack, ClientLogScope.CurrentOwner, ClientLogAllowance.Burst, ClientLogAllowance.RefillMilliseconds / 1000);
        }

        _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
