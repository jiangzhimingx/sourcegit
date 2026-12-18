# 迁移清单

[当前实现与限制](parity.md) · [返回设计首页](README.md) · [实施与验收](delivery.md) · [统计口径](evidence.md)

## 命令文件逐项归属

以 197646fd 为基线。每个命令文件只分配一个首次迁移阶段。列出的阶段按最初可用子集划分，不授权整个类或所有重载。P1 在本机先确定行为，P2 才开启远程只读预览。后续步骤始终按方法和仓库能力单独放行。

第三列列出最多两个使用点，优先展示非命令层的调用。行号是基线链接。第四列是该文件内静态解析的直接调用表达式数，Proc 指进程，FS 指文件，OS 指 Native.OS 方法，Notify 指通知方法。空值不排除间接依赖或属性访问。

| 源文件 | 首次迁移 · 归属 | 示例调用位置 | 直接调用 | 迁移关注点 |
|---|---|---|---|---|
| [Command](../../src/Commands/Command.cs) | P1 · Core 执行器 | [InProgressContexts](../../src/ViewModels/InProgressContexts.cs#L59)、[Welcome](../../src/ViewModels/Welcome.cs#L140) | Proc12 · OS3 · Notify1 | 取消、分离输出、参数数组、宿主适配。仅内部使用 |
| [IsBareRepository](../../src/Commands/IsBareRepository.cs) | P1 · 仓库发现 | [Launcher](../../src/ViewModels/Launcher.cs#L78)、[OpenLocalRepository](../../src/ViewModels/OpenLocalRepository.cs#L80) | FS6 | 绑定真实根、私有 Git 目录与共享目录 |
| [QueryGitCommonDir](../../src/Commands/QueryGitCommonDir.cs) | P1 · 仓库发现 | [ImageSource](../../src/ViewModels/ImageSource.cs#L65) | — | 绑定真实根、私有 Git 目录与共享目录 |
| [QueryGitDir](../../src/Commands/QueryGitDir.cs) | P1 · 仓库发现 | [DirHistories](../../src/ViewModels/DirHistories.cs#L82)、[Launcher](../../src/ViewModels/Launcher.cs#L495) | — | 绑定真实根、私有 Git 目录与共享目录 |
| [QueryRepositoryRootPath](../../src/Commands/QueryRepositoryRootPath.cs) | P1 · 仓库发现 | [App.axaml](../../src/App.axaml.cs#L350)、[Launcher](../../src/ViewModels/Launcher.cs#L87) | — | 绑定真实根、私有 Git 目录与共享目录 |
| [QueryBranches](../../src/Commands/QueryBranches.cs) | P1 · 摘要与引用 | [Repository](../../src/ViewModels/Repository.cs#L1273)、[Statistics](../../src/ViewModels/Statistics.cs#L79) | — | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryCurrentBranch](../../src/Commands/QueryCurrentBranch.cs) | P1 · 摘要与引用 | [InProgressContexts](../../src/ViewModels/InProgressContexts.cs#L318)、[WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L729) | — | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryCurrentBranchCommitHashes](../../src/Commands/QueryCurrentBranchCommitHashes.cs) | P1 · 摘要与引用 | [SearchCommitContext](../../src/ViewModels/SearchCommitContext.cs#L154) | Proc3 | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryTags](../../src/Commands/QueryTags.cs) | P1 · 摘要与引用 | [Repository](../../src/ViewModels/Repository.cs#L1328) | — | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryTrackStatus](../../src/Commands/QueryTrackStatus.cs) | P1 · 摘要与引用 | [QueryBranches](../../src/Commands/QueryBranches.cs#L49) | — | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryUpstreamOfCurrentBranch](../../src/Commands/QueryUpstreamOfCurrentBranch.cs) | P1 · 摘要与引用 | [Repository](../../src/ViewModels/Repository.cs#L1361) | — | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryRemotes](../../src/Commands/QueryRemotes.cs) | P1 · 摘要与引用 | [Repository](../../src/ViewModels/Repository.cs#L1274) | — | 主机侧汇总，过滤 URL 和本地凭据字段 |
| [QueryCommits](../../src/Commands/QueryCommits.cs) | P1 · 历史与单提交 | [Blame](../../src/ViewModels/Blame.cs#L178)、[DirHistories](../../src/ViewModels/DirHistories.cs#L63) | Proc3 | 完整 OID、分页、选择令牌和提交元数据 |
| [QuerySingleCommit](../../src/Commands/QuerySingleCommit.cs) | P1 · 历史与单提交 | [App.axaml](../../src/App.axaml.cs#L404)、[BlameCommandPalette](../../src/ViewModels/BlameCommandPalette.cs#L49) | — | 完整 OID、分页、选择令牌和提交元数据 |
| [QueryCommitFullMessage](../../src/Commands/QueryCommitFullMessage.cs) | P1 · 历史与单提交 | [Blame](../../src/ViewModels/Blame.cs#L79)、[CommitDetail](../../src/ViewModels/CommitDetail.cs#L483) | — | 完整 OID、分页、选择令牌和提交元数据 |
| [QueryRevisionByRefName](../../src/Commands/QueryRevisionByRefName.cs) | P1 · 历史与单提交 | [Fetch](../../src/ViewModels/Fetch.cs#L113)、[FetchInto](../../src/ViewModels/FetchInto.cs#L49) | — | 完整 OID、分页、选择令牌和提交元数据 |
| [IsCommitSHA](../../src/Commands/IsCommitSHA.cs) | P1 · 历史与单提交 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L581)、[SearchCommitContext](../../src/ViewModels/SearchCommitContext.cs#L120) | — | 完整 OID、分页、选择令牌和提交元数据 |
| [CompareRevisions](../../src/Commands/CompareRevisions.cs) | P1 · 对比与预览 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L511)、[Compare](../../src/ViewModels/Compare.cs#L316) | Proc3 | 显式端点、字节流及限额。LFS 下载另授权 |
| [Diff](../../src/Commands/Diff.cs) | P1 · 对比与预览 | [DiffContext](../../src/ViewModels/DiffContext.cs#L137) | Proc3 | 显式端点、字节流及限额。LFS 下载另授权 |
| [QueryFileContent](../../src/Commands/QueryFileContent.cs) | P1 · 对比与预览 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L699)、[FileHistories](../../src/ViewModels/FileHistories.cs#L134) | Proc6 · Notify2 | 显式端点、字节流及限额。LFS 下载另授权 |
| [QueryFileSize](../../src/Commands/QueryFileSize.cs) | P1 · 对比与预览 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L692)、[DiffContext](../../src/ViewModels/DiffContext.cs#L281) | — | 显式端点、字节流及限额。LFS 下载另授权 |
| [IsBinary](../../src/Commands/IsBinary.cs) | P1 · 对比与预览 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L681)、[FileHistories](../../src/ViewModels/FileHistories.cs#L118) | — | 显式端点、字节流及限额。LFS 下载另授权 |
| [QueryLocalChanges](../../src/Commands/QueryLocalChanges.cs) | P1 · 工作树快照 | [Repository](../../src/ViewModels/Repository.cs#L1478)、[StashChanges](../../src/ViewModels/StashChanges.cs#L76) | Proc2 · OS1 | NUL 记录、未跟踪、冲突及错误语义 |
| [QueryRepositoryStatus](../../src/Commands/QueryRepositoryStatus.cs) | P1 · 工作树快照 | [RepositoryNode](../../src/ViewModels/RepositoryNode.cs#L183) | — | NUL 记录、未跟踪、冲突及错误语义 |
| [CountLocalChanges](../../src/Commands/CountLocalChanges.cs) | P1 · 工作树快照 | [Checkout](../../src/ViewModels/Checkout.cs#L65)、[CheckoutAndFastForward](../../src/ViewModels/CheckoutAndFastForward.cs#L70) | — | NUL 记录、未跟踪、冲突及错误语义 |
| [QueryRevisionObjects](../../src/Commands/QueryRevisionObjects.cs) | P2 · 历史扩展 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L403)、[FileHistories](../../src/ViewModels/FileHistories.cs#L99) | Proc3 | 游标、原始路径、按需内容及计算取消 |
| [QueryRevisionFileNames](../../src/Commands/QueryRevisionFileNames.cs) | P2 · 历史扩展 | [BlameCommandPalette](../../src/ViewModels/BlameCommandPalette.cs#L45)、[CommitDetail](../../src/ViewModels/CommitDetail.cs#L634) | Proc3 | 游标、原始路径、按需内容及计算取消 |
| [QueryFileHistory](../../src/Commands/QueryFileHistory.cs) | P2 · 历史扩展 | [FileHistories](../../src/ViewModels/FileHistories.cs#L265) | — | 游标、原始路径、按需内容及计算取消 |
| [QueryRefsContainsCommit](../../src/Commands/QueryRefsContainsCommit.cs) | P2 · 历史扩展 | [Checkout](../../src/ViewModels/Checkout.cs#L44)、[CheckoutAndFastForward](../../src/ViewModels/CheckoutAndFastForward.cs#L49) | — | 游标、原始路径、按需内容及计算取消 |
| [QueryAuthors](../../src/Commands/QueryAuthors.cs) | P2 · 历史扩展 | [SearchCommitContext](../../src/ViewModels/SearchCommitContext.cs#L206) | — | 游标、原始路径、按需内容及计算取消 |
| [Blame](../../src/Commands/Blame.cs) | P2 · 历史扩展 | [Blame](../../src/ViewModels/Blame.cs#L194) | — | 游标、原始路径、按需内容及计算取消 |
| [Statistics](../../src/Commands/Statistics.cs) | P2 · 历史扩展 | [Statistics](../../src/ViewModels/Statistics.cs#L94) | — | 游标、原始路径、按需内容及计算取消 |
| [IsAncestor](../../src/Commands/IsAncestor.cs) | P2 · 引用分析 | [SearchCommitContext](../../src/ViewModels/SearchCommitContext.cs#L130) | — | 区分否、错误和验签能力缺失 |
| [MergeBase](../../src/Commands/MergeBase.cs) | P2 · 引用分析 | [Rebase](../../src/ViewModels/Rebase.cs#L96) | — | 区分否、错误和验签能力缺失 |
| [QueryPickableCommits](../../src/Commands/QueryPickableCommits.cs) | P2 · 引用分析 | [Compare](../../src/ViewModels/Compare.cs#L291) | Proc3 | 区分否、错误和验签能力缺失 |
| [QueryCommitSignInfo](../../src/Commands/QueryCommitSignInfo.cs) | P2 · 引用分析 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L501) | — | 区分否、错误和验签能力缺失 |
| [Add](../../src/Commands/Add.cs) | P2 · 索引操作 | [MergeConflictEditor](../../src/ViewModels/MergeConflictEditor.cs#L206)、[WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L390) | — | 路径限定，验证索引指纹。整仓 reset 到 P3 |
| [Reset](../../src/Commands/Reset.cs) | P2 · 索引操作 | [Reset](../../src/ViewModels/Reset.cs#L39)、[WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L438) | — | 路径限定，验证索引指纹。整仓 reset 到 P3 |
| [UpdateIndexInfo](../../src/Commands/UpdateIndexInfo.cs) | P2 · 索引操作 | [WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L423) | Proc3 · Notify2 | 路径限定，验证索引指纹。整仓 reset 到 P3 |
| [QueryStagedChangesWithAmend](../../src/Commands/QueryStagedChangesWithAmend.cs) | P2 · 索引操作 | [WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L791) | — | 路径限定，验证索引指纹。整仓 reset 到 P3 |
| [Commit](../../src/Commands/Commit.cs) | P2 · 提交 | [WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L713) | FS2 | 确认空提交、amend 和签名。返回新 OID |
| [Config](../../src/Commands/Config.cs) | P2 · 设置 | [AddRemote](../../src/ViewModels/AddRemote.cs#L116)、[Clone](../../src/ViewModels/Clone.cs#L160) | — | 分开读写。按字段授权，不暴露通用配置命令 |
| [IssueTracker](../../src/Commands/IssueTracker.cs) | P2 · 设置 | [Repository](../../src/ViewModels/Repository.cs#L745)、[RepositoryConfigure](../../src/ViewModels/RepositoryConfigure.cs#L308) | FS1 | 分开读写。按字段授权，不暴露通用配置命令 |
| [AssumeUnchanged](../../src/Commands/AssumeUnchanged.cs) | P3 · 文件与清理 | [AssumeUnchangedManager](../../src/ViewModels/AssumeUnchangedManager.cs#L31)、[WorkingCopy.axaml](../../src/Views/WorkingCopy.axaml.cs#L479) | — | 列出影响范围，清理单独授权，处理部分完成 |
| [QueryAssumeUnchangedFiles](../../src/Commands/QueryAssumeUnchangedFiles.cs) | P3 · 文件与清理 | [AssumeUnchangedManager](../../src/ViewModels/AssumeUnchangedManager.cs#L18) | — | 列出影响范围，清理单独授权，处理部分完成 |
| [Clean](../../src/Commands/Clean.cs) | P3 · 文件与清理 | [Discard](../../src/Commands/Discard.cs#L40) | — | 列出影响范围，清理单独授权，处理部分完成 |
| [Discard](../../src/Commands/Discard.cs) | P3 · 文件与清理 | [Discard](../../src/ViewModels/Discard.cs#L82)、[Pull](../../src/ViewModels/Pull.cs#L148) | FS7 · Notify2 | 列出影响范围，清理单独授权，处理部分完成 |
| [Move](../../src/Commands/Move.cs) | P3 · 文件与清理 | [MoveSubmodule](../../src/ViewModels/MoveSubmodule.cs#L41) | — | 列出影响范围，清理单独授权，处理部分完成 |
| [Remove](../../src/Commands/Remove.cs) | P3 · 文件与清理 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L257)、[Compare](../../src/ViewModels/Compare.cs#L168) | — | 列出影响范围，清理单独授权，处理部分完成 |
| [Restore](../../src/Commands/Restore.cs) | P3 · 文件与清理 | [Discard](../../src/Commands/Discard.cs#L90) | — | 列出影响范围，清理单独授权，处理部分完成 |
| [Branch](../../src/Commands/Branch.cs) | P3 · 分支和标签 | [CreateBranch](../../src/ViewModels/CreateBranch.cs#L217)、[DeleteBranch](../../src/ViewModels/DeleteBranch.cs#L103) | — | 检查占用和脏状态。远端引用修改另需 network |
| [Checkout](../../src/Commands/Checkout.cs) | P3 · 分支和标签 | [Checkout](../../src/ViewModels/Checkout.cs#L59)、[CheckoutAndFastForward](../../src/ViewModels/CheckoutAndFastForward.cs#L64) | — | 检查占用和脏状态。远端引用修改另需 network |
| [Tag](../../src/Commands/Tag.cs) | P3 · 分支和标签 | [CreateTag](../../src/ViewModels/CreateTag.cs#L95)、[DeleteMultipleTags](../../src/ViewModels/DeleteMultipleTags.cs#L35) | FS2 | 检查占用和脏状态。远端引用修改另需 network |
| [Stash](../../src/Commands/Stash.cs) | P3 · 储藏 | [ApplyStash](../../src/ViewModels/ApplyStash.cs#L39)、[Checkout](../../src/ViewModels/Checkout.cs#L68) | — | 以 OID 复核序号及 pop 部分成功 |
| [QueryStashes](../../src/Commands/QueryStashes.cs) | P3 · 储藏 | [Repository](../../src/ViewModels/Repository.cs#L1511) | — | 以 OID 复核序号及 pop 部分成功 |
| [DoesBranchExistOnRemote](../../src/Commands/DoesBranchExistOnRemote.cs) | P3 · 上游 | [DeleteBranch](../../src/ViewModels/DeleteBranch.cs#L140)、[DeleteMultipleBranches](../../src/ViewModels/DeleteMultipleBranches.cs#L59) | — | 独立凭据，实际目的地与引用，分步报告 |
| [Fetch](../../src/Commands/Fetch.cs) | P3 · 上游 | [AddRemote](../../src/ViewModels/AddRemote.cs#L120)、[Fetch](../../src/ViewModels/Fetch.cs#L89) | — | 独立凭据，实际目的地与引用，分步报告 |
| [Pull](../../src/Commands/Pull.cs) | P3 · 上游 | [Pull](../../src/ViewModels/Pull.cs#L159) | — | 独立凭据，实际目的地与引用，分步报告 |
| [Push](../../src/Commands/Push.cs) | P3 · 上游 | [CreateTag](../../src/ViewModels/CreateTag.cs#L108)、[DeleteBranch](../../src/ViewModels/DeleteBranch.cs#L147) | — | 独立凭据，实际目的地与引用，分步报告 |
| [Remote](../../src/Commands/Remote.cs) | P3 · 上游 | [AddRemote](../../src/ViewModels/AddRemote.cs#L104)、[DeleteRemote](../../src/ViewModels/DeleteRemote.cs#L27) | — | 独立凭据，实际目的地与引用，分步报告 |
| [Merge](../../src/Commands/Merge.cs) | P3 · 整合与恢复 | [Merge](../../src/ViewModels/Merge.cs#L102)、[MergeMultiple](../../src/ViewModels/MergeMultiple.cs#L50) | — | 能力检测、冲突状态机和恢复，不能假定预检无副作用 |
| [MergeTree](../../src/Commands/MergeTree.cs) | P3 · 整合与恢复 | [Merge](../../src/ViewModels/Merge.cs#L160) | Proc3 | 能力检测、冲突状态机和恢复，不能假定预检无副作用 |
| [CherryPick](../../src/Commands/CherryPick.cs) | P3 · 整合与恢复 | [CherryPick](../../src/ViewModels/CherryPick.cs#L79) | — | 能力检测、冲突状态机和恢复，不能假定预检无副作用 |
| [Rebase](../../src/Commands/Rebase.cs) | P3 · 整合与恢复 | [Rebase](../../src/ViewModels/Rebase.cs#L79) | — | 能力检测、冲突状态机和恢复，不能假定预检无副作用 |
| [Revert](../../src/Commands/Revert.cs) | P3 · 整合与恢复 | [Revert](../../src/ViewModels/Revert.cs#L34) | — | 能力检测、冲突状态机和恢复，不能假定预检无副作用 |
| [QueryConflictFileState](../../src/Commands/QueryConflictFileState.cs) | P3 · 整合与恢复 | [Conflict](../../src/ViewModels/Conflict.cs#L60)、[WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L771) | Proc3 | 能力检测、冲突状态机和恢复，不能假定预检无副作用 |
| [InteractiveRebase](../../src/Commands/InteractiveRebase.cs) | P4 · 高级历史 | [InteractiveRebase](../../src/ViewModels/InteractiveRebase.cs#L393) | — | 编辑器桥、指令约束、版本探测、限制 bisect 子命令 |
| [QueryCommitsForInteractiveRebase](../../src/Commands/QueryCommitsForInteractiveRebase.cs) | P4 · 高级历史 | [InteractiveRebase](../../src/ViewModels/InteractiveRebase.cs#L177) | — | 编辑器桥、指令约束、版本探测、限制 bisect 子命令 |
| [Replay](../../src/Commands/Replay.cs) | P4 · 高级历史 | [Rebase](../../src/ViewModels/Rebase.cs#L111) | Proc3 | 编辑器桥、指令约束、版本探测、限制 bisect 子命令 |
| [Bisect](../../src/Commands/Bisect.cs) | P4 · 高级历史 | [Repository](../../src/ViewModels/Repository.cs#L1242) | — | 编辑器桥、指令约束、版本探测、限制 bisect 子命令 |
| [Apply](../../src/Commands/Apply.cs) | P4 · 补丁与导入 | [Apply](../../src/ViewModels/Apply.cs#L135)、[StashesPage](../../src/ViewModels/StashesPage.cs#L256) | — | 服务端复建或受控上传，检查后再应用 |
| [Am](../../src/Commands/Am.cs) | P4 · 补丁与导入 | [Apply](../../src/ViewModels/Apply.cs#L129) | — | 服务端复建或受控上传，检查后再应用 |
| [Archive](../../src/Commands/Archive.cs) | P4 · 下载 | [Archive](../../src/ViewModels/Archive.cs#L55) | — | 远端生成，受控流到本地指定位置 |
| [FormatPatch](../../src/Commands/FormatPatch.cs) | P4 · 下载 | [Repository](../../src/ViewModels/Repository.cs#L1788) | — | 远端生成，受控流到本地指定位置 |
| [SaveChangesAsPatch](../../src/Commands/SaveChangesAsPatch.cs) | P4 · 下载 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L224)、[Compare](../../src/ViewModels/Compare.cs#L276) | Proc3 · FS3 · Notify1 | 远端生成，受控流到本地指定位置 |
| [SaveRevisionFile](../../src/Commands/SaveRevisionFile.cs) | P4 · 下载 | [BinaryFileViewer](../../src/ViewModels/BinaryFileViewer.cs#L38)、[CommitDetail](../../src/ViewModels/CommitDetail.cs#L437) | Proc3 · FS3 · Notify1 | 远端生成，受控流到本地指定位置 |
| [Submodule](../../src/Commands/Submodule.cs) | P4 · 多仓库 | [AddSubmodule](../../src/ViewModels/AddSubmodule.cs#L62)、[ChangeSubmoduleUrl](../../src/ViewModels/ChangeSubmoduleUrl.cs#L48) | — | 校验各自路径、上游和共享锁 |
| [QuerySubmoduleRevision](../../src/Commands/QuerySubmoduleRevision.cs) | P4 · 多仓库 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L719)、[DiffContext](../../src/ViewModels/DiffContext.cs#L319) | — | 校验各自路径、上游和共享锁 |
| [QuerySubmodules](../../src/Commands/QuerySubmodules.cs) | P4 · 多仓库 | [Repository](../../src/ViewModels/Repository.cs#L1426) | — | 校验各自路径、上游和共享锁 |
| [QueryUpdatableSubmodules](../../src/Commands/QueryUpdatableSubmodules.cs) | P4 · 多仓库 | [Clone](../../src/ViewModels/Clone.cs#L167)、[Repository](../../src/ViewModels/Repository.cs#L1661) | — | 校验各自路径、上游和共享锁 |
| [Worktree](../../src/Commands/Worktree.cs) | P4 · 多仓库 | [AddWorktree](../../src/ViewModels/AddWorktree.cs#L80)、[CheckoutAsWorktree](../../src/ViewModels/CheckoutAsWorktree.cs#L60) | — | 校验各自路径、上游和共享锁 |
| [Clone](../../src/Commands/Clone.cs) | P4 · 仓库创建 | [Clone](../../src/ViewModels/Clone.cs#L129) | — | 须有独立父目录授权，检查目标和凭据 |
| [Init](../../src/Commands/Init.cs) | P4 · 仓库创建 | [Init](../../src/ViewModels/Init.cs#L37) | — | 须有独立父目录授权，检查目标和凭据 |
| [LFS](../../src/Commands/LFS.cs) | P4 · 扩展组件 | [LFSFetch](../../src/ViewModels/LFSFetch.cs#L30)、[LFSLocks](../../src/ViewModels/LFSLocks.cs#L47) | — | 按服务器程序能力启用；网络和安装分别授权 |
| [IsLFSFiltered](../../src/Commands/IsLFSFiltered.cs) | P4 · 扩展组件 | [WorkingCopy.axaml](../../src/Views/WorkingCopy.axaml.cs#L578) | — | 按服务器程序能力启用；网络和安装分别授权 |
| [GitFlow](../../src/Commands/GitFlow.cs) | P4 · 扩展组件 | [GitFlowFinish](../../src/ViewModels/GitFlowFinish.cs#L53)、[GitFlowStart](../../src/ViewModels/GitFlowStart.cs#L91) | — | 按服务器程序能力启用；网络和安装分别授权 |
| [GC](../../src/Commands/GC.cs) | P4 · 维护 | [Cleanup](../../src/ViewModels/Cleanup.cs#L20) | — | 按服务器策略和独占条件执行保守回收 |
| [DiffTool](../../src/Commands/DiffTool.cs) | P4 · 桌面适配 | [CommitDetail](../../src/ViewModels/CommitDetail.cs#L216)、[Compare](../../src/ViewModels/Compare.cs#L156) | Proc1 · OS1 | 本机沙箱临时副本、明确回传及冲突校验 |
| [MergeTool](../../src/Commands/MergeTool.cs) | P4 · 桌面适配 | [WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L573) | OS1 | 本机沙箱临时副本、明确回传及冲突校验 |
| [GetFileChangeForAI](../../src/Commands/GetFileChangeForAI.cs) | P4 · AI 适配 | [ChatTools](../../src/AI/ChatTools.cs#L45) | — | 需另行授权，严格限制文件与发送目标 |
| [AddSafeDirectory](../../src/Commands/AddSafeDirectory.cs) | 本机 · 信任设置 | [TrustRepository](../../src/ViewModels/TrustRepository.cs#L47) | — | 本机逻辑保持，远端需管理员或用户在服务器显式处理 |

## 桌面入口复核

以下 122 个文件在 Views 或 ViewModels 中直接涉及 Commands、文件或进程。第一列跳到首个命中处，最后一列提供命中的方法示例。Cmd 包含命令类型的构造和方法调用，两者都计入时并不代表启动了两次进程。命中项可能是纯本地的主题、设置、重启等操作，需保留在桌面。

验收时逐个标记为“经仓库接口”“仅本地”或“已移除”。对未命中的文件仍需检查路径拼接、XAML 绑定、Native.OS 工具调用、扩展方法和菜单入口。

| 文件 | 层 | 直接调用 | 宿主方法示例 |
|---|---|---|---|
| [CommitDetail](../../src/ViewModels/CommitDetail.cs#L182) | ViewModels | Cmd54 · FS8 | GetRefsContainsThisCommitAsync、GetCommitAsync、OpenChangeInMergeTool |
| [Repository](../../src/ViewModels/Repository.cs#L523) | ViewModels | Cmd52 · FS10 | Close、IsLFSEnabled、InstallLFSAsync |
| [WorkingCopy](../../src/ViewModels/WorkingCopy.cs#L105) | ViewModels | Cmd31 · FS22 | StageChangesAsync、UnstageChangesAsync、SaveChangesToPatchAsync |
| [InProgressContexts](../../src/ViewModels/InProgressContexts.cs#L17) | ViewModels | Cmd31 · FS17 | ContinueAsync、SkipAsync、AbortAsync |
| [Compare](../../src/ViewModels/Compare.cs#L123) | ViewModels | Cmd37 · FS8 | OpenInExternalDiffTool、ResetToLeftAsync、ResetToRightAsync |
| [RevisionCompare](../../src/ViewModels/RevisionCompare.cs#L132) | ViewModels | Cmd29 · FS8 | OpenChangeWithExternalDiffTool、ResetToLeftAsync、ResetToRightAsync |
| [DiffContext](../../src/ViewModels/DiffContext.cs#L90) | ViewModels | Cmd18 · FS6 | OpenExternalMergeTool、LoadContent、CreateBinaryDiffAsync |
| [StashesPage](../../src/ViewModels/StashesPage.cs#L59) | ViewModels | Cmd20 · FS1 | SaveStashAsPatchAsync、OpenChangeWithExternalDiffTool、CheckoutFilesAsync |
| [WorkingCopy.axaml](../../src/Views/WorkingCopy.axaml.cs#L110) | Views | Cmd10 · FS10 | OnUnstagedKeyDown、OnStagedKeyDown、CreateContextMenuForUnstagedChanges |
| [CreateBranch](../../src/ViewModels/CreateBranch.cs#L146) | ViewModels | Cmd18 | Sure |
| [Launcher](../../src/ViewModels/Launcher.cs#L76) | ViewModels | Cmd8 · FS10 | TryOpenRepositoryFromPath、OpenRepositoryInTab、OpenSubRepository |
| [FileHistories](../../src/ViewModels/FileHistories.cs#L67) | ViewModels | Cmd17 | ResetToSelectedRevisionAsync、OpenWithDefaultEditorAsync、RefreshViewContent |
| [Histories](../../src/ViewModels/Histories.cs#L260) | ViewModels | Cmd12 · FS5 | UpdateBisectInfo、NavigateTo、GetCommitAsync |
| [RepositoryConfigure](../../src/ViewModels/RepositoryConfigure.cs#L170) | ViewModels | Cmd16 | SetIfChangedAsync、ApplyIssueTrackerChangesAsync |
| [SearchCommitContext](../../src/ViewModels/SearchCommitContext.cs#L120) | ViewModels | Cmd16 | StartSearch、UpdateSuggestions |
| [Checkout](../../src/ViewModels/Checkout.cs#L44) | ViewModels | Cmd14 | Sure |
| [CheckoutAndFastForward](../../src/ViewModels/CheckoutAndFastForward.cs#L49) | ViewModels | Cmd14 | Sure |
| [CheckoutDetached](../../src/ViewModels/CheckoutDetached.cs#L55) | ViewModels | Cmd14 | Sure |
| [StashChanges](../../src/ViewModels/StashChanges.cs#L70) | ViewModels | Cmd12 · FS2 | Sure、StashWithChangesAsync |
| [Pull](../../src/ViewModels/Pull.cs#L125) | ViewModels | Cmd11 | Sure |
| [TextDiffView.axaml](../../src/Views/TextDiffView.axaml.cs#L1013) | Views | Cmd6 · FS5 | CopyAsPatchAsync、OnStageChunk、OnUnstageChunk |
| [Clone](../../src/ViewModels/Clone.cs#L114) | ViewModels | Cmd8 · FS2 | ValidateParentFolder、Sure |
| [DeleteBranch](../../src/ViewModels/DeleteBranch.cs#L92) | ViewModels | Cmd10 | Sure、DeleteRemoteBranchAsync |
| [Merge](../../src/ViewModels/Merge.cs#L102) | ViewModels | Cmd8 · FS2 | Sure、AutoSelectMergeMode、Test |
| [RepositoryNode](../../src/ViewModels/RepositoryNode.cs#L64) | ViewModels | Cmd2 · FS8 | Open、OpenInFileManager、OpenTerminal |
| [ScanRepositories](../../src/ViewModels/ScanRepositories.cs#L77) | ViewModels | Cmd4 · FS6 | Sure、GetUnmanagedRepositoriesAsync |
| [BranchTree.axaml](../../src/Views/BranchTree.axaml.cs#L259) | Views | Cmd10 | OnAttachedToVisualTree、CreateContextMenuForLocalBranch、CreateContextMenuForRemoteBranch |
| [Preferences.axaml](../../src/Views/Preferences.axaml.cs#L140) | Views | Cmd10 | OnPropertyChanged、OnClosing、SetIfChangedAsync |
| [CreateTag](../../src/ViewModels/CreateTag.cs#L60) | ViewModels | Cmd9 | Sure |
| [EditRemote](../../src/ViewModels/EditRemote.cs#L104) | ViewModels | Cmd8 · FS1 | ValidateSSHKey、Sure |
| [DeleteMultipleBranches](../../src/ViewModels/DeleteMultipleBranches.cs#L38) | ViewModels | Cmd8 | Sure、DeleteRemoteBranchAsync |
| [DirHistories](../../src/ViewModels/DirHistories.cs#L63) | ViewModels | Cmd8 | GetCommitFullMessage |
| [ExecuteCustomAction](../../src/ViewModels/ExecuteCustomAction.cs#L263) | ViewModels | Proc8 | Run、RunAsync |
| [SSHKeyGenerator](../../src/ViewModels/SSHKeyGenerator.cs#L108) | ViewModels | FS4 · Proc4 | Run |
| [AddRemote](../../src/ViewModels/AddRemote.cs#L89) | ViewModels | Cmd6 · FS1 | ValidateSSHKey、Sure |
| [Apply](../../src/ViewModels/Apply.cs#L85) | ViewModels | Cmd4 · FS3 | ValidatePatchFile、Sure |
| [ImageSource](../../src/ViewModels/ImageSource.cs#L43) | ViewModels | Cmd4 · FS3 | FromFileAsync、FromRevisionAsync、FromLFSObjectAsync |
| [MergeConflictEditor](../../src/ViewModels/MergeConflictEditor.cs#L99) | ViewModels | Cmd2 · FS5 | SaveAndStageAsync |
| [SSHKeyHelper](../../src/ViewModels/SSHKeyHelper.cs#L33) | ViewModels | FS7 | DeleteSelected |
| [Blame](../../src/ViewModels/Blame.cs#L79) | ViewModels | Cmd6 | GetCommitMessage、SetBlameData |
| [Fetch](../../src/ViewModels/Fetch.cs#L89) | ViewModels | Cmd6 | Sure |
| [InitGitFlow](../../src/ViewModels/InitGitFlow.cs#L118) | ViewModels | Cmd6 | Sure |
| [LFSLocks](../../src/ViewModels/LFSLocks.cs#L46) | ViewModels | Cmd6 | UnlockAllMyLocksAsync |
| [OpenLocalRepository](../../src/ViewModels/OpenLocalRepository.cs#L48) | ViewModels | Cmd4 · FS2 | ValidateRepoPath、Sure |
| [Push](../../src/ViewModels/Push.cs#L181) | ViewModels | Cmd6 | Sure、PostLocalBranchChanged、PostSelectedRemoteChanged |
| [Rebase](../../src/ViewModels/Rebase.cs#L79) | ViewModels | Cmd6 | Sure、Test |
| [SetPushURL](../../src/ViewModels/SetPushURL.cs#L50) | ViewModels | Cmd6 | Sure |
| [TrustRepository](../../src/ViewModels/TrustRepository.cs#L47) | ViewModels | Cmd6 | Sure |
| [Welcome](../../src/ViewModels/Welcome.cs#L136) | ViewModels | Cmd6 | GetRepositoryRootAsync |
| [CommitMessageEditor.axaml](../../src/Views/CommitMessageEditor.axaml.cs#L24) | Views | Cmd2 · FS4 | AsStandalone |
| [AddToIgnore](../../src/ViewModels/AddToIgnore.cs#L48) | ViewModels | FS5 | Sure |
| [AddWorktree](../../src/ViewModels/AddWorktree.cs#L39) | ViewModels | Cmd2 · FS3 | ValidateWorktreePath、Sure |
| [CheckoutAsWorktree](../../src/ViewModels/CheckoutAsWorktree.cs#L37) | ViewModels | Cmd2 · FS3 | ValidateWorktreePath、Sure |
| [CheckoutRemoteBranchAsWorktree](../../src/ViewModels/CheckoutRemoteBranchAsWorktree.cs#L53) | ViewModels | Cmd2 · FS3 | ValidateWorktreePath、Sure |
| [CherryPick](../../src/ViewModels/CherryPick.cs#L79) | ViewModels | Cmd4 · FS1 | Sure |
| [Conflict](../../src/ViewModels/Conflict.cs#L46) | ViewModels | Cmd4 · FS1 | 构造器或属性等 |
| [InteractiveRebase](../../src/ViewModels/InteractiveRebase.cs#L177) | ViewModels | Cmd4 · FS1 | Start |
| [Preferences](../../src/ViewModels/Preferences.cs#L491) | ViewModels | FS5 | IsGitConfigured、Save、Load |
| [SubmoduleRevisionCompare](../../src/ViewModels/SubmoduleRevisionCompare.cs#L99) | ViewModels | Cmd5 | OpenInExternalDiffTool、SaveChangesAsPatchAsync、Refresh |
| [Welcome.axaml](../../src/Views/Welcome.axaml.cs#L216) | Views | FS5 | OnTreeNodeContextRequested、DropOnTreeView、DropOnTreeNode |
| [ApplyStash](../../src/ViewModels/ApplyStash.cs#L39) | ViewModels | Cmd4 | Sure |
| [AssumeUnchangedManager](../../src/ViewModels/AssumeUnchangedManager.cs#L18) | ViewModels | Cmd4 | RemoveAsync |
| [BlameCommandPalette](../../src/ViewModels/BlameCommandPalette.cs#L45) | ViewModels | Cmd4 | 构造器或属性等 |
| [DeleteMultipleTags](../../src/ViewModels/DeleteMultipleTags.cs#L35) | ViewModels | Cmd4 | Sure |
| [DeleteTag](../../src/ViewModels/DeleteTag.cs#L33) | ViewModels | Cmd4 | Sure |
| [FetchInto](../../src/ViewModels/FetchInto.cs#L40) | ViewModels | Cmd4 | Sure |
| [PushTag](../../src/ViewModels/PushTag.cs#L51) | ViewModels | Cmd4 | Sure |
| [Statistics](../../src/ViewModels/Statistics.cs#L79) | ViewModels | Cmd4 | LoadBranches、LoadStatistics |
| [Worktree](../../src/ViewModels/Worktree.cs#L44) | ViewModels | FS4 | Build、IsAttachedTo、IsCurrentWorktree |
| [CommitMessageToolBox.axaml](../../src/Views/CommitMessageToolBox.axaml.cs#L503) | Views | Cmd2 · FS2 | OnOpenCommitMessagePicker |
| [RevisionFileTreeView.axaml](../../src/Views/RevisionFileTreeView.axaml.cs#L495) | Views | FS4 | CreateRevisionFileContextMenuByFolder、CreateRevisionFileContextMenu |
| [Compare.axaml](../../src/Views/Compare.axaml.cs#L85) | Views | FS3 | OnChangeContextRequested |
| [RevisionCompare.axaml](../../src/Views/RevisionCompare.axaml.cs#L83) | Views | FS3 | OnChangeContextRequested |
| [SubmoduleRevisionCompare.axaml](../../src/Views/SubmoduleRevisionCompare.axaml.cs#L84) | Views | FS3 | OnChangeContextRequested |
| [AddSubmodule](../../src/ViewModels/AddSubmodule.cs#L62) | ViewModels | Cmd2 | Sure |
| [Archive](../../src/ViewModels/Archive.cs#L55) | ViewModels | Cmd2 | Sure |
| [ChangeSubmoduleUrl](../../src/ViewModels/ChangeSubmoduleUrl.cs#L48) | ViewModels | Cmd2 | Sure |
| [CheckoutBranchFromStash](../../src/ViewModels/CheckoutBranchFromStash.cs#L55) | ViewModels | Cmd2 | Sure |
| [Cleanup](../../src/ViewModels/Cleanup.cs#L20) | ViewModels | Cmd2 | Sure |
| [ClearStashes](../../src/ViewModels/ClearStashes.cs#L20) | ViewModels | Cmd2 | Sure |
| [DeinitSubmodule](../../src/ViewModels/DeinitSubmodule.cs#L34) | ViewModels | Cmd2 | Sure |
| [DeleteRemote](../../src/ViewModels/DeleteRemote.cs#L27) | ViewModels | Cmd2 | Sure |
| [DeleteSubmodule](../../src/ViewModels/DeleteSubmodule.cs#L27) | ViewModels | Cmd2 | Sure |
| [Discard](../../src/ViewModels/Discard.cs#L82) | ViewModels | Cmd2 | Sure |
| [DropStash](../../src/ViewModels/DropStash.cs#L23) | ViewModels | Cmd2 | Sure |
| [EditBranchDescription](../../src/ViewModels/EditBranchDescription.cs#L44) | ViewModels | Cmd2 | Sure |
| [FileHistoryCommandPalette](../../src/ViewModels/FileHistoryCommandPalette.cs#L45) | ViewModels | Cmd2 | 构造器或属性等 |
| [GitFlowFinish](../../src/ViewModels/GitFlowFinish.cs#L53) | ViewModels | Cmd2 | Sure |
| [GitFlowStart](../../src/ViewModels/GitFlowStart.cs#L91) | ViewModels | Cmd2 | Sure |
| [Init](../../src/ViewModels/Init.cs#L37) | ViewModels | Cmd2 | Sure |
| [LFSFetch](../../src/ViewModels/LFSFetch.cs#L30) | ViewModels | Cmd2 | Sure |
| [LFSPrune](../../src/ViewModels/LFSPrune.cs#L20) | ViewModels | Cmd2 | Sure |
| [LFSPull](../../src/ViewModels/LFSPull.cs#L30) | ViewModels | Cmd2 | Sure |
| [LFSPush](../../src/ViewModels/LFSPush.cs#L30) | ViewModels | Cmd2 | Sure |
| [LFSTrackCustomPattern](../../src/ViewModels/LFSTrackCustomPattern.cs#L34) | ViewModels | Cmd2 | Sure |
| [MergeMultiple](../../src/ViewModels/MergeMultiple.cs#L50) | ViewModels | Cmd2 | Sure |
| [MoveSubmodule](../../src/ViewModels/MoveSubmodule.cs#L41) | ViewModels | Cmd2 | Sure |
| [OpenFileCommandPalette](../../src/ViewModels/OpenFileCommandPalette.cs#L45) | ViewModels | Cmd2 | 构造器或属性等 |
| [PruneRemote](../../src/ViewModels/PruneRemote.cs#L26) | ViewModels | Cmd2 | Sure |
| [PruneWorktrees](../../src/ViewModels/PruneWorktrees.cs#L20) | ViewModels | Cmd2 | Sure |
| [PushRevision](../../src/ViewModels/PushRevision.cs#L46) | ViewModels | Cmd2 | Sure |
| [RemoveWorktree](../../src/ViewModels/RemoveWorktree.cs#L32) | ViewModels | Cmd2 | Sure |
| [RenameBranch](../../src/ViewModels/RenameBranch.cs#L60) | ViewModels | Cmd2 | Sure |
| [Reset](../../src/ViewModels/Reset.cs#L39) | ViewModels | Cmd2 | Sure |
| [ResetWithoutCheckout](../../src/ViewModels/ResetWithoutCheckout.cs#L41) | ViewModels | Cmd2 | Sure |
| [Revert](../../src/ViewModels/Revert.cs#L34) | ViewModels | Cmd2 | Sure |
| [SetSubmoduleBranch](../../src/ViewModels/SetSubmoduleBranch.cs#L37) | ViewModels | Cmd2 | Sure |
| [SetUpstream](../../src/ViewModels/SetUpstream.cs#L72) | ViewModels | Cmd2 | Sure |
| [UpdateSubmodules](../../src/ViewModels/UpdateSubmodules.cs#L96) | ViewModels | Cmd2 | Sure |
| [CommitDetail.axaml](../../src/Views/CommitDetail.axaml.cs#L89) | Views | FS2 | CreateChangeContextMenu |
| [Histories.axaml](../../src/Views/Histories.axaml.cs#L1984) | Views | Cmd2 | InteractiveRebaseWithPrefillActionAsync |
| [OpenLocalRepository.axaml](../../src/Views/OpenLocalRepository.axaml.cs#L29) | Views | FS2 | OnSelectRepositoryFolder |
| [StashesPage.axaml](../../src/Views/StashesPage.axaml.cs#L175) | Views | FS2 | OnChangeContextRequested |
| [BinaryFileViewer](../../src/ViewModels/BinaryFileViewer.cs#L38) | ViewModels | Cmd1 | LoadAsync |
| [AddRemote.axaml](../../src/Views/AddRemote.axaml.cs#L25) | Views | FS1 | SelectSSHKey |
| [Avatar](../../src/Views/Avatar.cs#L245) | Views | FS1 | OnContextRequested |
| [Clone.axaml](../../src/Views/Clone.axaml.cs#L78) | Views | FS1 | SelectSSHKey |
| [CommitChanges.axaml](../../src/Views/CommitChanges.axaml.cs#L82) | Views | FS1 | CreateChangeContextMenuByFolder |
| [ConfirmRestart.axaml](../../src/Views/ConfirmRestart.axaml.cs#L18) | Views | Proc1 | Restart |
| [EditRemote.axaml](../../src/Views/EditRemote.axaml.cs#L25) | Views | FS1 | SelectSSHKey |
| [LauncherTabBar.axaml](../../src/Views/LauncherTabBar.axaml.cs#L332) | Views | FS1 | OnTabContextRequested |
| [RepositoryToolbar.axaml](../../src/Views/RepositoryToolbar.axaml.cs#L26) | Views | FS1 | OpenWithExternalTools |
