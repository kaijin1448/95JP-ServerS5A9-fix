using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network.Parsers.Inventory;
using PvfLib;
using DfoServer.Game.Accounts;
using DfoServer.Game.Session;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

internal static class CashShopPackageProbeTests
{
    sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    public static void Run(string path)
    {
        using var archive = PvfArchive.Open(path);
        var r = new ItemResources(archive);
        var shop = r.CashShop;
        var offer = BattlePassDeluxePurchase.Resolve(shop);
        Console.WriteLine($"105660 item={shop.Product(105660)?.ItemId} resolved={offer?.CommodityId.ToString() ?? "null"}");
        var towns = TownCatalog.Load(archive);
        var (policy, now) = BattlePassMissionTests.AckFixturePolicy("probe-shop");
        var clock = new Clock(now);
        var root = Path.Combine(Path.GetTempPath(), "opencode", "shop-105660");
        Directory.CreateDirectory(root);
        InventoryCashShopService Service(CashShopProduct? deluxe) => new(r.Items, shop, r.GoldLimits, r.EpicPieces,
            r.Cargo, contracts: r.Contracts, avatars: r.AvatarPackages, deluxeOffer: deluxe, packages: r.Boosters, clock: clock);
        var cash = Service(offer);
        var point = new Location(38, 1, 450, 234, 0);
        var c = new Character(1, 0, "Probe", 1, point, point) { Level = 95 };
        c = c with { Inventory = CurrencyWallet.Set(c.Inventory, CurrencyKind.Cera, 50000) };
        foreach (var hex in new[] { "BC", "BB" })
        {
            var req = CashShopRequests.Buy(Convert.FromHexString($"0000010000FFFF{hex}9C01000000000000000000"));
            int id = req.Items.Single().CommodityId;
            var p = shop.Product(id)!;
            var t = r.Items.Get(p.ItemId);
            Console.WriteLine($"{id} item={p.ItemId} count={p.Count} section={p.Section} prices={p.CeraPrice}/{p.GoldPrice}/{p.OtherPrice} mileage={p.IsMileage} only={shop.Mileage.CeraOnly.Contains(p.ItemId)} bonus={shop.Bonus(id).Count} recognized={r.Contracts.Recognizes(p.ItemId)} premium={t.IsPremiumService} effect={t.HasAcquisitionEffect} cert={BattlePassCertificatePurchase.Contains(req)} deluxe={BattlePassDeluxePurchase.Contains(req,offer)}");
            void Print(string name, InventoryResult result) => Console.WriteLine($"{id} {name} accepted={result.Accepted} Code(Error)={result.Error} RejectReason=[{result.RejectReason}] balance={ (result.Plan is {} plan ? CurrencyWallet.Get(plan.After,CurrencyKind.Cera) : 50000) }");
            Console.WriteLine($"stack={t.StackableType} acquisitionNull={t.AcquisitionContract is null}");
            Print("standalone grant", InventoryRewardGrantService.TryGrantBatch(c, [new(p.ItemId, 1)], r.Items, r.GoldLimits, r.EpicPieces, now, contracts: r.Contracts, allowOverflowMail: true));
            var plain = cash.Buy(c, req, out var receipt, now);
            Print("Buy", plain);
            Console.WriteLine($"plain receipt={receipt is not null} plan={plain.Plan is not null}");
            var special = id == 105659 ? cash.BuyBattlePassCertificate(c, req, out receipt, now)
                : Service(p).BuyBattlePassDeluxe(c, req, out receipt, now);
            Print(id == 105659 ? "certificate" : "forced-offer", special);
            Console.WriteLine($"receipt={receipt?.Products.Single().ItemId} before={special.Plan?.Before.Items.Length} after={special.Plan?.After.Items.Length} positions=[{string.Join(',', special.Plan!.After.Items.Where(i => i.Core.ItemId == p.ItemId).Select(i => i.Position))}] overflow={special.Plan.OverflowItems.Length}");
            foreach (var svc in id == 105660 ? new[] { cash, Service(p) } : new[] { cash })
            {
                var repo = new CharacterRepository(Path.Combine(root, $"probe-{Guid.NewGuid():N}.db"));
                repo.ConfigureBattlePassMissions(policy);
                var owners = new AccountOwners();
                using var owner = owners.Acquire("shop-probe", () => { });
                var created = repo.Create(owner, new NewCharacter("ShopProbe", towns.Room, towns.InitialReturn) { Level = 95, AcceptedStoryLevel = 95 });
                InventoryService.Commit(repo, owner, created, new CurrencyService(r.GoldLimits).Grant(created, CurrencyKind.Cera, 50000));
                var session = new GameSession(repo, towns, owner, timeProvider: clock);
                session.Select(0); session.MarkReady();
                var before = repo.ReadBattlePassMissions(owner, now)!.Season;
                var result = session.BuyCashShop(req, svc, null, out receipt, out _, out var commit);
                var after = repo.ReadBattlePassMissions(owner, now)!.Season;
                var inv = session.Selected!.Inventory;
                Console.WriteLine($"session {id} forced={svc != cash} code={result.Error} reason=[{result.RejectReason}] receipt={receipt?.Products.Single().ItemId} committed={commit != null} pass={before.PassType}->{after.PassType} xp={after.TotalExperience} cera={CurrencyWallet.Get(inv,CurrencyKind.Cera)} items={inv.Items.Count(i => i.Core.ItemId == p.ItemId)} overflow={result.Plan?.OverflowItems.Length}");
            }
            if (!plain.Accepted && plain.Error == 17 && special.Accepted && t.IsPremiumService && !t.HasAcquisitionEffect && !r.Contracts.Recognizes(p.ItemId))
                Console.WriteLine($"{id} differential: InventoryCashShopService.cs:541 false -> 246 Reject(17); special -> 517");
        }
    }
}
