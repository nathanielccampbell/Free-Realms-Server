using System;
using System.Linq;
using System.Reflection;

using Microsoft.Extensions.Logging;

using Sanctuary.Core.Logging;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Packet.Common.Extensions;

public static class ServiceCollectionExtensions
{
    public static void ConfigurePacketHandlers(this IServiceProvider serviceProvider)
    {
        // Handlers log what clients send them, so they get loggers that a client can't flood (ClientLogLimitingLoggerFactory).
        var handlerServices = new PacketHandlerServiceProvider(serviceProvider);

        var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();

        foreach (var assembly in loadedAssemblies.Where(x => !string.IsNullOrEmpty(x.FullName) && x.FullName.StartsWith(nameof(Sanctuary))))
        {
            foreach (var assemblyType in assembly.GetTypes())
            {
                if (assemblyType.GetCustomAttribute<PacketHandlerAttribute>() is null)
                    continue;

                assemblyType.GetMethod(PacketHandlerAttribute.ConfigureMethodName)?.Invoke(null, [handlerServices]);
            }
        }
    }
}

/// <summary>
/// The services packet handlers are configured with: the application's, except that the logger factory is a
/// <see cref="ClientLogLimitingLoggerFactory"/> over the application's.
/// </summary>
public sealed class PacketHandlerServiceProvider : IServiceProvider
{
    private readonly IServiceProvider _inner;
    private ClientLogLimitingLoggerFactory? _loggerFactory;

    public PacketHandlerServiceProvider(IServiceProvider inner)
    {
        _inner = inner;
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType != typeof(ILoggerFactory))
            return _inner.GetService(serviceType);

        if (_loggerFactory is null && _inner.GetService(typeof(ILoggerFactory)) is ILoggerFactory loggerFactory)
            _loggerFactory = new ClientLogLimitingLoggerFactory(loggerFactory);

        return _loggerFactory;
    }
}
