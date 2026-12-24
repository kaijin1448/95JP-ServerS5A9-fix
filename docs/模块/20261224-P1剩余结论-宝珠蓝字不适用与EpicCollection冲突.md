# 20261224 P1 剩余两项结论：宝珠蓝字（不适用）+ EpicCollection（与宝珠收集箱冲突，暂缓）

## 1. 宝珠蓝字（`New-EquipmentBeadBlueStats.py` / `New-WeaponBeadBlueStats.py`）——不适用

- 两份工具要改的目标是 `490015001`–`490015034` 宝珠卡与 `490018002` 等宝珠/武器宝珠物品（以及它们的 `orb` 物品、`[monster card id]` 链接、`[enchant table] [enchant index] [pvp]` 边界）。
- 实查本机现行 PVF（`<CLIENT_DIR>\Script.pvf`，sha `516bfaf8…`）：
  - `stackable/stackable.lst` 中 `490015001`、`490015004`、`490015021`、`490018002` 均 0 命中；`490015` 在 `stackable.lst` / `equipment.lst` 0 命中；`pvfprobe list 490015` 只命中无关文件名 `equipment/character/priest/avatar/hair/1490015.equ`。
  - 即 master 那份 PVF 里的这批宝珠卡在本 PVF 不存在。
- 且两份工具依赖上游审计导出（`classification.json` 的 `confirmedResourceGaps`、`full-field-data.json`、`stackable-paths.json`、`skill-names.json`、`source-exports` / `current-exports` dump），仓库内没有这些文件的生成器。
- 结论：不是“缺数据补一下”，是目标资源不在现行 PVF；暂不做。

## 2. EpicCollection（账号史诗收集 / 史诗收集箱）——与现行宝珠收集箱冲突，暂缓

- 它是 85/90/95 级三个永久「史诗收集箱」（185/147/245 件，原生 `NOTI1030` 发布亮格、`CMD1023` 选箱，存入/取出/续期拒绝；85 级每件四维 +2、90 级基础独立攻击 +3、95 级基础物理/魔法攻击各 +1），新建 `account_epic_collection` 表（master 迁移 218），按账号登记装备收录进度。
- **与现行宝珠收集箱直接冲突（master 实现即替换）**：
  - 使用同一「收集箱入口」的 box 1/2/3（`EpicCollectionCatalog.DisplayBoxFor` → 1/2/3；metadata `201–203`，`IsDisplayBox` 同样按 `CollectBoxCatalog` 的 box index/slot metadata 判定），与 `CollectBoxCatalog`/`CollectBoxProjection`/`character_collectbox_*` 共用同一套路径。
  - master 在启动（启用史诗箱时）运行 `ReturnLegacyCollectBoxes`：把 `character_collectbox_slots` 里所有宝珠实物按角色写信退回，然后清空 `character_collectbox_slots` / `character_collectbox_expirations` / `character_collectbox_state`（“旧活动箱退出显示”）；即把现行宝珠收集箱（含 Store 迁移 224 的「账号角色共享宝珠收集箱」）整体退役，不是共存。
  - 现行 PVF `localization/collectbox/collectboxinfo.etc` 只有 8 个宝珠/卡片收集箱（Index 1–8：SAO、生肖、三国志、猎龙者、兽人守护神、天命英雄、Re:零、使徒降临），`EpicCollectionCatalog.ValidateDisplayBoxes` 需要的三史诗箱（85/90/95 各一箱的槽位/metadata/条目）完全不存在；也没有对应 UI 图片与 185/147/245 件清单。即仅有代码无法加载。
- 结论：按 master 原样移植 = 用史诗箱替换宝珠箱并需另建一整套 PVF/客户端资源；若要保留宝珠收集，必须重新设计（避开 box 1–3/201–203 并改造 `CollectBoxCatalog` 共用路径），不属于直接移植。暂缓。
