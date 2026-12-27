using DfoServer.Game.Accounts;
using DfoServer.Game.Pvp;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Network.Relay;
using DfoServer.Game.Party;
using DfoServer.Game.Inventory.Services;

namespace DfoServer.Network.Handlers;

internal sealed class StreetAssaultHandler(OnlineSessionDirectory online)
{
    readonly StreetAssaultService service = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, StreetAssaultBattle> battles = new();

    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.REQUEST_ASSAULT_PRICE, PriceAsync, nameof(StreetAssaultHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.EVADE_ASSAULT, ExitAsync, nameof(StreetAssaultHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.DIE_ASSAULT_PLAYER, DeathAsync, nameof(StreetAssaultHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.COMPLETE_LOAD_ASSAULT, ReportAsync, nameof(StreetAssaultHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.CONNECT_P2P_ASSAULT, ReportAsync, nameof(StreetAssaultHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.CHANGE_HP, ReportAsync, nameof(StreetAssaultHandler), UserStateRequirement.WorldReady);
        commands.Register(CmdPacketType.LOAD_COMPLETE_AFTER_ASSAULT, ReturnAsync, nameof(StreetAssaultHandler));
    }

    Task<CommandResult> ReturnAsync(GameConnectionContext context, Packet request)
    {
        var session = context.Session;
        context.Owner.Execute(() =>
        {
            var result = session.Selected is { } selected && service.Current(selected.Id) != null
                ? StreetReturnResult.Reject : session.StreetReturn(context.Id, request.Body.Length);
            if (result == StreetReturnResult.Rebuild && !StreetAssaultProjection.Return(context))
                result = StreetReturnResult.Reject;
            context.Sender.Post(1, (ushort)CmdPacketType.LOAD_COMPLETE_AFTER_ASSAULT,
                result == StreetReturnResult.Reject ? [0,19,0] : [1], "street_return_ack");
            return true;
        });
        return Task.FromResult(CommandResult.Handled);
    }

    Task<CommandResult> ReportAsync(GameConnectionContext context, Packet request)
    {
        var session = context.Session;
        if (session.CurrentStreet is { } link && link.Member.Peer is { } peer && peer.Connection == context.Id &&
            peer.Epoch == session.SelectionEpoch && peer.Id == session.Selected?.Id && session.CurrentPvpArena == null &&
            link.Current() && battles.TryGetValue(link.Match.Id, out var battle) && !battle.Report(link.Member, request))
            service.Release(link.Match);
        return Task.FromResult(CommandResult.Handled);
    }

    Task<CommandResult> DeathAsync(GameConnectionContext context, Packet request)
    {
        var session = context.Session;
        if (StreetAssaultRequests.TryDeath(request.Body, out byte killer) && session.CurrentStreet is { } link &&
            link.Member.Peer is { } peer && peer.Connection == context.Id && peer.Epoch == session.SelectionEpoch &&
            peer.Id == session.Selected?.Id && session.CurrentPvpArena == null &&
            battles.TryGetValue(link.Match.Id, out var battle) &&
            battle.ReportDeath(link.Member, killer, DateTimeOffset.UtcNow, defeat => session.CommitStreetDefeat(link, defeat)))
            service.Release(link.Match);
        return Task.FromResult(CommandResult.Handled);
    }

    Task<CommandResult> ExitAsync(GameConnectionContext context, Packet request)
    {
        if (context.Session.CurrentStreet is { } link && link.Member.Peer is { } peer && peer.Connection == context.Id &&
            peer.Epoch == context.Session.SelectionEpoch && peer.Id == context.Session.Selected?.Id &&
            battles.TryGetValue(link.Match.Id, out var battle) && battle.Evade()) service.Release(link.Match);
        return Task.FromResult(CommandResult.Handled);
    }

    static async Task<CommandResult> PriceAsync(GameConnectionContext context, Packet request)
    {
        await context.Reply(CmdPacketType.REQUEST_ASSAULT_PRICE, StreetAssaultPackets.Price(), "street_price");
        return CommandResult.Handled;
    }

    public async Task<CommandResult> PeerAsync(GameConnectionContext context, Packet request, bool response)
    {
        var (target, mode, value) = StreetAssaultRequests.Parse(request.Body, response);
        bool ok = TryPeer(context, target, mode, value, response);
        byte[] reply = response
            ? ok ? PartyPackets.Response(target, mode) : PartyPackets.Failure(3, mode)
            : ok ? [1] : StreetAssaultPackets.RequestFailure(3, mode);
        await context.Reply(response ? CmdPacketType.RESPONSE_PEER : CmdPacketType.REQUEST_PEER, reply, "street_peer_ack");
        return CommandResult.Handled;
    }

    static StreetPeer Capture(GameSession session, int connection, PublicCharacterSnapshot snapshot, bool blocked) =>
        new(snapshot.Character.Id, connection, session.SelectionEpoch, snapshot.Channel, snapshot.Character.Position,
            !blocked && session.CanChangeTownParty && session.CurrentPvpArena == null && session.CurrentStreet == null &&
            snapshot.Phase == SessionPhase.Town);

    bool TryPeer(GameConnectionContext context, ushort target, byte mode, uint value, bool response)
    {
        var other = online.FindConnectionByCharacterId(target);
        if (other?.GuardedProbe == null || context.Session.CaptureSocialActor() is not { } sender ||
            other.Session.CaptureSocialActor() is not { } receiver || receiver.Character.Id != target ||
            sender.Owner.Account == receiver.Owner.Account) return false;
        bool Current() => sender.IsCurrent() && receiver.IsCurrent();
        StreetInvite? invite = null;
        StreetAnswer? answer = null;
        PublicCharacterSnapshot? actor = null;
        PublicCharacterSnapshot? partner = null;
        try
        {
            bool valid = AccountOwners.Lease.ExecuteTogether(sender.Owner, receiver.Owner, () =>
            {
                if (!Current() || context.Session.PublicCharacter(sender.Character.Id) is not { } source ||
                    other.Session.PublicCharacter(target) is not { } destination) return false;
                actor = source;
                partner = destination;
                var self = Capture(context.Session, context.Id, source, context.BlocksTownActions);
                var peer = Capture(other.Session, other.ConnectionId, destination, other.ExpertJob?.BlocksActions() == true);
                if (response)
                {
                    answer = service.Respond(peer, self, mode, value);
                    if (answer == null) return false;
                    context.Session.CancelStreetInvite = other.Session.CancelStreetInvite = null;
                    return true;
                }
                invite = service.Request(self, peer, mode, value, context.Stop, () =>
                    context.Sender.TryPost(1, (ushort)CmdPacketType.REQUEST_PEER, StreetAssaultPackets.RequestFailure(133, mode),
                        "street_peer_refused", () => sender.IsCurrent() && context.Session.Phase == SessionPhase.Town));
                if (invite == null) return false;
                var captured = invite;
                context.Session.CancelStreetInvite = other.Session.CancelStreetInvite = () => service.Cancel(captured);
                return true;
            });
            if (!valid) return false;
        }
        catch (InvalidOperationException) when (!Current()) { return false; }

        bool queued = false;
        try
        {
            // NOTI 444 在 03B38377 打开 0x1E0 等待窗，拒绝时不能再发。
            if (answer is { Match: null }) return answer.Invite.NotifyRefused?.Invoke() == true;
            queued = answer?.Match is { } game
                ? Enter(context, other, partner!, actor!, game, answer.Invite, Current)
                : StreetAssaultProjection.QueueInvite(context, other, actor!, mode, value, Current);
            return queued;
        }
        finally
        {
            if (!queued && invite != null) service.Cancel(invite);
            if (!queued && answer?.Match is { } match) service.Release(match);
        }
    }

    bool Enter(GameConnectionContext context, ChatProbeConnection a, PublicCharacterSnapshot sourceA,
        PublicCharacterSnapshot sourceB, StreetMatch match, StreetInvite invite, Func<bool> selectionsCurrent)
    {
        var b = online.FindConnectionByCharacterId(match.B.Peer.Id);
        if (b == null || b.ConnectionId != context.Id || !ReferenceEquals(b.Session, context.Session) ||
            a.GuardedProbe is not { } postA || b.GuardedProbe is not { } postB) return false;
        bool Current() => match.Stage != StreetStage.Finished && selectionsCurrent() && service.Current(match.A.Peer.Id)?.Id == match.Id &&
            !invite.OriginStop.IsCancellationRequested && !context.Stop.IsCancellationRequested;
        PartyEndpointRow[] rows = [StreetAssaultProjection.Endpoint(a.Session, sourceA),
            StreetAssaultProjection.Endpoint(b.Session, sourceB)];
        if (!Current() || rows.Any(r => r.Endpoint is not { Port: > 0 })) return false;
        var route = new StreetAssaultRoute(match, Current);
        var relay = context.PartyRelay;
        if (relay != null && !relay.BindStreet(route, rows, context.LocalAddress)) return false;
        GameSession Session(StreetMember member) => member.Slot == 0 ? a.Session : b.Session;
        bool CanClose(StreetMember member) => !(member.Slot == 0 ? invite.OriginStop : context.Stop).IsCancellationRequested &&
            Session(member).CanReceiveStreetClose(match, member.Peer);
        byte? Stamina(StreetMember member) => Session(member).Selected is { } character && character.Id == member.Peer.Id
            ? StaminaRecoveryService.Percent(character.Inventory, DateTimeOffset.UtcNow) : null;
        var endpoints = PartyPackets.Endpoints(rows);
        var battle = new StreetAssaultBattle(match, endpoints, Current, postA, postB, Stamina, CanClose);
        void Exit()
        {
            if (!battles.ContainsKey(match.Id) || battle.Evade() ||
                match.PendingDefeat is { } loss && !CanClose(loss.Loser) &&
                battle.DetachPending(loss.Loser))
                service.Release(match);
        }
        var first = new StreetLink(match, match.A, rows[0].Account, Current, Exit);
        var second = new StreetLink(match, match.B, rows[1].Account, Current, Exit);
        var origin = invite.OriginStop.Register(Exit);
        var responder = context.Stop.Register(Exit);
        // 同一 TCP 连接小退选角不会触发 Stop；守卫立即失效，定时清理残留占用。
        var watch = new Timer(_ => { if (!selectionsCurrent() || match.Stage == StreetStage.Finished) Exit(); }, null, 1000, 1000);
        void Cleanup()
        {
            battles.TryRemove(match.Id, out _);
            watch.Dispose();
            origin.Unregister();
            responder.Unregister();
            // 先归还端口，再撤销两端的准入门禁，避免单端口池连战抢在旧场释放前。
            relay?.Release(route.Group, [match.A.Peer.Id, match.B.Peer.Id]);
            a.Session.UnbindStreet(first);
            b.Session.UnbindStreet(second);
        }
        lock (battle.Gate)
        {
            if (!a.Session.BindStreet(first) || !b.Session.BindStreet(second) || !battles.TryAdd(match.Id, battle) ||
                !service.Attach(match, Cleanup))
            {
                Cleanup();
                return false;
            }
            return StreetAssaultProjection.Enter(context, a, b, sourceA, sourceB, match, invite.Token, endpoints, Current);
        }
    }
}
