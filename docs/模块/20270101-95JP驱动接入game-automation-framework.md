# 95JP 驱动接入 game-automation-framework（2027-01-01）

把 95JP 适配的 `driver-s5a3`（driver id `s5a3`，build `6.3.7.24`，v8）接进
`game-automation-framework 0.2.0`，并跑通账号 10001 的「选角 → 进城镇」流程。

## 接入方式

- framework 的 DNF 游戏包按 `info.driver` 直接 import `game_packages/dnf/client_versions/<driver>/`；
  上游只有 `fixture`、`s9a5`，缺 `s5a3` 时 `create_version` 抛 `UNSUPPORTED_CAPABILITY`。
- 新增 `.venv/Lib/site-packages/game_automation_framework/game_packages/dnf/client_versions/s5a3/__init__.py`：
  - `CLIENT_BUILD = "6.3.7.24"`，`create()` 校验 build；`contract_modules=("ui","character","inventory")`
    （framework `_connect` 第一次调用 `create()` 时就要列契约模块，否则拉不到 `dnf.contracts`）。
  - reads：`character_roster = roster_read(info, "1.1")`（要求 scope `{scene:"character_select",occupiedSlotsOnly:true}`）、
    `character_current`（`character.current` 1.0，normalize 校验 `{scene,name}`）。
  - `state_fields` 按 v8 driver `state()` 实际字段声明（`/position`、`/details/character_level`、
    `/details/character_roster_ready`、`/details/character_entry_unconfirmed`、`/details/control_epoch`、
    `/details/client_window/*` 等）。
  - `register(registry)` 注册 behavior `s5a3.enter_town` 1.0：`scene_state` 轮询 → 选角时
    `semantic.read character_roster`（无参时要求恰 1 个角色）→ `native_action select_character`
    → 轮询到 `scene=town && character==目标` → `describe(allow_transition=True)` 确认上下文切换
    → 返回 `character_entered`（含等级/坐标）。
- 运行配置：`project/.automation/runtime.toml`（`run_flow.py` 生成）指向
  `\\.\pipe\game-driver-<ARAD pid>`、`environment_id=s5a3`、`expected_driver=s5a3`、
  `expected_build=6.3.7.24`。运行期 framework 直接走 named-pipe Agent API 1.2
  （`session.open` / `info` / `extension dnf.contracts` / `state.read` / `dnf.query` / `act`），
  不经过 `game-driverctl`；`game-driverctl` 仅用于查询 info/ping/state。

## 实测（2027-01-01 00:20–00:25，副本 + 本地登录栈）

- 测试账号 10001：`add_account.py` 写 `accounts`（PBKDF2-HMAC-SHA256(MD5hex(密码), salt16, 120000, 32)），
  `DfoServer --prepare-book 0 1 Auto01 <audit> 10001` 建 Lv95 角色 `Auto01`。
- 登录：`launch_arad.ps1` 按登录器 `launch.rs` 同参数直启 ARAD（ticket `99?127.0.0.2?23100?10001?<md5>`，
  环境变量 `S5A9_LAUNCHER_SESSION`、`S5A9_CLIENT_WEB_PORT=23104`）；服务端日志
  `Authentication accepted: Connection=6 Account=10001`。
- `list_targets`：`s5a3 / 6.3.7.24 / agent_api 1.2 / driver_api 1.1 / client=available`。
- `start_behavior s5a3.enter_town`（选角 → 城镇）：`passed`、`actions=1`、`duration_ms=3125`、
  effects `{"character":"Auto01","kind":"character_entered","level":95,"position":{"x":450.0,"y":234.0}}`、
  `confirmed_stages=["client_dispatched","client_observed"]`。
- 交付脚本 `run_flow.ps1 -TargetPid 10380` 从选角重跑：`passed`、`actions=1`、`duration_ms=1296`，
  `observe` 回读 `scene=town / character=Auto01 / position={450,234} / character_level=95`。
- 已在城镇时重跑：`passed`、`actions=0`（幂等）。
- 截图：`E:\95JP-driver-test\fw-town-20270101-002525.png`。

## 交付物

`_tools/game-automation-framework-95jp/`：README、`framework_patch/.../s5a3/__init__.py`、
`scripts/`（run_flow.py / run_flow.ps1 / install_patch.ps1 / 登录栈与截图脚本）、`samples/`（本次输出）。

## 局限

- `observe` 工具字段显示 `availability=stale` + `last_known_value`：driver 未 advertise
  `state.read.sample_age`，采样新鲜度无法证明；behavior 走 `scene_state` 不受影响。
- `character.roster` 仅选角场景可读（城镇 `not_loaded`），behavior 已按场景分支。
- 未改 framework `distribution/`（`start`/`sync`/`client` 管理命令仍只认 mock/s9a5）；未测多角色。
- 登录器 GUI 自动化在桌面焦点被占时不可靠（`SetForegroundWindow` 失败），测试用直启 ARAD 等价参数。
