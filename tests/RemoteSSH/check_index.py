"""Remote working-copy and index operations exercised through actual Git."""
import base64
from pathlib import Path
import subprocess


class IndexTests:
    def line_plan(self, verb, first, last, side="both", path="one", **kwargs):
        staged = verb == "unstage"
        fingerprint = self.call("diff.open", path=path, staged=staged)["fingerprint"]
        return self.plan(f"index-{verb}-lines", path=path, staged=staged, expected=fingerprint,
                         selection=dict(first=first, last=last, side=side), **kwargs)

    def test_index_exact_stage_unstage_discard_lines(self):
        self.file.write_bytes(b"first\nsecond\r\nthird\nlast")
        self.open(True)
        self.apply(self.line_plan("stage", 2, 2))
        self.assertEqual(self.git("show", ":one"), "first\nsecond")
        self.assertIn("+second\r\n", self.call("diff.open", path="one", staged=True)["text"])
        self.apply(self.line_plan("unstage", 2, 2))
        self.assertEqual(self.git("show", ":one"), "first")
        self.apply(self.line_plan("discard", 3, 3))
        self.assertEqual(self.file.read_bytes(), b"first\nsecond\r\nlast")
        self.apply(self.line_plan("stage", 0, 3))
        self.assertEqual(self.git("diff"), "")
        self.assertEqual(self.file.read_bytes(), b"first\nsecond\r\nlast")

    def test_index_side_selection_and_invalid_requests(self):
        self.file.write_text("replacement\n")
        self.open(True)
        for first, last, side in [(-1, 1, "both"), (0, 0, "both"), (1, 1, "new"),
                                  (1, 3, "old"), (1, 2, "other")]:
            self.line_plan("stage", first, last, side, error=True)
        self.line_plan("stage", 1, 2, ignoreWhitespace=True, error=True)
        self.line_plan("stage", 1, 2, message="arbitrary patch", error=True)
        self.apply(self.line_plan("stage", 1, 2, "new"))
        self.assertEqual(self.git("show", ":one"), "first\nreplacement")
        self.apply(self.line_plan("stage", 1, 2, "old"))
        self.assertEqual(self.git("show", ":one"), "replacement")
        self.apply(self.line_plan("unstage", 1, 2, "old"))
        self.assertEqual(self.git("show", ":one"), "first\nreplacement")
        self.assertEqual(self.file.read_text(), "replacement\n")

    def test_index_hunk_stale_and_multiple_changes(self):
        initial = "".join(f"{i}\n" for i in range(30))
        self.file.write_text(initial)
        self.git("commit", "-qam", "30 lines")
        self.file.write_text("new\n" + initial + "extra\n")
        self.open(True)
        plan = self.line_plan("discard", 0, 4)
        self.file.write_text("different\n" + initial + "extra\n")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.apply(self.line_plan("stage", 5, 9))
        self.assertEqual(self.git("show", ":one"), initial + "extra")
        self.apply(self.line_plan("discard", 0, 4))
        self.assertEqual(self.file.read_text(), initial + "extra\n")
        self.apply(self.line_plan("unstage", 0, 4))
        self.assertEqual(self.git("show", ":one"), initial.strip())

    def test_index_new_deleted_and_literal_paths(self):
        path = 'a "quote"\t中文\nfile'
        new = self.root / path
        new.write_text("red\ngreen\nblue\n")
        self.open(True)
        self.apply(self.line_plan("stage", 2, 2, path=path))
        self.assertEqual(self.git("show", ":" + path), "green")
        self.apply(self.line_plan("unstage", 1, 1, path=path))
        self.assertEqual(self.git("diff", "--cached"), "")
        self.apply(self.line_plan("discard", 1, 1, path=path))
        self.assertEqual(new.read_text(), "green\nblue\n")
        self.git("add", "--", path)
        self.git("commit", "-qm", "new")
        new.unlink()
        self.apply(self.line_plan("stage", 2, 2, path=path))
        self.assertEqual(self.git("show", ":" + path), "green")
        self.apply(self.line_plan("stage", 1, 1, path=path))
        self.assertEqual(self.git("ls-files", "--", path), "")
        self.apply(self.line_plan("unstage", 2, 2, path=path))
        self.assertEqual(self.git("show", ":" + path), "blue")

    def test_index_selective_discard_clean_and_stale(self):
        self.file.write_text("staged\n")
        self.git("add", "one")
        self.file.write_text("unstaged\n")
        new = self.root / ":(exclude)*"
        new.write_bytes(b"\x00first")
        keep = self.root / "keep"
        keep.write_text("keep")
        self.open(True)
        paths = ["one", new.name]
        plan = self.plan("index-discard", paths=paths)
        new.write_bytes(b"\x00other")
        self.apply(plan, error=True)
        self.assertEqual(self.file.read_text(), "unstaged\n")
        self.apply(self.plan("index-discard", paths=paths))
        self.assertEqual(self.file.read_text(), "staged\n")
        self.assertFalse(new.exists())
        self.assertTrue(keep.exists())
        self.apply(self.plan("index-discard-all", includeModified=True))
        self.assertEqual(self.file.read_text(), "first\n")
        self.assertTrue(keep.exists())
        self.apply(self.plan("index-discard-all", includeUntracked=True))
        self.assertFalse(keep.exists())

    def test_index_ignore_locations_and_cleanup(self):
        (self.root / "dir").mkdir()
        self.open(True)
        for target, name in [(".gitignore", "a"), ("dir/.gitignore", "b"), (".git/info/exclude", "c")]:
            path = "dir/" + name
            (self.root / path).write_text("untracked")
            self.apply(self.plan("index-ignore", path=path, destination=target, message=name))
            self.assertIn(name, (self.root / target).read_text().splitlines())
            self.assertEqual(self.git("check-ignore", path), path)
        plan = self.plan("index-discard-all", includeIgnored=True)
        (self.root / "dir/b").write_text("stale")
        self.apply(plan, error=True)
        self.apply(self.plan("index-discard-all", includeIgnored=True))
        self.assertEqual(sorted(p.name for p in (self.root / "dir").iterdir()), [".gitignore"])

    def test_index_discard_intent_and_rename(self):
        added = self.root / "added"
        added.write_text("intent\n")
        self.git("add", "-N", "added")
        self.open(True)
        self.apply(self.plan("index-discard", paths=["added"]))
        self.assertFalse(added.exists())
        self.git("mv", "one", "two")
        self.apply(self.plan("index-discard-all", includeModified=True))
        self.assertEqual(self.file.read_text(), "first\n")
        self.assertFalse((self.root / "two").exists())
        self.assertEqual(self.git("status", "--porcelain"), "")

    def test_index_edit_assume_rename_untrack_and_mode(self):
        self.file.write_text("unstaged\n")
        self.open(True)
        self.apply(self.plan("index-assume", paths=["one"]))
        self.assertEqual(self.call("index.assumed")["assumedUnchanged"], ["one"])
        self.assertEqual(self.git("diff"), "")
        self.apply(self.plan("index-unassume", path="one"))
        self.assertIn("+unstaged", self.git("diff"))
        self.apply(self.plan("index-executable", paths=["one"]))
        self.assertTrue(self.git("ls-files", "--stage").startswith("100755 "))
        self.assertEqual(self.git("show", ":one"), "first")
        self.apply(self.plan("index-normal", path="one"))
        self.assertEqual(self.git("diff", "--cached"), "")
        self.apply(self.plan("index-rename", path="one", destination="-two"))
        self.assertEqual((self.root / "-two").read_text(), "unstaged\n")
        self.plan("index-untrack", paths=["-two"], error=True)
        self.git("add", "--", "-two")
        self.apply(self.plan("index-untrack", paths=["-two"]))
        self.assertEqual(self.git("ls-files"), "")
        self.apply(self.plan("index-rename", path="-two", destination="three"))
        self.assertEqual((self.root / "three").read_text(), "unstaged\n")

    def test_index_no_recursive_or_escaped_writes(self):
        root = Path(self.folder.name)
        outside = root / "outside"
        outside.write_text("protected")
        (self.root / "link").symlink_to(root)
        (self.root / ".gitignore").symlink_to(outside)
        (self.root / "dir").mkdir()
        (self.root / "dir/new").write_text("new")
        self.open(True)
        for target in [".gitignore", ".git/config", "link/.gitignore", "dir2/.gitignore", "../.gitignore"]:
            self.plan("index-ignore", path="dir/new", destination=target, message="new", error=True)
        self.plan("index-ignore", path="dir/new", destination="dir/.gitignore", message="a\nb", error=True)
        for path in ["dir", "../outside", "link/outside", ".git/config"]:
            self.plan("index-discard", paths=[path], error=True)
            self.plan("index-rename", path="one", destination=path, error=True)
        self.assertEqual(outside.read_text(), "protected")
        self.assertTrue(self.file.exists())

    def test_index_read_only_patch(self):
        self.file.write_text("changed\n")
        (self.root / "new").write_bytes(b"\x00\x01")
        self.open()
        for verb in ["discard", "assume", "executable", "untrack"]:
            self.plan("index-" + verb, path="one", error=True)
        patch = self.call("index.patch", paths=["one", "new"])
        data = base64.b64decode(patch["data"])
        self.assertEqual(len(data), patch["size"])
        self.assertIn(b"GIT binary patch", data)
        subprocess.run(["git", "apply", "--cached", "--check"], input=data, cwd=self.root, env=self.env, check=True)
