# Remote SSH 功能对照 · 协议第 5 版

[安装与升级](usage.md) · [初始迁移清单](inventory.md) · [自动化测试](../../tests/RemoteSSH)

## 如何判断一个动作在哪里执行

打开 SSH 标签后，仓库根目录、工作树、索引、对象、引用、文件监听和 Git 进程均在服务器。桌面端根据服务器返回的结构化结果绘制原有界面，处理选择、键盘、预览与确认。开发者在服务器用其他编辑器保存的文件会出现在同一工作区。无需在桌面挂载或克隆该目录。

每个标签有独立的仓库标识和权限。共享同一个 SSH 进程的标签可以同时查看不同仓库。客户端通过 [RemoteRepository](../../src/ViewModels/RemoteRepository.cs) 发出请求，[ServerSession](../../SourceGit.Server/ServerSession.cs) 管理目录浏览、创建及仓库实例，[RepositorySession](../../SourceGit.Core/RepositorySession.cs) 按操作类型分发。协议没有接收任意命令行的入口。

## 从本地功能逐项核对

对照 [src/Commands](../../src/Commands) 下的 91 个命令文件，按使用场景合并为 24 组。最后一列为本地实现的文件名，便于逐项复查。表中的能力受下方权限、版本和输入限制约束。一个文件可能有多种调用方式，表格只在主要场景中列出一次。

| 场景 | 核对的差异 | 当前 SSH 行为 | 本地命令文件 |
| --- | --- | --- | --- |
| 执行与信任 | 本机路径、Git 启动与目录授权 | 每个标签独立打开服务器仓库。服务端以参数数组调用 Git。确认所有权警告后，仅对本标签的准确路径授权。旧版 Git 忽略命令级 `safe.directory` 时显式指定已确认的 Git 目录和工作树。 | `Command`、`AddSafeDirectory` |
| 仓库发现 | 工作树以外的仓库类型与状态识别 | 核对根目录、Git 目录、共享目录和操作状态。可浏览裸仓库，拒绝对它做需要工作树的操作。 | `IsBareRepository`、`QueryGitCommonDir`、`QueryGitDir`、`QueryRepositoryRootPath`、`QueryRepositoryStatus` |
| 创建仓库 | 以前需手动登录创建 | 目录页可初始化工作树或空目录中的裸仓库，克隆到新子目录，支持递归子模块。 | `Init`、`Clone` |
| 引用与跟踪 | 跟踪、领先落后和标签元数据不完整 | 刷新分支、上游、标签和远程地址。服务端计算数量，历史图最多标记 2 万个分叉提交。 | `QueryBranches`、`QueryCurrentBranch`、`QueryCurrentBranchCommitHashes`、`QueryTags`、`QueryRemotes`、`QueryTrackStatus`、`QueryUpstreamOfCurrentBranch` |
| 提交与搜索 | 详情、作者提示与引用查找 | 按提交、作者、路径和内容搜索，解析引用、完整消息和包含提交的引用。支持命令面板和跳转。 | `QueryCommits`、`QuerySingleCommit`、`QueryCommitFullMessage`、`QueryRevisionByRefName`、`IsCommitSHA`、`QueryAuthors`、`QueryRefsContainsCommit` |
| 统计与签名 | 缺少统计与签名查询 | 在服务器按页查询活动数据，最多 20 万次提交。使用服务器上的验证工具检查签名，需要单独允许网络操作。 | `Statistics`、`QueryCommitSignInfo` |
| 版本比较 | 双提交对比后不能继续操作 | 支持跨分支、交换方向、提交与工作树比较、列出可拣选提交、从比较的一侧恢复选定文件。 | `CompareRevisions`、`Diff`、`QueryPickableCommits`、`IsAncestor`、`MergeBase`、`Restore` |
| 版本文件 | 以前主要显示文本和二进制摘要 | 在版本树查看文本、图片或十六进制，按需读取原始内容或另存。大文件先检查大小。 | `QueryRevisionObjects`、`QueryRevisionFileNames`、`QueryFileContent`、`QueryFileSize`、`IsBinary`、`SaveRevisionFile` |
| 文件追踪 | 目录和重命名追踪不全 | 查看文件和目录历史、逐行追溯，按相应版本的路径打开内容。 | `QueryFileHistory`、`Blame` |
| 工作区与索引 | 以前主要支持整文件和部分区块 | 支持按文件、区块、选中行暂存、取消暂存、丢弃，以及有预览的清理。amend 以父提交为基准，处理首次提交。 | `QueryLocalChanges`、`CountLocalChanges`、`QueryStagedChangesWithAmend`、`Add`、`Discard`、`Clean` |
| 路径和属性 | 文件右键操作缺失 | 管理忽略规则、假定未修改、停止跟踪、改名和可执行位。路径在服务器校验。 | `AssumeUnchanged`、`QueryAssumeUnchangedFiles`、`Move`、`Remove`、`UpdateIndexInfo` |
| 提交 | 提交选项不全，生成说明取差异依赖本机 Git | 支持签署说明、跳过钩子、重设作者和修改上次提交。AI 只能按所选暂存路径取服务器差异，发送前另行确认。 | `Commit`、`GetFileChangeForAI` |
| 分支、标签和检出 | 原有菜单只包含基本动作 | 分支的创建、跟踪、描述、重命名和删除，检出、快进、分离 HEAD、标签管理以及多种重置。检查其他工作树占用。 | `Branch`、`Checkout`、`Tag`、`Reset` |
| 合并与历史改写 | 缺少预览、批量处理和参数选择 | 复用合并和变基对话框，支持多个分支合并、批量拣选或还原。用临时对象目录预检冲突，旧 Git 无法预检时显示未知。 | `Merge`、`MergeTree`、`Rebase`、`Replay`、`CherryPick`、`Revert` |
| 交互式变基 | 以前需在终端编辑待办列表 | 界面排序和编辑，服务器验证提交集合并处理 pick、drop、edit、reword、squash、fixup。最多 512 个非合并提交。 | `QueryCommitsForInteractiveRebase`、`InteractiveRebase` |
| 冲突 | 原先需手工在服务器解冲突 | 使用内置差异和冲突编辑器。可选择某一侧、编辑文本、批量处理、暂存，再按 Git 状态继续、跳过或中止。 | `QueryConflictFileState`、`MergeTool`、`DiffTool` |
| 储藏 | 原有保存、应用和弹出选项少 | 支持选择路径、保留索引、包含未跟踪文件、创建分支、恢复文件、导出补丁、删除或清空。按储藏对象核验。 | `QueryStashes`、`Stash` |
| 同步 | 以前仅能按固定目标推拉 | 管理远程和推送地址、获取到指定分支、清理跟踪引用、选择拉取策略、推送分支、标签或指定提交。覆盖推送核对目标，自动获取按会话授权。 | `DoesBranchExistOnRemote`、`Remote`、`Fetch`、`Pull`、`Push` |
| 子模块 | 保留第 4 版的直接子模块能力 | 主仓库列出已登记模块，支持查看指针差异、打开、添加、递归更新、移动、调整配置、反初始化和移除。 | `QuerySubmodules`、`QuerySubmoduleRevision`、`QueryUpdatableSubmodules`、`Submodule` |
| 工作树 | 保留第 4 版的工作树与目录补全 | 主工作树和关联工作树共用服务器，支持打开、创建、锁定、解锁、移除及清理失效记录。 | `Worktree` |
| 补丁与归档 | 本机文件路径不能直接交给服务器 | 服务器生成提交或变更补丁与 ZIP。桌面通过文件选择器导入或保存，应用及邮件补丁提交由服务器执行。 | `FormatPatch`、`SaveChangesAsPatch`、`Apply`、`Am`、`Archive` |
| 大文件 | 缺少 LFS 管理和缓存预览 | 检测、仓库内启用、跟踪规则、拉取、推送、清理、锁定与解锁。校验缓存对象和锁的归属。 | `IsLFSFiltered`、`LFS` |
| 配置 | 仓库设置和问题跟踪规则原先依赖本机文件 | 服务器管理作者、签名、fetch.prune、无凭据的 HTTP 代理、提交模板、仓库设置、个人与共享问题跟踪规则。 | `Config`、`IssueTracker` |
| 其他工具 | 工具栏和历史工具缺少服务器入口 | 二分查找逐步标记和重置，Git Flow 初始化、开始和结束分支，Git 垃圾回收。 | `Bisect`、`GitFlow`、`GC` |

## 仍有差异的地方

- **每次打开都要选择权限。** 默认只读。写入与网络操作分开授权。仓库写入使用两分钟有效的一次性票据，执行前复核状态。自动获取只在当前标签明确授权后免逐次确认。断线后按操作编号查询结果。多步操作失败时先检查实际状态，已执行的步骤可能保留。
- **使用服务器的 Git 和扩展。** 基线为 Git 2.25.1。预检合并冲突需要 2.38 以上，预检变基冲突需要 2.44 以上。更低版本仍可执行合并和变基。Git 低于 2.35 时，仅储藏暂存内容会退化为储藏对应文件的所有改动，预览会提示。使用 Git LFS 或 Git Flow 前需要在服务器安装相应程序。LFS 默认缓存可预览，外部共享存储的清理受到限制。Git LFS 2 解锁前先检查整批文件，缺失或存在未提交改动时会提前提示。
- **认证与外部工具。** SSH 登录密码可由桌面系统钥匙串保存。推拉、签名和验证使用服务器已有的非交互凭据与工具。需要在终端输入的上游口令、签名 PIN 和交互编辑器无法由桌面代答。外部文件管理器、终端和本机 diff / merge 工具无法直接打开服务器路径。远端使用内置查看与冲突编辑器。
- **自定义动作。** 登录用户需先在服务器的 `~/.sourcegit-server/actions/` 放置可信可执行文件。动作只引用文件名，不允许路径、符号链接、组可写或其他用户可写的程序。服务端核验文件摘要，按 SSH 用户身份执行。启用写入和网络后仍须核对动作和参数。仅放置能安全处理仓库参数的专用程序。
- **桌面侧的数据交换。** 剪贴板、系统钥匙串、用户明确选择的补丁导入和另存路径留在桌面端。可选 AI 提交助手使用桌面端配置的模型与密钥。服务器读取所选暂存差异，用户开启网络并确认后，桌面端才会把分支、路径和相关差异发给模型。未发送请求时，浏览仓库无需配置模型。
- **仓库设置。** 可写配置包含表中列出的字段。凭据、任意 Git 配置键和本机程序路径无法通过此界面写入服务器。自定义提交类型文件应在工作树内。标签内的临时草稿与部分界面状态不跨会话保存。
- **文本与容量。** 逐行和区块操作需要可解析的 UTF-8 文本差异，且关闭忽略空白。二进制和过大冲突可按整文件处理。批量选择通常限 512 个路径，清理不会递归删除任意目录。预览上限 8 MiB，单个文件与 ZIP 导出上限 32 MiB，导入 UTF-8 补丁上限 2,949,120 字节。单次请求和单帧上限 4 MiB，较大响应自动分块，序列化后总上限 64 MiB。
- **信任边界。** 只打开可信仓库。Git 自身的钩子、过滤器和服务端配置可执行登录用户权限下的程序。只读和网络选项控制客户端能请求的操作，不能替代操作系统隔离。多个 SourceGit 会话按公共 Git 目录互斥，其他编辑器和终端不受这把锁约束。

## 验证方法

按照[构建和测试](usage.md#构建和测试)生成服务端和校验清单。直接执行 `test_server.py` 验证实际 Git 状态，再用 `ssh_smoke.py` 经过 OpenSSH 传输运行。测试使用临时仓库和隔离的测试数据。

| 覆盖范围 | 测试入口 |
| --- | --- |
| 版本协商、分块、多仓库、文件变更、子模块和工作树 | `test_server.py`、`ssh_smoke.py` |
| 区块和行、清理与索引、冲突和中断操作 | `check_index.py`、`check_conflicts.py` |
| 引用、储藏、推拉、比较和恢复 | `check_refs.py`、`check_sync.py` |
| LFS、图片、二进制、签名和统计 | `check_lfs.py`、`check_media.py` |
| 创建、裸仓库、配置、补丁、变基、工具和动作限制 | `check_tools.py` |
| 桌面交互、仓库界面、多标签、进程跟踪和密码保存 | [RemoteSSH.Desktop](../../tests/RemoteSSH.Desktop) |

桌面测试通过 Git 的 `GIT_TRACE2_EVENT` 检查指定交互期间的本机 Git 调用，服务端会清理继承的 Git 环境变量。Git LFS 不存在时，相关用例会明确跳过。测试使用本地模拟的上游和锁服务，未连接用户的生产服务器、真实签名设备或外部 AI 服务。安装 Git Flow 时也会在临时仓库验证初始化、创建功能分支、提交和结束分支。
