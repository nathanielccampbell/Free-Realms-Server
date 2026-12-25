using Evergrove.Packets;

using Sanctuary.Packet.Common;

namespace Sanctuary.Gateway.Helpers;

public static class CharacterNameExtensions
{
    /// <summary>The name a client packet carries, as the type the server's own packets still use.</summary>
    public static NameData ToNameData(this CharacterName name) => new()
    {
        FirstNameId = name.FirstNamePartId,
        LastNamePrefixId = name.LastNameFrontPartId,
        LastNameSuffixId = name.LastNameBackPartId,
        FirstName = name.FirstName,
        LastName = name.LastName
    };
}
