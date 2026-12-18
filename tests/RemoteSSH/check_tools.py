import base64
import io
import json
import os
import shutil
import zipfile


class ToolTests:
    def make_revision(self, text="second"):
        self.file.write_text(text + "\n")
        self.git("commit", "-qam", text)
        return self.git("rev-parse", "HEAD")

    def test_tools_creation(self):
        base = self.root.parent
        child = base / "empty project"
        child.mkdir()
        self.s.call("server.plan", action="init", path=str(child), error=True)
        plan = self.s.call("server.plan", action="init", path=str(child), write=True)
        self.assertFalse((child / ".git").exists())
        self.s.call("server.create", ticket=plan["ticket"])
        self.s.call("server.create", ticket=plan["ticket"], error=True)
        self.assertTrue((child / ".git").is_dir())
        args = dict(action="clone", path=str(base), url=str(self.root), write=True, target="copy")
        self.s.call("server.plan", **args, error=True)
        args["network"] = True
        self.s.call("server.plan", **dict(args, target="../other"), error=True)
        self.s.call("server.plan", **dict(args, url="ext::bad"), error=True)
        plan = self.s.call("server.plan", **args)
        (base / "copy").mkdir()
        self.s.call("server.create", ticket=plan["ticket"], error=True)
        plan = self.s.call("server.plan", **dict(args, target="copy2"))
        result = self.s.call("server.create", ticket=plan["ticket"])
        self.assertEqual(self.git("-C", result["root"], "rev-parse", "HEAD"), self.a)

    def test_tools_amend_index(self):
        self.open(True)
        self.assertEqual(self.call("index.amend")["changes"][0]["index"], "A")
        self.make_revision()
        staged = self.call("index.amend")
        self.assertEqual(staged["text"], self.a)
        self.assertIn("+second", self.call("diff.open", path="one", staged=True, amend=True)["text"])
        self.apply(self.plan("unstage", paths=["one"], amend=True))
        self.assertEqual(self.git("show", ":one"), "first")
        self.assertEqual(self.file.read_text(), "second\n")
        self.assertEqual(self.call("index.amend")["changes"], [])
        self.assertIn("Example", self.call("tool.authors")["text"])

    def test_tools_custom_guard(self):
        self.open(True)
        self.plan("tool-custom", target="/bin/sh", message="-c echo", error=True)
        self.plan("tool-custom", target="helper", error=True)
        self.repo = self.s.call("repo.open", path=str(self.root), write=True, network=True)["repoId"]
        self.plan("tool-custom", target="/bin/sh", error=True)
        self.plan("tool-custom", target="../helper", error=True)
        self.plan("tool-custom", target="helper", message="one\ntwo", error=True)

        # The SSH harness uses the login user's real home. Install the test helper
        # only when the server has our isolated temporary directory as its home.
        if self.s.call("server.list")["root"] == self.folder.name:
            helper = self.root.parent / ".sourcegit-server/actions/report"
            helper.parent.mkdir(parents=True)
            helper.write_text('#!/bin/sh\nprintf "%s" "$1" > action-result\n')
            helper.chmod(0o700)
            plan = self.plan("tool-custom", target="report", message='"two words"')
            helper.write_text(helper.read_text() + "# update\n")
            self.apply(plan, error=True)
            self.assertFalse((self.root / "action-result").exists())
            self.apply(self.plan("tool-custom", target="report", message='"two words"'))
            self.assertEqual((self.root / "action-result").read_text(), "two words")

    def test_tools_trust_is_scoped(self):
        wildcard = self.root.parent / "*"
        wildcard.mkdir()
        self.git("-C", str(wildcard), "init", "-q")
        self.s.call("repo.open", path=str(wildcard), trustDirectory=True, error=True)
        # The Ubuntu Actions container can exercise a real ownership warning.
        # Never change ownership on a shared SSH host.
        different_owner = os.geteuid() == 0 and self.s.call("server.list")["root"] == self.folder.name
        if different_owner:
            os.chown(self.root, 65534, 65534)
            os.chown(self.root / ".git", 65534, 65534)
            self.s.call("repo.open", path=str(self.root), error=True)
        before = (self.root / ".git/config").read_bytes()
        info = self.s.call("repo.open", path=str(self.root), trustDirectory=True)
        self.repo = info["repoId"]
        self.assertEqual(self.call("repo.refresh")["head"], self.a)
        self.assertEqual((self.root / ".git/config").read_bytes(), before)
        if different_owner:
            self.s.call("repo.open", path=str(self.root), error=True)
        self.assertFalse((self.root.parent / ".gitconfig").exists())

    def test_tools_bare(self):
        bare = self.root.parent / "bare.git"
        self.git("clone", "--bare", "-q", str(self.root), str(bare))
        self.assertTrue(self.s.call("server.list", path=str(bare))["isRepository"])
        result = self.s.call("repo.open", path=str(bare), write=True)
        self.repo = result["repoId"]
        self.assertTrue(result["bare"])
        self.assertEqual(self.call("history.page")["commits"][0]["oid"], self.a)
        self.assertEqual(self.call("history.blob", path="one", right=self.a)["text"], "first\n")
        self.call("media.read", path="config", error=True)
        self.plan("commit", message="no", error=True)
        self.apply(self.plan("ref-create-branch", target="copy", right=self.a))
        self.assertEqual(self.git("-C", str(bare), "rev-parse", "copy"), self.a)

    def test_tools_compare_archive_apply(self):
        second = self.make_revision()
        self.open(True)
        self.file.write_text("uncommitted\n")
        for left, right, added in [(second, "", "+uncommitted"), ("", second, "+second")]:
            self.assertEqual(self.call("history.compare", left=left, right=right)["changes"][0]["path"], "one")
            self.assertIn(added, self.call("diff.open", path="one", left=left, right=right)["text"])
        data = base64.b64decode(self.call("tool.archive", right=self.a)["data"])
        self.assertEqual(zipfile.ZipFile(io.BytesIO(data)).read("one"), b"first\n")
        patch = self.call("tool.patch", tips=[second])["data"]
        self.assertIn(b"Subject: [PATCH] second", base64.b64decode(patch))
        self.git("checkout", "-q", "-f", "-b", "fromfirst", self.a)
        self.apply(self.plan("tool-apply", target="warn", patch=patch))
        self.assertEqual(self.file.read_text(), "second\n")
        self.git("restore", "one")
        self.apply(self.plan("tool-am", target="nowarn", patch=patch, threeWay=True))
        self.assertEqual(self.git("log", "-1", "--format=%s"), "second")
        self.plan("tool-apply", target="--unsafe-paths", patch=patch, error=True)

    def test_tools_config(self):
        self.git("config", "http.proxy", "https://me:secret@example.invalid")
        self.git("config", "credential.helper", "secret")
        self.open(True)
        old = self.call("tool.settings")
        self.assertNotIn("secret", json.dumps(old))
        changes = dict(config={"user.name": "New name", "fetch.prune": "true"},
                       settings='{"DefaultRemote":"upstream"}',
                       trackers=[dict(name="issues", pattern="#([0-9]+)", url="https://example.org/$1", shared=True)])
        self.apply(self.plan("tool-settings", sourceRef=old["fingerprint"], options=changes))
        self.assertEqual(self.git("config", "user.name"), "New name")
        self.assertEqual(self.git("config", "-f", ".issuetracker", "issuetracker.issues.regex"), "#([0-9]+)")
        later = self.call("tool.settings")
        self.assertEqual(later["options"]["settings"], changes["settings"])
        self.assertEqual(later["options"]["trackers"], changes["trackers"])
        self.assertNotIn("secret", json.dumps(later))
        self.plan("tool-settings", sourceRef=old["fingerprint"], options=changes, error=True)
        changes["config"] = {"core.sshCommand": "forbidden"}
        self.plan("tool-settings", sourceRef=later["fingerprint"], options=changes, error=True)
        self.git("config", "commit.template", "one")
        self.assertEqual(self.call("tool.template")["text"], "first\n")

    def test_tools_bisect(self):
        second = self.make_revision()
        third = self.make_revision("third")
        self.open(True)
        self.apply(self.plan("tool-bisect-start"))
        self.assertEqual(self.call("repo.refresh")["state"], "bisect")
        self.apply(self.plan("tool-bisect-bad", right=third))
        self.apply(self.plan("tool-bisect-good", right=self.a))
        fresh = self.call("repo.refresh")
        self.assertEqual(fresh["head"], second)
        self.assertTrue(fresh["tools"]["bisect"])
        self.plan("tool-bisect-run", error=True)
        self.apply(self.plan("tool-bisect-reset"))
        self.assertEqual(self.git("rev-parse", "HEAD"), third)

    def test_tools_rebase_preserves_unrelated_files(self):
        second = self.make_revision()
        self.open(True)
        todo = self.root / ".git/sourcegit-rebase/todo"
        todo.parent.mkdir()
        todo.write_text("unrelated")
        jobs = [dict(oid=second, action="pick", message="second")]
        self.apply(self.plan("tool-rebase", left=second, right=self.a, steps=jobs), error=True)
        self.assertEqual(todo.read_text(), "unrelated")
        self.assertEqual(self.git("rev-parse", "HEAD"), second)

    def test_tools_interactive_rebase(self):
        second = self.make_revision()
        third = self.make_revision("third")
        self.open(True)
        todo = self.call("tool.rebase", right=self.a)
        self.assertEqual([c["oid"] for c in todo["commits"]], [third, second])
        self.assertEqual(todo["messages"], ["third\n", "second\n"])
        jobs = [dict(oid=second, action="exec", message="touch unexpected"),
                dict(oid=third, action="drop", message="third")]
        self.plan("tool-rebase", left=third, right=self.a, steps=jobs, error=True)
        jobs[0].update(action="reword", message="new $(touch unexpected)\n\nmessage")
        self.apply(self.plan("tool-rebase", left=third, right=self.a, steps=jobs))
        self.assertEqual(self.git("log", "-1", "--format=%B"), jobs[0]["message"])
        self.assertFalse((self.root / "unexpected").exists())
        self.assertEqual(self.file.read_text(), "second\n")
        self.assertFalse((self.root / ".git/sourcegit-rebase").exists())

    def test_tools_git_flow_extension(self):
        if not shutil.which("git-flow") and not os.path.isfile(os.path.join(self.git("--exec-path"), "git-flow")):
            self.skipTest("git-flow is not installed")
        self.open(True)
        flow = dict(production="main", development="develop", feature="feature/", release="release/", hotfix="hotfix/", tag="v")
        self.apply(self.plan("tool-flow-init", flow=flow))
        self.assertEqual(self.call("repo.refresh")["tools"]["flow"], flow)
        self.apply(self.plan("tool-flow-start", flowType="feature", sourceRef="develop", target="check-1"))
        self.assertEqual(self.git("symbolic-ref", "--short", "HEAD"), "feature/check-1")
        tip = self.make_revision()
        self.apply(self.plan("tool-flow-finish", flowType="feature", target="check-1"))
        self.assertEqual(self.git("symbolic-ref", "--short", "HEAD"), "develop")
        self.assertIn(tip, self.git("rev-list", "develop"))
        self.assertNotIn("feature/check-1", self.git("branch", "--list"))

    def test_tools_commit_and_flow(self):
        self.git("config", "gitflow.branch.master", "main")
        self.git("config", "gitflow.branch.develop", "develop")
        self.git("config", "gitflow.prefix.feature", "feature/")
        state = self.open(True)["tools"]
        self.assertEqual(state["flow"]["production"], "main")
        self.plan("tool-flow-start", flowType="feature", sourceRef="main", target="feature1")
        self.plan("tool-flow-start", flowType="feature", sourceRef="main", target="--option", error=True)
        self.file.write_text("updated\n")
        self.apply(self.plan("stage", paths=["one"]))
        self.apply(self.plan("commit", message="signed-off", signOff=True))
        self.assertIn("Signed-off-by: Example", self.git("log", "-1", "--format=%B"))
        self.apply(self.plan("amend", message="amended", noVerify=True, resetAuthor=True))
        self.assertEqual(self.git("log", "-1", "--format=%s"), "amended")
        self.apply(self.plan("tool-gc"))
        self.assertEqual(self.git("status", "--short"), "")
