#!/usr/bin/env python3
"""Self-tests for M8 pilot tooling: fault proxy, telemetry collector, and exactly-once check."""

import csv
import http.server
import importlib.util
import json
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import urllib.request
from pathlib import Path

SCRIPTS_DIR = Path(__file__).resolve().parent


def load_module(name: str, filename: str):
    spec = importlib.util.spec_from_file_location(name, SCRIPTS_DIR / filename)
    mod = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    spec.loader.exec_module(mod)
    return mod


def get_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class TestExactlyOnceCheck(unittest.TestCase):
    def setUp(self):
        self.mod = load_module("check_exactly_once", "check-exactly-once.py")

    def test_clean_reconciliation(self):
        rows = [
            {"event_id": "00000000-0000-0000-0000-000000000001", "status": "delivered"},
            {"event_id": "00000000-0000-0000-0000-000000000002", "status": "delivered"},
        ]
        mids = [
            "<evt-00000000-0000-0000-0000-000000000001@pilot.laranet.local>",
            "<evt-00000000-0000-0000-0000-000000000002@pilot.laranet.local>",
        ]
        rep = self.mod.reconcile(rows, mids)
        self.assertTrue(rep["exactly_once_clean"])
        self.assertEqual(rep["missing_count"], 0)
        self.assertEqual(rep["duplicate_event_count"], 0)

    def test_detects_missing_and_duplicate_deliveries(self):
        rows = [
            {"event_id": "00000000-0000-0000-0000-000000000001", "status": "delivered"},
            {"event_id": "00000000-0000-0000-0000-000000000002", "status": "delivered"},
        ]
        mids = [
            "<evt-00000000-0000-0000-0000-000000000001@pilot.laranet.local>",
            "<evt-00000000-0000-0000-0000-000000000001@pilot.laranet.local>",
        ]
        rep = self.mod.reconcile(rows, mids)
        self.assertFalse(rep["exactly_once_clean"])
        self.assertEqual(rep["missing_count"], 1)
        self.assertEqual(rep["duplicate_event_count"], 1)
        self.assertEqual(rep["duplicate_extra_deliveries"], 1)


class TestTelemetryCollector(unittest.TestCase):
    def setUp(self):
        self.mod = load_module("collect_telemetry", "collect-telemetry.py")

    def test_refuses_non_loopback_url(self):
        with self.assertRaises(ValueError):
            self.mod.validate_loopback_url("http://192.168.1.10:9091/_diagnostics/metrics")
        self.mod.validate_loopback_url("http://127.0.0.1:9091/_diagnostics/metrics")

    def test_scrapes_mock_endpoint_to_csv(self):
        sample_payload = {
            "timestamp_utc": "2026-12-20T00:00:00Z",
            "enabled": True,
            "runtime": {"heap_bytes": 123456, "gen0": 5, "gen1": 2, "gen2": 1, "gc_pause_time_pct": 0.1},
            "database": {"pg_active_connections": 2, "jobs_pending": 0, "notifications_delivered": 10},
            "queue": {"jobs_processed_total": 10, "retries_total": 1, "failures_total": 0},
            "delivery_delay": {"interval_count": 3, "interval_p50_ms": 12.5, "interval_p99_ms": 25.0},
            "routes": {
                "GET /api/v1/posts": {"total_requests": 50, "total_errors_5xx": 0, "interval_count": 50, "interval_p99_ms": 4.2}
            },
        }

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                raw = json.dumps(sample_payload).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def log_message(self, *_args):
                pass

        port = get_free_port()
        srv = http.server.HTTPServer(("127.0.0.1", port), Handler)
        t = threading.Thread(target=srv.serve_forever, daemon=True)
        t.start()
        try:
            with tempfile.TemporaryDirectory() as td:
                out_csv = Path(td) / "telemetry.csv"
                routes_csv = Path(td) / "routes.csv"
                subprocess.check_call(
                    [
                        sys.executable,
                        str(SCRIPTS_DIR / "collect-telemetry.py"),
                        "--url", f"http://127.0.0.1:{port}/_diagnostics/metrics",
                        "--out", str(out_csv),
                        "--routes-out", str(routes_csv),
                        "--interval", "0.1",
                        "--max-samples", "2",
                    ]
                )
                with out_csv.open() as f:
                    rows = list(csv.DictReader(f))
                self.assertEqual(len(rows), 2)
                self.assertEqual(rows[0]["scrape_ok"], "1")
                self.assertEqual(rows[0]["heap_bytes"], "123456")
                with routes_csv.open() as f:
                    rrows = list(csv.DictReader(f))
                self.assertEqual(len(rrows), 2)
                self.assertEqual(rrows[0]["route"], "GET /api/v1/posts")
        finally:
            srv.shutdown()
            srv.server_close()


class TestSmtpFaultProxy(unittest.TestCase):
    def test_normal_outage_and_timeout_modes(self):
        upstream_port = get_free_port()
        listen_port = get_free_port()
        control_port = get_free_port()

        # Simple upstream TCP echo/banner stub
        stop_up = threading.Event()
        up_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        up_sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        up_sock.bind(("127.0.0.1", upstream_port))
        up_sock.listen(5)
        up_sock.settimeout(0.2)

        def up_loop():
            while not stop_up.is_set():
                try:
                    conn, _ = up_sock.accept()
                except socket.timeout:
                    continue
                except OSError:
                    break
                with conn:
                    conn.sendall(b"220 upstream-ok\r\n")

        up_thread = threading.Thread(target=up_loop, daemon=True)
        up_thread.start()

        proc = subprocess.Popen(
            [
                sys.executable,
                str(SCRIPTS_DIR / "smtp-fault-proxy.py"),
                "--listen-port", str(listen_port),
                "--upstream-host", "127.0.0.1",
                "--upstream-port", str(upstream_port),
                "--control-port", str(control_port),
            ],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        )
        try:
            # Wait for control port
            for _ in range(50):
                try:
                    with urllib.request.urlopen(f"http://127.0.0.1:{control_port}/status", timeout=1) as r:
                        if r.status == 200:
                            break
                except Exception:
                    time.sleep(0.05)

            # 1. normal mode forwards upstream banner
            with socket.create_connection(("127.0.0.1", listen_port), timeout=2) as c:
                banner = c.recv(64)
                self.assertIn(b"220 upstream-ok", banner)

            # 2. outage mode returns 421
            req = urllib.request.Request(
                f"http://127.0.0.1:{control_port}/mode",
                data=json.dumps({"mode": "outage"}).encode("utf-8"),
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=2) as r:
                self.assertEqual(r.status, 200)
            with socket.create_connection(("127.0.0.1", listen_port), timeout=2) as c:
                resp = c.recv(64)
                self.assertIn(b"421", resp)

            # 3. timeout mode stalls past client read timeout
            req = urllib.request.Request(
                f"http://127.0.0.1:{control_port}/mode",
                data=json.dumps({"mode": "timeout"}).encode("utf-8"),
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=2) as r:
                self.assertEqual(r.status, 200)
            with socket.create_connection(("127.0.0.1", listen_port), timeout=2) as c:
                c.settimeout(0.3)
                with self.assertRaises(socket.timeout):
                    c.recv(64)
        finally:
            proc.terminate()
            proc.wait(timeout=5)
            if proc.stdout:
                proc.stdout.close()
            if proc.stderr:
                proc.stderr.close()
            stop_up.set()
            up_sock.close()

    def test_exactly_once_flags_unmatched_provider_message_ids(self) -> None:
        mod = load_module("check_exactly_once_unmatched", SCRIPTS_DIR / "check-exactly-once.py")
        e1 = "11111111-1111-1111-1111-111111111111"
        db_rows = [{"event_id": e1, "status": "delivered"}]
        provider_ids = [f"<evt-{e1}@pilot.laranet.local>", "<stray-unknown-id@other.example>"]
        report = mod.reconcile(db_rows, provider_ids)
        self.assertEqual(report["provider_unmatched_message_ids"], 1)
        self.assertFalse(report["exactly_once_clean"])


if __name__ == "__main__":
    unittest.main()
