from pathlib import Path
import sys
import threading
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts" / "linux"))
import remotedesk_linux_host as host
import remotedesk_protocol_probe as protocol


class AdaptiveVideoTests(unittest.TestCase):
    def test_control_reply_precedes_the_next_frame_after_a_blocked_write(self):
        priority = host.HostWritePriority()
        order = []
        def write(label, video):
            with priority.enter(video):
                order.append(label)
        with priority.enter(True):
            video = threading.Thread(target=write, args=("next-frame", True))
            control = threading.Thread(target=write, args=("clipboard-ack", False))
            video.start()
            control.start()
            with priority.condition:
                self.assertTrue(priority.condition.wait_for(lambda: priority.waiting_controls == 1, timeout=2))
            self.assertEqual([], order)
        for thread in (video, control):
            thread.join(timeout=2)
            self.assertFalse(thread.is_alive())
        self.assertEqual(["clipboard-ack", "next-frame"], order)

    def test_failed_write_releases_priority_for_the_next_control(self):
        priority = host.HostWritePriority()
        with self.assertRaises(OSError):
            with priority.enter(True):
                raise OSError("closed socket")
        with priority.enter(False):
            self.assertTrue(priority.active)
        self.assertFalse(priority.active)

    def reduce(self, controller):
        self.assertFalse(controller.observe(1, 9.5, 102, 19))
        self.assertFalse(controller.observe(1, 9.5, 102, 19))
        self.assertTrue(controller.observe(1, 9.5, 102, 19))
        self.assertEqual((1920, 1080), controller.output_size)

    def test_bandwidth_fallback_preserves_ceiling_and_stops_failed_recovery_loops(self):
        controller = host.AdaptiveH264ResolutionController(3840, 2160, 30)
        self.reduce(controller)
        self.assertEqual((3840, 2160), controller.requested_size)
        for _ in range(44):
            self.assertFalse(controller.observe(1, 30, .1, 11))
        self.assertTrue(controller.observe(1, 30, .1, 11))
        self.reduce(controller)
        for _ in range(3600):
            self.assertFalse(controller.observe(1, 30, .1, 11))

    def test_static_desktop_invalid_metrics_and_spikes_do_not_lower_quality(self):
        controller = host.AdaptiveH264ResolutionController(3840, 2160, 30)
        for sample in [(1, 2, .1, 1), (1, 30, 102, 20), (1, float("nan"), 102, 10),
                       (1, 10, 102, 0), (20, 10, 102, 20), (1, 30, .1, 11)] * 10:
            self.assertFalse(controller.observe(*sample))

    def test_sparse_receiver_feedback_alone_does_not_resize_a_native_stream(self):
        for size in ((3840, 2160), (1920, 1080), (1280, 720)):
            controller = host.AdaptiveH264ResolutionController(*size, 30)
            for _ in range(20):
                self.assertFalse(controller.observe(1.5, .65, .1, .12, receiver_queue_delayed=True))
            self.assertEqual(size, controller.output_size)

    def test_fast_first_hop_cannot_hide_sustained_receiver_pressure(self):
        controller = host.AdaptiveH264ResolutionController(3840, 2160, 30)
        for i in range(3):
            self.assertEqual(i == 2, controller.observe(1, 10, .5, 18, rejected_by_receiver_window=16))
        self.assertEqual((1920, 1080), controller.output_size)
        for _ in range(60):
            self.assertFalse(controller.observe(1, 30, .1, 11, receiver_queue_delayed=True))
        for _ in range(10):
            self.assertFalse(controller.observe(1, 29, .1, 11, rejected_by_receiver_window=1))
        for i in range(10):
            self.assertEqual(i == 9, controller.observe(1, 30, .1, 11))
        self.assertEqual((3840, 2160), controller.output_size)

    def test_receiver_pressure_requires_consecutive_normal_sized_low_fps_windows(self):
        controller = host.AdaptiveH264ResolutionController(3840, 2160, 30)
        for seconds, fps, rejected in ((1, 9, 1), (1, 24, 6), (12, 2, 200), (1.5, 9, 10), (1, 18, 12)):
            for _ in range(2):
                self.assertFalse(controller.observe(1, 9, .2, 16, rejected_by_receiver_window=18))
            self.assertFalse(controller.observe(seconds, fps, .2, 16, rejected_by_receiver_window=rejected))

    def test_receiver_window_with_delayed_receipts_distinguishes_rtt_from_bandwidth(self):
        def simulate(rtt, frame_time):
            window = host.ReliableVideoSendWindow()
            pending = []
            free_at = 0
            with mock.patch.object(host.time, "monotonic", return_value=0) as clock:
                controller = host.AdaptiveH264ResolutionController(3840, 2160, 30)
                for tick in range(1, 361):
                    now = tick * 1000 / 30
                    clock.return_value = now / 1000
                    while pending and pending[0][0] <= now:
                        at, payload = pending.pop(0)
                        window.acknowledge(payload, at)
                    seq = window.reserve(50_000, now)
                    if seq is None:
                        continue
                    free_at = max(now, free_at) + frame_time
                    payload = host.RELIABLE_RECEIPT.pack(b"RVF1", 0, seq, window.sent, 0, 0)
                    pending.append((free_at + rtt, payload))
                    if controller.record_frame(50_000, .0005, 30, window):
                        return now
            return None

        for rtt in (5, 400, 1200):
            self.assertIsNone(simulate(rtt, 3))
        for rtt, frame_time in ((50, 100), (150, 100), (400, 120), (400, 1000)):
            with self.subTest(rtt=rtt, frame_time=frame_time):
                reduced_at = simulate(rtt, frame_time)
                self.assertIsNotNone(reduced_at)
                self.assertGreaterEqual(reduced_at, 3000)

    def test_receiver_confirmed_capacity_promotes_at_reading_cadence_with_only_one_additional_trial(self):
        controller = host.AdaptiveH264ResolutionController(3840, 2160, 30, max_bitrate_bps=50_000_000)
        self.reduce(controller)
        def sample(bps):
            return controller.observe(1, 11, .1, 8, bps)
        for _ in range(7):
            self.assertFalse(sample(70_000_000))
        self.assertFalse(sample(50_000_000))
        for _ in range(7):
            self.assertFalse(sample(70_000_000))
        self.assertTrue(sample(70_000_000))
        for i in range(3):
            self.assertEqual(i == 2, controller.observe(1, 11, .1, 8, receiver_queue_delayed=True))
        self.assertEqual((1920, 1080), controller.output_size)
        for _ in range(44):
            self.assertFalse(sample(70_000_000))
        self.assertTrue(sample(70_000_000))
        self.reduce(controller)
        for _ in range(120):
            self.assertFalse(sample(70_000_000))

    def test_fixed_or_small_output_remains_unchanged(self):
        for controller in (host.AdaptiveH264ResolutionController(3840, 2160, 30, False),
                           host.AdaptiveH264ResolutionController(1280, 720, 30)):
            for _ in range(20):
                self.assertFalse(controller.observe(1, 9, 102, 19))

    def test_aspect_orientation_even_dimensions_and_no_upscale(self):
        for before, after in [((3840, 2160), (1920, 1080)), ((2160, 3840), (1080, 1920)),
                              ((3440, 1440), (1920, 802)), ((2560, 1600), (1728, 1080)),
                              ((1280, 720), (1280, 720)), ((734, 1600), (734, 1600))]:
            self.assertEqual(after, host.AdaptiveH264ResolutionController.fit_full_hd(*before))

    def test_encoder_restart_drops_old_generation_and_keeps_source_size(self):
        capture = host.ContinuousHardwareH264Capture(3840, 2160, 30, "placeholder")
        capture.latest_frame = object()
        capture.cached_sps = b"old"
        with mock.patch.object(capture, "_ensure_selection_thread_locked"), \
                mock.patch.object(capture, "_terminate_process"):
            self.assertTrue(capture.update_output_size(1920, 1080))
            self.assertEqual((1920, 1080), (capture.width, capture.height))
            self.assertEqual((3840, 2160), (capture.source_width, capture.source_height))
            self.assertEqual(1, capture.generation)
            self.assertIsNone(capture.latest_frame)
            self.assertIsNone(capture.cached_sps)
            self.assertFalse(capture.update_output_size(1920, 1080))

    def test_protocol_write_metrics_exclude_encryption_without_changing_bytes(self):
        sock, session = mock.Mock(), mock.Mock()
        session.encrypt.return_value = b"encrypted"
        with mock.patch.object(protocol.time, "monotonic", side_effect=[10.0, 10.125]):
            self.assertEqual(.125, protocol.write_message(sock, session, protocol.MESSAGE_PING, b""))
        sock.sendall.assert_called_once_with(b"\x09\x00\x00\x00encrypted")


if __name__ == "__main__":
    unittest.main()
