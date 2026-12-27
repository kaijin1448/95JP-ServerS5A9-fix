using DfoServer.Game.Pvp;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Characters;
using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.GameWorld.Characters;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;
using DfoServer.Network.Parsers;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Relay;
using DfoServer.Network;
using DfoServer.Game.Party;
using DfoServer.Infrastructure;
using System.Net;
using System.Net.Sockets;

namespace DfoServer;

internal static class StreetAssaultTests
{
    public static void RunCore()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("StreetAssault: " + name);
        }
        var s = new StreetAssaultService();
        var a = new StreetPeer(10, 1, 1, new(1, 2), new(3, 4, 50, 60), true);
        var b = a with { Id = 20, Connection = 2 };
        var c = a with { Id = 30, Connection = 3 };
        foreach (var bad in new[] { a, b with { Id = 0 }, b with { Available = false },
            b with { Channel = new(1, 3) }, b with { Position = new(2, 4, 0, 0) },
            b with { Position = new(3, 5, 0, 0) } })
            Check(s.Request(a, bad, 13, 42) is null, "invalid peer " + bad);
        // 实机邀请的令牌恒为 0，客户端接受回 1、拒绝回 0；令牌非 0 只作回显校验。
        Check(s.Request(a, b, 13, 0) != null, "invite");
        Check(s.Request(a, b, 13, 42) == null && s.Request(b, c, 4, 1) == null &&
            s.Request(c, a, 4, 1) == null, "conflict");
        Check(s.Respond(a, b, 13, 0) is { Match: null } && s.Current(a.Id) == null, "refuse");
        foreach (var bad in new[] { b with { Available = false }, b with { Position = new(3, 5, 1, 2) } })
        {
            var retry = s.Request(a, b, 4, 42);
            Check(retry != null, "retry");
            Check(s.Respond(a, bad, 4, 42) == null, "recheck");
            s.Cancel(retry!); // 被拒的回应不消耗邀请，测试逐项清掉避免影响下一轮。
        }
        Check(s.Request(a, b, 13, 42) != null, "final invite");
        Check(s.Respond(b, a, 13, 42) == null && s.Respond(a, b, 4, 42) == null, "wrong answer");
        b = b with { Position = new(3, 4, 234, 567) };
        var match = s.Respond(a, b, 13, 42)?.Match;
        Check(match is { Mode: 13, A: { Slot: 0, Team: 1 }, B: { Slot: 1, Team: 2 } } &&
            match.Position == b.Position && match.A.Peer == a && match.B.Peer == b &&
            s.Current(b.Id) == match, "placement");
        Check(s.Request(c, b, 4, 1) == null && s.Request(a, c, 4, 1) == null, "occupied");
        var game = match!;
        var move = StreetAssaultPackets.Move(game);
        Check(move.Length == 21 && move[6] == 4 && game.Mode == 13 &&
            move.AsSpan(0, 4).SequenceEqual(new byte[] {0, 0, 0, 0}) && move[4] == 3 && move[5] == 4 &&
            move.AsSpan(7, 4).SequenceEqual(new byte[] {234, 0, 55, 2}) && move[11] == 2 &&
            move.AsSpan(12, 8).SequenceEqual(new byte[] {0, 1, 10, 0, 1, 2, 20, 0}) && move[20] == 0 &&
            StreetAssaultPackets.Move(game with { Mode = 4 }).SequenceEqual(move), "move");
        Check(StreetAssaultPackets.RequestFailure(3, 4) is [0, 3, 0, 4, 0, 0, 0, 0], "street request failure width");
        foreach (bool first in new[] { true, false })
        {
            var packets = StreetAssaultProjection.Entry(game, first, [10], [11], [20], [21], [22], 42);
            int[] expected = first ? [2,2,2,11,26,444,8,128] : [2,2,2,11,26,8,128];
            Check(packets.Select(p => (int)p.Type).SequenceEqual(expected) &&
                !packets.Any(p => (int)p.Type is 23 or 24 or 27 or 28 or 29), "entry order");
            Check(packets.Take(3).Select(p => (int)p.Body[0]).SequenceEqual(first ? new[] {11,20,21} : [10,11,21]) &&
                packets[^2].Body[2] == 13 && (!first || packets[^3].Body[2] == 13), "identity and mode");
        }
        var group = PartyRelayGroup.StreetAssault(game.Id);
        byte[] merged = [1,1,0,0,0,1,0,0,0,7, 0,0,1,0,0,0,0,0];
        var route = new StreetAssaultRoute(game, () => s.Current(a.Id) == game);
        Check(route.Allows(group, a, b, merged) && !route.Allows(group, b, a, merged) &&
            !route.Allows(group, a with { Epoch = 2 }, b, merged) && !route.Allows(group, a, c, merged) &&
            !route.Allows(PartyRelayGroup.StreetAssault(Guid.NewGuid()), a, b, merged) &&
            !route.Allows(PartyRelayGroup.Arena(10), a, b, merged) && !route.Allows(group, a, b, merged[..^1]), "route");
        merged[11] = 1;
        Check(!route.Allows(group, a, b, merged), "mixed slots");
        merged[11] = 0;
        bool Active() => s.Current(a.Id) == game;
        var from = new StreetLink(game, game.A, 101, Active);
        var to = new StreetLink(game, game.B, 202, Active);
        byte[] probe = PartyRelayTests.CheckConnect(0, a.Id, 3);
        var packet = NativeFrame.Parse(NativeFrame.Build(101, 202, [..probe, ..merged]));
        Check(!StreetAssaultRoute.PrepareNative(packet with { Kind = 2 }, from, to) &&
            !StreetAssaultRoute.PrepareNative(packet with { Route = 303 }, from, to) &&
            !StreetAssaultRoute.PrepareNative(packet with { Association = 404 }, from, to) &&
            !StreetAssaultRoute.PrepareNative(packet, from, to with { Match = game with { Id = Guid.NewGuid() } }) &&
            !StreetAssaultRoute.PrepareNative(packet, from, to with { Member = game.A }) &&
            !StreetAssaultRoute.PrepareNative(packet with { Body = [..probe, 0,1,0,0,0,0,0,0] }, from, to) &&
            !StreetAssaultRoute.PrepareNative(packet with { Body = PartyRelayTests.CheckConnect(0, b.Id, 3) }, from, to),
            "native identity");
        Check(StreetAssaultRoute.PrepareNative(packet, from, to) && packet.Body.SequenceEqual(
            PartyRelayTests.CheckConnect(0, a.Id, 0).Concat(merged)), "native merged handshake");
        Check(StreetAssaultRoute.PrepareNative(new(202,101,[0,1,0,0,0,0,0,0],21), to, from), "native reverse ACK");
        Loopback(route, merged);
        Loading(false);
        Loading(true);
        Death(game);
        CommitDeath();
        void Loading(bool reverse)
        {
            var battle = game with { Id = Guid.NewGuid() };
            var left = new List<(ushort Type, byte[] Body)>();
            var right = new List<(ushort Type, byte[] Body)>();
            bool live = true;
            var flow = new StreetAssaultBattle(battle, [11,42], () => live,
                (type, body, _, _) => { left.Add((type,body)); return true; },
                (type, body, _, _) => { right.Add((type,body)); return true; });
            var first = reverse ? battle.B : battle.A;
            var last = reverse ? battle.A : battle.B;
            void Report(StreetMember member, ushort type, params byte[] body) => flow.Report(member, new Packet(1,type,body));
            Report(first,146);
            Report(first,146,1);
            Report(first,145,0);
            Report(first,149,50,0,0,0);
            Report(first with { Peer = c },145);
            Check(left.Count == 0 && right.Count == 0 && battle.Stage == StreetStage.Created, "not loaded");
            Report(first,145);
            Report(first,145);
            Report(last,146);
            Check(left.Count == 1 && right.Count == 1 &&
                left[0].Body.SequenceEqual(new[]{(byte)first.Peer.Id, (byte)(first.Peer.Id >> 8)}) &&
                battle.Stage == StreetStage.Loading, "first loaded once");
            Parallel.For(0, 32, i => Report(i % 2 == 0 ? last : first,145));
            Report(first,149,1,2,3);
            Report(last,149,1,2,3,4,5);
            Report(battle.B,149,0,0,0,0);
            Report(battle.A,149,0,0,72,66);
            live = false;
            Report(first,149,1,2,3,4);
            foreach (var frames in new[] { left, right })
            {
                Check(frames.Select(f => (int)f.Type).SequenceEqual(new[] {129,129,129,11,26,130,136,136}) &&
                    frames[0].Body.SequenceEqual(new[]{(byte)first.Peer.Id, (byte)(first.Peer.Id >> 8)}) &&
                    frames[1].Body.SequenceEqual(new byte[]{10,0}) && frames[2].Body.SequenceEqual(new byte[]{20,0}) &&
                    frames[3].Body.SequenceEqual(new byte[]{11,42}) && frames[4].Body.SequenceEqual(new byte[]{0}) &&
                    frames[5].Body.Length == 0, "ordered start once");
                Check(battle.Stage == StreetStage.Started && frames[6].Body.SequenceEqual(new byte[]{20,0,0,0,0,0}) &&
                    frames[7].Body.SequenceEqual(new byte[]{10,0,0,0,72,66}), "HP passthrough after zero");
            }
        }
        int releases = 0;
        Check(s.Attach(game, () => releases++), "attach");
        s.Release(game);
        s.Release(game);
        Check(!StreetAssaultRoute.PrepareNative(packet, from, to), "native released");
        Check(releases == 1 && !route.Allows(group, a, b, merged) && s.Current(b.Id) == null &&
            s.Request(a, b, 4, 1) != null, "release");
        Check(StreetAssaultRequests.IsStreet([1,0,4]) && StreetAssaultRequests.IsStreet([1,0,13]) &&
            !new byte[] { 0,1,10,15 }.Any(m => StreetAssaultRequests.IsStreet([1,0,m])), "routing");
    }

    static void Death(StreetMatch template)
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("Street death: " + name);
        }
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var inventory = new Character(10, 0, "street", 1, new(1,0,1,1), null).Inventory;
        var weak = StaminaRecoveryService.ApplyStreetAssaultDefeat(inventory, now);
        Check(weak.StaminaUntil == 1800000600 && StaminaRecoveryService.Percent(weak, now) == 10 &&
            StaminaRecoveryService.Percent(weak, now.AddSeconds(300)) == 55 &&
            StaminaRecoveryService.Percent(weak, now.AddSeconds(599)) == 91 &&
            StaminaRecoveryService.Percent(weak, now.AddSeconds(600)) == 100, "percent");
        Check(StaminaRecoveryService.ApplyStreetAssaultDefeat(weak with { StaminaUntil = 1800000900 }, now).StaminaUntil == 1800000900,
            "longer deadline");
        Check(StaminaRecoveryService.ApplyStreetAssaultDefeat(weak with {
            AccountWallet = weak.AccountWallet.SetContractExpiry(56,1800000001) }, now).StaminaUntil == 0, "diamond");
        Check(StaminaRecoveryService.ApplyStreetAssaultDefeat(weak with { ConsumableStates =
            [new(ConsumableStateKind.Effect, ConsumableStatePolicy.StaminaRecoveryItem, now.ToUnixTimeMilliseconds()+1,0,0)] }, now)
            .StaminaUntil == 0, "recovery");
        foreach (int size in new[] {0,1,16,18,32}) Check(!StreetAssaultRequests.TryDeath(new byte[size], out _), "width");
        byte[] wire = Enumerable.Repeat((byte)255,17).ToArray();
        for (int slot = 0; slot <= 255; slot++)
        {
            wire[0] = (byte)slot;
            Check(StreetAssaultRequests.TryDeath(wire, out _) == (slot is 0 or 1 or 255), "slot");
        }
        foreach (bool swapped in new[] {false,true})
        {
            var game = template with { Id = Guid.NewGuid() };
            var loser = swapped ? game.B : game.A;
            var winner = swapped ? game.A : game.B;
            var messages = new List<(ushort Code,byte[] Bytes)>[] {[],[]};
            bool Post(int receiver, ushort type, byte[] body, Func<bool> guard)
            {
                Check(guard(), "guard");
                messages[receiver].Add((type,body));
                return true;
            }
            var battle = new StreetAssaultBattle(game, [], () => true,
                (op,body,_,guard) => Post(0,op,body,guard), (op,body,_,guard) => Post(1,op,body,guard),
                m => m == loser ? (byte)10 : (byte)55, _ => true);
            int commits = 0;
            bool Commit(StreetDefeat defeat)
            {
                Check(!Monitor.IsEntered(battle.Gate) && game.Stage == StreetStage.Finished &&
                    defeat.Loser == loser && defeat.At == now && messages.All(m => m.Count == 0), "pending outside gate");
                return Interlocked.Increment(ref commits) > 1;
            }
            Check(!battle.ReportDeath(loser,255,now,Commit), "premature");
            game.CompleteLoad(game.A); game.CompleteLoad(game.B);
            Check(!battle.ReportDeath(loser,loser.Slot,now,Commit) && commits == 0, "self kill");
            byte killer = swapped ? (byte)255 : winner.Slot;
            Check(!battle.ReportDeath(loser,killer,now,Commit) && !battle.Evade() && messages.All(m => m.Count == 0), "busy");
            Check(!battle.ReportDeath(winner,255,now,Commit), "cannot replace pending loser");
            Parallel.For(0,16,_ => battle.ReportDeath(loser,killer,now.AddMinutes(5),Commit));
            Check(commits == 2 && game.Published, "one retry only");
            for (int i=0;i<2;i++)
            {
                var rows = messages[i];
                Check(rows.Select(r => (int)r.Code).SequenceEqual(new[] {131,132,137,3,3}) &&
                    rows[0].Bytes.SequenceEqual(new byte[]{(byte)loser.Peer.Id,0}) &&
                    rows[1].Bytes.SequenceEqual(new byte[]{1,winner.Team,0,0}) && rows[2].Bytes[0] == (i == loser.Slot ? 10 : 55) &&
                    rows[3].Bytes.SequenceEqual(TownPackets.ActorState(game.A.Peer.Id)) &&
                    rows[4].Bytes.SequenceEqual(TownPackets.ActorState(game.B.Peer.Id)), "result order");
                rows.Clear();
            }
            var fresh = template with { Id = Guid.NewGuid() };
            var exit = new StreetAssaultBattle(fresh, [], () => false,
                (op,body,_,guard) => Post(0,op,body,guard), (op,body,_,guard) => Post(1,op,body,guard),
                _ => 55, m => !swapped || m == fresh.A);
            Check(exit.Evade() && messages[0].Select(r => (int)r.Code).SequenceEqual(new[] {132,137,3,3}) &&
                messages[0][0].Bytes.SequenceEqual(new byte[]{0}) && messages[0][1].Bytes[0] == 55 &&
                messages[1].Count == (swapped ? 0 : 4), "evade or disconnect");
        }
    }

    static void CommitDeath()
    {
        string root = Directory.CreateTempSubdirectory("street-death-").FullName;
        try
        {
            var point = new Location(1,0,10,10);
            var map = new TownMap("street.map", [new(new(0,0,20,20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1,0)] = new(1,0,1,[],[],[],point,map,[],[]) },
                point,point,new(0,[],[]),[],new Dictionary<uint,uint[]>());
            var repo = new CharacterRepository(Path.Combine(root,"game.db"));
            var owners = new AccountOwners();
            using var lease = owners.Acquire("street-test", () => { });
            repo.Create(lease,new("StreetTest", point, point));
            var stats = new CharacterStatComputer(new CharacterCatalog(Enumerable.Range(0,16).ToDictionary(i => (byte)i,
                i => new CharacterProfile((byte)i,new(100,100,1,1,1,1,0,0,0,0,100,1,1,1,1,1,1,1),[]))));
            var session = new GameSession(repo,towns,lease,accountSupportStats:stats);
            session.Select(0);
            session.MarkReady();
            RefusalWire(repo, towns, owners, lease, session, point).GetAwaiter().GetResult();
            var before = session.Selected!;
            var peer = new StreetPeer(before.Id,1,session.SelectionEpoch,new(1,2),point,true);
            var other = peer with { Id = (ushort)(before.Id == 10 ? 20 : 10), Connection = 2 };
            var service = new StreetAssaultService();
            service.Request(peer,other,4,1);
            var match = service.Respond(peer,other,4,1)!.Match!;
            var link = new StreetLink(match,match.A,1,() => service.Current(peer.Id) != null);
            session.BindStreet(link);
            service.Attach(match, () => session.UnbindStreet(link));
            match.CompleteLoad(match.A); match.CompleteLoad(match.B);
            var now = DateTimeOffset.UtcNow;
            int calls = 0, written = 0;
            var battle = new StreetAssaultBattle(match,[],link.Current,
                (_,_,_,_) => { written++; return true; }, (_,_,_,_) => true, _ => 10, _ => true);
            bool Commit(StreetDefeat defeat)
            {
                if (++calls == 1) throw new Microsoft.Data.Sqlite.SqliteException("busy fixture",5);
                return session.CommitStreetDefeat(link,defeat);
            }
            try { battle.ReportDeath(match.A,1,now,Commit); }
            catch (Exception error) when (SqliteBusyRetry.IsBusy(error)) { }
            service.Release(match);
            if (written != 0 || !link.Current() || session.Selected!.Revision != before.Revision)
                throw new InvalidOperationException("busy released or changed inventory");
            if (session.StreetReturn(1,0) != StreetReturnResult.Reject) throw new InvalidOperationException("pending 244");
            if (!battle.ReportDeath(match.A,1,now.AddSeconds(120),Commit)) throw new InvalidOperationException("retry failed");
            battle.ReportDeath(match.A,1,now.AddSeconds(240),Commit);
            service.Release(match);
            var saved = repo.LoadCharacter(lease,before.Slot);
            if (calls != 2 || written != 5 || saved.Revision != before.Revision + 1 || link.Current() ||
                saved.Inventory.StaminaUntil != now.ToUnixTimeSeconds()+600 || !session.CanReceiveStreetClose(match,peer))
                throw new InvalidOperationException("street inventory commit or close guard");
            if (session.StreetReturn(1,1) != StreetReturnResult.Reject || session.StreetReturn(2,0) != StreetReturnResult.Reject)
                throw new InvalidOperationException("invalid 244 consumed receipt");
            foreach (var (from,to) in new[] { (peer,other), (other,peer) })
                if (service.Request(from,to,4,0) == null || service.Respond(from,to,4,0)?.Match != null)
                    throw new InvalidOperationException("reinvite before 244");
            session.StreetAreaPeers = character => [character with { Id = other.Id }];
            ReturnWire(session,lease).GetAwaiter().GetResult();
            if (session.Selected!.Inventory.StaminaUntil != saved.Inventory.StaminaUntil || session.Selected.Revision != saved.Revision)
                throw new InvalidOperationException("return changed punishment");
            // 再完成一局但故意不交 244，直接接受下一场，旧回执不能影响新场。
            service.Request(peer,other,4,8);
            var skipped = service.Respond(peer,other,4,8)!.Match!;
            var skippedLink = new StreetLink(skipped,skipped.A,1,() => service.Current(peer.Id) == skipped);
            session.BindStreet(skippedLink);
            service.Attach(skipped, () => session.UnbindStreet(skippedLink));
            var abandoned = new StreetAssaultBattle(skipped,[],skippedLink.Current,(_,_,_,_) => true,(_,_,_,_) => true,_ => 10,_ => true);
            if (!abandoned.Evade()) throw new InvalidOperationException("evade before new challenge");
            service.Release(skipped);
            service.Request(other,peer,13,3);
            var next = service.Respond(other,peer,13,3)!.Match!;
            var stuck = new StreetAssaultBattle(next,[],() => service.Current(peer.Id) == next,
                (_,_,_,_) => true,(_,_,_,_) => true,_ => 100,m => m == next.A);
            var second = new StreetLink(next,next.B,2,() => service.Current(peer.Id) == next, () =>
            {
                if (stuck.DetachPending(next.B)) service.Release(next);
            });
            session.BindStreet(second);
            service.Attach(next, () => session.UnbindStreet(second));
            if (session.StreetReturn(1,0) != StreetReturnResult.Reject || session.CanReceiveStreetClose(skipped,peer))
                throw new InvalidOperationException("old 244 in new match");
            next.CompleteLoad(next.A); next.CompleteLoad(next.B);
            var later = now.AddSeconds(90);
            int attempts = 0;
            var retry = SqliteBusyRetry.TryExecuteAsync(() => Task.FromResult(stuck.ReportDeath(next.B,0,later.AddSeconds(attempts++),d =>
            {
                if (!session.StageStreetDefeat(second,d)) throw new InvalidOperationException("missing debt");
                throw new Microsoft.Data.Sqlite.SqliteException("busy until disconnect",5);
            })), CancellationToken.None).GetAwaiter().GetResult();
            if (retry.Completed || attempts != SqliteBusyRetry.MaxAttempts || !second.Current())
                throw new InvalidOperationException("busy released prematurely");
            session.End();
            if (!session.HasStreetDebt(next.Id,peer.Id) || !next.DefeatDeferred || service.Current(peer.Id) != null ||
                session.CurrentStreet != null || session.StreetReturn(1,0) != StreetReturnResult.Reject)
                throw new InvalidOperationException("offline release");
            lease.Dispose();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var resumedLease = owners.Acquire("street-test", () => { });
                var resumed = new GameSession(repo,towns,resumedLease);
                resumed.Select(0); resumed.MarkReady();
                var recovered = repo.LoadCharacter(resumedLease,before.Slot);
                if (recovered.Inventory.StaminaUntil != later.ToUnixTimeSeconds()+600 || recovered.Revision != saved.Revision+1 ||
                    resumed.HasStreetDebt(next.Id,peer.Id) || resumed.StreetReturn(1,0) != StreetReturnResult.AckOnly)
                    throw new InvalidOperationException("offline penalty lost or repeated");
                resumed.End();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(root,true);
        }
    }

    static async Task RefusalWire(CharacterRepository repo, TownCatalog towns, AccountOwners owners,
        AccountOwners.Lease lease, GameSession session, Location point)
    {
        using var guestLease = owners.Acquire("street-guest", () => { });
        repo.Create(guestLease, new("Guest", point, point));
        var guest = new GameSession(repo, towns, guestLease);
        guest.Select(0);
        guest.MarkReady();
        await using var a = new PartyApplyToMemberTests.Peer(1, lease, session);
        await using var b = new PartyApplyToMemberTests.Peer(2, guestLease, guest);
        var online = new OnlineSessionDirectory();
        foreach (var peer in new[] { a, b })
            online.RegisterConnection(peer.Context.Id, peer.Session, (_, _, _) => { },
                guardedProbe: (op, body, action, guard) => peer.Context.Sender.TryPost(0, op, body, action, guard));
        using var log = new ServerLog(Path.GetTempPath(), null, false);
        var commands = new GameCommandRegistry();
        new Network.Handlers.PlayerInteractionHandler(new PartyService(repo), online, log).Register(commands);
        commands.Seal();
        foreach (byte mode in new byte[] { 4, 13 })
        {
            a.Clear(); b.Clear();
            await commands.DispatchAsync(a.Context, new Packet(1, 10, [.. PartyPackets.Peer(guest.Selected!.Id, mode, 0), 0, 0, 0, 0]));
            await b.DrainAsync();
            if (a.Frames is not [(1, 10, [1])] || b.Frames is not [(0, 2, _), (0, 443, _)])
                throw new InvalidOperationException("street invite wire");
            a.Clear(); b.Clear();
            await commands.DispatchAsync(b.Context, new Packet(1, 11, PartyPackets.Peer(session.Selected!.Id, mode, 0)));
            await a.DrainAsync();
            if (a.Frames is not [(1, 10, [0, 133, 0, var sentMode, 0, 0, 0, 0])] || sentMode != mode ||
                b.Frames is not [(1, 11, var ack)] || !ack.SequenceEqual(PartyPackets.Response(session.Selected.Id, mode)) ||
                session.CurrentStreet != null || guest.CurrentStreet != null)
                throw new InvalidOperationException("street refusal must not open NOTI 444 wait window");
        }
        guest.End();
    }

    static async Task ReturnWire(GameSession session, AccountOwners.Lease lease)
    {
        using var stop = new CancellationTokenSource();
        var frames = new List<(byte Kind,ushort Op,byte[] Body)>();
        await using var sender = new GameConnectionSender(lease, Stream.Null, stop, 0,
            (kind,op,_,body,_) => frames.Add((kind,op,body.ToArray())));
        var context = new GameConnectionContext(new(1,IPAddress.Loopback,Stream.Null,stop),lease,session,sender);
        var commands = new GameCommandRegistry();
        new Network.Handlers.StreetAssaultHandler(new OnlineSessionDirectory()).Register(commands);
        commands.Seal();
        foreach (var body in new[] {new byte[]{1}, Array.Empty<byte>(), Array.Empty<byte>()})
            await commands.DispatchAsync(context,new Packet(1,244,body));
        await sender.DrainAsync();
        if (!frames.Select(f => (int)f.Op).SequenceEqual(new[]{244,2,2,4,3,23,24,244,244}) ||
            !frames[0].Body.SequenceEqual(new byte[]{0,19,0}) || frames[1].Body[0] != 0 || frames[2].Body[0] != 1 ||
            frames[3].Body[0] != 10 || frames[6].Body[2] != 2 || frames.Skip(7).Any(f => f.Kind != 1 || !f.Body.SequenceEqual(new byte[]{1})))
            throw new InvalidOperationException("244 wire: " + string.Join(",",frames.Select(f => $"{f.Op}:{f.Body[0]}")));
    }

    static void Loopback(StreetAssaultRoute route, byte[] merged)
    {
        static UdpClient Client() => new(new IPEndPoint(IPAddress.Loopback, 0));
        static ushort Port(UdpClient client) => checked((ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port);
        using var a = Client();
        using var b = Client();
        using var stranger = Client();
        int port;
        using (var probe = Client()) port = Port(probe);
        using var log = new ServerLog(Path.GetTempPath(), null, false);
        using var relay = PartyRelayService.Start(new ServerOptions { PartyRelayBasePort = port, PartyRelayPoolSize = 1 },
            log, IPAddress.Loopback) ?? throw new InvalidOperationException("street relay disabled");
        PartyEndpointRow[] Rows() => [new(10, new(0,0,0,Port(a),1200), 1, 90), new(20, new(0,0,0,Port(b),1200), 2, 95)];
        var rows = Rows();
        relay.Observe(10, IPAddress.Loopback);
        relay.Observe(20, IPAddress.Loopback);
        if (!relay.BindStreet(route, rows, IPAddress.Loopback) || rows.Any(r => r.Endpoint?.Port != port))
            throw new InvalidOperationException("street shared endpoint");
        var address = new IPEndPoint(IPAddress.Loopback, port);
        byte[] ack = [0,1,1,0,0,0,0,0];
        a.Send(merged, address);
        b.Send(ack, address);
        IPEndPoint? remote = null;
        a.Client.ReceiveTimeout = b.Client.ReceiveTimeout = 2000;
        if (!a.Receive(ref remote).SequenceEqual(ack) || remote.Port != port) throw new InvalidOperationException("street ACK");
        stranger.Send(merged, address);
        a.Send(ack, address);
        a.Send(merged, address);
        if (!b.Receive(ref remote).SequenceEqual(merged) || b.Client.Poll(100000, SelectMode.SelectRead))
            throw new InvalidOperationException("street merged records or spoof");
        relay.Release(route.Group, [10,20]);
        a.Send(merged, address);
        var replacement = new StreetAssaultRoute(route.Match with { Id = Guid.NewGuid() }, () => true);
        if (b.Client.Poll(100000, SelectMode.SelectRead) || !relay.BindStreet(replacement, Rows(), IPAddress.Loopback))
            throw new InvalidOperationException("street port release");
        relay.Release(route.Group, [10,20]);
        a.Send(merged,address);
        if (b.Client.Poll(100000,SelectMode.SelectRead)) throw new InvalidOperationException("old endpoint reused");
        b.Send(ack,address);
        if (!a.Receive(ref remote).SequenceEqual(ack)) throw new InvalidOperationException("old release removed new route");
        relay.Release(replacement.Group,[10,20]);
    }
}
