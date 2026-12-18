# SourceGit Remote SSH 改造设计

[安装与使用](usage.md) · [协议第 5 版功能对照与验证](parity.md)

**评审稿 1 · 适用基线 [2026.25 / 197646fd](https://github.com/jiangzhimingx/sourcegit/tree/197646fd4e4cdd344bc9baa21aaedfbb4de53865)**

目标用户在服务器上开发，在自己的电脑上查看和修改**同一份工作目录、暂存区和分支**。例如本地 Windows 打开 `dev:/home/me/api`，能看到 VS Code 刚在 Linux 上保存但尚未提交的代码，能比较 B 和 D 两个版本，也能把选中的几行暂存到服务器。无需本地克隆、挂载目录或远程图形桌面。

**建议采用共用 Core + 按需启动的 SSH Server，按功能逐条迁移。** 两端复用 Git 行为，桌面不经网络也能使用。第一条可交付路径是打开一个已有仓库，看到历史、双提交对比及工作区 Diff。第二条路径加入整文件暂存和提交，验证在断线时不会重复提交。两条都跑通后再铺开剩余操作。

下文保留初版设计与调研资料。下文中的项目名、接口、协议、版本门槛和性能目标是提案。现状和实际验证见[调研证据](evidence.md)。

| 评审任务 | 阅读入口 |
|---|---|
| 评估改动范围、架构与取舍 | 本文 |
| 实现安装、连接、通信、安全、断线恢复 | [会话与协议](protocol.md) |
| 实现各类 Git 操作及界面交互 | [仓库行为与安全边界](workflows.md) |
| 拆 PR、检查覆盖、回归、发布与回滚 | [实施与验收](delivery.md) |
| 逐项跟踪现有代码 | [91 个命令文件与其他入口](inventory.md) |
| 复核统计方法、Git 实验和外部依据 | [调研证据](evidence.md) |

## 1. Server 到底能省多少改造

**后续功能很可能少做一套，初期工程量仍然大。** 在仓库所在机器上执行 Git、创建临时文件、检查索引、处理冲突、监听文件，既有实现可以沿用。相反，身份、UI 状态、异步交互和故障恢复都需要新设计。直接把桌面程序搬到服务器无法解决这些问题。

| 方案 | 对这一仓库的影响 | 决策 |
|---|---|---|
| SSHFS，本地执行 Git | Git 需要跨网络扫描目录和索引；文件监听、符号链接、权限、换行及过滤器受两端影响 | 可供手工试用，不作为集成方案 |
| 每个 Git 命令走 SSH，文件另走 SFTP | 可以很快看日志。临时文件、编辑器回调、工作区检查和复合操作仍需逐点远程化，连接复用也不能消除全部往返 | 适合限制部署的只读工具，本次不并行维护第二套远程后端 |
| 会话内 Server，共用 Core | 多一次协议和发布工程，换取复用仓库侧文件操作和多步流程，可推送变化 | 推荐。安装文件保留，进程跟随会话，无需新增监听端口 |
| 整个 ViewModel 放到远端 | 依赖 Avalonia 的对象、弹窗、UI 线程、偏好设置及桌面工具都要跨进程 | 排除。保留本机 MVVM，在业务操作处划边界 |

对 `src` 的静态检查发现，91 个命令文件中有 17 个直接操作进程；93 个 ViewModel 文件和 7 个 View 文件直接调用命令层。另有 51 个 View / ViewModel 文件直接使用文件 API，部分属于纯本地设置。类别有重叠，不能把命中数相加当作改动量，也没有足够依据给出复用百分比。

**两处决定迁移方法的例子**

- [按行暂存](../../src/Views/TextDiffView.axaml.cs#L1706)在视图里生成临时补丁并运行 Git。需要把“选了哪些行”与“怎样安全更新索引”分开。若把 `Command.cs` 改成 SSH 包装器，补丁仍在本地，服务器根本拿不到。
- [工作区状态识别](../../src/ViewModels/WorkingCopy.cs#L815)会读 Git 元数据，部分路径还会尝试删除 `rebase-apply`。[关闭仓库](../../src/ViewModels/Repository.cs#L565)也可能写 `MERGE_MSG`。只读功能必须从加载、刷新、关闭三条路径上移除隐式写入，不能仅禁用按钮。

## 2. 目标拓扑

![桌面以仓库会话选择本地 Core 或 SSH 客户端。远程 Server 在开发机调用相同的 Core 并访问 Git 和工作目录。](figures/architecture.svg)

图是拟议的部署关系，实线表示会话内调用，虚线表示访问上游。SSH 只负责桌面到开发机。开发机上的 Git 单独使用自己的身份访问 GitHub、GitLab 或内网服务器。即使没有 `origin`，也可以打开工作区、查看历史和提交。

- **本地仓库**走进程内接口，保持现有离线能力。不得为普通用户强制启动 Server、安装 SSH 或序列化到 JSON。
- **远程仓库**走同一套异步业务接口。每个受信任连接配置建立一条 OpenSSH 无终端会话，使用标准输入输出传输消息。一个进程可打开多个仓库，最后一个句柄释放后退出。每个仓库仍有独立的权限、订阅、取消和缓存。
- **核心原则**是让数据所在机器完成计算。分支跟踪关系、索引状态、冲突阶段和文件监听在 Core 中组合。提交图坐标计算、文本高亮、图片解码、剪贴板、弹窗和外部编辑器保留在客户端。不引入仓库镜像或文件同步冲突。

## 3. 建议的项目依赖

在现有 [SourceGit.slnx](../../SourceGit.slnx) 下新增同级项目，保留 [src/SourceGit.csproj](../../src/SourceGit.csproj) 的位置、可执行文件名和 IDE 启动方式。新项目放在 `src/` 外，避免被桌面项目的默认编译通配符重复收录。

| 项目 | 引用 | 责任和约束 |
|---|---|---|
| `SourceGit.Contracts` | .NET BCL | 业务接口、不可变请求/响应、枚举、能力、事件、错误。禁止 UI 类型、平台进程和任意命令参数 |
| `SourceGit.Core` | Contracts | 本机仓库实现、Git 进程、解析、文件、状态快照、变更监听、操作队列和防重。两端引用相同产物源码 |
| `SourceGit.Protocol` | Contracts | 线格式、帧读写、请求关联、流量控制、方法注册和独立 JSON 源生成上下文 |
| `SourceGit.RemoteClient` | Contracts、Protocol | 本地 OpenSSH、安装器、代理、会话池、重连、超时和脱敏诊断 |
| `SourceGit.Server` | Core、Protocol、Contracts | 无界面控制台入口，注册处理器，执行授权并管理仓库句柄、编辑器回调和关闭 |
| `src/SourceGit` | Contracts、Core、RemoteClient | 仓库入口、连接向导、Avalonia、MVVM、状态展示、用户确认和本机工具 |
| `tests/*` | 被测项目 | 契约、真实 Git、传输故障、升级、平台和桌面回归 |

**依赖规则**要求 Core 不引用 Server、桌面或 Protocol。协议层不能依赖 Git 实现。桌面只有组合入口选择实现，新迁移的仓库功能只依赖 Contracts。用项目引用测试和 Roslyn 检查约束，避免重新长出本地捷径。现有 [Models.IRepository](../../src/Models/IRepository.cs) 只是 Watcher 的刷新回调，另建 `IRepositorySession`，不给旧接口堆网络语义。

## 4. 按业务操作划分接口

下面是方向性签名，省略具体 DTO 声明和工厂构造。`CancellationToken`、`IAsyncEnumerable` 都是进程内语义；代理负责把它们映射为取消和分块消息。

```csharp
public interface IRepositoryProvider
{
    Task<IRepositorySession> OpenAsync(RepositoryLocation location, OpenMode mode,
                                      CancellationToken ct);
}

public interface IRepositorySession : IAsyncDisposable
{
    RepositoryInfo Info { get; }
    IHistoryService History { get; }
    IWorkingTreeService WorkingTree { get; }
    IRefService Refs { get; }
    IIntegrationService Integration { get; }
    ITransferService Transfers { get; }
    Task<Snapshot> RefreshAsync(RefreshScope scope, CancellationToken ct);
    IAsyncEnumerable<RepoEvent> WatchAsync(CancellationToken ct);
}

public interface IWorkingTreeService
{
    Task<DiffHandle> DiffAsync(DiffRequest query, CancellationToken ct);
    Task<WritePlan> PlanStageAsync(StageSelection selection, CancellationToken ct);
    Task<OperationResult> ApplyStageAsync(WriteTicket ticket, CancellationToken ct);
    Task<WritePlan> PlanCommitAsync(CommitOptions options, CancellationToken ct);
    Task<OperationResult> CommitAsync(WriteTicket ticket, CancellationToken ct);
}
```

以一次用户意图为一个业务方法。打开首屏不需要让客户端依次询问 Git 目录、分支、上游、作者等；详见[首屏与缓存](workflows.md)。接口按域继续拆分，示例没有列出所有方法。[迁移清单](inventory.md)给出了所有命令的目标域。

- **Core 内部**才有 `IGitRunner`。输入是程序、参数数组、工作目录、受控环境、标准输入和预期退出码；输出是有界字节流、独立诊断流和退出状态。允许内部解析器边读边处理。禁止向 RPC 暴露 `RunGit(string)`、任意路径读写、Shell 或环境变量透传。
- **进程与桌面解耦**。[Command](../../src/Commands/Command.cs#L164) 目前使用本机 Git 路径、凭据助手、桌面可执行文件、Askpass 和编辑器。分别注入运行环境、非交互策略或受控回调、进度接收器和错误返回。将 [QueryFileContent](../../src/Commands/QueryFileContent.cs#L12) 等直接创建进程的路径也收进 runner。
- **模型边界**。`Commit`、`Change` 可复用解析规则，映射成纯数据。`CommitGraph`、`DiffResult` 中的 Avalonia 类型、`ObservableObject`、`ICommandLog` 和静态事件不能序列化。图形布局留在本地。`User` 的静态缓存替换为有限、分会话缓存。传输原始 Git 补丁字节和行标识，客户端用共用解析器显示，写入时服务端独立验证。
- **同步调用**。[Launcher](../../src/ViewModels/Launcher.cs#L300) 里的目录检查和同步 Git 查询改为可取消的 `OpenAsync`。VM 将不可变快照派发到 UI 线程。菜单构建只能读缓存能力，禁止在 UI 线程上等待 SSH；键盘快捷键、命令面板和右键菜单走同一命令判断。
- **自动化取舍**。先手写同一个小接口的本地实现与远程代理，使用显式方法表和 `System.Text.Json` 源生成；协议稳定后按方法表生成重复代码。暂不编写通用 RPC 源生成器。序列化、授权、流控和版本兼容需独立测试。

## 5. 用户入口与数据归属

| 场景 | 提议的可见行为 |
|---|---|
| 首页 → 打开 SSH 工作目录 | 首选输入本机 OpenSSH 别名，也可填主机、端口、用户及本地密钥路径。先测试连接，确认安装，再输入服务器绝对路径或从受信任目录挑选。与“克隆”和“编辑 origin”分列 |
| 第一次打开 | 分别确认 SSH 主机、Server 安装和仓库信任。显示解析后的服务器、用户、仓库根、分支、Git 版本与可用功能。允许只读浏览；写权限单独启用 |
| 多标签 | 标题始终显示 `SSH · user@host · repo`。路径提示、危险操作确认和日志都有目标主机。相同路径的本地仓库、两台主机、两个 worktree 不得共用状态 |
| 历史与工作区 | 保留现有 Ctrl / ⌘ 双选、交换方向、变更对比、暂存区与未暂存区。未加载、空、错误、过期分开呈现，SSH 失败不得显示成“没有修改” |
| 断开 / 重连 | 保留上次成功快照并打上时间和“已断开”，禁写。连接恢复后先确认身份和未决操作，再刷新。SSH 建连失败不能退回本地同名路径 |
| 关闭或移除 | 关闭标签取消订阅、释放句柄；移除最近记录仅删除本地记录。清理远程程序是单独操作。关闭不得把未提交的本地草稿写进服务器 Git 元数据 |
| 本地工具 | “在资源管理器打开”及本机终端不接收远程绝对路径。提供“复制远程路径”、“导出到本机”，以后可增加经用户配置的 VS Code Remote 跳转 |

### 身份模型

1. **ConnectionProfile** 是本机生成的 UUID 加受信任的 SSH 别名或结构化连接参数。密钥只记本机文件引用。主机、用户、端口、跳板或解析后目的地变动须重新确认。主机密钥验证由 OpenSSH 执行，不能仅靠别名标识机器。
2. **RepositoryLocation** 是带类型的本地路径或 `profileId + POSIX 绝对路径`。预连接时使用用户输入，连接后用服务器校验过的根去重。持久 `bookmarkId` 与地址分离。相同目录的不同主机配置默认隔离；同一服务器上多个别名的写冲突仍由服务器锁处理。
3. **RepositoryInfo** 包含工作树根、Git 目录、共享 Git 目录、是否裸仓库、对象格式、能力和运行时身份。用服务器解析的目录身份区分 worktree 和共享仓库。不使用客户端的 `Path.GetFullPath` 处理 Linux 路径。目录被替换或权限发生变化应使句柄失效。
4. **sessionId、repoId、watchSeq、epoch** 是短期标识。重连产生新进程会话和新句柄；过期响应与事件全部丢弃。写操作编号跨重连保留，不能使用瞬时 repoId 作为查账依据。

### 兼容旧数据

[RepositoryNode](../../src/ViewModels/RepositoryNode.cs#L64) 把 `Id` 视作目录；[Launcher](../../src/ViewModels/Launcher.cs#L361) 将 `FullPath` 写进工作区。第一版保留本地旧记录的原路径和读写格式，在本机配置目录单独保存版本化的 `remote-workspaces.v1.json`，[Workspace](../../src/ViewModels/Workspace.cs) 当前没有稳定 ID，先给每个工作区增加可选的持久 UUID，缺失时生成并保存一次。用它关联远程书签、标签顺序和选中项。若降级后 UUID 丢失，提供手动重新关联，不能按名称猜测。旧版只看到本地标签。先校验旧数据、备份、写同目录临时文件，再原子替换；读取失败时保留原文件并提示恢复。启动恢复只展示离线占位，未经允许不自动连接所有主机。

| 信息 | 落点和策略 |
|---|---|
| 主题、布局、分支折叠、历史过滤、最近仓库、未提交草稿 | 本机按用户与书签隔离。草稿默认只留内存，持久化需明确启用。远程模式不写 `.git/sourcegit.uistates` |
| 仓库 Git 配置、冲突状态、Git 身份、忽略规则、签名和钩子 | 仓库所在机器。允许显示的配置逐字段映射，禁止把 `git config -l`、认证 URL 或凭据文件直接传给客户端 |
| `sourcegit.settings`、自定义工具和模板 | 按字段区分展示偏好与仓库事实。桌面配置保留本机，不自动信任或执行服务器提供的外部命令、模板路径或 URL |
| 操作日志、缓存、安装包 | 服务端仅保留受限的运行记录和可回收安装文件；代码、差异和用户信息默认不在本机持久缓存。授权导出例外 |

## 6. 建议冻结的范围

**第一版目标**是 Windows、macOS、Linux 桌面，通过本机 OpenSSH 管理 Linux x64 / arm64、glibc 环境里的已有非裸仓库。优先验证 Linux x64。建议把远程 Git 2.34+ 作为首轮测试下限，额外探测功能；本地仍遵循 [README](../../README.md#how-to-use) 的兼容策略。没有部署权限、SFTP 或可执行目录时，支持管理员预装可验证的 Server。对 musl、Windows Server 和纯 SFTP 账号先明确提示限制。

**完整改造的界限**是每个现有用户动作都有明确执行位置、能力条件、失败处理和测试归属。涉及本机编辑器、签名硬件、AI 服务、全局信任配置或任意命令的动作，需要显式授权、专用适配或清晰禁用。功能不支持时显示原因，绝不静默使用本机仓库或凭据。

第一轮决策建议保留三个开关，默认值分别为远程功能关闭、远程写入关闭、跨主机持久导出关闭。验证通过后可按版本启用；本地路径不受远程开关影响。
