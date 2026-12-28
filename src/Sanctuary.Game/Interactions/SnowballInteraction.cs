using System;
using System.Linq;
using System.Numerics;

using Evergrove.Packets;

using Sanctuary.Core.Extensions;
using Sanctuary.Game.Entities;
using Sanctuary.Game.Helpers;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;
using Sanctuary.Packet.Common.Targets;

namespace Sanctuary.Game.Interactions;

public class SnowballInteraction : IInteraction
{
    public const int Type = 33;
    private const int ActionBarId = 1;
    private const int ActionBarSlotCount = 8;
    private const int ProjectileUnknown27 = 100;
    private const int AbilityFailedStringId = 3079;
    private const float MillisecondsPerSecond = 1000f;
    // Evergrove: every pickup is shown to everyone near the player, so one within a second of the player's last is
    // ignored. The snowball from that last one lasts its DurationMs (a minute, for every pile), so a person loses
    // nothing; a client sending pickups as fast as it could made each player near it receive two packets for each.
    private const int MinPickupIntervalMs = 1000;
    public static readonly InteractionData Data = new() { Id = IInteraction.UniqueId++, Type = Type };
    public int Id => Data.Id;

    public void OnInteract(Player player, IEntity other)
    {
        if (other is not Npc npc || npc.Ability is null ||
            npc.InteractionList?.Interactions.Any(x => x.Type == Type) != true ||
            !InteractionMenuHelper.CanInteract(npc, player))
            return;

        var definition = npc.Ability;
        if (definition.Slot < 0 || definition.Slot >= ActionBarSlotCount || definition.DurationMs <= 0)
            return;

        if (!TryStartPickup(player, DateTimeOffset.UtcNow))
            return;

        if (player.NpcAbilityEffectId != 0)
            player.RemoveEffect(player.NpcAbilityEffectId);

        player.NpcAbility = definition;
        player.NpcAbilityProfileId = player.ActiveProfileId;
        player.NpcAbilityExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(definition.DurationMs);
        // Evergrove: a pickup keeps the throw cooldown (NpcAbilityNextCastAt). Clearing it let a client alternate pickups
        // and throws to hit a player, with every throw shown to everyone nearby, as fast as it could send packets.
        player.NpcAbilityEffectId = player.AddEffect(new PlayerEffect
        {
            ExpiresAt = player.NpcAbilityExpiresAt,
            BuffIconId = definition.BuffIconId,
            BuffNameId = definition.BuffNameId,
            OnRemoved = () => player.NpcAbilityExpiresAt = DateTimeOffset.MinValue
        });
        player.SendTunneledToVisible(new AbilityPacketStartCasting
        {
            CasterGuid = player.Guid,
            Unused = player.Guid,
            AbilityId = definition.PickupAbilityId
        }, true);
        var abilityPacketLaunchAndLand = new AbilityPacketLaunchAndLand
        {
            Guid = player.Guid,
            Unknown10 = definition.PickupEffectId,
            Unknown15 = EffectTagIdGenerator.Next(),
            TargetLocation = new Vector4(0, 0, 0, 1)
        };
        abilityPacketLaunchAndLand.ActionBar.Slot = -1;
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown5 = 1;
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown8 = new Vector4(0, 0, 0, 1);
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown12 = new Vector4(0, 1, 0, 0);
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown15 = 1;
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown16 = 1;
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown18 = definition.PickupAnimationId;
        abilityPacketLaunchAndLand.ProjectileParameters.Unknown27 = ProjectileUnknown27;
        abilityPacketLaunchAndLand.Targets.Add(Target.CreateTarget(unchecked((long)player.Guid)));
        player.SendTunneledToVisible(abilityPacketLaunchAndLand, true);

        player.SendTunneled(new AbilityPacketAbilityDefinition { Definition = definition.Definition });
        var abilityPacketSetDefinition = new AbilityPacketSetDefinition { ProfileId = player.NpcAbilityProfileId };
        abilityPacketSetDefinition.AbilitySet.Abilities[definition.Slot] = definition.Ability;
        player.SendTunneled(abilityPacketSetDefinition);
    }

    /// <summary>
    /// Whether a pickup at <paramref name="now"/> goes ahead: not if it comes within <see cref="MinPickupIntervalMs"/>
    /// of the player's last one. One that goes ahead starts that wait again.
    /// </summary>
    internal static bool TryStartPickup(Player player, DateTimeOffset now)
    {
        if (now < player.NpcAbilityNextPickupAt)
            return false;

        player.NpcAbilityNextPickupAt = now.AddMilliseconds(MinPickupIntervalMs);
        return true;
    }

    public static void Update(Player player)
    {
        if (player.NpcAbility is null)
            return;
        if (DateTimeOffset.UtcNow < player.NpcAbilityExpiresAt && player.ActiveProfileId == player.NpcAbilityProfileId)
            return;

        var abilityPacketSetDefinition = new AbilityPacketSetDefinition { ProfileId = player.NpcAbilityProfileId };
        player.NpcAbility = null;
        player.RemoveEffect(player.NpcAbilityEffectId);
        player.NpcAbilityEffectId = 0;
        player.SendTunneled(abilityPacketSetDefinition);
        player.SendToolbar();
    }

    public static bool HandleAbility(Player player, AbilityStartRequest abilityStartRequest)
    {
        Update(player);
        var definition = player.NpcAbility;
        if (definition is null || abilityStartRequest.ActionBarId != ActionBarId || abilityStartRequest.ActionBarSlotId != definition.Slot)
            return false;

        var now = DateTimeOffset.UtcNow;
        if (now < player.NpcAbilityNextCastAt)
        {
            player.SendTunneled(new AbilityPacketFailed { StringId = AbilityFailedStringId });
            return true;
        }

        var target = player.FindTarget(abilityStartRequest.TargetEntityId ?? 0, definition.Ability.Range);
        var targetGuid = target?.Guid ?? 0;
        var targetPosition = target?.Position ?? player.Position + new Vector4(player.GetFacingDirection() * definition.Ability.Range, 0);
        var distance = Vector3.DistanceSquared(player.Position.ToVector3(),
            targetPosition.ToVector3());
        if (!float.IsFinite(distance) || (target is not null && distance > definition.Ability.Range * definition.Ability.Range))
        {
            player.SendTunneled(new AbilityPacketFailed { StringId = AbilityFailedStringId });
            return true;
        }

        player.NpcAbilityNextCastAt = now.AddMilliseconds(definition.Definition.Unknown20);
        player.SendTunneledToVisible(new AbilityPacketStartCasting
        {
            CasterGuid = player.Guid,
            Unused = player.Guid,
            AbilityId = definition.Definition.Id
        }, true);
        var abilityPacketLaunchAndLand = new AbilityPacketLaunchAndLand
        {
            Guid = player.Guid,
            Unknown2 = definition.Definition.Unknown19,
            Unknown4 = definition.Definition.Unknown12,
            Unknown6 = definition.Definition.Unknown20,
            Unknown9 = definition.Definition.Unknown13,
            Unknown10 = definition.Definition.CompositeEffect,
            Unknown15 = EffectTagIdGenerator.Next(),
            TargetLocation = targetGuid == 0 ? targetPosition : new Vector4(0, 0, 0, 1),
            ActionBar = new ActionBarData { Id = abilityStartRequest.ActionBarId, Slot = abilityStartRequest.ActionBarSlotId },
            ProjectileParameters = definition.ProjectileParameters
        };
        if (targetGuid == 0)
            abilityPacketLaunchAndLand.Targets.Add(Target.CreateTargetLocation(targetPosition, targetPosition));
        else
            abilityPacketLaunchAndLand.Targets.Add(Target.CreateTarget(unchecked((long)targetGuid)));

        if (targetGuid != 0)
            player.Projectiles.AddProjectile(player, targetGuid, definition.HitAnimationId, definition.RecoveryAnimationId,
                definition.RecoveryDelayMs, definition.HitReportTimeoutMs,
                (int)(MathF.Sqrt(distance) / BitConverter.Int32BitsToSingle(definition.ProjectileParameters.Unknown3) * MillisecondsPerSecond));

        player.SendTunneledToVisible(abilityPacketLaunchAndLand, true);
        return true;
    }
}
