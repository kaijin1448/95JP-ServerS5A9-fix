# 20261224 部署记录：服务端 P0 + RSFeatures 整合构建上线 VPS

目标：把 `95JP-Store-main` 的服务端 P0 移植（commit `4792bb4`）部署到 `<SERVER_IP>`（`/opt/s5a9/app`，systemd `s5a9`）。最终已上线并重启成功。

## 1. 第一次尝试失败与回滚

- 直接用 `95JP-Store-main@4792bb4` 的 `dotnet build ServerS5A9.slnx -c Release` 产物替换 `.95jp-runtime/DfoServer.dll` 后启动失败：
  `Server failed at Database initialization: System.IO.InvalidDataException: 数据库版本 226 不在当前支持范围 1–224`
- 立即回滚（旧 `DfoServer.dll 3ed40aa9…`、`PvfLib.dll 820109fa…`、旧 `Script.pvf 985769e9…`）并 `systemctl start s5a9`，服务恢复 `Database schema: v226 (OK)`。
- 原因：线上服务端不是裸 `95JP-Store-main`，而是「`95JP-Store-main` 基座 + `插件/RSFeatures/server` 接入补丁」的整合构建（线上 `game.db` 为 v226，多出 `account_stats_daily`/`account_stats_receipts`/`character_daily_activity` 等表，且有 RSFeatures 数据：`account_stats_daily` 21 行、`character_daily_activity` 1 行；`retired_accounts` 为旧版遗留空表）。本地主仓的 RSFeatures 以 `插件/RSFeatures/` 单独交付，未打进 `Server/DfoServer`。

## 2. 整合构建（临时目录 `deploy-src`，主仓保持干净）

基线：`95JP-Store-main@4792bb4`（含服务端 P0 四项）。在临时副本上做：

1. 复制 `插件/RSFeatures/server/new/Server/DfoServer/` 下 9 个新文件到 `Server/DfoServer/`（AccountStats/Activeness 及 2 个自测）。
2. 把 `插件/RSFeatures/server/integration.patch` 从 CRLF 转 LF 后 `git apply`（`--exclude=Server/DfoServer/Persistence/SqliteMigrations.cs`，该 hunk 因基座已到 224 冲突）：改了 `NativeChannel.cs`、`ServerRuntime.cs`、`CharacterRepository.{DungeonOwner,Fatigue,Growth,Settlement,Inventory,AntonRaidLifecycle,LukeRaidLifecycle}.cs`、`Sqlite/game_schema.sql`、`SelfTests/SelfTestRunner.cs`。
3. `Persistence/SqliteMigrations.cs`：在 224 后按连续编号补两迁移（对应 RSFeatures 原 221/222）：
   - `new(225, "账号统计独立账本", (db, tx) => Execute(db, tx, CharacterRepository.AccountStatsSchema))`
   - `new(226, "每日活跃度状态", (db, tx) => Execute(db, tx, CharacterRepository.ActivenessSchema))`
4. 兼容当前基座：`Game/Dungeons/DungeonEntryPlan.cs` 增加 `public bool IsCrackOfDimension { get; init; }` 并在构建入口 `IsCrackOfDimension = definition.IsCrackOfDimension,`（RSFeatures 的 `CharacterRepository.Activity.cs` 用旧基座的 `entry.IsCrackOfDimension`；当前基座只在 `DungeonDefinition` 上有该属性；语义即 dgn `[crack of dimension dungeon]` 标记）。
5. 构建与自测（临时副本 Release）：`dotnet build ServerS5A9.slnx -c Release` 0 警告 0 错误；ArchitectureCheck 21 条通过；`AccountStatsTests` 30 条、`ActivenessTests` 14 条通过；P0 的 `DungeonEntryCostTests` 71、`CreatureResourceSafetyTests` 2、`EpicRoad2019HiddenBossDropTests` 32 条通过。
6. DB 兼容冒烟：复制线上 `game.db`（v226）到本机临时 data 目录启动该构建 → `Database schema: v226 (OK)`，正常监听并写 `ready.json`。

## 3. 部署内容与线上验证

上传到 `/opt/s5a9/app/.deploy-20261224`（校验哈希）→ 停 `s5a9` → 备份旧版到：
- `/opt/s5a9/app/runtime.bak-p0live-20261224`
- `/opt/s5a9/app/Data/Pvf/Script.pvf.bak-p0live-20261224`

安装并启动后线上文件：

| 文件 | 大小 | sha256 |
|---|---|---|
| `/opt/s5a9/app/runtime/DfoServer.dll` | 43,175,424 | `024246d80c51f6f6451b4ca1c3c4b71f57fefeedf9c44c0468f556a3cfc07d9a` |
| `/opt/s5a9/app/runtime/PvfLib.dll` | 440,320 | `6841ca8765e0918cd850a2005a288492967daeb12cdf66cf92da03d3b53dbe9a` |
| `/opt/s5a9/app/runtime/PvfLib.pdb` | 105,260 | `fdab6e511d05aa8c2d204328abf686b3e78e6b56a05b257bf7c6cdc364187d7f` |
| `/opt/s5a9/app/Data/Pvf/Script.pvf` | 168,502,487 | `a8387ee66c239d161d6e06f085e36a7445c546327538379d33fa1e1e399d75a3` |

（`Data/Pvf/Script.pvf` 与客户端 `<CLIENT_DIR>\Script.pvf` 同一文件，含 12-23/12-24 全部 PVF 修复：安徒恩商店 5 页 33 件、10096296 STK、七槽 xui、烟雾路径、哈林 mob、冰牢、厄伽勒白名单。）

验证（08:57 CST 起）：
- `systemctl is-active s5a9` → `active`；MainPID `4140657`。
- 日志：`Database schema: v226 (OK)`；监听 `23100`（频道）、`23101`（游戏）、`23105`（Native）、`23102`（GM 控制 127.0.0.1）、`23103`（GM Web）、`23110`（频道入口基址）、`23160`（充值/网页）、UDP 团队中转 `23200–23263`；无 error/fail/exception 行。
- 线上 staging 目录与重复旧备份已清理；回滚：停服务 → 用 `.bak-p0live-20261224` 恢复 runtime 与 PVF → 启动。

## 4. 备注

- 本地主仓未提交 RSFeatures 整合（保持 `插件/RSFeatures/` 独立交付形态）；下次部署需按第 2 节重新做整合构建（或把整合步骤收成脚本）。
- 未实测游戏内按钮/数据（账号统计、每日活跃度、失落之地晶石、史诗之路隐藏 Boss 等），仅验证启动、DB、监听与自测；实机验收另做。
