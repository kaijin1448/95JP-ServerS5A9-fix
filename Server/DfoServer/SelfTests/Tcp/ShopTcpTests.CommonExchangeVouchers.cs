using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Session;
using DfoServer.Network;
using DfoServer.Network.Protocol;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class CommonExchangeVoucherTcpTests
{
    internal static async Task CommonExchangeVouchersAsync(ServerOptions options, string root, TcpTestResources resources)
    {
        const int lowerVoucher = 490011590, coin = 490011740, other = 10308807;
        var materials = resources.ItemResources.CommonExchangeMaterials;
        That(materials.Contains(490011590), "folk legends voucher missing from common exchange materials");
        That(materials.Contains(coin), "fatigue shop voucher missing from common exchange materials");
        That(materials.Contains(490011834), "dungeon pvp voucher missing from common exchange materials");
        That(!materials.Contains(490013716) && !materials.Contains(490013717) && !materials.Contains(other),
            "star river and raid-only materials must not enter common exchange materials");
        string db = Path.Combine(Path.GetTempPath(), "common-voucher-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var repository = new CharacterRepository(db);
            var owners = new AccountOwners();
            using var account = owners.Acquire("common-voucher", () => { });
            var character = repository.Create(account, new("VoucherA", resources.Towns.Room, resources.Towns.InitialReturn));
            repository.CommitInventory(account, character, new(character.Inventory, character.Inventory with
                { AccountWallet = character.Inventory.AccountWallet.SetMaterial(coin, new(300)).SetMaterial(lowerVoucher, new(20)) }, "fixture_common_voucher"));
            var session = new GameSession(repository, resources.Towns, account);
            session.Select(character.Slot); session.MarkReady();
            using var stop = new CancellationTokenSource(); using var stream = new MemoryStream();
            List<(ushort Opcode, byte[] Body)> frames = [];
            await using var sender = new GameConnectionSender(account, stream, stop, 0,
                (_, op, _, body, _) => frames.Add((op, body.ToArray())));
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), account, session, sender);
            var town = new TownProjection(resources.Towns, new CharacterStatComputer(resources.Characters), null,
                resources.ItemResources.EpicPieces, items: resources.ItemResources.Items,
                commonBalanceMaterials: materials);
            var inv = session.Selected!.Inventory;
            byte[] full = town.SpecialFull(context, inv, DfoServer.Game.Inventory.Models.InventoryListType.AccountCommon);
            That(full[0] == 45 && U16(full, 1) == 2 && U16(full, 3) == 0 &&
                U32(full, 5) == lowerVoucher && U32(full, 9) == 20 && U16(full, 126) == 1 &&
                U32(full, 128) == coin && U32(full, 132) == 300,
                "SpecialFull sorts common vouchers by id into consecutive list45 slots with absolute balances");
            var page = EndlessAdventurePackets.Page() with { ShowItemIds = [other] };
            await town.CalendarItemsAsync(context, [page]);
            That(frames.Any(row => row.Opcode == 13 && row.Body is [45, ..] && U16(row.Body, 1) == 2 &&
                U32(row.Body, 128) == coin && U32(row.Body, 132) == 300),
                "calendar list45 appends non-calendar common voucher balance after lower-id voucher");
            frames.Clear();
            var decrease = session.PlanAndCommitInventory(c => new(true, 0, new(c.Inventory, c.Inventory with
                { AccountWallet = c.Inventory.AccountWallet.SetMaterial(coin, new(100)) }, "fixture_common_voucher_spend")));
            var receipt = decrease.Receipt!;
            await town.AccountMaterialsAsync(context, receipt.Character, decrease.Plan!.Before.AccountWallet,
                () => session.CanPublishInventory(receipt), decrease.Plan.Before);
            That(frames.Any(row => row.Opcode == 1681 && row.Body is [45, ..] && U32(row.Body, 5) == coin && U32(row.Body, 9) == 100),
                "decrease with stable slot set emits silent list45 delta with absolute balance 100");
            frames.Clear();
            var remove = session.PlanAndCommitInventory(c => new(true, 0, new(c.Inventory, c.Inventory with
                { AccountWallet = c.Inventory.AccountWallet.SetMaterial(coin, new(0)) }, "fixture_common_voucher_empty")));
            var removed = remove.Receipt!;
            await town.AccountMaterialsAsync(context, removed.Character, remove.Plan!.Before.AccountWallet,
                () => session.CanPublishInventory(removed), remove.Plan.Before);
            That(frames.Any(row => row.Opcode == 13 && row.Body is [45, ..] && U16(row.Body, 1) == 1 &&
                U32(row.Body, 5) == lowerVoucher && U32(row.Body, 9) == 20),
                "when one virtual voucher disappears, list45 resyncs with the remaining material");
        }
        finally { TestFiles.DeleteFile(db); }
    }
}
