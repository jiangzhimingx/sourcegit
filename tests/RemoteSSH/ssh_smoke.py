"""Isolated loopback sshd. Run as a normal user with an absolute Native AOT server path."""
import getpass
import hashlib
import os
import platform
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time

with tempfile.TemporaryDirectory() as folder:
    base = Path(folder)
    rid = {"aarch64": "linux-arm64", "x86_64": "linux-x64"}[platform.machine()]
    server = base / "servers" / rid / "sourcegit-server"
    server.parent.mkdir(parents=True)
    shutil.copyfile(sys.argv[1], server)
    incompatible = base / "incompatible" / rid / "sourcegit-server"
    incompatible.parent.mkdir(parents=True)
    incompatible.write_text("#!/bin/sh\necho 'GLIBC_2.34 not found' >&2\nexit 1\n")
    for binary in (server, incompatible):
        digest = hashlib.sha256(binary.read_bytes()).hexdigest()
        (binary.parent / "SHA256SUMS").write_text(f"{digest}  sourcegit-server\n")
    repo = base / "remote repo 测试 '$"
    repo.mkdir()
    for name in ("host", "client"):
        subprocess.check_call(["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", base / name])

    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]

    (base / "known_hosts").write_text(f"[127.0.0.1]:{port} " + (base / "host.pub").read_text())
    (base / "sshd_config").write_text(f"""ListenAddress 127.0.0.1
Port {port}
HostKey {base}/host
AuthorizedKeysFile {base}/client.pub
StrictModes no
PidFile {base}/sshd.pid
PasswordAuthentication no
KbdInteractiveAuthentication no
AuthenticationMethods publickey
DisableForwarding yes
PermitTTY no
AllowUsers {getpass.getuser()}
ForceCommand export HOME={base}; exec /bin/sh -c "$SSH_ORIGINAL_COMMAND"
""")
    (base / "ssh_config").write_text(f"""Host test-sourcegit
  HostName 127.0.0.1
  Port {port}
  IdentityFile {base}/client
  IdentitiesOnly yes
  UserKnownHostsFile {base}/known_hosts
""")
    wrapper = base / "ssh"
    wrapper.write_text(f'#!/bin/sh\nexec /usr/bin/ssh -F {base}/ssh_config "$@"\n')
    wrapper.chmod(0o700)
    env = dict(os.environ, PATH=folder + os.pathsep + os.environ["PATH"])

    def git(*args):
        subprocess.check_call(["git", *args], cwd=repo)

    git("init", "-q")
    git("symbolic-ref", "HEAD", "refs/heads/main")
    git("config", "user.name", "Test")
    git("config", "user.email", "test@example.invalid")
    if len(sys.argv) > 2:
        source = base / "source"
        git("init", "-q", str(source))
        (source / "library").write_text("v1\n")
        git("-C", str(source), "add", ".")
        git("-C", str(source), "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "module v1")
        git("-c", "protocol.file.allow=always", "submodule", "add", "-q", "--name", "library", str(source), "deps/module 中文")
    for text in ("old", "middle", "new"):
        (repo / "file").write_text(text + "\n")
        git("add", ".")
        git("commit", "-qm", text)
    large = base / "large"
    large.mkdir()
    git("init", "-q", str(large))
    (large / "large.txt").write_text("路径/large-file\n" * 260000)
    git("-C", str(large), "add", ".")
    git("-C", str(large), "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "large")
    oid = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=large).decode().strip()
    (large / ".git/packed-refs").write_text("".join(
        f"{oid} refs/tags/test-{i:05d}-" + "tagsegment-" * 16 + "\n" for i in range(18000)))
    process = subprocess.Popen(["/usr/sbin/sshd", "-D", "-e", "-f", base / "sshd_config"])
    try:
        time.sleep(0.3)
        subprocess.check_call(["ssh", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                               "test-sourcegit", "uname -sm"], env=env)
        if "SOURCEGIT_TEST_CLIENT" in env:
            subprocess.check_call([env["SOURCEGIT_TEST_CLIENT"], repo, "test-sourcegit"], env=env)
        else:
            subprocess.check_call(["dotnet", "run", "--project", "tests/RemoteSSH/Smoke.csproj", "--no-restore",
                                   "--", repo, "test-sourcegit", base / "servers"], env=env)
        if len(sys.argv) > 2:
            git("branch", "feature")
            git("tag", "-a", "first", "-m", "first", "HEAD~2")
            git("stash", "push", "-q", "-m", "sample")
            git("stash", "apply", "-q")
            git("init", "-q", "nested")
            (repo / "deps/module 中文/library").write_text("v2\n")
            git("-C", "deps/module 中文", "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-qam", "module v2")
            git("worktree", "add", "-q", str(base / "linked 测试"), "feature")
            git("worktree", "lock", str(base / "linked 测试"))
            home = dict(env, HOME=folder, XDG_CONFIG_HOME=folder, XDG_CACHE_HOME=folder)
            subprocess.check_call(["dotnet", "tests/RemoteSSH.Desktop/bin/Debug/net10.0/Smoke.Desktop.dll",
                                   "test-sourcegit", repo, *sys.argv[2:]], env=home)
        subprocess.check_call(["python3", "tests/RemoteSSH/test_server.py", "ssh", "-T", "-o", "BatchMode=yes",
                               "-o", "StrictHostKeyChecking=yes", "test-sourcegit", sys.argv[1], "--stdio"], env=env)
    finally:
        process.terminate()
        process.wait(timeout=5)
