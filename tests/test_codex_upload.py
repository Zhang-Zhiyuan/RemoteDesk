"""Bounded image uploads over the real client frame serializer."""
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_codex as codex


PNG = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII="
LARGE = "data:image/jpeg;base64,/9j/" + "A" * (384 * 1024)


def turn(*parts):
    return {"id": 7, "method": "turn/start", "params": {"threadId": "task", "input": list(parts)}}


class CodexUploadTests(unittest.TestCase):
    def setUp(self):
        self.panel = codex.Panel.__new__(codex.Panel)
        self.panel.stdio = True
        self.panel.write = Mock()

    def test_inline_image_turn_uses_bounded_extra_budget_and_no_raw_newlines(self):
        item = {"type": "image", "url": LARGE}
        msg = turn({"type": "text", "text": "中文\n下一行", "text_elements": []},
                   {"type": "image", "url": PNG}, item, item, item)
        self.panel.send(msg)
        data, request = self.panel.write.call_args.args
        self.assertEqual(1, data.count(b"\n"))
        self.assertEqual(msg, json.loads(data))
        self.assertEqual((7, "task"), request)
        self.assertGreater(len(data), codex.MAX_CONTROL_LINE)
        self.assertLess(len(data), codex.MAX_IMAGE_TURN)

    def test_image_only_turn_websocket_length_and_mask(self):
        self.panel.stdio = False
        msg = turn({"type": "image", "url": LARGE})
        self.panel.send(msg)
        data, _ = self.panel.write.call_args.args
        self.assertEqual(data[:2], b"\x81\xff")
        self.assertEqual(len(data)-14, int.from_bytes(data[2:10], "big"))
        self.assertEqual(msg, json.loads(bytes(v ^ data[10+i%4] for i,v in enumerate(data[14:]))))

    def test_rejects_paths_urls_disguised_images_and_excessive_input(self):
        for item in ({"type": "localImage", "path": "/tmp/x.png"},
                     {"type": "image", "url": PNG, "path": "/tmp/x.png"},
                     {"type": "text", "text": "A" * 32001},
                     {"type": "image", "url": LARGE + "A" * (64 * 1024)},
                     {"type": "image", "url": "https://example.invalid/image"},
                     {"type": "image", "url": PNG + "####"},
                     {"type": "image", "url": "data:image/png;base64,SGVsbG8="}):
            with self.assertRaises(ValueError):
                self.panel.send(turn(item))
        with self.assertRaises(ValueError):
            self.panel.send(turn(*[{"type": "image", "url": PNG}]*5))
        with self.assertRaises(ValueError):
            self.panel.send({"method": "thread/start", "id": 3, "params": {"model": "A" * 300000}})
        self.panel.write.assert_not_called()
