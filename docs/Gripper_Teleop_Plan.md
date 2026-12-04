# 夹爪遥操作方案：Quest 3 → GARMI 双手夹爪

> 状态：**Unity 端已实现，未上真机测试；GARMI 侧在 GARMI 的 ROS 2 仓库中开发** · 2026-11-27
> 话题与消息格式见 **[Gripper_ROS_Interface.md](Gripper_ROS_Interface.md)**（接口 v1.2）

---

## 0. 已确定的需求

| 项 | 决定 |
|---|---|
| 控制通道 | **左手 → 左夹爪，右手 → 右夹爪**，两路完全独立 |
| 输入源 | 每只手两种输入源，**自动切换**：① 手柄扳机 ② 手部追踪 |
| 手部追踪模式 | 两种都做，**运行时可切换**：① 捏合（拇指–食指距离） ② 握拳（四指弯曲度） |
| 夹爪类型 | 支持 **qb SoftHand Research** 和 **Franka Hand**，**在 VR 面板中每侧单独切换** |
| 测试方式 | **不做仿真、不单独台架测试**，验证完话题后直接装在机器人上测试 → 软件侧安全措施要做足 |
| 话题类型 | qb：`std_msgs/Float64` 闭合度 0–1；Franka：`std_msgs/Bool` 开/合（理由见 §3） |
| 代码位置 | 本仓库只放 Unity 端；**GARMI 侧在 GARMI 的 ROS 2 仓库中开发**，本仓库只提供接口文档 |

---

## 1. 现状：Quest 3 是怎么识别手的

手的识别**不在 app 里做**：Quest 系统运行时用头显追踪相机 + 神经网络算出每只手 26 个关节位姿，通过 OpenXR 暴露给 app。本项目现有配置：

| 层 | 当前配置 |
|---|---|
| OpenXR 功能（Android） | **Hand Tracking Subsystem**（`XR_EXT_hand_tracking`）→ `com.unity.xr.hands` 1.7.3 的 `XRHandSubsystem`，26 关节<br>**Meta Hand Tracking Aim**（`XR_FB_hand_tracking_aim`）→ `MetaAimHand` 设备：`pinchStrengthIndex`(0–1)、`indexPressed`、`aimFlags`<br>Hand Interaction Profile：未开启 |
| 场景 | `SampleScene` 使用 `Complete XR Origin Set Up Hands Variant` → `XR Origin Hands (XR Rig)`<br>• `XRInputModalityManager`：按追踪状态自动在“手柄 / 手”两套 GameObject 间切换<br>• `HandVisualizer` + `HandsOneEuroFilterPostProcessor`：画手 + 关节平滑 |
| “点击”动作 | `XRI Default Input Actions`：`Select` 绑定 `<MetaAimHand>/indexPressed`，`Select Value` 绑定 `pinchStrengthIndex`（numpad 的捏合点击走这条路径） |
| 权限 | 已构建 APK 的 manifest 中已有 `com.oculus.permission.HAND_TRACKING`、`oculus.software.handtracking` → 真机手追踪已就绪 |

结论：底层**无需额外配置**，只需从中提取一维“闭合度”、与手柄扳机仲裁、发布到 ROS。

---

## 2. 总体架构

```
                    ┌──────────────────── Unity (Quest 3) ─────────────────────────┐
 左扳机 / 左手 ─────►  GripperChannel (Left)                                        │
                    │   仲裁 → 标定 → 1€ 滤波 → 死区 → 接管 → 限速 → 保持 → closure   │
                    │   ├─ 类型 qb_softhand ──► /garmi/left_gripper/qb_softhand/command  (Float64)
                    │   └─ 类型 franka_hand ──► /garmi/left_gripper/franka_hand/command  (Bool, 迟滞)
 右扳机 / 右手 ─────►  GripperChannel (Right)  … 同上 → /garmi/right_gripper/…         │
                    │  + teleop_source / gripper_type 状态话题                       │
                    │  GripperTeleopPanel：状态 + 使能 / 手部模式 / 夹爪类型按钮        │
                    └───────────────────────────┬──────────────────────────────────┘
                                                │ ROS_ControlConnection (TCP :10001)
                    ┌───────────────────────────▼──────────────────────────────────┐
                    │ GARMI（GARMI 的 ROS 2 仓库）                                    │
                    │  ros_tcp_endpoint → qb 驱动节点（只订阅 qb_softhand/command）    │
                    │                   → Franka 节点（只订阅 franka_hand/command）    │
                    │                     → franka_gripper Grasp / Move action       │
                    └──────────────────────────────────────────────────────────────┘
```

设计原则：**Unity 只发与硬件单位无关的命令**（qb：归一化闭合度；Franka：开/合）；物理单位、行程、力/速度、驱动接口都放在 GARMI 侧。

---

## 3. 接口设计要点

完整定义见 [Gripper_ROS_Interface.md](Gripper_ROS_Interface.md)。这里只记录设计理由。

### 3.1 为什么按夹爪类型分话题

- 每个驱动节点只订阅自己类型的话题 → app 里类型选错时**没有设备会动**（比 “一个 command 话题 + 一个类型话题，GARMI 侧再路由” 更安全，也不需要路由节点）。
- 两种夹爪的消息类型本来就不同（连续值 vs 开/合）。
- 左右分开：输入源独立切换、两侧可能装不同的夹爪、一侧出问题不影响另一侧。

### 3.2 qb：为什么用 `std_msgs/Float64` 而不是 `Float64MultiArray`

```
# std_msgs/Float64                # std_msgs/Float64MultiArray
float64 data                      MultiArrayLayout layout   # dim[] + data_offset
                                  float64[] data            # 变长数组
```

| 对比项 | `Float64` | `Float64MultiArray` |
|---|---|---|
| 语义 | 一个标量，含义明确 | 变长数组，元素个数/顺序/单位全靠口头约定，类型系统不检查 |
| 典型用途 | 通用标量信号 | ros2_control `forward_command_controller` 的 `/<controller>/commands`（头部 `/garmi/head/command` 用它正是因为这个） |
| 能否直连控制器 | 不能，GARMI 侧需要一个节点做映射 | 可以，但 Unity 必须发**关节物理单位**，即必须知道夹爪型号和行程；限幅/超时等安全逻辑没有地方放 |
| 调试 | `ros2 topic pub ... "{data: 0.5}"`，`rqt_plot /x/data` | 要写 layout 样板，`rqt_plot /x/data[0]` |
| 时间戳 / 带宽 | 都没有 header；带宽差别可忽略 | 同左 |

### 3.3 Franka：为什么是 `std_msgs/Bool` 开/合

Franka Hand 不能流式跟随位置：每个动作是一次 `Move` / `Grasp` action，执行完才能接下一个。50 Hz 的连续值没有意义，所以 Unity 端用阈值把闭合度转成开/合状态（两种模式：Latch / Hold，见 4.3），只发这个状态；GARMI 侧在**边沿**触发 `Grasp` / `Move`。抓取力、速度、张开宽度由 GARMI 侧参数决定。

---

## 4. Unity 端实现（`Assets/GripperTeleop/`）

| 文件 | 作用 |
|---|---|
| `GripperTeleopPublisher.cs` | MonoBehaviour，**一个组件管两只手**：持有左右两个 `GripperChannel`；按每侧的夹爪类型以 50 Hz 发布对应的 command；发布 `teleop_source`、`gripper_type`；使能开关；手部模式和夹爪类型存入 `PlayerPrefs` |
| `GripperChannel.cs` | 每只手一个（纯 C# 类）：读扳机 / 手、仲裁、信号处理链、Franka 迟滞。内含 `GripperSignalSettings`（全部可调参数）、`HandTrackingMode`、`GripperInputSource`、`GripperType`、`FrankaGraspMode`、`SystemGestureHold` |
| `GripperTeleopPanel.cs` | VR 内面板（运行时生成的 world-space Canvas）：状态显示 + 每侧一条信号曲线 + 5 个按钮。`[RequireComponent]` 会自动带上 Publisher |
| `GripperSignalPlot.cs` | 调试用滚动曲线：检测到的输入 vs 实际发出的命令 + 输入源色带（见 §4.7） |
| `OneEuroFilter.cs` | 1€ 滤波器 |

### 4.1 信号源 A：手柄扳机

- 绑定：`<XRController>{LeftHand}/{Trigger}` / `{RightHand}`（Touch Plus 扳机为模拟量 0–1）
- 有效条件：`<XRController>{Hand}/isTracked`
- `<XRController>` 只匹配 Touch 手柄：手追踪设备 `MetaAimHand`、`XRHandDevice` 都是 `TrackedDevice`，不是 `XRController`
- 不做 1€ 滤波，只走死区 + 接管 + 限速

### 4.2 信号源 B：手部追踪（两种模式，可切换）

数据来源：`XRHandSubsystem.leftHand / rightHand`（已经过场景中 `HandsOneEuroFilterPostProcessor` 的关节平滑）。

**模式 ① 捏合（Pinch）**——拇指尖与食指尖距离

```
d       = |ThumbTip.position − IndexTip.position|
closure = InverseLerp(pinchOpenDistance, pinchClosedDistance, d)     // 默认 0.08 m → 0，0.015 m → 1
```

不直接用 XR Hands 内置的 `XRFingerShape.pinch`（默认量程只有 1–4.5 cm）。`MetaAimHand.pinchStrengthIndex` 只作为对照值显示在面板上（`aim 0.92`）。

**模式 ② 握拳（Grasp）**——四指弯曲度平均

```
curl    = mean( CalculateFingerShape(finger, FullCurl).TryGetFullCurl )   // Index, Middle, Ring, Little，至少 3 根有效
closure = InverseLerp(graspOpenCurl, graspClosedCurl, curl)              // 默认 0.15 → 0，0.85 → 1
```

**手无效的条件**（任一即视为无输入）：`isTracked` 为假；所需关节取不到。

**Meta 系统手势**：掌心朝向头显时会出现图标，此时捏合 = 打开菜单，捏住不放 = 重置视野。这是系统级手势，由系统直接处理，跟 app 读不读手的信号无关，所以菜单和重置视野总能正常使用。app 这边只需要保证这次捏合不会动到夹爪，同时**不中断手的信号**：

| 手 | 掌心朝向头显时 |
|---|---|
| 非惯用手（默认左手，☰ 图标） | 它的捏合只是 app 的菜单键（本 app 没有用到）→ **不做任何限制** |
| 惯用手（默认右手，Meta 图标），捏合模式 | **只能张开、不能闭合**。菜单捏合本身就是一次闭合捏合；如果等系统识别出捏合（指尖已经碰上）再拦，夹爪早已合上了 |
| 惯用手，握拳模式 | 只在系统**识别到菜单捏合**（`IndexPinching`）时保持输出；握拳、张手照常控制 |

- 惯用手由运行时通过 `MetaAimFlags.DominantHand` 告知（可在 Quest 设置里改），收到之前按右手处理。
- 手势的开始与结束沿用 XRI 示例 `MetaSystemGestureDetector` 的规则：`SystemGesture` 置位时开始；`Valid` 置位（手转开）时结束；如果手已经转开但捏合还没松开，就等松开才结束。
- 手势期间输入源仍然是捏合/握拳，输入曲线连续不断。面板第二行显示 `menu pose: open only` 或 `menu pinch: held`，曲线上对应时段为橙色底。
- 手势结束时，如果手的值和保持值相差较大，走接管逻辑（`match 0.xx`），不会跳变。
- 菜单打开后 app 失去输入焦点，两只手都变成无输入，输出保持；菜单关闭后走接管逻辑。
- `guardSystemGesture = false` 可完全关闭这个限制。代价是：惯用手在捏合模式下呼出菜单时，夹爪会跟着合上。

### 4.3 输入源自动切换（仲裁）

每只手每帧独立执行：

```
if   手柄 tracked            → source = Controller,  raw = trigger
elif 手 tracked 且有效        → source = HandPinch / HandGrasp,  raw = closure
else                         → source = None,  输出保持（不回到 0 = 张开）
```

手柄 ↔ 手的切换由 Quest 系统完成（需在 Quest 设置中开启“手部追踪”和“自动在手与手柄间切换”）。手柄优先。

### 4.4 信号处理链

```
raw → 标定映射(仅手) → 1€ 滤波(仅手) → 死区重映射 → 接管(catch) → 限速 → closure（无输入时保持）
                                                                           ├─ qb：直接发布
                                                                           └─ Franka：迟滞 → 开/合
```

**接管（catch）**：输入源变化（手柄 ↔ 手、捏合 ↔ 握拳），或同一来源丢失超过 `reacquireGraceSeconds` 后恢复时，输出保持不动，直到新输入“追上”当前值（差值 ≤ `catchTolerance`，或从另一侧穿过）才重新跟随。例：用手捏着物体（0.8）→ 拿起手柄（扳机为 0）时夹爪不会张开，要把扳机按到约 0.8 才接管。等待期间面板显示 `match 0.xx`。

**Franka 开/合（两种模式，每侧在 VR 面板上切换）**：

| 模式 | 合 | 开 | 用法 |
|---|---|---|---|
| **Latch**（阈值切换，默认） | 闭合度 ≥ `frankaCloseThreshold`（0.8） | 闭合度 ≤ `frankaOpenThreshold`（0.2） | 合上以后手可以放松，要明显张开才会开 |
| **Hold**（保持抓握） | 闭合度 ≥ `frankaCloseThreshold`（0.8） | 闭合度 ≤ `frankaHoldReleaseThreshold`（0.65） | 要一直抓着，手一放松夹爪就张开 |

按默认标定，两种阈值对应的手部动作如下：

| | 合 | Latch 开 | Hold 开 |
|---|---|---|---|
| 捏合（指尖距离） | ≤ 约 3.0 cm | ≥ 约 6.5 cm | ≥ 约 3.9 cm |
| 扳机 | ≥ 约 0.77 | ≤ 约 0.23 | ≤ 约 0.64 |
| 握拳（弯曲度） | ≥ 约 0.69 | ≤ 约 0.31 | ≤ 约 0.59 |

- Hold 的释放阈值要比闭合阈值低一些，否则追踪抖动会让夹爪来回开合。
- 两种模式下，**手丢失时都保持当前状态**（Hold 模式也不会因为手离开视野而张开）。手回来时走接管逻辑。
- Franka 模式和夹爪类型一样，**只能在遥操作关闭时切换**：否则在手半张开时从 Latch 切到 Hold，会让正夹着东西的夹爪立即张开。
- 两种夹爪类型的开/合状态都会持续计算，所以切换类型时不会从过期的状态开始。

| 参数（`GripperSignalSettings`） | 默认值 | 说明 |
|---|---|---|
| `pinchOpenDistance` / `pinchClosedDistance` | 0.08 / 0.015 m | 捏合标定，**需真机实测**（面板实时显示 `x.x cm`） |
| `graspOpenCurl` / `graspClosedCurl` | 0.15 / 0.85 | 握拳标定，**需真机实测**（面板显示 `curl 0.xx`） |
| `handMinCutoff` / `handBeta` | 1.0 Hz / 0.5 | 1€ 滤波，只用于手追踪 |
| `deadband` | 0.05 | 两端死区，连续重映射（`InverseLerp(0.05, 0.95, x)`） |
| `maxRatePerSecond` | 3.0 /s | 限速（全行程约 0.33 s） |
| `catchOnSourceChange` / `catchTolerance` | true / 0.08 | 接管逻辑 |
| `reacquireGraceSeconds` | 0.3 s | 同一来源短于此的丢失视为抖动，恢复后不需要接管 |
| `frankaCloseThreshold` / `frankaOpenThreshold` | 0.8 / 0.2 | Franka 合（两种模式）/ Latch 模式的开；两值差得越大越不灵敏 |
| `frankaHoldReleaseThreshold` | 0.65 | Franka Hold 模式的开：越接近 0.8 越灵敏 |
| `guardSystemGesture` | true | 惯用手的 Meta 菜单/重置视野捏合不会动到夹爪（见 4.2） |

### 4.5 手部模式与夹爪类型的切换

| | 手部模式（捏合 ↔ 握拳） | 夹爪类型（qb SoftHand ↔ Franka Hand） | Franka 模式（Latch ↔ Hold） |
|---|---|---|
| 范围 | 每只手独立 | 每侧独立 | 每侧独立，只对 Franka Hand 有效 |
| 何时可切换 | 随时（走接管逻辑，不跳变） | **只在遥操作关闭时**（按钮变灰；类型必须与实际装的夹爪一致，不允许运行中切换） | **只在遥操作关闭时**，且该侧类型为 Franka Hand |
| 初始值 | Inspector `defaultLeft/RightHandMode` | Inspector `defaultLeft/RightGripper` | Inspector `defaultLeft/RightFrankaMode` |
| 保存 | `PlayerPrefs`，下次启动沿用 | 同左 | 同左 |

### 4.6 发布与使能

- **使能默认关闭**（`enableOnStart = false`），在 VR 面板上打开。关闭时完全不发布。
- 使能后每侧只向当前类型的 command 话题以 50 Hz 发布；**保持期间也持续发布保持值**。
- 某侧**从启动起从未有过有效输入**时不发布该侧 command。
- 使能瞬间：Unity 不知道夹爪实际状态，第一条命令可能与夹爪当前状态差别很大 → 使能前先把手/扳机摆到与夹爪当前状态相近的位置；GARMI 侧首次使用低速参数（见接口文档 §5.1）。

### 4.7 VR 面板

挂在 XR Origin 下，默认位于前方 0.5 m、离地 1.0 m，面朝用户上仰 40°（低于视线；Quest 重新居中后也会回到前方）。大小 0.56 × 0.61 m（关闭曲线后 0.56 × 0.47 m）。位置在 Inspector 中调整（`GripperTeleopPanel` → `Local Position` / `Local Euler Angles`）。场景中保存的值优先于脚本里的默认值，改脚本默认值不会生效。

```
                    Gripper teleop
ROS   connected
Hands tracking running

L qb SoftHand PINCH [########--] 0.78
  3.2cm  aim 0.92
R Franka Hand CTRL  [##--------] 0.21 OPEN
  trig 0.21
Teleop off: nothing is sent to the grippers
┌ L qb SoftHand  sent 0.78  50 Hz  -> qb_softhand/command ────────────┐
│        ╱‾‾‾‾‾‾‾‾╲___            cyan = input, yellow = sent          │
│▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁  bottom band = source               │
└──────────────────────────────────────────────────────────────────────┘
┌ R Franka Hand  NOT SENT: teleop off ─────────────────────────────────┐
│   ...                                                                │
└──────────────────────────────────────────────────────────────────────┘
== input   == sent   == not sent   ## menu   band: ctrl pinch grasp none   6 s
 [L Franka: Latch]              [R Franka: Hold ]
 [L hand: Pinch  ]  [        ]  [R hand: Grasp  ]
 [L: qb SoftHand ]  [Teleop: ]  [R: Franka Hand ]
                    [  OFF   ]
```

- 左列按钮管左侧，右列管右侧，中间是使能开关
- 第一行是 Franka 模式（Latch / Hold），只有该侧类型为 Franka Hand 且遥操作关闭时可点
- 状态文字第一行：`CTRL` / `PINCH` / `GRASP` / `NONE`（无输入、输出保持中，第二行显示已保持秒数）；Franka 侧在数值后显示当前 `OPEN` / `CLOSE`
- `match 0.xx`：正在等待接管
- 文字全部为英文：TMP 默认字体没有中文字形

**信号曲线（调试用）**：每侧一条，最近 6 s（300 列，50 Hz），最新的在右边。

| 元素 | 含义 | 用来判断 |
|---|---|---|
| 青色线 | 检测到的输入闭合度（滤波 + 死区后，接管/限速前）；**断开 = 没有有效输入** | 手/扳机有没有被检测到、数值对不对 |
| 黄色线 | **实际发布给 ROS 的命令**（qb：闭合度；Franka：0 = 开，1 = 合） | 有没有发出去、发的是什么 |
| 灰色线 | 计算出了命令但没发（遥操作关、未连接 ROS…） | 为什么没发 |
| 底部色带 | 输入源：蓝 = 手柄，绿 = 捏合，紫 = 握拳，红 = 无 | 输入源切换是否正确 |
| 细横线 | 0 和 1；Franka 侧另有橙色的开/合阈值线（Latch：0.2 / 0.8，Hold：0.65 / 0.8） | Franka 何时翻转 |
| 橙色底 | 输出被 Meta 系统手势限制（捏合：只张不合；握拳：保持） | 是不是菜单手势挡住了控制 |
| 曲线标签 | `sent 0.78  50 Hz  -> qb_softhand/command`（实测发布频率 + 话题），或 `NOT SENT: teleop off / ROS not connected / no input yet` | 发布频率、话题、没发的原因 |

青色和黄色分开、黄色在追青色 = 正在限速或等待接管（`match`）。“sent” 指已交给 ROS-TCP-Connector；若 ROS 连接出错，标签末尾会显示 `(ROS connection error)`。Inspector 中 `Show Signal Plots` 可关闭曲线。

### 4.8 与现有 UI 的冲突（未完全解决）

- XRI 中捏合是 `Select`、扳机是 `Activate`/UI press：射线指向任何按钮时控制夹爪都会误点。
- 已做：夹爪面板放在视野下方；遥操作开着时夹爪类型按钮不可点。
- IP 面板（`Connect ROS` / `Disconnect`）由 `PlaceAboveVideo` 放在视频画面上方：启动时（头部被追踪后）和重新居中后，按头部高度放置，使面板内容的下沿在视频上沿之上约 3°，并朝向用户。平视时不挡视频，需要时抬头操作。
- `Disconnect` 会断开两个 ROS 连接，并**同时关闭夹爪遥操作**：下次连接后要在夹爪面板上重新打开，重连不会让夹爪自己动起来。头部控制在重连后会直接恢复。
- **未做**：IP 面板仍一直显示。误点 `Connect` 会让两个连接重连，误点 `Disconnect` 会断开连接并关闭遥操作；两种情况 GARMI 侧都会超时保持（安全，但会中断控制）。

---

## 5. GARMI 侧（在 GARMI 的 ROS 2 仓库中开发）

要求和建议见 [Gripper_ROS_Interface.md §5](Gripper_ROS_Interface.md#5-garmi-侧需要实现的行为)。要点：

- qb 节点只订阅 `<ns>/qb_softhand/command`，Franka 节点只订阅 `<ns>/franka_hand/command`
- 超时（建议 0.5 s）→ 保持，**绝不自动张开**
- qb：闭合度 → 驱动单位，跟随 50 Hz 流
- Franka：边沿触发，`false→true` → `Grasp`，`true→false` → `Move` 到张开宽度；动作执行中来了新边沿时先停止再执行

---

## 6. 使用步骤（Unity）

场景接线已完成（`ROS_Manager` 上挂了 `GripperTeleopPanel` + `GripperTeleopPublisher`，`Ros` = `ROS_ControlConnection`）。本次更新后：

1. 切回 Unity 让脚本重新编译，Console 无报错
2. 选中 `ROS_Manager`，检查 `GripperTeleopPublisher` 的新字段：`Left/Right Namespace`、`Default Left/Right Gripper`（按实际装的夹爪选）、`Signal` 下的 Franka 阈值；旧的话题字段已被命名空间取代。`GripperTeleopPanel` 的 `Show Signal Plots` 默认打开
3. 保存场景，Build APK，安装（见 [ADB_Quest3.md](ADB_Quest3.md)）

---

## 7. 测试步骤（不做仿真、不单独台架测试）

| 阶段 | 内容 | 通过标准 |
|---|---|---|
| **P0：只有 Unity** | GARMI 侧不启动夹爪节点。先看面板上的信号曲线（青色 = 检测到、黄色 = 已发出），头显连上后在面板上使能，再用 `ros2 topic hz / echo` 在 GARMI 侧核对 command 和状态话题（命令见接口文档 §6） | 使能前什么都不发；使能后每侧只有当前类型的 command 话题约 50 Hz；qb 数值跟随输入、Franka 只在越过阈值时翻转；手柄 ↔ 手自动切换、`teleop_source` 正确；手离开视野 → `NONE` 且值不变；Franka 的 Latch / Hold 两种模式开合点正确；换来源时出现 `match` 并在追上后接管；遥操作开着时类型按钮不可点；关掉后切换类型，`gripper_type` 和 command 话题随之切换 |
| **P0b：标定** | 看面板上的 `cm` / `curl` 读数，把张开/闭合时的实际值填进 `Signal`，重新打包 | 两种模式都能稳定到 0 和 1；Franka 开/合手感合适（必要时调阈值） |
| **P1：GARMI 侧节点** | 在 GARMI 仓库中实现后，先用 `ros2 topic pub` 模拟 app（接口文档 §6），再接头显 | 映射正确；超时保持、不张开；Franka 只在边沿动作 |
| **P2：装在机器人上** | **最低速度/力**起步，急停在手边，先不夹物体，再夹软物体 | 全开/全闭到位；追踪丢失、换输入源、断网时夹爪保持；左右互不干扰；与头部控制同时运行正常 |

---

## 8. 安全要点（直接上机器人）

1. 遥操作**默认不使能**，需在 VR 面板手动开启；从未有过有效输入的那一侧不发布
2. 追踪丢失 → 保持；换输入源 → 接管前保持；网络断开 → GARMI 侧超时保持；**任何异常都不自动张开**
3. 夹爪类型只能在遥操作关闭时修改；每个驱动节点只订阅自己类型的话题
4. 物理行程限制和力/速度参数只在 GARMI 侧
5. 首条命令不受 Unity 限速约束 → GARMI 侧速度/力按最保守值起步
6. Meta 系统手势：惯用手在捏合模式下掌心朝向头显时只张不合，握拳模式下只在菜单捏合时保持；非惯用手不限制（见 4.2）
7. 急停按钮始终在可及范围内

---

## 9. 进度与待办

- [x] Unity：两路扳机 + 手追踪（捏合/握拳）+ 仲裁 + 接管 + 限速 + 保持 + 使能 + VR 面板 + 状态话题
- [x] Unity：qb SoftHand / Franka Hand 两种夹爪，每侧在 VR 中切换，按类型分话题
- [x] Unity：VR 面板中的信号曲线（检测到的输入 vs 实际发出的命令 + 输入源），用于调试
- [x] 接口文档 v1.2（[Gripper_ROS_Interface.md](Gripper_ROS_Interface.md)）
- [ ] Unity：重新编译、检查 Inspector、Build APK
- [ ] P0 / P0b 测试与标定
- [ ] GARMI 仓库：qb 节点、Franka 节点（按接口文档 §5）→ P1
- [ ] P2 上机器人
- [ ] 可选：VR 内一键标定；连接后隐藏 IP 面板；Franka 按比例控制开口（`franka_hand/width`）

---

## 附：关键 API 速查

| 用途 | API |
|---|---|
| 获取手 | `SubsystemManager.GetSubsystems(List<XRHandSubsystem>)` → 取 `running` 的那个 → `.leftHand` / `.rightHand`（`XRHand`） |
| 手是否追踪 | `XRHand.isTracked` |
| 关节位姿 | `hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out Pose p)`（`IndexTip` 同理） |
| 手指弯曲 | `hand.CalculateFingerShape(XRHandFingerID.Middle, XRFingerShapeTypes.FullCurl).TryGetFullCurl(out float c)`（`UnityEngine.XR.Hands.Gestures`） |
| Meta 捏合值 / 标志 | `MetaAimHand.left / .right` → `.pinchStrengthIndex`、`.aimFlags`（`MetaAimFlags.SystemGesture` / `DominantHand` / `IndexPinching` / `Valid` / `Computed`） |
| 扳机 | `new InputAction(..., "<XRController>{LeftHand}/{Trigger}")`，追踪 `<XRController>{LeftHand}/isTracked` |
| 发布 | `ros.RegisterPublisher<Float64Msg>(topic)` / `BoolMsg` / `UInt8Msg` / `StringMsg`（`RosMessageTypes.Std`） |
