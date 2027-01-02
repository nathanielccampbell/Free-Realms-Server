using System;

using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class CommandPacketSetChatBubbleColor : BaseCommandPacket, ISerializablePacket
{
    public new const short OpCode = 18;

    public int ChatBubbleForegroundColor;
    public int ChatBubbleBackgroundColor;
    public int ChatBubbleSize;

    public ulong Guid;

    public CommandPacketSetChatBubbleColor() : base(OpCode)
    {
    }

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        base.Write(writer);

        writer.Write(ChatBubbleForegroundColor);
        writer.Write(ChatBubbleBackgroundColor);
        writer.Write(ChatBubbleSize);

        writer.Write(Guid);

        return writer.Buffer;
    }
}