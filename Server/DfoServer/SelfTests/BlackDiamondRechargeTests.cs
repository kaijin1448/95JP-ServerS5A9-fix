using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DfoServer.Development;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network.Management;
using DfoServer.Testing;

namespace DfoServer;

// 商城「点券充值 / 黑钻会员」网页开通与「尊贵黑钻会员」称号时长合并的行为测试。
internal static class BlackDiamondRechargeTests
{
    const int MembershipTitleId = 2681079;

    sealed class RechargeWebData(string auditPath, Func<string, string> command) : IGmWebData
    {
        public GmAudit Audit { get; } = new(auditPath);
        public GmWebStatus Status() => new(1, DateTimeOffset.UnixEpoch, 1, 2, 3, 4, "x.pvf", "data", 1);
        public OnlineCharacterView[] Online() => [];
        public GmWebAccount[] Accounts() => [];
        public GmWebCharacter[]? Characters(string account) => null;
        public string Command(string line) => command(line);
        public Task<bool> ForceReturnAsync(string account, string? name) => Task.FromResult(false);
        public void NotifyMailArrived(string account, string name) { }
        public string ReadQuickItems() => "[]";
        public void WriteQuickItems(string json) { }
        public string ReadRaidWindows() => "{}";
        public void WriteRaidWindows(string json) { }
        public string DeliverGoldMail(string account, string name, uint gold, string text) => "ERR 未装配";
    }

    public static async Task RunResourcesAsync(TownCatalog towns, ItemResources resources)
    {
        int before = TestCheck.Count;
        string directory = Path.Combine(Path.GetTempPath(), "s5a9-bd-recharge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string auditPath = Path.Combine(directory, "gm-audit.jsonl");
        try
        {
            using var f = new MailboxPersistenceTests.Fixture();
            f.SenderOwner.Dispose();
            using var owner = f.Owners.Acquire("sender", () => { });
            var session = new GameSession(f.Repository, towns, owner);
            session.Select(0, resources.GoldLimits);
            session.MarkReady();

            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            using var stop = new CancellationTokenSource();
            var data = new RechargeWebData(auditPath, line => DevelopmentGm.Answer(line, "sender",
                f.Repository, f.Owners, _ => session, items: resources.Items));
            var serverTask = GmWebServer.RunWithRechargeAsync(0, port, data, stop.Token,
                options: new ServerOptions { GmWebPort = 0, ListenAddress = "127.0.0.1" });
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
                const string page = GmWebServer.RechargeRoot;
                bool ready = false;
                for (int attempt = 0; attempt < 50 && !ready; attempt++)
                {
                    try { ready = (await http.GetAsync(page)).StatusCode == HttpStatusCode.OK; }
                    catch (HttpRequestException) { await Task.Delay(50); }
                }
                TestCheck.That(ready, "游戏内充值网页在回环地址启动");

                async Task<long> BuyBlackDiamond(int days)
                {
                    var ticket = session.IssueRechargeTicket(DateTimeOffset.UtcNow)!;
                    using var request = new HttpRequestMessage(HttpMethod.Post, page + "api/recharge")
                    {
                        Content = new StringContent(JsonSerializer.Serialize(
                            new { ticket = ticket.Token, ticketKey = ticket.Key, kind = "black-diamond", amount = days }),
                            System.Text.Encoding.UTF8, "application/json")
                    };
                    request.Headers.Add("X-Recharge-Request", "1");
                    using var response = await http.SendAsync(request);
                    string body = await response.Content.ReadAsStringAsync();
                    TestCheck.That(response.StatusCode == HttpStatusCode.OK, $"充值网页黑钻 {days} 天 HTTP 200，实际={response.StatusCode}/{body}");
                    using var doc = JsonDocument.Parse(body);
                    TestCheck.That(doc.RootElement.GetProperty("ok").GetBoolean(), "充值网页返回 ok=true");
                    return doc.RootElement.GetProperty("result").GetProperty("blackDiamondExpiresAt").GetInt64();
                }

                static InventoryItem[] Titles(Character character) => character.Inventory.Items
                    .Where(item => item.Core.ItemId is 2681079 or 2681078 or 26154).ToArray();
                static long ExpectedSeconds(long expiry) => Math.Min(expiry, ItemExpiration.MaximumUnixTime);

                long expires1 = await BuyBlackDiamond(30);
                var titles1 = Titles(session.Selected!);
                var persisted1 = Titles(f.Repository.LoadCharacter(owner, 0));
                TestCheck.That(titles1.Length == 1 && titles1[0].Core.ItemId == MembershipTitleId &&
                    titles1[0].ExpireTime == ExpectedSeconds(expires1) &&
                    persisted1 is { Length: 1 } && persisted1[0].ExpireTime == titles1[0].ExpireTime &&
                    session.Selected!.Inventory.AccountWallet.ContractExpiry(CardMembership.BlackDiamondType) == expires1,
                    "首次网页开通30天黑钻：自动发放一件30天尊贵黑钻会员称号且与契约56到期一致");

                var projection = session.TakeRechargeInventoryProjection();
                TestCheck.That(projection is { Accepted: true, Plan.Changed: true, Receipt: not null } &&
                    projection.Plan!.ChangedSlots.Any(slot => slot.List == InventoryListType.Main) &&
                    projection.Plan.Before.AccountWallet.PremiumContracts.SequenceEqual(projection.Plan.After.AccountWallet.PremiumContracts) &&
                    projection.Plan.Before.StaminaUntil == projection.Plan.After.StaminaUntil &&
                    session.CanPublishInventory(projection.Receipt),
                    "在线网页开通后登记可发布的背包差量投影且不重复发1760/66，供客户端即时刷新称号期限");

                long expires2 = await BuyBlackDiamond(90);
                var titles2 = Titles(session.Selected!);
                TestCheck.That(expires2 == expires1 + 90L * 86400 && titles2.Length == 1 && titles2[0].Uid == titles1[0].Uid &&
                    titles2[0].ExpireTime == ExpectedSeconds(expires2), "网页续费90天：复用同一件称号，称号与会员时长同步叠加到120天");

                // 复刻截图场景：称号只剩90天，但账号黑钻已远大于90天；再续30天应与会员时长合并而不是只+30天。
                long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                session.CommitDevelopmentInventory("Sender", false, current =>
                {
                    var item = current.Inventory.Items.Single(row => row.Core.ItemId == MembershipTitleId);
                    var after = current.Inventory with
                    {
                        Items = current.Inventory.Items.Replace(item, item with { Core = item.Core with { ExpireTime = (int)(nowSeconds + 90L * 86400) } })
                    };
                    return new(true, 0, new InventoryPlan(current.Inventory, after, "test_drift"));
                }, "制造称号与黑钻时长偏差");
                long expires3 = await BuyBlackDiamond(30);
                var titles3 = Titles(session.Selected!);
                TestCheck.That(titles3.Length == 1 && titles3[0].ExpireTime == ExpectedSeconds(expires3) &&
                    Titles(f.Repository.LoadCharacter(owner, 0)) is [{ ExpireTime: var persisted3 }] && persisted3 == titles3[0].ExpireTime,
                    "称号90天/会员更长时不一致，网页再购30天：称号期限对齐合并到累计会员期限");

                var bookSlot = DfoServer.Game.Titles.TitleBookService.Slot(0, 0);
                session.CommitDevelopmentInventory("Sender", false, current =>
                {
                    var item = current.Inventory.Items.Single(row => row.Core.ItemId == MembershipTitleId);
                    var after = current.Inventory with { Items = current.Inventory.Items.Replace(item, item with { Position = bookSlot }) };
                    return new(true, 0, new InventoryPlan(current.Inventory, after, "test_move_to_title_book"));
                }, "把称号放入称号簿");
                long expires4 = await BuyBlackDiamond(30);
                var titles4 = Titles(session.Selected!);
                TestCheck.That(titles4 is { Length: 1 } && titles4[0].Position.List == InventoryListType.TitleGeneral &&
                    titles4[0].ExpireTime == ExpectedSeconds(expires4), "称号簿内的会员称号同样原地延长且只保留一件");

                // 离线（无在线会话）同一充值命令同样发放/延长称号。
                f.ReceiverOwner.Dispose();
                string offline = DevelopmentGm.Answer("recharge black-diamond 30", "receiver", f.Repository, f.Owners, _ => null,
                    items: resources.Items);
                TestCheck.That(offline.StartsWith("OK "), "离线recharge black-diamond返回OK: " + offline);
                using var receiverDoc = JsonDocument.Parse(offline[3..]);
                long receiverExpiry = receiverDoc.RootElement.GetProperty("blackDiamondExpiresAt").GetInt64();
                using (var receiverLease = f.Owners.Acquire("receiver", () => { }))
                {
                    var receiverTitles = Titles(f.Repository.LoadCharacter(receiverLease, 0));
                    TestCheck.That(receiverTitles is { Length: 1 } && receiverTitles[0].Core.ItemId == MembershipTitleId &&
                        receiverTitles[0].ExpireTime == ExpectedSeconds(receiverExpiry), "离线recharge black-diamond同样发放并对齐称号期限");
                }

                f.Integrity();
            }
            finally
            {
                stop.Cancel();
                try { await serverTask; } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
        Console.WriteLine($"PASS {TestCheck.Count - before} 充值网页黑钻与称号时长合并断言");
    }
}
