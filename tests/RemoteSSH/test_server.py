"""Black-box integration tests. Pass the published server path or a dotnet command."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import uuid

SERVER = sys.argv[1:]
if not SERVER:
    SERVER = ["dotnet", "SourceGit.Server/bin/Debug/net10.0/SourceGit.Server.dll"]


class Session:
    def __init__(self, cmd, env):
        self.process = subprocess.Popen(cmd, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        self.seq = 0
        self.events = []

    def close(self):
        self.process.stdin.close()
        self.process.stdout.close()
        self.process.wait(timeout=10)

    def call(self, method, error=False, **params):
        self.seq += 1
        msg = json.dumps(dict(jsonrpc="2.0", id=str(self.seq), method=method, params=params),
                         ensure_ascii=False).encode()
        self.process.stdin.write(f"Content-Length: {len(msg)}\r\n\r\n".encode() + msg)
        self.process.stdin.flush()
        while True:
            header = self.process.stdout.readline()
            assert header.startswith(b"Content-Length: "), header
            assert self.process.stdout.readline() == b"\r\n"
            response = json.loads(self.process.stdout.read(int(header.split(b":")[1])))
            assert response["jsonrpc"] == "2.0"
            if "method" in response:
                self.events.append(response)
                continue
            assert response["id"] == str(self.seq)
            if error:
                assert "error" in response, response
                return response["error"]
            assert "result" in response, response
            return response["result"]


class RemoteTests(unittest.TestCase):
    def git(self, *args):
        return subprocess.check_output(["git", *args], env=self.env, cwd=self.root).decode().strip()

    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name) / "远程 repo ' $"
        self.root.mkdir()
        self.env = dict(os.environ, HOME=self.folder.name, GIT_CONFIG_NOSYSTEM="1",
                        GIT_CONFIG_GLOBAL=os.devnull, GIT_TERMINAL_PROMPT="0")
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.name", "Example")
        self.git("config", "user.email", "demo@example.invalid")
        self.file = self.root / "one"
        self.file.write_text("first\n")
        self.git("add", ".")
        self.git("commit", "-qm", "first")
        self.a = self.git("rev-parse", "HEAD")
        self.s = Session(SERVER, self.env)
        self.addCleanup(self.s.close)
        self.assertEqual(self.s.call("session.hello", version=1)["version"], 1)

    def open(self, write=False):
        info = self.s.call("repo.open", path=str(self.root), write=write)
        self.assertEqual(info["branch"], "main")
        self.repo = info["repoId"]
        return info

    def call(self, method, **args):
        return self.s.call(method, repoId=self.repo, **args)

    def test_history(self):
        (self.root/"middle").write_text("from C\n")
        self.git("add", ".")
        self.git("commit", "-qm", "middle")
        self.file.write_text("D\n")
        self.git("commit", "-qam", "中文")
        self.open()
        log = self.call("history.page")["commits"]
        self.assertEqual(len(log), 3)
        self.assertEqual(log[0]["subject"], "中文")
        oid = log[0]["oid"]
        files = self.call("history.compare", left=self.a, right=oid)["changes"]
        self.assertEqual({f["path"] for f in files}, {"middle", "one"})
        self.assertIn("+D", self.call("diff.open", left=self.a, right=oid, path="one")["text"])
        self.assertIn("-D", self.call("diff.open", left=oid, right=self.a, path="one")["text"])

    def test_safety(self):
        self.open()
        self.call("working.plan", action="commit", message="refuse", error=True)
        self.call("exec", error=True)
        self.s.call("repo.refresh", repoId="invalid", error=True)
        for name in ["../x", "/etc/passwd", ".git/config", "d/../../f", ".git"]:
            self.call("diff.open", path=name, error=True)
        self.call("history.compare", left="--stat", right=self.a, error=True)
        self.assertEqual(self.git("rev-parse", "HEAD"), self.a)

    def test_index(self):
        self.file.write_text("staged\n")
        self.git("add", ".")
        self.file.write_text("unstaged\n")
        name = "-路径\n带\t$符号"
        (self.root/name).write_text("new\n")
        index = (self.root/".git/index").read_bytes()
        self.open()
        files = self.call("repo.refresh")["changes"]
        self.assertEqual({f["path"] for f in files}, {"one", name})
        self.assertIn("+unstaged", self.call("diff.open", path="one")["text"])
        self.assertIn("+staged", self.call("diff.open", path="one", staged=True)["text"])
        self.assertIn("+new", self.call("diff.open", path=name)["text"])
        self.assertEqual(index, (self.root/".git/index").read_bytes())

    def plan(self, action, **args):
        return self.call("working.plan", operationId=str(uuid.uuid4()), action=action, **args)

    def apply(self, plan, **args):
        return self.call("working.apply", ticket=plan["ticket"], operationId=plan["operationId"], **args)

    def test_stale(self):
        self.open(True)
        self.file.write_text("before")
        plan = self.plan("stage", path="one")
        self.file.write_text("after")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.assertEqual(self.git("diff", "--cached"), "")

    def test_branches_and_stash(self):
        self.open(True)
        self.plan("push", target="origin", error=True)
        self.plan("branch", target="--help", error=True)
        self.apply(self.plan("branch", target="topic"))
        self.apply(self.plan("switch", target="topic"))
        self.assertEqual(self.call("repo.refresh")["branch"], "topic")
        self.file.write_text("dirty")
        self.apply(self.plan("stash"))
        self.assertEqual(self.file.read_text(), "first\n")
        self.apply(self.plan("stash-pop", target="stash@{0}"))
        self.assertEqual(self.file.read_text(), "dirty")

    def test_hunks(self):
        self.file.write_text("".join(f"{i}\n" for i in range(25)))
        self.git("commit", "-qam", "base")
        self.file.write_text(self.file.read_text().replace("0\n1\n", "first\n1\n").replace("24\n", "end\n"))
        self.open(True)
        self.apply(self.plan("stage", path="one", hunk=1))
        diff = self.git("diff", "--cached")
        self.assertIn("+end", diff)
        self.assertNotIn("+first", diff)
        self.apply(self.plan("unstage", path="one", hunk=0))
        self.assertEqual(self.git("diff", "--cached"), "")

    def test_write(self):
        name = ":(glob)*"
        (self.root/name).write_text("chosen\n")
        self.file.write_text("keep\n")
        self.open(True)
        self.apply(self.plan("stage", path=name))
        self.assertEqual(self.git("diff", "--cached", "--name-only"), name)
        self.apply(self.plan("unstage", path=name))
        self.assertEqual(self.git("diff", "--cached"), "")
        self.apply(self.plan("stage", path=name))
        plan = self.plan("commit", message="提交\n\n正文")
        self.apply(plan)
        result = self.call("operation.status", operationId=plan["operationId"])
        self.assertEqual(result["state"], "succeeded")
        self.apply(plan, error=True)
        self.assertEqual(self.git("log","-1","--format=%B"), "提交\n\n正文")
        self.assertEqual(self.git("rev-list", "--count", "HEAD"), "2")
        self.assertTrue(self.git("diff", "--", "one"))


if __name__ == "__main__":
    unittest.main(argv=[sys.argv[0]], verbosity=2)
