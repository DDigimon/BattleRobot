# 本机路径配置

下表中的 `<填写…>` 是占位符。需要自定义位置时，把整段替换成自己的绝对路径。有空格的路径请加引号。项目根目录指包含 `display/`、`llms/` 和 `llm_battle/` 的这份 `Code/`。

| 用途 | 配置入口 | 填写的路径 |
| --- | --- | --- |
| 网页操作和轨迹记录 | `DG_ROBOT_WAR_RECORD_ROOT` 或 `display/server.py --record-root` | `<填写网页记录的输出目录>`。默认是项目内的 `records/`。 |
| Unity 共享运行数据 | `display/server.py --data-root`，直接启动 Unity 时用 `--roster-data-dir` | `<填写 Unity 运行数据目录>`。受管理的 Player 默认使用 `display/data/`。HTTP 服务和 Unity 应指向同一数据目录。 |
| 拼装网页的零件预览 | `display/server.py --assembly-elements-root` | `<填写含零件和套件 GLB 的 elements 目录>`。默认是项目内的 `data/elements/`。 |
| 设计和对战实验的输出 | `DG_ROBOT_WAR_RESULTS_ROOT`，设计启动器可用 `llms/launch.py --results-root` 覆盖 | `<填写项目外的实验结果目录>`。默认是与项目根目录同级的 `results/`。 |
| 已注册机型与初始对战数据 | 单场 `--seed-data`，双 Agent `--seed` | `<填写含 custom_robots/registry.json 的 Unity 数据目录>`。 |
| Unity 可执行文件 | 单场、原装机批次或双 Agent 的 `--player` | `<填写 Unity Player 可执行文件路径>`。使用相应场地的 Player。 |
| 单场或双 Agent 的独立输出 | `llms_control/run_match.py --output` 或 `llm_battle/tournament.py --storage` | `<填写单场记录目录或双 Agent 批次根目录>`。 |
| 5×10 批次输出 | `llms_control/run_factory_video.py --evidence-batch` 和 `--video-batch` | 分别填写 `<填写本批次轨迹及结果目录>`、`<填写本批次录像目录>`。 |

例如，从 `Code/` 启动 HTTP 服务：

```bash
python3 -B display/server.py --record-root "<填写网页记录的输出目录>"
```

启动 Agent 实验前，可在同一个终端指定结果根目录：

```bash
export DG_ROBOT_WAR_RESULTS_ROOT="<填写项目外的实验结果目录>"
```

命令行指定的目录优先生效。`llms_control/entrants.json` 中的 `${PROJECT_ROOT}` 和 `${DG_ROBOT_WAR_RESULTS_ROOT}` 用来说明来源位置。启动器使用注册机型 ID 匹配参赛者。
