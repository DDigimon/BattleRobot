# 操作记录接口

正式启动 `python3 display/server.py` 默认将记录写入项目根目录下的 `records/`。
如需另存，可设置 `DG_ROBOT_WAR_RECORD_ROOT`，或传入
`--record-root "<填写操作与轨迹记录目录的绝对路径>"`。命令行参数优先。
`--no-recording` 关闭记录。供测试使用的 `create_handler()` 默认关闭记录，只有显式
传入 `record_root` 才启动写入线程与轨迹采样线程。

日志日期使用**服务器 UTC**，与浏览器本地日期无关：

| 分类 | 文件路径（相对记录根目录） |
| --- | --- |
| 点击 | `clicks/YYYY-MM-DD/<sessionUUID>.jsonl` |
| 选择、参数调整 | `selections/YYYY-MM-DD/<sessionUUID>.jsonl` |
| 操作、按键、页面进入 | `operations/YYYY-MM-DD/<sessionUUID>.jsonl` |
| 服务器接受或拒绝的业务请求 | `requests/YYYY-MM-DD/<业务sessionUUID或服务器sessionUUID>.jsonl` |
| 算法驱动的实际轨迹 | `trajectories/YYYY-MM-DD/<matchUUID>/<algorithm>/red_<robotID>.jsonl` |

每行包含 `schema_version:1`、`record_id`、`recorded_at`、`category`、`session_id`
及 `data`。UI 行的 `data` 是下面的单条事件；请求行的 `data` 包含 `operation_id`、
`route`、`accepted`、`http_status`、`fields`；轨迹行包含真实 Native 遥测及对局上下文。
请求按实际 HTTP 处理结果记录；不采集响应正文、错误自由文本、请求头、Cookie、IP、
认证信息、设计名称、输入框文字或缩略图数据。

## 上传 UI 事件

`POST /api/activity/events`，JSON，不超过 **64 KiB / 32 条**：

```json
{
  "schema_version": 1,
  "session_id": "00000000-0000-4000-8000-000000000001",
  "events": [{
    "event_id": "00000000-0000-4000-8000-000000000002",
    "page_id": "00000000-0000-4000-8000-000000000003",
    "seq": 1,
    "client_at": 1795996800,
    "page": "setting",
    "event": "select",
    "target": "robot_card",
    "data": {"robot_id": "razer"}
  }]
}
```

`page_id` 每次页面打开更新，`seq` 为页面内正整数；UUID 使用标准小写连字符格式。
`page` 仅允许 `setting/play/wars`。所有未知字段或无效事件会使整批返回 400，
不会部分记录。可选业务字段应省略，不能用 `null` 代替。

`event`：`click, select, change, view, key_down, key_up, pointer_down, pointer_up,
start, stop, pause, resume`。其中 `click` 写入 clicks，`select/change` 写入
selections，其他事件写入 operations。

`target`：`robot_card, assembly_part, assembly_option, assembly_battery,
assembly_scale, armor_material, assembly_save, assembly_publish, assembly_clear,
assembly_remove, assembly_confirm, assembly_step, assembly_view, navigation,
drive, weapon, power, round, debug_parameter, battery_parameter, opponent,
algorithm, battle_start, battle_pause, battle_resume, control_surface, factory_reset`。

`data` 仅允许以下业务字段，不接受任意文字：

- ID 与上下文：`robot_id, red_robot_id, part_id, option_id, design_id,
  instance_id, selection_revision, round_id, round_revision, match_id`。
  新事件的 `part_id` 仅接受 `P-0001` 格式；`option_id` 仅接受
  C/W/G/A/T 三位组件编号或空武器选项 `weapon:none`。旧日志保留原始记录。
- 数值或布尔：`battery_count, scale, slot, enabled, selected, forward, turn,
  speed_m_s, turn_speed_deg_s, rpm, grip_force_n, cycle_speed, value`。
- 复原上下文：`generation/data_generation` 为非负安全整数，`phase` 为
  idle/running/complete/error。
- 固定枚举：`algorithm` 为 hybrid/goap/hfsm；`material_id` 为 aluminum_6061/
  steel/titanium_6_4；`key` 为 ArrowUp/ArrowDown/ArrowLeft/ArrowRight/Q/W/E/R/Escape。
- `group` 为 chassis/wheels/weaponQ/weaponW/armor/accessory；`destination` 为
  setting/play/wars；`action` 为 configure/start/manual_pause/resume/connect/
  pause/heartbeat/enable/disable/trigger/remove/delete/restore/clear/save/publish/confirm/next/back。
- `parameter` 为 drive_speed_m_s/turn_speed_deg_s/weapon_rpm/weapon_cycle_speed/
  weapon_grip_force_n/voltage_v/capacity_ah/mass_kg/position_x/position_y/position_z/
  rotation_x/rotation_y/rotation_z。

成功返回 **202**，例如：

```json
{"accepted":1,"duplicates":0,"dropped":0,"queued":true,"recording":true}
```

202 只表示进入内存队列，**不代表已落盘**。队列满时按条计入 dropped；关闭记录时
`recording:false`，事件不写盘。普通重试使用同一 event_id；队列和近期已写事件会去重，
重启时最多恢复每类 32 个文件、每文件末尾 64 KiB 内的事件 ID，内存最多保留 8192 个。
超过此窗口的重试可能重复；写入失败或进程异常中止也可能丢失未落盘事件。
因此交付语义为 **best effort**，不承诺 at-least-once 或 exactly-once，
导出时可再按 event_id 去重。状态中的 delivery 为
`best_effort_async_bounded_event_id_dedup`。

自定义机器人可恢复删除接口 `POST /api/assembly/robots/visibility` 也记录到 requests，
保留真实 `delete/restore` 动作、机器人 ID、请求 UUID 与版本号，不采集机器人名称。
一键复原 `POST /api/reset` 也记录请求结果和安全的代号字段，不记录确认 token；
后台复原阶段另写 operations，包含 request_id、phase、stage、generation 和
data_generation。复原保留全部记录文件，业务请求按实际处理代记录，轨迹以实际
Native PID 区分进程，不把复原完成时的当前代错误附到旧采样上。

## 状态与查询

`GET /api/activity/status` 返回 enabled、root、ready、writer_running、queue_depth、
written、dropped、duplicates、error、delivery，以及 trajectory 的独立状态。
written 为本进程成功写入数。磁盘或权限失败不阻止驾驶，错误与丢弃数会在此显示。
`trajectory.running` 表示采样线程在运行，其 read_errors/last_error/last_rejection
用于区别采样错误和暂时没有有效对战遥测。

`GET /api/activity/records?category=selections&date=2026-11-30&limit=100`

允许参数只有 `category, date, session_id, match_id, limit, cursor`。
category 必填且为上述五类之一；date 省略时取服务器当日 UTC；limit 为 1–200。
session_id、match_id 均为 UUID。返回 `{records:[],next_cursor:null,scan_limited:false}`；
存在 next_cursor 时，将其**原样 URL 编码**后传入下一次请求，并保留原筛选参数。
游标不能跨筛选范围使用，不接受文件路径参数。每次最多扫描 4096 行 / 2 MiB，
目录枚举也有上限；scan_limited 表示触及扫描上限。

## 轨迹与关闭

独立线程最多以 10 Hz 读取现有 Native 遥测，仅记录具有有效机器人、算法、对局、
选择和轮次范围的新遥测；重复帧不重复写。running 阶段记录非控制位红方算法机器人的
实测位置、朝向、HP、电量和可推导的速度；暂停只记录阶段变化，不生成虚假的移动点。
首次、恢复、跨轮次、Native 进程更换或间隔过大时速度可为空。
该线程不发控制、presence、换电或新局请求。

SIGTERM、键盘中断、HTTP 关闭和绑定失败均会有界停止采样并尝试排空写入队列。
不能将断电、强制杀进程或故障磁盘上的队列视为持久记录。
