# DeepSeek-Harness-Sharp

一个用 C# 重写的 DeepSeek Harness 实现,初衷是解决原 DeepSeek Harness 在高并发下性能减退和崩溃的问题(TUI 单进程内存占用约 10MB，GUI 单进程内存占用约50-100MB)。

## 安装

从 GitHub Release 下载对应平台的 Release 构建，装到用户目录并注册 `dsharp` 命令:

```bash
# Linux / macOS
curl -fsSL https://raw.githubusercontent.com/forestbat/DeepSeek-Harness-Sharp/master/scripts/install.sh | bash

# Windows (PowerShell)
irm https://raw.githubusercontent.com/forestbat/DeepSeek-Harness-Sharp/master/scripts/install.ps1 | iex
```

安装后新开终端,在任意目录运行 `dsharp` 即可启动 TUI。

可用环境变量: `DSHARP_VERSION`(版本号或 latest)、`DSHARP_HOME`(安装目录)、`DSHARP_BASE_URL`(镜像基址)、`DSHARP_PROXY`(下载代理)。

## 运行

1. 配置文件:`~/.dsh/settings.yaml`(Linux)/`%USERPROFILE%\.dsh\settings.yaml`(Windows);

   首次运行使用带注释的模板作为默认配置,保存设置时才写入文件,不会覆盖已有配置;插件开关与参数写在 `plugins:` 段。
2. 测试性构建与运行:
   ```bash
   dotnet build # 只构建不运行
   dotnet run --project DeepSeek-Harness-Sharp/DeepSeek-Harness-Sharp.csproj  # 执行构建并启动
   DeepSeek-Harness-Sharp/bin/Debug(Release)/net11.0/dsharp 启动构建结果
   ```
   `DSH_HOME`(或 `settings.yaml` 的 `storage.root`)可以指定独立的配置/会话目录,便于用不同配置试跑构建产物。

   ```bash
   # 默认入口: 交互式 TUI
   dsharp --gpu # 使用GPU加速渲染，会启动独立窗口
   # 无头单次任务
   dsharp -- headless "跑一遍测试"
   # 从磁盘恢复已退出的对话
   dsharp (tui) --session <session-id>  # 启动/恢复特定会话，加入--gpu参数则在独立 GPU 窗口恢复
   dsharp (tui) attach <session-id> # 同上
   # 后台 PTY 会话管理(守护进程按需自动拉起, 无需手动启动)
   dsharp (tui) list  # 列出 daemon 管理的 PTY 会话
   dsharp (tui) attach <pty-id>  # 接回仍在运行的后台会话(`pty-id` 标识 daemon 管理的进程)，加入--gpu参数则在独立 GPU 窗口恢复
   ```

   注意：Linux 上 `vk` 后端要求 glibc >= 2.33(ppy.SDL3-CS 要求), 老系统请用 `gl` 或升级 glibc; GPU 后端不可用时 dsharp 会自动回退到 CPU 模式。

3. 使用 `/plugins` 命令族添加、卸载和管理插件；也可以将插件放进 `<安装目录>/plugins/`，启动时按当前执行角色、权限与沙箱设置发现和加载。托管插件模板见 `templates/managed-plugin`，原生示例见 `tests/Dsh.NativePluginSample`。
4. dsharp日志默认位置为`<home>/logs/dsh-YYYYMMDD.log`，可以在 `settings.yaml`→`logging:` 中配置它们(TUI 下强制关闭)。

### 设置变更审批

模型通过文件工具或 `plugin_manager` 修改当前 `settings.yaml` 时，按安全规则审批并展示脱敏 diff；拒绝、取消或文件已被人工修改时，不写入旧提案。
确认前请检查自定义秘密，自动脱敏不覆盖所有名称或格式。
人工配置命令和 GUI 保存不触发模型审批。

安全规则与配置示例见[配置模板](src/Dsh.Boot/Profiles/Templates/settings.yaml)，可在 GUI 安全页或直接编辑 `settings.yaml` 配置。

## 不同于原版 DSH 的功能

### TUI

Dsh.Tui 工作逻辑类似于 tmux，会启动守护进程和伪终端，为 AI 任务保活，以防用户退出终端或网络抖动时，任务自动终止；此外，TUI还支持 Vulkan/OpenGL GPU 渲染加速，如果你使用 llama.cpp 部署模型，可以使用同一个 Vulkan 后端，实现原生命令行。

<details>
<summary>TUI 配置</summary>

```yaml
plugins:
  "@deepseek-ai/dsh-tui":
    gpuBackend: auto          # auto|vk|gl|cpu
    vsync: true
    keys:
      overview: F5
      newSession: "Ctrl+X Ctrl+N"
      splitPane: "Ctrl+X |"
    keySequenceTimeoutMs: 1500
    highlightColor: "#7fd1ff" # 支持真彩色颜色配置
    dividerColor: BrightBlack
```
</details>

<details>
<summary>0.4.0：ChoicePrompt 问答与审批</summary>

- 问答与审批接管键盘和鼠标，不向聊天、全局快捷键或 shell 穿透；关闭后恢复聊天草稿、光标和焦点。
- 方向键与 `Home` / `End` 导航，`Space` 或 `1-9` 选择，`Tab` / `Shift+Tab` 切换选项、自定义输入、提交和取消，`Enter` 确认；滚轮或 `PageUp` / `PageDown` 浏览长内容，支持中文折行后的点击与悬停。
- 问答 `Esc` 取消整个题组并丢弃部分答案，返回 `{"status":"dismissed","answers":[],"reason":"user_cancelled"}`，区别于没有问答提供者或服务错误。
- 审批提供 `Allow once` (`y`)、`Always` (`a`，仅当前会话的该工具，fork 不继承)、`Reject` (`n`) 和 `Cancel` (`c` / `Esc`)；取消不放行工具或取消整个回合，带 `Ctrl` / `Alt` 的快捷键不授权。
- GUI/Web 使用相同的选项和结果契约；Host 待决投影与 request id 为唯一权威，先答者生效。GUI 主聊天只自动打开当前机器、当前会话的提示，其他提示可从通知中心回答；调用方撤销等待会移除自己的请求。
- 仅在 Host 宣告 `decision-cancellation-v1` 时启用问答整组取消与审批 Cancel；旧 v2 Host 显示 Unsupported、保留未决项，正常回答与拒绝仍可用。ACP 按实际提供的选项启用按钮，不代用更高权限，未被接受的响应保留待决状态。

</details>

### GUI

本项目的 GUI 使用 Avalonia UI 原生实现，与 TUI 共用配置、会话和命令，双击安装包里的`dsh-gui.exe`即可打开，也可以从命令行启动。
流式输出默认跟随底部；使用滚轮或 PageUp 离开底部后，新增输出保留当前文字的屏幕位置，回到底部后恢复跟随。
展开或折叠消息时保留当前阅读位置。

```bash
Dsh.GuiHost/bin/Debug/net11.0/dsh-gui.exe   # Windows
dsharp gui                                  # 从控制台宿主进入 GUI
```

<details>
<summary>GUI 配置</summary>

```yaml
plugins:
  "@deepseek-ai/dsh-gui":
    theme: dark               # dark|light|system
    fontSize: 13.5
    closeAction: tray         # tray|quit|ask
    workspaceView: solution   # solution|filesystem
    sidebarVisible: true
    gpu: { enabled: true, adapter: auto, backend: auto }
    window: { rememberBounds: true }
```
</details>

插件无需替换整个 `gui` 入口，即可通过 `GuiWorkbench` 服务自定义工作台侧栏导航页、主窗口顶栏操作区、会话顶栏动作、会话横幅面板、底部状态栏以及「插件市场」分区面板，并可在「插件市场」或通过 `/plugins reload <包名> [路径]` 在运行期热加载与原地热重载。

桌面端连接独立运行的本机 Host 时，请在桌面端管理需要即时更新界面的插件。
从桌面发起的操作会同步本机 Host 和 GUI 的插件状态。
从其它进程直接修改插件后，重开 GUI 即可载入磁盘上的版本。
开启插件沙箱时，原地更新请传入与已安装制品同名的新 DLL 路径。

### 编辑器与 IDE 支持

`@deepseek-ai/dsh-ide` 提供外部编辑器启动、文件/行列定位、diff、历史记录和客户端桥接等功能。

```text
/ide list
/ide doctor
/ide open README.md --line 1 --column 1 --pick
/ide open --changed
/ide diff --git --pick
/ide diff --checkpoint --pick
/ide status
/ide why
```

用户可以在 GUI 的「设置 → IDE 与编辑器」调整编辑器顺序（自动打开机制会选取最上面的一个启动）与触发规则（例如，用户可以配置在打开新会话时，启动想要的IDE）；「打开方式」可选择编辑器及本地/远端目标。

<details>
<summary>IDE 配置</summary>

```yaml
plugins:
  "@deepseek-ai/dsh-ide":
    editors:
      - id: rider
        remote_executables: [/opt/rider/bin/rider]
      - id: vscode
      - id: nvim
    default_editor: auto
    focus: never
    reuse_window: auto
    history:
      timeline: true
      timeline_limit: 50
      window_seconds: 60
    client_mappings:
      - machine: build
        source_root: /home/dev/project
        destination_root: C:\work\project
        kind: local_mirror
```
</details>

### 多机与远程会话

dsharp 有完善的多机远程支持(Dsh.Fleet)，同时可以在 GUI 中直接配置远程机器、打开远程工作区。

示意图：

<img width="1470" height="285" alt="图片" src="https://github.com/user-attachments/assets/f0208d99-8c2d-490a-a97b-6606bd8f2dc3" />

<img width="1703" height="833" alt="图片" src="https://github.com/user-attachments/assets/7548b1a8-8732-4241-8384-f1b62fa70570" />

运维命令：
```bash
dsharp machine list | add | remove | test | deploy
dsharp session list [--machine build]
dsharp session attach build/<id>
dsharp session stop build/<id>
dsharp doctor [--machine build]
dsharp host serve
dsharp machine proxy build show | set | test | clear
dsharp machine tunnel build set | show | test | use | direct | clear
dsharp doctor --proxy-layer ssh | local_outbound | remote_outbound
```

<details>
<summary>Fleet 配置</summary>

```yaml
fleet:
  machines:
    - name: build
      kind: ssh
      host: build.internal
      user: dev
      auth: key            # agent | key | password
      keyPath: ~/.ssh/id_ed25519
  deploy:
    autoDeploy: true

network:
  outbound_proxy:
    url: http://127.0.0.1:7890
    bypass: [example.com, "*.example.org"]
    probe_url: https://www.gstatic.com/generate_204
```
</details>

### 多 Agent 协作

目前采取 Agent（主会话）-SubAgent 模式进行多 Agent 协作，支持多个 Agent 构成的森林；SubAgent 之间通过共享看板协调，也可接入 A2A 与外部 Agent。

- SubAgent 支持 `spawn` 独立上下文/`fork` 继承当前上下文两种派生方法，支持后台运行、模型选择、工具过滤与委派深度等功能或配置。
- 提供工具：`subagent`、`list_subagent_models`、`send_message`（向直系子代或直系父会话发送消息）、`interrupt_agent`、`list_agents`。
- 持久 Agent 协作：提供 `agent_targets`、`agent_spawn`、`agent_wake`、`agent_suspend`、`agent_message`、`agent_subscribe`。
- `agent_*` 仅负责本机持久 Agent，跨机执行走 `machine_*`，当前会话一次性子代理走 `subagent`。
- 多方协作房间（`@deepseek-ai/dsh-collab`）：默认关闭，可在 `settings.yaml` 中启用。该插件提供多 Agent 与宿主协作所需的房间持久化存储、角色权限矩阵与 `HostShare` Space 授权基础能力，并在 `collab` 工具组提供 `room_create`、`room_list`、`room_add_agent`、`room_member_set`、`room_post`、`room_read` 与本地 `/room` 命令族及 `@agent` 定向唤醒与回写；人类交互界面与远端用户实时接入依赖跨机 Mesh RPC 通道，单独启用本插件暂不提供跨端实时交互入口。
- 共享看板：`board_post`、`board_read`、`board_claim`、`board_release`。
- 看板软行锁：按路径和行区间声明编辑意图，以防其他 SubAgent 乱改，`ttl` 到期自动失效。
- 大规模编排：使用 `workflow`(Dsh.Workflow) 管理持久工作流，或用 `run_code`(Dsh.Ptc) 通过 C# 批量启动子 Agent；代码调用与原生工具可以在同一会话中组合，无需切换模式。`workflow` 中的 `agent()` 同样支持通过 `target`/`backend` 将子任务分派到 Fleet、A2A 或 ACP 目标。
- A2A支持：带有 `a2a_card`、`a2a_send`、`a2a_get`、`a2a_list`、`a2a_cancel` 工具，可作 A2A server 或连接远端 Agent；当远端 agent card 未提供 RPC 地址或需要指定入口时，可在 `a2a.remotes.<id>.rpc_url` 显式配置 JSON-RPC 端点。
- 外部 Agent：目前支持 Codex、Claude Code、OpenCode、Kilo Code 或任意 ACP Agent。

<details>
<summary>多 Agent 配置</summary>

```yaml
plugins:
  "@deepseek-ai/dsh-subagent":
    provider: spawn
    toolName: subagent
    enableRunInBackground: true
    backgroundMode: one-shot
    maxDepth: 3
    agentOptions:
      provider: deepseek-official
      model: deepseek-v4-flash
      maxTokens: 8192
    toolFilter:
      allow: [read, grep]
  "@deepseek-ai/dsh-workflow-worker-thread":
    subagentProvider: spawn
    maxRounds: 256

a2a:
  enabled: true
  host: 127.0.0.1
  port: 0
  publicUrl: https://agent.example.com
  authToken: <token>
  skill_id: coding
  skill_name: Coding
  remotes:
    peer:
      url: https://peer.example.com
      rpc_url: https://peer.example.com/rpc # 可选，显式 JSON-RPC 端点
      token: <token>
```
</details>

### 会话、回滚与持久化

可以通过启用`Dsh.Checkpoints`插件，自动生成项目检查点，以便使用`/timestamp`命令回滚。

<details>
<summary>相关配置</summary>

```yaml
plugins:
  "@deepseek-ai/dsh-checkpoints":
    maxPoints: 256
    keepDays: 15

storage:
  root: ~/.dsh
  tool_results:
    max_bytes: 65536
    retain_days: 30
```
</details>

### 插件与扩展

支持托管 JIT 插件与原生 NativeAOT 共享库插件，使用 `/plugins` 命令（`list`、`add`、`enable`、`disable`、`reload`、`remove`）或 GUI「插件市场」管理，也可以按 `plugins/<目录>/` 布局部署到安装目录；原地重载会保留 `settings.yaml` 中的插件参数与权限设置。

| 插件 | 能力 | 使用边界 |
|---|---|---|
| `@deepseek-ai/dsh-ptc` | `run_code` 执行 C# 风格批量工具调用 | 可与原生工具调用混用，不改变 Workflow 生命周期 |
| `@deepseek-ai/dsh-csx` | `run_csx` 执行现有 `.csx` 脚本文件，保留 `#load` 和脚本参数 | 需要已安装的 dotnet-script |
| `@deepseek-ai/dsh-csharprepl` | `run_csharp_repl` 通过真实 CSharpRepl 计算一份完整 C# 输入 | 每次使用独立进程，保留输入内状态但不跨调用持久化 |
| `@deepseek-ai/dsh-tool-creative` | `creative_inspect_list`、`creative_inspect_query` 只读检查服务、配置和工具 | 事件检查暂不可用 |
| `@deepseek-ai/dsh-plugin-manager` | `plugin_manager` 管理插件 | 保留既有审批门禁，不由检查插件自动启用 |

PTC 提供一个临时调试开关（默认关闭），启用后会提示模型优先将独立、非交互的工具操作归并到一次 C# `run_code`，而不是分别发起原生调用（包括并行调用）。

```yaml
plugins:
  "@deepseek-ai/dsh-ptc":
    debug_batching: false
```

#### 插件沙箱

`sandbox.enabled` 默认关闭，可在 YAML、GUI 或 TUI 中启用；切换总开关需重启。
开启后，外部能力插件默认在共享的 OS 沙箱进程执行；编译进应用的插件默认在宿主执行，外部完整 `Context` 插件须显式设置 `execution: host`，代表完整进程内信任。
`plugins.<包名>.permissions` 的 `read`、`write`、`network` 未指定时为允许；`scripts.permissions` 独立控制 `run_csx` 和 `run_csharp_repl`。

<details>
<summary>插件配置</summary>

```yaml
plugins:
  "@deepseek-ai/dsh-memory":
    backend: file
    file: ~/.dsh/memory/project.md
  "@deepseek-ai/dsh-checkpoints": false
  "@deepseek-ai/dsh-toon": false
  "@example/report":
    permissions: {read: true, write: false, network: false}

sandbox:
  enabled: false
scripts:
  permissions: {read: true, write: false, network: false}
```
</details>

### 外部渠道与自动化触发

`@deepseek-ai/dsh-channels` 将外部消息与事件路由到本地持久 Agent，支持 GitHub、Slack、Discord（仅 Ed25519 验签，交互 `type` 2/3/5 返回延迟 ACK `{"type":5}`）、飞书 / Lark、钉钉与企业微信。

- 默认不打开网络监听；仅当 `settings.yaml` 的 `plugins."@deepseek-ai/dsh-channels"` 配置了 `listenPort` 或 `listenPrefix`（仅接受 `http://<host>:<port>`，不可带路径或 `https://`）时才启动本地 webhook HTTP 监听，或在会话中通过 `/channel listener start` 手动启停。
- 监听非回环地址时必须至少配置 `authToken` 或 `allowedCidrs` 之一；两者同时配置时按“或”放行——请求携带有效的 `Authorization: Bearer` / `X-Webhook-Auth`（反代鉴权头）或来源 IP 命中 `allowedCidrs`（平台回调直连）即可接入，所有已配置的准入条件均未满足时返回 `401` / `403`。所有 `/webhooks/*` 路由同时强制执行各自平台的签名或加解密校验。
- 工具 `channel_bind`、`channel_send`、`trigger_add`、`trigger_list` 归入渐进式披露分组 `channels`（默认隐藏，由 `tool_router` 按需展开），并配套 `/channel` 命令族（`/channel bind <id> <adapter> <channelKey> <agentId> [outboundUrl|-] [secretRef]`）与支持外部 webhook 及 Agent 运行时事件（`turn.completed`、`turn.failed`、`approval.requested`）的自动化触发规则。

### 其他功能

支持 DeepSeek 账号登陆；
支持 TOON 格式输出，节省 token 消耗；
支持搜索会话内容。

## 跨机器协作

- **机器 → 机器管理**（`Dsh.Fleet` + `Dsh.RemoteHost`）是本仓库唯一的远端文件、传输、终端、命令执行与代理能力入口，底层使用 `ssh` 或 `ssh-over-iroh`；对端未运行 `sshd` 的环境不在当前支持范围内。
- **作用域共享授权**（`host_share` / `dsharp host share`）：默认关闭（`host_share.enabled: false`），不额外打开独立传输或自定义端口监听；启用后可在已有 `RemoteHost` 连接（`JsonRpcChannel` + ssh / iroh / loopback）上按 Space 能力位、暴露目录根、`Safety` 黑白名单与即时吊销策略约束远端调用作用域，不新增第二族远端工具。受限连接仅能在已授权的既有会话与协作房间内交互，不能创建、启动、恢复、重命名或删除会话或执行宿主级变更。当远端通过共用宿主机操作系统账号的 `ssh`（`dsharp host --serve --stdio`）或未设置 `--token` 的无令牌回环端点接入时，`HostShare` 仅作为界面与客户端层面的作用域约束，不构成操作系统级安全边界；启用 `HostShare` 且需要严格服务端边界隔离时，请使用 `--listen` 并配合显式 `--token` 启动宿主，或使用独立的操作系统受限账号。
- **多方协作房间**（`@deepseek-ai/dsh-collab`）：默认关闭（`plugins."@deepseek-ai/dsh-collab".enabled: false`）；提供房间持久化存储、角色权限矩阵以及基于 `HostShare` Space 的成员授权与即时吊销基础能力，启用后可通过 `room_create` 绑定已有 Space。
- **智能体网络**（工作区「智能体网络」页面）：在已连接的宿主机上管理持久化智能体的注册、唤醒、休眠与跨智能体消息，查看触发规则，并通过绑定 `HostShare` Space 的协作房间向已授权对端按角色开放消息与审批能力。

## 各版本新增功能

<details>
<summary><b>0.5.1</b> — 会话打开提速、LSP 工具面与 TUI 修复</summary>

- 打开会话时流式取历史并在后台合并碎帧，修复重放途中来实时事件导致整段历史被跳过。
- LSP 工具面补全技能说明，把 pending 等待与预览语义写进实现；MCP 端点归宿主所有并自动重建监听，死亡的语言会话自动拉起；Unix 上端口冲突可重试接管。
- TUI 修复工具文本复制、detach 与旧 `tui` 命令，新增可配置上下分屏；修复排队消息钉住转录末尾导致滚不动、功能键 PUA 码点落成输入框乱码。
- GUI 折叠留白收回不再在 `ScrollChanged` 里无限重入，Avalonia 升级到 12.2.2。
- 只有思维链的 stop 算空响应并重试，不再静默结束回合；停止的子代理可通过 `send_message` 续跑；`web_search` 默认跟随所选模型 provider 计费。
- Dsh 各模块打包为 NuGet 包，CI 使用 trusted publishing 发布。

</details>

<details>
<summary><b>0.5.0</b> — 对话中工具变更、图片附件与会话状态</summary>

- 对话中途工具集增删时，以 developer 消息向模型做增量通告，历史工具声明按路由能力保留或裁剪；`settings.yaml` 可按模型覆盖 `tool_update`（`addition-only` / `in-history`）。
- 图片附件上限提升到 32MiB；DeepSeek 图片上传后按文件复用，历史图片超出内联预算时最早的图片会被移出请求，以占位文本说明。
- 会话保留各自的草稿与附件，排队消息可在原处编辑或取消，GUI/TUI 显示未读/已读状态（已读标记由宿主持久化）。
- 输入中可用 `@` 提及已安装插件，GUI/TUI 候选一致并插入规范标记；发送时只回填插件元数据（不含密钥），超出上限截断。
- 供应商配置支持 `requestBody` 覆盖推理请求顶层字段（附 OpenRouter 示例），`models_only: true` 可把该供应商的可选模型限制为显式声明的列表。
- GUI 侧栏导航可在设置行折叠/展开，状态写入 GUI 设置。
- 修复 OpenRouter 输出默认 token 上限、OpenRouter 明文推理回放、子代理消息重复投递、子代理记录折叠跳动、分叉 TUI 会话排队重放、`settings_set` 动态 schema 键、工具参数重复 JSON 键以及 LSP Python 解释器选择等问题。

</details>

<details>
<summary><b>0.4.4</b> — 智能体网络、软件管理与统一执行路由</summary>

- 智能体网络工作台：GUI 新增「智能体网络」页，分 Agents / Rooms / Channels & Triggers 三个标签页，可创建、唤醒、休眠持久化智能体并互发消息，管理协作房间与策略开关、成员角色和房间消息；远端宿主提供跨机 Mesh RPC。
- 远端宿主在完成 `host.hello` 握手前拒绝所有 RPC 且不推送；启用 HostShare 时 `--listen` 强制要求令牌，受限连接无法新建、启动、恢复、重命名或删除会话，非法或超长路径按无权限拒绝。
- 统一智能体执行路由：`subagent` 与 `workflow` 的 `agent()` 可按 `target` / `backend` 分派到 Fleet / A2A / ACP 等后端，支持转向（steer）、取消与等待；A2A 远端支持显式 `rpc_url`。
- 用户态软件管理：内置 AI Agent、开发工具链、终端、编辑器、容器等目录与推荐合集，按平台调用已有包管理器或从官方发布下载安装（校验 SHA-256），提供 `software_*` 工具（状态、规划、诊断、安装、更新、重试，执行走审批）与 GUI「软件」管理页；新建会话时可一键补齐缺失 Agent，工具/MCP 缺依赖时给出安装提示。
- 新增结构化多文件 `apply_patch` 工具，支持 Add / Update / Move / Delete File，写入前按写入根校验权限，部分失败逐文件报告。
- `glob` / `grep` 因权限或黑名单跳过路径时给出「不完整结果」提示，不再静默漏项。
- 每轮默认注入最新时间与客户端上下文提醒，可在 `settings.yaml` 的 `latest_reminder.enabled` 关闭。
- 沙箱与写入根保护 linked worktree 的 git 目录：非 Windows 只读沙箱可读共享 git 目录，可写沙箱只能改动本 worktree 的元数据路径。
- 修复 dsh-gui 启动崩溃、工作区亲和、跨块选区漏选、宿主断开后忙碌位不复位，以及 Windows 上 LSP 可执行文件按 PATHEXT 解析等问题。

</details>

<details>
<summary><b>0.4.3</b> — 持久 Agent、外部渠道与协作房间</summary>

- 持久 Agent：`AgentId` 与单次会话解耦，跨会话和重启保持身份；支持挂起/唤醒、离线收件箱（有配额与过期清理）、定时与事件唤醒；`agent_*` 工具归入按需披露分组 `agent_coordination`，外部来源的消息在审批边界上受限，配置与离线邮箱位于 `$DSH_HOME/agents/`。
- DeepSeek 适配改用 Anthropic Messages 协议：支持思考强度、安全拒绝（保留用量，撤回被拒或失败步骤的草稿气泡）与异常工具参数自动重试，请求附带客户端平台/版本与插件包清单等标识。
- 外部渠道与自动化触发插件 `@deepseek-ai/dsh-channels`：支持 GitHub、Slack、Discord、飞书/Lark、钉钉与企业微信，webhook 签名/加解密校验与监听准入，`channel_*`、`trigger_*` 工具及 `/channel` 命令，触发器可按通配规则响应外部和运行时事件。
- 多 Agent 协作房间插件 `@deepseek-ai/dsh-collab`（默认关闭）：房间持久化存储、Owner / Approver / Collaborator / Observer 角色矩阵与 HostShare Space 判权，`room_*` 工具与本地 `/room` 命令、`@agent` 定向唤醒与回写。
- LSP 工具：常驻语言服务器副本数由 `max_live_workspaces` / `max_live_sessions` 限额淘汰，支持 serverStatus 就绪信号，诊断可批量查询多文件或目录并分页；工具坐标统一为 1-based，引用查询把「零引用」与「坐标没落在符号上」分开报错；修复多语言族在真实仓库上的深递归与加载期空结果。
- 会话搜索支持索引增量刷新与冷会话检索，命中上限可在 `@deepseek-ai/dsh-session-query` 配置；数据库后端在启动时自动把 jsonl 会话同步进库，切到 database 后端不再缺旧会话。
- GUI 将 MCP 服务器与插件配置面板迁入插件市场，移除独立的插件与 MCP 设置页；远端会话的 `@` 补全改用所在机器的文件与会话；上下文注入行默认折叠。
- 多机连接支持 Windows 远端，超时统一由 `fleet.timeout_seconds` 控制；机器花名册只保留稳定名称。
- 修复会话级 provider 未按 `sessionId` 解析、远程工具缺账号令牌、会话切换落点错位、不可滚动会话回不到最新等问题。

</details>

<details>
<summary><b>0.4.2</b> — 宿主共享、多看板与纯客户端 TUI</summary>

- TUI 改为纯客户端：会话与终端由宿主持有，TUI 只负责界面与输入，不再单独启动守护进程，`dsharp tui list` / `attach` 由宿主解析。
- TUI 与 GUI 的会话记录按屏翻页，滚到两端时按需补齐一屏；远端会话历史分块取回，长会话打开与翻页更快。
- 宿主共享（HostShare）：默认关闭，`dsharp host share` 提供 status / enable / disable / space-create / spaces / invite / join / peers / revoke / revoke-all，机器页可凭邀请令牌加入空间；受限连接不能执行仅宿主可做的操作。
- Fleet 的 `machine_*` 工具可读取、驱动和进入远端会话：新增 `machine_session_read`、`machine_pending`、`machine_respond`、`machine_interrupt`、`machine_cli`，`machine_send_message` 支持等待秒数，`local` / `self` 指向本会话。
- 看板支持显式 `board_id` 团队共享：多个独立根会话可加入同一团队看板，带参与者名册与权限隔离，并发发帖与读取不丢通知；`board_post` / `board_read` / `board_claim` / `board_release` 均支持 `board_id`。
- LSP 工具改由独立 MCP 端点提供（默认 `http://127.0.0.1:7801/mcp`，在 `settings.yaml` 的 `mcp` 段登记），默认返回紧凑大纲、`verbose` 才给完整节点树，并预热语言服务器；Windows 上创建 SSH 机器支持从 WSL 发行版下拉选择。
- MA2A 只保留本地运行时控制面（`ma2a_describe`、`ma2a_command`），远端文件、终端与执行统一由 Fleet + RemoteHost 提供。
- 新增可选的后量子混合加密与双签名包 `Dsh.Transport.Pqc`，按需引用，默认传输不依赖它。
- 修复排队消息丢失、子代理结果重复投递、宿主重启后子代理树消失（现恢复子树与推送，子代理视图可折叠）、插件热重载替换依赖 DLL 仍加载旧版本、Windows 上会话目录删除与插件卸载的瞬时失败等问题。

</details>

<details>
<summary><b>0.4.1</b> — 多语言 LSP 工具族与持久化后端</summary>

- 多语言 LSP 工具族：C/C++、Java、Go、TypeScript/JavaScript、Rust、Swift 以及 SQL、shell、数据/标记/脚本类语言各有自己的工具，由对应工具链后端支撑，工具链从项目、环境与常见安装位置里找。
- LSP 工具按信息类型分组、按需展开；服务能力按服务端实际宣告上报，位置编码按服务端约定换算，工作区缓存有上限，冷启动与平台 SDK 要求按语言区分。
- 持久化新增 Turso 数据库后端，`Dsh.Persistence` 拆成 `Dsh.Persistence.File` 与 `Dsh.Persistence.Database` 两个插件包。
- 打开会话只解信封并并行解码；窗口化恢复后留下表面检查点，冷启动从 1.3–1.8s 降到 54–65ms。
- 远端会话的模型选择由客户端决定；客户端凭据只活在会话里，宿主重启后由客户端重新投递。
- 会话阻塞时在 GUI 里发的消息会以 `⏸ 已排队` 显示，回合取走后再变成普通用户消息。
- GUI 历史投影分帧，投影缓存改存连续前缀，切换会话不再从 0 重放；远端会话的路径不再被本机规则改写。
- 账号登录即持久化账号路由，配置模板默认走 DeepSeek wire。
- 修复窗口重放重折检查点已覆盖事件导致日志打不开、表面折叠把节点插到表头、Fleet 连续失败后仍无限重连、TUI 补页把已回退的消息捡回来等问题。

</details>

<details>
<summary><b>0.4.0</b> — 手机端、会话时间线与能力组合</summary>

- Android 手机应用：操作手机或远端机器，以便进行移动工作。
- 新增独立的 Android APK 构建与发布，与 Windows/Linux/macOS 桌面产物分开，互不牵连。
- 会话时间轨道：GUI 右侧白线刻度标出用户消息，可悬停预览，也可点击跳转到特定消息；TUI 中实现 /timestamp命令，用户可以便捷跳转。
- 优化长会话加载，减少用户等待时间，用户可以随时随地切换到每条会话、每段消息。
- 现在支持用 `PageUp` / `PageDown` / `Home` / `End` 在记录里翻页。
- GUI 展开/折叠消息的稳定性提升，不再四处乱跳。
- 审批提供 `Allow once` (`y`)、`Always` (`a`，仅当前会话的该工具，fork 不继承)、`Reject` (`n`) 和 `Cancel` (`c` / `Esc`)；取消不放行工具或取消整个回合，带 `Ctrl` / `Alt` 的快捷键不授权。
- 移除计划模式与 `/plan` 命令族。
- 新增真实的 C# 脚本前端(dotnet-script/csharprepl)，可直接运行脚本或逐段输入，带诊断、取消与进程清理。
- 插件按信任域隔离，新增、启用与设置变更都走审批，界面列出的权限就是实际执行的范围。
- `settings.yaml` 自带守护：模型的写入被拒绝、取消或文件已被人工改动时，不会落旧提案。
- MCP 工具分级披露：先给概览路由工具，调取工具即可展开其下所有工具；每个服务可以使用自己的 `SKILL.md`，工具治理、调和提示与建议均可持久化。
- 在没有配置模型的情况下，支持登陆 DeepSeek 账号，使用 DSH token 直接和 DeepSeek 模型对话。
- GUI 由中性工作区连接后端，释放工作区不再停掉宿主持有的会话。
- Windows 沙箱按声明的根目录授予读写权限，路径被拒时给出明确原因，启动失败会回滚。
- 修复项目记忆在界面线程上的死锁。

</details>

<details>
<summary><b>0.3.1</b> — Dsh.Ide 编辑器集成</summary>

- 编辑器检测、有序定义、宿主识别、安装目录
- `/ide` 命令族
- GUI 编辑器设置与打开方式
- VS Code/JetBrains/Zed 历史与时间线
- 编辑器触发器
- 远端客户端桥接与路径映射
- LSP 与扩展桥接
</details>

<details>
<summary><b>0.3.0</b> — 远程宿主拆分、Iroh 传输与 GUI 工作区</summary>

- 远程 Host 客户端/服务端契约；SSH/Iroh 可选传输
- Iroh 机器配置与接收端命令
- SSH 代理、借用出口、分层代理探测
- GUI 远端会话、Git 页面、机器编辑、目录选择
- 图片读取工具；文本引用不再自动解析图片
- 配置模板统一
</details>

<details>
<summary><b>0.2.0</b> — Vulkan、主题与设置面</summary>

- Vulkan 渲染后端与 GPU 宿主抽象
- 时间线功能
- 模型列表、存储根统一
</details>

<details>
<summary><b>0.1.2</b> — 远程工作区打磨</summary>

- 远端会话跟随客户端模型
- 远端部署按发布版本取键，过期守护进程重启
- 修复 Avalonia 托盘图标；升级 Avalonia
- GUI 远端会话列表滚动区
</details>

<details>
<summary><b>0.1.1</b> — SSH 远程工作区、macOS、TUI</summary>

- SSH 远程工作区、中立传输、远端宿主、自动部署
- `dsh` 改名 `dsharp`
- macOS CI/JIT 发布
- TUI 真彩色颜色配置、更多`Ctrl+X`功能
- 时间线/回滚、检查点
- 看板软行锁
</details>

<details>
<summary><b>0.1.0</b> — 第一版更新 </summary>

https://github.com/deepseek-ai/deepseek-harness/discussions/8952
</details>
