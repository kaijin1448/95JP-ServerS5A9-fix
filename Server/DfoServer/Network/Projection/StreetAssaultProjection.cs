using DfoServer.Game.Session;
using DfoServer.Game.Pvp;
using DfoServer.Game.Party;
using DfoServer.Game.Inventory.Services;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class StreetAssaultProjection
{
    internal static bool Return(GameConnectionContext context)
    {
        var session = context.Session;
        if (session.LastStreet is not { } match || session.Selected is not { } character ||
            session.PublicCharacter(character.Id) is not { Phase: SessionPhase.Town } snapshot) return false;
        bool Current() => session.CurrentStreet == null && ReferenceEquals(session.LastStreet,match) &&
            session.Phase == SessionPhase.Town && snapshot.IsCurrent();
        var now = DateTimeOffset.UtcNow;
        var actor = Actor(context,snapshot);
        var player = TownPackets.Player(snapshot.SkillCharacter,session.StreetPlayerStats(snapshot.SkillCharacter),
            snapshot.AdventureLevel,snapshot.Channel,now);
        byte percent = StaminaRecoveryService.Percent(character.Inventory,now);
        var peers = session.StreetAreaPeers?.Invoke(character);
        if (!Current()) return false;
        context.Sender.Post(0,(ushort)NotiPacketType.USERINFO,actor,"street_return_actor",Current);
        context.Sender.Post(0,(ushort)NotiPacketType.USERINFO,player,"street_return_player",Current);
        context.Sender.Post(0,(ushort)NotiPacketType.STAMINA,[percent],"street_return_stamina",Current);
        // QueuePvpReturn 已按 3、23、24 入队，不重复补位置和名单。
        TownProjection.QueuePvpReturn(context,character,Current,peers);
        return true;
    }

    internal static (NotiPacketType Type, byte[] Body)[] Entry(StreetMatch match, bool first,
        byte[] actorA, byte[] playerA, byte[] actorB, byte[] playerB, byte[] endpoints, uint token)
    {
        const NotiPacketType info = NotiPacketType.USERINFO;
        List<(NotiPacketType, byte[])> frames =
        [
            (info, first ? playerA : actorA), (info, first ? actorB : playerA), (info, playerB),
            (NotiPacketType.USER_UDP_IP_PORT, endpoints), (NotiPacketType.UDP_HOST, PartyPackets.Host(match.A.Slot))
        ];
        if (first) frames.Add((NotiPacketType.ANSWER_REQUEST_ASSAULTERS,
            StreetAssaultPackets.Peer(match.B.Peer.Id, match.Mode, token)));
        frames.Add((NotiPacketType.RESPONSE_PEER,
            StreetAssaultPackets.Peer(first ? match.B.Peer.Id : match.A.Peer.Id, match.Mode, token)));
        frames.Add((NotiPacketType.MOVE_ASSAULT_PLACE, StreetAssaultPackets.Move(match)));
        return frames.ToArray();
    }

    internal static PartyEndpointRow Endpoint(GameSession session, PublicCharacterSnapshot snapshot) =>
        new(snapshot.Character.Id, session.PartyEndpoint, session.PeerAccount,
            StaminaRecoveryService.Percent(snapshot.Character.Inventory, DateTimeOffset.UtcNow));

    static byte[] Actor(GameConnectionContext context, PublicCharacterSnapshot actor) =>
        TownPackets.Actor(actor.SkillCharacter, actor.PvpGrade, actor.Channel,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), actor.AdventureName, ActorSceneState.Town, actor.PremiumPcRoom,
            returningAdventurerType: actor.ReturningAdventurerType, marriage: context.MarriageAppearance);

    internal static bool Enter(GameConnectionContext context, ChatProbeConnection a, ChatProbeConnection b,
        PublicCharacterSnapshot sourceA, PublicCharacterSnapshot sourceB, StreetMatch match, uint token,
        byte[] endpoints, Func<bool> current)
    {
        if (a.GuardedProbe is not { } postA || b.GuardedProbe is not { } postB || !current()) return false;
        var now = DateTimeOffset.UtcNow;
        byte[] Player(GameSession session, PublicCharacterSnapshot p) => TownPackets.Player(p.SkillCharacter,
            session.StreetPlayerStats(p.SkillCharacter), p.AdventureLevel, p.Channel, now);
        var actorA = Actor(context, sourceA);
        var actorB = Actor(context, sourceB);
        var playerA = Player(a.Session, sourceA);
        var playerB = Player(b.Session, sourceB);
        var first = Entry(match, true, actorA, playerA, actorB, playerB, endpoints, token);
        var second = Entry(match, false, actorA, playerA, actorB, playerB, endpoints, token);
        // 两端资料全部入队后才投递各自的移动通知。
        foreach (var frame in first[..^1]) if (!postA((ushort)frame.Type, frame.Body, "street_entry", current)) return false;
        foreach (var frame in second[..^1]) if (!postB((ushort)frame.Type, frame.Body, "street_entry", current)) return false;
        return postA((ushort)first[^1].Type, first[^1].Body, "street_move", current) &&
            postB((ushort)second[^1].Type, second[^1].Body, "street_move", current);
    }

    public static bool QueueInvite(GameConnectionContext context, ChatProbeConnection recipient, PublicCharacterSnapshot actor,
        byte mode, uint value, Func<bool> current)
    {
        if (recipient.GuardedProbe is not { } post) return false;
        var body = Actor(context, actor);
        return post((ushort)NotiPacketType.USERINFO, body, "street_actor", current) &&
            post((ushort)NotiPacketType.REQUEST_ASSAULT, StreetAssaultPackets.Peer(actor.Character.Id, mode, value), "street_peer", current);
    }
}
