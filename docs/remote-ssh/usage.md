# Remote SSH 使用说明

本分支提供一个独立的 SSH 标签页。开发和构建仍在服务器的原仓库进行。桌面端不克隆仓库，也不挂载远程目录。其余文档描述长期设计，当前功能以本页为准。

## 连接

1. 在桌面终端用 `ssh dev-box` 登录，核验服务器指纹，确保密钥或本机代理支持非交互认证。用户、端口、密钥文件、跳板机按需写入本机 `~/.ssh/config`。只使用本人信任的 SSH 配置。
2. 确认 Linux 主机具有 glibc 2.31 或更高版本、Git 2.25.1 或更高版本、sh、uname、sha256sum、mktemp 和可执行的主目录。服务端在 Ubuntu 20.04 的系统 Git 上测试。登录脚本不得向非交互标准输出写入欢迎语。
3. 在 SourceGit 新建标签页，点左上角 **SSH**。填写别名或 `user@host` 和远端 Git 工作树的真实绝对根路径。示例为 `dev-box` 和 `/home/me/project`。只连接可信主机、可信仓库。即使查看状态，Git 也可能执行仓库指定的过滤器。
4. 使用本分支工作流的包时，首次勾选允许安装。客户端匹配 x86_64 或 aarch64，在 SSH 通道中传输内嵌程序到 `~/.sourcegit-server/bin/<sha256>/sourcegit-server`，核对摘要再启动。已经有匹配程序时可以取消勾选。校验使用本地二进制摘要，信任基础是客户端安装包和已核验的主机密钥。服务端使用登录用户权限，不监听端口，不注册系统服务，不需要 SFTP 或单独安装 .NET。
5. 默认以只读模式打开。要修改仓库，连接前启用写入。需要 fetch、pull、push 时另外启用网络操作，使用远端已有凭据。默认关闭本机代理转发，Git 上游要求交互认证时请在服务器上完成配置。

## 升级与排查

从 `v2026.25-ssh.1` 升级时，退出旧版并打开新客户端，勾选 **允许按需安装或更新服务端** 后重连。新旧服务端按摘要存放在不同目录，旧版不会自动删除。更新服务端无需开启仓库写入或推拉权限。

如果旧版在 Ubuntu 20.04 上连接后立即提示 `A task was canceled.`，可能是旧服务端依赖更高版本的 glibc。请升级至 `v2026.25-ssh.2` 或更新版本，无需替换系统 glibc。新版会显示服务端启动时的错误信息。可在远端执行 `getconf GNU_LIBC_VERSION` 和 `git --version` 核对环境。

## 操作

- 在 **提交历史** 点击单次提交查看相对首个父提交的差异。用 Ctrl 或 ⌘ 点两个提交可比较两个快照，支持跨分支及交换方向。中间提交保留到终点的变更也会出现。也可以右键一个提交设置对比起点，然后在另一条提交上右键选择对比。搜索按提交消息过滤，每页最多 200 条。
- **工作区** 对暂存区和未暂存内容分别列出。点文件查看补丁，普通修改支持整文件或单个区块暂存和反暂存。支持提交、amend、查看工作区文件的 blame。文件事件触发刷新，F5 可手动校准。
- 底部 Git 操作栏支持创建和切换本地分支、创建标签、合并、变基、拣选、还原、储藏、恢复储藏。操作前检查主机、仓库和预览。stash 默认保留未跟踪文件。pull 只快进，push 和 pull 使用当前分支同名的远端分支，无强推。冲突请在服务器编辑器处理后暂存，按 Git 当前状态继续、跳过或中止。
- 写操作带确认票据，有效期两分钟。执行前再次核对状态，多个 SourceGit 会话按 Git 公共目录互斥。外部 Git 或编辑器没有使用这把锁，请避免同时修改。断线时在原标签页重新连接同一仓库，核对操作编号和实际状态。未证实结果时不会自动重试。关闭标签页后不保存连接信息和未提交的草稿。
- 不支持裸仓库、交互式认证与编辑器、完整冲突编辑、逐行暂存、子模块管理、LFS 管理及本地外部工具。此版本只显示 UTF-8 文本，单个 RPC 帧上限 4 MiB。二进制只有 Git 的摘要，超限查询需缩小范围。

## 构建和测试

在仓库根目录运行下列命令。用 Linux x64 为例，ARM64 在对应架构上将 `linux-x64` 换为 `linux-arm64`。Native AOT 会链接构建环境的 glibc。要兼容 Ubuntu 20.04，请按 `.github/workflows/remote-ssh.yml` 在 Ubuntu 20.04 容器内发布并测试服务端。桌面构建会自动嵌入存在于 `servers` 下的对应文件。没有内嵌程序的开发构建仅支持用户手动预装的 `~/.sourcegit-server/sourcegit-server`。

```sh
dotnet publish SourceGit.Server/SourceGit.Server.csproj -c Release -r linux-x64 -p:PublishAot=true -o out
mkdir -p servers/linux-x64
cp out/SourceGit.Server servers/linux-x64/sourcegit-server
dotnet build SourceGit.slnx
python3 tests/RemoteSSH/test_server.py "$PWD/out/SourceGit.Server"
dotnet restore tests/RemoteSSH/Smoke.csproj
python3 tests/RemoteSSH/ssh_smoke.py "$PWD/out/SourceGit.Server"
```

还可执行桌面测试，在隔离 SSH 环境下渲染 Avalonia 窗口，模拟 Ctrl 选择提交并检查暂存区块。最后一个参数指定已存在的截图目录。

```sh
dotnet build tests/RemoteSSH.Desktop/Smoke.Desktop.csproj
mkdir -p out/screens
python3 tests/RemoteSSH/ssh_smoke.py "$PWD/out/SourceGit.Server" "$PWD/out/screens"
```

上述 SSH 测试需要 Linux 上的 OpenSSH 客户端和 sshd，以普通用户运行。它只绑定回环地址，在临时目录里生成单次测试用的主机和客户密钥、已知主机和独立仓库。
