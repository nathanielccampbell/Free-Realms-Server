using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Evergrove.Packets;

namespace Sanctuary.Game.Tests;

/// <summary>
/// The packets the game client sends, against their bytes. Rows marked "recorded" were captured on the original servers in
/// 2014; the others follow the client's own code. A packet is refused when its numbers are another packet's, when it is
/// cut off, and when bytes are left over.
/// </summary>
[TestClass]
public sealed class ClientPacketsTests
{
    private delegate bool Read(ReadOnlySpan<byte> data, out object? packet);

    private static Read Of<T>() where T : class, IClientPacket<T> => (ReadOnlySpan<byte> data, out object? packet) =>
    {
        var read = T.TryRead(data, out var value);

        packet = value;

        return read;
    };

    private static readonly CharacterName Name = new(1, 2, 3, "Ann", "Lee");

    private const string NameHex = "01000000" + "02000000" + "03000000" + "03000000416E6E" + "030000004C6565";

    private static readonly List<(string Hex, object Packet, Read Read)> Cases =
    [
        // Inventory (42). The first two: recorded.
        ("2A0002000100000002000000", new InventoryEquippedRemove(EquipmentSlotId: 1, JobId: 2), Of<InventoryEquippedRemove>()),
        ("2A000300BE0900000200000001000000", new InventoryEquipByGuid(ItemId: 2494, JobId: 2, EquipmentSlotId: 1), Of<InventoryEquipByGuid>()),
        ("2A0006000300000007000000", new InventoryItemActionBarAssign(ActionBarSlotId: 3, ItemId: 7), Of<InventoryItemActionBarAssign>()),
        ("2A00080064000000050000000200000004000000", new InventoryEquipByItemRecord(ItemDefinitionId: 100, TintId: 5, JobId: 2, EquipmentSlotId: 4), Of<InventoryEquipByItemRecord>()),
        ("2A000A0007000000", new InventoryUseStyleCard(ItemId: 7), Of<InventoryUseStyleCard>()),
        ("2A000B0064000000", new InventoryPreviewStyleCard(ItemDefinitionId: 100), Of<InventoryPreviewStyleCard>()),
        ("2A000C0064000000", new InventoryUseStyleCardByItemRecord(ItemDefinitionId: 100), Of<InventoryUseStyleCardByItemRecord>()),

        // Command (26). InteractRequest, InteractionSelect, SetProfile, FreeInteractionNpc, FriendsPositionRequest,
        // ChatChannelOn and ChatChannelOff: recorded.
        ("1A000400", new CommandEndDialog(), Of<CommandEndDialog>()),
        ("1A00060002000000", new CommandDialogResponse(ButtonIndex: 2), Of<CommandDialogResponse>()),
        ("1A00080022000000000C000000", new CommandInteractRequest(EntityId: 0xC0000000022, Unknown1: 0), Of<CommandInteractRequest>()),
        ("1A000A002200000050140000B70E0000", new CommandInteractionSelect(EntityId: 0x145000000022, InteractionId: 3767), Of<CommandInteractionSelect>()),
        ("1A000B00", new CommandInteractionStartWheel(), Of<CommandInteractionStartWheel>()),
        ("1A000D0023000000", new CommandSetProfile(JobId: 35), Of<CommandSetProfile>()),
        ("1A000E0007000000416E6E204C6565", new CommandAddFriendRequest(Name: "Ann Lee"), Of<CommandAddFriendRequest>()),
        ("1A000F00" + NameHex, new CommandRemoveFriendRequest(Name), Of<CommandRemoveFriendRequest>()),
        ("1A001100050000000000000001000000" + NameHex, new CommandConfirmFriendResponse(EntityId: 5, Response: 1, Name), Of<CommandConfirmFriendResponse>()),
        ("1A00130005000000000000000600000000000000", new CommandSelectPlayer(OwnEntityId: 5, TargetEntityId: 6), Of<CommandSelectPlayer>()),
        ("1A001400", new CommandFreeInteractionNpc(), Of<CommandFreeInteractionNpc>()),
        ("1A001500", new CommandFriendsPositionRequest(), Of<CommandFriendsPositionRequest>()),
        ("1A00170007000000", new CommandQuestAbandon(QuestId: 7), Of<CommandQuestAbandon>()),
        ("1A001E00" + NameHex + "01", new CommandIgnoreRequest(Name, Ignore: true), Of<CommandIgnoreRequest>()),
        ("1A00200009000000576F726C6441726561", new CommandChatChannelOn(ChannelName: "WorldArea"), Of<CommandChatChannelOn>()),
        ("1A0021000A000000576F726C645472616465", new CommandChatChannelOff(ChannelName: "WorldTrade"), Of<CommandChatChannelOff>()),
        ("1A002A00", new CommandClosedMinigameEndScreen(), Of<CommandClosedMinigameEndScreen>()),

        // Mount (168). The first three: recorded.
        ("A8000122000000F0529100000000000000", new MountRequest(EntityId: 0x9152F000000022, SeatId: 0, Unknown1: false, Unknown2: false), Of<MountRequest>()),
        ("A80003", new MountDismountRequest(), Of<MountDismountRequest>()),
        ("A80006FA030000", new MountSpawn(MountId: 1018), Of<MountSpawn>()),
        ("A800086400000001", new MountSpawnByItemDefinitionId(ItemDefinitionId: 100, Unknown1: true), Of<MountSpawnByItemDefinitionId>()),
    ];

    [TestMethod]
    public void ReadsWhatTheClientSends()
    {
        foreach (var (hex, expected, read) in Cases)
        {
            Assert.IsTrue(read(Convert.FromHexString(hex), out var packet), hex);
            Assert.AreEqual(expected, packet);
        }
    }

    [TestMethod]
    public void RefusesOtherNumbersMissingBytesAndExtraBytes()
    {
        foreach (var (hex, _, read) in Cases)
        {
            var wire = Convert.FromHexString(hex);

            for (var length = 0; length < wire.Length; length++)
                Assert.IsFalse(read(wire.AsSpan(0, length), out _), $"{hex}, first {length} bytes");

            Assert.IsFalse(read([.. wire, 0], out _), $"{hex} and one byte more");

            // Both numbers. The mount family's packet number is one byte.
            for (var i = 0; i < (wire[0] == 168 ? 3 : 4); i++)
            {
                var other = (byte[])wire.Clone();

                other[i] ^= 0x40;

                Assert.IsFalse(read(other, out _), $"{hex} with byte {i} changed");
            }
        }
    }
}
