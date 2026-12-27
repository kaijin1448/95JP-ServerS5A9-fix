namespace DfoServer.Network.Relay;

// 端口池按用途分区，避免队伍ID与决斗房间ID同为ushort时互相覆盖。
internal enum PartyRelayScope : byte
{
    Party = 1,
    Arena = 2,
    StreetAssault = 3
}

internal readonly record struct PartyRelayGroup(PartyRelayScope Scope, ushort Id, Guid Match = default)
{
    public static PartyRelayGroup Party(ushort id) => new(PartyRelayScope.Party, id);
    public static PartyRelayGroup Arena(ushort id) => new(PartyRelayScope.Arena, id);
    public static PartyRelayGroup StreetAssault(Guid match) => new(PartyRelayScope.StreetAssault, 0, match);

    public override string ToString() => Scope == PartyRelayScope.StreetAssault ? $"street:{Match:N}" : (Scope switch
    {
        PartyRelayScope.Party => "party",
        PartyRelayScope.Arena => "arena",
        _ => "group"
    }) + ":" + Id;
}
