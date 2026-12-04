# 调参入口

运行参数的唯一来源是 `Runtime/Resources/robot_actions_profiles.json`，不在这里复制第二份。

- `AttackRange`：相对有方向的碰撞几何投影间距的提前触发容差。它不是车体中心距离，也不是避边安全半径。
- `AttackAngleDeg`：车头与目标方向的容差。
- `SpinReadyRpm`：起转就绪阈值；会按当前实际设置的目标 RPM 下调。设定为零的武器不强行启动。
- `ReactionSeconds`：GOAP 重算间隔；危险停止由 Behavior 每 tick 检查。
- `FlankBias`：绕侧与直接接近的相对成本。绕侧只准备一次，不持续绕圈。
- `HoldSeconds`：Razer 实际夹住后的保持时长。
- `StuckSeconds` / `RecoverSeconds`：有效前进无位移时的判定与脱困周期。
- `AttackTimeout`：单次攻击/起转/自扶正的等待上限；不得靠永远重发武器补救。
- `CanSelfRight`：当前十机均为 false；需要实际物理场景验证后再开启。

所有参数是游戏首版策略值。先在隔离的同场地刚体场景中验证，再调整攻击间距、接近角度、脱困与能耗；不要用修改 HP 或剩余电量弥补策略问题。
