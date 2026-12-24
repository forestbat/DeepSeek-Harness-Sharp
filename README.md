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

### 编辑器与 IDE支持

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

- SubAgent 支持 `spawn` 独立上下文/`fork` 继承当前上下文两种派生方法，支持后台运行、模型选择、工具过滤与委派深度等功能或配置。其中 `spawn` 支持通过 `target`（`local`、`fleet:<machine>`、`a2a:<remote>`、`acp:<agent>`）或 `backend`（`Local`、`Fleet`、`A2a`、`Acp`）将任务调度到远端目标；`fork`、`toolFilter` 与结构化输出仅限本机执行，`a2a:` 与 `acp:` 目标不接收模型覆盖参数。
- 工具：`subagent`、`list_subagent_models`、`send_message`（向直系子代或直系父会话发送消息）、`interrupt_agent`、`list_agents`。
- 持久 Agent 协作（按需开启：`tools.progressive_disclosure` 下的 `agent_coordination` 组）：提供 `agent_targets`、`agent_spawn`、`agent_wake`、`agent_suspend`、`agent_message`、`agent_subscribe`，用于本机跨会话、定时唤醒与重启恢复的持久 `AgentId`；配置与离线邮箱存储在 `$DSH_HOME/agents/`（默认 `~/.dsh/agents/`）。三者边界明确：`agent_*` 仅负责本机持久 Agent，跨机执行走 `machine_*`，当前会话一次性子代理走 `subagent`。
- 多方协作房间（`@deepseek-ai/dsh-collab`）：默认关闭，在 `settings.yaml` 设置 `plugins."@deepseek-ai/dsh-collab".enabled: true` 后开启，数据存储在 `$DSH_HOME/collab/`（默认 `~/.dsh/collab/`，可通过 `collabDir` 覆盖）。该插件提供多 Agent 与宿主协作所需的房间持久化存储、角色权限矩阵与 `HostShare` Space 授权基础能力，并在 `collab` 工具组提供 `room_create`、`room_list`、`room_add_agent`、`room_member_set`、`room_post`、`room_read` 与本地 `/room` 命令族及 `@agent` 定向唤醒与回写；人类交互界面与远端用户实时接入依赖跨机 Mesh RPC 通道，单独启用本插件暂不提供跨端实时交互入口。
- 共享看板：`board_post`、`board_read`、`board_claim`、`board_release`。
- 看板软行锁：按路径和行区间声明编辑意图，以防其他 SubAgent 乱改，`ttl` 到期自动失效；重叠声明返回冲突，只作 advisory。
- 大规模编排：使用 `workflow`(Dsh.Workflow) 管理持久工作流，或用 `run_code`(Dsh.Ptc) 通过 C# 批量启动子 Agent；代码调用与原生工具可以在同一会话中组合，无需切换模式。`workflow` 中的 `agent()` 同样支持通过 `target`/`backend` 将子任务分派到 Fleet、A2A 或 ACP 目标。
- A2A支持：带有 `a2a_card`、`a2a_send`、`a2a_get`、`a2a_list`、`a2a_cancel` 工具，可作 A2A server 或连接远端 Agent；当远端 agent card 未提供 RPC 地址或需要指定入口时，可在 `a2a.remotes.<id>.rpc_url` 显式配置 JSON-RPC 端点。作为 A2A server 接入时，首次请求由服务端分配 `contextId`，后续请求可凭该 `contextId` 续接同一会话；未知或未建立过的 `contextId` 续接会被拒绝。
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
- 入站消息经平台签名或加密校验并按外部消息 ID 去重后，通过 `IAgentMessageBus` 投递并唤醒目标持久 Agent；回合结束后自动将文本回复发回原会话或线程（Slack / Discord 使用 Bot 令牌；飞书与钉钉使用自定义机器人 webhook URL + `sign`，入站钉钉回调返回空 HTTP 200 `text/plain`；企业微信自动附加 `?key=`，不发送无效的 Bearer 头）。
- `plugins."@deepseek-ai/dsh-channels".secrets` 只接受平铺字符串键值对，不支持嵌套 YAML 映射（非字符串值会记录警告并忽略）。常用键约定：`<secretRef>`（入站验签或 Verification Token，企业微信加密模式用 `<token>:<encodingAesKey>:<receiveId>` 拼接或拆为 `<secretRef>:encodingAesKey` / `<secretRef>:receiveId`）、`<secretRef>:encryptKey`（飞书 AES 加密密钥，可独立于 `<secretRef>` 单独使用）、`<secretRef>:signSecret` / `<adapterKind>:signSecret`（飞书与钉钉出站签名密钥，未设时回退到 `<secretRef>` / `<adapterKind>`）、`<secretRef>:botToken` / `<bindingId>:botToken` / `<adapterKind>:botToken`、`<secretRef>:webhookKey` / `<bindingId>:webhookKey` / `<adapterKind>:webhookKey`。所有密钥仅驻留内存，不作为模型工具参数暴露。
- 本地 `bindings.json` 中每个绑定的 `metadata` 支持三项进阶字段：`autoReply: "false"` 可关闭回合结束后的自动回发；`trustLevel`（默认 `ExternalAgent`，可选 `DelegatedHuman` 或 `OwnerHuman`）与 `trustedOwnerPrincipalId` 用于在通过平台验签且 `SenderId` 匹配时映射入站信任级别。信任提升字段仅允许管理员在本地 `bindings.json` 配置，不向 `channel_bind` 或 `/channel bind` 暴露，避免模型自行提升外部 webhook 的权限边界。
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
