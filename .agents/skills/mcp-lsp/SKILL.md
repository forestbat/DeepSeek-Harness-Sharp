---
name: mcp-lsp
description: "LSP MCP 工具面（mcp_lsp_*）的完整使用指引：按任务选工具、每个工具的参数与返回结构、metadata/ready/pending 判读、wait_ms 等待、分页、空结果与错误语义、refactor 写路径、以及各语言专属工具族和数据语言工具。在调用任何 mcp_lsp_* 工具、或需要代码结构/符号/引用/类型/诊断/重构查询时使用。"
---

# mcp-lsp：LSP MCP 工具使用指引

这组工具由 dsh-lsp 的 MCP 端点暴露，模型侧名字是 `mcp_lsp_<tool>`（如 `mcp_lsp_outline`）。
工具清单是动态的：语言专属工具族随 adapter 插件注册，缺工具链时对应的族可能整族不存在或能力受限，先用 `mcp_lsp_capabilities` 看当前实际清单、适配器与工具链状态。
不要用 shell/grep/read 代替这些工具做代码结构、符号、引用、类型或诊断查询，除非工具调用失败。

## 1. 按任务选工具

| 要做的事 | 用哪个 |
| --- | --- |
| 这个文件里有什么（声明清单/结构树/折叠区间） | `outline` |
| 某个位置是什么节点、所属声明、作用域、CST 路径 | `node` |
| 一份文件的完整语法树（含 missing/extra/error 节点） | `syntax` |
| 某个位置是什么符号：种类、签名、类型、文档、声明/定义位置 | `symbol` |
| 某符号被哪里引用（workspace 或仅本文件） | `references` |
| 整份文件或某个位置/区间的类型事实、签名、inlay hints | `types` |
| 谁调用它 / 它调用谁 / 谁继承谁 | `hierarchy` |
| 编译错误、警告与内部校验问题 | `diagnostics` |
| 跨文件按名字找符号 | `search` |
| 重命名、列/应用 code action | `refactor`（唯一的写路径） |
| 这门语言有哪些层可用、缺什么、编译器语义还是服务器文本 | `capabilities` |
| 语言专属：类型成员、转换、泛型、CFG、项目模型、数据文件结构 | 对应 `<lang>_*` 与 `json_schema`/`xml_*` 等工具 |

## 2. 通用约定（先读再调）

- **路径与 root**：`path` 用绝对路径最稳；相对路径按 `root` 展开，而 `root` 默认是 LSP 端点进程的工作目录，不是调用方的工作目录。
- 相对路径解析不到时会报 `<path> does not exist under root '<root>' (resolved to <fullPath>)`；跨目录调用时给 `root` 或直接传绝对路径。
- **坐标基准**：`line` 与 `character` 都是 1-based，`character` 是 UTF-16 列；返回的 `range.start`/`position` 也是同一基准，可以直接原样传回给其它工具。
- `character` 可以省略：省略时锚到该行第一个“名字”，会跳过修饰符、声明关键字与基元类型名；但 `references`/`refactor`/`symbol` 等点查询建议显式给列号，避免锚到返回类型、参数类型等非目标标识符。
- `line` 必填的点查询：`node`、`symbol`、`references`、`hierarchy`、`refactor` 及所有语言点查询工具；`line` 缺失报 `line is required: pass the 1-based line of the symbol.`。
- **语言 id**：常见值 `csharp`、`java`、`go`、`typescript`、`javascript`、`rust`、`kotlin`、`swift`、`c`、`cpp`、`powershell`、`python`、`php`、`ruby`、`scala`、`dart`、`lua`、`r`、`sql`、`html`、`css`、`json`、`yaml`、`markdown`、`xml`、`shellscript` 等；多数工具由 `path` 扩展名推断。
- **分页**：带列表的工具用 `limit`/`cursor` 分页；返回 `total`（总数）、`more`（是否还有）、`next`（下一页的 cursor，没有则为 null）。
- 被分页或节点预算截断时，`metadata.truncated = true`，`metadata.missing` 以 `result paginated by limit` 或 `node budget of N ran out` 说明原因。
- **错误与空结果**：工具级失败返回 MCP `isError` 文本 `<tool> failed: <message>`（如参数错、路径不存在、坐标不在标识符上）；空数组且 `metadata.missing` 为 null 才是真正的空结果。
- **只读与写**：只有 `refactor` 会写盘，且只有 `apply=true` 才写；其余工具只读。

## 3. metadata、ready、pending 的判读

绝大多数工具在顶层带 `metadata`，字段含义固定：

- `source`：这一层数据的来源，例如 `lsp`、`lsp+parser`、`textDocument/documentSymbol`、`workspace/symbol`、`stubIndex`、`lsp+validation`、`roslyn-msbuild`、`javac-*`、`typescript-compiler`、各语言 analyzer 名。
- `partial`：结果不完整的布尔汇总（`pending`、`truncated`、`missing` 三者之一非空）。
- `pending`：服务器仍在加载/建索引时的说明文本（如“正在加载 6 个项目...”）；就绪时为 null。
- `truncated`：是否因 `limit` 或节点预算截断。
- `missing`：不完整或空结果的原因；`pending` 非空时优先填这里。

其它相关字段：

- `capabilities`、`types`、`diagnostics`、`rust_*` 顶层有 `ready`（等价于 `pending == null`）。
- `capabilities` 还有 `pendingProjects`（进度标题里点名“正在加载 N 个项目”时的 N）。
- `derived.kind`：`evidence` 表示服务器原文（如 `types` 只有 hover 文本、`references` 的 `scope=document` 用 documentHighlight）；`heuristic` 表示按名字或位置推断（`search` 的 `scope=stubs`）。

判读顺序：

1. `pending != null`：这只是加载中的状态，不是答案；不要把它读成“没有符号/没有引用”。
2. `truncated == true`：结果被截断，用 `cursor=next` 翻页拿全。
3. `missing != null`：按原因处理（位置不对、服务器不支持、类型来自 hover、解析器不完整、工具链缺失等）。
4. 以上都为空且列表为空：这才是真正的空结果（如确实没有诊断、没有引用）。

## 4. pending 与 wait_ms（重要）

语言服务器启动并加载项目/解决方案期间照样应答请求，只是可能只答一部分或空；这些响应带 `pending`（以及 `ready=false`）。

- 会报 pending 的工具全部接受 `wait_ms`（毫秒）：`outline`、`node`、`symbol`、`references`、`hierarchy`、`search`、`types`、`diagnostics`、`refactor` 以及 `rust_types`/`rust_macro`/`rust_crates`。
- 传了 `wait_ms` 时，工具先取一次快照把会话拉起来，再等服务器把进行中的进度做完，然后刷新/重问再回答；预算到点仍在加载就照实返回 `pending`。
- 建议用法：不确定是否就绪时第一次先不带 `wait_ms`（或给小值）；若返回 `pending` 非空，再带 `wait_ms`（如 `30000`）重试同一调用；已知是冷启动的大项目可直接带预算。
- `capabilities` 不接受 `wait_ms`：它的职责就是报告“现在能不能用”，用 `ready`/`pending`/`pendingProjects` 回答。
- `syntax` 与语言专属工具族不报 LSP pending：前者的 CST 来自本地解析器，后者是本地编译器分析器；它们只用 `partial`/`missing` 区分“空”与“不可用”。
- `refactor` 的 `wait_ms` 在开始前等待就绪，避免在加载中做重命名或 code action。

## 5. 核心工具（11 个）

### 5.1 capabilities

- 参数：`path`（文件，可省）、`language`（无 path 时用）、`raw`（布尔，默认 false）、`root`。`path` 与 `language` 至少给一个，否则报 `path or language is required`。
- 返回：`languageId`、`path`（resolved）、`ready`、`pending`、`pendingProjects`、`limits`（`maxLiveWorkspaces`/`maxLiveSessions`）、`server`（`name`/`version`/`syncKind`/`positionEncoding`/`renameSupported`，无 path 或无会话时为 null）、`adapters[]`、`semantics`（`value`: `compiler` 或 `server`，`detail`）、`toolchains[]`（`role`/`available`/`location`/`source`/`version`/`missing`）、`toolFailures`、`layers[]`（`name`/`available`/`requiresAdapter`/`missing`）、`tools[]`（当前工具清单，每项 `name`/`ready`/`partial`）、`raw`（仅 path 且 raw=true 时给服务器原始能力文档）。
- `layers` 名称：`outline`、`syntax`、`selection`、`symbols`、`types`、`references`、`hierarchy`、`diagnostics`、`search`、`refactor`；`missing` 说明缺在哪（无会话、服务器不提供、无编译器适配器）。
- 用法：换语言或换仓库时先调一次；看 `semantics.value` 决定能不能期待编译器级别的类型/成员结果，看 `toolchains[].missing` 判断是工具链没装还是代码问题。

### 5.2 outline

- 参数：`path`（必填）、`depth`（默认 0 = 不限层数）、`kinds`（只列这些种类）、`include_trivia`（verbose 时含注释等 CST trivia）、`verbose`（布尔）、`wait_ms`、`limit`（默认 200）、`cursor`、`root`。
- 默认（compact）返回：`document{languageId, version}`、`metadata`、`declarations[]`（每行 `L<start>-<end> <kind> <name>`，单行声明为 `L<n> <kind> <name>`）、`total`、`more`、`next`、`hidden`（未列出的种类及计数）。
- 默认只列 `namespace/class/interface/struct/record/enum/delegate/method/constructor/function/module/extension`；`field`、`property`、`constant` 等默认折叠进 `hidden`，需要时传 `kinds` 或 `verbose`。
- `verbose=true` 返回：`document{uri, version, languageId}`、`metadata`、`roots[]`（节点树：`id`/`name`/`kind`/`detail`/`role`/`isError`/`tags`/`range`/`selectionRange`/`version`/`source`/`children`）、`foldingRanges[]`、`trivia[]`（仅 `include_trivia=true`）；verbose 不分页。
- `metadata.source` 为 `lsp` 或 `lsp+parser`；服务器加载中给 `pending`。

### 5.3 node

- 参数：`path`、`line`（必填）、`character`、`up`（祖先层数，默认 4）、`wait_ms`、`root`。
- 返回：`document`、`position`、`metadata`、`node`（该位置最内层语法节点，形状同 outline verbose 节点）、`ancestors[]`（按 range 包含关系回溯，最多 `up` 个）、`declaration`（包住该位置的最小声明节点，可为 null）、`scope{id,kind,name,parent,range}`、`cst{innermost, path[]}`（解析器 CST 的命中链，innermost 是任意字段/trivia 判定；无 CST 时为 null）。
- `metadata.missing` 为 `no node covers this position` 表示该位置没有节点（且不在加载中）。

### 5.4 syntax

- 参数：`path`（必填）、`line`/`character`/`end_line`/`end_character`（范围窗口，`line` 或 `end_line` 任一出现即启用；只给 `end_line` 会因缺 `line` 报错）、`errors_only`、`include_trivia`、`max_nodes`（默认 4000）、`root`。
- 返回：`document`、`metadata`、`errorCount`、`errors[]`（错误节点 `type`/`field`/`missing`/`extra`/`range`）、`cst`（树：`type`/`field`/`named`/`missing`/`extra`/`error`/`startByte`/`endByte`/`range`/`children`）。
- 解析器不可用时 `cst: null`，`metadata.missing = "no parser backend produced a CST for this file"`。
- `errors_only=true` 保留通往错误节点的整条路径，不会把错误连同父节点整棵丢掉。
- 节点预算耗尽时 `metadata.truncated = true`，`missing = "node budget of N ran out"`。
- 这是本地解析器的 CST（不依赖 LSP 会话，所以 `metadata.pending` 恒为 null）；LSP 侧的声明结构用 `outline`/`symbol`。

### 5.5 symbol

- 参数：`path`、`line`（必填）、`character`、`wait_ms`、`root`。
- 返回：`document{uri,version,languageId}`、`position`、`metadata`、`symbol`（`id`/`name`/`kind`/`detail`/`container`/`containerKind`/`uri`/`range`/`selectionRange`/`version`/`source`）、`declarations[]`、`definitions[]`、`typeDefinitions[]`、`implementations[]`（每项 `uri`/`range`）、`signature`、`overloads[]`、`type`（结构化 TypeExpression）、`documentation{text, format}`。
- 每一层位置请求单独降级：单个服务器请求失败会记进 `metadata.missing`（`declaration: ...; hover: ...`），不会让整个查询失败。
- 位置落在非标识符上时 `symbol: null` 且 `metadata.missing = "no symbol covers this position"`；`metadata.pending` 非空时 `symbol: null` 只是加载中的状态，带 `wait_ms` 重试。
- `documentation.format` 为 `markdown` 或 `plaintext`；服务器把整段文档包在单个语言围栏里时会自动拆掉围栏。

### 5.6 types

- 参数：`path`（必填）、`line`/`character`/`end_line`/`end_character`（给了窗口就只抽该范围/节点，否则整文件）、`wait_ms`、`include_inlay`（默认 true）、`include_signatures`（默认 true）、`kinds`（按类型表达式 kind 过滤：`Primitive`/`Named`/`Generic`/`Array`/`Tuple`/`Function`/`Union`/`Intersection`/`Nullable`/`Pointer`/`Reference`/`Unknown`）、`limit`（默认 200）、`cursor`、`root`。
- 返回：`document`、`ready`、`metadata`、`derived`、`facts[]`（`symbolId`/`display`/`format`/`language`/`source`/`range`/`version`/`expression`）、`total`、`more`、`next`、`signatures[]`（`symbolId`/`label`/`documentation`/`activeParameter`/`range`/`version`/`parameters`/`returnType`）、`hints[]`（inlay hint：`label`/`range`/`tooltip`/`paddingLeft`/`paddingRight`）。
- 全部事实都来自 hover 文本时：`metadata.missing = "types came from hover text, not a structured provider"` 且 `derived.kind = "evidence"`。
- 没有事实且未在加载时：`metadata.missing = "no type provider produced facts for this range"`；此时用更精确的 `line`/`character` 指向具体表达式或标识符。
- `expression` 是结构化 `TypeExpression`：`display`/`kind`/`name`/`nullable`/`declared`/`inferred`/`element`/`arguments`/`elements`/`parameters`/`returnType`/`overloadSignatures`/`conversions`/`members`。

### 5.7 references

- 参数：`path`、`line`（必填）、`character`、`include_declaration`（默认 true）、`scope`（`workspace` 或 `document`，默认 `workspace`）、`wait_ms`、`limit`（默认 100）、`cursor`、`root`。
- 返回：`document`、`position`、`metadata`、`scope`、`derived`、`references[]`（`uri`/`range`/`index`/`kind`/`member`）、`total`、`more`、`next`。
- `scope=workspace` 走服务器 references，`kind = "reference"`；`scope=document` 走 documentHighlight，只在本文件内、不依赖索引，`kind = "highlight"` 且 `derived.kind = "evidence"`。
- 位置不在任何符号上（且 scope 为 document 或 `include_declaration=true`）时报错：`references: no symbol is visible at line L character C ("<该行原文>"), so nothing can be said about its references. Pass the 1-based column inside the identifier.`；先从 `outline`/`symbol`/`node` 拿 `selectionRange` 或 `range.start`，再原样传回。
- 服务器声明了 references 但对该位置答不出时（如某些服务器的非标识符位置），不抛错：`metadata.missing` 记下服务器错误，`references: []`、`total: 0`、`partial: true`。
- 只回答标识符引用；字符串键（配置名、路由等）不是符号，用文本搜索。
- 想区分“没有引用”和“坐标没有符号”：保持 `include_declaration=true`（默认）；传 `include_declaration=false` 时空结果可能是坐标没落在符号上，不能据此下结论。

### 5.8 hierarchy

- 参数：`path`、`line`（必填）、`character`、`kind`（`call` 或 `type`，默认 `call`）、`direction`（`incoming`/`outgoing`/`both`，默认 `both`）、`max_nodes`（分页大小，默认 200）、`cursor`、`wait_ms`、`root`。
- 返回：`document`、`metadata`、`position`、`kind`、`direction`、`nodes[]`（`id`/`name`/`kind`/`uri`/`range`/`selectionRange`）、`edges[]`（`index`/`from`/`kind`/`target`）、`total`、`more`、`next`。
- 边种类：`IncomingCall`、`OutgoingCall`、`Supertype`、`Subtype`；`direction=incoming` 保留 `IncomingCall` 与 `Supertype`，`outgoing` 保留 `OutgoingCall` 与 `Subtype`，`both` 全留；`kind=type` 只看类型继承边，`kind=call` 只看调用边。
- 只展开一层（被查符号的直接边）；要下一层就取返回节点（`edges[].target` 或 `nodes[]`）的 `uri`（转成本地 path）与 `selectionRange.start` 再调一次 `hierarchy`。

### 5.9 diagnostics

- 参数：`path`（单文件或目录）或 `paths`（多个文件，至少给一个）、`line`/`character`/`end_line`/`end_character`（范围过滤）、`wait_ms`、`min_severity`（`error`/`warning`/`information`/`hint`，默认 `hint`）、`codes`（只留这些诊断码）、`limit`（批量默认 200）、`cursor`、`root`。
- 单文件返回：`document`、`ready`、`pending`、`pendingProjects`、`metadata`、`source{server, validation}`（两来源的条数）、`diagnostics[]`（`range`/`severity`（1=Error..4=Hint）/`severityName`/`code`/`source`/`message`/`codeDescription`/`tags`/`relatedInformation`）、`validation[]`（内部快照校验问题：`code`/`message`/`range`）。
- 批量模式（`paths` 或 `path` 是目录）：返回 `root`、`ready`、`pending`、`pendingProjects`、`metadata`、`total`、`more`、`next`、`documents[]`（每个文件一份上面的单文件结果）；`path` 为目录时按源文件清单扫描，目录下没有源文件时 `metadata.missing = "no source files under the requested path"`。
- 加载期间空诊断不是答案：`ready=false`、`pending` 非空；带 `wait_ms` 重试。
- 空诊断且加载完成时 `metadata.missing = "no diagnostics reported for this range"`，`partial=false`。
- `document.version` 标明诊断所属的文件版本；`pendingProjects` 是进度标题里的项目数。

### 5.10 search

- 参数：`query`（必填）、`path`（锚点文件或工作区目录）、`language`（语言 id）、`kinds`（符号种类过滤）、`scope`（`workspace` 或 `stubs`，默认 `workspace`）、`expand`（stub 名字，展开成符号图）、`index_path`（搜索后把工作区索引写到该路径）、`wait_ms`、`limit`（默认 50）、`cursor`、`root`。
- 锚点规则：给 `language` 就直接搜这门语言（root 默认端点工作目录）；给 `path` 是文件则由扩展名推断语言；`path` 是目录时必须同时给 `language`，否则报 `'<dir>' is a directory; pass language to search it as a workspace root`；三样都没给时按 `root` 下第一个源文件探测语言，探测不到报 `pass path or language to pick the language to search: ...` 并给出示例参数。
- 返回：`document`（有锚点文件时才有）、`languageId`、`metadata`、`scope`、`derived`、`symbols[]`（`index`/`name`/`kind`/`container`/`uri`/`range`/`source`）、`total`、`more`、`next`、`expanded`（仅 `expand` 命中且 `scope=stubs` 时有：`stub`/`symbols[]`/`edges[]`）。
- `scope=workspace` 走 `workspace/symbol`，`source = "workspace/symbol"`，`derived = null`；`scope=stubs` 查本地桩索引（不起语言服务器），`source = "stubIndex"`，`derived.kind = "heuristic"`，这条路没有 `container`。
- 只给 `language` 时工具会尝试在工作区里找一份该语言源文件先打开，服务器看见工作区后才会有 workspace/symbol 结果；如果结果为空，优先改为给 `path` 指向该项目里的一个文件或把 `root` 指到正确项目根。
- 服务器加载中时 `metadata.pending` 非空；带 `wait_ms` 会等加载结束再重问。

### 5.11 refactor（唯一的写路径）

- 参数：`path`、`line`（必填）、`character`、`action`（`prepare_rename`/`rename`/`code_actions`/`apply_code_action`，默认 `prepare_rename`）、`end_line`/`end_character`（code action 的区间终点，默认起点后一列）、`new_name`（rename 必填）、`title`（apply_code_action 必填）、`apply`（布尔，默认 false = 预览）、`wait_ms`、`root`。
- 返回外壳：`document`、`action`、`applied`（仅 rename/apply_code_action 且 `apply=true` 且编辑有效时为 true）、`result`。
- `prepare_rename` 的 `result`：`metadata`、`range`、`placeholder`；服务器不能重命名该位置时 `metadata.missing = "the server cannot rename this position"`。
- `rename` / `apply_code_action` 的 `result`：`metadata`、`applied`、`written`（只有 `apply=true` 且编辑有效才为 true）、`documents[]`（`uri`/`valid`/`issues`/`text`（仅预览时给出新文本））、`command`（执行了服务器命令时的 `command`/`error`）、`pendingCommand`（预览时本该执行但为了不产生副作用而没执行的命令）、`invalidated[]`（落盘后受影响的其它文档 uri）。
- `code_actions` 的 `result`：`metadata`、`actions[]`（`title`/`kind`/`isPreferred`/`disabled`/`reason`/`conflicts[]`）；没有可用动作时 `metadata.missing = "the server offered no code action for this range"`。
- `prepare_rename`/`rename` 要求坐标落在标识符上，否则报 `refactor needs a position on a name: line L character C lands on '<char>' in "<该行原文>"`。
- 一个位置的名字落在多个符号上时，返回 `candidates[]`（`index`/`name`/`kind`/`detail`/`range`/`selectionRange`）、`selectedIndex: null`、`applied: false`，`metadata.missing = "several symbols cover this position"`；按 `hint` 收紧到某个候选名字内部的 `line`/`character` 再调。
- 预览不写盘，也不执行服务器命令（命令型 code action 在预览里只出现在 `pendingCommand`）；`apply=true` 才会写盘并执行命令。
- 编辑冲突或校验失败时 `issues[]` 给出 `code`/`message`/`range`，`applied` 与 `written` 均为 false。
- 落盘成功后会通知服务器文件变更并重建依赖方，受影响的 uri 在 `invalidated[]`。

## 6. Rust 工具（仅在 rust-analyzer 可用时出现）

- `rust_types`：参数 `path`、`wait_ms`、`root`；返回 `languageId`、`ready`、`metadata`、`types[]`（`type`/`position`，来自服务器 inlay hint，kind=Type 的推断注解，不是 hover 文本）。
- `rust_macro`：参数 `path`、`line`（必填）、`character`、`wait_ms`、`root`；返回 `languageId`、`ready`、`metadata`、`expansion`（宏展开文本）；不能展开时 `metadata.missing` 给原因。
- `rust_crates`：参数 `path`、`wait_ms`、`root`；返回 `languageId`、`ready`、`metadata`、`graph`（crate 图的文本/dot 形式）；空图时 `missing = "the server returned an empty crate graph"`。
- 三者都会在 rust-analyzer 加载工作区时先答空结果：`ready=false`、`pending` 非空；带 `wait_ms` 会等加载结束并重发请求。

## 7. 语言专属工具族

这些工具来自各语言 adapter（编译器分析器），不依赖 LSP 会话；返回同样带 `metadata`（`source` 为分析器名），但没有 `pending`。
某个语言族是否存在取决于已注册的 adapter：用 `capabilities` 的 `adapters`、`toolchains`、`tools` 确认；工具链缺失时工具可能整族缺席，或返回 `metadata.partial = true` 且 `missing` 给出缺什么（例如某个分析器/编译器的原因）。
点查询工具的 `character` 同样可省；`depth` 默认 1（1 只列类型自己的成员，>1 展开成员类型）；列表带 `limit`/`cursor`/`total`/`more`/`next`（默认页大小 200）。

### C#（`csharp_*`，Roslyn / MSBuild）

- `csharp_type_members`：参数 `path`、`line`、`character`、`depth`、`include_inherited`；返回 `languageId`、`metadata`、`type`、`members[]`（`name`/`kind`/`type`）。
- `csharp_conversions`：参数 `path`、`line`、`character`；返回 `languageId`、`metadata`、`type`（显示名）、`conversions[]`、`overloads[]`。
- `csharp_flow`：参数 `path`、`line`、`character`、`end_line`、`end_character`；返回 `flow{entry, exit, nodes[{id,kind,operations[{kind,range,implicit}]}], edges[{from,to,kind}], variables[{name,definitions,uses}]}`（Roslyn CFG，含异常边与 async 链）。
- `csharp_project`：参数 `path`、`detail`；返回 `metadata`（`source = "roslyn-msbuild"`）、`path`、`project{path, targetFramework, languageVersion, sourceFileCount, referenceCount, sourceFiles, references}`（`detail=true` 才列出源文件与引用）。

### Java（`java_*`，javac）

- `java_type_members`：参数 `path`、`line`、`character`、`depth`、`limit`、`cursor`；返回 `type`、`erasure`、`members[]`（分页）。
- `java_generics`：参数 `path`、`line`、`character`；返回 `type`、`erasure`、`overloads[]`、`conversions[]`。
- `java_flow`：参数 `path`、`line`、`character`；返回 `flow{entry, exit, nodes[{id,kind,operations[]}], edges, variables}`。
- `java_project`：参数 `path`、`detail`；返回 `project{path, javaVersion, javaVendor, release, fileCount, importCount, files, imports}`。

### Go（`go_*`，go/types 与 go/cfg）

- `go_type_members`：参数 `path`、`line`、`character`、`depth`、`limit`、`cursor`；返回 `type`、`members[]`（`name`/`kind`/`type`，分页）。
- `go_conversions`：参数 `path`、`line`、`character`；返回 `type`、`conversions[]`。
- `go_flow`：参数 `path`、`line`、`character`；返回 `flow{entry, exit, nodes, edges, variables}`。
- `go_project`：参数 `path`、`detail`；返回 `project{path, package, importPath, module, goVersion, fileCount, importCount, files, imports}`。

### TypeScript / JavaScript（`typescript_*`、`javascript_*`，TypeScript 编译器）

- `<lang>_type_members`：参数 `path`、`line`、`character`、`depth`、`limit`、`cursor`；返回 `type`、`members[]`（每个成员带 `kind` 与可选性标记，分页）。
- `<lang>_signatures`：参数 `path`、`line`、`character`；返回 `type`、`signatures[]`。
- `<lang>_narrowing`：参数 `path`、`line`、`character`；返回 `symbol`、`declared`、`narrowed`、`changed`（控制流收窄后的类型）。
- `<lang>_flow`：参数 `path`、`line`、`character`；返回 `flow{entry, exit, nodes[{id,kind,operations[{kind,range}]}], edges, variables}`。
- `<lang>_project`：参数 `path`、`detail`；返回 `project{path, compilerOptions, fileCount, files, projectReferences}`。

### C / C++（`c_*`、`cpp_*`，clang）

- `<lang>_type_members`：参数 `path`、`line`、`character`；返回 `type`、`members[]`（含访问级别与成员类型）。
- `<lang>_types`：参数 `path`、`line`、`character`；返回 `kind`、`type`、`qualType`、`desugaredQualType`。
- `<lang>_flow`：参数 `path`、`line`、`character`；返回 `flow{entry, exit, nodes, edges, variables}`。
- `<lang>_declarations`：参数 `path`（整文件）、`limit`、`cursor`；返回 `declarations[]`（`name`/`kind`/`scope`/`access`/`range`，分页）。

### Swift（`swift_*`，swiftc -dump-ast）

- `swift_type_members`：参数 `path`、`line`、`character`；返回 `type`、`members[]`（成员带 swiftc 解析出的类型）。
- `swift_types`：参数 `path`、`line`、`character`；返回 `kind`、`type`、`interfaceType`、`inferredType`、`declaration`。
- `swift_declarations`：参数 `path`、`limit`、`cursor`；返回 `declarations[]`（`name`/`kind`/`scope`/`access`/`range`，分页）。

### PowerShell（`powershell_*`，PowerShell 解析器）

- `powershell_scope`：参数 `path`；返回 `functions[]`、`variables[]`（`name`/`scope`/`definitions`/`uses`）、`parseErrors[]`。
- `powershell_commands`：参数 `path`；返回 `commands[]`（`name`/`parameters[]`/`range`）。
- `powershell_classes`：参数 `path`；返回 `types[]`（`name`/`kind`/`range`/`members[{name,kind,type}]`）。

### Kotlin（`kotlin_type_system`，服务器文本 + tree-sitter 结构）

- 参数 `path`、`line`、`character`；返回 `languageId`、`metadata`、`derived`（有类型时为 `evidence`）、`type`、`rules{typeSystem, generics, nullability, overloads, conversions}`。

### 数据与标记语言

| 工具 | 参数 | 返回要点 |
| --- | --- | --- |
| `json_schema` | `path`，`schema_path`（可选） | 不给 `schema_path` 时返回推断的 `schema`；给了则返回 `schemaPath`、`valid`、`violations[]` |
| `xml_tree` | `path`，`depth`（默认 12） | `root`（`name`/`namespace`/`path`/`line`/`attributes`/`text`/`children`） |
| `xml_validate` | `path`，`schema_path`（必填） | `schemaPath`、`valid`、`errors[]` |
| `yaml_structure` | `path`，`depth`（默认 12） | `documents[]`（mapping/sequence/scalar，含 `anchor`/`tag`/`style`） |
| `html_dom` | `path`，`depth`（默认 10） | `title`、`ids[]`、`root`（`tag`/`id`/`classes`/`accessibleName`/`attributes`/`children`） |
| `css_rules` | `path` | `rules[]`（`selector`/`specificity`/`declarations`） |
| `markdown_outline` | `path` | `headings[]`、`links[]`（`kind`/`target`/`text`/`external`/`missing`/`line`）、`codeBlocks[]`、`brokenLinks[]` |
| `sql_resolve` | `path` | `tables{}`、`statements[]`（`command`/`range`/`references[{name,kind,table,column,range}]`）、`unresolved[]` |
| `shell_scope` | `path` | `functions[]`、`variables{name:{scope,definitions,uses}}`、`commands[]`（`name`/`arguments`/`stage`/`range`）、`pipelines` |

## 8. 典型流程

### 从文件到符号

1. `mcp_lsp_outline {path}` 拿到声明行列表（`L12-40 class Foo` / `L18 method Bar(...)`）。
2. `mcp_lsp_symbol {path, line: 18}`（需要精确时带 `character`）拿符号、声明位置、类型与文档；返回的 `selectionRange.start` 可直接回传。
3. 需要类型细节时 `mcp_lsp_types {path, line: 18, character: <range.start.character>}`。

### 追引用与影响面

1. `mcp_lsp_references {path, line, character}`（默认 `scope=workspace`、`include_declaration=true`）。
2. 若报 `no symbol is visible ...`，把 `line`/`character` 改成 `outline` 或 `symbol` 返回的 `selectionRange.start`。
3. 结果多时用 `cursor: next` 翻页；需要本文件内的读写高亮时用 `scope: "document"`。

### 诊断

1. 单文件：`mcp_lsp_diagnostics {path, wait_ms: 30000}`。
2. 多文件或目录：`mcp_lsp_diagnostics {path: "<目录>"}` 或 `{paths: ["a.cs", "b.cs"]}`，用 `limit`/`cursor` 翻页。
3. 只要错误：`min_severity: "error"`；按诊断码过滤：`codes: ["CS0246"]`。

### 重命名与代码动作

1. `mcp_lsp_refactor {path, line, character}`（默认 `prepare_rename`）确认能重命名并拿到 `range`/`placeholder`。
2. `mcp_lsp_refactor {path, line, character, action: "rename", new_name: "NewName"}` 预览，检查 `result.documents[].text` 与 `issues`。
3. 确认后加 `apply: true` 落盘；返回里看 `result.applied`、`result.written` 与 `result.invalidated`。
4. 代码动作：先 `action: "code_actions"` 列出 `actions[].title`，再用 `action: "apply_code_action", title: "..."`；`apply` 语义同上。

### 换仓库/换语言先看能力

`mcp_lsp_capabilities {path}`：看 `semantics.value`（`compiler` 才能期待编译器级类型/成员）、`adapters`、`toolchains[].missing`、`layers[]` 的可用性与缺失原因、`tools[]` 的当前就绪状态。

## 9. 常见坑速查

1. 相对路径找不到文件：传 `root` 或绝对路径；错误消息会给出端点默认 root 与解析后的完整路径。
2. `references` 报 `no symbol is visible`：列号没落在标识符上；`outline`/`symbol`/`node` 的 `selectionRange.start` 是最可靠的坐标来源。
3. `symbol: null` 且 `metadata.pending` 非空：还在加载，带 `wait_ms` 重试，不要当成“没有符号”。
4. `types` 空事实且 `missing = "no type provider produced facts for this range"`：坐标落在了没有类型事实的节点（如整段声明），把 `line`/`character` 指向具体表达式或标识符。
5. `hierarchy` 只有直接一层：继续展开就用返回节点的 `uri` 与 `selectionRange.start` 再查。
6. `outline` 默认不列字段/属性/常量，只给 `hidden` 计数：用 `kinds` 或 `verbose` 取。
7. `search` 在只给语言且结果为空时，先给 `path` 指向项目里的一个文件或把 `root` 指到正确项目根；`scope=stubs` 是本地桩索引，不是服务器结果。
8. `refactor` 预览不写盘也不执行命令；`pendingCommand` 只是提示，要生效需 `apply=true`。
9. 落盘前检查 `result.documents[].valid` 与 `issues`；冲突编辑的 `applied`/`written` 都是 false。
10. 语言专属工具的空结果看 `missing` 区分“位置没有类型/不是类型/不在函数内”与“工具链缺失/解析失败”；不要用“没有成员”推断“这个类型没有成员”。
11. 返回里的 `document.version` 是文件版本；改文件后重新调用工具会重新同步文档，缓存按文件版本失效。
12. 工具清单与语言族随 adapter 变化：以 `capabilities.tools` 为准，不要假设某个 `<lang>_*` 一定存在。
