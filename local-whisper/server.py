"""Local Whisper for STTpro: faster-whisper behind an OpenAI-compatible endpoint on 127.0.0.1.

STTpro starts this process with its own process ID; when STTpro goes away (even by crashing)
the server exits, so it never lingers holding GPU memory.
"""
import argparse
import ctypes
import io
import json
import os
import site
import threading
import time
import wave
from email.parser import BytesParser
from email.policy import HTTP
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

MAX_BODY = 200 * 1024 * 1024
IDLE_UNLOAD_SECONDS = 15 * 60
# int8_float16 needs about 2 GB of GPU memory for large-v3 (float16 needs over 3 GB) at similar speed.
ATTEMPTS = [("cuda", "int8_float16"), ("cpu", "int8")]


def log(message):
    print(message, flush=True)


def add_cuda_dlls():
    """faster-whisper on Windows finds cuBLAS/cuDNN from the nvidia-* pip packages only if told where they are."""
    for base in site.getsitepackages():
        for path in (Path(base) / "nvidia").glob("*/bin"):
            os.add_dll_directory(str(path))
            os.environ["PATH"] = str(path) + os.pathsep + os.environ.get("PATH", "")


class Engine:
    def __init__(self):
        self.lock = threading.Lock()
        self.model = self.name = self.device = None
        self.last_used = time.monotonic()

    def _load(self, name, attempts=ATTEMPTS):
        import numpy as np
        from faster_whisper import WhisperModel

        if self.model is not None and self.name == name:
            return
        self.model = None
        error = None
        for device, compute in attempts:
            started = time.monotonic()
            try:
                try:
                    model = WhisperModel(name, device=device, compute_type=compute, local_files_only=True)
                except FileNotFoundError:  # includes huggingface_hub's "not in the local cache"
                    log(f"Downloading model '{name}' (first use)...")
                    model = WhisperModel(name, device=device, compute_type=compute)
                if device == "cuda":
                    # A GPU without cuBLAS/cuDNN loads fine but fails on first use: find out now.
                    list(model.transcribe(np.zeros(16000, dtype=np.float32), language="en")[0])
                self.model, self.name, self.device = model, name, device
                log(f"Loaded '{name}' on {device} ({compute}) in {time.monotonic() - started:.1f}s")
                return
            except Exception as e:
                log(f"'{name}' on {device} not available: {e}")
                error = e
        raise RuntimeError(f"Could not load Whisper model '{name}': {error}")

    def warm(self, name):
        with self.lock:
            try:
                self._load(name)
            except Exception as e:
                log(f"Warm-up failed: {e}")
            self.last_used = time.monotonic()

    def transcribe(self, audio, name, language):
        with self.lock:
            try:
                self._load(name)
                try:
                    return self._run(audio, language)
                except RuntimeError as e:  # e.g. another program took the GPU memory
                    if self.device != "cuda":
                        raise
                    log(f"GPU transcription failed ({e}); retrying on CPU")
                    self.model = None
                    self._load(name, ATTEMPTS[1:])
                    return self._run(audio, language)
            finally:
                self.last_used = time.monotonic()

    def _run(self, audio, language):
        # VAD drops silence up front: Whisper invents words when given silence.
        beam_size = 5 if self.device == "cuda" else 1  # the CPU is slow enough already
        segments, info = self.model.transcribe(audio, language=language, beam_size=beam_size, vad_filter=True,
                                               condition_on_previous_text=False)
        return list(segments), info

    def unload_when_idle(self):
        while True:
            time.sleep(30)
            with self.lock:
                if self.model is not None and time.monotonic() - self.last_used > IDLE_UNLOAD_SECONDS:
                    self.model = None
                    log("Unloaded the model after being idle")


ENGINE = Engine()


def read_wav(data):
    import numpy as np

    with wave.open(io.BytesIO(data)) as w:
        if (w.getnchannels(), w.getsampwidth(), w.getframerate()) != (1, 2, 16000):
            raise ValueError("expected 16 kHz mono 16-bit WAV")
        frames = w.readframes(w.getnframes())
    frames = frames[: len(frames) // 2 * 2]
    return np.frombuffer(frames, dtype=np.int16).astype(np.float32) / 32768


def parse_form(content_type, body):
    head = b"Content-Type: " + content_type.encode("latin-1") + b"\r\n\r\n"
    message = BytesParser(policy=HTTP).parsebytes(head + body)
    if not message.is_multipart():
        raise ValueError("expected multipart/form-data")
    return {p.get_param("name", header="content-disposition"): p.get_payload(decode=True)
            for p in message.iter_parts()}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def reply(self, status, payload):
        body = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        if status >= 400:
            self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)

    def fail(self, status, message):
        self.reply(status, {"error": {"message": message}})

    def do_GET(self):
        if self.path == "/health":
            return self.reply(200, {"ok": True, "loaded": ENGINE.model is not None, "device": ENGINE.device})
        self.fail(404, "not found")

    def do_POST(self):
        if self.headers.get("Origin"):  # a web page has no business here
            return self.fail(403, "browser requests are not allowed")
        length = int(self.headers.get("Content-Length") or -1)
        if not 0 <= length <= MAX_BODY:
            return self.fail(411 if length < 0 else 413, "missing or oversized body")
        body = self.rfile.read(length)
        if self.path == "/warm":
            name = json.loads(body or b"{}").get("model") or "large-v3"
            threading.Thread(target=ENGINE.warm, args=(name,), daemon=True).start()
            return self.reply(202, {"ok": True})
        if self.path != "/v1/audio/transcriptions":
            return self.fail(404, "not found")
        try:
            form = parse_form(self.headers.get("Content-Type", ""), body)
            audio = read_wav(form["file"])
        except Exception as e:
            return self.fail(400, f"bad request: {e!r}")
        name = (form.get("model") or b"").decode().strip() or "large-v3"
        language = (form.get("language") or b"").decode().strip() or None
        started = time.monotonic()
        try:
            segments, info = ENGINE.transcribe(audio, name, language)
        except Exception as e:
            log(f"Transcription failed: {e!r}")
            return self.fail(500, str(e))
        log(f"Transcribed {len(audio) / 16000:.1f}s in {time.monotonic() - started:.2f}s on {ENGINE.device}")
        self.reply(200, {
            "task": "transcribe",
            "language": info.language,
            "duration": len(audio) / 16000,
            "text": " ".join(s.text.strip() for s in segments),
            "segments": [{"id": i, "start": s.start, "end": s.end, "text": s.text, "avg_logprob": s.avg_logprob,
                          "no_speech_prob": s.no_speech_prob} for i, s in enumerate(segments)],
        })


class Server(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = False  # on Windows "reuse" would let two servers share the port


def exit_with_parent(pid):
    # Not a blocking stdin read: on Windows that hangs DLL loading, and so loading the model.
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.restype = ctypes.c_void_p
    kernel32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
    handle = kernel32.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if handle:
        kernel32.WaitForSingleObject(handle, 0xFFFFFFFF)
    os._exit(0)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=8917)
    parser.add_argument("--parent", type=int, required=True, help="exit when this process does")
    args = parser.parse_args()
    add_cuda_dlls()
    server = Server(("127.0.0.1", args.port), Handler)
    threading.Thread(target=exit_with_parent, args=(args.parent,), daemon=True).start()
    threading.Thread(target=ENGINE.unload_when_idle, daemon=True).start()
    log(f"Listening on 127.0.0.1:{args.port}")
    server.serve_forever()


if __name__ == "__main__":
    main()
