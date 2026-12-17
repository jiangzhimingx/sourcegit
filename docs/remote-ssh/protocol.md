# 会话与协议

[返回设计首页](README.md) · 以下是拟议的 v1 约定。数值是初始限额，需通过压测校准。会话边界是用户授权的 SSH 登录。服务器和仓库内容均可能有问题，桌面必须独立验证所有来自远端的数据。

## 1. 从首次连接到运行

| 状态 | 工作 | 失败路径 |
|---|---|---|
| Disconnected → Resolving | 用户主动选择配置。解析目标和所需特性，显示主机、账号及端口 | 配置冲突、缺 SSH 客户端时提示修复 |
| Authenticating | 系统 OpenSSH 验证主机和用户。测试连接只运行固定的探测操作 | 未知主机先核验指纹；密钥变化硬停止。认证、超时和网络断开分开提示 |
| Inspecting | 读取受限平台信息、Git 能力、可用的 Server 包及安装位置，显示计划 | 不兼容系统、无 Git、强制命令账号、不可执行目录等单独提示 |
| Installing | 用户同意后部署匹配的已验证包；若已有匹配版本，验证后复用 | 空间或权限不足、校验失败时保留旧版本，不执行新文件 |
| Starting → Negotiating | 新建无 PTY 的 stdio 会话，收发 hello，核对版本与能力 | 协议不匹配或 shell 输出污染时终止；最多尝试一次经验证的兼容包 |
| Ready → Opening | 检查路径和工作区信任，打开仓库，建立订阅并返回首屏 | 明确区分目录不存在、不是仓库、越权、Git 安全检查失败、缺能力 |
| Active → Stale | 会话退出、心跳失败、发现目录已替换或事件丢失 | 冻结相关操作，定位未知写入；不将错误结果覆盖到 UI |
| Reconnecting → Active | 重新认证和协商，按原地址重新打开；校验仓库身份，重订阅、查账、全量校准 | 身份不符需用户重新确认。只读请求可重发，写操作永不自动重放 |
| Closing → Closed | 取消读请求、关闭流、取消订阅、释放句柄和监听器。最后一个仓库关闭时请求 shutdown | 写操作中先提示等待。异常 EOF 按第 6 节处理，绝不隐式丢弃修改 |

### OpenSSH 的使用约束

- 本地用 `ProcessStartInfo.ArgumentList` 分别传参数，`UseShellExecute=false`。优先使用用户在本机维护的受信任别名，支持 `IdentityFile`、`ProxyJump` 和本机密钥代理。默认独立连接，禁止转发本机代理、X11、额外端口及意外复用已有 master。协议要求透明的无终端字节流。
- 连接策略示意为 `ssh -T -a -x -o ClearAllForwardings=yes -o ControlPath=none -o PermitLocalCommand=no -o StrictHostKeyChecking=yes …`。实际启动时使用固定的安装程序入口和受限的版本目录，禁止从仓库拼接远程命令。`ssh` 会用空格拼接远端参数，因此**本机参数分离仍不能保证远端 shell 安全**。主机、端口、用户名按字段校验，拒绝前导选项、控制字符和非法值。用户指定的仓库路径一律走握手完成后的协议。
- `ssh -G` 仅用于检查受信任的本地设置，禁止记录完整输出。SSH 配置可以含 `Match exec`、`ProxyCommand` 等本地执行行为，只处理用户本机已有且认可的配置。拒绝不兼容的 `RemoteCommand`、强制 PTY、只转发会话等。跳板认证由 OpenSSH 执行，适配前单独测试。不要自动从仓库导入 SSH 配置或自动执行 URI。
- 首期要求非交互登录，沿用本机已验证的 known_hosts 及密钥代理，`BatchMode=yes`。第一次信任或解锁密钥可由用户在本机终端完成。后续 GUI 支持独立本机 Askpass，凭据只交本机 ssh，不能占用协议 stdin。禁止跳过主机校验，禁止把密码放入命令参数、日志或远端。
- 本机连接服务器和服务器连接 Git 上游是两条信任链。第二跳使用服务器已有的凭据助手或密钥。默认禁用交互提示及代理转发。需要交互认证时返回 `AuthRequired`，指导用户在服务器终端配置。不可把远端返回的任意密码提示直接交给本机 Askpass，或传递源电脑的 Git 私钥。
- 新连接先验证 SSH，随后展示应用安装和仓库权限。等待超时建议首次连接 15 秒、协商 10 秒；传输安装包使用独立空闲超时。SSH 保活初始采用 15 秒、3 次；应用心跳监测“连接还在但服务卡住”。后台重连加抖动，1、2、4、8、16 秒后暂停；认证、身份和协议错误不循环重试。

## 2. 安装与更新

1. **发行**。CI 按 `linux-x64`、`linux-arm64` 构建独立控制台包，优先 .NET 10 Native AOT。记录版本、RID、最低 glibc、其他运行依赖、协议区间、文件大小、SHA-256 和签名。选择测试过的最低构建环境。在离线、最小系统上实跑 Git、Unicode 和文件监听；不因采用 AOT 就宣称兼容所有 Linux。若 AOT 受依赖限制，备选同协议的自包含 .NET 包，需要单独签名和测试。
2. **分发**。桌面端内置受信公钥，验证签名清单和包摘要，支持本机预缓存、受信下载和离线导入。签名私钥由发布系统保管；清单含防降级序号、撤销信息和回滚策略。只允许受信清单中尚未撤销的版本，拒绝服务器指定的下载地址。远端无须访问发行站点。
3. **探测**。使用固定的短探测命令核对内核、架构、libc 和可用工具。探测输出只按白名单解析。默认安装在用户家目录下 `.sourcegit-server/bin/<artifact-id>/`，其中 ID 仅用清单中验证过的十六进制摘要。用户需有该目录的写入和执行权限。安装前显示目的地、大小、版本和进程权限。
4. **上传**。优先使用同一 SSH 配置的 SFTP 子系统，经二进制安全通道上传到私有临时目录。只使用安装器生成的相对路径。检查所有者，拒绝符号链接、其他用户可写的父目录和非普通文件。优先直接上传单一可执行文件，避免不受信压缩包解压。远端校验大小及摘要；缺校验工具时回读核对或要求预装。若 SFTP 被禁用，提供管理员预装路径和校验步骤，不静默拼接 shell 下载脚本。
5. **激活**。同用户安装互斥，目录 `0700`，临时文件 `0600`，验证后赋可执行权限，完整目录在同一文件系统原子改名。并发安装遇到已有目标须重新核验。固定命令类似 `exec "$HOME/.sourcegit-server/bin/<digest>/sourcegit-server" --stdio`，仅插入已验证摘要，任何仓库内容均不参与。新版本独立目录，不覆盖正在运行的文件。
6. **恢复和卸载**。握手成功后标为可用，保留最近可用且安全的旧包；新包失败时按明确的兼容区间回滚。清理只操作安装清单中归当前用户所有、无活跃租约的版本和遗留临时文件。未决写入记录独立于包目录。用户主动卸载前展示范围，不自动清除仓库、密钥或用户级 Git 设置。若家目录 `noexec`、被管控或无上传权限，支持管理员配置的固定受信安装位置，禁止绕过机器策略。

**边界**。签名保证发行包来源。攻击者若已经控制服务器账号，仍可伪造响应或替换运行文件。客户端不得执行远端提供的命令、反序列化任意类型或自动写入本机路径。服务器以普通用户权限运行，不提供独立网络监听器。要隔离不可信项目，应使用独立的低权限开发账号或容器。

## 3. 消息格式

选用 **JSON-RPC 2.0 子集 + Content-Length 帧**。借用 LSP 3.17 的分帧思路，方法和业务语义自定义。不引入 HTTP 服务、额外证书或端口转发。一个读循环、一个串行写循环，工作线程异步处理请求。Server 标准输出只写帧，诊断走 stderr 并持续排空。Git 和钩子单独重定向 stdin、stdout、stderr，不继承协议流。

```text
Content-Length: <UTF-8 字节数>\r\n
\r\n
<恰好该长度的 JSON 字节>
```

- 头部 ASCII、上限 8 KiB；拒绝重复、负值、溢出和超上限长度。正文 UTF-8 无 BOM，单帧初始上限 4 MiB、嵌套深度 32。支持拆包、粘包、并发请求和乱序响应。拒绝批量数组、重复关键字段、未知危险选项、类型元数据和非预期消息方向。非协议前缀、坏长度或截断直接关连接，避免从任意字节猜边界。
- 请求 ID 是会话内唯一字符串，`c-` 和 `s-` 区分发起方向；响应必须同 ID 且仅含 `result` 或 `error` 之一。通知没有 ID；结果不可依赖通知送达。`id` 只做关联，不能用于写入防重。取消使用 `request.cancel` 通知并保留原请求的终态。
- 首帧为 `session.hello`，协商最高共同版本、功能、限制和可用 Git 能力。主版本无交集时拒绝，次版本只接受新增可选字段。有效能力为服务端支持、仓库能力、权限和客户端能力的交集；未知能力关闭，未知写语义拒绝。
- 协议类型单独使用 `JsonSerializerContext` 的元数据源生成。明确命名策略和枚举值，不序列化业务对象图。在测试构建中关闭反射回退，缺少类型元数据时让测试失败。兼容性依靠版本化固定报文和双向合同测试。

### 一次打开工作区的消息

以下各行是独立帧的 JSON 正文，ID 与数据仅为示意。打开前客户端已确认此用户和项目。真实路径经确认后返回，若实际根超出所选范围，服务端应先返回 `NeedsRootConfirmation`。

```jsonl
{"jsonrpc":"2.0","id":"c-1","method":"session.hello","params":{"versions":["1.0"],"clientVersion":"2026.25","capabilities":["watch","chunks","stage"],"maxFrame":4194304}}
{"jsonrpc":"2.0","id":"c-1","result":{"version":"1.0","sessionId":"s1","capabilities":["watch","chunks","stage"],"maxFrame":4194304,"gitVersion":"2.56.1"}}
{"jsonrpc":"2.0","id":"c-2","method":"repo.open","params":{"sessionId":"s1","path":"/home/me/api","mode":"review","subscribe":true}}
{"jsonrpc":"2.0","id":"c-2","result":{"repoId":"r1","root":"/home/me/api","objectFormat":"sha1","bare":false,"capabilities":["watch","chunks"],"watchSeq":7,"epoch":31,"branch":"main","state":"ready"}}
{"jsonrpc":"2.0","method":"repo.changed","params":{"repoId":"r1","watchSeq":8,"epoch":32,"scopes":["index","worktree"]}}
{"jsonrpc":"2.0","id":"c-3","method":"repo.refresh","params":{"repoId":"r1","scopes":["index","worktree"],"knownEpoch":31}}
{"jsonrpc":"2.0","id":"c-3","result":{"repoId":"r1","epoch":32,"watchSeq":8,"complete":true,"changes":[{"path":"src/App.cs","index":"modified","worktree":"modified"}]}}
```

## 4. 方法目录和大数据

| 方法族 | 核心请求 → 返回 | 约束 |
|---|---|---|
| `session.hello / ping / shutdown` | 版本、能力、限额 → 会话信息 | 身份取自 SSH；握手前只接受 hello |
| `repo.open / refresh / close` | 根或句柄、范围、模式 → 仓库元数据、快照、游标 | 第一次允许经确认的绝对路径，此后只接受会话绑定的句柄和相对路径。关闭幂等 |
| `history.page / detail / compare / blame` | OID、查询指纹、游标、筛选 → 提交页、比较文件、逐行记录 | 以完整对象 ID 固定端点。仓库支持的对象格式决定长度 |
| `tree.list / content.open / diff.open` | 版本、路径、差异选项 → 内容描述、流句柄和指纹 | 不接收任意本地路径。索引、工作树、提交和空树是不同目标 |
| `working.planStage / applyStage / planCommit / commit` | 选择和预期状态 → 计划；确认票据 → 操作结果 | 同模式扩展取消暂存、丢弃、按行、冲突和 amend；每项显式注册 |
| `refs.* / integrate.* / stash.* / network.*` | 类型化操作、目标、选项 → 预览或执行结果 | 读写方法分开。远程上游访问、历史改写、删除分别授权 |
| `worktree.* / submodule.* / lfs.* / settings.*` | 受限配置和被授权资源 → 结果或新仓库位置 | 跨根需重新确认；未知特性或缺依赖时禁用 |
| `operation.status / request.cancel` | 写操作 UUID 或请求 ID → 已知状态或取消通知 | 只准访问已获授权的仓库。断线后使用新句柄查原 UUID |
| `repo.changed / operation.progress` | 订阅序号、范围、进度、脱敏摘要 | 单向通知，可合并进度；不得混入帧外文本 |
| `stream.read / upload.begin / upload.chunk / upload.finish / stream.close` | 流 ID、偏移、长度、摘要 → 分块、EOF 或受限对象句柄 | 绑定会话、仓库、用途、方向和寿命；上传完成不会自动执行 |
| `editor.request` | 经授权写操作的编辑类型、内容与约束 → 确认文本或取消 | 服务端向桌面发起的唯一交互类请求。须关联正在执行的操作，不得要求读本地文件或输入远端密码 |

方法名称为设计目录，按功能落地时为每个方法固定 DTO、版本、权限、超时、是否可取消和测试样本。通配符仅用于文档分组。**没有**任意 `exec`、`git <args>` 或通用文件系统 RPC。

**数据传输**。列表初始每页 200 条并按帧大小二次分割。大补丁、图片和归档使用按需拉取的 Base64 分块，建议每块 192 KiB 原始数据，最多 4 块在途，控制帧优先。携带 `offset / rawLength / eof`，完成时验证 SHA-256。禁止客户端依据远端声明一次预分配完整对象。对大对象加“确认后下载”与硬限额，预览默认 2 MiB，超过则提示截断，禁止在截断视图按行修改。上传先声明用途和总长，服务端预留配额、严格顺序接收、核对摘要，超限或中断清理。不把远程文件名直接用作本地保存位置。对超大差异提供按文件查询或导出。

**取消与负载**。每连接先限制 4 个活跃读任务，每仓库最多 2 个。快速切换文件取消旧任务，丢弃旧选择令牌对应的响应。排队可撤销，服务器持续排空子进程输出并在取消时回收进程树。写任务进入 Git 后，取消表示请求中止，不能据此声称回滚。即时变更事件和 RPC 接收循环不得等待长任务持有的仓库锁。不得在整个传输周期持有写锁，可用有配额的快照或校验数据未变化。

## 5. 并发和操作编号

![用户确认后在锁内检查预期状态。执行结果丢失时暂停写入并查询原编号，缺乏证据时保持未知。](figures/write.svg)

**范围**。`watchSeq` 为每个订阅递增的通知序号，`epoch` 为进程对仓库变化的观测代次。它们只用于刷新。外部 IDE、其他终端和未收到的文件事件可能绕过它们，因此写入还需检查实际 Git 状态。

1. 建立计划。桌面生成随机 `operationId`，调用专用 plan 方法。服务端返回绑定当前会话、授权、仓库身份、操作类型、参数摘要和预期状态的一次性票据，示例有效期 60 秒。界面展示真实主机、仓库、分支、文件、影响面和可恢复性。普通暂存可由本次点击确认，危险操作必须再次明确确认；预览和执行都校验权限。
2. 排队和检查。首版按服务器用户与规范化 Git common dir 串行化写入，另用用户私有目录中的跨进程 advisory lock 协调多 SSH 会话。涉及多个仓库时以稳定键排序获取锁，或拆为可见独立步骤。Git 自身仍负责索引及引用锁。`index.lock` 存在时显示忙，绝不自动删除。外部 Git 不受应用锁约束，网络文件系统锁不可用时禁用要求强协调的写入。
3. 查重。持有锁后先查 `账号 + 仓库稳定身份 + operationId`。同摘要已有终态则返回原记录；同编号不同参数拒绝；运行中或异常遗留则不再执行。重连后的新会话只能查状态，旧票据失效。未命中再检查票据及现场状态，包括 HEAD 符号引用和 OID、索引指纹、受影响路径的原始字节摘要/类型、进行中操作和必要的远端租约。预期不符返回 `StaleState`，要求重看差异。
4. 写前持久化。桌面先保存待查编号；Server 在用户私有目录原子持久化 `Running`、摘要和最小预期信息后才启动 Git。不能安全写记录时拒绝执行。校验与进程启动之间仍可能有外部改动；对引用使用 Git 的条件更新，对外部写无法做到原子的动作保留检查、结果核对与风险提示。
5. 写后持久化。记录 `Succeeded / Failed / Partial / NeedsResolution`、结果 OID、实际阶段、受影响范围和脱敏错误，完成同步落盘后才发送响应。所有退出路径均重新读取实际状态，释放锁并使缓存失效。失败不代表文件未改。完成记录建议保留 7 天，未决记录单独保留直至核对；清理前不得把过期状态解释为“没有执行”。不持久化正文、密钥、完整参数或文件内容，敏感请求摘要使用受保护的键控摘要。

## 6. 断线、错误和恢复

若断线发生在请求可能已发出之后，桌面将操作标为 `Unknown`，立即暂停该仓库有关写操作。Server 收到 EOF 后停止接收新任务并取消读。已启动的非交互写尽量在有界宽限期内完成并记账；等待编辑器的任务返回取消。进程被杀、主机掉电或 Git 完成后记录未落盘，都可能留下无法证明的状态。连接恢复后先订阅和刷新，再按原编号查询。已知终态展示实际结果，残留 Running 若无法确认存活、记录缺失或仓库身份变化，进入人工核对。

- **Commit** 核对提交图、原分支与索引，提供打开候选提交的入口。相同提交消息不能证明是本次操作。
- **Push** 先提示再查询上游实际引用。若没有访问权限或目标又发生变化，保留未知。禁止用本地跟踪分支直接推断远端成功。
- **Rebase / Merge** 展示当前冲突或 sequencer 状态，允许用户明确选择继续、中止或用终端处理。禁止在重连时自动清理 Git 元数据。

仅有已持久化结果可以去重返回；**不承诺网络中断下的 exactly-once**。人工处置后，新动作需新计划和编号，审计保留原未知结果。

| 类别 | 建议代码 | 客户端行为 |
|---|---|---|
| 格式/方法/参数 | 标准 JSON-RPC 错误 | 显示协议问题；坏帧关闭 |
| 身份、权限、能力 | `-32001…-32009` | 只显示可操作建议，禁用不支持功能 |
| 仓库过期、忙、冲突 | `-32010…-32019` | 刷新、展示冲突或等待用户解除占用 |
| Git / Hook / 签名 | `-32020…-32029` | 返回步骤、Git 退出码和限长脱敏诊断 |
| 流中断、超限、取消 | `-32030…-32039` | 释放临时资源，可重新请求只读内容 |
| 写入结果未知、编号冲突 | `-32040…-32049` | 查账与核对，禁止自动重试 |

`error.data` 至少包括稳定的 `kind`、`phase`、可选 `operationId` 与 `changedScopes`。显示文本在桌面本地化，输出按纯文本处理。SSH 退出 255 或 EOF 不能当作 Git 的业务退出码。失败后不能用空列表、空 Diff 或成功布尔值掩盖错误。

## 7. 首批实现的契约样本

**比较 B 与 D**。复用历史列表返回的完整 OID，顺序来自界面所显示的左右端点。列表仅包含文件级元数据，`changeId` 绑定两个 OID 和查询选项，不能跨会话复用。服务端用该标识取回准确的新旧路径，避免客户端在重命名时猜路径。小补丁可内联返回，超过约定阈值改走流。以下 SHA 为合成示例。

```jsonl
{"jsonrpc":"2.0","id":"c-4","method":"history.compare","params":{"repoId":"r1","left":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","right":"dddddddddddddddddddddddddddddddddddddddd","mode":"endpoints","detectRenames":true,"limit":200}}
{"jsonrpc":"2.0","id":"c-4","result":{"changes":[{"changeId":"ch7","type":"renamed","oldPath":"old.cs","path":"new.cs"}],"nextCursor":null}}
{"jsonrpc":"2.0","id":"c-5","method":"diff.open","params":{"repoId":"r1","changeId":"ch7","contextLines":3,"ignoreWhitespace":false}}
{"jsonrpc":"2.0","id":"c-5","result":{"diffId":"df8","kind":"text","streamId":"t6","rawLength":304188,"truncated":false}}
```

**暂存前发生并发修改**。下例假设另一次打开已经批准写权限。用户选中文件时保留其所见状态的 `selectionToken`；生成计划和执行时两次校验。前端不能只在执行时取得最新文件并默认用户已确认新内容。票据与操作记录结构由服务器维护；不依赖客户端提供校验结论。

```jsonl
{"jsonrpc":"2.0","id":"c-6","method":"working.planStage","params":{"repoId":"r2","operationId":"11111111-2222-4333-8444-555555555555","selectionToken":"sel11","paths":[{"path":"src/App.cs"}]}}
{"jsonrpc":"2.0","id":"c-6","result":{"ticket":"plan9","expiresInSec":60,"paths":[{"path":"src/App.cs"}],"branch":"main","effect":"stage"}}
{"jsonrpc":"2.0","id":"c-7","method":"working.applyStage","params":{"repoId":"r2","operationId":"11111111-2222-4333-8444-555555555555","ticket":"plan9"}}
{"jsonrpc":"2.0","id":"c-7","error":{"code":-32010,"message":"StaleState","data":{"kind":"StaleState","phase":"precondition","operationId":"11111111-2222-4333-8444-555555555555","changedScopes":["worktree"],"executed":false}}}
```

**断线后的查询**。新会话先验证同一仓库，使用新的 `repoId` 和原操作编号。若服务端不能确定是否已提交，结果必须保留这种不确定性。此例与前一条暂存操作无关。

```jsonl
{"jsonrpc":"2.0","id":"c-8","method":"operation.status","params":{"repoId":"r3","operationId":"22222222-3333-4444-8555-666666666666"}}
{"jsonrpc":"2.0","id":"c-8","result":{"state":"Unknown","kind":"commit","reconcile":["head","index","history"],"retryAllowed":false}}
```
