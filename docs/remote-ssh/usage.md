# Remote SSH 使用说明

先连接 SSH 服务器，再选仓库。每个仓库标签都使用与本地相同的仓库界面。开发和构建仍在服务器的原仓库进行。桌面端不克隆仓库，也不挂载远程目录。其余文档描述长期设计，当前功能以本页为准。

## 连接

1. 在本机终端使用同一个 SSH 别名或 `user@host` 登录一次，核验主机指纹。可以在 `~/.ssh/config` 配置用户、端口、密钥和跳板机。只使用可信的本机配置。
2. 新建标签页，点击 **SSH**，填写 SSH 主机，例如 `dev-box` 或 `user@host`。此时无需填写仓库路径。端口留空时使用 SSH 配置。SSH 密码留空时使用密钥或本机代理。输入登录密码时使用 OpenSSH 的 password 认证，不支持验证码和多轮键盘交互。
3. 点击 **检测环境**。远端已有匹配的服务端时可以直接连接，否则在本机下载与客户端同一构建的服务端。勾选允许安装，点击 **选择本地服务端**，选中下载的二进制文件后再连接。也可以直接点击 **连接**，缺少匹配版本时会提示选择文件。
4. **记住连接** 会在登录成功后保存主机和端口。下次可从列表中选择，同一主机和端口的旧记录合并显示。勾选 **在系统钥匙串中记住密码** 后，密码只保存到 macOS 钥匙串、Linux Secret Service（需要 `secret-tool`）或 Windows 凭据管理器。没有可用的系统钥匙串时仍可手动输入密码。选择记录后可以单独忘记密码，也可以忘记整条连接。SSH 别名指向的用户、主机或端口变更时，需要核实并重新输入密码。
5. 登录后从服务器主目录开始浏览。双击目录进入，点击上箭头返回上级，目录右侧的 **Git** 表示检测到了 `.git`。选中仓库目录后点击 **打开仓库**。也可以粘贴工作树的绝对路径（如 `/home/me/project`），直接打开或按回车浏览。路径错误时可在当前连接中重试。
6. 每个新标签默认只读。要修改仓库，请在打开前启用写入。fetch、pull、push 还需另行启用网络操作，使用服务器端已有凭据。默认关闭本机代理转发。只连接可信主机和仓库，查看状态时 Git 也可能执行仓库配置的过滤器。

## 在多个标签页中工作

- 在远程仓库工具栏点击带加号的文件夹，在新标签中浏览同一服务器上当前仓库的上级目录。
- 也可点击 **+ → SSH**，在 **已连接的服务器** 里选一台服务器，直接浏览它的主目录。下方保存的连接可用于重新登录。
- 同一窗口内复用连接的标签共用 SSH 进程。各标签分别选择仓库、写入和网络权限。断开或关闭一个标签时其他仓库仍可使用，最后一个使用该连接的标签关闭时才结束 SSH 进程。SSH 连接意外中断会影响所有共用它的标签。

## 复制诊断日志

遇到错误后，在重试或关闭标签前点击 **复制诊断日志**。连接页和目录页的右上角、错误消息旁都有按钮。打开仓库后也可点击左上工具栏的日志图标。将剪贴板内容粘贴给排查人员即可。如果问题和某个操作有关，可补充当时点击了哪个按钮。

日志按连接在内存中保留最近 200 条事件，包含 UTC 时间、客户端与协议版本、检测到的远端架构、glibc 和 Git 版本、服务端校验值前缀、临时仓库编号和权限、各步骤耗时、响应大小、分块数量、错误码和错误类别。它不记录主机地址、用户名、密码、密钥、路径、原始命令、文件内容或原始错误输出。共用连接的标签共享这份日志。程序不会自动上传日志。

## 服务端选择与升级

桌面安装包只包含匹配服务端的 SHA-256 校验信息。多仓库和大响应分块传输使用第 3 版协议。首次升级时请从同一次构建取得新的服务端文件。按**远端服务器**的架构选择文件，Mac 的 CPU 型号不影响选择。

| 远端平台 | 最低 glibc | 独立文件 |
| --- | --- | --- |
| Linux x86_64（amd64） | 2.31 | `sourcegit-server.linux-x64.glibc2.31` |
| Linux aarch64（arm64） | 2.31 | `sourcegit-server.linux-arm64.glibc2.31` |

[下载页面](https://github.com/jiangzhimingx/sourcegit/releases)提供已发布版本。使用 Actions 构建时，从同一次工作流的 `linux-x64` 或 `linux-arm64` 产物解压出表中的文件。客户端在本机核验文件，经 SSH 上传到 `~/.sourcegit-server/bin/<sha256>/sourcegit-server`，在远端再次核验后启动。远端无需访问 GitHub，无需 SFTP 或 .NET。升级客户端后，如果检测到匹配文件，会继续使用它。其他版本的文件会保留。更新服务端无需开启仓库写入或推拉权限。

远端需要 Git 2.25.1 或更新版本、sh、uname、getconf、sha256sum、mktemp 和可执行的主目录。登录脚本不得向非交互标准输出写入欢迎语。暂不提供 musl 或较旧 glibc 的构建。服务端以登录用户的身份运行，不监听端口，不注册系统服务。

如果旧版在 Ubuntu 20.04 上连接后立即提示 `A task was canceled.`，可能是旧服务端依赖更高版本的 glibc。请升级至 `v2026.25-ssh.2` 或更新版本，无需替换系统 glibc。新版会显示服务端启动时的错误信息。可在远端执行 `getconf GNU_LIBC_VERSION` 和 `git --version` 核对环境。

## 操作

左侧使用和本地相同的页面切换按钮。按 Ctrl+1、Ctrl+2、Ctrl+3 可切换历史、工作区、储藏，macOS 使用 ⌘。工具栏左上角显示 SSH 和读写权限。悬停可核对主机与路径，旁边提供刷新与断开连接。

- 在 **提交历史** 点击单次提交查看相对首个父提交的差异。用 Ctrl 或 ⌘ 点两个提交可比较两个快照，支持跨分支及交换方向。中间提交保留到终点的变更也会出现。也可以右键一个提交设置对比起点，然后在另一条提交上右键选择对比。按 Ctrl+Shift+F 或 ⌘+Shift+F 搜索提交号、作者、消息、路径或内容。历史每页最多 200 条，搜索显示前 200 条结果。切换到 **文件** 标签可浏览该版本的目录和 UTF-8 文本。
- **工作区** 分开显示未暂存和已暂存文件。双击文件，或多选后使用列表上方的按钮暂存、取消暂存。单次最多 512 个文件。普通文本修改可以悬停在差异区块上，对整个 Git 区块操作。开启忽略空白后不能暂存区块。右键文件可查看 blame。支持提交和 amend。文件事件触发刷新，F5 可手动刷新。
- 通过顶部工具栏新建分支、储藏和推拉。使用侧栏创建标签，右键分支或标签合并、变基，双击本地分支切换。右键提交可拣选或还原，右键储藏可应用或弹出。操作前检查主机、仓库和预览。stash 默认保留未跟踪文件。pull 只快进，push 和 pull 使用当前分支同名的远端分支，无强推。冲突请在服务器编辑器处理后暂存，按 Git 当前状态继续、跳过或中止。
- 写操作带确认票据，有效期两分钟。执行前再次核对状态，多个 SourceGit 会话按 Git 公共目录互斥。外部 Git 或编辑器没有使用这把锁，请避免同时修改。断线时在原标签页重新连接同一仓库，核对操作编号和实际状态。未证实结果时不会自动重试。关闭标签页后会丢弃未提交的草稿。
- 依赖本机文件系统或尚无服务端接口的操作会禁用或隐藏。暂不支持裸仓库、上游 Git 的交互式认证与编辑器、完整冲突编辑、逐行暂存、丢弃修改、子模块和工作树管理、LFS 管理及本地外部工具。此版本只显示 UTF-8 文本，二进制只有 Git 的摘要。单条 Git 命令的标准输出上限为 8 MiB。单个请求和传输帧上限为 4 MiB，较大响应会自动分块，序列化后每个响应最多 64 MiB。

## 构建和测试

在仓库根目录运行下列命令。用 Linux x64 为例，ARM64 在对应架构上将 `linux-x64` 换为 `linux-arm64`。Native AOT 会链接构建环境的 glibc。要兼容 Ubuntu 20.04，请按 `.github/workflows/remote-ssh.yml` 在 Ubuntu 20.04 容器内发布并测试服务端。桌面端仅嵌入 `servers/<runtime>/SHA256SUMS`。没有校验信息的开发构建仅支持用户手动预装的 `~/.sourcegit-server/sourcegit-server`。

```sh
dotnet publish SourceGit.Server/SourceGit.Server.csproj -c Release -r linux-x64 -p:PublishAot=true -o out
mkdir -p servers/linux-x64
cp out/SourceGit.Server servers/linux-x64/sourcegit-server.linux-x64.glibc2.31
(cd servers/linux-x64 && sha256sum sourcegit-server.linux-x64.glibc2.31 > SHA256SUMS)
dotnet build SourceGit.slnx
python3 tests/RemoteSSH/test_server.py "$PWD/out/SourceGit.Server"
dotnet restore tests/RemoteSSH/Smoke.csproj
python3 tests/RemoteSSH/ssh_smoke.py "$PWD/out/SourceGit.Server"
```

还可执行桌面测试，在隔离 SSH 环境下渲染 Avalonia 窗口，检查目录浏览、多个标签复用连接、复制诊断日志、Ctrl 选择提交和暂存区块。最后一个参数指定已存在的截图目录。

```sh
dotnet build tests/RemoteSSH.Desktop/Smoke.Desktop.csproj
mkdir -p out/screens
python3 tests/RemoteSSH/ssh_smoke.py "$PWD/out/SourceGit.Server" "$PWD/out/screens"
```

上述 SSH 测试需要 Linux 上的 OpenSSH 客户端和 sshd，以普通用户运行。它只绑定回环地址，在临时目录里生成单次测试用的主机和客户密钥、已知主机和独立仓库。

在安装 Docker 的 Linux 开发机上，构建上述桌面测试程序后，可运行 `bash tests/RemoteSSH.Desktop/password_smoke.sh "$PWD/out/SourceGit.Server"`。它会在无外部网络的临时容器中使用随机密码和独立系统钥匙串，验证手动安装、重启后复用、切换目标及忘记密码。
