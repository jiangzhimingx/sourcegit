"""Remote conflict inspection, marker editor and whole-file resolutions."""
import subprocess


class ConflictTests:
    def make_conflicts(self, mine, theirs):
        self.git("switch", "-qc", "topic")
        for branch, files in (("topic", theirs), ("main", mine)):
            if branch == "main":
                self.git("switch", "-q", "main")
            for path, content in files.items():
                if content is None:
                    (self.root / path).unlink()
                else:
                    (self.root / path).write_bytes(content)
            self.git("add", "-A")
            self.git("commit", "-qm", branch)
        merge = subprocess.run(["git", "merge", "topic"], cwd=self.root, env=self.env,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.assertEqual(merge.returncode, 1, merge.stderr)

    def test_remote_conflict_editor(self):
        self.git("config", "merge.conflictStyle", "diff3")
        (self.root / ".gitattributes").write_text("one conflict-marker-size=10\n")
        self.file.write_bytes(b"first\n\na\nb\nc\nd\ne\nf\n\nlast\n")
        self.git("add", ".")
        self.git("commit", "-qm", "attributes")
        self.make_conflicts({"one": b"ours\n\na\nb\nc\nd\ne\nf\n\nours2\n"},
                            {"one": b"theirs\n\na\nb\nc\nd\ne\nf\n\ntheirs2\n"})
        self.open()
        preview = self.call("conflict.open", path="one")
        self.assertEqual(preview["state"], "text")
        self.assertIn("||||||||||", preview["text"])
        self.assertEqual(preview["conflict"]["markerSize"], 10)
        self.assertEqual(preview["conflict"]["mine"]["subject"], "main")
        self.assertEqual(preview["conflict"]["theirs"]["subject"], "topic")
        self.plan("conflict-ours", path="one", expected=preview["fingerprint"], error=True)
        self.open(True)
        opening = self.call("conflict.open", path="one")
        self.call("conflict.open", path="../one", error=True)
        self.call("conflict.open", path=".gitattributes", error=True)
        self.plan("stage", path="one", error=True)
        args = dict(path="one", expected=opening["fingerprint"])
        self.plan("conflict-stage", **args, error=True)
        self.plan("conflict-save", **args, resolutions=["ours"], error=True)
        self.plan("conflict-save", **args, resolutions=["ours", "unknown"], error=True)
        args["resolutions"] = ["theirs-first", "ours"]
        plan = self.plan("conflict-save", **args)
        self.file.write_text(opening["text"] + "edit after planning\n")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.assertEqual(self.plan("conflict-save", **args, error=True)["code"], -32010)
        self.assertTrue(self.git("ls-files", "-u"))
        self.file.write_text(opening["text"])
        self.apply(self.plan("conflict-save", **args))
        expected = "theirs\nours\n\na\nb\nc\nd\ne\nf\n\nours2\n"
        self.assertEqual(self.file.read_text(), expected)
        self.assertEqual(self.git("show", ":one"), expected.strip())
        self.assertFalse(self.git("ls-files", "-u"))
        self.apply(self.plan("continue"))
        self.assertEqual(self.call("repo.refresh")["state"], "ready")

    def test_remote_conflict_bulk_and_deleted_side(self):
        special = "-literal\t[abc]\n测试"
        self.make_conflicts({"one": None, special: b"ours\n"}, {"one": b"modified\n", special: b"theirs\n"})
        self.open(True)
        self.assertEqual(self.call("conflict.open", path="one")["state"], "deleted")
        self.plan("conflict-ours", paths=["one", "one"], error=True)
        self.plan("conflict-ours", paths=["one", "missing"], error=True)
        self.apply(self.plan("conflict-ours", paths=["one", special]))
        self.assertFalse(self.file.exists())
        self.assertEqual((self.root / special).read_bytes(), b"ours\n")
        self.assertFalse(self.git("ls-files", "-u"))
        self.assertEqual(self.git("diff", "--cached"), "")

    def test_remote_conflict_binary_and_stale(self):
        self.make_conflicts({"one": b"ours\0\xff"}, {"one": b"theirs\0\x81"})
        self.open(True)
        preview = self.call("conflict.open", path="one")
        self.assertEqual(preview["state"], "binary")
        self.assertNotIn("text", preview)
        args = dict(path="one", expected=preview["fingerprint"])
        self.plan("conflict-save", resolutions=["ours"], **args, error=True)
        plan = self.plan("conflict-theirs", **args)
        self.file.write_bytes(b"edit\0\xff")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.assertEqual(self.file.read_bytes(), b"edit\0\xff")
        current = self.call("conflict.open", path="one")
        self.apply(self.plan("conflict-theirs", path="one", expected=current["fingerprint"]))
        self.assertEqual(self.file.read_bytes(), b"theirs\0\x81")
        self.assertEqual(self.git("rev-parse", ":one"), self.git("rev-parse", "topic:one"))
        self.assertFalse(self.git("ls-files", "-u"))

    def test_remote_conflict_external_resolution(self):
        self.make_conflicts({"one": b"main\n"}, {"one": b"other\n"})
        self.open(True)
        self.file.write_text("<<<<<<< main\nmissing separator\n>>>>>>> topic\n")
        broken = self.call("conflict.open", path="one")
        self.assertEqual(broken["state"], "malformed")
        self.plan("conflict-stage", path="one", expected=broken["fingerprint"], error=True)
        self.file.write_text("resolved on server")
        preview = self.call("conflict.open", path="one")
        self.assertEqual(preview["state"], "resolved")
        self.apply(self.plan("conflict-stage", path="one", expected=preview["fingerprint"]))
        self.assertEqual(self.git("show", ":one"), "resolved on server")
        self.assertFalse(self.git("ls-files", "-u"))

    def test_remote_conflict_progress_and_commit_message(self):
        self.make_conflicts({"one": b"ours\n"}, {"one": b"theirs\n"})
        info = self.open(True)
        self.assertEqual(info["progress"]["source"]["oid"], self.git("rev-parse", "topic"))
        self.plan("continue", error=True)
        self.plan("skip", error=True)
        preview = self.call("conflict.open", path="one")
        plan = self.plan("conflict-save", path="one", expected=preview["fingerprint"], resolutions=["ours-first"])
        outside = self.root.parent / "outside"
        outside.write_text("unchanged")
        self.file.unlink()
        self.file.symlink_to(outside)
        self.apply(plan, error=True)
        self.assertEqual(outside.read_text(), "unchanged")
        self.file.unlink()
        self.file.write_text(preview["text"])
        self.apply(self.plan("conflict-save", path="one", expected=preview["fingerprint"], resolutions=["ours-first"]))
        progress = self.call("repo.refresh")["progress"]
        plan = self.plan("continue", expected=progress["fingerprint"], message="merged")
        message = self.root / ".git/MERGE_MSG"
        message.write_text("changed outside SourceGit")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.assertEqual(message.read_text(), "changed outside SourceGit")
        progress = self.call("repo.refresh")["progress"]
        self.apply(self.plan("continue", expected=progress["fingerprint"], message="merged"))
        self.assertEqual(self.git("log", "-1", "--format=%s"), "merged")
        self.assertNotIn("progress", self.call("repo.refresh"))

    def test_remote_conflict_abort_and_skip(self):
        self.make_conflicts({"one": b"ours\n"}, {"one": b"theirs\n"})
        self.open(True)
        self.apply(self.plan("abort"))
        self.assertEqual(self.file.read_bytes(), b"ours\n")
        for action, option in (("cherry-pick", "skip"), ("rebase", "abort")):
            failed = subprocess.run(["git", action, "topic"], cwd=self.root, env=self.env,
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            self.assertEqual(failed.returncode, 1, failed.stderr)
            result = self.call("repo.refresh")
            self.assertEqual(result["state"], action)
            self.assertIn("source", result["progress"])
            self.apply(self.plan(option, expected=result["progress"]["fingerprint"]))
            self.assertEqual(self.call("repo.refresh")["state"], "ready")
