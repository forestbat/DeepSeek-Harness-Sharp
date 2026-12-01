# 0.5.0 通用 Agent 基础设施设计与契约说明

本文档定义 0.5.0 版本引入的长期 Agent 身份、消息总线、统一执行路由、协作室、Agent 发现与显式信任、外部通道与 Mesh 协议的接口契约、安全边界、存储布局及性能预算，供评审与后续维护直接对照。

## 1. 身份模型（`AgentId` 与 `SessionId`）

### 1.1 映射关系与基数

- 一个 `AgentId` 表示跨越多次会话与进程重启的长期 Agent 身份；一个 `SessionId` 表示单次对话与工具执行上下文。
- 映射关系为 `AgentId : SessionId = 1 : N`。每个 `AgentProfile` 维护当前活跃会话 `ActiveSessionId` 与历史关联会话列表 `SessionIds`（`src/Dsh.Core/AgentIdentity.cs`）。
- 单个 `SessionId` 在同一时刻只能归属于一个 `AgentId`，不允许跨 Agent 共享同一会话文件或归属权。

### 1.2 `AgentId.FromSession` 的适用边界

- 默认未显式指定 `AgentId` 启动的交互式会话、一次性子代理或尚未绑定长期身份的历史会话，使用 `AgentId.FromSession(sessionId)` 生成与会话同值的逻辑身份，避免在单会话场景强行写 `profiles.json`。
- 通过 `IPersistentAgentManager.CreateAsync` 创建的长期 Agent 必须使用独立身份（显式传入 `AgentId` 或 `AgentId.New()`）；其后续挂载或唤醒新会话时，新会话通过 `SessionLogHeader.AgentId` 与 `AgentProfile.SessionIds` 绑定回原 `AgentId`，不得再以新会话 id 反推新 `AgentId`。

### 1.3 旧会话迁移与多会话并发

- 无 `SessionHeader.AgentId` 的历史会话在 `ISessionPersistence.Stat` / 读取时保持为 `null`，按需回退到 `profiles.json` 的 `SessionIds` 索引或 `AgentId.FromSession(sessionId)`；一旦被 `AttachSessionAsync` 或消息投递关联到持久 Agent，后续写入按持久档案归属校验。
- 同一个 `AgentId` 同一时刻只允许一个 `ActiveSessionId` 在进程内作为 live runtime 运行（由 `PersistentAgentManager` 对每个 `AgentId` 持有的锁串行化创建、唤醒、切换与挂起）。历史非活跃会话只读查阅，不与当前活跃会话并发执行回合。

### 1.4 `DelegationDepth` 传播规则

- 每次本地委派或子代理派生时，若未显式覆写，子会话继承父会话的 `DelegationDepth + 1`；通过 `AgentDispatchRequest.EnforceDelegationDepth` 控制是否在超限时拒绝创建，防止无界递归派生。

---

## 2. 消息投递语义

### 2.1 投递保证与幂等去重

- 消息总线（`IAgentMessageBus` / `AgentMessageBus`）提供**进程内存去重 + 重启后持久化边界检查**的至少一次（at-least-once）投递语义：
  - **进程内**：按 `(TargetAgentId, EnvelopeId)` 与 `(TargetAgentId, IdempotencyKey)` 做并发预留去重。
  - **重启恢复**：从离线信箱重放并投递到新/恢复会话前，检查最近会话事件窗口及离线信箱持久化状态，过滤已落盘且带有相同 `EnvelopeId`/`IdempotencyKey` 的消息。
- 进程内去重索引需设置上界与淘汰策略（按 FIFO 淘汰最旧条目），防止长跑过程无限膨胀；跨进程/重启后不保证无限期全历史去重，仅覆盖近期去重窗口与未消费离线队列。

### 2.2 离线信箱与排序

- 目标 Agent 在线且 `TargetSessionId` 匹配时，走实时路径（`DeliveredLive`）；目标处于 `Suspended` 或离线且 `WakeIfSuspended == true`（并且存在持久档案）时先唤醒再投递（`WokeAndDelivered`）；其余情况写入 `IOfflineMailboxStore`（`QueuedOffline`），并在 Agent 下次唤醒时按入队顺序冲刷。
- 离线信箱按单 Agent 配额上限运行：超出单个 Agent 队列上限或超龄条目按配额拒绝或淘汰最旧条目，避免无限制堆积。

### 2.3 `DeliveredLive` 与 `WokeAndDelivered`

- `DeliveredLive`：发送时目标 Agent 的目标会话已在当前宿主内存中活跃运行，消息直接注入其 `Inbox` 与会话事件流，不触发冷启动或离线信箱唤醒流程。
- `WokeAndDelivered`：发送时目标 Agent 未加载或处于 `Suspended`，由总线调用 `IPersistentAgentManager.WakeAsync`/`WakeSessionAsync` 完成恢复后再注入，可用于调用方区分冷启动延迟与唤醒事件归因。

### 2.4 双份存储原因与体积预算

- 每条投递到 live 会话的消息在会话日志中写入一条 `AgentEnvelopePayload`（审计来源、信任等级、意图、相关性、去重键）与一条 `InboxSplicePayload`（模型上下文实际可见的 `UserMessage`）。两者语义不同：`AgentEnvelopePayload` 是传输与权限审计记录，`UserMessage` 是 LLM 提示词投影输入。
- 单条代理间消息建议控制文本正文在数十 KiB 以内（大块产物优先通过文件引用或 `SwarmBoard` / workspace 路径传递），避免放大 JSONL 与数据库日志体积。

---

## 3. 信任模型与威胁模型

### 3.1 四档信任等级矩阵

| 信任等级 | 授予方 | 校验层 | 允许能力 |
|---|---|---|---|
| `OwnerHuman` | 本地主机用户、未设置 token 的本地回环 Host 连接、或持有 Owner 凭据的会话调用方 | `RemoteHostServer` / `AgentMessageBus` / `MeshAuthorization` | 全部读写、控制意图（`Control`）、审批裁决、房间与信任管理 |
| `DelegatedHuman` | 由 `Owner` 通过房间邀请（非 Owner 角色）或显式授权加入的远程协作者 | `RemoteHostServer` + `CollaborationRoomService` + `AgentMessageBus` | 在受限房间及被授权范围内发消息/读消息，不具备宿主 `Admin` 与 `ManageMembers` 权限（`Approver` 仅可额外审批） |
| `TrustedPeerAgent` | 经本地运行时确认归属且未被外部污点污染的同源 Agent，或显式授予 `AgentTrustPermissions` 的已发现 Agent | `AgentEnvelopeFactory` + `AgentMessageBus` + `IAgentExecutionRouter` | 发送 `Notify`/`Task`/`Steer`/`Control`（受信任权限位约束）、跨 Agent 协作；受当前回合污点传播限制 |
| `ExternalAgent` | 外部 webhook/通道（签名已验或未验）、未显式授信的第三方 A2A/发现卡片 | `ChannelAdapters` + `ExternalChannelRouter` + `AgentMessageBus` + `AgentLoopAgent` | 严禁发送 `Control` 意图；触发委派与工具调用时保留外部污点，禁止自动越权审批 |

### 3.2 `AgentTrustPermissions` 准入执行与“发现 ≠ 授权”

- `IAgentDiscoveryService` 发现或导入的卡片默认仅代表“可见端点”（`Discovered`），**不自动赋予**消息投递或任务委派权限。
- 除内置受管本地/同宿根 Agent 与显式以内部工具身份创建的受信任同伴外，跨边界/外部或带来源卡片标识的实体在 `AgentMessageBus` 投递消息与 `IAgentExecutionRouter` 委派任务时，按其关联的 `AgentTrustRecord.Permissions`（`AllowMessaging`、`AllowTaskDelegation`、`AllowRoomParticipation` 等）校验；未授信或已被 `RevokeTrust` 的目标直接拒绝，而不是仅在 GUI 展示状态。

### 3.3 回合污点整轮保持

- 一旦本回合从 `Inbox` 取入一条 `MessageTrustLevel.ExternalAgent` 消息（例如外部 webhook 触发或外部远端注入），`AgentLoopAgent` 在**整个当前回合**维持 `AgentTurnAttribution.Current` 为外部不可信上下文：
  - 该回合内后续调用高风险工具必须经过交互审批；
  - 该回合内代理转发出的子消息/子代理请求继续保留 `ExternalAgent` 等级并降级 `Control` 意图，不因“经由本地 Agent 中转一次”而被洗白。
- 直到该回合 `TurnEnd` 结束且下一轮由更高信任来源触发时，污点才结束；这是防止间接提示词注入的刻意安全设计。

---

## 4. 执行后端选择规则与远端上下文

### 4.1 后端选择与路由

- `AgentExecutionRouter` 采用**后注册优先 + 首个 `CanHandle` 命中**策略（`LocalAgentExecutionBackend` 在构造时最先注册，插件按启动顺序后注册覆盖同名/专用前缀）。这样在未显式指定 `PreferredBackend` 且 `TargetId` 带协议前缀（`fleet:`、`a2a:`、`ma2a:`、`acp:`）时，专用后端先于本地兜底被选中；未指定前缀与后端时则落回显式匹配或本地兜底。
- `RemoteExecutionTarget.Available` 是发现/展示层的可达性提示，**不作为静默回退到另一台机器或另一种后端的依据**。当调用方显式指定远端目标（`TargetId` 或 `PreferredBackend`）时，若目标不可用或不支持对应参数，直接返回失败/异常，避免把发往远端机器的任务悄悄在本地执行。

### 4.2 各后端能力与拒绝边界

| 后端 | `TargetId` 前缀 | 唯一能力支持 | 显式拒绝项（`NotSupportedException`） |
|---|---|---|---|
| `Local` | 无（或 `local`） | 完整 `AgentOptions`、`AgentPreset`、`Cwd`、本地 `Session` 挂起/唤醒 | 无（全能力基准） |
| `Fleet` | `fleet:<machine>` | 远端机器工作区会话、`AgentPreset`、`Cwd` | 自定义本地 `AgentOptions` 对象（由远端宿主配置） |
| `A2a` | `a2a:<remote>` | 标准 A2A 任务收发与远端状态查询 | 本地 `Cwd`、本地 `AgentPreset`、自定义 `AgentOptions` |
| `Ma2a` | `ma2a:<endpoint>:<agent>` | 对端节点与直连任务交互 | 本地 `Cwd`、本地 `AgentPreset`、自定义 `AgentOptions` |
| `Acp` | `acp:<profile>` | 外部 ACP 命令行/进程代理会话 | 本地 `AgentPreset`、自定义 `AgentOptions` |

### 4.3 `WaitForCompletion` 与 `contextId` 语义

- `WaitForCompletion = true` 时，`DispatchAsync` 在有界超时预算内等待远端到达终态并填充 `Output`/`Outcome`；`WaitForCompletion = false` 时提交后立即返回非终态快照，由后续事件通知或状态读取获取结果。
- 远端服务端（`DshAgentHandler`）对 `contextId` 的契约：
  - 未携带 `contextId` 的新请求创建新会话并在响应中返回生成的 `contextId`；
  - 携带未知 `contextId` 的续接请求直接返回 JSON-RPC `InvalidParams` 错误，**禁止静默新建空会话**伪装成续聊成功；
  - 客户端绑定校验：由某外部客户端认证/创建的 `contextId` 仅允许同一绑定主体续接或查询，防止通过猜测 `SessionId`/`AgentId` 向他人会话注入内容。
- 客户端与工具复用统一上下文映射规则（`A2aContextMapping` / `Ma2aTaskMapping`）：仅在复用同一 `SessionId` 或显式传入既有 `context_id`/`task_id` 时延续会话，不将随机新建 `AgentId` 误传作历史 `contextId`。
- `A2aRemoteClient.SendAsync` 默认携带 `ReturnImmediately = true` 获取服务端 `taskId` 后再按需等待或取消，以便在调用方 `CancellationToken` 触发时立即发送 `CancelTask` 而非阻塞在单次长连接 POST 中。

---

## 5. 状态变更与完成通知模型

- `Session.Append` 在多写者并发时由持有排空权（drainer）的调用线程串行排空已提交事件并派发 `Appended` 订阅者；因此 `AgentLoopAgent` 通过实例字段 `_activeTurnAttribution` 显式携带回合相关性，不在 `Session.Appended` 回调中假设 `AsyncLocal` 与当前回合线程一致。
- 目标模型为**事件驱动完成通知，取消热循环轮询**：
  - 本地后端通过 `IAgentMessageBus.Subscribe` 监听 `TurnCompleted`/`TurnFailed` 或会话回合结束事件触发句柄完成；
  - 远端后端在支持推送或连接状态回调时由推送驱动本地缓存快照更新，`GetStatusAsync` 默认读取或按需低频刷新，不再以 `50ms` 紧循环叠加内层 `250ms/300ms` 轮询放大 RPC 次数。
  - 所有远端连接、派发、等待与取消均配置明确的有限 deadline（例如默认连接/单次 RPC 超时与可配置的远端任务总上限），并禁止在互斥锁内建链或拉起子进程。
- **单次操作预算**：
  - 每次 `AgentMessageBus.SendAsync` 对已加载 agent 在 0 次全量 `profiles.json` 解析、仅在必要时执行单次状态/会话追加的前提下完成。
  - 每次 `GetStatusAsync` 本地路径应是内存级状态读取（不扫描整份日志、不与写锁争抢）。

---

## 6. 协作室与 `SwarmBoard` 边界

- **职责划分**：
  - `SwarmBoard`（`Dsh.Board`）负责**内存级会话实时协作看板**：同一任务的多会话（或显式 `board_id`）之间发布进度（`INFO`/`ASK`/`RESULT`/`HOLD`/`VETO`）与文件行级软占用声明（`board_claim`），执行单条 4 KiB、单板 1000 条、2 MiB 配额上限。
  - `CollaborationRoomService`（`Dsh.Collab`）负责**持久化多方协作室**：房间目录、成员名册（`RoomParticipant`）、角色 RBAC（`Owner` / `Approver` / `Collaborator` / `Observer` / `AgentParticipant`）、房策略（`RoomPolicy`）、邀请创建/校验/撤销、以及房间内对 `AgentParticipant` 的 `@` 定向唤醒与归因注入；房间元数据保存在 `<home>/collab/rooms.json`，消息采用仅追加 JSONL 日志 `<home>/collab/messages/<room>.jsonl` 持久化（并对齐执行单条 4 KiB、单房 1000 条、2 MiB 配额上限），避免每次发言整份重写所有房间元数据。
- **模型何时使用哪组工具**：
  - 当本地同一任务的多会话需要快速协调进度或声明文件行级占用时，使用 `board_*`；
  - 当协作需要跨人类/远程协作者与 Agent 的邀请准入、角色分权（例如 `Observer` 只读、`Collaborator` 禁 `ManageMembers`）、跨重启持久化时间线与定向唤醒休眠 Agent 时，使用 `room_*`。

---

## 7. 房间 RBAC 矩阵与邀请、Host 能力契约

### 7.1 房间角色 × 动作矩阵

| 角色 | `read` | `post` | `prompt-agent` | `approve` | `invite` | `manage-members` |
|---|---|---|---|---|---|---|
| `Owner` | 允许 | 允许 | 允许 | 允许 | 允许 | 允许 |
| `Approver` | 允许 | 允许 | 允许 | 允许 | 拒绝 | 拒绝 |
| `Collaborator` | 允许 | 允许 | 由 `AllowCollaboratorPrompts` 决定 | 由 `AllowCollaboratorApprovals` 决定 | 拒绝 | 拒绝 |
| `Observer` | 由 `AllowObserverRead` 决定 | 拒绝 | 拒绝 | 拒绝 | 拒绝 | 拒绝 |
| `AgentParticipant` | 允许 | 允许 | 允许（自身/协作范围内） | 拒绝 | 拒绝 | 拒绝 |

### 7.2 邀请生命周期与凭据形态（对原 PR 描述的更正）

- 原 PR 摘要中的“单次 HMAC 签名邀请”描述有误，现行契约为：邀请令牌是由 CSPRNG 生成的高熵随机不透明 bearer token；**创建接口仅在返回给创建者时返回明文 token 一次，服务端与 `rooms.json` 中仅持久化 `SHA-256(token)` 哈希摘要**，校验时使用固定时间比较（`FixedTimeEquals`）。
- 邀请支持过期时间（`ExpiresAt`）、最大使用次数（`MaxUses`）与显式撤销（`Revoked`），并且**禁止签发 `RoomRole.Owner` 邀请**（`Owner` 仅限房间创建者本人）。

### 7.3 未认证本机连接与邀请能力视图

- 当 Host 未配置 host token（单用户本地回路/受信任进程内调用）且未使用邀请握手时，连接视为单用户本机操作，默认以 `RoomRole.Owner` 身份运行；一旦启用 token 或通过邀请接入，所有权限经由单一共享模块 `MeshAuthorization` 判定。
- 邀请连接向客户端通告的可见能力列表由同一套 `MeshAuthorization.FilterVisibleCapabilities` 推导，使“通告允许的能力集合”与实际 `Authorize(HostAction.*)` 准入表保持同源一致（例如允许 `SendMessage` 的 `Collaborator` 邀请连接不再出现能力表缺少对应消息协议能力却能发消息的矛盾）。
- TUI `/room` 与 `/discover` 斜杠命令通过当前会话关联主体/上下文解析调用者身份，不再硬编码 `"owner"`，使 `Collaborator`/`Observer` 视角在本地命令中同样生效。

---

## 8. 协议兼容（`HostProtocol.Version == 2`）

- 帧编解码、握手顺序与既有 RPC 方法签名均未破坏性变更，因此 `HostProtocol.Version` 保持 `2`。
- 新增的 19 个 `host.mesh.*` 方法与 `host.mesh.changed` 通知（`src/Dsh.RemoteHost.Contracts/MeshProtocol.cs`）通过握手/info 的 `capabilities` 字段声明（`agents.mesh`、`collab.rooms`、`agents.discovery`、`channels.ingress`）：
  - 新客户端先检查能力位再订阅或调用对应 `host.mesh.*` 方法；
  - 旧客户端忽略未识别的通知并在不调用未声明方法的前提下保持正常兼容。
- 仅当修改 `host.hello` 握手载荷必选语义、帧编码或既有非可选 RPC 方法的破坏性返回格式时，才递增 `HostProtocol.Version`。

---

## 9. 存储、HTTP 监听、触发器与 GUI 边界

### 9.1 新增状态目录与文件锁契约

| 目录（`<home>` 下） | 存储内容 | 格式与写入原语 |
|---|---|---|
| `<home>/agents/` | `profiles.json`、离线信箱 `mailbox/*.json` | 由 `Dsh.Runtime.OwnerOnlyAtomicFile` 提供跨进程 `.lock` 文件（Unix 0600，目录 0700）、临时文件 `Flush(flushToDisk: true)` + `File.Move` 原子替换；同步与异步路径均强制刷盘 |
| `<home>/collab/` | `rooms.json`、`messages/<room>.jsonl`、`trust.json` | 元数据与信任表由 `OwnerOnlyAtomicFile` + `RevisionSnapshotPersister` 原子落盘；房间消息以仅追加 JSONL 落盘（单条 4 KiB、单房 1000 条、2 MiB 上限） |
| `<home>/channels/` | `bindings.json`、`triggers.json`、`dedup.*` | 同上 `OwnerOnlyAtomicFile` + `RevisionSnapshotPersister`；去重窗口受限于有界容量并采用增量/周期落盘策略，避免每次 webhook 全量重序列化 |
| `<home>/schedules/` | 唤醒索引 `wake-index.json` | 索引为空时删除文件；其余由 `OwnerOnlyAtomicFile` 读写 |

- **`storage.session_store.backend: database` 下的分工**：会话事件日志、会话头（含 `AgentId`）与快照存入数据库；`profiles.json`、离线信箱、`rooms.json`、`trust.json`、通道配置与唤醒索引仍以用户独占目录中的原子文件维护。房间成员元数据（`rooms.json`）与消息记录非分布式两阶段事务，崩溃一致性以单文件原子替换与幂等重放为边界。

### 9.2 本地 HTTP 监听与 Discord 接入现实边界

- `ChannelWebhookListener` 复用仓库已有的 `Dsh.Transport.HttpRequestReader`（有限长度头部与正文读取），基于 `TcpListener` 实现而不是引入 Kestrel，目的是保持 CLI/Host NativeAOT 编译产物体积可控与插件零 ASP.NET Core 运行时依赖。
- 监听端强制执行：
  - 基于 `SemaphoreSlim` 的在途并发上限与停机排水等待（停止时先关停监听与完成在途请求，再释放路由器与持久锁）；
  - 区分“请求读取超时”与“投递处理取消”；
  - 捕获瞬时 `SocketException` 并维持活跃状态一致性；
  - 非回环地址监听强制要求配置监听认证 token，未配置则拒绝启动。
- **关于 Discord 的现实说明（更正原 PR 描述）**：Discord 官方交互 webhook 要求 Ed25519 验签，且 Discord 不会直接把普通频道 `MESSAGE_CREATE` 推送到任意 webhook URL。当前 `discord` 适配器验证的是 `X-Hub-Signature-256` 或 `x-webhook-token` 签名与时间戳/消息幂等键，**面向自托管 Discord Gateway Relay → 本地 HTTP 监听器的桥接架构**，而非直接挂载 Discord 原始 Ed25519 Interactions Endpoint。

### 9.3 三个“规则 → 动作”模块边界

- `Dsh.Ide/Triggers`：绑定 IDE 打开、文件写入后、工具错误等编辑器行为（打开工作区/文件/diff）。
- `Dsh.Schedule`：基于时间与 cron 表达的持久化定时唤醒账本，负责到点唤醒未加载会话与失败退避。
- `Dsh.Channels/AutomationTriggerEngine`：监听 `IAgentMessageBus` 运行时事件与外部 webhook 事件，向目标 `AgentId` 投递任务提示词；与编辑器触发器共享通配符规则匹配原语，职责上分别对应“编辑器 UI 动作”、“定时调度”、“外部/总线事件联动”。

### 9.4 `AgentMeshViewModel` 职责边界

- `AgentMeshViewModel` 作为主窗口 Mesh 工作区标签页的聚合视图模型，统筹 Agent/调度、实时消息/信箱、协作室/发现、通道/触发器四个子页：四者共用同一套 `RemoteMeshSnapshot`、`host.mesh.changed` 实时推送订阅与跨子页选中上下文（例如选中房间或发现卡片后直接向目标 Agent 发送消息），因此不拆分成四个孤立订阅源，也避免与负责远端机器连接管理的 `MachinesViewModel` 混淆。后续若单个子页出现独立的复杂表单或编辑器状态，可按子视图状态类下沉而不改变单一快照同步源。

### 9.5 跨程序集 JSON AOT 上下文同步规则

由于契约层与插件分层（`Dsh.Core` 不能反向引用业务插件），仓库中存在多个 `JsonSerializerContext`。修改任何跨模块传输或落盘 DTO（增删字段、改枚举值或新增多态子类）时，必须同步核对以下上下文的 `[JsonSerializable]` 注册并运行 AOT 静态序列化验证：

| 上下文 | 所在程序集 | 覆盖 DTO 范围 |
|---|---|---|
| `DshCoreJsonContext` | `Dsh.Core` | `AgentId`、`AgentProfile`、`AgentEnvelope`、`Room*`、`AgentTrust*`、`Channel*` 等公共契约 |
| `DshAgentJsonContext` | `Dsh.Agent` | `agent_*` 工具输入输出、`AgentProfileRegistration`、`AgentDeliveryResult`、`AgentEventSubscription` |
| `DshPersistenceJsonContext` | `Dsh.Persistence` | `AgentDirectoryDocument`、离线信箱落盘文档 |
| `DshCollabJsonContext` | `Dsh.Collab` | `rooms.json`、`trust.json` 持久化文档、发现卡片与协作工具输出 |
| `DshChannelsJsonContext` | `Dsh.Channels` | `bindings.json`、`triggers.json`、`dedup` 持久化文档与外部事件摘要 |
| `MeshProtocolJsonContext` | `Dsh.RemoteHost.Contracts` | `RemoteMesh*`、`host.mesh.*` RPC 请求与响应 |
| `DshScheduleJsonContext` | `Dsh.Schedule` | 调度账本与 `ScheduleWakeEntry` 唤醒索引 |

---

## 10. 测试矩阵与验收分级

| 类别 | 覆盖范围 | 外部依赖形式 | CI 触发方式 |
|---|---|---|---|
| **核心契约与存储单元测试** | 身份、信箱、文件锁、权限矩阵、触发匹配、A2A/MA2A/Fleet/ACP 状态映射 | 全内存或本地临时目录，无真实外网请求 | 默认快速回归集必跑 |
| **本地传输与端到端组件测试** | `IAgentMessageBus`、`PersistentAgentManager`、`CollaborationRoomService`、`AgentDiscoveryService`、`ChannelWebhookListener`、`MeshHost`、GUI 视图模型 | 真实本地 Loopback HTTP / UDS / 文件系统 / `V050MockDeepSeekServer`（本地 Kestrel 脚本化 SSE 响应，非真模型） | 默认快速回归集必跑 |
| **AOT 与程序集边界检查** | `PluginReferenceRulesTests` 与 PublishAot/trim 兼容性验证 | 静态程序集引用图与 MSBuild 裁剪发布 | PR CI 必跑 |
| **真实 LLM 冒烟测试** | 端到端提示词与真实 DeepSeek API 回路 | 标注 `[Trait("Category", "LlmSmoke")]`，需要真实 API 凭据 | 快速测试按 `-trait-` 过滤，需显式开启或发版验证 |

v0.5.0 新增与重组测试文件按外部依赖边界划分如下：

| 测试文件 | 验证模式 | 是否调用真实 LLM / 外部平台 |
|---|---|---|
| `PluginReferenceRulesTests.cs` | 静态程序集引用图检查 | 否（全静态分析） |
| `AgentExecutionOrchestrationTests.cs` | 内存 Router/Backend 替身与协调工具状态流 | 否（内存替身） |
| `ScheduleServiceTests.cs` | 临时目录 + `FakeTimeProvider` 调度与重试回归 | 否（脚本化 `WakeSession`） |
| `MeshAndGuiRegressionTests.cs` | Avalonia 无头 UI 调度 + 内存 `IWorkspaceClient`/`IWorkspaceMesh` 替身 | 否（无头 UI + 内存替身） |
| `AgentIdentityMessagingTests.cs`、`AgentLifecycleAndBusRegressionTests.cs` | 本地真实 JSONL/SQLite/文件锁持久化 + `V050MockDeepSeekServer`（本地 Kestrel HTTP/SSE） | 否（真实 HTTP/存储，响应脚本化） |
| `CollaborationDiscoveryChannelsTests.cs`、`HostCollabChannelsRegressionTests.cs` | 真实 Loopback Webhook HTTP/HMAC/UDS JSON-RPC + 内存/stub 适配器 | 否（本地环回传输，无外网平台调用） |
| `A2aTests.cs`、`ExecutionBackendsRegressionTests.cs`、`MeshHostAndGuiTests.cs`、`PluginGuiExtensibilityTests.cs`、`V050EndToEndScenarioTests.cs` | 真实 A2A/JSON-RPC/MeshHost/Avalonia 无头宿主 + 脚本化 LLM 适配器或 `MockDeepSeekServer` | 否（真实协议栈，脚本化模型响应） |
| 标注 `[Trait("Category", "LlmSmoke")]` 的端到端用例 | 真实远端模型推理与流式响应回归 | 是（需配置真实凭据；`-trait- "Category=LlmSmoke"` 时跳过） |
