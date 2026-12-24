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

        // Guild (129).
        ("81000100040000004F616B7303000000546D7005000000656E5F5553", new GuildCreate(GuildName: "Oaks", TemporaryGuildName: "Tmp", Language: "en_US"), Of<GuildCreate>()),
        ("810003000500000000000000090000000000000007000000416E6E204C6565", new GuildInvite(TargetEntityId: 5, GuildId: 9, TargetEntityName: "Ann Lee"), Of<GuildInvite>()),
        ("8100040005000000000000000900000000000000", new GuildPromote(TargetEntityId: 5, GuildId: 9), Of<GuildPromote>()),
        ("8100050005000000000000000900000000000000", new GuildDemote(TargetEntityId: 5, GuildId: 9), Of<GuildDemote>()),
        ("8100060005000000000000000900000000000000", new GuildRemove(TargetEntityId: 5, GuildId: 9), Of<GuildRemove>()),
        ("810007000900000000000000", new GuildQuit(GuildId: 9), Of<GuildQuit>()),
        ("810008000500000000000000", new GuildInviteAccept(InviterEntityId: 5), Of<GuildInviteAccept>()),
        ("810009000500000000000000", new GuildInviteDecline(InviterEntityId: 5), Of<GuildInviteDecline>()),
        ("81000A000500000000000000", new GuildInviteTimeOut(InviterEntityId: 5), Of<GuildInviteTimeOut>()),
        ("81000D00090000000000000004000000456C6D7305000000656E5F555301", new GuildRenameGuild(GuildId: 9, NewName: "Elms", Language: "en_US", Unknown1: true), Of<GuildRenameGuild>()),
        ("81000E000900000000000000", new GuildNameRequest(GuildId: 9), Of<GuildNameRequest>()),
        ("81001000090000000000000004000000456C6D73", new GuildPaidRenameCheckRequest(GuildId: 9, NewName: "Elms"), Of<GuildPaidRenameCheckRequest>()),

        // Housing (127). PlaceFixtureRequest and LeaveHouse: recorded.
        ("7F0001001A110000FFFFFFFFFFFFFFFF00", new HousingPlaceFixtureRequest(ItemId: 4378, Unknown1: -1, Unknown2: -1, Unknown3: false), Of<HousingPlaceFixtureRequest>()),
        ("7F0003000700000000000000", new HousingPickupFixture(FixtureId: 7), Of<HousingPickupFixture>()),
        ("7F00060001", new HousingSetEditMode(EditMode: true), Of<HousingSetEditMode>()),
        ("7F000A00", new HousingLeaveHouse(), Of<HousingLeaveHouse>()),
        ("7F000B00", new HousingToggleLocked(), Of<HousingToggleLocked>()),
        ("7F000C00", new HousingToggleFloraAllowed(), Of<HousingToggleFloraAllowed>()),
        ("7F000D00", new HousingTogglePetAutospawn(), Of<HousingTogglePetAutospawn>()),
        ("7F000E00050000000000000007000000416E6E204C6565", new HousingRequestPlayerHouses(EntityId: 5, PlayerName: "Ann Lee"), Of<HousingRequestPlayerHouses>()),
        ("7F000F0005000000000000000000000000000000", new HousingInvitePlayer(InvitedEntityId: 5, Unknown1: 0), Of<HousingInvitePlayer>()),
        ("7F0010000300000000000000", new HousingDeclineInvite(HouseId: 3), Of<HousingDeclineInvite>()),
        ("7F001100050000004D616E6F72CC", new HousingRequestName(Name: "Manor", Unknown1: 0xCC), Of<HousingRequestName>()),
        ("7F00130003000000000000000100000000", new HousingEnterRequest(HouseId: 3, Unknown1: 1, Unknown2: 0), Of<HousingEnterRequest>()),
        ("7F003B00640000000500000057616C6C730100000041", new HousingApplyCustomizationToFixtureGroupAndType(ItemDefinitionId: 100, FixtureGroupName: "Walls", CustomizationType: "A"), Of<HousingApplyCustomizationToFixtureGroupAndType>()),
        ("7F003C000500000057616C6C730100000041", new HousingRemoveCustomizationFromFixtureGroupAndType(FixtureGroupName: "Walls", CustomizationType: "A"), Of<HousingRemoveCustomizationFromFixtureGroupAndType>()),

        // Pet (53).
        ("3500040200000001", new PetSummonRecall(PetId: 2, Summon: true), Of<PetSummonRecall>()),
        ("35000603000000526578", new PetRequestName(Name: "Rex"), Of<PetRequestName>()),
        ("35000708000000", new PetPerformTrick(TrickId: 8), Of<PetPerformTrick>()),
        ("35000B010400000006000000", new PetEquip(Unequip: true, EquipmentSlotId: 4, ItemId: 6), Of<PetEquip>()),
        ("35000E020000000100000008000000", new PetTrickFavoriteSet(PetId: 2, TrickSlotId: 1, TrickId: 8), Of<PetTrickFavoriteSet>()),
        ("35001000020000000400000006000000", new PetUtility(Unequip: false, PetId: 2, EquipmentSlotId: 4, ItemId: 6), Of<PetUtility>()),
        ("3500120200000003000000", new PetUtilityGroom(PetId: 2, Unknown1: 3), Of<PetUtilityGroom>()),
        ("3500130200000003000000", new PetUtilityFeed(PetId: 2, Unknown1: 3), Of<PetUtilityFeed>()),
        ("35001801000000", new PetUiMode(Mode: 1), Of<PetUiMode>()),
        ("35001C01", new PetInWater(InWater: true), Of<PetInWater>()),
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

            // Both numbers. The mount and pet families' packet numbers are one byte.
            for (var i = 0; i < (wire[0] is 53 or 168 ? 3 : 4); i++)
            {
                var other = (byte[])wire.Clone();

                other[i] ^= 0x40;

                Assert.IsFalse(read(other, out _), $"{hex} with byte {i} changed");
            }
        }
    }
}
