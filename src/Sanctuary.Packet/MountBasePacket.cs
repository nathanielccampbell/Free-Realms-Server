using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class MountBasePacket
{
    public const short OpCode = 168;

    private byte SubOpCode;

    public MountBasePacket(byte subOpCode)
    {
        SubOpCode = subOpCode;
    }

    public virtual void Write(PacketWriter writer)
    {
        writer.Write(OpCode);
        writer.Write(SubOpCode);
    }
}