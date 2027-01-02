using DfoServer.Game.Accounts;
using DfoServer.Game.Pvp;
using DfoServer.Game.Social;
using DfoServer.GameWorld.Pvp;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class PvpRecordProjection(PvpRatingCatalog rules, PvpRatingSettlement ratings,
    PvpTotalTeamService teams, PvpTotalRatingSettlement totals, IPvpTotalRatingStore store)
{
    internal static bool Current(SocialActor actor) => actor.IsCurrent() && ReferenceEquals(actor.Session.Selected, actor.Character);

    internal Task InitializeAsync(GameConnectionContext context) => context.Owner.Execute(() =>
    {
        if (context.Session.CaptureSocialActor() is not { } actor) return Task.CompletedTask;
        var body = Body(actor.Owner, actor.Character.Id);
        if (!Current(actor)) return Task.CompletedTask;
        using var publication = context.Sender.QueuePublication(() => Current(actor));
        return context.Notify(NotiPacketType.PVP_RECORD, body, "pvp_record_initialize", () => Current(actor));
    });

    // 选角和结算均持本人owner；回执只提供本局变化，不重新触发结算。
    internal byte[] Body(AccountOwners.Lease owner, ushort character, PvpArenaResultDelivery? delivery = null)
    {
        var state = ratings.Capture(owner, character).State;
        var team = teams.Read(owner) is { } active ? totals.Capture(owner, active.Id).State : null;
        PvpTotalTeam? roster = null;
        PvpTotalRatingReceipt? total = null;
        if (delivery is not null && delivery.Recipient.Room.IsTotal)
        {
            roster = delivery.Record.Participants.Single(row => row.CharacterId == character).TotalTeam
                ?? throw new InvalidDataException("总力战绩缺少冻结名册");
            total = store.ReadPvpTotalRatingClaim(owner, delivery.Record.MatchId)?.Receipt;
            if (total?.MatchId != delivery.Record.MatchId || total.Account != owner.Account)
                throw new InvalidDataException("总力战绩缺少本人原局回执");
        }
        return PvpRecordPackets.Personal(rules, state, team, delivery?.Receipt.Change.BeforeGrade ?? -1, roster, total);
    }
}
