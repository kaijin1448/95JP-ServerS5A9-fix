# 20261224 共通兑换券（CommonExchangeVouchers）适配接入与部署

口径：`servers5a9-master`（M）功能，按 `95JP-Store-main`（S）现有 `TownProjection` 架构适配（两边同名文件已分叉，不是照搬）。commit `462dc65`。

## 功能是什么

- 活动/活动商店里当兑换凭证的**账号共通材料**：PVF 中 `[stack in account common item inventory]` + `[attach type] [account]` 的 stackable（`ItemCatalog.AccountMaterials` 读为 `AccountMaterial.CommonInventory=true`），余额在 `AccountWallet`（list45 虚拟槽 + 45 实体槽共演 50 格）。
- M 的 `NpcShopCatalog.CommonExchangeMaterials` 收集「被非攻坚商店/交易名册当售价材料」的这类材料，作为 `commonBalanceMaterials` 传给 `TownProjection`，让它们即使不在活动页登记里，也按账号余额投影进 list45。

## 改动（`Server/DfoServer/`）

| 文件 | 改动 |
|---|---|
| `GameWorld/Items/NpcShopCatalog.cs` | 新 `CommonExchangeMaterials(ItemCatalog items)`：非攻坚 `Shops.Values` 商品 ∪ `Trading` 商品 → 去重 → `items.Get(id).ShopPrice.Materials` → `template.AccountMaterial is { CommonInventory: true }` → `FrozenSet<int>` |
| `Infrastructure/ItemResources.cs` | 新 `IReadOnlySet<int> CommonExchangeMaterials { get; }`；构造 `= Shops.CommonExchangeMaterials(Items)` |
| `Infrastructure/ServerRuntime.cs` | `commonBalanceMaterials = itemResources.CommonExchangeMaterials.ToHashSet()`；并 `serverItemRules.AccountRefills` 中 `AccountMaterial is { CommonInventory: true }` 的 itemId；`ToFrozenSet()` 传 `TownProjection(..., commonBalanceMaterials: …)` |
| `Network/Projection/TownProjection.cs` | 构造参数 `IReadOnlySet<int>? commonBalanceMaterials = null`；`AccountMaterialsAsync`：**44（RaidList）块先发、45（AccountCommon）块后发**（保持 Store 既有帧序）；45 无 before 走 `SpecialFull`；有 before 时槽集合相同走 `Changes`（1681/14），槽集合变化发 list45 全量 `13`（`account_common_inventory_resync`） |
| `Network/Projection/TownProjection.ActivityCalendar.cs` | 新 `CommonInventoryMaterialIds(reserved, inventory, wallet)`；`SpecialFull`（list45）→ `CommonFull`；`CalendarItemsAsync` 的 CommonList 用 `CommonInventoryMaterialIds(CalendarCommonIds(ids), …)`；`SyncCommonCalendarSlotsAsync` 接 resync/Changes |
| `SelfTests/Tcp/ShopTcpTests.CommonExchangeVouchers.cs`（新） | 组 `common-exchange-vouchers`：8 断言 |
| `SelfTests/Tcp/TcpRegressionTests.cs` | 注册 `("common-exchange-vouchers", CommonExchangeVoucherTcpTests.CommonExchangeVouchersAsync)` |

`CommonInventoryMaterialIds` 语义（同 M）：
- `reserved`（活动页登记的 common 材料，按登记序）在前；再追加 `wallet.Materials` 中 `Balance > 0`、在 `commonBalanceMaterials` 内、未被 `reserved` 占用者 → 按 itemId 升序 → 取 `free = 50 − reserved.Length − 45 实体槽数`；`free <= 0` 或集合为空/钱包空时返回 `reserved`。
- 零余额不占槽；`ActivityCalendarItemPackets.VirtualSlots` 容量校验不越界。

## 现 PVF 事实（已核）

- 28 个 `[stack in account common item inventory]` 材料（490011423…490014159）；其中 `490013716/490013717` 在 `ItemCatalog.ReadAccountMaterial` 返回 null（星河实体），不进集合 → 有效 26 个。
- 被 20+ 个 `itemshop/*.shp` 当 `[need material]`：`chn_folk_legends.shp`(490011590)、`chn_fatigue_shop_new.shp`(490011740)、`dungeonpvp_shop*.shp`(490011834)、`chn_2019_find_summer.shp`/`chn_2019_summer_fight.shp`/`chn_2019_summer_snorkling.shp`(490011853/490011993/490012052)、`chn_2019_zhongqiujie.shp`(490012480)、`chn_event_hellevent.shp`(490012801)、`chn_event_1031_mh.shp`(490013085)、`400000090_dnfaos_shop.shp`(490013247)、`chn_relic_play_*.shp`(490013308)、`event_npc_am_*.shp`(490013319)、`chn_snowman_priest_item.shp`(490013659)、`chn_monstercolosseum_item.shp`(490013680/490013686/490013951)、`400000099_npc400001108_chn_event.shp`(490013717/490014159)、`chn_relaxation.shp`(490013734) 等。
- master 测试用 ID（490711733/490712695/490711752/商铺 1212/npc 20045 等）现 PVF 没有，已改为现 PVF ID。

## 测试与验证

- `dotnet build ServerS5A9.slnx -c Release`：**0 警告 0 错误**
- `dotnet run --project Tools/ArchitectureCheck/ArchitectureCheck.csproj -c Release --no-build`：**PASS 21**
- `--pvf-path <CLIENT_DIR>\Script.pvf --selftest-tcp common-exchange-vouchers,endless-adventure`：**PASS 130（8 + 122）**，`git diff --check` 通过
  - `common-exchange-vouchers`（8）：集合含 490011590/490011740/490011834；不含 490013716/490013717/10308807；`SpecialFull` list45 按 id 升序槽（0=490011590×20、1=490011740×300）；`CalendarItemsAsync` list45 追加非活动页共通券余额；消费 300→100 发 1681 静默差量（45 槽 100）；→0 发 list45 全量 `13` resync（仅剩 490011590×20）。
  - `endless-adventure`（122）：含既有 `ActivityCalendarItemTests` 全部断言（帧序 `[563,1681(44),14(45),1460,1461]`、关闭活动清空、星河 490013716 实体槽 + 虚拟槽联动、谋略战等）。

## 部署（VPS <SERVER_IP>）

- 整合源 `<LOCAL_TEMP_DIR>\deploy-src`：拷贝 6 个生产/测试文件（`NpcShopCatalog`、`ItemResources`、`TownProjection`、`TownProjection.ActivityCalendar`、两个测试文件）；`ServerRuntime.cs` 手工并入（`using System.Collections.Frozen;` + `commonBalanceMaterials` 块 + `TownProjection(..., log: log, commonBalanceMaterials: commonBalanceMaterials.ToFrozenSet())`；保留 RSFeatures 的 `NativeChannel(…, repository, …ActivenessService…)` 补丁）。
- 构建 0 警 0 错；新 `DfoServer.dll` 43,433,472 B，sha256 **`af9909ab2ec06010518c4d13b31a2b6ecbed01271d8fb18cbe94c27b35f10ba2`**（`DfoServer.pdb` `b372958d…`）；`PvfLib.dll` 未变 `2f59e4c2…` 未重装。
- 备份 `/opt/s5a9/app/runtime.bak-voucher-20261224`；17:02:35 CST `systemctl start s5a9`；17:02:45 `Database schema: v226 (OK)`；active；23100/23101/23105/23102/23103/23160 六端口 LISTEN；staging 已清理。
- 回滚：`systemctl stop s5a9 && cp -a /opt/s5a9/app/runtime.bak-voucher-20261224/. /opt/s5a9/app/runtime/ && systemctl start s5a9`。

## 行为差异与未验证

- `AccountMaterialsAsync` 在无活动日历且钱包无共通券时，`before == null` 现在也会发一次 list45 全量（`InventoryPackets.SpecialFull` 回退；旧版不发）；有 before 时若槽集合不变走 `Changes`（空集合不发帧）。`endless-adventure` 已覆盖，实机仍需看选角进入无异常。
- `ServerRuntime` 并入 `AccountRefills` 时用 `Items.Get(id)`（master 用 `TryGet`）；`AccountRefills` 的 itemId 必须存在于 `ItemCatalog`，否则启动即抛（当前 PVF 启动通过）。
- 未验证：实机客户端活动商店 list45 槽显示与用共通兑换券扣费；未单独构造「45 实体槽已占前 N 槽」时的投影用例（worker 自报 UNVERIFIED）。
- 仍余功能类：礼包战斗套 = 不适用（现 PVF 无该批「(战斗)」礼盒/商品，498510401–498510415 仅出现在 index hash 文本）。
