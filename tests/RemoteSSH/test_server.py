"""Black-box integration tests. Pass the published server path or a dotnet command."""
import base64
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
            size = int(header.split(b":")[1])
            assert 0 < size <= 4194304
            response = json.loads(self.process.stdout.read(size))
            if "chunk" in response:
                payload = bytearray()
                total = response["chunk"]["size"]
                assert 4194304 < total <= 64 * 1024 * 1024
                while True:
                    chunk = response["chunk"]
                    assert response["id"] == str(self.seq) and chunk["size"] == total
                    assert chunk["offset"] == len(payload)
                    data = base64.b64decode(chunk["data"], validate=True)
                    assert len(data) == min(1024 * 1024, total - len(payload))
                    payload.extend(data)
                    if len(payload) == total:
                        break
                    header = self.process.stdout.readline()
                    assert self.process.stdout.readline() == b"\r\n"
                    size = int(header.split(b":")[1])
                    assert 0 < size <= 4194304
                    response = json.loads(self.process.stdout.read(size))
                response = json.loads(payload)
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


from check_conflicts import ConflictTests
from check_index import IndexTests
from check_lfs import LfsTests
from check_media import MediaTests
from check_refs import RefTests
from check_sync import SyncTests
from check_tools import ToolTests


class RemoteTests(IndexTests, ConflictTests, RefTests, LfsTests, SyncTests, MediaTests, ToolTests, unittest.TestCase):
    def git(self, *args):
        return subprocess.check_output(["git", *args], env=self.env, cwd=self.root).decode().strip()

    def init_repo(self, branch, bare=None):
        # Ubuntu 20.04 has Git 2.25, which predates git init -b.
        if bare:
            self.git("init", "-q", "--bare", str(bare))
        else:
            self.git("init", "-q")
        self.git("-C", str(bare or self.root), "symbolic-ref", "HEAD", "refs/heads/" + branch)

    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name) / "远程 repo ' $"
        self.root.mkdir()
        self.env = dict(os.environ, HOME=self.folder.name, GIT_CONFIG_NOSYSTEM="1",
                        GIT_CONFIG_GLOBAL=os.devnull, GIT_TERMINAL_PROMPT="0")
        self.init_repo("main")
        self.git("config", "user.name", "Example")
        self.git("config", "user.email", "demo@example.invalid")
        self.file = self.root / "one"
        self.file.write_text("first\n")
        self.git("add", ".")
        self.git("commit", "-qm", "first")
        self.a = self.git("rev-parse", "HEAD")
        self.s = Session(SERVER, self.env)
        self.addCleanup(self.s.close)
        self.assertEqual(self.s.call("session.hello", version=5)["version"], 5)

    def open(self, write=False):
        info = self.s.call("repo.open", path=str(self.root), write=write)
        self.assertEqual(info["branch"], "main")
        self.repo = info["repoId"]
        return info

    def call(self, method, **args):
        return self.s.call(method, repoId=self.repo, **args)

    def test_linked_worktree(self):
        linked = Path(self.folder.name) / "linked worktree"
        self.git("worktree", "add", "-q", "-b", "linked", str(linked))
        info = self.s.call("repo.open", path=str(linked))
        self.assertEqual(info["branch"], "linked")
        (linked / "one").write_text("worktree change\n")
        self.repo = info["repoId"]
        self.assertIn("+worktree change", self.call("diff.open", path="one")["text"])

    def test_complete_remote_directories(self):
        for i in range(210):
            (self.root / f"folder-{i:03d}").mkdir()
        base = str(self.root) + "/"
        for name in ["中文 测试", "中文 另一个", "one project"]:
            (self.root / name).mkdir()
        found = self.s.call("server.complete", path=base + "中文")
        self.assertEqual(found["text"], base + "中文 ")
        self.assertEqual({f["name"] for f in found["folders"]}, {"中文 测试", "中文 另一个"})
        self.assertEqual(self.s.call("server.complete", path=base + "one")["text"], base + "one project/")
        self.assertFalse(self.s.call("server.complete", path=base + "missing")["folders"])
        self.assertTrue(self.s.call("server.complete", path=base + "fo")["more"])
        self.s.call("server.complete", path="relative/path", error=True)
        home = self.s.call("server.list")["root"]
        self.assertEqual(self.s.call("server.list", path="~/")["root"], home)

    def module_fixture(self):
        name = "deps/子模块 with spaces"
        source = Path(self.folder.name) / "source"
        self.git("clone", "-q", str(self.root), str(source))
        self.git("-c", "protocol.file.allow=always", "submodule", "add", "-q", "--name", "alias.name", str(source), name)
        self.git("commit", "-qm", "module")
        return name, source

    def test_file_history_and_restore(self):
        self.git("mv", "one", "two 中文")
        self.git("commit", "-qm", "rename")
        (self.root / "two 中文").write_text("next\n")
        self.git("commit", "-qam", "change")
        self.open(True)
        history = self.call("history.file", path="two 中文")["versions"]
        self.assertEqual([v["subject"] for v in history], ["change", "rename", "first"])
        self.assertEqual([v["change"]["path"] for v in history], ["two 中文", "two 中文", "one"])
        self.assertEqual(history[1]["change"]["originalPath"], "one")
        self.assertEqual(self.call("history.tree", path="two 中文", action="entry", right=history[1]["oid"])["entries"][0]["type"], "blob")
        plan = self.plan("restore-revision", path="two 中文", right=history[1]["oid"])
        (self.root / "two 中文").write_text("other\n")
        self.apply(plan, error=True)
        self.apply(self.plan("restore-revision", path="two 中文", right=history[1]["oid"]))
        self.assertEqual((self.root / "two 中文").read_text(), "first\n")
        self.plan("restore-revision", path="missing", right=self.a, error=True)

    def test_submodule_lifecycle(self):
        name, source = self.module_fixture()
        info = self.open(True)
        module = info["submodules"][0]
        self.assertEqual((module["path"], module["status"], module["oid"], module["url"]),
                         (name, "normal", self.a, str(source)))
        self.assertEqual(self.call("history.file", path=name)["versions"][0]["subject"], "module")
        child = self.root / name
        (child / "one").write_text("dirty")
        self.assertEqual(self.call("repo.refresh")["submodules"][0]["status"], "modified")
        self.git("-C", name, "-c", "user.name=test", "-c", "user.email=t@example.org", "commit", "-qam", "next")
        info = self.call("repo.refresh")
        self.assertEqual(info["submodules"][0]["status"], "changed")
        self.assertEqual(info["submodules"][0]["oid"], self.git("-C", name, "rev-parse", "HEAD"))
        details = self.call("submodule.revision", module=name, right=info["submodules"][0]["oid"])
        self.assertEqual(details["commits"][0]["subject"], "next")
        pair = dict(module=name, left=self.a, right=info["submodules"][0]["oid"])
        self.assertEqual(self.call("history.compare", **pair)["changes"][0]["path"], "one")
        self.assertIn("+dirty", self.call("diff.open", path="one", **pair)["text"])
        self.call("history.compare", module="../", left=self.a, right=self.a, error=True)
        self.plan("branch", module=name, target="unexpected", error=True)
        self.apply(self.plan("stage", path=name))
        self.assertEqual(self.git("-c", "core.quotePath=false", "diff", "--cached", "--name-only"), name)
        self.apply(self.plan("unstage", path=name))
        self.plan("submodule-update", paths=[name], error=True)
        self.plan("submodule-remove", path="one", error=True)
        self.plan("submodule-move", path=name, destination="../outside", error=True)
        self.apply(self.plan("submodule-branch", path=name, target="main"))
        self.assertEqual(self.call("repo.refresh")["submodules"][0]["branch"], "main")
        self.apply(self.plan("submodule-url", path=name, url="https://example.invalid/module"))
        self.assertEqual(self.call("repo.refresh")["submodules"][0]["url"], "https://example.invalid/module")
        self.apply(self.plan("stage", path=".gitmodules"))
        self.apply(self.plan("submodule-move", path=name, destination="relocated"))
        self.assertEqual(self.call("repo.refresh")["submodules"][0]["path"], "relocated")
        self.apply(self.plan("submodule-deinit", path="relocated", force=True))
        self.assertEqual(self.call("repo.refresh")["submodules"][0]["status"], "uninitialized")
        self.apply(self.plan("submodule-remove", path="relocated", force=True))
        self.assertEqual(self.call("repo.refresh")["submodules"], [])

    def test_submodule_add_update_and_network_permissions(self):
        source = Path(self.folder.name) / "source"
        self.git("clone", "-q", str(self.root), str(source))
        self.open(True)
        self.plan("submodule-add", path="lib", url=str(source), error=True)
        self.repo = self.s.call("repo.open", path=str(self.root), write=True, network=True)["repoId"]
        self.plan("submodule-add", path="lib", url="ext::invalid", error=True)
        self.apply(self.plan("submodule-add", path="lib", url=str(source), recursive=True))
        self.git("commit", "-qm", "added")
        self.apply(self.plan("submodule-deinit", path="lib"))
        self.apply(self.plan("submodule-update", paths=["lib"], initialize=True, recursive=True))
        self.assertTrue((self.root / "lib/one").exists())
        self.plan("submodule-update", paths=["one"], error=True)

    def test_worktree_branch_tracking_and_stale_actions(self):
        self.git("remote", "add", "origin", "https://example.invalid/team/sample")
        self.git("update-ref", "refs/remotes/origin/topic", self.a)
        self.open(True)
        linked = str(Path(self.folder.name) / "tracking tree")
        self.apply(self.plan("worktree-add", destination=linked, target="work", track=True, sourceRef="refs/remotes/origin/topic"))
        self.assertEqual(self.git("-C", linked, "rev-parse", "--symbolic-full-name", "@{u}"), "refs/remotes/origin/topic")
        self.plan("worktree-add", destination=str(self.root / "one"), target="new", error=True)
        self.plan("worktree-add", destination=linked + "-bad", sourceRef="refs/heads/not-real", error=True)
        removal = self.plan("worktree-remove", destination=linked)
        self.git("worktree", "lock", linked)
        self.apply(removal, error=True)
        self.assertTrue(Path(linked).exists())
        self.git("worktree", "unlock", linked)
        self.repo = self.s.call("repo.open", path=linked, write=True)["repoId"]
        self.plan("worktree-remove", destination=linked, force=True, error=True)

    def test_worktree_lifecycle(self):
        linked = str(Path(self.folder.name) / "linked 工作树")
        self.open()
        self.plan("worktree-add", destination=linked, target="linked", error=True)
        self.open(True)
        self.apply(self.plan("worktree-add", destination=linked, target="linked"))
        info = self.call("repo.refresh")
        self.assertEqual([wt["path"] for wt in info["worktrees"]], [str(self.root), linked])
        self.assertEqual(info["worktrees"][1]["branch"], "refs/heads/linked")
        self.plan("worktree-remove", destination=str(self.root), force=True, error=True)
        self.plan("worktree-remove", destination=str(self.file), error=True)
        self.apply(self.plan("worktree-lock", destination=linked))
        peer = self.s.call("repo.open", path=linked)
        self.assertTrue(peer["worktrees"][1]["locked"])
        self.assertEqual(peer["worktrees"][1]["relativePath"], ".")
        self.apply(self.plan("worktree-unlock", destination=linked))
        self.s.call("repo.close", repoId=peer["repoId"])
        self.apply(self.plan("worktree-remove", destination=linked))
        self.assertFalse(Path(linked).exists())
        self.apply(self.plan("worktree-add", destination=linked, sourceRef="refs/heads/linked"))
        self.assertEqual(self.git("-C", linked, "symbolic-ref", "HEAD"), "refs/heads/linked")
        self.git("worktree", "add", "-q", "--detach", linked + "-detached")
        self.assertTrue(any(t["detached"] for t in self.call("repo.refresh")["worktrees"]))
        self.apply(self.plan("worktree-prune"))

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

    def test_browse_and_open_multiple_repositories(self):
        other = self.root / "other 中文"
        self.git("init", "-q", str(other))
        (self.root / "empty").mkdir()
        listing = self.s.call("server.list", path=str(self.root))
        self.assertTrue(listing["isRepository"])
        self.assertEqual(listing["parent"], str(self.root.parent))
        self.assertEqual({x["name"]: x["isRepository"] for x in listing["folders"]},
                         {"other 中文": True, "empty": False})
        self.s.call("server.list", path="../", error=True)
        self.s.call("server.list", path=str(self.file), error=True)
        self.s.call("repo.open", path=str(self.root / "empty"), error=True)
        self.open(True)
        second = self.s.call("repo.open", path=str(other))
        self.assertNotEqual(second["repoId"], self.repo)
        self.assertNotIn("write", second["capabilities"])
        self.assertEqual(self.call("repo.refresh")["head"], self.a)
        self.s.call("working.plan", repoId=second["repoId"], action="stage", path="one", error=True)
        self.call("repo.close")
        self.call("repo.refresh", error=True)
        self.assertEqual(self.s.call("repo.refresh", repoId=second["repoId"])["head"], "(initial)")
        self.assertEqual(self.s.call("server.list", path=str(other))["root"], str(other))

    def test_browse_large_folder(self):
        for i in range(220):
            (self.root / f"folder-{i:03d}").mkdir()
        first = self.s.call("server.list", path=str(self.root))
        second = self.s.call("server.list", path=str(self.root), offset=200)
        self.assertTrue(first["more"])
        self.assertFalse(second["more"])
        self.assertEqual([f["name"] for f in first["folders"] + second["folders"]],
                         [f"folder-{i:03d}" for i in range(220)])

    def test_large_repository_snapshot(self):
        # A packed fixture creates thousands of real refs without thousands of files.
        tags = {f"refs/tags/release-{i:05d}-" + "feature-" * 20 for i in range(18000)}
        (self.root / ".git/packed-refs").write_text("".join(f"{self.a} {name}\n" for name in sorted(tags)))
        info = self.open()
        expected = tags | {"refs/heads/main"}
        for snapshot in (info, self.call("repo.refresh")):
            self.assertEqual(len(snapshot["references"]), len(expected))
            self.assertEqual({ref["name"] for ref in snapshot["references"]}, expected)
        self.assertEqual(self.call("history.page")["commits"][0]["oid"], self.a)

    def test_large_revision_text(self):
        content = "路径/large-file\n" * 260000
        self.file.write_text(content)
        self.git("commit", "-qam", "large file")
        head = self.open()["head"]
        blob = self.call("history.blob", right=head, path="one")
        self.assertEqual(len(blob["text"]), len(content))
        self.assertEqual(blob["text"], content)
        self.assertEqual(self.call("repo.refresh")["head"], head)

    def test_dashboard(self):
        self.git("tag", "-am", "release", "v1")
        self.git("branch", "feature/one")
        (self.root / "dir").mkdir()
        (self.root / "dir/文件").write_text("content\n")
        self.git("add", ".")
        self.git("commit", "-qm", "nested")
        info = self.open()
        refs = {x["name"]: x["oid"] for x in info["references"]}
        self.assertEqual(refs["refs/tags/v1"], self.a)
        self.assertEqual(refs["refs/heads/feature/one"], self.a)
        commit = self.call("history.page")["commits"][0]
        self.assertEqual(commit["email"], "demo@example.invalid")
        self.assertIn("refs/heads/main", commit["refs"])
        self.assertGreater(commit["committerTime"], 0)
        self.assertEqual(self.call("history.page", right=self.a)["commits"][0]["oid"], self.a)
        self.assertEqual(self.call("history.page", tips=[self.a])["commits"][0]["oid"], self.a)
        self.call("history.page", tips=["--help"], error=True)
        self.assertEqual(self.call("history.page", search="demo", action="author")["commits"][0]["oid"], commit["oid"])
        self.assertEqual(self.call("history.page", search=self.a[:10], action="sha")["commits"][0]["oid"], self.a)
        self.assertIn("dir/文件", self.call("history.files", right=commit["oid"])["text"])
        self.assertEqual(self.call("history.detail", right=commit["oid"])["text"].strip(), "nested")
        tree = self.call("history.tree", right=commit["oid"], path="dir")["entries"]
        self.assertEqual(tree[0]["path"], "dir/文件")
        self.assertEqual(self.call("history.blob", right=commit["oid"], path="dir/文件")["text"], "content\n")
        self.call("history.blob", right=commit["oid"], path="../.git/config", error=True)
        self.call("history.tree", right="--help", error=True)

    def test_stage_selection(self):
        self.open(True)
        for name in ["one", "two", "other"]:
            (self.root / name).write_text("edited")
        selection = ["one", "two"]
        plan = self.plan("stage", paths=selection)
        self.file.write_text("changed")
        self.apply(plan, error=True)
        self.assertEqual(self.git("diff", "--cached"), "")
        self.apply(self.plan("stage", paths=selection))
        self.assertEqual(self.git("diff", "--cached", "--name-only").splitlines(), selection)
        self.apply(self.plan("unstage", paths=selection))
        self.assertEqual(self.git("diff", "--cached"), "")
        self.plan("stage", paths=["one", "../x"], error=True)
        self.plan("stage", paths=selection, hunk=0, error=True)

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
        preview = self.call("diff.open", path="one", contextLines=4)
        self.plan("stage", path="one", hunk=1, contextLines=4, expected="stale", error=True)
        self.plan("stage", path="one", hunk=1, contextLines=4, ignoreWhitespace=True, error=True)
        self.apply(self.plan("stage", path="one", hunk=1, contextLines=4, expected=preview["fingerprint"]))
        diff = self.git("diff", "--cached")
        self.assertIn("+end", diff)
        self.assertNotIn("+first", diff)
        self.apply(self.plan("unstage", path="one", hunk=0))
        self.assertEqual(self.git("diff", "--cached"), "")

    def test_rejected_hook(self):
        self.open(True)
        hook = self.root / ".git/hooks/commit-msg"
        hook.write_text("#!/bin/sh\nexit 1\n")
        hook.chmod(0o700)
        self.file.write_text("edited")
        self.git("add", "--", "one")
        plan = self.plan("commit", message="blocked by hook")
        self.apply(plan, error=True)
        self.assertEqual(self.git("rev-parse", "HEAD"), self.a)
        self.assertIn("+edited", self.git("diff", "--cached"))
        self.assertEqual(self.call("operation.status", operationId=plan["operationId"])["state"], "failed")

    def test_lost_response(self):
        self.open(True)
        self.file.write_text("committing")
        self.git("add", "--", "one")
        plan = self.plan("commit", message="once")
        params = dict(repoId=self.repo, operationId=plan["operationId"], ticket=plan["ticket"])
        data = json.dumps(dict(jsonrpc="2.0", id="lost", method="working.apply", params=params)).encode()
        self.s.process.stdin.write(f"Content-Length: {len(data)}\r\n\r\n".encode() + data)
        self.s.process.stdin.close()
        self.s.process.wait(timeout=15)
        self.s = Session(SERVER, self.env)
        self.addCleanup(self.s.close)
        self.s.call("session.hello", version=5)
        self.open(True)
        self.assertEqual(self.call("operation.status", operationId=plan["operationId"])["state"], "succeeded")
        self.apply(plan, error=True)
        self.call("working.plan", action="commit", operationId=plan["operationId"], message="twice", error=True)
        self.assertEqual(self.git("rev-list", "--count", "HEAD"), "2")

    def test_no_index_write_on_preview(self):
        self.file.write_text("1\n")
        self.open(True)
        preview = self.call("diff.open", path="one")
        self.file.write_text("2\n")
        self.assertEqual(self.plan("stage", path="one", expected=preview["fingerprint"], error=True)["code"], -32010)
        self.assertEqual(self.git("diff", "--cached"), "")

    def test_rename_and_symlink(self):
        name = 'new\t -> "quoted"'
        self.git("mv", "one", name)
        (self.root / "link").symlink_to("/etc/hostname")
        self.open(True)
        change = next(x for x in self.call("repo.refresh")["changes"] if x["path"] == name)
        self.assertEqual(change["originalPath"], "one")
        self.assertIn("+/etc/hostname", self.call("diff.open", path="link")["text"])
        self.apply(self.plan("unstage", path=name))
        self.assertEqual(self.git("diff", "--cached"), "")

    def test_pull_and_push(self):
        bare = Path(self.folder.name) / "upstream"
        self.init_repo("main", bare)
        self.git("remote", "add", "upstream", str(bare))
        self.repo = self.s.call("repo.open", path=str(self.root), write=True, network=True)["repoId"]
        self.apply(self.plan("push", target="upstream"))
        self.assertEqual(self.git("--git-dir=" + str(bare), "rev-parse", "main"), self.a)
        other = Path(self.folder.name) / "upstream-writer"
        self.git("clone", "-q", str(bare), str(other))
        self.git("-C", str(other), "-c", "user.name=Other", "-c", "user.email=other@example.invalid",
                 "commit", "-qm", "from upstream", "--allow-empty")
        self.git("-C", str(other), "push", "-q")
        self.apply(self.plan("fetch", target="upstream"))
        self.assertEqual(self.git("rev-parse", "HEAD"), self.a)
        self.apply(self.plan("pull", target="upstream"))
        self.assertEqual(self.git("log", "-1", "--format=%s"), "from upstream")

    def test_repository_replaced(self):
        self.open(True)
        self.root.rename(self.root.with_suffix(".old"))
        self.root.mkdir()
        self.init_repo("other")
        self.call("repo.refresh", error=True)
        self.call("history.page", error=True)

    def test_conflict_stages(self):
        self.git("switch", "-qc", "other")
        self.file.write_text("other")
        self.git("commit", "-qam", "other")
        self.git("switch", "-q", "main")
        self.file.write_text("main")
        self.git("commit", "-qam", "main")
        merge = subprocess.run(["git", "merge", "other"], env=self.env, cwd=self.root, stdout=subprocess.PIPE)
        self.assertEqual(merge.returncode, 1)
        before = self.git("ls-files", "-u")
        self.open(True)
        self.plan("unstage", path="one", error=True)
        self.plan("stage", path="one", hunk=0, error=True)
        self.assertEqual(self.git("ls-files", "-u"), before)
        self.file.write_text("resolved")
        self.apply(self.plan("stage", path="one"))
        self.assertEqual(self.git("ls-files", "-u"), "")

    def test_push_destination_changed(self):
        old = Path(self.folder.name) / "old"
        new = Path(self.folder.name) / "new"
        for path in (old, new):
            self.init_repo("main", path)
        self.git("remote", "add", "origin", str(old))
        self.repo = self.s.call("repo.open", path=str(self.root), write=True, network=True)["repoId"]
        plan = self.plan("push", target="origin")
        self.git("remote", "set-url", "--push", "origin", str(new))
        self.apply(plan, error=True)
        self.assertEqual(self.git("--git-dir=" + str(new), "branch", "--list"), "")

    def test_stash_identity(self):
        for value in ("first stash", "second stash", "top stash"):
            self.file.write_text(value)
            self.git("stash", "push", "-qm", value)
        self.open(True)
        plan = self.plan("stash-pop", target="stash@{1}")
        self.git("stash", "drop", "-q", "stash@{1}")
        self.apply(plan, error=True)
        self.assertEqual(self.file.read_text(), "first\n")
        self.assertIn("first stash", self.git("stash", "list"))

    def test_hook_output(self):
        self.open(True)
        hook = self.root / ".git/hooks/post-commit"
        hook.write_text("#!/bin/sh\nprintf '\\377' >&2\n")
        hook.chmod(0o700)
        self.file.write_text("write succeeds")
        self.git("add", "--", "one")
        plan = self.plan("commit", message="ok")
        self.apply(plan)
        self.assertEqual(self.git("log", "-1", "--format=%s"), "ok")
        self.assertEqual(self.call("operation.status", operationId=plan["operationId"])["state"], "succeeded")

    def test_file_directory_collision(self):
        self.file.unlink()
        self.file.mkdir()
        (self.file / "private").write_text("do not stage")
        self.open(True)
        self.plan("stage", path="one", error=True)
        self.plan("stage", path="one/private", error=True)
        self.assertEqual(self.git("diff", "--cached"), "")
        self.git("add", "-A")
        before = self.git("diff", "--cached")
        self.plan("unstage", path="one", error=True)
        self.plan("unstage", path="one/private", error=True)
        self.assertEqual(self.git("diff", "--cached"), before)

    def test_empty_and_root_commit(self):
        self.git("checkout", "-q", "--orphan", "fresh")
        self.repo = self.s.call("repo.open", path=str(self.root), write=True)["repoId"]
        self.apply(self.plan("unstage", path="one"))
        self.assertEqual(self.git("diff", "--cached"), "")
        self.assertIn("+first", self.call("diff.open", right=self.a, path="one")["text"])

    def test_oversized_frame(self):
        self.s.process.stdin.write(b"Content-Length: 4194305\r\n\r\n")
        self.s.process.stdin.flush()
        self.s.process.wait(timeout=5)
        self.assertNotEqual(self.s.process.returncode, 0)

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
