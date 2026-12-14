# RTSP test tools

A way to try the network camera (Pasul 9, `docs/camera-retea.md`) without a real IP camera.
Both tools use only this computer: the server listens on `127.0.0.1` and must stay that way.

## `server.py` — a minimal RTSP server

Serves one generated 640 x 480 stream (Motion JPEG over RTP, RFC 2435), over TCP only (RTP
interleaved in the RTSP connection). Needs Pillow, which the ML environment has.

```powershell
.\ml\.venv\Scripts\python.exe -I .\tools\rtsp-test\server.py --port 8554
```

Address to set in the application (Settings, as an administrator): `rtsp://127.0.0.1:8554/live`.

| Option | Effect |
|---|---|
| `--port N` | the port (default 8554) |
| `--fps N` | pictures per second (default 10) |
| `--user U --password P` | require Basic authentication |
| `--close-after S` | close every connection S seconds after it starts playing (the application reconnects) |
| `--silent-after S` | stop sending pictures after S seconds but keep the connection open (the read time limit ends it) |
| `--expect-query Q` | serve only a client whose address ends with `?Q` unchanged and that never asks for a transport other than TCP (shows that words such as `udp` in the query are not read as options) |

Stopping the server while the application shows the stream is the "camera gone for good" case:
the application tries to reconnect three times, then closes the camera with a message.

It is a test tool: one fixed stream, Basic authentication only (no Digest), no UDP, no TLS.

## `probe/` — the real camera service against that server

A console program that drives `Licenta/Services/OpenCvCameraService.cs` (OpenCV + FFmpeg, the
code the application runs) against `server.py` and prints one line per check: opening, picture
format, credentials (right, wrong, missing), a port nobody listens on, a peer that never
answers (the open time limit), cancelling an open, a stream that breaks and is reopened, a
camera that is lost, closing during a silent read, and that the log holds no address, user
name or password. Exit code 0 only when every check passed. It takes about a minute and a half.

It is not part of `Licenta.slnx` (it needs Windows, the ML Python environment and free loopback
ports), so `dotnet build Licenta.slnx` and `dotnet test` do not run it.

```powershell
dotnet run --project .\tools\rtsp-test\probe -- (Resolve-Path .\ml\.venv\Scripts\python.exe).Path (Resolve-Path .\tools\rtsp-test\server.py).Path
```

The lines starting with `[rtsp @ ...]` and `[ WARN:...]` come from FFmpeg and OpenCV on the
error stream; they are expected (a refused login, a time limit reached).
