# 一键复原

这是显式放弃当前游戏数据的管理操作：清空自定义机器人、已保存设计和草稿，
恢复十台内置机器人、默认调参和场景、初始 HP 与电量。操作与轨迹日志、程序、
模型和零件库保留。页面需要预览确认与最终确认，普通刷新不会触发复原。

正式 `server.py` 仅在本部署默认 `display/data` 命名空间启用复原；测试使用的
`create_handler()` 默认不启用。HTTP 保持运行，后台工作线程管理本部署的 Native
和显示进程。复原期间业务接口关闭，状态和日志接口仍可访问。

## 接口

`GET /api/reset` 返回预览及当前状态。关键字段：

- `enabled`、`available`：功能是否开启、业务是否可用。
- `generation`：接受复原时递增；失败也不回退。
- `data_generation`：仅完整复原成功后更新，用于清除旧页面缓存。
- `phase`：`idle/running/complete/error`；`stage` 为具体阶段。
- `request_id`、`job_generation`、`archive_id`：当前任务身份。
- `counts`：`custom_robots/design_drafts/tuning_profiles/battery_profiles`。
- `confirmation_token`、`confirmation_expires_at`：当前代的 60 秒确认凭据。
- `server_time`：服务器时间；客户端按往返时差校准 `sent_at`。
- `error`：失败说明；完成后另有已核实的 `native_identity`。

预览在凭据有效期内不会更换 token；任务轮询不续期。
`GET /api/reset?request_id=<UUID>` 查询特定任务，未知任务返回 404。
该查询的任务阶段属于所查任务，`generation/data_generation/available` 始终反映
当前全局状态。

`POST /api/reset`，正文不超过 4096 字节，只接受以下字段：

```json
{
  "request_id": "00000000-0000-4000-8000-000000000001",
  "expected_generation": 0,
  "confirmation_token": "00000000-0000-4000-8000-000000000002",
  "confirmed": true,
  "sent_at": 1795996800
}
```

接受返回 202 和完整任务状态。`sent_at` 必须在服务器过去 3 秒、未来 0.25 秒内。
同一 UUID 与相同确认内容重试只读回原任务，即使 token 已过期也不会重新执行；
UUID 复用不同确认内容返回 409。不要为丢失的响应另生成 UUID 重试。

启用后，其他业务 POST 均必须携带 `X-DG-Reset-Generation`；日志上传除外。
旧代或缺少该头返回 409 `reset_generation_changed`；复原中返回
`reset_in_progress`；需要人工恢复时返回 `reset_recovery_required`。
服务器在业务锁内再次校验，因此等待中的旧请求不能向新目录回写。
可能修复选择状态的读取和逐帧读取也受代检查保护；视频网络写入不持有业务锁。

## 归档与失败恢复

任务元数据位于 `display/roster_runtime/data/factory_reset/`，不随游戏数据移走。
确认本部署 Native 与显示进程身份后，先关闭临时控制与连接租约，等待旧指令过期，
再请求进程正常退出。未确认退出时不会移动游戏数据，也不会强制杀进程绕过刷盘。

旧的完整 `display/data` 移到
`factory_reset/archives/<request_id>/data`；在原路径创建全新物理目录，再启动并核实
新的 Native 身份、十台内置成员及完整初始 HP、电量。默认采集为 30 fps、
1280×800、JPEG 质量 85；软件渲染方式和安全的渲染线程配置沿用原部署。

正常失败会停止新进程，把失败的新目录留在
`factory_reset/failed/<request_id>/data`，恢复原目录并重启原配置。核实旧 HP、电量
未增加后返回 `phase:error, stage:rolled_back, available:true`，保持旧
`data_generation`；新页面可用当前 generation 继续原数据。

无法核实回滚，或 HTTP 在复原中异常终止时，返回
`phase:error, stage:recovery_required, available:false`。归档和任务记录保留，
业务继续封锁，需要先人工核实进程与目录再恢复；不会自动猜测目录或重置为零代。

回滚恢复的是已有持久文件、轮次及 HP、电量。已开始的 WARS 可恢复其持久物理状态；
PLAY 的瞬时位置、武器动作过程等未持久化内存状态不承诺逐帧恢复。

复原生命周期写入 operations 日志，含任务 UUID、阶段和两个 generation。
业务请求记录处理时的 generation；轨迹按实际 Native PID 分组，避免在重启边界把旧
采样误标为新数据代，也不会跨进程估算速度。不记录确认凭据、设计名称或进程环境。
