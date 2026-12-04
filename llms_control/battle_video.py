"""Record a full bout from Unity's isolated arena camera."""

from __future__ import annotations

import asyncio
import json
import math
from pathlib import Path
import re
import shutil
import time
from urllib.parse import urlencode, urlsplit
from uuid import uuid4


FPS = 10
WIDTH, HEIGHT = 640, 400
MAX_JPEG_BYTES = 2 * 1024 * 1024
HEADER_LIMIT = 8192
START_TIMEOUT = 8.0
MAX_FRAME_GAP = 5.0
STREAM_READ_TIMEOUT = 2.0
TERMINAL_TIMEOUT = MAX_FRAME_GAP + 1.0


class VideoError(RuntimeError):
    """A bout video could not be recorded or verified."""


class BattleVideo:
    def __init__(self, unity, destination, log_path):
        self.unity = unity
        self.destination = Path(destination).absolute()
        self.log_path = Path(log_path)
        self.source_path = self.log_path.parent / "video-source.mjpeg"
        self.temporary = self.destination.with_name(f".{self.destination.stem}-{uuid4().hex}.part.mp4")
        self.first_frame_at = self.previous_frame_at = self.last_frame_at = None
        self.last_submitted_at = None
        self.latest_jpeg = None
        self.max_frame_gap = 0.0
        self.native_frames = self.frames = 0
        self.terminal_at = None
        self.source = None
        self.source_created = self.source_complete = False
        self.task = self.first_frame = None
        self.ffmpeg = self.ffprobe = None
        self.identity = None

    async def start(self):
        """Wait for the first matching native frame before the bout starts."""
        if self.task is not None:
            raise VideoError("The bout camera has already started")
        self.ffmpeg = shutil.which("ffmpeg")
        self.ffprobe = shutil.which("ffprobe")
        if not self.ffmpeg or not self.ffprobe:
            raise VideoError("Recording requires ffmpeg and ffprobe on PATH")
        if self.destination.exists() or self.destination.is_symlink():
            raise VideoError(f"Video already exists: {self.destination}")
        self.identity = {key: self.unity.config[key] for key in ("match_id", "round_id", "selection_revision")}
        self.destination.parent.mkdir(parents=True, exist_ok=True)
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self.source = self.source_path.open("xb", buffering=1024 * 1024)
        self.source_created = True
        self.first_frame = asyncio.get_running_loop().create_future()
        self.task = asyncio.create_task(self._capture(), name="battle-video")
        try:
            done, _ = await asyncio.wait((self.task, self.first_frame), timeout=START_TIMEOUT,
                                         return_when=asyncio.FIRST_COMPLETED)
            if self.task in done:
                await self.task
            if self.first_frame not in done:
                raise VideoError("Timed out waiting for the first Unity camera frame")
        except BaseException:
            await self.abort()
            raise

    async def finish(self, terminal_at: float):
        """Capture the terminal frame, then verify and publish one MP4."""
        try:
            return await self._finish(terminal_at)
        except BaseException:
            await self.abort()
            raise

    async def _finish(self, terminal_at):
        if self.task is None or not math.isfinite(terminal_at) or self.first_frame_at is None:
            raise VideoError("Recording is missing a starting frame or terminal timestamp")
        if terminal_at < self.first_frame_at:
            raise VideoError("The first camera frame came after the bout ended")
        self.terminal_at = terminal_at
        try:
            await asyncio.wait_for(asyncio.shield(self.task), timeout=TERMINAL_TIMEOUT)
        except asyncio.TimeoutError as exc:
            raise VideoError("Timed out waiting for a Unity camera frame at the terminal state") from exc
        if not self._complete():
            raise VideoError("Recording stopped before the Unity terminal state")
        if self.last_submitted_at != self.last_frame_at:
            self._submit(self.latest_jpeg)
        self.source.close()
        self.source = None
        self.source_complete = True

        await self._transcode()
        metadata = await self._probe()
        if self.destination.exists() or self.destination.is_symlink():
            raise VideoError(f"Video already exists: {self.destination}")
        self.temporary.replace(self.destination)
        self.source_path.unlink(missing_ok=True)
        return {
            **metadata,
            "path": str(self.destination),
            **self.identity,
            "first_frame_at": self.first_frame_at,
            "last_frame_at": self.last_frame_at,
            "terminal_at": terminal_at,
            "frame_span_seconds": self.last_frame_at - self.first_frame_at,
            "native_frames": self.native_frames,
            "max_frame_gap_seconds": self.max_frame_gap,
            "fps": FPS,
        }

    async def abort(self):
        """Close the stream and remove temporary output, preserving recorded JPEGs."""
        if self.task is not None:
            self.task.cancel()
            await asyncio.gather(self.task, return_exceptions=True)
        if self.first_frame is not None and not self.first_frame.done():
            self.first_frame.cancel()
        if self.source is not None:
            self.source.close()
            self.source = None
        self.temporary.unlink(missing_ok=True)
        if self.source_created and not self.native_frames and not self.source_complete:
            self.source_path.unlink(missing_ok=True)

    def _complete(self):
        # Native JPEG publication can lag the offscreen render. After the first
        # post-terminal publication, the next frame must have begun a new render.
        return (self.terminal_at is not None and self.previous_frame_at is not None
                and self.previous_frame_at >= self.terminal_at)

    async def _capture(self):
        began = last_frame = time.monotonic()
        while not self._complete():
            stream = self._native_frames()
            try:
                async for jpeg, captured_at in stream:
                    if self._complete():
                        return
                    if self.last_frame_at is not None and captured_at <= self.last_frame_at:
                        continue
                    self._record(jpeg, captured_at)
                    last_frame = time.monotonic()
                    if not self.first_frame.done():
                        self.first_frame.set_result(None)
                    if self._complete():
                        return
            except (OSError, asyncio.TimeoutError, asyncio.IncompleteReadError) as exc:
                deadline = began + START_TIMEOUT if self.last_frame_at is None else last_frame + MAX_FRAME_GAP
                if time.monotonic() >= deadline:
                    raise VideoError(f"The Unity camera stopped sending frames ({type(exc).__name__})") from exc
                await asyncio.sleep(0.12)
            finally:
                await stream.aclose()

    async def _native_frames(self):
        url = urlsplit(self.unity.base_url)
        robot_id = self.unity.robot_id
        revision = self.identity["selection_revision"]
        if any(self.unity.config.get(key) != value for key, value in self.identity.items()):
            raise VideoError("Unity changed the recorded match, selection or round")
        if (url.scheme != "http" or url.hostname not in {"127.0.0.1", "::1", "localhost"}
                or url.port is None or url.path not in {"", "/"} or url.username is not None
                or url.query or url.fragment or not re.fullmatch(r"[a-z0-9_]+", robot_id)
                or type(revision) is not int):
            raise VideoError("Camera recording requires a dedicated loopback Unity stream")
        query = urlencode({"selection_revision": revision, "fps": FPS})
        reader, writer = await asyncio.wait_for(asyncio.open_connection(url.hostname, url.port, limit=HEADER_LIMIT),
                                                timeout=STREAM_READ_TIMEOUT)
        try:
            request = (f"GET /stream/{robot_id}?{query} HTTP/1.1\r\nHost: {url.netloc}\r\n"
                       "Accept: multipart/x-mixed-replace\r\nConnection: close\r\n\r\n")
            writer.write(request.encode("ascii"))
            await asyncio.wait_for(writer.drain(), timeout=STREAM_READ_TIMEOUT)
            header = await self._read_header(reader)
            status_line, lines = header.split(b"\r\n", 1)
            status = status_line.split(maxsplit=2)
            if len(status) >= 2 and status[1] == b"503":
                raise ConnectionError("Unity camera is not ready")
            if len(status) < 2 or status[1] != b"200":
                raise VideoError("Unity camera rejected the recording request")
            fields = _headers(lines)
            if (fields.get(b"content-type") != b"multipart/x-mixed-replace; boundary=robot-frame"
                    or fields.get(b"x-robot-id") != robot_id.encode("ascii")
                    or fields.get(b"x-selection-revision") != str(revision).encode("ascii")):
                raise VideoError("Unity camera returned a different selection or incompatible MJPEG stream")
            while True:
                boundary = await asyncio.wait_for(reader.readuntil(b"\r\n"), timeout=STREAM_READ_TIMEOUT)
                if boundary != b"--robot-frame\r\n":
                    raise VideoError("Invalid Unity MJPEG boundary")
                fields = _headers(await self._read_header(reader))
                try:
                    size = int(fields[b"content-length"])
                    captured_at = float(fields[b"x-frame-updated-at"])
                except (KeyError, ValueError) as exc:
                    raise VideoError("Unity camera frame is missing its size or timestamp") from exc
                if (fields.get(b"content-type") != b"image/jpeg" or not 0 < size <= MAX_JPEG_BYTES
                        or not math.isfinite(captured_at) or captured_at <= 0):
                    raise VideoError("Invalid Unity JPEG headers")
                body = await asyncio.wait_for(reader.readexactly(size + 2), timeout=STREAM_READ_TIMEOUT)
                if not (body.startswith(b"\xff\xd8") and body.endswith(b"\xff\xd9\r\n")):
                    raise VideoError("Unity camera returned an incomplete JPEG")
                yield body[:-2], captured_at
        finally:
            writer.close()
            try:
                await asyncio.wait_for(writer.wait_closed(), timeout=STREAM_READ_TIMEOUT)
            except (OSError, asyncio.TimeoutError):
                pass

    @staticmethod
    async def _read_header(reader):
        try:
            return (await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=STREAM_READ_TIMEOUT))[:-4]
        except asyncio.LimitOverrunError as exc:
            raise VideoError("Unity camera emitted an oversized header") from exc

    def _record(self, jpeg, captured_at):
        if self.first_frame_at is None:
            self.first_frame_at = captured_at
        else:
            gap = captured_at - self.last_frame_at
            if gap > MAX_FRAME_GAP:
                raise VideoError(f"Unity camera has an unrecorded gap of {gap:.2f}s")
            self.max_frame_gap = max(self.max_frame_gap, gap)
        index = round((captured_at - self.first_frame_at) * FPS)
        while self.frames < index:
            self._submit(self.latest_jpeg)
        if self.frames == index:
            self._submit(jpeg)
            self.last_submitted_at = captured_at
        self.latest_jpeg = jpeg
        self.previous_frame_at = self.last_frame_at
        self.last_frame_at = captured_at
        self.native_frames += 1

    def _submit(self, jpeg):
        try:
            self.source.write(jpeg)
        except OSError as exc:
            raise VideoError("Could not write the arena camera source") from exc
        self.frames += 1

    async def _transcode(self):
        await self._run_tool([
            self.ffmpeg, "-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-xerror",
            "-f", "image2pipe", "-framerate", str(FPS), "-c:v", "mjpeg", "-threads", "1",
            "-i", str(self.source_path), "-an", "-filter_threads", "1",
            "-vf", f"scale={WIDTH}:{HEIGHT}:flags=fast_bilinear,setsar=1,format=yuv420p",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "23", "-threads", "1",
            "-movflags", "+faststart", "-f", "mp4", str(self.temporary),
        ], timeout=max(45.0, self.frames / FPS))

    async def _probe(self):
        stdout = await self._run_tool([
            self.ffprobe, "-v", "error", "-select_streams", "v:0", "-count_frames",
            "-show_entries", "stream=codec_name,width,height,pix_fmt,nb_read_frames,duration",
            "-of", "json", str(self.temporary),
        ], timeout=max(30.0, self.frames / FPS), capture=True)
        try:
            streams = json.loads(stdout)["streams"]
            stream, = streams
            frames, duration = int(stream["nb_read_frames"]), float(stream["duration"])
        except (TypeError, KeyError, ValueError) as exc:
            raise VideoError("ffprobe could not read the completed MP4") from exc
        if (stream.get("codec_name") != "h264" or stream.get("pix_fmt") != "yuv420p"
                or (stream.get("width"), stream.get("height")) != (WIDTH, HEIGHT)
                or frames != self.frames or not math.isfinite(duration) or duration <= 0
                or abs(duration - frames / FPS) > 1 / FPS):
            raise VideoError("The completed MP4 did not match the captured frame sequence")
        return {"width": WIDTH, "height": HEIGHT, "codec": "h264", "frames": frames,
                "duration_seconds": duration, "bytes": self.temporary.stat().st_size}

    async def _run_tool(self, command, timeout, capture=False):
        name = Path(command[0]).name
        with self.log_path.open("ab") as log:
            process = await asyncio.create_subprocess_exec(
                *command, stdin=asyncio.subprocess.DEVNULL,
                stdout=asyncio.subprocess.PIPE if capture else asyncio.subprocess.DEVNULL, stderr=log,
            )
            try:
                stdout, _ = await asyncio.wait_for(process.communicate(), timeout=timeout)
            except (asyncio.TimeoutError, asyncio.CancelledError) as exc:
                if process.returncode is None:
                    process.kill()
                    await process.communicate()
                if isinstance(exc, asyncio.CancelledError):
                    raise
                raise VideoError(f"{name} timed out. Complete source: {self.source_path}") from exc
        if process.returncode:
            raise VideoError(f"{name} exited with status {process.returncode}. Complete source: {self.source_path}")
        return stdout


def _headers(data):
    fields = {}
    for line in data.split(b"\r\n"):
        key, colon, value = line.partition(b":")
        if not colon or key.lower() in fields:
            raise VideoError("Invalid Unity camera headers")
        fields[key.lower()] = value.strip()
    return fields
