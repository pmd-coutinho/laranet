#!/usr/bin/env python3
"""
Loopback-only fault-injecting TCP proxy for the M8 pilot SMTP delivery path.

Modes (switched live via POST http://127.0.0.1:<control-port>/mode):
  - normal:  transparent TCP relay to upstream SMTP (e.g. private Mailpit)
  - outage:  immediately rejects connections (TCP close / 421)
  - timeout: accepts connection and stalls without replying so client hits MAIL_TIMEOUT
  - slow:    adds delay_ms latency before forwarding upstream responses
"""

import argparse
import asyncio
import json
import signal
import sys
import time
from typing import Any


class ProxyState:
    def __init__(self, upstream_host: str, upstream_port: int) -> None:
        self.upstream_host = upstream_host
        self.upstream_port = upstream_port
        self.mode = "normal"
        self.delay_ms = 0
        self.connections_total = 0
        self.faults_injected = 0
        self.mode_changes: list[dict[str, Any]] = []

    def set_mode(self, mode: str, delay_ms: int = 0) -> None:
        if mode not in ("normal", "outage", "timeout", "slow"):
            raise ValueError(f"Unsupported mode: {mode}")
        self.mode = mode
        self.delay_ms = max(0, int(delay_ms))
        self.mode_changes.append(
            {
                "timestamp_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                "mode": self.mode,
                "delay_ms": self.delay_ms,
            }
        )

    def snapshot(self) -> dict[str, Any]:
        return {
            "mode": self.mode,
            "delay_ms": self.delay_ms,
            "upstream": f"{self.upstream_host}:{self.upstream_port}",
            "connections_total": self.connections_total,
            "faults_injected": self.faults_injected,
            "mode_changes": self.mode_changes[-20:],
        }


async def pipe_stream(
    reader: asyncio.StreamReader,
    writer: asyncio.StreamWriter,
    state: ProxyState,
    apply_delay: bool,
) -> None:
    try:
        while True:
            data = await reader.read(8192)
            if not data:
                break
            if state.mode == "outage":
                state.faults_injected += 1
                break
            if state.mode == "timeout":
                state.faults_injected += 1
                await asyncio.sleep(60)
                break
            if apply_delay and state.mode == "slow" and state.delay_ms > 0:
                state.faults_injected += 1
                await asyncio.sleep(state.delay_ms / 1000.0)
            writer.write(data)
            await writer.drain()
    except (ConnectionResetError, BrokenPipeError, asyncio.CancelledError, OSError):
        pass
    finally:
        try:
            writer.close()
            await writer.wait_closed()
        except Exception:
            pass


async def handle_smtp_client(
    client_reader: asyncio.StreamReader,
    client_writer: asyncio.StreamWriter,
    state: ProxyState,
) -> None:
    state.connections_total += 1
    mode = state.mode
    if mode == "outage":
        state.faults_injected += 1
        try:
            client_writer.write(b"421 4.3.0 Pilot proxy simulated outage\r\n")
            await client_writer.drain()
        except Exception:
            pass
        try:
            client_writer.close()
            await client_writer.wait_closed()
        except Exception:
            pass
        return

    if mode == "timeout":
        state.faults_injected += 1
        try:
            # Hold open silently until the client times out and disconnects.
            await asyncio.wait_for(client_reader.read(1), timeout=60.0)
        except Exception:
            pass
        finally:
            try:
                client_writer.close()
                await client_writer.wait_closed()
            except Exception:
                pass
        return

    try:
        up_reader, up_writer = await asyncio.open_connection(
            state.upstream_host, state.upstream_port
        )
    except Exception:
        state.faults_injected += 1
        try:
            client_writer.close()
            await client_writer.wait_closed()
        except Exception:
            pass
        return

    c2u = asyncio.create_task(pipe_stream(client_reader, up_writer, state, apply_delay=False))
    u2c = asyncio.create_task(pipe_stream(up_reader, client_writer, state, apply_delay=True))
    await asyncio.wait([c2u, u2c], return_when=asyncio.FIRST_COMPLETED)
    for t in (c2u, u2c):
        if not t.done():
            t.cancel()
    await asyncio.gather(c2u, u2c, return_exceptions=True)


async def handle_control_client(
    reader: asyncio.StreamReader,
    writer: asyncio.StreamWriter,
    state: ProxyState,
) -> None:
    try:
        request_line = await asyncio.wait_for(reader.readline(), timeout=5.0)
        if not request_line:
            return
        parts = request_line.decode("ascii", errors="replace").strip().split()
        if len(parts) < 2:
            return
        method, path = parts[0], parts[1]

        content_length = 0
        while True:
            hdr = await asyncio.wait_for(reader.readline(), timeout=5.0)
            if hdr in (b"", b"\r\n", b"\n"):
                break
            lower = hdr.decode("ascii", errors="replace").lower()
            if lower.startswith("content-length:"):
                content_length = int(lower.split(":", 1)[1].strip())

        body = b""
        if content_length > 0:
            body = await asyncio.wait_for(reader.readexactly(content_length), timeout=5.0)

        status = "200 OK"
        if method == "GET" and path == "/status":
            resp_obj = state.snapshot()
        elif method == "POST" and path == "/mode":
            payload = json.loads(body.decode("utf-8")) if body else {}
            state.set_mode(payload.get("mode", "normal"), payload.get("delay_ms", 0))
            resp_obj = state.snapshot()
        else:
            status = "404 Not Found"
            resp_obj = {"error": "not found"}

        resp_bytes = json.dumps(resp_obj).encode("utf-8")
        writer.write(
            f"HTTP/1.1 {status}\r\n"
            f"Content-Type: application/json\r\n"
            f"Content-Length: {len(resp_bytes)}\r\n"
            f"Connection: close\r\n\r\n".encode("ascii")
            + resp_bytes
        )
        await writer.drain()
    except Exception as exc:
        err_bytes = json.dumps({"error": str(exc)}).encode("utf-8")
        try:
            writer.write(
                f"HTTP/1.1 400 Bad Request\r\n"
                f"Content-Type: application/json\r\n"
                f"Content-Length: {len(err_bytes)}\r\n"
                f"Connection: close\r\n\r\n".encode("ascii")
                + err_bytes
            )
            await writer.drain()
        except Exception:
            pass
    finally:
        try:
            writer.close()
            await writer.wait_closed()
        except Exception:
            pass


async def run_proxy(args: argparse.Namespace) -> None:
    if args.upstream_host not in ("127.0.0.1", "localhost", "::1"):
        raise SystemExit("Refusing non-loopback upstream host in pilot fault proxy.")

    state = ProxyState(args.upstream_host, args.upstream_port)
    stop_event = asyncio.Event()

    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            loop.add_signal_handler(sig, stop_event.set)
        except NotImplementedError:
            pass

    smtp_server = await asyncio.start_server(
        lambda r, w: handle_smtp_client(r, w, state),
        host="127.0.0.1",
        port=args.listen_port,
    )
    ctrl_server = await asyncio.start_server(
        lambda r, w: handle_control_client(r, w, state),
        host="127.0.0.1",
        port=args.control_port,
    )

    smtp_port = smtp_server.sockets[0].getsockname()[1]
    ctrl_port = ctrl_server.sockets[0].getsockname()[1]
    print(
        json.dumps(
            {
                "event": "proxy_started",
                "smtp_listen": f"127.0.0.1:{smtp_port}",
                "control_listen": f"127.0.0.1:{ctrl_port}",
                "upstream": f"{args.upstream_host}:{args.upstream_port}",
            }
        ),
        flush=True,
    )

    await stop_event.wait()
    smtp_server.close()
    ctrl_server.close()
    await smtp_server.wait_closed()
    await ctrl_server.wait_closed()


def main() -> None:
    parser = argparse.ArgumentParser(description="Loopback-only SMTP fault-injecting proxy")
    parser.add_argument("--listen-port", type=int, required=True)
    parser.add_argument("--upstream-host", default="127.0.0.1")
    parser.add_argument("--upstream-port", type=int, required=True)
    parser.add_argument("--control-port", type=int, required=True)
    args = parser.parse_args()
    asyncio.run(run_proxy(args))


if __name__ == "__main__":
    main()
