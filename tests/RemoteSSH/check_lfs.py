"""Exercise real git-lfs against local cache, file transport, and a loopback lock endpoint."""
import base64
import hashlib
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
from pathlib import Path
import shutil
import threading


class LfsTests:
    def require_lfs(self):
        if not shutil.which("git-lfs"):
            self.skipTest("git-lfs is not installed")

    def open_lfs_network(self):
        self.repo = self.s.call("repo.open", path=str(self.root), write=True, network=True)["repoId"]

    def test_lfs_preview_cache_only(self):
        self.open()
        data = b"\x89PNG\x00\xff"
        oid = hashlib.sha256(data).hexdigest()
        location = self.root / ".git/lfs/objects" / oid[:2] / oid[2:4] / oid
        self.assertEqual(self.call("lfs.object", right=oid)["state"], "missing")
        self.assertFalse(location.exists())
        self.assertEqual(self.call("lfs.object", right=oid, action="export")["state"], "missing")
        self.call("lfs.object", right="../outside", error=True)
        location.parent.mkdir(parents=True)
        location.write_bytes(data)
        result = self.call("lfs.object", right=oid)
        self.assertEqual(base64.b64decode(result["data"]), data)
        self.assertEqual(result["size"], len(data))
        exported = self.call("lfs.object", right=oid, action="export")
        self.assertEqual(base64.b64decode(exported["data"]), data)
        location.write_bytes(b"corrupt")
        self.call("lfs.object", right=oid, error=True)
        with location.open("wb") as f:
            f.truncate(8 * 1024 * 1024 + 1)
        self.assertEqual(self.call("lfs.object", right=oid)["state"], "large")
        location.unlink()
        location.symlink_to(self.file)
        self.call("lfs.object", right=oid, error=True)

    def test_lfs_install_patterns_and_staleness(self):
        self.open()
        self.plan("lfs-install", error=True)
        status = self.call("lfs.status")["lfs"]
        self.assertFalse(status["installed"])
        self.assertFalse((self.root / ".git/hooks/pre-push").exists())
        self.open(True)
        if not shutil.which("git-lfs"):
            self.assertNotIn("version", status)
            self.plan("lfs-install", error=True)
            return
        self.assertTrue(status["version"].startswith("git-lfs/"))
        self.git("config", "core.hooksPath", str(Path(self.folder.name) / "outside"))
        self.plan("lfs-install", error=True)
        self.git("config", "--unset", "core.hooksPath")
        plan = self.plan("lfs-install")
        self.assertIn("--local", plan["text"])
        self.apply(plan)
        self.assertTrue(self.call("lfs.status")["lfs"]["installed"])
        self.assertIn("git-lfs", self.git("config", "--local", "filter.lfs.clean"))
        self.assertFalse((Path(self.folder.name) / ".gitconfig").exists())
        self.plan("lfs-track", lfsPattern="../outside", error=True)
        self.plan("lfs-track", lfsPattern="one\n*.zip", error=True)
        self.plan("lfs-track", lfsPattern="*.png", expected="stale", error=True)
        self.apply(self.plan("lfs-track", lfsPattern="*.png"))
        self.assertTrue(self.call("lfs.status", path="abc.png")["lfs"]["filtered"])
        self.assertIn("*.png", self.call("lfs.status")["lfs"]["patterns"])
        attrs = self.root / ".gitattributes"
        plan = self.plan("lfs-untrack", lfsPattern="*.png")
        attrs.write_text(attrs.read_text() + "# other edits\n")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.apply(self.plan("lfs-untrack", lfsPattern="*.png"))
        self.assertFalse(self.call("lfs.status", path="abc.png")["lfs"]["filtered"])
        self.assertIn("# other edits", attrs.read_text())
        self.apply(self.plan("lfs-track", lfsPattern="-字 sample*.zip", lfsFilename=True))
        self.assertTrue(self.call("lfs.status", path="-字 sample*.zip")["lfs"]["filtered"])
        self.assertFalse(self.call("lfs.status", path="-字 sample123.zip")["lfs"]["filtered"])
        escaped = self.call("lfs.status")["lfs"]["patterns"][0]
        self.apply(self.plan("lfs-untrack", lfsPattern=escaped))
        self.assertFalse(self.call("lfs.status", path="-字 sample*.zip")["lfs"]["filtered"])
        attrs.unlink()
        attrs.symlink_to(self.file)
        self.plan("lfs-track", lfsPattern="*.txt", error=True)
        self.assertEqual(self.file.read_text(), "first\n")

    def test_lfs_network_permissions_and_prune(self):
        self.require_lfs()
        self.git("lfs", "install", "--local")
        self.git("remote", "add", "origin", "https://user:secret@example.invalid/repo?secret")
        self.open(True)
        self.call("lfs.locks", target="origin", error=True)
        for action in ("lfs-fetch", "lfs-pull", "lfs-push", "lfs-lock", "lfs-unlock"):
            self.assertEqual(self.plan(action, target="origin", path="one", error=True)["code"], -32601)
        plan = self.plan("lfs-prune")
        oid = hashlib.sha256(b"orphan").hexdigest()
        orphan = self.root / ".git/lfs/objects" / oid[:2] / oid[2:4] / oid
        orphan.parent.mkdir(parents=True)
        orphan.write_bytes(b"orphan")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.assertTrue(orphan.exists())
        self.apply(self.plan("lfs-prune"))
        self.assertFalse(orphan.exists())
        self.git("config", "lfs.pruneverifyremotealways", "true")
        self.plan("lfs-prune", error=True)
        self.open_lfs_network()
        self.plan("lfs-push", target="elsewhere", error=True)
        plan = self.plan("lfs-fetch", target="origin")
        self.assertNotIn("secret", plan["text"])
        self.git("config", "lfs.url", "https://example.invalid/changed")
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)

    def test_lfs_local_file_transfer(self):
        self.require_lfs()
        if not self.git("lfs", "version").startswith("git-lfs/3."):
            self.skipTest("requires standalone file transport in git-lfs 3")
        upstream = Path(self.folder.name) / "upstream.git"
        self.init_repo("main", bare=upstream)
        self.git("remote", "add", "origin", str(upstream))
        self.git("lfs", "install", "--local")
        self.git("lfs", "track", "*.bin")
        path = self.root / "a.bin"
        payload = b"test\0data"
        path.write_bytes(payload)
        self.git("add", ".")
        self.git("commit", "-qm", "pointer")
        self.open_lfs_network()
        self.apply(self.plan("lfs-push", target="origin"))
        oid = hashlib.sha256(payload).hexdigest()
        cache = self.root / ".git/lfs/objects" / oid[:2] / oid[2:4] / oid
        pointer = self.git("show", "HEAD:a.bin") + "\n"
        path.write_text(pointer)
        cache.unlink()
        self.apply(self.plan("lfs-fetch", target="origin"))
        self.assertEqual(cache.read_bytes(), payload)
        self.assertEqual(path.read_text(), pointer)
        self.apply(self.plan("lfs-pull", target="origin"))
        self.assertEqual(path.read_bytes(), payload)

    def test_lfs_verified_ownership_and_lock_identity(self):
        self.require_lfs()
        self.git("lfs", "install", "--local")
        self.git("remote", "add", "origin", "https://example.invalid/test")

        def lock(lock_id, path):
            return {"id": lock_id, "path": path, "owner": {"name": "Example"}, "locked_at": "2025-01-02T03:04:05Z"}

        ours = [lock("2", "another")]
        theirs = [lock("3", "theirs")]
        released = []

        class Endpoint(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                self.reply({"locks": ours + theirs})

            def do_POST(self):
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                if self.path.endswith("/verify"):
                    self.reply({"ours": ours, "theirs": theirs})
                elif self.path.endswith("/unlock"):
                    key = self.path.split("/")[-2]
                    released.append((key, body["force"]))
                    entry = next(x for x in ours + theirs if x["id"] == key)
                    (ours if entry in ours else theirs).remove(entry)
                    self.reply({"lock": entry})
                else:
                    entry = lock("1", body["path"])
                    ours.append(entry)
                    self.reply({"lock": entry})

            def reply(self, response):
                data = json.dumps(response).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/vnd.git-lfs+json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

        server = HTTPServer(("127.0.0.1", 0), Endpoint)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.git("config", "lfs.url", f"http://127.0.0.1:{server.server_port}/lfs")
        self.open_lfs_network()
        self.apply(self.plan("lfs-lock", target="origin", path="one"))
        locks = self.call("lfs.locks", target="origin")["lfsLocks"]
        self.assertEqual({x["id"] for x in locks if x["isMine"]}, {"1", "2"})
        self.plan("lfs-unlock", target="origin", path="theirs", error=True)
        plan = self.plan("lfs-unlock", target="origin", path="one")
        ours[1]["id"] = "4"
        self.assertEqual(self.apply(plan, error=True)["code"], -32010)
        self.assertFalse(released)
        if self.git("lfs", "version").startswith("git-lfs/2."):
            self.plan("lfs-unlock", target="origin", lfsLockIds=["2", "4"], error=True)
            self.assertFalse(released)
            (self.root / "another").write_text("another")
            (self.root / "theirs").write_text("theirs")
            self.plan("lfs-unlock", target="origin", lfsLockIds=["2", "4"], error=True)
            self.assertFalse(released)
            self.git("add", "another", "theirs")
            self.git("commit", "-qm", "add locked files")
        self.apply(self.plan("lfs-unlock", target="origin", lfsLockIds=["2", "4"]))
        self.assertCountEqual(released, [("2", False), ("4", False)])
        self.apply(self.plan("lfs-unlock", target="origin", lfsLockIds=["3"], force=True))
        self.assertEqual(released[-1], ("3", True))
