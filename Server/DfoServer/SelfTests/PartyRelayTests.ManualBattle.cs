using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.Game.Pvp;
using DfoServer.Network.Relay;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class PartyRelayTests
{
    static async Task RunManualBattleLogAsync()
    {
        using var fixture = new RelayFixture(1);
        using var a = Client(); using var b = Client();
        var relay = fixture.Service;
        var group = PartyRelayGroup.Arena(21);
        var room = new PvpArenaRoom(21, 1, "private-title", PvpArenaMode.Individual, 0);
        var host = room.Join("private-host", 52001, 0)!;
        var guest = room.Join("private-guest", 52002, 1)!;
        relay.Observe(52001, IPAddress.Loopback); relay.Observe(52002, IPAddress.Loopback);
        void Publish() => relay.RewriteArena(room, room.View(), [Row(52001, 3011), Row(52002, 3012)], null);
        var target = new IPEndPoint(IPAddress.Loopback, relay.BasePort);
        Publish();
        byte[] request = CheckConnect(0, 52001, 0); request[9] = 0;
        byte[] reply = CheckConnect(1, 52002, 1); reply[9] = 0;
        int step = 0;
        async Task Send(Socket from, Socket to, byte[] input, byte[] expected)
        {
            from.SendTo(input, target);
            var received = await ReceiveAsync(to, 1500);
            Bytes(received.Data, expected, $"开战诊断不能改动中继输出 step={++step}");
        }
        a.SendTo(request, target);
        await Send(b, a, reply, reply);
        That(fixture.Events("party_relay_peer").Count == 2, "开战前两个来源已学习");
        room.SetReady(guest.Token, true);
        var now = DateTimeOffset.UtcNow;
        var match = room.Start(host.Token, now, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2))!;
        match.BeginTraditionalPeerBattle(now);
        Publish();
        fixture.Time.Advance(TimeSpan.FromMilliseconds(125));
        await Send(a, b, request, request);
        // 客席也发请求：两端都是模式 0，不能把席号 1 统计成应答。
        var guestRequest = CheckConnect(1, 52002, 0);
        await Send(b, a, guestRequest, guestRequest);
        relay.FlushStats();
        Publish();
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Send(a, b, request, request);
        byte[] ack = [0, 0, 7, 0, 0, 0, 0, 0];
        // kind=1 可靠数据，正文第 3 字节是 opcode 低字节（0x24 地图加载完成、0x39 加载进度）。
        byte[] loaded = [1, 9, 0, 0, 0, 3, 0, 0, 0, 0, 0x24, 0];
        byte[] progress = [1, 8, 0, 0, 0, 3, 0, 0, 0, 0, 0x39, 0];
        var probe = CheckConnect(0, 52001, 3);
        await Send(a, b, [..ack, ..probe, ..loaded, ..progress, ..probe],
            [..ack, ..CheckConnect(0, 52001, 0), ..loaded, ..progress, ..CheckConnect(0, 52001, 0)]);
        var bad = reply.ToArray(); bad[12] ^= 1;
        await Send(b, a, bad, bad);
        await Send(b, a, [..reply, 1], [..reply, 1]);
        relay.Release(group, 52001);
        That(fixture.Events("pvp_manual_battle").Count == 0, "首人离开不能提前丢失剩余席位统计");
        relay.Release(group, 52002);
        var events = fixture.Events("pvp_manual_battle");
        That(events.Count == 1 && IsGroup(events[0], group), "开战前已绑定的手动房在释放时必须留下单局分席统计");
        var summary = events[0];
        string raw = summary.GetRawText();
        var seats = summary.GetProperty("Seats").EnumerateArray().ToArray();
        var left = seats.Single(x => x.GetProperty("Seat").GetInt32() == 0);
        var right = seats.Single(x => x.GetProperty("Seat").GetInt32() == 1);
        static long N(JsonElement x, string field) => x.GetProperty(field).GetInt64();
        That(summary.GetProperty("StartPhase").GetString() == "Fighting" && N(summary, "DurationMs") == 10125 &&
            N(left, "FirstMs") == 125 && N(right, "LastMs") == 10125, "起点是本局开战端点发布，重发和分钟刷新不清零");
        That(seats.Length == 2 && seats.All(x => N(x, "Received") == 3 && N(x, "SentTo") == 3 && N(x, "NoPeer") == 0),
            "分席统计只包含开战后的数据报，发送计数不是客户端收包证明");
        That(N(left, "Rewritten") == 2 && N(left, "Acks") == 1 && N(left, "MapLoads") == 1 &&
            N(left, "Progress") == 1 && N(left, "Invalid") == 0 &&
            N(right, "Invalid") == 2 && N(right, "Rewritten") == 0, "合并记录逐条统计，坏校验和截断不计为合法握手 " + raw);
        var checks = left.GetProperty("Checks").EnumerateArray().ToArray();
        That(checks.Length == 2 && checks.Any(x => N(x, "Mode") == 0 && N(x, "Transport") == 0 &&
            N(x, "Count") == 2 && N(x, "FirstMs") == 125 && N(x, "LastMs") == 10125) &&
            checks.Any(x => N(x, "Mode") == 3 && N(x, "Count") == 2), "按改写前模式及传输字段聚合，保留首末时间");
        var guestCheck = right.GetProperty("Checks").EnumerateArray().Single();
        That(N(guestCheck, "Mode") == 0 && N(guestCheck, "Count") == 1, "客席按真实请求模式统计，坏包不混入计数");
        string[] forbidden = ["private-", "52001", "52002", "127.0.0.1", "Address", "Port", "Actor", "Token", "Body", "Payload", match.Id.ToString()];
        That(!forbidden.Any(raw.Contains), "只写席位与协议统计，不写角色、房名、端点、令牌或报文");
    }
}
