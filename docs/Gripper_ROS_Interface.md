# 夹爪遥操作 ROS 接口：Quest 3 → GARMI

> 接口版本 **v1.2** · 2026-12-03
> Unity 端实现：`Assets/GripperTeleop/GripperTeleopPublisher.cs`（本仓库）
> GARMI 端实现：在 GARMI 的 ROS 2 仓库中开发（不在本仓库）

本文档规定头显 app 发给 GARMI 的夹爪相关话题、消息格式和语义，以及 GARMI 侧应实现的行为。

---

## 1. 连接

- Unity 通过 ROS-TCP-Connector 连接 GARMI 侧的 `ros_tcp_endpoint`，使用**控制端点（端口 10001）**，与头部 `/garmi/head/command` 相同。
- 话题由 `ros_tcp_endpoint` 代为发布，QoS 为其默认值（reliable，keep last 10）。GARMI 侧订阅建议用 depth 1，只处理最新值。
- 所有消息都是 `std_msgs`，**没有时间戳**。需要时以接收时间为准。
- app 一连上，下面 8 个话题就会出现在 `ros2 topic list` 中，因为 app 会预先注册。**出现了不代表有数据**，见 §4。

---

## 2. 话题一览

每侧一个命名空间 `<ns>`：左 `/garmi/left_gripper`，右 `/garmi/right_gripper`（可在 Unity Inspector 中修改）。

```
/garmi/left_gripper/qb_softhand/command     std_msgs/msg/Float64
/garmi/left_gripper/franka_hand/command     std_msgs/msg/Bool
/garmi/left_gripper/teleop_source           std_msgs/msg/UInt8
/garmi/left_gripper/gripper_type            std_msgs/msg/String

/garmi/right_gripper/qb_softhand/command    std_msgs/msg/Float64
/garmi/right_gripper/franka_hand/command    std_msgs/msg/Bool
/garmi/right_gripper/teleop_source          std_msgs/msg/UInt8
/garmi/right_gripper/gripper_type           std_msgs/msg/String
```

| 话题 | 类型 | 何时有数据 | 频率 | 用途 |
|---|---|---|---|---|
| `<ns>/qb_softhand/command` | `std_msgs/Float64` | 遥操作已使能 **且** 该侧类型 = `qb_softhand` **且** 该侧已有过有效输入 | 50 Hz | qb SoftHand 闭合度 |
| `<ns>/franka_hand/command` | `std_msgs/Bool` | 遥操作已使能 **且** 该侧类型 = `franka_hand` **且** 该侧已有过有效输入 | 50 Hz | Franka Hand 开/合 |
| `<ns>/teleop_source` | `std_msgs/UInt8` | 遥操作已使能 | 变化时立即发 + 2 Hz 心跳 | 当前输入源（仅供显示/记录） |
| `<ns>/gripper_type` | `std_msgs/String` | 遥操作已使能 | 变化时立即发 + 2 Hz 心跳 | 该侧当前选择的夹爪类型 |

---

## 3. 消息定义与语义

### 3.1 `<ns>/qb_softhand/command` — `std_msgs/Float64`

```
float64 data    # 闭合度 closure ∈ [0.0, 1.0]
```

| 值 | 含义 |
|---|---|
| `0.0` | 完全张开 |
| `1.0` | 完全闭合 |
| 中间值 | 与操作者的输入（扳机行程 / 捏合距离 / 握拳程度）线性对应，经过标定 |

- **无量纲**，不是关节角或电机位置。换算到硬件单位由 GARMI 侧负责。
- 在 Unity 中已经完成：1€ 滤波（仅手追踪输入）、两端死区、限速（默认 ≤ 3.0 /s）、切换输入源时的接管（不跳变）。
- 输入丢失时（例如手离开头显视野）**继续以 50 Hz 发布保持的值**。

### 3.2 `<ns>/franka_hand/command` — `std_msgs/Bool`

```
bool data       # true = 闭合（grasp），false = 张开（open）
```

- 这是一个**状态**，以 50 Hz 持续发布。GARMI 侧应在**值变化时（边沿）**执行动作，重复的相同值只当作心跳。
- 由同一个闭合度经阈值得到，有两种模式，操作者在 VR 面板上按侧选择（遥操作开着时不能切换）：
  - **Latch**（默认）：闭合度 ≥ 0.8 → `true`，≤ 0.2 → `false`，两者之间保持上一个状态。
  - **Hold**：闭合度 ≥ 0.8 → `true`，≤ 0.65 → `false`，即操作者手一放松就张开。
  - 阈值可在 Unity 中修改。GARMI 侧不需要知道当前是哪种模式，处理方式完全相同（边沿触发）。
  - Hold 模式下开/合会更频繁，GARMI 侧需要能正确处理“动作还没执行完就来了新边沿”的情况（见 §5.3）。
- 抓取力、速度、张开宽度**不由 Unity 发送**，由 GARMI 侧参数决定。

### 3.3 `<ns>/teleop_source` — `std_msgs/UInt8`

| 值 | 含义 |
|---|---|
| `0` | 无有效输入，command 保持不变（手不在视野内、手柄和手都未被追踪、Meta 菜单打开时 app 失去输入焦点） |
| `1` | 手柄扳机 |
| `2` | 手部追踪：捏合（拇指–食指距离） |
| `3` | 手部追踪：握拳（四指弯曲度） |

仅供显示和记录，**控制逻辑不需要它**。注意：切换输入源后，在新输入“追上”保持值之前，这里已经显示新的来源，但 command 仍是保持值。同样，惯用手做 Meta 系统手势（掌心朝向头显）期间这里仍是 `2` / `3`，但 command 可能被限制为只张不合或保持不变。

### 3.4 `<ns>/gripper_type` — `std_msgs/String`

| 值 | 含义 |
|---|---|
| `"qb_softhand"` | 该侧装的是 qb SoftHand Research，command 走 `<ns>/qb_softhand/command` |
| `"franka_hand"` | 该侧装的是 Franka Hand，command 走 `<ns>/franka_hand/command` |

由操作者在 VR 面板中每侧单独选择。**只能在遥操作关闭时修改**。选择会被记住，下次启动沿用。

---

## 4. Unity 端的保证（GARMI 侧可以依赖）

1. **遥操作未使能时，8 个话题都没有数据。** app 启动后默认是未使能，需要操作者在 VR 面板中打开。
2. **每侧同一时刻只有一个 command 话题有数据**，由该侧的 `gripper_type` 决定。遥操作开着的时候类型不会变。
3. 某侧从 app 启动以来**从未有过有效输入**时，该侧 command 不发布，所以不会出现启动瞬间的默认值 0（张开）。
4. 输入丢失时 command 继续发布保持值。因此 **command 流中断只可能是三种情况：遥操作被关闭、app 退出、网络断开**。
5. 切换输入源（手柄 ↔ 手）或手部模式（捏合 ↔ 握拳）时，command 不跳变。
6. qb 闭合度的变化率 ≤ `maxRatePerSecond`（默认 3.0 /s）。**例外**：使能后（或 app 启动后）的第一条值可以是任意值，因为 Unity 不知道夹爪的实际位置。

---

## 5. GARMI 侧需要实现的行为

### 5.1 通用（两种夹爪都要）

| 项 | 要求 |
|---|---|
| 订阅 | **每个驱动节点只订阅自己类型的 command 话题**：qb 节点只订阅 `<ns>/qb_softhand/command`，Franka 节点只订阅 `<ns>/franka_hand/command`。这样 app 里类型选错时，没有设备会动。 |
| 超时 | 超过 **0.5 s**（建议值）没收到 command → 视为断开：**保持当前位置/状态，绝不自动张开**（夹爪可能正抓着物体）；恢复后继续正常处理。 |
| 第一条命令 | 节点启动后或超时恢复后的第一条命令可能与夹爪当前状态差别很大 → 建议 GARMI 侧再做一次限速，或首次使用低速参数。 |
| 输入检查 | 丢弃 NaN/inf；qb 闭合度钳到 [0, 1]。 |
| 行程限制 | 物理行程的上下限（留出机械余量）放在 GARMI 侧参数里。 |

### 5.2 qb SoftHand Research

- 映射：`hw = closure × hw_closed`（若驱动的“张开”不是 0，则 `hw = hw_open + closure × (hw_closed − hw_open)`）。`hw_closed` 等取决于所用驱动：qb 的接口可能是归一化闭合量，也可能是电机位置，**以 GARMI 上实际使用的 ROS 2 驱动为准**。
- 50 Hz 的流可以直接跟随。如果驱动的更新率更低，就降频转发，只取最新值。
- 可选：变化很小时（如 < 0.5%）不下发，减轻总线负担。

### 5.3 Franka Hand

Franka Hand 不能流式跟随位置（每个动作都是一次 action），所以接口是开/合二值。

| 事件 | 动作（以 `franka_gripper` 的 action 为例，名称和命名空间以 GARMI 上实际节点为准） |
|---|---|
| `false → true`（闭合） | `Grasp`：`width = 0.0`、`epsilon.inner` 很小（如 0.005）、`epsilon.outer` 取全行程（0.08），这样夹到任何宽度的物体都算成功；`speed`、`force` 用参数，首次测试从低值开始 |
| `true → false`（张开） | `Move`：`width = 张开宽度`（参数，最大 0.08 m），`speed` 用参数 |
| 同一个值重复到达 | 忽略 |
| 动作执行中又来了新的边沿 | 先取消/停止当前动作，再执行新的 |
| 节点启动 / 超时恢复后的第一条 | 与夹爪当前状态（如 `joint_states` 中的开口宽度）比较，不一致才执行 |
| 超时 | 什么都不做（已经执行的 grasp 会保持抓握） |

> 扩展（暂不做）：如果以后需要 Franka Hand 按比例控制开口，可以另加 `<ns>/franka_hand/width`（`std_msgs/Float64`，单位 m），以低频 `Move` 实现。

---

## 6. 测试（不需要头显）

在 GARMI 上用 `ros2 topic pub` 模拟 app：

```bash
# qb SoftHand：闭合度 0.6，50 Hz；改 data 观察跟随；Ctrl+C 后 0.5 s 应进入超时保持
ros2 topic pub -r 50 /garmi/left_gripper/qb_softhand/command std_msgs/msg/Float64 "{data: 0.6}"

# Franka Hand：先发 false（张开），再改成 true（闭合），观察只在变化时执行动作
ros2 topic pub -r 50 /garmi/right_gripper/franka_hand/command std_msgs/msg/Bool "{data: false}"
ros2 topic pub -r 50 /garmi/right_gripper/franka_hand/command std_msgs/msg/Bool "{data: true}"
```

连接真实头显时检查：

```bash
ros2 topic hz   /garmi/left_gripper/qb_softhand/command      # 使能且类型为 qb 时 ≈ 50 Hz
ros2 topic hz   /garmi/left_gripper/franka_hand/command      # 使能且类型为 franka 时 ≈ 50 Hz
ros2 topic echo /garmi/left_gripper/gripper_type
ros2 topic echo /garmi/left_gripper/teleop_source
```

---

## 7. Unity 端相关参数（Inspector → `GripperTeleopPublisher`）

| 参数 | 默认值 | 影响 |
|---|---|---|
| `leftNamespace` / `rightNamespace` | `/garmi/left_gripper` / `/garmi/right_gripper` | 话题前缀 |
| `publishRateHz` | 50 | command 频率 |
| `statusHeartbeatHz` | 2 | `teleop_source`、`gripper_type` 的心跳频率 |
| `defaultLeftGripper` / `defaultRightGripper` | `QbSoftHand` | 首次启动时的夹爪类型；之后沿用 VR 面板中的选择 |
| `signal.maxRatePerSecond` | 3.0 | qb 闭合度的最大变化率 |
| `signal.frankaCloseThreshold` / `frankaOpenThreshold` | 0.8 / 0.2 | Franka 合（两种模式）/ Latch 模式的开 |
| `signal.frankaHoldReleaseThreshold` | 0.65 | Franka Hold 模式的开 |
| `defaultLeftFrankaMode` / `defaultRightFrankaMode` | `Latch` | 首次启动时的 Franka 模式；之后沿用 VR 面板中的选择 |

---

## 8. 变更记录

| 版本 | 日期 | 内容 |
|---|---|---|
| v1 | 2026-11-27 | 初版：qb SoftHand（Float64 闭合度）与 Franka Hand（Bool 开/合）按类型分话题；`teleop_source`、`gripper_type` 状态话题 |
| v1.1 | 2026-12-03 | 话题和消息类型不变。Meta 系统手势不再让 `teleop_source` 变为 `0`；只有惯用手受限（捏合模式只张不合，握拳模式在菜单捏合时保持） |
| v1.2 | 2026-12-03 | 消息格式不变。Franka 阈值默认改为 0.8 / 0.2（原 0.7 / 0.3），开/合不再那么灵敏；新增 Hold 模式（≤ 0.65 即张开），可在 VR 面板中按侧切换 |
