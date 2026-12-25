using System;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Core.IO;
using Sanctuary.Packet;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Tests;

/// <summary>The house invite packets the server sends, against the layouts read from FreeRealms.exe.</summary>
[TestClass]
public sealed class HousingInvitePacketTests
{
    [TestMethod]
    public void SubOpCodes_MatchTheClient()
    {
        // As one list: comparing two constants trips MSTEST0025, which takes it for an assert that can never pass.
        short[] subOpCodes =
        [
            HousingPacketInviteNotification.OpCode,
            HousingPacketDeclineNotification.OpCode
        ];

        CollectionAssert.AreEqual(new short[] { 47, 48 }, subOpCodes);
    }

    [TestMethod]
    public void InviteNotification_PutsTheHouseThirdAndTheInviterFirst()
    {
        var bytes = new HousingPacketInviteNotification
        {
            InviterGuid = 1,
            InviteeGuid = 2,
            HouseGuid = 3,
            OwnerGuid = 4,
            InviterName = new NameData { FirstName = "Nate", LastName = "Dev" },
            InviteeName = new NameData { FirstName = "Ariel" }
        }.Serialize();

        var reader = new PacketReader(bytes);
        Assert.IsTrue(reader.TryRead(out short opCode));
        Assert.AreEqual(BaseHousingPacket.OpCode, opCode);
        Assert.IsTrue(reader.TryRead(out short subOpCode));
        Assert.AreEqual(HousingPacketInviteNotification.OpCode, subOpCode);

        // The client enters the third guid when the invite is accepted.
        for (ulong expected = 1; expected <= 4; expected++)
        {
            Assert.IsTrue(reader.TryRead(out ulong value));
            Assert.AreEqual(expected, value);
        }

        // The prompt names the inviter from the first name.
        var inviter = new NameData();
        Assert.IsTrue(inviter.TryRead(ref reader));
        Assert.AreEqual("Nate Dev", inviter.FullName);

        var invitee = new NameData();
        Assert.IsTrue(invitee.TryRead(ref reader));
        Assert.AreEqual("Ariel", invitee.FullName);

        Assert.IsTrue(reader.TryRead(out ulong _));
        Assert.AreEqual(0, reader.RemainingLength);
    }

    [TestMethod]
    public void DeclineNotification_EndsWithTheDeclinersName()
    {
        var bytes = new HousingPacketDeclineNotification
        {
            PlayerGuid = 5,
            HouseGuid = 6,
            Name = new NameData { FirstName = "Ariel" }
        }.Serialize();

        // Header (4), two guids (16), three name ids (12), then the first name with its length.
        var name = Encoding.UTF8.GetBytes("Ariel");
        Assert.AreEqual(4 + 16 + 12 + 4 + name.Length + 4, bytes.Length);
        Assert.AreEqual(name.Length, BitConverter.ToInt32(bytes, 32));
        Assert.AreEqual("Ariel", Encoding.UTF8.GetString(bytes, 36, name.Length));
    }
}
