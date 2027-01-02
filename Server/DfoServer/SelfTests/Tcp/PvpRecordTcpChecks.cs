using DfoServer.Game.Pvp;
using System.Text.Json;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class PvpRecordTcpChecks
{
    internal static readonly byte[] Empty = Convert.FromHexString(
        "00000000 00000000 00000000 00000000 E02E0000 00 00 FFFFFFFF 84030000 84030000 00000000 00 00000000 00000000 00000000".Replace(" ", ""));

    internal static void Result(TcpTestFixture fixture, byte[] body, PvpRatingReceipt own,
        PvpArenaResultRecord match, PvpRatingReceipt[] receipts)
    {
        var state = own.Change.After;
        var team = match.Participants.Single(row => row.CharacterId == own.CharacterId).TotalTeam;
        That(body.Length == (team is null ? 51 : 129) && U32(body, 0) == state.Wins && U32(body, 4) == state.Losses &&
            U32(body, 8) == state.Experience && U32(body, 12) <= state.Experience && U32(body, 16) > state.Experience &&
            body[20] == own.Change.Grade && body[21] == state.PowerTitle && U32(body, 22) == own.Change.BeforeGrade &&
            U32(body, 26) == state.Rating && U32(body, 30) == state.HighestRating && U32(body, 34) == state.Played &&
            body[38] == 0 && U32(body, 39) == 0, "48在47前刷新个人匹配战绩和原局等级，不混普通、取消及总力");
        if (team is null) return;
        var rating = JsonSerializer.Deserialize<PvpRatingState>((string)fixture.Query(
            "SELECT state_json FROM account_pvp_total_ratings WHERE account=$p0", own.Account).Single()[0])!;
        That(U32(body, 43) == rating.Rating && U32(body, 47) == rating.Played, "总力分与场次取独立队伍评分");
        for (int index = 0; index < 3; index++)
        {
            var change = receipts.Single(row => row.MatchId == own.MatchId && row.CharacterId == team.Characters[index]).Change;
            int at = 51 + 26 * index;
            That(U32(body, at) == change.Before.Experience && U32(body, at + 4) == change.After.Experience &&
                body[at + 8] == change.BeforeGrade && body[at + 9] == change.Grade,
                "总力扩展逐行绑定冻结名册本局各自经验回执");
        }
    }

    internal static byte[] Request(ushort target, byte self = 1, byte view = 6, int member = -1) => TcpPeer.Build(w =>
    {
        w.Write(target); w.Write(self); w.Write(view); w.Write(member);
    });

    internal static void Score(TcpTestFixture fixture, TcpPeer requester, ushort target, bool self,
        int wins = 0, int losses = 0, int draws = 0, byte recentWins = 0, byte recentLosses = 0,
        byte recentDraws = 0, int streak = 0, int highest = 0, byte view = 6, int member = -1, byte? opponentJob = null)
    {
        string before = Durable(fixture);
        requester.Send(375, Request(target, self ? (byte)1 : (byte)0, view, member));
        byte[] body = requester.Expect(1, 375).Body;
        using var reader = new BinaryReader(new MemoryStream(body));
        That(reader.ReadByte() == 1 && reader.ReadUInt16() == target && reader.ReadByte() == view &&
            reader.ReadByte() == (self ? 1 : 0), "375回包绑定原目标、实际本人身份及原生赛季页");
        That(reader.ReadByte() == 0 && reader.ReadByte() == 0, "低经验无称号角色的段位及称号均为零");
        That(reader.ReadInt32() == wins && reader.ReadInt32() == 0, "375个人胜数取真实匹配来源，不混普通或总力");
        That(reader.ReadByte() == recentWins && reader.ReadByte() == recentLosses && reader.ReadByte() == recentDraws &&
            reader.ReadInt32() == streak, "375近期胜负平及连胜按已结算来源计算");
        That(reader.ReadInt32() == 0 && reader.ReadInt32() == 0 && reader.ReadInt32() == highest,
            "375最高连胜来自真实评分回执，未确认历史次数不造值");
        if (self)
        {
            That(reader.ReadInt32() == losses && reader.ReadInt32() == draws, "本人额外负平明细真实且完整");
            for (int at = 0; at < 5; at++) That(reader.ReadInt32() == 0, "未开放模式没有借用个人或总力战绩");
            That(reader.ReadByte() == (opponentJob is null ? 0 : 1), "375本人当前页按对手职业输出分类数");
            if (opponentJob.HasValue)
                That(reader.ReadByte() == opponentJob && reader.ReadByte() == 0 && reader.ReadInt32() == wins &&
                    reader.ReadInt32() == losses && reader.ReadInt32() == draws, "375职业基础行包含真实胜负平");
        }
        That(reader.BaseStream.Position == body.Length && body.Length == (!self ? 34 : opponentJob is null ? 63 : 77),
            "375按原生消费者完整读到末字节，他人响应不泄漏本人详细字段");
        That(before == Durable(fixture),
            "战绩查询不更改角色、物品、任务、个人评分来源及队伍评分");
        requester.Barrier();
    }

    static string Durable(TcpTestFixture fixture) => string.Join('|', new[]
    {
        "characters", "character_inventory_items", "character_inventory_slots", "inventory_audit_log",
        "mailbox_messages", "mailbox_attachments", "character_pvp_mission_facts", "character_pvp_mission_rewards",
        "character_pvp_daily_missions", "character_pvp_ratings", "character_pvp_rating_claims",
        "account_pvp_total_ratings", "account_pvp_total_rating_claims"
    }.Select(table => fixture.Snapshot($"SELECT * FROM {table} ORDER BY 1,2")));

    internal static void Reject(TcpPeer requester, byte[] body)
    {
        requester.Send(375, body);
        requester.Expect(1, 375, [0]);
        requester.Barrier();
    }
}
