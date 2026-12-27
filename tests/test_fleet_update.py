import asyncio
import base64
import datetime
import hashlib
import io
import json
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
from unittest import mock

from cryptography import x509
from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa, padding
from cryptography.x509.oid import NameOID

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / "scripts/linux"), str(ROOT / "scripts/relay")]
import remotedesk_linux_update as update
import remotedesk_linux_relay as client
import remotedesk_relay_server as server


@unittest.skipUnless(sys.platform.startswith("linux"), "native publisher and portable installation")
class FleetTests(unittest.IsolatedAsyncioTestCase):
    @classmethod
    def setUpClass(cls):
        cls.key = rsa.generate_private_key(public_exponent=65537, key_size=4096)
        name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "Isolated update fixture")])
        now = datetime.datetime.now(datetime.timezone.utc)
        cls.cert = (x509.CertificateBuilder().issuer_name(name).subject_name(name).public_key(cls.key.public_key())
                    .serial_number(1).not_valid_before(now).not_valid_after(now + datetime.timedelta(days=1))
                    .sign(cls.key, hashes.SHA256()).public_bytes(serialization.Encoding.DER))

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.channel = self.root / "updates"

    def release(self, version, *, overrides=None):
        manifest, blob = {}, {}
        for platform in sorted(server.UPDATE_PLATFORMS):
            data = (overrides or {}).get(platform, (platform + version).encode() * 2000)
            sha = hashlib.sha256(data).hexdigest()
            fields = ["RemoteDesk/fleet/v1", version, "20261120000000", platform, str(len(data)), sha]
            signature = self.key.sign("\n".join(fields).encode(), padding.PKCS1v15(), hashes.SHA256())
            manifest[platform] = dict(version=version, platform=platform, build=fields[2], size=len(data),
                                      sha256=sha, signature=base64.b64encode(signature).decode())
            blob[platform] = data
        raw = json.dumps(dict(tickets=manifest)).encode()
        return manifest, blob, len(raw).to_bytes(4, "big") + raw + b"".join(blob.values())

    def test_publication_is_atomic_cleanup_is_scoped_and_tickets_are_bound(self):
        first, _, stream = self.release("1.0.55")
        server.publish_updates(self.channel, io.BytesIO(stream))
        preserved = self.channel / "operator-notes.txt"
        preserved.write_text("keep")
        unrelated_bin = self.channel / ("f" * 64 + ".bin")
        unrelated_bin.write_bytes(b"not a RemoteDesk release")
        original = (self.channel / "current.json").read_bytes()
        second, _, stream = self.release("1.0.56")
        for bad in (stream[:-1], stream[:-1] + bytes([stream[-1] ^ 1])):
            with self.assertRaises(ValueError):
                server.publish_updates(self.channel, io.BytesIO(bad))
            self.assertEqual(original, (self.channel / "current.json").read_bytes())
            self.assertTrue(all((self.channel / (t["sha256"] + ".bin")).is_file() for t in first.values()))
        server.publish_updates(self.channel, io.BytesIO(stream))
        server.publish_updates(self.channel, io.BytesIO(stream))
        self.assertEqual("keep", preserved.read_text())
        self.assertEqual({t["sha256"] + ".bin" for t in second.values()} | {unrelated_bin.name},
                         {p.name for p in self.channel.glob("*.bin")})
        ticket = second["linux-python"]
        update.verify(ticket, "linux-python", "1.0.55", self.cert)
        for field, value in [("version", "1.0.57"), ("build", "20261120000001"), ("sha256", "0" * 64), ("size", 2)]:
            with self.assertRaises(InvalidSignature):
                update.verify(dict(ticket, **{field: value}), "linux-python", "1.0.55", self.cert)
        for platform, version in [("win-x64", "1.0.55"), ("linux-python", "1.0.56"), ("linux-python", "2.0.0")]:
            with self.assertRaises(ValueError):
                update.verify(ticket, platform, version, self.cert)

    def package_peer(self, ticket):
        hello = json.dumps(dict(version=1, token="a" * 64, role="update-package",
                                updatePlatform=ticket["platform"], sha256=ticket["sha256"])).encode()
        reader = asyncio.StreamReader()
        reader.feed_data(len(hello).to_bytes(4, "big") + hello)
        writer = mock.Mock(spec=asyncio.StreamWriter)
        writer.get_extra_info.return_value = None
        return reader, writer

    def package_reply(self, writer):
        wire = b"".join(call.args[0] for call in writer.write.call_args_list)
        end = 4 + int.from_bytes(wire[:4], "big")
        return json.loads(wire[4:end]), wire[end:]

    async def test_download_remains_busy_until_receiver_finishes_even_after_another_disconnects(self):
        import fcntl
        import os
        tickets, _, data = self.release("1.0.55")
        server.publish_updates(self.channel, io.BytesIO(data))
        relay = server.RelayServer(dict(access_token="a" * 64, cert_file=str(self.root / "cert"),
                                        key_file="unused"), deployment_dir=self.root)
        gate = os.open(self.root, os.O_RDONLY | os.O_DIRECTORY)
        self.addCleanup(os.close, gate)

        async def busy():
            reader = asyncio.StreamReader()
            body = json.dumps(dict(version=1, token="a" * 64, role="health")).encode()
            reader.feed_data(len(body).to_bytes(4, "big") + body)
            writer = mock.Mock(spec=asyncio.StreamWriter)
            writer.get_extra_info.return_value = None
            await relay.handle_connection(reader, writer)
            reply = self.package_reply(writer)[0]
            self.assertEqual(int(reply["busy"]), reply["activity"]["downloads"])
            return reply["busy"]

        async def download():
            reader, writer = self.package_peer(tickets["linux-python"])
            ready = asyncio.Event()
            original_read = reader.read

            async def finish(count):
                ready.set()
                return await original_read(count)

            reader.read = finish
            task = asyncio.create_task(relay.handle_connection(reader, writer))
            self.addCleanup(reader.feed_eof)
            await asyncio.wait_for(ready.wait(), 3)
            return task, reader

        first, _ = await download()
        last, reader = await download()
        first.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await first
        self.assertTrue(await busy())
        with self.assertRaises(BlockingIOError):
            fcntl.flock(gate, fcntl.LOCK_EX | fcntl.LOCK_NB)
        reader.feed_eof()
        await asyncio.wait_for(last, 3)
        self.assertFalse(await busy())
        fcntl.flock(gate, fcntl.LOCK_EX | fcntl.LOCK_NB)

    def test_upgrading_does_not_report_device_offline_or_echo_untrusted_errors(self):
        with self.assertRaisesRegex(ConnectionError, "^中继正在升级，请稍后重试。$"):
            client.ensure_success(dict(ok=False, code="relay-upgrading", error="do not echo"))

    async def test_package_reserves_one_small_slot_until_receiver_closes(self):
        limit = 1024 * 1024
        tickets, files, data = self.release("1.0.55", overrides={
            "linux-python": b"s" * limit, "linux-amd64": b"L" * (limit + 1)})
        server.publish_updates(self.channel, io.BytesIO(data))
        relay = server.RelayServer(dict(access_token="a" * 64, cert_file=str(self.root / "cert"), key_file="unused"))

        async def assert_busy(platform):
            reader, writer = self.package_peer(tickets[platform])
            reader.feed_eof()
            await asyncio.wait_for(relay.handle_connection(reader, writer), 2)
            reply, body = self.package_reply(writer)
            self.assertFalse(reply["ok"])
            self.assertEqual("update-busy", reply["code"])
            self.assertEqual(b"", body)

        async with relay.updates.slots, relay.updates.slots, relay.updates.slots:
            await assert_busy("linux-amd64")
            reader, writer = self.package_peer(tickets["linux-python"])
            waiting = asyncio.Event()
            original_read = reader.read

            async def wait_for_close(count):
                self.assertEqual(1, count)
                waiting.set()
                return await original_read(count)

            reader.read = wait_for_close
            task = asyncio.create_task(relay.handle_connection(reader, writer))
            try:
                await asyncio.wait_for(waiting.wait(), 2)
                writer.close.assert_not_called()
                self.assertTrue(relay.updates.small_slot.locked())
                await assert_busy("linux-python")
            finally:
                reader.feed_eof()
                await asyncio.wait_for(task, 2)
            writer.close.assert_called_once()
            self.assertFalse(relay.updates.small_slot.locked())
            self.assertEqual(({"ok": True, "size": limit}, files["linux-python"]), self.package_reply(writer))

    async def test_package_finish_timeout_keeps_exact_body_and_releases_slot(self):
        tickets, files, data = self.release("1.0.55")
        server.publish_updates(self.channel, io.BytesIO(data))
        relay = server.RelayServer(dict(access_token="a" * 64, cert_file=str(self.root / "cert"), key_file="unused"))
        reader, writer = self.package_peer(tickets["linux-python"])
        async with relay.updates.slots, relay.updates.slots, relay.updates.small_slot:
            with mock.patch.object(server, "UPDATE_FINISH_TIMEOUT_SECONDS", 0.01):
                await asyncio.wait_for(relay.handle_connection(reader, writer), 2)
            self.assertFalse(relay.updates.slots.locked())
        writer.close.assert_called_once()
        body = files["linux-python"]
        self.assertEqual(({"ok": True, "size": len(body)}, body), self.package_reply(writer))

    async def test_package_drain_failure_ends_binary_stream_without_json(self):
        tickets, files, data = self.release("1.0.55", overrides={"linux-python": b"x" * 300000})
        server.publish_updates(self.channel, io.BytesIO(data))
        relay = server.RelayServer(dict(access_token="a" * 64, cert_file=str(self.root / "cert"), key_file="unused"))
        for exc in (asyncio.TimeoutError(), OSError("interrupted")):
            with self.subTest(error=type(exc).__name__):
                reader, writer = self.package_peer(tickets["linux-python"])
                reader.feed_eof()
                # Header succeeds, then drain fails after the first binary chunk.
                writer.drain.side_effect = [None, exc, None]
                await asyncio.wait_for(relay.handle_connection(reader, writer), 2)
                writer.close.assert_called_once()
                reply, body = self.package_reply(writer)
                self.assertEqual({"ok": True, "size": len(files["linux-python"])}, reply)
                self.assertTrue(0 < len(body) < reply["size"])
                self.assertEqual(files["linux-python"][:len(body)], body)

    async def test_online_trigger_offline_catchup_and_bounded_download(self):
        tickets, files, data = self.release("1.0.55")
        relay = server.RelayServer(dict(access_token="a" * 64, cert_file=str(self.root / "cert"), key_file="unused"))
        listener = await asyncio.start_server(relay.handle_connection, "127.0.0.1", 0)
        port = listener.sockets[0].getsockname()[1]
        options = client.RelayOptions("127.0.0.1", port, "a" * 64, "B" * 64, "12345678-1234-4123-8123-123456789012")
        async def dial(_options):
            return await asyncio.open_connection("127.0.0.1", port)
        writers = []
        async def request(role, **fields):
            reader, writer = await dial(options)
            writers.append(writer)
            reply = await client.hello(reader, writer, options, role, **fields)
            return reader, writer, reply
        host = dict(updatePlatform="linux-python", appVersion="1.0.54", deviceId=options.device_id)
        try:
            android = dict(updatePlatform="android", appVersion="1.0.54")
            _, _, empty = await request("update-check", **android)
            self.assertEqual({"ok": True, "updatePlatform": "android", "versions": {}}, empty)
            reader, reporting, initial = await request("host-control", **host)
            self.assertNotIn("update", initial)
            server.publish_updates(self.channel, io.BytesIO(data))
            with mock.patch.object(relay, "_write_host", wraps=relay._write_host) as notify:
                _, _, viewer_check = await request("update-check", **android)
                self.assertEqual({"ok": True, "updatePlatform": "android", "versions": {"android": "1.0.55"},
                                  "update": tickets["android"]}, viewer_check)
                for installed in ("1.0.55", "1.0.56"):
                    _, _, current = await request("update-check", **dict(android, appVersion=installed))
                    self.assertNotIn("update", current)
                    self.assertEqual({"android": "1.0.55"}, current["versions"])
                for bad in ({"updatePlatform": "android"}, dict(android, appVersion="1.0"), dict(android, updatePlatform=[])):
                    with self.assertRaises(ConnectionError):
                        await request("update-check", **bad)
                notify.assert_not_called()
                self.assertEqual([options.device_id], list(relay.hosts))
            package, _, metadata = await request("update-package", updatePlatform="android", sha256=tickets["android"]["sha256"])
            self.assertEqual(files["android"], await package.readexactly(metadata["size"]))
            _, _, check = await request("update-check")
            self.assertEqual(1, check["notified"])
            self.assertEqual(tickets["linux-python"], (await client.read_json(reader))["update"])
            with mock.patch.object(client, "connect_tls", side_effect=dial):
                for report, expected in (
                    ({"stage": "capacity", "target": "1.0.55"}, "中继下载繁忙 · 等待自动重试"),
                    ({"stage": "viewing", "target": "1.0.55"}, "已暂缓 · 正在控制其他设备"),
                    ({"stage": "download", "percent": 42, "target": "1.0.55", "error": "private"}, "下载中 42%"),
                    ({"stage": "download", "percent": True, "target": "1.0.55"}, "下载中"),
                    ({"stage": [], "target": "1.0.55"}, "有新版 · 等待设备上报"),
                    ({"stage": "private", "target": "1.0.55"}, "有新版 · 等待设备上报"),
                    ({"stage": "failed", "target": "1.0.54"}, "有新版 · 等待设备上报"),
                ):
                    await client.write_json(reporting, dict(type="heartbeat", updateStatus=report))
                    self.assertEqual("heartbeat", (await client.read_json(reader))["type"])
                    info = (await client.list_devices_async(options, updates=True))[0]
                    self.assertEqual(("1.0.54", "1.0.55", expected), info["updateColumns"])
                    _, _, page = await request("directory", pageSize=16, updateStatus=True)
                    self.assertNotIn("private", json.dumps(page))
                _, _, legacy = await request("directory", pageSize=16)
                self.assertNotIn("updateStatus", legacy["devices"][0])
            _, _, rejoined = await request("host-control", **host)
            self.assertEqual(tickets["linux-python"], rejoined["update"])
            _, _, up_to_date = await request("host-control", **dict(host, appVersion="1.0.55"))
            self.assertNotIn("update", up_to_date)
            with mock.patch.object(client, "connect_tls", dial):
                output = self.root / "download"
                changes = []
                await update.download(options, tickets["linux-python"], output, lambda *args: changes.append(args))
                self.assertEqual(("download", 0), changes[0])
                self.assertEqual([("download", 100), ("verify",)], changes[-2:])
                self.assertEqual(files["linux-python"], output.read_bytes())
                payload = self.channel / (tickets["linux-python"]["sha256"] + ".bin")
                payload.write_bytes(b"x" * payload.stat().st_size)
                with self.assertRaises(ValueError):
                    await update.download(options, tickets["linux-python"], self.root / "bad")
        finally:
            for writer in writers:
                writer.close()
            listener.close()
            await relay.shutdown()
            await listener.wait_closed()

    def test_linux_busy_package_is_distinct_from_interrupted_download(self):
        tickets, _, _ = self.release("1.0.55")
        options = client.RelayOptions("127.0.0.1", 1, "a" * 64, "B" * 64, "12345678-1234-4123-8123-123456789012")
        (self.root / "fleet-publisher.cer").write_bytes(self.cert)
        legacy = "更新下载繁忙，请稍后重试。"

        async def dial(_options):
            reader = asyncio.StreamReader()
            header = json.dumps(response).encode()
            reader.feed_data(len(header).to_bytes(4, "big") + header)
            reader.feed_eof()
            return reader, mock.Mock(spec=asyncio.StreamWriter)

        with mock.patch.object(update, "APP", self.root), mock.patch.object(tempfile, "tempdir", str(self.root)), \
                mock.patch.object(update, "installed", return_value=("linux-python", "1.0.54")), \
                mock.patch.object(client, "connect_tls", side_effect=dial), \
                mock.patch.object(update, "install_portable") as install:
            for response, expected in (
                    (dict(ok=False, code="update-busy"), client.UpdateDownloadBusy),
                    (dict(ok=False, code="relay-upgrading"), client.UpdateDownloadBusy),
                    (dict(ok=False, error=legacy), client.UpdateDownloadBusy),
                    (dict(ok=False, code="other", error=legacy), update.DownloadInterrupted)):
                with self.subTest(response=response), self.assertRaises(expected):
                    update.apply(options, tickets["linux-python"], lambda: True)
                self.assertEqual([], list(self.root.glob("remotedesk-update-*")))
            install.assert_not_called()

    def test_interrupted_download_discards_partial_package_and_rechecks_ticket(self):
        tickets, files, _ = self.release("1.0.55")
        ticket, body = tickets["linux-python"], files["linux-python"]
        options = client.RelayOptions("127.0.0.1", 1, "a" * 64, "B" * 64, "12345678-1234-4123-8123-123456789012")
        (self.root / "fleet-publisher.cer").write_bytes(self.cert)
        replies = iter([body[:37], asyncio.TimeoutError(), ConnectionResetError(), client.RelayIdentityError(),
                        b"!" * len(body), body])

        async def dial(_options):
            response = next(replies)
            if isinstance(response, Exception):
                raise response
            reader = asyncio.StreamReader()
            header = json.dumps(dict(ok=True, size=len(body))).encode()
            reader.feed_data(len(header).to_bytes(4, "big") + header + response)
            reader.feed_eof()
            return reader, mock.Mock(spec=asyncio.StreamWriter)

        def apply(offer):
            return update.apply(options, offer, lambda: True)

        with mock.patch.object(update, "APP", self.root), mock.patch.object(tempfile, "tempdir", str(self.root)), \
                mock.patch.object(update, "installed", return_value=("linux-python", "1.0.54")), \
                mock.patch.object(client, "connect_tls", side_effect=dial) as connect, \
                mock.patch.object(update, "install_portable", side_effect=lambda path, *_: path.read_bytes()) as install:
            for reason in (EOFError, asyncio.TimeoutError, ConnectionResetError):
                with self.assertRaises(update.DownloadInterrupted) as failure:
                    apply(ticket)
                self.assertIsInstance(failure.exception.__cause__, reason)
                self.assertEqual([], list(self.root.glob("remotedesk-update-*")))
            with self.assertRaises(InvalidSignature):
                apply(dict(ticket, version="1.0.56"))
            self.assertEqual(3, connect.await_count)
            with self.assertRaises(client.RelayIdentityError):
                apply(ticket)
            with self.assertRaisesRegex(ValueError, "SHA-256"):
                apply(ticket)
            install.assert_not_called()
            self.assertEqual(body, apply(ticket))
            install.assert_called_once()

    def test_portable_restart_health_failure_and_busy_preserve_old_app(self):
        def make(path, version, healthy=True):
            app = path / "app"
            app.mkdir(parents=True)
            (app / "fleet-version").write_text(version)
            (app / "fleet-publisher.cer").write_bytes(self.cert)
            launcher = path / "remotedesk-linux-app"
            launcher.write_text("#!/bin/sh\nexit " + ("0" if healthy else "1") + "\n")
            launcher.chmod(0o755)
            (app / "fleet-files.json").write_text(json.dumps(update.tree_inventory(path)))
        current = self.root / "installed"
        make(current, "1.0.54")
        for i, (healthy, idle) in enumerate([(False, True), (True, False), (True, True)]):
            folder = self.root / str(i)
            make(folder, "1.0.55", healthy)
            package = self.root / f"{i}.tgz"
            with tarfile.open(package, "w:gz") as archive:
                archive.add(folder, arcname=".")
            args = (package, {"platform": "linux-python", "version": "1.0.55"}, lambda: idle, current / "app")
            if not (healthy and idle):
                with self.assertRaises((update.subprocess.CalledProcessError, BlockingIOError)):
                    update.install_portable(*args)
                self.assertEqual("1.0.54", update.installed(current / "app")[1])
                continue
            extra = current / "my-notes"
            extra.write_text("keep")
            with self.assertRaises(ValueError):
                update.install_portable(*args)
            self.assertEqual("keep", extra.read_text())
            extra.unlink()
            update.install_portable(*args)
            self.assertEqual("1.0.55", update.installed(current / "app")[1])
            self.assertFalse(list(self.root.glob(".remotedesk-stage-*")))
