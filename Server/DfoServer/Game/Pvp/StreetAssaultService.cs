namespace DfoServer.Game.Pvp;

internal sealed class StreetAssaultService(TimeProvider? clock = null)
{
    readonly TimeProvider timer = clock ?? TimeProvider.System;
    readonly object gate = new();
    readonly HashSet<StreetInvite> pending = [];
    readonly Dictionary<ushort, StreetMatch> matches = [];
    readonly Dictionary<Guid, Action> cleanup = [];

    public StreetMatch? Current(ushort id)
    {
        lock (gate) return matches.GetValueOrDefault(id);
    }

    bool Eligible(StreetPeer a, StreetPeer b) => a.Id != 0 && b.Id != 0 && a.Id != b.Id &&
        a.Connection != b.Connection && a.Available && b.Available && a.SameArea(b) &&
        !matches.ContainsKey(a.Id) && !matches.ContainsKey(b.Id);

    public StreetInvite? Request(StreetPeer a, StreetPeer b, byte mode, uint token, CancellationToken originStop = default,
        Func<bool>? notifyRefused = null)
    {
        lock (gate)
        {
            var now = timer.GetUtcNow();
            pending.RemoveWhere(i => i.Expires <= now || i.OriginStop.IsCancellationRequested);
            if (mode is not (4 or 13) || !Eligible(a, b) || pending.Any(i =>
                i.From.Id == a.Id || i.To.Id == a.Id || i.From.Id == b.Id || i.To.Id == b.Id)) return null;
            var invite = new StreetInvite(a, b, mode, token, now.AddSeconds(30), originStop, notifyRefused);
            pending.Add(invite);
            return invite;
        }
    }

    public StreetAnswer? Respond(StreetPeer a, StreetPeer b, byte mode, uint answer)
    {
        lock (gate)
        {
            var invite = pending.FirstOrDefault(i => i.From.SameSelection(a) && i.To.SameSelection(b) && i.Mode == mode);
            if (invite == null) return null;
            // 实机证据（2026-12-26 23:14）：邀请请求 body 的 value 为 0，客户端接受时回 1，无法回显令牌。
            // 因此令牌为 0 时按「非 0 即接受」处理；令牌非 0 时仍按回显校验。
            if (invite.Token != 0 && answer != invite.Token) return null;
            pending.Remove(invite);
            if (invite.Expires <= timer.GetUtcNow() || invite.OriginStop.IsCancellationRequested) return null;
            if (answer == 0) return new(invite, null);
            if (!Eligible(a, b) || !invite.From.SameArea(a) || !invite.To.SameArea(b)) return null;
            var match = new StreetMatch(Guid.NewGuid(), mode, b.Position, new(a, 0, 1), new(b, 1, 2));
            matches[a.Id] = matches[b.Id] = match;
            return new(invite, match);
        }
    }

    public void Cancel(StreetInvite invite)
    {
        lock (gate) pending.Remove(invite);
    }

    public bool Attach(StreetMatch match, Action release)
    {
        lock (gate) return matches.GetValueOrDefault(match.A.Peer.Id)?.Id == match.Id && cleanup.TryAdd(match.Id, release);
    }

    public void Release(StreetMatch match)
    {
        Action? release;
        lock (gate)
        {
            if (matches.GetValueOrDefault(match.A.Peer.Id)?.Id != match.Id ||
                match.Stage == StreetStage.Finished && !match.Published) return;
            matches.Remove(match.A.Peer.Id);
            matches.Remove(match.B.Peer.Id);
            cleanup.Remove(match.Id, out release);
        }
        release?.Invoke(); // 不在场次锁内进入中继锁。
    }
}
