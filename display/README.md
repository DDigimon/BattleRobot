# DG ROBOT WAR

本目录为项目内的 `display/`。HTTP 服务处理页面、参数和操作租约，Unity 负责仿真与持久状态。

## 三个页面

| 页面                  | 用途                                                                       |
| --------------------- | -------------------------------------------------------------------------- |
| `/setting?robot=<id>` | 选择蓝方机器人，查看模型预览，编辑拼装方案；改变选机不会立即切换运行对象。 |
| `/play?robot=<id>`    | 实时驾驶与常驻调试面板，调整速度、武器和仿真电池，测试被动 Pussycat 目标。 |
| `/wars?robot=<id>`    | 实际双机器人对战；蓝方键盘控制，红方选择机器人和算法，无调试面板。         |

有效 `robot` 参数优先于本地记忆，默认 `chaos2`。目录见 `robot_catalogue.json`；预览使用模型 PNG，运行画面来自 Unity 相机。

### 从调试进入对战

PLAY 的“进入对战”和 WARS 导航执行同一流程：退出操作，校验并保存有效的驾驶、武器和电池草稿，等待 Unity 确认，再通过一次新局事务将双方归位、关闭武器、恢复 HP 和电量。继承当前有效调参和电池规格。草稿无效、保存失败或原生确认超时时留在 PLAY，保留修改。

已经启动的 WARS 从 PLAY 返回时恢复原局，不再保存调参或重置。直接打开、刷新、失焦后重连 WARS 也不会创建新局或恢复能量。启动后双方型号、算法和参数锁定；比赛结束后，只有明确的新局操作才能重新归位、恢复满状态。

三页在每次打开、从后台恢复或浏览器历史缓存返回时检查全局版本，并重新同步机器人与设计库、调参、电池、场次及对战状态。同一版本只读更新；发现新版网页时先清空控制输入、保留拼装草稿和未应用的调参，再加载同一地址的完整新版。HTTP 进程使用同一份静态资源快照，页面版本标记与 JS、CSS 一致；部署静态资源后也需重启 HTTP 服务。全局更新不启动机器、不创建新局、不补电或回血。

WARS 开始后显示“暂停对战”。点击后双方物理运动、武器、AI 与耗电一起冻结，保留位置、速度、武器姿态、HP、电量及本局已启动状态。按钮变为“继续对战”，待原生确认暂停后才可恢复；手动暂停在刷新、切页、断线重连和原生重启后仍保留。原有失焦或离页产生的连接暂停仍会在连接恢复后自动继续，但不能清除手动暂停。继续操作沿用本局供电会话，不重复扣启动能量，旧方向与武器按键不会重放。

## 自定义拼装窗口

SETTING 的“组装机器人”打开独立窗口，按底盘、轮组／驱动、武器、电池、装甲／布局、检查／保存六步配置。新建设计为空白，不自动添加机器人；再次点击已选零件或组件即可取消选择。三维预览使用现有 GLB 零件，可拖动旋转、滚轮缩放，并调整零件的安装位置。轮胎更换会移除轮组中的原轮胎，保留轮毂后再装上兼容轮胎。

选择、取消或更换零件后立即自动拼装，预览不再等待确认按钮。只有底盘时也会显示当前装配；完整驾驶方案仍需有效轮组。底盘、轮组、轮胎、武器和装甲选项旁的横向尺寸滑条支持 50%–200% 等比例调整，默认 100%。每组尺寸独立，调整底盘不会将轮组等其他部件重复放大；轮毂和其轮胎保持相同尺寸。缩放同步作用于实际模型、碰撞体、轮径和对应武器结构，轮组会随底盘尺寸重新定位并接地。安装位置和角度仍可手动微调，也可重新自动对齐。

装配电池只选择 1–5 块；每块固定为默认 24 V、5 Ah、6 kg。仿真按容量并联累加：N 块为 24 V、5N Ah、6N kg、120N Wh。总重累计缩放后的实际安装部件、电池组和底盘对应的未建模机内部件预算；相同材质的部件质量随各自实际尺寸的立方变化；未建模机内预算与默认电池单块重量保持固定。重量基准来自现有仿真质量表。布局重心以各零件几何包围盒中心估算，电池和机内预算按底盘中心放置，仅作布局参考。界面检查重复几何、父子关系、武器绑定和数值；跨来源装配仍需检查机械接口与运动间隙。

新编辑的拼装方案使用装甲材质规则：铝合金 6061、钢材、钛合金 Ti-6Al-4V。只有零件目录中归类为装甲的 24 个零件可更换材质并贡献装甲 HP；轮胎、武器、机械安装架、固定接触件与配重不计入装甲 HP。拼装预览和检查页实时显示装甲重量、装甲 HP 与最大 HP；PLAY 显示本机最大 HP，WARS 按各自机器人显示实际 HP 上限。

同一装甲件的质量 = 原始估算质量 × 尺寸比例³ × 材质密度 / 2700。三种仿真密度分别为铝 2700、钢 7850、钛 4420 kg/m³；原模型的参考体积由原始估算质量除以 2700 得到，不从外观颜色推断原机械材质。其他零件继续按各自尺寸³计算质量，机内固定预算和每块电池的规格不随外观缩放。总质量进入 Unity 刚体、惯量和行驶耗能计算；预览重心使用各部件中心与材质修正后的质量估算，仍仅作布局参考。

未开机时只保留重力、碰撞与关节限位等被动物理；夹持机构通过被动关节制动保持当前位置，旋转武器可被动滑行，不施加主动电机驱动和主动武器力矩，也不扣除电量；启用操作后，启动、驱动、转向和武器按既有规则消耗能量。

新方案最大 HP = 600 机体基础 HP + 20 × Σ（装甲原始估算质量 × 尺寸比例³ × 防护系数），防护系数为铝 1、钢 1.8、钛 1.5，结果保留六位小数。HP 和防护系数是游戏平衡参数，可在 `assembly_materials.json` 中集中查看。既有 v1–v3 保存与已发布机器人保留原有质量、1000 HP 规则，明确修改后才生成新方案；发布不会替换对局中的旧版本。新方案按机器人版本和蓝红双方独立保存 HP，刷新、重连、换红方或再次注册不能回复已损失 HP，合法新局才补满。

密度参考 [Kaiser Aluminum 6061 数据表](https://online.kaiseraluminum.com/depot/PublicProductInformation/Document/1011/Kaiser_Aluminum_Soft_Alloy_Tube.pdf)、[SSAB 钢材资料](https://www.ssab.com/en/support/product-material-data/steel/20-questions)和 [TIMET Ti-6Al-4V 数据表](https://www.timet.com/documents/datasheets/alpha-and-beta-alloys/timetal-6-4.pdf)；模型质量和 HP 仍为仿真估算。

草稿保留在当前浏览器，命名保存后写入 `display/data/custom_designs/<设计 UUID>/revisions/`，可继续编辑或另存新方案。保存检查版本，断线后读取同一保存事务，避免覆盖其他标签页的修改。底部“一键清空”移除当前所有零件和武器绑定，保留设计名称、电池配置及已经保存的版本。编辑和普通保存不调用选机、新局、动力或电池接口。

检查页的“加入机器人列表”先保存当前拼装，捕获该版本的真实模型缩略图，再提交独立的机器人版本。Unity 成功创建实际网格、碰撞体、轮组、武器关节以及蓝红双方实体后，该版本才加入第一页和 WARS 红方选择列表。“发布并驾驶”在同样的确认完成后进入 PLAY；注册失败或关闭窗口不会自动切换机器人。未注册成功的方案不能伪装成可驾驶型号。

每个发布版本使用独立的 `custom_<设计 UUID>_v<版本>` ID，快照与摘要保存在 `display/data/custom_robots/`；修改方案再发布会新增型号，不替换当前对局中的旧版本。发布需要先退出操作，并在已启动 WARS 结束后进行。注册只初始化新型号，不改变已有机器人的电量和 HP；进入 PLAY 的显式换机及正常新局仍按原有规则复位。最多可加入 32 个自定义版本。

自组装机器人沿用方向键和所绑定的 Q/W/E/R；旋转、摆臂、夹持和伤害类型由编号零件的显式动作与伤害参数决定，夹爪可以绑定不同槽位。电池容量来自所保存的电池数量，行驶能量使用缩放后的实际零件、机内预算和当前电池组组成的总重。碰撞使用简化的凸形代理，动力与伤害仍属于未校准的游戏仿真。

零件目录由 `tools/build_assembly_catalogue.py` 从 `data/elements/parts/definitions.json` 的编号定义和编号 GLB 生成。`tools/build_assembly_runtime.py` 从相同 GLB 和显式能力定义导出去重网格、材质、层级及受信任的轮组／武器能力，两者均支持 `--check`。Unity 读取 `assembly_runtime_catalogue.json` 与 `assembly_parts_runtime.json`，验证几何 SHA、零件版本和发布快照摘要。Three.js 依赖固定在本地 `static/vendor/`，同时保留版本记录和 MIT 许可证。开发副本使用 `tools/assembly-preview/build-vendor.mjs` 重建依赖包。

## 运行与私有访问

本机目录的填写方式见 [路径配置](../PATHS.md)。

在 Linux 上启动。将示例中的 `<填写 Code 目录的绝对路径>` 换成源码目录：

```sh
cd "<填写 Code 目录的绝对路径>/display"
python3 -B roster_runtime/manage_runtime.py start
python3 -B server.py
```

服务只监听 `127.0.0.1:8766`，根路径跳转至 Setting。远程访问时可将 **8766 私有转发**，然后使用自己的私有 HTTPS 地址。HTTP 服务使用 Python 3 标准库，Unity 运行目录提供 Xvfb、xauth 等依赖。游戏数据独立保存在 `display/data`，操作记录默认写入项目根目录下的 `records/`。

```sh
python3 -B roster_runtime/manage_runtime.py status
python3 -B roster_runtime/manage_runtime.py configure --fps 30 --width 1280 --height 800 --jpeg-quality 85
python3 -B roster_runtime/manage_runtime.py stop
```

`configure` 热更新相机配置。`stop` 只处理登记且身份匹配的 Unity 与虚拟显示，HTTP 服务单独管理；服务支持 `--port` 和 `--data-root`。

## 驾驶、武器与算法

↑/↓ 前进、后退，←/→ 左右转向；按住移动，松开停止，同轴反向输入抵消。屏幕按钮支持鼠标和触控。Q/W/E/R 对应四个武器槽，未装备槽位不响应，长按不会重复触发。

| 机器人     | Q                    | W                |
| ---------- | -------------------- | ---------------- |
| CHAOS 2    | 掀板，单次完整开合   | —                |
| Behemoth   | 升降铲斗，单次动作   | —                |
| HUGE       | 竖直旋转杆，切换启停 | —                |
| Hypno-Disc | 水平飞盘，切换启停   | —                |
| Minotaur   | 前置滚筒，切换启停   | —                |
| Pussycat   | 冠形圆盘，切换启停   | —                |
| Razer      | 夹紧保持，再按松开   | —                |
| SawBlaze   | 上置摆臂，单次动作   | 锤锯头，切换启停 |
| Shatter!   | 高位战锤，单次动作   | —                |
| Tombstone  | 水平旋转杆，切换启停 | —                |

十台机器人的 E/R 均未装备。单次武器忙碌时不排队。Razer 初始喙尖相对水平上抬约 45°，Q 松开后回到该姿态；夹力范围 0–5000 N，默认 1000 N，0 N 不施加主动夹力。HUGE Q 使用已修正的负方向旋转，默认目标大小为 360 RPM。

PLAY 需点击“启用操作”；Esc 退出，失焦或断线后须重新启用。WARS 需先选红方和算法，再点击“开始对战”。开局后 Esc 只清除方向与本次按键输入，不关机；离页、失焦或连接租约过期会暂停双方，恢复连接后继续原局，保留位置、HP 与电量，不重复扣启动能量。

红方可选择全部十台模型，支持同型号对战，使用独立刚体、武器与电池。算法来自 `RobotActions` 动作包，实际执行不同路径：

- **Hybrid**：Unity Behavior 战术图、GOAP 规划和 UnityHFSM 执行。
- **GOAP**：规划器结合状态机执行。
- **HFSM**：状态规则决策，不运行 GOAP 规划器。

KO、电量耗尽、底盘落坑或原生故障可结束比赛。启动锁与连接租约分开保存，迟到的旧标签页指令不能覆盖新连接。

## 调试、电池和伤害规则

PLAY 调试面板常驻，必须先退出操作并等停止确认后才能修改。默认速度 1.2 m/s、转向 90°/s；可调范围为 0–5 m/s、0–360°/s、旋转槽 0–600 RPM、单次动作 0.25–4 倍。默认 RPM：HUGE/Tombstone 360、Hypno-Disc/Pussycat 450、Minotaur/SawBlaze W 600。保存设置优先；恢复默认值后仍需应用，保存不会启动机器人。

PLAY 调试中的仿真电池默认 24 V、5 Ah、6 kg、120 Wh，可调整参数；拼装窗口使用固定单块规格，只选择电池数量。启动新操作会话消耗 0.25 Wh；运动、武器、保压和回位按负载积分耗电，操作待机为 8 W。WARS 重连沿用已有供电会话。

行驶能耗与含电池的整机总重相关。`battery_defaults.json` 保存各机参考质量，已含一次 6 kg 电池；新总重为“参考总重 − 6 kg + 当前电池重量”。这些数值为仿真装配参考。

局内不能换电或充电。增大容量、电压或修改参数不增加剩余 Wh；减小容量只能截低余额，耗尽后不能借改参数重新启动。刷新、同一机器人重新进入、重开目标和重启 HTTP 服务均不补能或回血。PLAY 明确重置模拟、真正切换蓝方机器人，以及上述未开局时的 PLAY→WARS 准备流程，才执行完整新局事务；已开始的 WARS 禁止通过旧调试或换机接口绕过锁定。

默认 HP 为 1000，伤害使用实际接触、惯量、相对转速和夹力。车体推撞、Chaos2 掀板、Behemoth 铲斗与 SawBlaze Q 举升不直接造成伤害。旋转武器按接触做功计伤，Shatter! 战锤使用独立倍率，Razer 仅在实际双面夹持时按夹力与时间计伤。“重置目标位置”只复位姿态，不回血。HP 为零时保留物理残骸。

武器差异化平衡 `weapon_profiles_2026_12_01_v2` 使用各武器独立的伤害转换系数，仍受实际接触、关节动能和夹持条件约束；质量与转速不重复乘算。按固定编号列出的系数、示例和边界见 [Weapon damage balance](WEAPON_DAMAGE.md)。此更新不创建新局、不恢复 HP 或电量，既有自组武器继承相应零件的新系数。

- G-005 滚筒：0.20 HP/J，有效接触能量 100 J 对应 20 HP。
- G-007 穿刺夹爪：0.35 HP/(N·s)，实际有效夹持 1000 N 时为 350 HP/s。

## 场地与画面

擂台为 14.6304 m 方形场地，含深坑、平台和双滚轮；四面围栏与碰撞墙约 0.7625 m 高。固定镜头采用约 35° 仰俯角、42° 视野，并纳入机器人和武器的操作高度余量。近侧围栏半透明显示，保留物理阻挡。画面按视频比例完整显示，键盘焦点留在画面上。

默认采集 1280×800、JPEG 85，**目标**为 30 FPS，实际帧率受渲染、编码和网络影响。未接管时采用低频轮询，操作时使用连续帧；页面分别显示采集与显示帧率。过期画面和未知遥测显示等待状态或 `—`，不会冒充新帧。

模型为非官方外观重建，使用有界牵引力、复合碰撞代理和简化接触。能量、夹力及伤害系数未经实机校准，不代表真实工程性能。

## 目录、持久状态与构建

```text
display/
├── server.py / robot_backend.py / wars.py
├── tuning.py / battery.py / rounds.py / damage.py / debug_scene.py
├── *_defaults.json / robot_catalogue.json
├── static/                 # setting、play、wars、共享 JS/CSS、机器人预览
├── data/                   # 游戏参数、状态、相机帧与事务记录
└── roster_runtime/
    ├── manage_runtime.py
    ├── source/             # 当前 Unity 项目：Assets、Packages、EmbeddedPackages 等
    ├── player/             # 已发布 Linux Player，运行管理器只启动这里
    ├── linux/              # 构建暂存输出，不是运行目录
    ├── deps/root/          # 独立运行依赖
    └── data/               # 进程登记、锁、虚拟显示授权与日志
```

静态文件或 Python 服务修改后重启 8766 HTTP 进程，已支持全局版本检查的页面在再次打开或恢复时同步。Unity 源码需使用 **6000.3.29f1** 重建；从 `source` 运行编辑器构建入口 `RosterBuild.BuildLinux`，输出为其兄弟目录 `roster_runtime/linux/Roster.x86_64`。构建成功不会替换正在使用的 `player/`，须验证后通过部署步骤发布，不能把暂存输出当成已生效版本。HTTP 重启不重建或重启 Player；Player 重载在普通 PLAY 按出生姿态初始化，WARS 则使用原生持久检查点恢复。

**不要用删除数据文件来重置游戏。** 应保留整个 `display/data/`，尤其是：

- `<id>_tuning.json`、`<id>_battery.json`、`<id>_battery_state.json`。
- `roster_round.json` 及其 ACK、progress、history，`roster_selection.json`、`roster_selection_reset.json`。
- `roster_target_health.json`、`roster_target_health_guard.json`。
- `roster_wars.json`、`roster_wars_connection.json`、`roster_wars_runtime.json`，以及 `wars/` 下的双方 HP、红方电池和姿态检查点。

丢失或损坏的检查点会按故障处理，刷新页面不能借此生成满电或满 HP。`roster_runtime/data/` 也不应在运行时清空，管理器依赖其中的进程身份与授权记录。

## 验证

在开发副本的 `dg_robot_war` 根目录执行；测试使用独立临时目录与 DOM/网络夹具，不连接正在运行的游戏：

```sh
python3 -B -m unittest discover -s display_verify -p 'test_*.py'
node display_verify/test_roster_frontend.js
node display_verify/test_global_refresh_frontend.js
```

测试覆盖当前页面、控制、参数、持久状态和 WARS。原生构建另检查模型、物理和算法接线；发布后需检查实际画面与遥测。

## Numbered component files

The active shared library uses permanent `P-0001` part IDs and `C/W/G/A/T` assembly IDs. Physical files use numeric directories and stems under `data/elements/parts/`. GLB and Blender labels, catalogue references, saved recipes and new component activity events use the numbered namespace `numbered_v1`. The ten whole-robot README manuals contain component provenance tables. Historical custom robots and design drafts were removed during this migration; operation and trajectory recordings are retained. Old browser draft namespaces are invalidated on load.
