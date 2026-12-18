"""Exercise SSH sync through the server protocol against real bare remotes."""
from pathlib import Path


class SyncTests:
    def open_sync(self):
        info = self.s.call("repo.open", path=str(self.root), write=True, network=True)
        self.repo = info["repoId"]
        return info

    def sync_upstream(self):
        bare = Path(self.folder.name) / "upstream 中文"
        self.init_repo("main", bare)
        self.git("remote", "add", "origin", str(bare))
        self.git("push", "-qu", "origin", "main")
        peer = Path(self.folder.name) / "peer"
        self.git("clone", "-q", str(bare), str(peer))
        self.git("-C", str(peer), "config", "user.name", "Peer")
        self.git("-C", str(peer), "config", "user.email", "peer@example.invalid")
        self.open_sync()
        return bare, peer

    def update_peer(self, peer):
        def git(*args):
            return self.git("-C", str(peer), *args)
        git("commit", "-qm", "peer update", "--allow-empty")
        git("push", "-q", "origin", "main")
        return git("rev-parse", "HEAD")

    def test_sync_permissions_and_remote_lifecycle(self):
        bare = Path(self.folder.name) / "upstream"
        self.init_repo("main", bare)
        self.open()
        self.plan("sync-add-remote", target="origin", url=str(bare), error=True)
        self.open(True)
        self.plan("sync-add-remote", target="origin", url=str(bare), sync={"initialFetch": True}, error=True)
        self.apply(self.plan("sync-add-remote", target="origin", url=str(bare)))
        self.assertEqual(self.call("sync.remotes")["remoteDetails"][0]["url"], str(bare))
        for action in ["sync-fetch", "sync-prune", "sync-pull", "sync-push", "sync-set-auto-fetch"]:
            self.plan(action, target="origin", error=True)
        self.plan("sync-fetch", sync={"allRemotes": True}, error=True)
        push = "git@code.example.invalid:repo.git"
        self.apply(self.plan("sync-set-push-url", target="origin", url=push))
        self.assertEqual(self.call("repo.refresh")["remoteDetails"][0]["pushUrl"], push)
        self.apply(self.plan("sync-edit-remote", target="origin", destination="team", url="ssh://git@code.example.invalid/repo",
                             sync={"resetPushUrl": True}))
        info = self.call("sync.remotes")["remoteDetails"][0]
        self.assertEqual(info["name"], "team")
        self.assertEqual(info["url"], "ssh://git@code.example.invalid/repo")
        self.assertNotIn("pushUrl", info)
        remove = self.plan("sync-delete-remote", target="team")
        self.git("remote", "set-url", "team", str(bare))
        self.assertEqual(self.apply(remove, error=True)["code"], -32010)
        self.apply(self.plan("sync-delete-remote", target="team"))
        self.assertEqual(self.git("remote"), "")

    def test_sync_rejects_unsafe_transports_and_hides_credentials(self):
        self.open_sync()
        for url in ["ext::invalid", "foo://test", "https://user:secret@example.invalid/repo",
                    "https://example.invalid/repo?token=secret", "--upload-pack=invalid", "git://bad\n.invalid"]:
            error = self.plan("sync-add-remote", target="test", url=url, error=True)
            self.assertNotIn("secret", str(error))
        self.git("remote", "add", "origin", "https://token:secret@example.invalid/project")
        self.git("config", "remote.origin.sshkey", "/secret/key")
        self.git("config", "remote.origin.pushurl", "https://example.invalid/project?token=secret")
        self.git("config", "branch.main.pushRemote", "https://secret@example.invalid/")
        self.assertNotIn("secret", str(self.call("repo.refresh")))
        self.assertNotIn("secret", str(self.call("sync.remotes")))
        self.assertNotIn("secret", str(self.plan("sync-delete-remote", target="origin")))
        self.assertNotIn("secret", str(self.plan("sync-fetch", target="origin", error=True)))
        self.plan("sync-push", sourceRef="refs/heads/main", target="origin", destination="refs/heads/main", error=True)
        self.plan("sync-fetch", target="--all", error=True)
        self.plan("sync-edit-remote", target="origin", destination="../bad", error=True)

    def test_sync_fetch_into_pull_and_tracking(self):
        bare, peer = self.sync_upstream()
        self.git("branch", "local-copy", "main")
        other = self.update_peer(peer)
        self.git("-C", str(peer), "tag", "version")
        self.git("-C", str(peer), "push", "-q", "origin", "refs/tags/version")
        self.apply(self.plan("sync-fetch", target="origin", sync={"noTags": True}))
        self.assertEqual(self.git("tag", "-l"), "")
        status = self.call("repo.refresh")["tracking"][0]
        self.assertEqual((status["behind"], status["ahead"]), (1, 0))
        self.assertIn(">" + other, status["commits"])
        self.apply(self.plan("sync-add-remote", target="second", url=str(bare), sync={"initialFetch": True, "noTags": True}))
        self.assertEqual(self.git("rev-parse", "refs/remotes/second/main"), other)
        self.apply(self.plan("sync-fetch", sync={"allRemotes": True}, force=True))
        self.assertEqual(self.git("tag", "-l"), "version")
        source = dict(target="origin", sourceRef="refs/remotes/origin/main")
        self.plan("sync-fetch-into", destination="refs/heads/main", error=True, **source)
        self.apply(self.plan("sync-fetch-into", destination="refs/heads/local-copy", **source))
        self.assertEqual(self.git("rev-parse", "local-copy"), other)
        self.assertEqual(self.git("rev-parse", "main"), self.a)
        self.file.write_text("staged change\n")
        self.git("add", "one")
        pull = dict(destination="refs/heads/main", **source)
        self.apply(self.plan("sync-pull", sync={"autoStash": True}, **pull))
        self.assertEqual(self.git("rev-parse", "HEAD"), other)
        self.assertEqual(self.git("diff", "--cached", "--name-only"), "one")
        self.assertEqual(self.git("stash", "list"), "")
        self.git("commit", "-qm", "ahead")
        self.assertEqual(self.call("repo.refresh")["tracking"][0]["ahead"], 1)
        self.file.write_text("local change")
        plan = self.plan("sync-pull", sync={"discardChanges": True, "useRebase": True}, **pull)
        self.file.write_text("external edit")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        new = self.update_peer(peer)
        self.apply(self.plan("sync-pull", sync={"discardChanges": True, "useRebase": True}, **pull))
        self.assertEqual(self.git("rev-parse", "HEAD^"), new)
        self.assertEqual(self.file.read_text(), "staged change\n")
        self.git("update-ref", "refs/remotes/origin/obsolete", self.a)
        self.apply(self.plan("sync-prune", target="origin"))
        self.assertEqual(self.git("branch", "-r", "--list", "origin/obsolete"), "")

    def test_sync_push_tags_revisions_and_explicit_lease(self):
        bare, peer = self.sync_upstream()
        self.git("tag", "-a", "annotated", "-m", "tag message")
        self.git("commit", "-qm", "local", "--allow-empty")
        push = dict(target="origin", sourceRef="refs/heads/main", destination="refs/heads/topic/dev")
        self.plan("sync-push", target="origin", sourceRef="--all", destination="refs/heads/topic/dev", error=True)
        for dest in ["--mirror", "refs/heads/x:refs/heads/y", "refs/heads/bad..ref", "refs/tags/other"]:
            self.plan("sync-push", target="origin", sourceRef="refs/heads/main", destination=dest, error=True)
        self.apply(self.plan("sync-push", track=True, sync={"allTags": True, "noVerify": True}, **push))
        self.assertEqual(self.git("rev-parse", "--symbolic-full-name", "@{u}"), "refs/remotes/origin/topic/dev")
        self.assertEqual(self.git("-C", str(bare), "cat-file", "-t", "refs/tags/annotated"), "tag")
        self.git("config", "branch.main.pushRemote", "origin")
        status = self.call("repo.refresh")["tracking"][0]
        self.assertEqual((status["pushRemote"], status["mergeRef"]), ("origin", "refs/heads/topic/dev"))
        self.apply(self.plan("sync-push-revision", target="origin", right=self.a, destination="refs/heads/old"))
        self.assertEqual(self.git("-C", str(bare), "rev-parse", "refs/heads/old"), self.a)
        self.git("tag", "release")
        self.apply(self.plan("sync-push-tag", sourceRef="refs/tags/release", sync={"allRemotes": True}))
        self.assertEqual(self.git("-C", str(bare), "rev-parse", "release"), self.git("rev-parse", "HEAD"))
        push["destination"] = "refs/heads/main"
        plan = self.plan("sync-push", force=True, **push)
        self.assertIn("--force-with-lease=refs/heads/main:" + self.a, plan["text"])
        other = self.update_peer(peer)
        self.apply(plan, error=True)
        self.assertEqual(self.git("-C", str(bare), "rev-parse", "main"), other)
        self.apply(self.plan("sync-fetch", target="origin"))
        self.apply(self.plan("sync-push", force=True, **push))
        self.assertEqual(self.git("-C", str(bare), "rev-parse", "main"), self.git("rev-parse", "HEAD"))

    def test_sync_auto_fetch_requires_session_grant(self):
        bare, peer = self.sync_upstream()
        self.plan("sync-auto-fetch", error=True)
        self.apply(self.plan("sync-set-auto-fetch", target="origin"))
        self.assertFalse(self.call("repo.refresh")["remoteDetails"][0]["disableAutoFetch"])
        tip = self.update_peer(peer)
        self.apply(self.plan("sync-auto-fetch"))
        self.assertEqual(self.git("rev-parse", "refs/remotes/origin/main"), tip)
        original = self.repo
        self.open_sync()
        self.plan("sync-auto-fetch", error=True)
        self.repo = original
        self.git("remote", "set-url", "origin", str(peer))
        self.plan("sync-auto-fetch", error=True)
        self.assertTrue(self.call("repo.refresh")["remoteDetails"][0]["disableAutoFetch"])
        self.apply(self.plan("sync-set-auto-fetch", target="origin"))
        self.apply(self.plan("sync-set-auto-fetch", target="origin", sync={"disableAutoFetch": True}))
        self.plan("sync-auto-fetch", error=True)

    def test_sync_compare_pickable_and_restore(self):
        self.git("mv", "one", "two")
        extra = self.root / "extra file"
        extra.write_text("added\n")
        self.git("add", ".")
        self.git("commit", "-qm", "move and add")
        right = self.git("rev-parse", "HEAD")
        pair = dict(left=self.a, right=right)
        paths = ["two", "extra file"]
        self.open()
        commits = self.call("history.page", action="pickable", **pair)["commits"]
        self.assertEqual([c["oid"] for c in commits], [right])
        self.assertFalse(self.call("history.page", action="pickable", left=right, right=self.a)["commits"])
        self.plan("sync-restore-comparison", target="left", paths=paths, **pair, error=True)
        self.open(True)
        for invalid in [["one"], [".git/config"], ["two", "two"], ["missing"]]:
            self.plan("sync-restore-comparison", target="left", paths=invalid, **pair, error=True)
        extra.write_text("unstaged")
        plan = self.plan("sync-restore-comparison", target="left", paths=paths, **pair)
        extra.write_text("changed after preview")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.apply(self.plan("sync-restore-comparison", target="left", paths=paths, **pair))
        self.assertEqual(self.file.read_text(), "first\n")
        self.assertFalse(extra.exists())
        self.assertFalse((self.root / "two").exists())
        self.assertEqual(self.git("write-tree"), self.git("rev-parse", self.a + "^{tree}"))
        extra.write_text("untracked")
        self.plan("sync-restore-comparison", target="right", paths=paths, **pair, error=True)
        self.assertEqual(extra.read_text(), "untracked")
        extra.unlink()
        self.apply(self.plan("sync-restore-comparison", target="right", paths=paths, **pair))
        self.assertEqual(self.git("status", "--porcelain"), "")
