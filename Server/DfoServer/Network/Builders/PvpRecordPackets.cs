using DfoServer.Game.Pvp;
using DfoServer.GameWorld.Pvp;

namespace DfoServer.Network.Builders;

internal static class PvpRecordPackets
{
    // 023A2BA0：无成功字节；只有总力房读取三行无计数的角色经验变化。
    internal static byte[] Personal(PvpRatingCatalog rules, PvpRatingState state, PvpRatingState? team,
        int beforeGrade = -1, PvpTotalTeam? roster = null, PvpTotalRatingReceipt? total = null)
    {
        int grade = rules.Grade(state.Experience);
        using var stream = new MemoryStream(roster is null ? 51 : 129);
        using var writer = new BinaryWriter(stream);
        writer.Write(state.Wins);
        writer.Write(state.Losses);
        writer.Write(state.Experience);
        Bounds(grade);
        writer.Write(checked((byte)grade));
        writer.Write(state.PowerTitle);
        writer.Write(beforeGrade);
        writer.Write(state.Rating);
        writer.Write(state.HighestRating);
        writer.Write(state.Played);
        writer.Write((byte)0); // 附加动画未确认。
        writer.Write(0); // 没有认证保底分来源。
        writer.Write(team?.Rating ?? 0);
        writer.Write(team?.Played ?? 0);
        if (roster is not null)
        {
            if (!roster.Complete || total is null || total.TeamId != roster.Id || total.Characters.Length != 3)
                throw new InvalidDataException("总力战绩缺少原队伍三人回执");
            foreach (var id in roster.Characters)
            {
                var change = total.Characters.Single(row => row.CharacterId == id && row.MatchId == total.MatchId).Change;
                writer.Write(change.Before.Experience);
                writer.Write(change.After.Experience);
                writer.Write(checked((byte)change.BeforeGrade));
                writer.Write(checked((byte)change.Grade));
                Bounds(change.BeforeGrade);
                Bounds(change.Grade);
            }
        }
        return stream.ToArray();

        void Bounds(int level)
        {
            writer.Write(rules.Experience[level]);
            writer.Write(rules.Experience[level + 1]);
        }
    }

    // 03BD3870：公共成功字节后固定33B；本人额外七个i32和分类行数，不能套用NOTI48或CMD499。
    internal static byte[] Score(PvpRecordSnapshot snapshot)
    {
        var stats = snapshot.Statistics;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(snapshot.CharacterId);
        writer.Write(snapshot.View);
        writer.Write(snapshot.Self ? (byte)1 : (byte)0);
        writer.Write(snapshot.Grade.Level);
        writer.Write(snapshot.Grade.PowerTitle);
        writer.Write(stats.Wins);
        writer.Write(0); // 本服未开放的第二排位模式；不是总力或普通房间的胜数。
        writer.Write(stats.RecentWins);
        writer.Write(stats.RecentLosses);
        writer.Write(stats.RecentDraws);
        writer.Write(stats.WinStreak);
        writer.Write(0); // 当前赛季界面未使用的两个历史次数统计。
        writer.Write(0);
        writer.Write(stats.HighestWinStreak);
        if (snapshot.Self)
        {
            writer.Write(stats.Losses);
            writer.Write(stats.Draws);
            for (int field = 0; field < 5; field++) writer.Write(0);
            writer.Write(checked((byte)snapshot.Jobs.Length));
            foreach (var row in snapshot.Jobs)
            {
                writer.Write(row.Job);
                writer.Write((byte)0); // 整局只冻结职业，未保存转职；客户端不汇总基础行。
                writer.Write(row.Wins);
                writer.Write(row.Losses);
                writer.Write(row.Draws);
            }
        }
        return stream.ToArray();
    }
}
