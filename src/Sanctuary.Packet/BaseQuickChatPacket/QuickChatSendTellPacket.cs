using System;

using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class QuickChatSendTellPacket : QuickChatSendChatPacketBase, ISerializablePacket
{
    public new const short OpCode = 2;

    public string? ToName;

    public ulong Unknown;

    public QuickChatSendTellPacket() : base(OpCode)
    {
    }

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        base.Write(writer);

        writer.Write(Unknown);

        writer.Write(ToName);

        return writer.Buffer;
    }
}