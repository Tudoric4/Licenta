"""A minimal RTSP server for trying the network camera on this computer.

It serves one generated video stream (Motion JPEG over RTP, RFC 2435) to any number of
clients, over TCP only (RTP interleaved in the RTSP connection), on 127.0.0.1. It exists to
exercise the application's RTSP client without a real IP camera; it is not a camera server.

Needs Pillow (the ML environment has it):

    ml/.venv/Scripts/python -I tools/rtsp-test/server.py --port 8554

Address to set in the application: rtsp://127.0.0.1:8554/live

Options make the stream misbehave on purpose (see --help): credentials, closing the
connection after a while, going silent without closing it.
"""

from __future__ import annotations

import argparse
import base64
import io
import socket
import struct
import threading
import time

from PIL import Image, ImageDraw

WIDTH = 640
HEIGHT = 480
PAYLOAD_TYPE = 26  # JPEG, 90 kHz clock
MAX_FRAGMENT = 1400
MAX_REQUEST_BYTES = 16 * 1024


def render_frame(index: int) -> bytes:
    """One picture as a baseline JPEG with 4:2:0 sampling and the standard Huffman tables."""
    image = Image.new("RGB", (WIDTH, HEIGHT), (32, 32, 40))
    draw = ImageDraw.Draw(image)
    x = (index * 12) % (WIDTH - 120)
    draw.rectangle((x, 180, x + 120, 300), fill=(220, 160, 40))
    draw.ellipse((260, 40, 380, 160), fill=(60, 180, 90))
    draw.text((16, 16), f"frame {index}", fill=(255, 255, 255))
    data = io.BytesIO()
    image.save(data, "JPEG", quality=80, subsampling=2, optimize=False, progressive=False)
    return data.getvalue()


def split_jpeg(jpeg: bytes) -> tuple[bytes, bytes]:
    """The quantization tables (as RFC 2435 wants them) and the entropy-coded data of the scan."""
    tables = b""
    position = 2
    while position < len(jpeg):
        if jpeg[position] != 0xFF:
            raise ValueError("not a JPEG marker")
        marker = jpeg[position + 1]
        length = struct.unpack(">H", jpeg[position + 2 : position + 4])[0]
        body = jpeg[position + 4 : position + 2 + length]
        if marker == 0xDB:  # DQT: one or more tables of 1 + 64 bytes
            while body:
                if body[0] >> 4 != 0:
                    raise ValueError("16-bit quantization tables are not supported")
                tables += body[1:65]
                body = body[65:]
        elif marker == 0xDA:  # SOS: the scan follows its header
            scan = jpeg[position + 2 + length :]
            if scan.endswith(b"\xff\xd9"):
                scan = scan[:-2]
            return tables, scan
        position += 2 + length
    raise ValueError("the JPEG has no scan")


class Client(threading.Thread):
    def __init__(self, connection: socket.socket, options: argparse.Namespace) -> None:
        super().__init__(daemon=True)
        self.connection = connection
        self.options = options
        self.session = f"{id(self) & 0xFFFFFFFF:08x}"
        self.playing = threading.Event()
        self.closed = threading.Event()
        self.send_lock = threading.Lock()
        self.channel = 0
        self.refused_transport = False

    def send(self, data: bytes) -> None:
        with self.send_lock:
            self.connection.sendall(data)

    def reply(self, cseq: str, status: str = "200 OK", headers: dict[str, str] | None = None, body: bytes = b"") -> None:
        lines = [f"RTSP/1.0 {status}", f"CSeq: {cseq}"]
        for name, value in (headers or {}).items():
            lines.append(f"{name}: {value}")
        if body:
            lines.append(f"Content-Length: {len(body)}")
        self.send(("\r\n".join(lines) + "\r\n\r\n").encode("ascii") + body)

    def authorized(self, headers: dict[str, str]) -> bool:
        if not self.options.user:
            return True
        expected = base64.b64encode(f"{self.options.user}:{self.options.password}".encode()).decode()
        return headers.get("authorization", "") == f"Basic {expected}"

    def run(self) -> None:
        try:
            self.serve()
        except (OSError, ValueError):
            pass
        finally:
            self.closed.set()
            try:
                self.connection.close()
            except OSError:
                pass

    def serve(self) -> None:
        buffer = b""
        while not self.closed.is_set():
            chunk = self.connection.recv(4096)
            if not chunk:
                return
            buffer += chunk
            if len(buffer) > MAX_REQUEST_BYTES:
                return
            while True:
                # Interleaved data from the client (RTCP receiver reports) is skipped.
                if buffer[:1] == b"$":
                    if len(buffer) < 4:
                        break
                    size = struct.unpack(">H", buffer[2:4])[0]
                    if len(buffer) < 4 + size:
                        break
                    buffer = buffer[4 + size :]
                    continue
                end = buffer.find(b"\r\n\r\n")
                if end < 0:
                    break
                request, buffer = buffer[:end].decode("ascii", "replace"), buffer[end + 4 :]
                self.handle(request)

    def handle(self, request: str) -> None:
        lines = request.split("\r\n")
        parts = lines[0].split(" ")
        if len(parts) < 2:
            raise ValueError("malformed request")
        method, url = parts[0], parts[1]
        headers = {}
        for line in lines[1:]:
            name, _, value = line.partition(":")
            headers[name.strip().lower()] = value.strip()
        cseq = headers.get("cseq", "0")

        if method == "OPTIONS":
            self.reply(cseq, headers={"Public": "OPTIONS, DESCRIBE, SETUP, PLAY, TEARDOWN, GET_PARAMETER"})
            return
        if not self.authorized(headers):
            self.reply(cseq, "401 Unauthorized", {"WWW-Authenticate": 'Basic realm="rtsp-test"'})
            return
        if method == "DESCRIBE":
            if self.options.expect_query and not url.endswith("?" + self.options.expect_query):
                self.reply(cseq, "404 Not Found")
                return
            sdp = (
                "v=0\r\n"
                "o=- 0 0 IN IP4 127.0.0.1\r\n"
                "s=rtsp-test\r\n"
                "c=IN IP4 0.0.0.0\r\n"
                "t=0 0\r\n"
                f"m=video 0 RTP/AVP {PAYLOAD_TYPE}\r\n"
                f"a=framerate:{self.options.fps}\r\n"
                "a=control:track1\r\n"
            ).encode("ascii")
            self.reply(cseq, headers={"Content-Base": url.rstrip("/") + "/", "Content-Type": "application/sdp"}, body=sdp)
        elif method == "SETUP":
            transport = headers.get("transport", "")
            if "RTP/AVP/TCP" not in transport:
                # With --expect-query a client that ever asked for another transport gets none,
                # so a silent fall-back to TCP cannot hide that it tried.
                self.refused_transport = bool(self.options.expect_query)
                self.reply(cseq, "461 Unsupported Transport")
                return
            if self.refused_transport:
                self.reply(cseq, "461 Unsupported Transport")
                return
            for field in transport.split(";"):
                if field.startswith("interleaved="):
                    self.channel = int(field.split("=")[1].split("-")[0])
            self.reply(
                cseq,
                headers={
                    "Transport": f"RTP/AVP/TCP;unicast;interleaved={self.channel}-{self.channel + 1}",
                    "Session": f"{self.session};timeout=60",
                },
            )
        elif method == "PLAY":
            self.reply(cseq, headers={"Session": self.session, "Range": "npt=0.000-"})
            if not self.playing.is_set():
                self.playing.set()
                threading.Thread(target=self.stream, daemon=True).start()
        elif method == "TEARDOWN":
            self.reply(cseq, headers={"Session": self.session})
            self.closed.set()
        else:  # GET_PARAMETER and anything else used as a keep-alive
            self.reply(cseq, headers={"Session": self.session})

    def stream(self) -> None:
        options = self.options
        started = time.monotonic()
        sequence = 0
        index = 0
        ssrc = 0x4C494345
        interval = 1.0 / options.fps
        try:
            while not self.closed.is_set():
                elapsed = time.monotonic() - started
                if options.close_after and elapsed >= options.close_after:
                    self.connection.shutdown(socket.SHUT_RDWR)
                    self.closed.set()
                    return
                if options.silent_after and elapsed >= options.silent_after:
                    time.sleep(0.2)
                    continue

                tables, scan = split_jpeg(render_frame(index))
                timestamp = (index * 90000 // options.fps) & 0xFFFFFFFF
                offset = 0
                while offset < len(scan):
                    fragment = scan[offset : offset + MAX_FRAGMENT]
                    last = offset + len(fragment) >= len(scan)
                    rtp = struct.pack(">BBHII", 0x80, PAYLOAD_TYPE | (0x80 if last else 0), sequence & 0xFFFF, timestamp, ssrc)
                    # Type 1 (4:2:0), Q = 255: the tables travel in the first packet of each frame.
                    jpeg_header = struct.pack(">B3sBBBB", 0, offset.to_bytes(3, "big"), 1, 255, WIDTH // 8, HEIGHT // 8)
                    if offset == 0:
                        jpeg_header += struct.pack(">BBH", 0, 0, len(tables)) + tables
                    packet = rtp + jpeg_header + fragment
                    self.send(b"$" + bytes([self.channel]) + struct.pack(">H", len(packet)) + packet)
                    sequence += 1
                    offset += len(fragment)
                index += 1
                time.sleep(interval)
        except OSError:
            self.closed.set()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--port", type=int, default=8554)
    parser.add_argument("--fps", type=int, default=10)
    parser.add_argument("--user", default="", help="require Basic authentication with this user name")
    parser.add_argument("--password", default="", help="the password that goes with --user")
    parser.add_argument("--close-after", type=float, default=0, help="close every connection this many seconds after it starts playing")
    parser.add_argument("--silent-after", type=float, default=0, help="stop sending pictures after this many seconds, keeping the connection open")
    parser.add_argument(
        "--expect-query",
        default="",
        help="serve only a client whose address ends with ?QUERY unchanged and that never asks for a transport other than TCP",
    )
    options = parser.parse_args()

    # Loopback only: this is a test tool and must never be reachable from the network.
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind(("127.0.0.1", options.port))
    listener.listen(8)
    print(f"RTSP test server on rtsp://127.0.0.1:{options.port}/live (Ctrl+C stops it)", flush=True)
    try:
        while True:
            connection, _ = listener.accept()
            connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            Client(connection, options).start()
    except KeyboardInterrupt:
        pass
    finally:
        listener.close()


if __name__ == "__main__":
    main()
