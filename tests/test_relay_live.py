"""Exercise live relay upgrades over loopback TLS with stubbed OS services."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import io
import os
import shutil
import sys
import time
import unittest
import uuid

import test_relay_installer as fixtures


@unittest.skipUnless(sys.platform.startswith("linux") and shutil.which("openssl"),
                     "requires Linux and OpenSSL")
class RelayLiveTests(unittest.TestCase):
    def setUp(self):
        self.fx = fixtures.RelayInstallerTests()
        self.addCleanup(self.fx.doCleanups)
        self.fx.setUp()
        self.initial = self.fx.result(self.fx.install())
        self.pid = (self.fx.root / "service.pid").read_text()
        self.fx.log.write_text("")
        self.assertEqual(fixtures.CURRENT_VERSION, self.initial["serverVersion"])
        self.assertEqual(1, self.request("health")["liveReload"])

    def request(self, role, **fields):
        with self.fx._request(role, **fields) as sock:
            reply = self.fx.receive(sock)
        self.assertTrue(reply["ok"])
        return reply

    def check_activity(self, *, desktop=0, ssh=0, pairing=0, downloads=0):
        # The bridge may still be processing a just-closed TLS socket.
        expected = dict(desktop=desktop, ssh=ssh, pairing=pairing, downloads=downloads)
        deadline = time.monotonic() + 3
        while True:
            status = self.request("health")
            if status["activity"] == expected and status["busy"] == any(expected.values()):
                return
            if time.monotonic() >= deadline:
                self.fail(f"Expected {expected}, got {status['activity']} busy={status['busy']}")
            time.sleep(.02)

    def upgrade(self, version, pairs=()):
        fx = self.fx
        candidate = fx.candidate(version)
        # Exercise a real handler change, independent of the version metadata.
        source = candidate.read_text(encoding="utf-8")
        marker = '"nextOffset": next_offset,'
        self.assertEqual(1, source.count(marker))
        candidate.write_text(source.replace(marker, marker + f' "testGeneration": "{version}",'),
                             encoding="utf-8")
        digest = hashlib.sha256(candidate.read_bytes()).hexdigest()
        with ThreadPoolExecutor(max_workers=1) as pool:
            job = pool.submit(fx.install, source=candidate, live=True)
            while pairs and not job.done():
                for pair in pairs:
                    fx._assert_traffic(pair)
                time.sleep(.02)
            result = fx.result(job.result())
        self.assertIs(result["liveReloaded"], True)
        self.assertIs(result["healthVerified"], True)
        for field in ("accessToken", "tlsCertificateSha256", "port"):
            self.assertEqual(self.initial[field], result[field])
        self.assertEqual(self.pid, (fx.root / "service.pid").read_text())
        self.assertNotIn("restart ", fx.log.read_text())
        self.assertNotIn("stop ", fx.log.read_text())
        health = self.request("health")
        self.assertEqual(1, health["liveReload"])
        for record in (result, health):
            self.assertEqual(version, record["serverVersion"])
            self.assertEqual(digest, record["serverSourceSha256"])
        self.assertEqual(version, self.request("directory", pageSize=8)["testGeneration"])
        for pair in pairs:
            fx._assert_traffic(pair)

    def test_control_bridges_and_pending_pair_survive_two_reloads(self):
        fx = self.fx
        device = str(uuid.uuid4())
        control = fx._request("host-control", deviceId=device, services=["desktop", "ssh"], sshSessionLimit=3)
        self.assertTrue(fx.receive(control)["ok"])
        self.request("rename-device", deviceId=device, name="Live test")
        desktop = fx._pair(control, device, "desktop")
        first = fx._pair(control, device, "ssh")
        viewer = fx._request("ssh-viewer", deviceId=device)
        opening = fx.receive(control)
        self.assertEqual("open-ssh", opening["type"])
        self.upgrade(fixtures.NEXT_VERSION, [desktop, first])
        self.check_activity(desktop=1, ssh=1, pairing=1)

        # The new handler must resolve a pending pair owned by the previous one.
        data = fx._request("host-data", deviceId=device, sessionId=opening["sessionId"], service="ssh")
        for sock in (viewer, data):
            self.assertEqual("ssh", fx.receive(sock)["service"])
        spanning = viewer, data
        second = fx._pair(control, device, "ssh")
        self.upgrade(fixtures.LATER_VERSION, [desktop, first, spanning, second])
        fx.send(control, {"type": "heartbeat"})
        self.assertEqual("heartbeat", fx.receive(control)["type"])
        with fx._request("ssh-viewer", deviceId=device) as extra:
            self.assertIs(fx.receive(extra)["ok"], False)
        self.check_activity(desktop=1, ssh=3)
        row, = self.request("directory", pageSize=8)["devices"]
        self.assertEqual(device, row["deviceId"])
        self.assertEqual("Live test", row["sharedName"])
        self.assertEqual((True, 3, 3), (row["busy"], row["sshSessions"], row["sshSessionLimit"]))

        # Closing an old-generation channel frees exactly one slot in the new one.
        for sock in first:
            sock.close()
        self.check_activity(desktop=1, ssh=2)
        third = fx._pair(control, device, "ssh")
        for pair in (desktop, spanning, second, third):
            fx._assert_traffic(pair)
            for sock in pair:
                sock.close()
        self.check_activity()
        row, = self.request("directory", pageSize=8)["devices"]
        self.assertEqual((False, 0), (row["busy"], row["sshSessions"]))

    def test_signed_download_keeps_its_stream_and_busy_count_across_reload(self):
        # Use an isolated publisher, independent of any checked-in release.
        import test_fleet_update as fleet
        fleet.FleetTests.setUpClass()
        platform = "linux-python"
        tickets, _, publication = fleet.FleetTests().release(
            fixtures.NEXT_VERSION, overrides={platform: os.urandom(2 * 1024 * 1024)})
        fleet.server.publish_updates(self.fx.config / "updates", io.BytesIO(publication))
        query = dict(updatePlatform=platform, appVersion=fixtures.CURRENT_VERSION)
        ticket = self.request("update-check", **query)["update"]
        self.assertEqual(tickets[platform], ticket)
        fleet.update.verify(ticket, platform, fixtures.CURRENT_VERSION, fleet.FleetTests.cert)
        with self.fx._request("update-package", updatePlatform=platform, sha256=ticket["sha256"]) as sock:
            self.assertEqual(ticket["size"], self.fx.receive(sock)["size"])
            body = bytearray(sock.recv(2048))
            self.assertTrue(0 < len(body) < ticket["size"])
            self.check_activity(downloads=1)
            self.upgrade(fixtures.NEXT_VERSION)
            self.check_activity(downloads=1)
            self.assertEqual(ticket, self.request("update-check", **query)["update"])
            while len(body) < ticket["size"]:
                chunk = sock.recv(min(65536, ticket["size"] - len(body)))
                self.assertTrue(chunk, "Download ended before the advertised size")
                body.extend(chunk)
            self.assertEqual(ticket["sha256"], hashlib.sha256(body).hexdigest())
        self.check_activity()
