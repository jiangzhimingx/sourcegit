"""Read-only remote media, history and statistics through the real server protocol."""
import base64
import os
from pathlib import Path
import subprocess


class MediaTests:
    def test_media_binary_sources_and_patch(self):
        name = "-picture 空\t[*].png"
        path = self.root / name
        original = b"\x89PNG\r\n\x1a\n\0\xff"
        path.write_bytes(original)
        self.git("add", "--", name)
        self.git("commit", "-qm", "picture")
        tip = self.git("rev-parse", "HEAD")
        path.write_bytes(original + b"index")
        self.git("add", "--", name)
        path.write_bytes(original + b"worktree")
        self.open()
        for options, suffix in [({"right": tip}, b""), ({"staged": True}, b"index"), ({}, b"worktree")]:
            reply = self.call("media.read", path=name, **options)
            self.assertEqual(base64.b64decode(reply["data"], validate=True), original + suffix)
            self.assertEqual(reply["size"], len(original + suffix))
            size = self.call("media.read", path=name, action="size", **options)
            self.assertEqual(size["size"], reply["size"])
            self.assertIsNone(size.get("data"))
        self.assertEqual(self.call("media.blame", right=tip, path=name)["state"], "binary")
        reply = self.call("media.patch", left=self.a, right=tip, paths=[name])
        patch = base64.b64decode(reply["data"], validate=True)
        self.assertIn(b"GIT binary patch", patch)
        self.assertEqual(len(patch), reply["size"])
        subprocess.run(["git", "apply", "--check", "-"], input=patch, check=True, cwd=self.root.parent, env=self.env)
        self.assertIn(b"GIT binary patch", base64.b64decode(self.call("media.patch", left=tip, right="", paths=[name])["data"]))
        self.assertEqual(path.read_bytes(), original + b"worktree")

    def test_media_rejects_unsafe_and_out_of_scope_paths(self):
        outside = Path(self.folder.name) / "outside"
        outside.mkdir()
        secret = outside / "file"
        secret.write_text("outside content")
        (self.root / "link").symlink_to(secret)
        (self.root / "alias").symlink_to(outside)
        (self.root / ".gitignore").write_text("ignored\n")
        (self.root / "ignored").write_text("ignored content")
        os.mkfifo(self.root / "fifo")
        self.open()
        for path in ["../outside/file", str(secret), ".git/config", "link", "alias/file", "ignored", "fifo"]:
            self.call("media.read", path=path, error=True)
        self.call("media.read", path="one", right="--help", error=True)
        self.call("media.read", path="one", right=self.a, staged=True, error=True)
        self.call("media.patch", right=self.a, paths=["../outside/file"], error=True)
        self.call("media.blame", path="one", right="HEAD", error=True)
        self.call("media.run", error=True)

    def test_media_limits_and_chunks(self):
        path = self.root / "large"
        with path.open("wb") as output:
            output.truncate(8 * 1024 * 1024 + 1)
        self.open()
        preview = self.call("media.read", path=path.name)
        self.assertEqual(preview["size"], path.stat().st_size)
        self.assertIsNone(preview.get("data"))
        export = self.call("media.read", path=path.name, action="export")
        self.assertEqual(base64.b64decode(export["data"], validate=True), path.read_bytes())
        with path.open("wb") as output:
            output.truncate(32 * 1024 * 1024 + 1)
        self.assertEqual(self.call("media.read", path=path.name, action="export", error=True)["code"], -32030)
        self.assertEqual(self.call("media.read", path="one")["size"], 6)

    def test_media_blame_rename_and_whitespace(self):
        name = 'notes 空\t"quoted"\nline'
        self.git("mv", "one", name)
        self.git("commit", "-qm", "rename")
        renamed = self.git("rev-parse", "HEAD")
        (self.root / name).write_text("first  \nsecond\nthird\n")
        self.git("commit", "-qam", "new lines")
        tip = self.git("rev-parse", "HEAD")
        self.open()
        reply = self.call("media.blame", right=tip, path=name, ignoreWhitespace=True)
        self.assertEqual(reply["text"], "first  \nsecond\nthird")
        self.assertEqual([(g["oid"], g["path"], g["lines"]) for g in reply["blame"]],
                         [(self.a, "one", 1), (tip, name, 2)])
        self.assertEqual([v["oid"] for v in reply["versions"]], [tip, renamed])
        previous = self.call("media.blame", right=renamed, path=name)
        self.assertEqual(previous["versions"][1]["change"]["path"], "one")
        self.assertEqual(previous["text"], "first")
        self.assertEqual(self.call("media.blame", right=tip, path=name)["blame"][0]["oid"], tip)

    def test_media_module_is_revision_only(self):
        name, _ = self.module_fixture()
        self.open()
        blob = self.call("media.read", module=name, path="one", right=self.a)
        self.assertEqual(base64.b64decode(blob["data"], validate=True), b"first\n")
        self.call("media.read", module=name, path="one", error=True)
        self.call("media.read", module=name, path="one", staged=True, error=True)

    def test_media_signature_requires_network_permission(self):
        self.open()
        self.call("media.signature", right=self.a, error=True)
        self.repo = self.s.call("repo.open", path=str(self.root), write=True, network=True)["repoId"]
        self.assertEqual(self.call("media.signature", right=self.a)["signature"]["status"], "N")
        self.call("media.signature", right="HEAD", error=True)

    def test_media_statistics_and_containing_refs(self):
        self.git("tag", "root", self.a)
        self.git("branch", "side", self.a)
        self.file.write_text("second\n")
        self.git("commit", "-qam", "next")
        tip = self.git("rev-parse", "HEAD")
        self.open()
        self.assertEqual(self.call("media.contains", right=tip)["refNames"], ["refs/heads/main"])
        self.assertEqual(set(self.call("media.contains", right=self.a)["refNames"]),
                         {"refs/tags/root", "refs/heads/main", "refs/heads/side"})
        events = self.call("media.activity")["activity"]
        self.assertEqual(len(events), 2)
        self.assertEqual(events[0]["author"], "Example")
        self.assertEqual(events[0]["email"], "demo@example.invalid")
        self.assertEqual(self.call("media.activity", right=self.a)["activity"], events[1:])
        self.assertEqual(self.call("media.activity", offset=1)["activity"], events[1:])
        self.call("media.activity", offset=-1, error=True)
        self.call("media.activity", right="--all", error=True)
