using System;
using System.Linq;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Evergrove.Packets;

using Sanctuary.Database;
using Sanctuary.Game;
using Sanctuary.Game.Entities;
using Sanctuary.Game.Interactions;
using Sanctuary.Gateway.Helpers.Abilities;
using Sanctuary.Packet;
using Sanctuary.Packet.Common.Attributes;

namespace Sanctuary.Gateway.Handlers;

[PacketHandler]
public static class AbilityPacketClientRequestStartAbilityHandler
{
    private static ILogger _logger = null!;
    private static IResourceManager _resourceManager = null!;

    // Tried in order; first match handles it. The default matches anything, so it goes last.
    private static ConsumableAbility[] _consumableAbilities = [];

    public static void ConfigureServices(IServiceProvider serviceProvider)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();

        _logger = loggerFactory.CreateLogger(nameof(AbilityPacketClientRequestStartAbilityHandler));
        _resourceManager = serviceProvider.GetRequiredService<IResourceManager>();

        var abilityServices = new AbilityServices(
            _logger,
            _resourceManager,
            serviceProvider.GetRequiredService<IDbContextFactory<DatabaseContext>>(),
            serviceProvider.GetRequiredService<IRewardManager>());

        _consumableAbilities =
        [
            new BoomboxAbility(abilityServices),
            new CakeAbility(abilityServices),
            new SillyStringAbility(abilityServices),
            new TransformFoodAbility(abilityServices),
            new FoodEffectAbility(abilityServices),
            new FishingLureAbility(abilityServices),
            new DefaultConsumableAbility(abilityServices),
        ];
    }

    public static bool HandlePacket(GatewayConnection connection, ReadOnlySpan<byte> data)
    {
        if (!AbilityStartRequest.TryRead(data, out var abilityStartRequest))
        {
            _logger.LogError("Failed to deserialize {packet}.", nameof(AbilityStartRequest));
            return false;
        }

        _logger.LogTrace("Received ability request. Player: {guid}, action bar: {id}, slot: {slot}, target: {target}.",
            connection.Player.Guid, abilityStartRequest.ActionBarId, abilityStartRequest.ActionBarSlotId, abilityStartRequest.TargetEntityId);

        if (SnowballInteraction.HandleAbility(connection.Player, abilityStartRequest))
            return true;

        if (abilityStartRequest.ActionBarId == ConsumableAbility.ActionBarId)
            return HandleItemAbility(connection.Player, abilityStartRequest);

        return ConsumableAbility.SendFailure(connection.Player);
    }

    private static bool HandleItemAbility(Player player, AbilityStartRequest abilityStartRequest)
    {
        player.ActionBars.TryGetValue(ConsumableAbility.ActionBarId, out var actionBar);

        if (actionBar is null || !actionBar.Slots.TryGetValue(abilityStartRequest.ActionBarSlotId, out var slot) || slot.IsEmpty)
            return ConsumableAbility.SendFailure(player);

        if (!player.ActionBarItemGuids.TryGetValue(ConsumableAbility.ActionBarId, out var slotItemGuids) ||
            !slotItemGuids.TryGetValue(abilityStartRequest.ActionBarSlotId, out var itemGuid))
            return ConsumableAbility.SendFailure(player);

        var clientItem = player.Items.FirstOrDefault(x => x.Id == itemGuid);

        if (clientItem is null)
            return ConsumableAbility.SendFailure(player);

        if (!_resourceManager.ClientItemDefinitions.TryGetValue(clientItem.Definition, out var itemDefinition) ||
            itemDefinition.ActivatableAbilityId == 0)
            return ConsumableAbility.SendFailure(player);

        foreach (var ability in _consumableAbilities)
        {
            if (ability.Matches(itemDefinition))
                return ability.HandleAbility(player, abilityStartRequest, abilityStartRequest.ActionBarSlotId, clientItem, itemDefinition);
        }

        return ConsumableAbility.SendFailure(player);
    }
}
