# 调研证据与局限

[返回设计首页](README.md) · [迁移清单](inventory.md)

## 1. 基线与取样范围

- 仓库 `jiangzhimingx/sourcegit`，`197646fd4e4cdd344bc9baa21aaedfbb4de53865`，版本 `2026.25`。AvaloniaEdit 子模块固定在 `ddf00a91dc0da29b85c79b85c9583860213a99ff`。调查基于已有检出和 Debug 依赖，仅输出设计资料。
- 机器环境为 Debian 13 x64，.NET SDK 10.0.405、Git 2.56.1、OpenSSH 10.0p2。该版本的 [SourceGit.slnx](../../SourceGit.slnx) 引用桌面应用及两个 AvaloniaEdit 库，没有主仓库测试项目。上次环境准备已构建桌面应用。本次未实现 Server，也未做应用性能测试。
- [用户功能列表](../../README.md#highlights) 与实际命令、视图、模型、设置、应用启动和 CI 同时检查。AvaloniaEdit 内部实现、生成文件和翻译资源未纳入 C# 统计。

### 静态检查方法

在独立临时目录中使用该 SDK 的 Roslyn，输入 `git ls-files 'src/*.cs'` 的 516 个源文件，按 DEBUG、NET10_0 配置解析语法树。引用 .NET 10 参考程序集、现有 `project.assets.json` 的编译依赖和已构建的子模块 DLL。遍历 `InvocationExpressionSyntax` 和 `BaseObjectCreationExpressionSyntax`，对 `SemanticModel.GetSymbolInfo(node).Symbol` 能解析为方法的表达式，按声明类型而非文本包含计数。构造与方法链分开算。没有执行源生成器，未解析的调用、属性访问、扩展方法内部行为、反射与 XAML 不在计数内。结果是**直接调用的筛查清单**，不是精确的全部运行路径。

| 所在目录 | C# 文件 | 调用 Commands 的文件 / 表达式 | 直接文件操作的文件 / 表达式 | 直接进程操作的文件 / 表达式 |
|---|---:|---:|---:|---:|
| Commands | 91 | 65 / 249 | 7 / 24 | 17 / 60 |
| ViewModels | 136 | 93 / 689 | 32 / 167 | 2 / 12 |
| Views | 185 | 7 / 42 | 19 / 52 | 1 / 1 |
| Models | 80 | 0 / 0 | 12 / 63 | 1 / 2 |
| Native | 4 | 0 / 0 | 4 / 43 | 4 / 48 |
| AI | 6 | 1 / 2 | 1 / 3 | 0 / 0 |
| Converters | 10 | 0 / 0 | 0 / 0 | 0 / 0 |
| src 根目录 | 4 | 1 / 6 | 2 / 18 | 0 / 0 |

`Commands` 匹配 `SourceGit.Commands.*`，FS 匹配 `System.IO` 下的 File、FileInfo、Directory、DirectoryInfo、FileSystemWatcher、FileStream，Proc 匹配 Process 和 ProcessStartInfo。路径计算单独排查。两个桌面层合计额外发现 142 处 Path 方法调用、109 处 Native.OS 方法调用，包含纯本地操作。三类主筛查结果在桌面两层取并集得到 122 个文件。

### 关键结论的源码依据

| 事实 | 对方案的约束 |
|---|---|
| [Command](../../src/Commands/Command.cs#L193) 将当前进程用作 SSH Askpass 和编辑器，设置本机凭据助手及工作目录 | 不能在服务器直接使用桌面可执行文件或本机路径 |
| [QueryFileContent](../../src/Commands/QueryFileContent.cs#L12)、[SaveChangesAsPatch](../../src/Commands/SaveChangesAsPatch.cs#L54)、[SaveRevisionFile](../../src/Commands/SaveRevisionFile.cs#L30)、[UpdateIndexInfo](../../src/Commands/UpdateIndexInfo.cs#L53) 自行构造 Git 进程 | 只改公共基类会漏掉内容、补丁、保存和索引路径 |
| [DiffResult](../../src/Models/DiffResult.cs#L3)、[CommitGraph](../../src/Models/CommitGraph.cs#L4)、[RepositorySettings](../../src/Models/RepositorySettings.cs#L9)、[JsonCodeGen](../../src/App.JsonCodeGen.cs#L55) 涉及 UI 类型 | 源生成配置、契约与 Avalonia 展示对象分开 |
| [QueryLocalChanges](../../src/Commands/QueryLocalChanges.cs#L36) 和 [CompareRevisions](../../src/Commands/CompareRevisions.cs#L38) 读取逐行结果，[Diff](../../src/Commands/Diff.cs#L64) 整段缓冲输出 | 新增 NUL 路径解析、有界流和显式错误返回 |
| [Watcher](../../src/Models/Watcher.cs#L250) 遇到错误会标脏，[Repository](../../src/ViewModels/Repository.cs#L2022) 管理自动抓取 | 复用分类和去抖，跨网络增加序号、对账与权限门控 |
| [InProgressContexts](../../src/ViewModels/InProgressContexts.cs#L137)、[WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L815)、[InteractiveRebase](../../src/ViewModels/InteractiveRebase.cs#L355) 操作 Git 状态文件 | 只读查看与修改流程必须分开；服务端需要恢复机制 |
| [AI 工具](../../src/AI/ChatTools.cs#L45) 取文件变更，[自定义动作](../../src/ViewModels/ExecuteCustomAction.cs#L264) 启动外部程序，[信任设置](../../src/Commands/AddSafeDirectory.cs) 写全局配置 | 不将所有本地能力自动暴露给远端 |

## 2. 已执行的本机实验

在一次性独立临时目录创建合成仓库，忽略用户和系统 Git 配置，使用测试身份，无真实仓库凭据。用 Python 子进程逐项断言退出码、字节或 Git 状态。下列 **14 项均通过**，其中 13 项检查 Git 行为，1 项离线检查 OpenSSH 配置。没有对目标开发机发起 SSH 登录。

| 编号 | 设置和检查 | 实际观测 |
|---|---|---|
| G01 | `git init -b main` 后对空仓库运行 `git --no-optional-locks status --porcelain=v2 --branch -z` | `branch.oid (initial)` 和 main，能区分空仓库与命令错误 |
| G02 | A 写入 first，B 改为 second，C 新增 other，D 把 A 文件还原为 first | `diff --name-only -z B D` 含 A 文件和 other；比较 A 与 D 仅含 other |
| G03 | 标准输入传多行中文消息到 `git commit -F -` | `git log -1 --format=%B` 读回相同正文 |
| G04 | 同一文件先暂存 staged，再写 work | 状态为 MM，cached 差异与工作树差异不同 |
| G05 | 已暂存重命名，目标名含前导短横、中文、空格、制表和换行 | 状态 v2 的 `2 R.` 记录按新名 NUL 旧名 NUL 输出 |
| G06 | `--no-optional-locks status` 前后比较索引 | 此夹具的 index 字节相同；这不构成对所有仓库无副作用的证明 |
| G07 | 同时存在 `:(glob)*`、换行文件名、`-a b` 和额外未跟踪文件 | `--literal-pathspecs add --pathspec-from-file=- --pathspec-file-nul` 只暂存所选三项 |
| G08 | 以 `git diff --no-index -- /dev/null untracked` 获取新文件差异 | 有效补丁，退出码 1 |
| G09 | 获取 A 文件补丁，`apply --cached --check` 后应用到索引，重复预检相同补丁 | 首次成功，二次预检退出 1，说明旧补丁不能直接重放 |
| G10 | 临时仓库 pre-commit 钩子返回 1 | 提交失败且 HEAD 未前移 |
| G11 | `git init --bare` 后读取 `--is-bare-repository` | true |
| G12 | `git init --object-format=sha256` 后读取 `--show-object-format` | sha256。仅验证格式识别 |
| S01 | 临时 SSH 别名指定 2222 端口、强制 TTY、代理和本地转发，用 `ssh -G -F <测试配置> -T -a -x -o ClearAllForwardings=yes -o StrictHostKeyChecking=yes -o ControlPath=none -o PermitLocalCommand=no sgdev` | 别名解析出账号和端口，TTY 与代理关闭，清空转发，无本地转发条目，严格主机校验生效。未连接网络 |

**仍需实测的项目**包括 Server 编译和安装、制品签名、SSH 实际认证与跳板、跨平台 UI、断线幂等、外部写并发、网络文件系统、内存与延迟目标。不能从这些本机实验推导出应用已经支持远程仓库。

## 3. 一手资料和采用范围

阅读下列上游项目的文档源文件。Git 规范引用 v2.54.0，实验使用 2.56.1。最低版本的可用能力仍需单独测试。以下证据用于决定约束，项目自己的限额和性能目标是设计建议。

- [VS Code Remote SSH](https://github.com/microsoft/vscode-docs/blob/811179d4c2b6a3af951737744fde529bee9e5e1f/docs/remote/ssh.md#L10) 说明客户端和远端组件分工及服务器独立安装。这里只借鉴部署方式，不依赖 VS Code Server 或它的专有协议。
- [OpenSSH ssh(1) 的命令参数](https://github.com/openssh/openssh-portable/blob/V_10_0_P1/ssh.1#L99)、[无伪终端传输](https://github.com/openssh/openssh-portable/blob/V_10_0_P1/ssh.1#L1085)、[退出状态](https://github.com/openssh/openssh-portable/blob/V_10_0_P1/ssh.1#L1664) 以及 [ssh_config(5)](https://github.com/openssh/openssh-portable/blob/V_10_0_P1/ssh_config.5#L2003) 约束固定启动命令、字节流与主机校验。
- [LSP 3.17 基础协议](https://github.com/microsoft/language-server-protocol/blob/f0e04f524315ea1e9d431437c6a566abdc1b59cb/_specifications/lsp/3.17/specification.md#L26) 定义 ASCII 帧头、字节长度、UTF-8 及取消后仍需响应。本设计只借鉴分帧和交互规则。
- [.NET Native AOT](https://github.com/dotnet/docs/blob/7a7bd8b022bdaba76157f265a71d4c6721c7236e/docs/core/deploying/native-aot/index.md#L95) 说明 Linux 构建环境约束、平台和裁剪限制。[System.Text.Json 源生成](https://github.com/dotnet/docs/blob/7a7bd8b022bdaba76157f265a71d4c6721c7236e/docs/standard/serialization/system-text-json/source-generation.md#L164) 说明异步序列化和禁用反射。
- [Git 仓库发现](https://github.com/git/git/blob/v2.54.0/Documentation/git-rev-parse.adoc#L246)、[多工作树路径](https://github.com/git/git/blob/v2.54.0/Documentation/git-worktree.adoc#L378)、[全局参数](https://github.com/git/git/blob/v2.54.0/Documentation/git.adoc#L183) 约束 Git 目录识别、可选锁、惰性获取和路径处理。
- [Git status](https://github.com/git/git/blob/v2.54.0/Documentation/git-status.adoc#L370)、[Git diff](https://github.com/git/git/blob/v2.54.0/Documentation/git-diff.adoc#L117)、[Git add](https://github.com/git/git/blob/v2.54.0/Documentation/git-add.adoc#L203)、[Git apply](https://github.com/git/git/blob/v2.54.0/Documentation/git-apply.adoc#L59) 分别确认重命名、端点比较、NUL 参数和补丁检查语义。
- [Git commit](https://github.com/git/git/blob/v2.54.0/Documentation/git-commit.adoc#L172)、[Git hooks](https://github.com/git/git/blob/v2.54.0/Documentation/githooks.adoc#L97)、[Git push](https://github.com/git/git/blob/v2.54.0/Documentation/git-push.adoc#L251) 用于提交消息、钩子失败及显式租约设计。

## 4. 图与可阅读性

两图为提议架构的部署图和写入恢复流程图，适合代码评审，不是正式 UML 或已实现的依赖图。可用相邻章节的项目表、状态表及编号步骤替代图片阅读。源文件位于 `figures/*.dot`，用 Graphviz 2.42.4 与 Noto Sans CJK SC 渲染。每次修改后核对节点、箭头、图注和正文的一致性，检查中文与缩放显示。

```sh
cd docs/remote-ssh/figures
dot -Tsvg architecture.dot -o architecture.svg
dot -Tsvg write.dot -o write.svg
```
