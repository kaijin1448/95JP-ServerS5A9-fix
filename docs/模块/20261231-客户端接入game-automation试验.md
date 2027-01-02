# 客户端接入 game-automation 试验

2026-12-31 评估。Framework Mock 和独立知识包查询可用，CLI 知识同步未通。95JP 隔离副本能到选角界面，但现成 S5A3 驱动没有建立会话，未完成实机业务回归。

## 背景

评估 DogDogWoW 的三个开源项目能否用于 95JP（服务端 S5A9）回归测试。三个仓库均为 `AGPL-3.0-only`，本次在 `<LOCAL_TEMP_DIR>/dnf-auto-try` 独立环境安装 [game-automation-framework](https://github.com/DogDogWoW/game-automation-framework) 0.2.0、[automation-knowledge-system](https://github.com/DogDogWoW/automation-knowledge-system) 1.3.0 和 [game-client-driver](https://github.com/DogDogWoW/game-client-driver) 2.0.0。

## Mock 验证

- `game-automation init` 创建默认 mock 项目。`sync` 返回 driver 2.0.0、`status=verified`，协议为 `framework_api 1.0`、`agent_api 1.2`、`driver_api 1.1`、`dnf_contracts 1.0`。
- `start` 后，`list_targets` 仅列出 `mock`，`build=fixture-v1`、`control_state=available`。`doctor` 显示 driver 和 runtime 均为 `running`，sessions 为 `\\.\pipe\game-driver-12284`，`status=verified`。
- `get_capabilities` 首次报 `TARGET_NOT_FOUND`，原因未确定。通过 `--request -` 传入 target 后成功，behaviors 仅有 `move.to 1.0`。最后已执行 `stop`。

## 知识包验证

本机执行 `sync --with knowledge` 报 `management_urlerror: <urlopen error [SSL: UNEXPECTED_EOF_WHILE_READING]>`。CLI 的 `knowledge list` 和 `knowledge search` 因缺少 `.automation\state\knowledge.json` 失败。

改用独立 Python 知识引擎，以 `BUNDLED` 和 `KnowledgeEngine` 在 `TemporaryDirectory` 中执行 `rebuild`。搜索“个人金库”返回 `total=12`，其中命中 `dnf.s9a5.inventory`（`package_id=game.dnf`，`package_version=1.2.2`），摘要为“个人金库与背包需要分别读取。”这只验证了知识包检索，未验证 95JP 的金库行为。

## 客户端接入条件

`E:\95JP联机包-20261219\95JP\ARAD.exe` 为 PE32 x86，107,016,192 字节，文件版本 `6.3.7.24`。`95JP.dll` 含 `SPV1` 字符串，导出 `ClientPatchGetGameNativeApi`、`ClientPatchGetGameNativeInstallState`、`ClientPatchGetXuiHostApi`、`ClientPatchPluginHostVersion` 等。`GameNative.ini` 仅有 `[GameNative]` 下的 `Enabled=1`。

Framework 0.2.0 的 `compatibility.py` 只登记 `mock`、`signal-garden`、`s9a5`，`init` 不接受 `s5a3`。Driver v2.0.0 Releases 提供 `driver-s5a3-windows-x86.zip`，其 `adapter.json` 声明 `id=s5a3`、`platform=windows-x86`、`host=ClientPatchPlugin (SPV1)`、`plugin=driver_s5a3.dll`、`client_build=public-ip-jsnapdub-x86`。上游源码标注“轻装上阵” `public-ip-jsnapdub-x86`，与 95JP 构建标识不同。未在该标称构建上实机验证。

## 隔离副本实测

用 `robocopy` 复制约 21 GiB 到 `E:\95JP-driver-test\95JP`。仅修改副本，原目录未动。两次测试的 `game-driverctl sessions` 始终返回 `{"ok":true,"result":{"endpoints":[]}}`。

- 在副本 `client.ini` 追加 `[Plugins]` 段和 `Plugin0=plugin\driver_s5a3.dll`，放入 `plugin\driver_s5a3.dll`。提权启动副本 `95JP-online.exe`，使用已存账号点击“启动游戏”后到达选角界面。32 位模块表中没有 `driver_s5a3.dll`，`GameNative.log` 没有加载或拒绝记录，启动日志有 `plugins_complete error=0 detail=6`。
- 临时用 `driver_s5a3.dll` 替换副本的 `AutoFire.dll`。ARAD 仍能到选角界面，驱动 DLL 未驻留。测试后已恢复 `AutoFire.dll`，SHA-256 与原件一致（`c184fbfa…c1c23`）。

## 原因

静态反汇编显示，`95JP.dll` 在 `client.ini` 的 `[ClientModules]` 下 `Version=1` 时使用固定内置模块表：MultiInstance、DisplayCompat、SupportCompanion、GameNative、EpicCollection、CharacterScore、95Helper、AutoFire、DpsMeter。该路径不支持任意第三方 DLL，`[Plugins] Plugin0` 不生效。

另一路径中，`RS.dll` 的 `LoadAutoFirePlugin` 固定加载 `%s\AutoFire.dll`，无参调用 `ClientPatchPluginInit`，初始化失败即 `FreeLibrary`。静态反汇编 `driver_s5a3.dll` 的 `ClientPatchPluginInit`（RVA `0xbbab0`）确认两处不匹配：

- 主模块 PE 指纹：S5A3 要求 `TimeDateStamp=0x5c24898c`、`SizeOfImage=0x6ef3000`；95JP 的 `ARAD.exe` 为 `0x5e19a8aa`、`0x7c74000`。这项检查不符就直接返回 `FALSE`。
- 宿主导出位置：驱动通过 `GetProcAddress(GetModuleHandleW(NULL), "ClientPatchPluginHostVersion")` 查主模块。95JP 的该导出在 `95JP.dll`，不在 `ARAD.exe`。这是另一处静态可见的不兼容，不代表本次运行已执行到该检查。`SPV1` 版本块本身（`+0 'SPV1'`、`+4 0x20`、`+8 0x10000`）符合检查条件。

## 后续选项与未验证项

现成驱动不能直接接入 95JP。以下为备选方案，均未实施：

- 用 Framework Mock 学习编排，用 `game.dnf` 知识包设计回归用例。
- 在 `game-client-driver` 源码中新增 95JP/S5A9 适配，处理构建指纹和宿主 API 获取差异，补齐该版本协议及界面逻辑。仓库内可参考 `插件\RSFeatures\host-reference\Extensions\GameNative\GameNativeApi.h` 和 `插件\RSFeatures\src\features.cpp:72-87` 的 13 字段 95JP `GameNativeApi` 结构体。`host-reference` 是 S4A21 历史参考，未验证与当前 `95JP.dll` 一致；项目内没有 SPV1/PluginVersion SDK。
- 自行编写 95JP 客户端侧插件。

未修改或重编 driver，未验证实机业务读写。S9A5 驱动为 x64，与本次 x86 客户端架构不符，未验证。

## 试验结束时的状态

保留 `E:\95JP-driver-test\95JP` 隔离副本，仅新增 `plugin` 目录及 `client.ini` 的 `[Plugins]` 段，`AutoFire.dll` 已恢复。临时环境及下载位于 `<LOCAL_TEMP_DIR>\dnf-auto-try` 和 `<LOCAL_TEMP_DIR>\s5a3-pkg`。

一次试验中发现原目录残留 ARAD 进程（PID 22548），后来消失，非本次主动终止，原因无法确认。试验结束时原目录无在线客户端。

## 适配层验证结果

上文记录的是未修改的上游驱动。后续在隔离副本中验证了 95JP 适配版：插件加载、握手和窗口级状态读取已打通，场景、名册、背包等业务能力仍不可用。

### 改动与编译

- `plugin.rs` 将 PE 时间戳和映像大小从 `0x5c24898c/0x06ef3000` 改为 `0x5e19a8aa/0x07c74000`。查找宿主版本导出时改用 `GetModuleHandleW("95JP.dll")`，句柄为空则返回 `FALSE`。
- `driver.rs` 的 `build` 改为 `6.3.7.24`。补丁、DLL 和[编译部署说明](../../../_tools/game-driver-95jp/README.md)位于工作区根目录下的 `_tools\game-driver-95jp\`。
- 使用 Rust 1.100.0。rustup 直连失败后，改用 rsproxy 安装 `i686-pc-windows-msvc`，Cargo 也改用 rsproxy 源，编译成功。
- `driver_s5a3_95jp.dll` 为 PE32 x86，1,773,056 字节，SHA-256 为 `d2633908d3c91b7fc782cfb092cce0c93543e06b7eec95d96844abd494d77a06`，导出 `ClientPatchPluginInit` 和 `ClientPatchPluginVersion`。

### 隔离副本实测

仅在 `E:\95JP-driver-test\95JP` 操作，原客户端目录未改动。以管理员权限运行副本启动器，点击“启动游戏”进入选角界面。32 位模块表中可见 `AutoFire.dll`（适配驱动）、`95JP.dll` 和 `rs.dll`。测试后已恢复原 `AutoFire.dll`（SHA-256：`c184fbfa…c1c23`）。

管理员权限下的 `game-driverctl` 返回如下，管道名与实例 ID 仅对应本次会话：

- `sessions`：`\\.\pipe\game-driver-17840`。
- `ping`：`instanceId` 为 `25c38fdf-db9d-4e0d-8851-f09fbd14ce4d`。
- `info`：`ok:true`，driver 为 `s5a3`，build 为 `6.3.7.24`，API 为 `1.1`。`capabilities` 包含 `state.client_window.*`、`act.dnf.ui.close_client`、`state.read` 等；`panels: []`、`uiReadCapabilities: []`。
- `snapshot`：`ok:true`，`scene:"unknown"`、`character:null`、`windows: []`；`client_window` 中的 `ready`、`visible`、`responding` 等字段可读。
- `biz capabilities ui`：`ui.panel_state`、`ui.click`、`ui.window_roots` 等均为 `native_ui_unavailable`，`ui.close_client` 可用。

### 权限与后续缺口

首次以非管理员身份调用 `game-driverctl` 会自动启动中完整性 broker。之后即使切换到管理员终端，也会遇到 `ACCESS_DENIED`（`osError 5`）。从首次调用起就要用管理员权限；若已误启动，先结束本次试验的 `__serve` broker，再以管理员身份重试。

`scene=unknown` 表明当前仍无法识别选角场景。场景、名册、背包等原生能力需要针对 95JP 的 `ARAD.exe` 重新逆向并适配 `crates/driver-s5a3/src/native.rs` 中的 S5A3 地址与签名。framework 目前只有 `mock`、`signal-garden`、`S9A5` 三个 profile；接入编排还需新增 S5A3 profile。本次未做这两项。

## 第二阶段：原生能力适配（窗口与背包面板）

在 v1 能加载插件、只读窗口状态的基础上，继续用 IDA 数据库和隔离副本运行时内存核对，把 95JP 的窗口管理器与背包面板接入驱动，并编译验证到 v4。

### IDA 定位（95JP）

- `WINDOW_MANAGER` 全局指针地址 `0x062EF53C`（读 dword 得 manager 对象）。窗口注册表在 `manager+0x10C`（S5A3 为 `+0x104`），步长 20；entry `+4/+8/+C` 是 vector 的 begin/end/cap，单元素时 `*(begin)` 为窗口对象指针。`entry+0` 是每个 id 都有的静态指针，与驱动无关。
- `get_window_by_id` 为 `0x036D20F0`（`ecx=manager, id, index` 返回 `*(begin + index*4)`，id 上限 `0x658`）；已注册判定 `0x036D19A0`。
- `OPEN_WINDOW = 0x036DB2F0`（3 参入口，调用形态 `mov ecx,[0x62EF53C]; push arg3; push arg2; push id; call`，prologue `55 8b ec 6a ff 68`）；`CLOSE_WINDOW = 0x036D5AD0`（prologue `55 8b ec 83 ec 28 8b 45 08`，`arg2<0` 关闭该 id 全部窗口）。
- 锚点：`0x03C8E2D0` 与 S5A3 `0x037EAE60` 同签名；可见位 getter `8a 41 60 c3` 命中 `0x00A05490`（S5A3 为 `0x008CFE80`）；S5A3 的 `0x024A779D` 签名在 95JP 无命中。
- 运行时实测：95JP 的装备栏（背包）窗口 ID 是 `0x130`（304），不是 S5A3 的 221；窗口对象 vtable 为 `0x055C4D2C`。按 `I` 打开前后三次注册表快照确认：打开时 `0x130` 出现且 `root+0x60=1`，关闭后 vector 变空（容量保留）。`root` 偏移 `+0x30`、可见位 `+0x60`、父链 `+0x84` 在 95JP 生效；`is_visible` 父链可走到根并返回 true。id 221 三次均全零。

### 代码改动要点（v2~v4）

- 常量：`WINDOW_MANAGER=0x062EF53C`、`WINDOW_REGISTRY_OFFSET=0x10C`、`OPEN_WINDOW=0x036DB2F0`、`CLOSE_WINDOW=0x036D5AD0`、`INVENTORY=0x130`、`INVENTORY_VTABLE=0x055C4D2C`；`inventory_binding_matches()` 改校验 95JP 锚点。
- 能力门控拆分：`roster_binding_matches()` 固定 false，`character.*`/`character.select`/`ui.click` 不声明；未适配的 S5A3 场景/城镇角色/名册/按键提示/弹窗地址改为安全桩（`scene` 恒 `unknown`、`modal` 恒 false），避免用 S5A3 地址读 95JP 内存。`ui.panel_state`、`inventory.window_state`、`ui.set_panel_open`、`ui.tree`/`ui.find`/`ui.read`、`ui.close_client` 保留。
- s5a3 ui 契约：移除 `effect.identity.character` 校验，`inventory_state` 在无角色占位时返回 `scope={"scene":"town"}`。因为 95JP 无场景/角色绑定，原先返回 `scope:{}` 会让 `ui.set_panel_open` 在动作执行前报 `incomplete_baseline`。

### 实测结果（隔离副本 `E:\95JP-driver-test\95JP`）

- v3：手动按 `I` 打开装备栏后，`ui.panel_state` 返回 `open:true` 且带 `windowRef`；再按 `I` 关闭后 `open:false`。证明 `0x130` 与 vtable `0x055C4D2C` 绑定正确。
- v4（配合 `--contracts` 修补契约）：`ui.set_panel_open` 打开背包成功——`ok:true`、`effect:true`、`phase:"observed"`、`readback.value.open=true`，`windowRef` 为 `s5a3:inventory:24972:1798681761981350300:1:1`，截图确认出现“装备栏(I)”窗口；关闭同样成功（`ok:true`、`effect:true`、`phase:"observed"`、`open:false`、`windowRef:null`）。
- `info` 能力：`state.client_window.*`、`state.control_epoch`、`ui.tree`/`ui.find`/`ui.read`、`act.dnf.ui.set_panel_open`、`act.dnf.ui.close_client`、`state.read`、`events.subscribe` 等；未声明 `character.current`/`character.roster`/`character.select`/`ui.click`。`snapshot` 中 `scene:"unknown"`、`character:null`，`client_window` 字段正常；`panels: []`，`uiReadCapabilities` 仅 `window` 角色。
- 日志无 fatal/error/崩溃，ARAD 全程存活；测后进程清理，副本 `AutoFire.dll` 恢复原样（SHA-256 `c184fbfa…c1c23`），原目录未动。

### 踩坑

- 插件内 s5a3 ui 契约改过，CLI 自带 `contracts/ui.json` 仍是旧版，直接调用 `ui.set_panel_open` 会报 `BIZ_ERROR / incompatible_contract`。需带 `--contracts` 指向修补后的契约目录（归档在 `_tools/game-driver-95jp/contracts`），或给 CLI 打同款契约补丁；本次未正式重编 CLI，只用 `--contracts` 验证。
- 首次非管理员调用 `game-driverctl` 会拉起中完整性 broker，后续管理员调用会 `ACCESS_DENIED`（前文已有）。从第一次调用起用管理员权限。
- `cargo test -p driver-s5a3`：15 通过、1 失败 `s5a3_bound_contracts_match_both_profiles`，因 build 字符串改为 `6.3.7.24` 后不满足 `-x86` 后缀断言，属 v1 起的既有失败，未修。

### 归档与剩余缺口

- 产物与补丁归档在 [_tools/game-driver-95jp](../../../_tools/game-driver-95jp/)：`95jp-adapter.patch`（v4 累计 diff，SHA-256 `0b68950f…bdd71`）、`driver_s5a3_95jp.dll`（1,785,856 字节，SHA-256 `58028d50…db276`）、`contracts/ui.json`（相对原契约仅 `effect.identity.character` 一项删除）。
- 剩余缺口：场景/城镇角色/名册/选角（`character.*`）、背包格子内容与物品读写、按键提示与弹窗判定、framework 的 S5A3 profile。`character` 参数不校验、`modal` 恒 false 属于 shortcut。未做正式重编 CLI。

## 第三阶段：场景检测适配（v5）

在 v4 基础上继续定位 95JP 的场景管理器与选角模块，把驱动 `snapshot.scene` 接通，并验证到 v5。

### 静态 IDA（95JP）

- 场景管理器全局指针地址 `0x062EE560`（`[该地址]` 得 manager；单例 getter `sub_28F3000` / `sub_2330FF0`，构造函数 `loc_2332550`，vtable `0x0552CFB8`）。
- 场景索引字段 `manager+0xAC`；解码表 `0x0598F400`，解码函数 `sub_3C79D10`，算法与 S5A3 驱动完全一致。
- 场景模块表 `manager+0xB4+4*id`（id 0..0x20）：id 0 槽 `+0xB4` 为选角模块（ctor `0x3B77AB0`，vtable `0x0596A3F4`）；id 1 槽 `+0xB8` 为城镇模块（ctor `0x3B98E60`，vtable `0x0596B68C`，中高置信）。
- 当前场景缓存全局 `0x062EEFE8`（写点 `0x29077E7`，getter `0x28F9D20`，xref 328）；场景激活函数 `0x29075C0`；模块初始化点 `0x28F9600` 构造 33 个场景模块。
- 选角模块字段：名册 vector `+0xB8/+0xBC`，行步长 `0x4D0`（S5A3 为 `0x450`）；选中槽为 dword `+0x108`；`+0x9C/+0x10C` 状态字节与 S5A3 同偏移。`FOCUS_CHARACTER` 候选 `0x03B552B0`（未实测）；`ENTER_CHARACTER` 仅候选 `0x3B60660`，`ENTRY_CONFIRMATION`/`ENTRY_RESTRICTION` 未确认。
- 名册行首 dword 是职业名宽字符串指针（如“女圣骑士”），行内未找到角色名“炽天使”的字段或指针。运行时 `[0x062EEFE8]` → 选角模块 `0x50220000`：`+0x9c=1`、`+0x10c=0`、`+0xB8` vector 一条 `0x4D0` 行，与静态一致。
- 城镇角色名管理器未找到可信候选：按 S5A3 `[global] → mgr+0x70 → obj+0x30 → 宽字符串` 链扫描全局区无有效命中；`杀戮` 是冒险团名，不是角色名。

### 代码改动

- `native.rs` 常量替换：`SCENE_MANAGER=0x062EE560`、`SCENE_BYTE_TABLE=0x0598F400`、`CHARACTER_SELECT_VTABLE=0x0596A3F4`、`TOWN_VTABLE=0x0596B68C`；场景模块槽偏移从 `+0xB0/+0xB4` 改为 `+0xB4/+0xB8`。解码算法与 vtable 校验逻辑不变，其它逻辑保持 v4。
- `driver.rs`/`plugin.rs` 无需改动即可在快照中暴露真实场景；`character` 仍为 `null`，未启用 `character.*` 能力。

### 实测结果（隔离副本 `E:\95JP-driver-test\95JP`）

- 选角界面 `snapshot`：`scene:"character_select"`、`character:null`、`modal:null`，`client_window` 字段正常。
- 进入城镇（艾尔文防线）后 `snapshot`：`scene:"town"`、`character:null`、`position:null`、`windows:[]`。
- `info` 能力与 v4 相同：仍有 `state.client_window.*`、`state.control_epoch`、`ui.tree`/`ui.find`/`ui.read`、`act.dnf.ui.set_panel_open`、`act.dnf.ui.close_client` 等；未声明 `character.*` 与 `ui.click`。
- 背包回归（带 `--contracts` 修补契约）：`ui.panel_state` 基线 `open:false`，`ui.set_panel_open` 打开返回 `ok:true`、`effect:true`、`phase:"observed"`、`readback.value.open=true` 且有 `windowRef`；关闭后 `open:false`、`windowRef:null`。
- `GameNative.log` 尾 4000 行无 `fatal|exception|crash|error`；ARAD 全程存活、Responding=True；测后进程清理，副本 `AutoFire.dll` 已恢复原件。原客户端目录未动。

### 踩坑

本机分辨率 2560×1440、150% 缩放时，非 DPI 感知脚本按逻辑坐标点不到启动器“启动游戏”按钮；需按物理坐标 (1197,772) 点击或使用 DPI 感知脚本。

### 归档与剩余缺口（v5）

- 最新归档：[_tools/game-driver-95jp](../../../_tools/game-driver-95jp/) 下 `95jp-adapter.patch`（v5 累计 diff，28,234 字节，SHA-256 `1adad824…fec22`）、`driver_s5a3_95jp.dll`（1,787,392 字节，SHA-256 `bd32b268…36da5`）、`contracts/ui.json` 不变。
- 剩余缺口：城镇角色名/`town_actor`、选角名册行内角色名与 `ENTER`/`ENTRY_*` 函数、背包格子内容与物品读写、按键提示/弹窗（`snapshot.modal` 现为 `null`）、framework 的 S5A3 profile。场景识别依赖 `manager+0xAC` 索引与 `0x0598F400` 表，客户端打补丁后可能偏移。

## 第四阶段：选角名册读取（v6）
在 v5 基础上把选角界面的角色名读出来，接通 `character.roster`，验证到 v6。
### 逆向结论（95JP）
- 角色名与等级/职业在选角界面都是 `CNUIControlText` 控件（vtable `0x0599CE44`），文本在其 `ctl+0x3DC` 的 `std::wstring`（`+0x14` len、`+0x18` cap，cap<8 内联在 `+4` 否则为堆指针），文本颜色 dword `0xFF94B9D1`；控件 `+0x3FC` 亦为颜色，控制块 `cb=ctl+0x24` vtable `0x050CB2EC`。
- 名册行（`module+0xB8`，步长 `0x4D0`）里没有角色名字段，也没有从 module/槽位/名册行到文本控件的稳定指针链（反向/正向 BFS 只得到假阳性链）。运行时全内存中“炽天使”仅出现在该 UI 文本控件内。
- 因此只能全内存扫描定位：扫颜色 `0xFF94B9D1` → `obj=命中-0x20` → `ctl=obj-0x3DC` → 校验两张 vtable → 解 UTF-16。选角界面同色文本含角色名、等级/职业（`Lv.` 开头）、音乐标题（含 `♪`），按规则过滤。
### 代码改动
- `native.rs`：新增 `CHARACTER_TEXT_VTABLE=0x0599CE44`、`CHARACTER_TEXT_COUNT_VTABLE=0x050CB2EC`、`CHARACTER_TEXT_STRING=0x3DC`、`CHARACTER_TEXT_COLOR=0xFF94B9D1`、`ROSTER_ROWS=0xB8`、`ROSTER_ROW_STRIDE=0x4D0`；新增 `scan_character_texts()`（`VirtualQuery` 遍历本进程 `MEM_COMMIT|MEM_PRIVATE` 可读区、4MB 分块扫颜色、回推校验控件、UTF-16 解码）、`control_text()`、`roster_row_count()`、`roster_names()`（缓存 + 控件文本失效复核）；`roster_ready()`/`roster()` 替换安全桩，返回角色名 `Vec<String>`。过滤 `Lv.` 开头、含 `♪`、长度非 1..=12 的文本；按 `module+0xB8` 行数交叉校验，不符返回 `None`。
- `modules.rs`：`character.roster` 1.1 在 SELECT 场景返回 `occupied_roster([{slot,name}])`。
- `plugin.rs`：`roster_binding_matches()` 改为校验两张 vtable 落在镜像内，通过后 `full_native=true`。
### 实测结果（隔离副本 `E:\95JP-driver-test\95JP`）
- `snapshot` 的 `details.character_roster_ready=true`；`character.roster` 1.1 返回 `{characters:[{name:"弑心镇魂者",slot:0},{name:"枪剑士",slot:1}]}`，与两张卡片（`Lv.85 特工/弑心镇魂者`、`Lv.1 源能专家/枪剑士`）一致，`Lv.` 等级职业文本已过滤。
- 耗时：首次 79ms、缓存 25ms、再次 35ms、`snapshot` 20ms，均低于 400ms `CALL_LIMIT`。
- 测后副本 `AutoFire.dll` 恢复原件（SHA `c184fbfa…`），原目录未动。
### 局限
- 仅返回 `{slot,name}`，契约无等级/职业字段。
- 多角色顺序按堆扫描顺序，未与槽位对象（`module+0xA4`）交叉校验（代码 `shortcut:` 标注）；本账号 2 角色与界面顺序一致。
- `character.select`（ENTER `0x3B55580`）、`character.current`（城镇角色名）仍未实现；未测单角色/超 12 字名/切换角色控件重建。
### 归档（v6）
- [_tools/game-driver-95jp](../../../_tools/game-driver-95jp/) 下 `95jp-adapter.patch`（v6 累计 diff，37,284 字节，SHA-256 `eb111049…df07d`）、`driver_s5a3_95jp.dll`（1,772,032 字节，SHA-256 `df5d3a4f…3174f`）；`contracts/ui.json` 不变。
- v8 修正：本阶段扫描得到的是卡片上的职业/称号而非角色名；名册名来源已改为名册行 `row+0` 宽字符串，扫描代码已删除，见[第六阶段](#第六阶段城镇角色名坐标v8)。

## 第五阶段：选角进入游戏（v7）
在 v6 基础上接通 `character.select`，把“选中角色进入游戏”作为原生动作暴露给框架，验证到 v7。本地登录栈搭通后已端到端验证：选角下发后轮询 `scene` 变为 `town`。`character`/`position` 仍未适配（`null`），待 v8。
### 逆向结论（95JP）
- 进入游戏函数 `ENTER_CHARACTER=0x03B55580`，签名 `int __thiscall(module, index, arg2, arg3)`，`retn 0Ch`（3 个栈参），prologue `55 8b ec 6a ff 68`。
- 门控：`byte[module+0x10C]==0` 且 `byte[module+0xB2C]==0` 才真正发起；`0x3B56FDD` 处写 `byte[module+0x10C]=1` 置“正在进入”。返回后**异步**向服务器请求并 `OPEN_WINDOW(0x44B)` 打开加载界面，函数本身不等到落地。
- UI 包装 `0x3B60660`：先 `byte[module+0x9C]=1`，再 `push 1; push 1; push edi(=dword_621BA98)` 调 ENTER；模块内部另有调用推 `0,0` 或 `1,index`。据此 driver 统一按 `call(module, slot, 1, 0)` 调用。
### 代码改动
- `native.rs`：新增常量 `ENTER_CHARACTER=0x03B5_5580`；新增纯函数 `select_index(names,name,expected)`（有 `expected` 槽位则校验该槽名字相等，否则按名查找）；重写 `select_character(name,expected,enabled)`——读场景→读名册→定位槽位→门控 `byte[module+0x10C]==0 && byte[module+0xB2C]==0 && slot<行数`→`readback::enter_character(...)` 调 ENTER，`enter` 返回 false（异步未确认）。
- `roster_binding_matches()` 追加 ENTER prologue 校验（`55 8b ec 6a ff 68`），通过后 `full_native=true`。
- `readback.rs` 复用既有 `enter_character`：`selected!=row` 先 `focus()`；`!can_enter()` 且未选中返回 `FOCUS_ONLY` 部分成功；否则调 `enter()`，返回 false 时置 `pending=true`、`code=OUTCOME_UNKNOWN`。
- `modules.rs`：`character.select` 1.2 仅在 `full_native` 时注册，`d.entry_unknown = detail.pending` 或错误码 `OUTCOME_UNKNOWN`。
- 新增单测 `s5a3_select_index_matches_name_and_slot`。
### 实测结果（隔离副本 `E:\95JP-driver-test\95JP`）
- `info` 声明 `act.dnf.character.select`、`state.character_entry_unconfirmed`；`snapshot.scene="character_select"`、`details.character_roster_ready=true`。
- `character.roster` 1.1 返回 `[{slot:0,name:"枪剑士"},{slot:1,name:"弑心镇魂者"}]`（顺序随 UI 当前排序）。
- `character.select`（slot 0）返回 `ok:false`、`phase:"dispatched"`、`detail{entryDispatched:true,entryAcknowledged:false,pending:true,code:"OUTCOME_UNKNOWN"}`；随后客户端弹出「**公告：网络连接中断(-1)**」，`snapshot.scene` 保持 `character_select`。即 ENTER 已被调用、客户端进入服务器连接流程，但本次未启动 95JP 服务端，故停在选角。
- 测后副本 `AutoFire.dll` 恢复原件（SHA-256 `C184FBFA…7C1C23`），备份已删，原目录未动，副本 ARAD/95JP-online 已结束。

#### 端到端联机实测（2026-12-31 收尾，v7）
本地登录栈做法（均在副本与测试进程上进行，测后已收尾还原）：
- 自建验证服务：Python HTTPS 监听 127.0.0.2:443，`POST /api/verify` 账号与密码非空返回 200 `{"ok":true}`，否则 404；证书自签、SAN=IP:127.0.0.2，装入 `CurrentUser\Root`（登录器 WinHTTP 探针返回 200 证明被接受），测后从 `CurrentUser\Root` 删除（`LocalMachine\Root` 从未安装）。
- EndpointGen 改副本 `ServerEndpoint.dll` 的 `Host=127.0.0.2`、`Port=23100`，`launcher --show-endpoint` 显示一致。
- 服务端 DfoServer 绑定 127.0.0.2（`--server-ip/--listen-ip/--public-address 127.0.0.2 --recharge-web-port 23104`），监听 TCP 23100/23101/23104/23106/23300-23343、UDP 23200-23263。

流程与结果：
- 副本启动器以测试账号登录，verify 日志记录 19:37:24 `POST account='10000'`，服务端 `Authentication accepted`；ARAD 启动并连到 127.0.0.2:23100（Peer 127.0.0.1:21750），到选角界面。
- `character.roster` 后 `character.select(slot0, name=夜见罗刹)` 下发 `OUTCOME_UNKNOWN`；`poll[0]` 即返回 `scene=town`。服务端 19:44:36 日志 `Character selected: Connection=2 Character=1 ... Position.Town=38 Area=1 X=450 Y=234 ... UserState=EnteringWorld`，城镇画面为真实城镇 HUD。
- 产物：`E:\95JP-driver-test\v7e2e-town-20261231-194440.png`（2138571 B）、同名 `snapshot.json`（651 B）、`state.json`（676 B）。state/snapshot 关键字段：`scene=town`、`control_epoch=3`、`character=null`（未适配）、`position=null`、`character_entry_unconfirmed=true`。
- 收尾：停副本客户端、verify 服务、driver broker、dotnet 服务端；副本四件恢复原件（`AutoFire.dll`/`ServerEndpoint.dll`/`client.ini`/`95JP-online.exe` 的 SHA 与原件一致）；测试库 `srv\Data\game.db` 还原到建角前并清除 `-wal/-shm`；原目录 `E:\95JP联机包-20261219\95JP` 未动，127.0.0.1:443（PID 16000，第三方）全程未触碰。

### 踩坑
- PowerShell 调 native `game-driverctl.exe` 时会把参数内嵌双引号吞掉（`{"name":…}` 变成 `{name:…}`），报 `invalid JSON: key must be a string`。改用 `biz` 的 `@文件` 前缀，把请求体写成 UTF-8 文件、命令行只传 ASCII 路径；且 `[Console]::OutputEncoding=UTF8` 才能正确读回中文。
- broker 由提权进程创建，非提权 `game-driverctl` 连不上（`ACCESS_DENIED osError 5`），读取副本 `ARAD.exe` 的 `Path` 也需提权。
### 局限
- 端到端已在上文联机实测通过（`scene` 由 `character_select` 变 `town`）；但 `snapshot.character` 与 `position` 仍为 `null`（城镇角色名/坐标未适配），待 v8。
- 未做“选中卡片高亮/`module+0x108` 同步”的显式 UI 聚焦（`focus()` 传空）；多角色/卡序与槽位映射、超 12 字名、切换角色控件重建仍未测。
- `character.current`（城镇角色名）、`ui.click` 仍未实现。
### 归档（v7）
- [_tools/game-driver-95jp](../../../_tools/game-driver-95jp/) 下 `95jp-adapter.patch`（v7 累计 diff，39,311 字节，SHA-256 `83540b43…cda0`）、`driver_s5a3_95jp.dll`（1,780,224 字节，SHA-256 `d24a8bc2…4706`）；`contracts/ui.json` 不变（1.2 契约随驱动内置）。

## 第六阶段：城镇角色名/坐标（v8）
在 v7 基础上接通城镇角色名（`character.current` / `snapshot.character`）、等级与坐标，并纠正选角名册名字来源：由 `CNUIControlText` 控件扫描改为名册行 `row+0` 真名。已端到端实测通过（2026-12-31 22:30–23:05）。
### 逆向结论（95JP）
- 城镇本地 actor：全局 `0x0643A4A0`（`[全局]` 得 actor 指针），actor vtable `0x055E4C44`（scan9：`la vt=0x55e4c44`）。
- 角色名链：`actor+0x98C` → 信息对象 O（vtable `0x055F7B9C`）→ `O+0x40` 为角色名 `wchar*`（scan9：→ `0x428fe3e0` "Test01"）；NUL 结尾 UTF-16，长度上限 24。
- 等级：`actor+0xC58` 为已解码整数（scan9：95），由 actor vtable 方法 `0x2ABECF0` 从 `actor+0x14` 密封块解出（q9_26/q9_28），范围 1..=200。
- 坐标：`actor+0xC4` → 位置对象；位置对象 `+0x0C` 处存位置表指针 `0x055F0344`（q9_00：18 项；不是对象头 `+0`）；`pos+0x10/+0x14/+0x18` 为 f32 `x/y/z`（scan9：413.691/269.924/0.0，对应服务端 414/270；`+0x1C` 起为重复副本）。
- 名册真名纠正：名册行（`module+0xB8`，步长 `0x4D0`）行首 `row+0` 即角色名宽字符串指针；v6 扫描控件得到的“弑心镇魂者/枪剑士/夜见罗刹”等实为卡片上的职业/觉醒称号（卡片 `Lv.95 Test01` 下方小字 `夜见罗刹`），不是角色名。v8 删除整段扫描代码，不再兜底，避免返回错名。
### 代码改动
- `native.rs`：新增 `TOWN_ACTOR_GLOBAL=0x0643A4A0`、`TOWN_ACTOR_VTABLE=0x055E4C44`、`TOWN_ACTOR_INFO=0x98C`、`TOWN_ACTOR_INFO_VTABLE=0x055F7B9C`、`TOWN_ACTOR_NAME=0x40`、`TOWN_ACTOR_LEVEL=0xC58`、`TOWN_ACTOR_POSITION=0xC4`、`TOWN_POSITION_VTABLE=0x055F0344`（偏移 `+0x0C`）、`TOWN_POSITION_X/Y/Z=0x10/0x14/0x18`、`NAME_LIMIT=24`、`LEVEL_LIMIT=200`。新增 `read_name()`（长度 1..=24）、`actor_at()`（校验 actor/O 两张 vtable 后读 `O+0x40`）、`town_position()`（全 f32 需有限，NaN/Inf 拒绝）、`town_level()`（1..=200）；重写 `town_actor()` 走全局链；名册新增 `roster_rows()`/`roster_row_count()`/`roster_names()` 逐行读 `row+0` 真名（行数 ≤400，任一行异常整体未知）。删除 v6 的 `CHARACTER_TEXT_*` 常量、`scan_character_texts()`、`control_text()`、`roster_cache` 等扫描代码。`roster_binding_matches()` 改为校验三张新表（actor / 信息对象 / 位置对象）首项落在镜像内 + ENTER prologue（`55 8b ec 6a ff 68`）。
- `readback.rs`：新增 `Position{x,y}`；`Frame` 增加 `position`、`level`（默认 `None`，签名不变）。
- `plugin.rs`：`snapshot()` 在 `Frame::read` 后，仅 `scene==Town` 且有 actor 时用 `actor.object` 调 `town_position`/`town_level`。
- `driver.rs`：`state()` 输出顶层 `position={x,y}`（无则 `null`）与 `details.character_level`（无则 `null`）；坐标经 f32 最短十进制输出（413.691 而非 413.6910095…）。`observe()` 原有 `scene==Town && actor.is_some()` 清除 `entry_unknown` 的逻辑生效，`character.select` 的 `OUTCOME_UNKNOWN` 阻塞与 `character.current` 的 `not_loaded` 随之解除。
- `modules.rs` 未改，契约形状不变：`character.current` 1.0 `value={scene,name}`、`character.roster` 1.1 `[{slot,name}]`、`character.select` 1.2。`contracts/ui.json` 不变。
- 单测：新增 native 4 项（名字边界、actor 链与坏链、坐标/等级表与有限浮点、名册真名）与 `s5a3_state_projects_town_position_and_level`；i686 目标 27 passed、1 failed（既有 `s5a3_bound_contracts_match_both_profiles`）。
### 实测结果（隔离副本 `E:\95JP-driver-test\95JP`）
- 环境（r10）：v8 DLL（`c835a999…87a9`）替换副本 `AutoFire.dll`；verify HTTPS 127.0.0.2:443 自签证书 SAN=IP:127.0.0.2（`CurrentUser\Root` 写入不持久化，改用提权写 `LocalMachine\Root`，测后删除）；EndpointGen 生成 `ServerEndpoint.dll` 指向 127.0.0.2:23100；DfoServer 绑 127.0.0.2（`--recharge-web-port 23104`）+ `--prepare-jianying Test01`（Lv.95，DB `town=38 area=1 x=450 y=234`）。原目录 `E:\95JP联机包-20261219\95JP` 未动。
- 选角界面（22:51:18）：`snapshot.scene=character_select`、`character_roster_ready=true`；`character.roster` 返回 `{"characters":[{"name":"Test01","slot":0}]}` —— 真名，不再是 `夜见罗刹`。
- `character.select`（`{"name":"Test01","slot":0}`，22:51:32）返回 `OUTCOME_UNKNOWN`（`dispatched/entryDispatched/pending=true`，`transport="native_ui"`）；首轮 80 秒轮询均 `character_select`；22:53:14 截图显示客户端弹出「冒险团昵称」输入对话框，卡片 `Lv.95 Test01`（下方小字 `夜见罗刹`）；服务端 22:53:37 记录冒险团昵称提交 → 22:53:38 `SELECT_CHARACTER` → 22:53:39 `selected Character=1 Position Town=38 Area=1 X=450 Y=234`，进镇成功。对话框确认来源未确认（脚本未操作）。
- 城镇（22:57:20）：`state`/`snapshot` 为 `scene="town"`、`character="Test01"`、`position={"x":450.0,"y":234.0}`、`details.character_level=95`、`details.character_entry_unconfirmed=false`、`details.control_epoch=3`、`details.character_roster_ready=null`、`modal=null`。
- `character.current`（1.0）：`ok:true`、`value={"name":"Test01","scene":"town"}`、`scope={controlEpoch:3,scene:"town"}`。
- 阻塞复核（22:58:57）：城镇内再发 `character.select` → `ok:false, code:"stale_context", phase:"rejected"`（非 `OUTCOME_UNKNOWN` 门控）；紧随 `character.current` 仍 `ok:true`。城镇内 `character.roster` 返回 `not_loaded`（符合预期）。
- 坐标对照：DB `x=450 y=234`、服务端 `selected` 事件 `X=450 Y=234`、客户端读出 `450.0/234.0` 三者一致；实现记录里的 `413.691/269.924`（服务端 414/270）本轮未出现（本轮 DB 非该值）。
- 收尾：停副本登录器/ARAD/broker/verify/dotnet；副本四件恢复原件并核对 SHA-256；删除 `LocalMachine\Root` 证书；DB 还原并清除 `-wal/-shm`；127.0.0.1:443（PID 16000，第三方）未触碰。
### 局限与遗留
- 首轮 80 秒因「冒险团昵称」对话框阻塞未进镇，约 2 分钟后才进镇，该确认动作来源未确认；无人值守进镇需先处理该弹窗。
- 进镇后只验证出生点静止坐标一次，移动后坐标实时更新未测；场景切换瞬间旧/新 actor 时序未测。
- 等级取 `actor+0xC58` 已解码缓存，进镇瞬间若尚未写入会短暂为 `null`（不阻塞角色名）。
- 名册按 vector 行顺序编号，未与界面卡片槽位交叉验证（slot 语义沿用 v6/v7）。
- 位置对象表指针在 `pos+0x0C`（非对象头 `+0`），客户端版本变化需重新核对。
- `findings8.md` 缺失；实现与实测依据 `findings8impl.md`/`findings8test.md` 与 r9 的 scan9/q9 记录。
- `ui.click`、背包物品内容读写、按键提示与弹窗判定仍未适配。
### 归档（v8）
- [_tools/game-driver-95jp](../../../_tools/game-driver-95jp/) 下 `95jp-adapter.patch`（v8 累计 diff，46,592 字节，SHA-256 `390af2ab…6f14`）、`driver_s5a3_95jp.dll`（1,822,208 字节，PE32 x86，SHA-256 `c835a999…87a9`）；`contracts/ui.json` 不变（SHA-256 `fac6f082…37cb`）。README 已同步到 v8。
