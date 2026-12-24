using DfoServer.Development;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Mailbox;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class InternalAvatarDisplayTests
{
    public static void RunCore()
    {
        int checks = Count;
        for (int id = 498510400; id <= 498510416; id++)
            That(ItemTemplate.IsGrantForbiddenId(id) == (id is >= 498510401 and <= 498510415),
                "退役战斗皮肤的授予边界 " + id);
        That(ItemTemplate.IsGrantForbiddenId(2786927) && !RetiredResourceItems.ForbidsBoxUse(2786927),
            "禁止新增不等于禁用所有存量");

        const int parent = 490005505;
        foreach (int id in new[] { 10157827, 10161162, 10305352, 10305357, 10307616, 10307621, 490005511, 490008047, 490011316, parent })
        {
            var template = new ItemTemplate(id, ItemKind.Consumable, 0, 0, 0, 99, 0, 0, 0, "", 0, 0, "测试盒");
            var source = new InventoryItem(1001, new(InventoryListType.Main, 0), new(id, template.Kind, 3));
            var actor = new Character(1, 0, "RetiredBox", 1, new(38, 1, 450, 234, 0), null)
            { Level = 95, Inventory = new([source]) };
            That(template.IsGrantForbidden == (id != parent), "退役盒禁止发放，混合父盒保留 " + id);
            That(template.AllowsActivation(actor.Level, actor.Job) &&
                InventoryAvatarPackageService.SourceEligible(actor, source, template) == (id == parent),
                "旧盒消费前拒绝，不影响混合父盒 " + id);
        }
        VerifyGrantPaths();
        Console.WriteLine($"PASS {Count - checks} 退役道具授予与旧盒资格断言");
    }

    static void VerifyGrantPaths()
    {
        var actor = new Character(1, 0, "RetiredGrant", 1, new(38, 1, 450, 234, 0), null)
        { Level = 95, Inventory = InventorySnapshot.Empty };
        var catalog = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
        var limits = new GoldLimitCatalog("[gold limit from level]\n0 400000000\n[/gold limit from level]");
        var pieces = new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]");
        var template = new ItemTemplate(498510401, ItemKind.Equipment, 4, 1, 10, 1, 0, 0, 0, "[free]", 0, 0, "测试皮肤");
        for (int id = 497900000; id <= 497900055; id++)
        {
            bool reserved = id is >= 497900001 and <= 497900054;
            var renamed = template with { Id = id, Kind = ItemKind.Consumable, Name = "普通道具" };
            That(ItemTemplate.IsGrantForbiddenId(id) == reserved && renamed.IsGrantForbidden == reserved,
                "内部显示模板按保留编号禁止发放，不依赖名称或类型 " + id);
        }
        string root = Directory.CreateTempSubdirectory("gm-avatar-display-").FullName;
        try
        {
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var owners = new AccountOwners();
            using var owner = owners.Acquire("internal-avatar", () => { });
            var room = new Location(0, 0, 100, 100);
            repository.Create(owner, new("AvatarGuard", room, room));
            var mail = new MailboxService(repository, catalog, limits, pieces);
            foreach (int id in new[] { 497900001, 497900054 })
            {
                string answer = DevelopmentGm.Answer($"item AvatarGuard {id} 1", owner.Account, repository, owners,
                    _ => null, mailbox: mail, items: catalog);
                That(answer == "ERR 内部显示模板不能发放为实际道具", "GM 邮件在查找道具定义前拒绝内部模板 " + id);
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        var reward = new InventoryReward(template.Id, 1);
        var item = new InventoryItem(1001, new(InventoryListType.Main, 0), new(template.Id, template.Kind, 1));
        That(InventoryRewardGrantService.GrantDefinitionError(template, reward) == 19, "退役物品定义不可发放");
        That(InventoryRewardGrantService.TryGrantBatch(actor, [reward], catalog, limits, pieces)
            is { Accepted: false, Error: 19, Plan: null }, "缺失定义的退役奖励在查询前拒绝整批发放");
        That(InventoryRewardGrantService.TryGrantDirectItems(actor, [reward], catalog)
            is { Accepted: false, Error: 19, Plan: null }, "直接发放退役道具不依赖资源定义");
        That(MailboxService.TransferError(item, template, false, 0) == MailboxError.InvalidAttachment,
            "退役道具即使可交易也不能邮寄");
        foreach (int id in new[] { 401580312, 401500535 })
            That(!ItemTemplate.IsGrantForbiddenId(id), "正常神器克隆皮肤与武器不受影响 " + id);
    }
}
