# 20261224 tools 接入 + PvfLib 对齐（含交易限制后声明覆盖修正）

- 提交：`7b60635`。
- 依据：`servers5a9-master/Tools/` 与 `servers5a9-master/Tools/PvfLib`（只读参考）；此前二次评估「参考资料」段。

## 接入的目录（`95JP-Store-main/Tools/`，复制时排除 bin/obj）
- `PvfAudit`（11 文件：dump/scan/encoding-scan/pools/catalog/token-find/apply/compare/verify-encoding/selftest）
- `PvfLib.Tests`（40 文件）
- `PvfPatches`（37 文件：PVF 补丁脚本 + delta md/json）
- `PvfUtility95Compat`（6 文件：pvfUtility 95 兼容补丁器 patcher + regression + repack_bundle）
- `ServerLauncher`（6 文件）
- `EpicCollection`（3 个 PVF 生成脚本）
- `AntonRaidShopResourcePatch`(9)、`BasicMasteryResourcePatch`(3)、`FiendwarResourcePatch`(7)、`MonsterMockBattleResourcePatch`(4)
- **未接入**：`SupportApcResourcePatch` / `SupportApcResourcePatch.Tests`（master 自身源码编不过：`accountBuffs` 未定义 CS0103、`Action` 无同名参数 CS1739；且该资源此前评估为暂不适用）；master 根目录 42 个 dev 流程脚本（Check-Repository、Publish-Release、Development*.ps1 等）、`Tools/Tests`（配 dev 脚本的测试）未搬。
- `ServerS5A9.slnx` 新增 `Tools/PvfLib.Tests/PvfLib.Tests.csproj`、`Tools/PvfAudit/PvfAudit.csproj`；其余独立工具不在 slnx（单独 csproj 构建）。

## PvfLib 对齐（Store 原本缺 master 的本地化与交易限制修正）
- 新增 `Tools/PvfLib/Localization/PvfStringReference.cs`、`PvfStringResolver.cs`、`PvfStringTable.cs`
- `PvfArchive.cs`：`localization` 字段、`ReadText` 走 `localized` 解码、`ResolveTokenString(PvfToken)`（type 8 才走本地化表，普通 type 6 保持字面）、`ResolveLocalizedString(int)`
- `PvfReadOptions.cs`：`StringTableCacheBytes`（默认 128MB）、`LocalizationRegistryPath`（`n_string.lst`）、`LocalizationLoadListPath`（`tagstringcache.etc`）及 Validate 校验
- `Scripting/PvfTokenDecoder.cs`：`Text(..., Func<int,string> localized)`，新增 `case 8` 输出 `` `本地化文本` ``
- `Creatures/CreatureFile.cs`：`Parse(..., Func<PvfToken,string>? resolveText = null)`，`Name` 接受 `Type: 6 or 8`
- `Models/StackableTradeLimitDeclaration.cs`：**行为修正**——Store 原为「`[trade limit]` 声明必须恰好一条，否则返回 null（丢交易限制）」，改为 master 的「取最后一条声明，末项无效不回退旧值」（`Docs/模块/背包与装备.md`：`[trade limit]` 按脚本顺序由最后一条声明覆盖先前声明）
- README 未搬（保持 Store 版本）。

## 测试夹具顺带修复
- `SelfTests/SessionPlanningTests.cs` `SeedDeletionGraph` 补 4 张表的夹具行（既有 `Deletion` 第 2 条断言 `PrivateRows(id).All(value => value > 0)` 失败的原因，与本次改动无关）：`character_tutorial_read_flags`（第 3 项片 12 遗留）、`character_dazzlement_tower_progress`、`character_dazzlement_tower_clears`、`character_dungeon_best_clear_times`。

## 验证（复核）
- `dotnet build ServerS5A9.slnx -c Release`：0 警告 0 错误
- `dotnet run --project Tools/PvfLib.Tests/PvfLib.Tests.csproj -c Release --no-build`：**PASS 8275**（复核）
- `Tools/ArchitectureCheck`：PASS 21；`git diff --check` 通过
- `SessionPlanningTests.Deletion` / `DeletionCapacity` / `DeletionRosterMapping` 通过（复核）
- 交易限制回归 + 服务端拍卖/宠物/仓库/邮件/PVF 兼容测试共 3446 条通过（worker 报告）
- 独立 csproj 构建：FiendwarResourcePatch、MonsterMockBattleResourcePatch、ServerLauncher、PvfUtility95Compat/regression、PvfUtility95Compat/patcher（需指定 Mono.Cecil 0.11.6）通过；SupportApc 两项未接入

## 许可提示
- `servers5a9-master` 的 LICENSE 为 AGPL-3.0-only，Store 的 `LICENSE.md` 为 GPLv3 且 `THIRD-PARTY.md` 注明「原源码快照未提供全库 LICENSE；仓库管理员需自行明确整体授权范围」。接入的 Tools 与 PvfLib 改动来自同一上游血统；若要公开发布，需要单独核对 AGPL/GPL 兼容与署名（当前只是本地仓库、未 push）。
