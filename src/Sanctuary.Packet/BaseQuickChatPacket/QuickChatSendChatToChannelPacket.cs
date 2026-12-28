using System;

using Sanctuary.Core.IO;
using Sanctuary.Packet.Common.Chat;

namespace Sanctuary.Packet;

public class QuickChatSendChatToChannelPacket : QuickChatSendChatPacketBase, ISerializablePacket
{
    public new const short OpCode = 3;

    public ChatChannel Channel;

    public int AreaNameId;

    public ulong GuildGuid;

    public QuickChatSendChatToChannelPacket() : base(OpCode)
    {
    }

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        base.Write(writer);

        writer.Write(Channel);

        writer.Write(AreaNameId);

        writer.Write(GuildGuid);

        return writer.Buffer;
    }
}