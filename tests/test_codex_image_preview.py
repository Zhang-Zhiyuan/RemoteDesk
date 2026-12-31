"""Desktop path previews exercise the authenticated panel and read-only SFTP channel."""
import base64
import http.client
import io
import json
from pathlib import Path
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_codex as codex


PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=")
IMAGE = "/home/demo/截图.png"


def attrs(mode=stat.S_IFREG, size=len(PNG), mtime=1):
    return SimpleNamespace(st_mode=mode, st_size=size, st_mtime=mtime)


class Storage:
    def __init__(self, path=IMAGE, contents=PNG):
        self.path = path
        self.info = attrs(size=len(contents))
        self.files = {path: self.info}
        self.stream = io.BytesIO(contents)
        self.stream.stat = Mock(return_value=self.info)
        self.normalize = Mock(return_value=path)
        self.open = Mock(return_value=self.stream)
        self.seen = []

    def lstat(self, path):
        self.seen.append(path)
        return self.files.get(path, attrs(stat.S_IFDIR))


class PreviewTests(unittest.TestCase):
    def test_path_matches_absolute_android_spelling(self):
        self.assertEqual(codex.preview_path(IMAGE), IMAGE)
        win = "/C:/Users/Lee/.codex/generated_images/目录/图 1.PNG"
        self.assertEqual(codex.preview_path(r"c:\Users\Lee\.codex\generated_images\目录\图 1.PNG"), win)
        self.assertEqual(codex.preview_path(win), win)
        for path in ("/D:/dev/图.gif", "/tmp/dollar $'🤔.jpeg", "/tmp/file.WebP"):
            self.assertEqual(codex.preview_path(path), path)

    def test_rejects_urls_traversal_devices_hidden_trees_and_controls(self):
        for path in (None, {}, "relative.png", "//files/p.png", "https://a/x.jpg", "file:///tmp/p.jpg",
                     "~/p.jpg", "/C:/p.jpg:foo.png", "D:/nUl.png", "C:/lpt².jpg", "C:/A~1/x.png",
                     "D:/windows/p.png", "C:/Users/Lee/AppData/p.png", "/proc/a.png", "/DEV/a.png",
                     "/etc/a.png", "/home/.ssh/p.png", "/work/.codex/auth.png", "/home/.git/a.jpg",
                     "/tmp/../p.png", "/a./p.png", "/a /p.png", "/a//b.png", "/a/./p.png", "/a\\b.jpg",
                     "/tmp/%2e%2e/f.png", "/tmp/{x,y}.png", "/tmp/*.jpg", "/tmp/[abc].jpg", "/p.svg",
                     "/a/\u202ex.jpeg", "/a/\x7fx.png", "/a/\u2029p.png", "/a/\ud800x.png", "/tmp/p\n.png",
                     "/" + "a" * 252 + ".jpg", "/a" * 48 + "/pic.png", "/a/" + "x" * 2050 + ".jpg"):
            with self.subTest(path=path):
                self.assertIsNone(codex.preview_path(path))

    def test_checks_parents_and_file_before_and_after_and_opens_only_once(self):
        path = "/C:/Users/Test/截图.png"
        store = Storage(path)
        self.assertEqual((PNG, "image/png"), codex._read_image(store, path))
        self.assertEqual(["/C:/Users", "/C:/Users/Test", path] * 2, store.seen)
        store.open.assert_called_once_with(path, "rb", bufsize=0)
        self.assertTrue(store.stream.closed)

    def test_small_images_need_only_one_data_request_plus_the_eof_check(self):
        for size in (len(PNG), 32768):
            store = Storage(contents=PNG.ljust(size, b"\0"))
            store.stream.read = Mock(wraps=store.stream.read)
            codex._read_image(store, IMAGE)
            self.assertEqual([(size,), (1,)], [call.args for call in store.stream.read.call_args_list])

    @unittest.skipUnless(sys.platform.startswith("linux"), "requires the Linux Paramiko dependency")
    def test_partial_data_replies_fill_only_missing_bytes_and_keep_eof_check(self):
        from paramiko import Message
        contents = PNG + bytes(range(251)) * 500
        store = Storage(contents=contents)
        store.stream.handle = b"file"
        store.stream.read = Mock(wraps=store.stream.read)
        store._async_request, store._read_response = Mock(), Mock()
        def short_batch(client, method, expected, requests):
            return [Message(Message().add_string(contents[int(offset):int(offset) + size - 1]).asbytes())
                    for handle, offset, size in requests]
        with patch("paramiko.SFTPAttributes._from_msg", None), patch.object(codex, "_image_batch", short_batch):
            self.assertEqual((contents, "image/png"), codex._read_image(store, IMAGE))
        self.assertEqual([(32768,), (1,), (1,), (1,), (1,)], [call.args for call in store.stream.read.call_args_list])
        self.assertEqual(["/home", "/home/demo", IMAGE] * 2, store.seen)

    @unittest.skipUnless(sys.platform.startswith("linux"), "requires the Linux Paramiko dependency")
    def test_only_closed_file_recheck_batches_metadata_and_preserves_reply_order(self):
        from paramiko import Message
        from paramiko.sftp import CMD_ATTRS, CMD_LSTAT

        path = "/C:/" + "目录/" * 34 + "图.png"
        for changed in (None, 7, 34):
            store = Storage(path)
            queued, depths = [], []

            def request(receiver, kind, name):
                self.assertTrue(store.stream.closed)
                self.assertEqual(kind, CMD_LSTAT)
                self.assertEqual(name.decode(), store.seen[len(depths)])
                seq = len(depths)
                queued.append((receiver, seq))
                depths.append(len(queued))
                return seq

            def reply():
                receiver, seq = queued.pop()
                mode = stat.S_IFLNK if changed == seq else stat.S_IFREG if seq == 34 else stat.S_IFDIR
                data = Message().add_int(13).add_int64(len(PNG)).add_int(mode).add_int(1).add_int(1)
                receiver._async_response(CMD_ATTRS, Message(data.asbytes()), seq)

            store._async_request, store._read_response = request, reply
            if changed is not None:
                with self.assertRaises(codex.PreviewError):
                    codex._read_image(store, path)
            else:
                self.assertEqual((PNG, "image/png"), codex._read_image(store, path))
                self.assertEqual(35, len(depths))
                self.assertEqual(16, max(depths))
            self.assertEqual(35, len(store.seen))
            store.open.assert_called_once()

    def test_rejects_redirects_special_files_and_oversize_before_open(self):
        for target, info in (("/home", attrs(stat.S_IFLNK)), ("/home/demo", attrs(stat.S_IFLNK)),
                             (IMAGE, attrs(stat.S_IFLNK)), (IMAGE, attrs(stat.S_IFIFO)),
                             (IMAGE, attrs(None)), (IMAGE, attrs(size=None)), (IMAGE, attrs(size=15)),
                             (IMAGE, attrs(size=codex.MAX_PREVIEW + 1)), (IMAGE, None)):
            store = Storage()
            if info:
                store.files[target] = info
            else:
                store.normalize.return_value = "/other/file.png"
            with self.subTest(target=target, info=info), self.assertRaises(codex.PreviewError):
                codex._read_image(store, IMAGE)
            store.open.assert_not_called()

    def test_changed_or_incomplete_content_is_discarded(self):
        for case in ("handle-link", "replaced", "larger", "shorter", "redirected"):
            store = Storage()
            if case == "handle-link":
                store.stream.stat.return_value = attrs(stat.S_IFLNK)
            elif case == "replaced":
                store.stream.stat.return_value = attrs(mtime=2)
            elif case == "larger":
                store.info.st_size -= 1
            elif case == "shorter":
                store.info.st_size += 1
            else:
                store.normalize.side_effect = [IMAGE, "/other/file.png"]
            with self.subTest(case=case), self.assertRaises(codex.PreviewError):
                codex._read_image(store, IMAGE)
            self.assertTrue(store.stream.closed)

    def test_extension_must_match_raster_header(self):
        for ext, header, mime in (("jpg", b"\xff\xd8\xff", "image/jpeg"), ("JPEG", b"\xff\xd8\xff", "image/jpeg"),
                                  ("gif", b"GIF87a", "image/gif"), ("GIF", b"GIF89a", "image/gif"),
                                  ("webp", b"RIFF....WEBPVP8 ", "image/webp"),
                                  ("WebP", b"RIFF....WEBPVP8L", "image/webp"),
                                  ("webp", b"RIFF....WEBPVP8X", "image/webp")):
            path = "/file." + ext
            data = header.ljust(16, b"\x00")
            self.assertEqual((data, mime), codex._read_image(Storage(path, data), path))
            with self.subTest(ext=ext), self.assertRaises(codex.PreviewError):
                codex._read_image(Storage(path, PNG), path)

    def test_timeout_and_abort_cover_sftp_startup_and_reads(self):
        left, right = socket.socketpair()
        with left, right:
            channel = codex._PreviewChannel(left, lambda: False)
            with self.assertRaises(codex.PreviewError) as error:
                channel.send(b"cancelled")
            self.assertEqual(410, error.exception.status)
            with self.assertRaises(codex.PreviewError) as error:
                channel.recv(4)
            self.assertEqual(410, error.exception.status)
            channel.active = lambda: True
            channel.deadline = 0
            with self.assertRaises(codex.PreviewError) as error:
                channel.recv(4)
            self.assertEqual(504, error.exception.status)
            right.sendall(b"data")
            channel = codex._PreviewChannel(left, Mock(side_effect=[True, False]))
            with self.assertRaises(codex.PreviewError) as error:
                channel.recv(4)
            self.assertEqual(410, error.exception.status)
            right.sendall(b"late")
            channel = codex._PreviewChannel(left, lambda: True)
            with patch.object(codex.time, "monotonic", side_effect=[channel.deadline - .01, channel.deadline + .01]):
                with self.assertRaises(codex.PreviewError) as error:
                    channel.recv(4)
                self.assertEqual(504, error.exception.status)

    @unittest.skipUnless(sys.platform.startswith("linux"), "requires Linux SSH control socket support")
    def test_private_master_is_discarded_and_not_reused_on_reconnect(self):
        command = ["ssh", "-T", "--", "host", codex.UNKNOWN_SYSTEM_COMMAND]
        with patch("subprocess.Popen") as launch, patch("threading.Thread"):
            panel = codex.Panel(command, "fixture")
            self.addCleanup(panel.detach)
            root = Path(panel.control).parent
            self.assertEqual(0o700, stat.S_IMODE(root.stat().st_mode))
            self.assertEqual(["ssh", "-M", "-S", panel.control, "-o", "ControlPersist=no", *command[1:]],
                             launch.call_args.args[0])
            panel.initialized = True
            panel.read_batch(0)
            panel.end("lost", retryable=True)
            self.assertFalse(root.exists())
            again = panel.reconnect()
            self.addCleanup(again.detach)
            self.assertNotEqual(panel.control, again.control)
            self.assertIn("BatchMode=yes", launch.call_args.args[0])
            self.assertIn("StrictHostKeyChecking=yes", launch.call_args.args[0])
            again.detach()
            self.assertFalse(Path(again.control).parent.exists())

    @unittest.skipUnless(sys.platform.startswith("linux") and Path("/usr/lib/openssh/sftp-server").exists(),
                         "requires the local OpenSSH SFTP server")
    def test_real_subsystem_pipelines_boundary_sizes_without_a_login_or_server(self):
        # Feed the same socket adapter to OpenSSH's read-only local subsystem.
        popen = subprocess.Popen
        def subsystem(command, **kwargs):
            self.assertNotIn(path, command)
            self.assertIn("ProxyCommand=/bin/false", command)
            self.assertEqual("sftp", command[-1])
            return popen(["/usr/lib/openssh/sftp-server", "-R"], **kwargs)
        with tempfile.TemporaryDirectory(dir="/tmp") as directory, patch("subprocess.Popen", subsystem), \
                patch("paramiko.SFTPFile.prefetch", side_effect=AssertionError("worker may outlive the SSH channel")):
            path = directory + "/图片 $';.png"
            for size in (len(PNG), 32785, 524313, codex.MAX_PREVIEW):
                data = PNG.ljust(size, b"\x00")
                Path(path).write_bytes(data)
                self.assertEqual((data, "image/png"), codex._sftp_preview("ssh", "unused", path, lambda: True))
            link = directory + "/link.png"
            Path(link).symlink_to(path)
            with self.assertRaises(codex.PreviewError):
                codex._sftp_preview("ssh", "unused", link, lambda: True)
            with self.assertRaises(codex.PreviewError) as error:
                codex._sftp_preview("ssh", "unused", directory + "/missing.png", lambda: True)
            self.assertEqual(422, error.exception.status)


class PanelImageTests(unittest.TestCase):
    def setUp(self):
        self.panel = panel = codex.Panel.__new__(codex.Panel)
        panel.token = "local"
        panel.accept = "session"
        panel.claimed = panel.initialized = True
        panel.detached = panel.closed = False
        panel.command = ["ssh"]
        panel.master = object()
        panel.control = "/tmp/fixture"
        panel.preview_lock = threading.Lock()
        reader = patch.object(codex, "_sftp_preview", return_value=(PNG, "image/png"))
        self.reader = reader.start()
        self.addCleanup(reader.stop)

    def request(self, raw=b'{"path":"/image.png"}', expected=200, **headers):
        handler = codex.Handler.__new__(codex.Handler)
        handler.server = SimpleNamespace(authority="localhost", panel=self.panel)
        handler.request_version = "HTTP/1.1"
        handler.path = "/api/image-preview"
        handler.requestline = "POST /api/image-preview HTTP/1.1"
        handler.headers = http.client.HTTPMessage()
        fields = {"Host": "localhost", "Origin": "http://localhost", "Authorization": "Bearer local",
                  "X-RemoteDesk-Session": "session", "Content-Type": "application/json", "Content-Length": str(len(raw))}
        for name, value in (fields | headers).items():
            if value is not None:
                handler.headers[name] = value
        handler.rfile = io.BytesIO(raw)
        handler.wfile = io.BytesIO()
        handler.connection, peer = socket.socketpair()
        with handler.connection, peer:
            handler.do_POST()
        header, data = handler.wfile.getvalue().split(b"\r\n\r\n", 1)
        self.assertIn(f" {expected} ".encode(), header)
        return header, data

    def test_requires_origin_token_and_this_login_even_on_first_connection(self):
        self.request(expected=403, Origin="https://other.invalid")
        self.request(expected=403, Authorization="Bearer invalid")
        self.request(expected=409, **{"X-RemoteDesk-Session": None})
        self.request(expected=409, **{"X-RemoteDesk-Session": "old"})
        self.panel.claimed = False
        self.request(expected=409)
        self.reader.assert_not_called()

    def test_no_ambiguous_json_or_queued_work(self):
        for body in (b'{}', b'null', b'{"path":"relative.jpg"}', b'{"path":"/a.png","path":"/b.png"}',
                     b'{"path":"/a.png","host":"elsewhere"}'):
            self.request(body, 400)
        with self.panel.preview_lock:
            self.request(expected=409)
        self.panel.closed = True
        self.request(expected=410)
        self.reader.assert_not_called()

    def test_binary_response_is_not_cacheable_and_does_not_expose_sftp_errors(self):
        self.reader.side_effect = PermissionError("denied: secret path and account")
        _, error = self.request(expected=502)
        self.assertNotIn("secret", json.loads(error)["error"])
        self.reader.side_effect = None
        header, data = self.request()
        self.assertEqual(PNG, data)
        for line in (b"Content-Type: image/png", b"Cache-Control: no-store", b"X-Content-Type-Options: nosniff"):
            self.assertIn(line, header.split(b"\r\n"))

    def test_browser_closure_during_read_discards_the_bytes(self):
        def close(*args):
            self.panel.detached = True
            return PNG, "image/png"
        self.reader.side_effect = close
        _, data = self.request(expected=410)
        self.assertNotIn(PNG, data)
