"""SSH routing uses independent service identity and never desktop ownership."""
import asyncio
import os
import socket
import struct
import sys
import tempfile
import unittest
import uuid
import test_relay_server as fixtures
from test_relay_server import read_json, write_json, relay, TOKEN


class RelaySshTests(unittest.IsolatedAsyncioTestCase):
    asyncSetUp = fixtures.RelayServerTests.asyncSetUp
    asyncTearDown = fixtures.RelayServerTests.asyncTearDown
    connect = fixtures.RelayServerTests.connect
    register_host = fixtures.RelayServerTests.register_host
    directory = fixtures.RelayServerTests.directory

    async def request(self, device_id, role="ssh-viewer"):
        reader, writer = await self.connect()
        await write_json(writer, dict(version=1, role=role, token=TOKEN, deviceId=device_id))
        return reader, writer

    async def health(self):
        reader, writer = await self.connect()
        await write_json(writer, dict(version=1, role="health", token=TOKEN))
        return await read_json(reader)

    async def pair(self, device_id, control, service="ssh"):
        viewer, viewer_writer = await self.request(device_id, "ssh-viewer" if service == "ssh" else "viewer")
        message = await asyncio.wait_for(read_json(control), 2)
        self.assertEqual("open-ssh" if service == "ssh" else "open", message["type"])
        host, host_writer = await self.connect()
        await write_json(host_writer, dict(version=1, role="host-data", token=TOKEN,
                                          deviceId=device_id, sessionId=message["sessionId"], service=service))
        for reader in (host, viewer):
            reply = await asyncio.wait_for(read_json(reader), 2)
            self.assertTrue(reply["ok"])
            self.assertEqual(service, reply.get("service", "desktop"))
        return viewer, viewer_writer, host, host_writer

    async def test_legacy_host_cannot_be_used_as_ssh_or_receive_desktop_open(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device)
        reader, _ = await self.request(device)
        self.assertFalse((await read_json(reader))["ok"])
        self.assertEqual(["desktop"], (await self.directory())[0]["services"])
        with self.assertRaises(asyncio.TimeoutError):
            await asyncio.wait_for(control.read(1), .05)

    async def test_pure_ssh_host_rejects_desktop_without_open(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["ssh"])
        reader, _ = await self.request(device, "viewer")
        self.assertFalse((await read_json(reader))["ok"])
        self.assertEqual(["ssh"], (await self.directory())[0]["services"])
        with self.assertRaises(asyncio.TimeoutError):
            await asyncio.wait_for(control.read(1), .05)

    async def test_ssh_bytes_and_close_leave_parallel_desktop_intact(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["desktop", "ssh"])
        desktop, dw, desktop_host, dhw = await self.pair(device, control, "desktop")
        ssh, sw, ssh_host, shw = await self.pair(device, control)
        sw.write(b"SSH-2.0-viewer\r\n"); await sw.drain()
        self.assertEqual(b"SSH-2.0-viewer\r\n", await ssh_host.readexactly(16))
        shw.write(b"SSH-2.0-host\r\n"); await shw.drain()
        self.assertEqual(b"SSH-2.0-host\r\n", await ssh.readexactly(14))
        sw.close(); await sw.wait_closed()
        self.assertEqual(b"", await asyncio.wait_for(ssh_host.read(1), 2))
        dw.write(b"desktop-still-open"); await dw.drain()
        self.assertEqual(b"desktop-still-open", await desktop_host.readexactly(18))
        dhw.write(b"alive"); await dhw.drain()
        self.assertEqual(b"alive", await desktop.readexactly(5))

    async def test_ssh_does_not_set_desktop_busy(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["ssh"])
        await self.pair(device, control)
        row = (await self.directory())[0]
        self.assertFalse(row["busy"])
        self.assertEqual(1, row["sshSessions"])
        health = await self.health()
        self.assertTrue(health["busy"])
        self.assertEqual({"desktop": 0, "ssh": 1, "pairing": 0, "downloads": 0}, health["activity"])
        self.assertTrue(health["sshTunneling"])

    async def test_four_pending_ssh_limit_does_not_block_desktop(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["desktop", "ssh"])
        for _ in range(4):
            await self.request(device)
            self.assertEqual("open-ssh", (await read_json(control))["type"])
        health = await self.health()
        self.assertTrue(health["busy"])
        self.assertEqual({"desktop": 0, "ssh": 0, "pairing": 4, "downloads": 0}, health["activity"])
        reader, _ = await self.request(device)
        rejected = await read_json(reader)
        self.assertFalse(rejected["ok"])
        self.assertIn("4", rejected["error"])
        self.assertEqual(4, (await self.directory())[0]["sshSessionLimit"])
        await self.pair(device, control, "desktop")
        self.assertEqual({"desktop": 1, "ssh": 0, "pairing": 4, "downloads": 0}, (await self.health())["activity"])

    async def test_only_positive_integer_capacity_is_negotiated_and_capped(self):
        device = str(uuid.uuid4())
        for requested, expected in ((True, 4), ("16", 4), (-1, 4), (0, 4), (2, 2), (32, 16)):
            with self.subTest(requested=requested):
                await self.register_host(device, services=["ssh"], sshSessionLimit=requested)
                self.assertEqual(expected, (await self.directory())[0]["sshSessionLimit"])

    async def test_ssh_keepalive_uses_socket_probes_for_idle_clients(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["ssh"])
        _, viewer, _, host = await self.pair(device, control)
        # Inspect the relay's two accepted sockets, excluding host-control.
        accepted = {w.get_extra_info("peername"): w for w in self.relay.connections.values()}
        for client in (viewer, host):
            sock = accepted[client.get_extra_info("sockname")].get_extra_info("socket")
            self.assertEqual(1, sock.getsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE))
            if sys.platform == "linux":
                for name, expected in (("TCP_KEEPIDLE", 45), ("TCP_KEEPINTVL", 15),
                                       ("TCP_KEEPCNT", 3), ("TCP_USER_TIMEOUT", 90000)):
                    if hasattr(socket, name):
                        self.assertEqual(expected, sock.getsockopt(socket.IPPROTO_TCP, getattr(socket, name)), name)

    @unittest.skipUnless(sys.platform == "linux", "Linux deployment directory lock")
    async def test_either_ssh_peer_reset_releases_slot_and_deployment_lock(self):
        import fcntl

        async def wait_idle():
            while (await self.health())["busy"]:
                await asyncio.sleep(.01)

        with tempfile.TemporaryDirectory() as directory:
            self.relay.deployment_dir = directory
            gate = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
            try:
                device = str(uuid.uuid4())
                control, _ = await self.register_host(device, services=["ssh"], sshSessionLimit=1)
                for side in ("viewer", "host"):
                    with self.subTest(side=side):
                        _, viewer, _, host = await self.pair(device, control)
                        self.assertTrue((await self.health())["busy"])
                        with self.assertRaises(BlockingIOError):
                            fcntl.flock(gate, fcntl.LOCK_EX | fcntl.LOCK_NB)
                        peer = viewer if side == "viewer" else host
                        peer.get_extra_info("socket").setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
                        peer.transport.abort()
                        await asyncio.wait_for(wait_idle(), 2)
                        self.assertEqual(0, (await self.directory())[0]["sshSessions"])
                        fcntl.flock(gate, fcntl.LOCK_EX | fcntl.LOCK_NB)
                        fcntl.flock(gate, fcntl.LOCK_UN)
            finally:
                os.close(gate)

    async def test_wrong_data_service_cannot_pair_then_correct_service_can(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["ssh"])
        viewer, _ = await self.request(device)
        message = await read_json(control)
        wrong, writer = await self.connect()
        await write_json(writer, dict(version=1, role="host-data", token=TOKEN,
                                     deviceId=device, sessionId=message["sessionId"]))
        self.assertFalse((await read_json(wrong))["ok"])
        right, writer = await self.connect()
        await write_json(writer, dict(version=1, role="host-data", token=TOKEN,
                                     deviceId=device, sessionId=message["sessionId"], service="ssh"))
        self.assertTrue((await read_json(right))["ok"])
        self.assertTrue((await read_json(viewer))["ok"])

    async def test_disable_capability_rejects_pending_data(self):
        device = str(uuid.uuid4())
        control, cw = await self.register_host(device, services=["ssh"])
        await self.request(device)
        message = await read_json(control)
        await write_json(cw, dict(type="heartbeat", services=[]))
        await read_json(control)
        data, writer = await self.connect()
        await write_json(writer, dict(version=1, role="host-data", token=TOKEN,
                                     deviceId=device, sessionId=message["sessionId"], service="ssh"))
        self.assertFalse((await read_json(data))["ok"])
        self.assertEqual([], (await self.directory())[0]["services"])

    async def test_replaced_registration_cannot_pair_old_session(self):
        device = str(uuid.uuid4())
        control, _ = await self.register_host(device, services=["ssh"])
        await self.request(device)
        message = await read_json(control)
        await self.register_host(device, services=["ssh"])
        data, writer = await self.connect()
        await write_json(writer, dict(version=1, role="host-data", token=TOKEN,
                                     deviceId=device, sessionId=message["sessionId"], service="ssh"))
        self.assertFalse((await read_json(data))["ok"])

    def test_service_values_are_explicit_bounded_allowlist(self):
        for value in (None, "ssh", {}, ["tcp"], [22], ["ssh"] * 3):
            with self.subTest(value=value), self.assertRaises(ValueError):
                relay.normalize_services(value)
        self.assertEqual(frozenset(), relay.normalize_services([]))

    async def test_wsl_routes_require_the_selected_system_and_leave_native_ssh_and_desktop_available(self):
        device = str(uuid.uuid4())
        distros = [{"id": str(uuid.uuid4()), "name": name} for name in ("Ubuntu", "Debian")]
        control, registrations = await self.register_host(device, services=["desktop", "ssh"], sshWsl=distros)
        reader, writer = await self.connect()
        await write_json(writer, dict(version=1, role="directory", token=TOKEN, pageSize=16, sshTargets=True))
        rows = (await read_json(reader))["devices"]
        self.assertEqual([device], [row["deviceId"] for row in rows])
        targets = rows[0]["sshTargets"]
        self.assertEqual(["Ubuntu", "Debian"], [item["name"] for item in targets])
        ubuntu, debian = (item["id"] for item in targets)
        self.assertEqual(3, len({device, ubuntu, debian}))
        self.assertNotIn(ubuntu, relay.wsl_ssh_targets(str(uuid.uuid4()), distros))
        self.assertNotIn("sshTargets", (await self.directory())[0])

        desktop, _ = await self.request(ubuntu, "viewer")
        self.assertFalse((await read_json(desktop))["ok"])
        viewer, _ = await self.request(ubuntu)
        opened = await read_json(control)
        self.assertEqual(("open-ssh", ubuntu), (opened["type"], opened["sshTarget"]))
        for unexpected in ({}, {"sshTarget": debian}):
            rejected, writer = await self.connect()
            await write_json(writer, dict(version=1, role="host-data", token=TOKEN, deviceId=device,
                                         sessionId=opened["sessionId"], service="ssh", **unexpected))
            self.assertFalse((await read_json(rejected))["ok"])
        guest, writer = await self.connect()
        await write_json(writer, dict(version=1, role="host-data", token=TOKEN, deviceId=device,
                                     sessionId=opened["sessionId"], service="ssh", sshTarget=ubuntu))
        for reader in (guest, viewer):
            self.assertTrue((await read_json(reader))["ok"])
        writer.write(b"Linux"); await writer.drain()
        self.assertEqual(b"Linux", await viewer.readexactly(5))

        await write_json(registrations, dict(type="heartbeat", sshWsl=[]))
        await read_json(control)
        offline, _ = await self.request(ubuntu)
        self.assertFalse((await read_json(offline))["ok"])
        await self.pair(device, control)
        await self.pair(device, control, "desktop")


if __name__ == "__main__":
    unittest.main()
