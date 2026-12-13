#!/usr/bin/env python3
"""Run the actual worker HTTP/pairing/ledger/validation stack with an explicit test-only backend.

This backend is deterministic protocol scaffolding, not LiMo, model inference, or quality evidence.
The worker source is imported from the caller-supplied checkout; this script never edits it.
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import signal
import struct
import sys
import threading
import time
from pathlib import Path


MODEL_DIGEST = "a" * 64
MOCK_NAME = "DETERMINISTIC_MOCK_NOT_LIMO"


class DeterministicMockBackend:
    def __init__(self, state_dir: Path):
        self._lock = threading.Lock()
        self._state_dir = state_dir
        self._gpu_yielded = False

    def configured_manifest_digest(self):
        override = self._state_dir / "configured-manifest-digest"
        return override.read_text(encoding="ascii").strip() if override.exists() else MODEL_DIGEST

    def models_loaded(self):
        return False

    def request_yield(self):
        with self._lock:
            self._gpu_yielded = True
        return {"state": "yielded", "modelsUnloaded": True, "resumable": False}

    def resume(self):
        with self._lock:
            self._gpu_yielded = False
        return {"state": "available", "resumed": True, "modelsLoaded": False,
                "modelsLoadedByRequest": False, "resumable": False}

    def health(self):
        return {
            "ready": True,
            "backend": MOCK_NAME,
            "reason": "Explicit integration-test mock; no LiMo code or model weights are executed.",
            "modelManifestDigest": MODEL_DIGEST,
        }

    def infer(self, request, cancelled=lambda: False, progress=lambda stage: None):
        if request["sceneKey"].startswith("cancel-block-"):
            progress("inference")
            while not cancelled():
                time.sleep(0.01)
            raise InterruptedError("deterministic test mock observed cancellation")

        progress("preparing")
        transforms = []
        for frame in request["frames"]:
            encoded = frame["data"]
            image = base64.b64decode(encoded, validate=True)
            if len(image) < 24 or image[:8] != b"\x89PNG\r\n\x1a\n" or image[12:16] != b"IHDR":
                raise ValueError("test mock only accepts real PNG frame inputs")
            width, height = struct.unpack(">II", image[16:24])
            if width < 32 or height < 32:
                raise ValueError("test mock input PNG dimensions are invalid")
            model_width = (width + 31) // 32 * 32
            model_height = (height + 31) // 32 * 32
            pad_left = (model_width - width) // 2
            pad_right = model_width - width - pad_left
            pad_top = (model_height - height) // 2
            pad_bottom = model_height - height - pad_top
            transforms.append({
                "inputWidth": width, "inputHeight": height,
                "decodeWidth": width, "decodeHeight": height,
                "decodeScaleX": 1.0, "decodeScaleY": 1.0,
                "contentWidth": width, "contentHeight": height,
                "padLeft": pad_left, "padRight": pad_right,
                "padTop": pad_top, "padBottom": pad_bottom,
                "modelWidth": model_width, "modelHeight": model_height,
                "modelScaleX": 1.0, "modelScaleY": 1.0,
                "scaleX": 1.0, "scaleY": 1.0,
                "method": "limo-aspect-preserve-center-pad-grid32",
            })

        from olfx_worker.canonical import canonical_sha256
        from olfx_worker.temporal import temporal_support

        timestamps = [frame["timestampMs"] for frame in request["frames"]]
        supported, unresolved = temporal_support(request["startMs"], request["endMs"], timestamps)
        samples = []
        for index, timestamp in enumerate(timestamps):
            offset = (index + 1) / 10.0
            samples.append({
                "timestampMs": timestamp,
                "radiance": [offset, offset + 0.1, offset + 0.2, offset + 0.3, offset + 0.4, offset + 0.5],
                "coverage": [True, True],
                "channelCoverage": [True] * 6,
                "geometryValidFraction": 0.8,
                "visibleProbeFraction": 0.5,
            })
        result = {
            "contractVersion": "radiance-v1",
            "orientation": "olfx-camera-v1",
            "colorSpace": "linear-srgb",
            "projection": "equirectangular",
            "profileId": request["profile"]["id"],
            "modelManifestDigest": MODEL_DIGEST,
            "applicabilityRangeMs": [request["startMs"], request["endMs"]],
            "supportedRangesMs": supported,
            "unresolvedRangesMs": unresolved,
            "observedFrameTimestampsMs": timestamps,
            "inputTransforms": transforms,
            "resolution": {"width": 2, "height": 1},
            "coverage": [True, True],
            "channelCoverage": [True] * 6,
            "samples": samples,
            "provenance": {
                "testBackend": MOCK_NAME,
                "upstream": "cf6a1fa84c808dfa810ca4acffabcec4c1de187d",
                "moge": "9642cf99a13fd829a4f7934fd8dab17e7091da9d",
                "exposuresEV": [0, -3],
                "steps": 20,
                "sphereTypes": ["sphere_0"],
                "temporalPaddingFrames": 0,
                "reconstruction": "mirror-reflection-equirect-bilinear-v1",
            },
        }
        result["artifactSha256"] = canonical_sha256(result)
        progress("reconstructing")
        return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--worker-source", required=True, type=Path)
    parser.add_argument("--state-dir", required=True, type=Path)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--bootstrap-code", default="ABCDEFG234567")
    parser.add_argument("--drop-first-pair-response", action="store_true")
    parser.add_argument("--drop-first-confirm-response", action="store_true")
    parser.add_argument("--drop-first-confirm-before-activation", action="store_true")
    parser.add_argument("--drop-first-cancel-response", action="store_true")
    parser.add_argument("--drop-first-revoke-response", action="store_true")
    parser.add_argument("--pair-response-delay-ms", type=int, default=0)
    args = parser.parse_args()

    source = args.worker_source.resolve()
    if not (source / "src" / "olfx_worker" / "server.py").is_file():
        parser.error("--worker-source must be the actual illumination-worker source checkout")
    if args.pair_response_delay_ms < 0 or args.pair_response_delay_ms > 10_000:
        parser.error("pair response delay must be within 0..10000ms")
    if not 0 < args.port < 65536:
        parser.error("port must be a nonzero TCP port")
    if not args.bootstrap_code.isascii() or not 8 <= len(args.bootstrap_code) <= 64:
        parser.error("bootstrap code must be 8..64 ASCII characters")
    sys.path.insert(0, str(source / "src"))

    from olfx_worker.ledger import JobLedger
    from olfx_worker.pairing import PairingService
    from olfx_worker.server import BoundedThreadingHTTPServer, handler_for
    from olfx_worker.service import JobService

    args.state_dir.mkdir(mode=0o700, parents=True, exist_ok=True)
    os.chmod(args.state_dir, 0o700)
    ledger = JobLedger(args.state_dir / "jobs.sqlite3")
    bootstrap_code = args.bootstrap_code
    pairing = PairingService(ledger, bootstrap_code=bootstrap_code)
    backend = DeterministicMockBackend(args.state_dir)
    service = JobService(backend, ledger=ledger)
    admin_token = "test-only-local-admin-token-never-returned-" + os.urandom(32).hex()
    base_handler = handler_for(service, admin_token, pairing)
    drops = {
        "/v1/pair": int(args.drop_first_pair_response),
        "/v1/pair/confirm": int(args.drop_first_confirm_response),
        "/v1/pair/cancel": int(args.drop_first_cancel_response),
        "/v1/pair/revoke": int(args.drop_first_revoke_response),
    }
    drop_lock = threading.Lock()
    drop_before_confirm = int(args.drop_first_confirm_before_activation)

    class IntegrationHandler(base_handler):
        def do_GET(self):
            if self.path == "/v1/capabilities":
                hold_control = args.state_dir / "control-hold-next-capabilities"
                if hold_control.exists():
                    hold_control.unlink()
                    (args.state_dir / "capabilities-waiting").write_text("waiting", encoding="ascii")
                    deadline = time.monotonic() + 30
                    while not (args.state_dir / "release-capabilities").exists():
                        if time.monotonic() >= deadline:
                            (args.state_dir / "capabilities-hold-timeout").write_text("timeout", encoding="ascii")
                            break
                        time.sleep(0.005)
                    release = args.state_dir / "release-capabilities"
                    if release.exists():
                        release.unlink()
            if self.path.startswith("/v1/jobs/"):
                counter = args.state_dir / "job-get-request-count"
                with drop_lock:
                    count = int(counter.read_text(encoding="ascii")) if counter.exists() else 0
                    counter.write_text(str(count + 1), encoding="ascii")
                hold_control = args.state_dir / "control-hold-next-job-get"
                if hold_control.exists():
                    hold_control.unlink()
                    (args.state_dir / "job-get-waiting").write_text("waiting", encoding="ascii")
                    deadline = time.monotonic() + 30
                    while not (args.state_dir / "release-job-get").exists():
                        if time.monotonic() >= deadline:
                            (args.state_dir / "job-get-hold-timeout").write_text("timeout", encoding="ascii")
                            break
                        time.sleep(0.005)
                    release = args.state_dir / "release-job-get"
                    if release.exists():
                        release.unlink()
            super().do_GET()

        def do_POST(self):
            nonlocal drop_before_confirm
            if self.path == "/v1/jobs":
                counter = args.state_dir / "job-submit-request-count"
                with drop_lock:
                    count = int(counter.read_text(encoding="ascii")) if counter.exists() else 0
                    counter.write_text(str(count + 1), encoding="ascii")
            elif self.path.startswith("/v1/jobs/") and self.path.endswith("/cancel"):
                counter = args.state_dir / "job-cancel-request-count"
                with drop_lock:
                    count = int(counter.read_text(encoding="ascii")) if counter.exists() else 0
                    counter.write_text(str(count + 1), encoding="ascii")
            if self.path == "/v1/pair":
                drop_control = args.state_dir / "control-drop-next-pair-before-recording"
                if drop_control.exists():
                    drop_control.unlink()
                    (args.state_dir / "pair-dropped-before-worker").write_text("no ledger reservation", encoding="ascii")
                    self.close_connection = True
                    try:
                        self.connection.shutdown(2)
                    except OSError:
                        pass
                    return
                delay_control = args.state_dir / "control-delay-next-pair-before-recording-ms"
                if delay_control.exists():
                    delay_ms = int(delay_control.read_text(encoding="ascii"))
                    delay_control.unlink()
                    if not 0 <= delay_ms <= 10_000:
                        raise ValueError("pair control delay outside bounds")
                    (args.state_dir / "pair-waiting-before-recording").write_text("waiting", encoding="ascii")
                    time.sleep(delay_ms / 1000.0)
            if self.path == "/v1/pair/confirm":
                with drop_lock:
                    should_drop_before_activation = drop_before_confirm > 0
                    if should_drop_before_activation:
                        drop_before_confirm -= 1
                if should_drop_before_activation:
                    marker = args.state_dir / "drop-confirm-before-activation"
                    marker.write_text("request never reached PairingService.confirm", encoding="ascii")
                    self.close_connection = True
                    try:
                        self.connection.shutdown(2)
                    except OSError:
                        pass
                    return
            super().do_POST()

        def _send(self, status, value):
            if self.path == "/v1/capabilities":
                control = args.state_dir / "control-not-ready-capabilities-response"
                if control.exists():
                    control.unlink()
                    backend_health = value.get("backend") if isinstance(value, dict) else None
                    if isinstance(backend_health, dict):
                        backend_health["ready"] = False
                        backend_health["reason"] = "deterministic test response: worker not ready after DELETE"
                        backend_health["modelManifestDigest"] = None
            if self.path.startswith("/v1/jobs/") and self.path.endswith("/cancel"):
                hold_control = args.state_dir / "control-hold-next-job-cancel-response"
                if hold_control.exists():
                    hold_control.unlink()
                    (args.state_dir / "job-cancel-response-waiting").write_text("waiting", encoding="ascii")
                    deadline = time.monotonic() + 30
                    while not (args.state_dir / "release-job-cancel-response").exists():
                        if time.monotonic() >= deadline:
                            (args.state_dir / "job-cancel-response-timeout").write_text("timeout", encoding="ascii")
                            break
                        time.sleep(0.005)
                    release = args.state_dir / "release-job-cancel-response"
                    if release.exists():
                        release.unlink()
            if self.path == "/v1/jobs":
                malformed = args.state_dir / "control-malform-next-job-response"
                if malformed.exists():
                    malformed.unlink()
                    (args.state_dir / "job-submit-response-malformed").write_text(
                        value.get("jobId", "accepted"), encoding="ascii")
                    return super()._send(status, {
                        "jobId": "not-a-worker-guid", "status": value.get("status", "queued"),
                        "cursor": value.get("cursor", 0), "result": value.get("result"), "error": value.get("error")
                    })
            if self.path == "/v1/jobs/lookup":
                hold_control = args.state_dir / "control-hold-next-job-lookup-response"
                if hold_control.exists():
                    hold_control.unlink()
                    (args.state_dir / "job-lookup-response-waiting").write_text("waiting", encoding="ascii")
                    deadline = time.monotonic() + 30
                    while not (args.state_dir / "release-job-lookup-response").exists():
                        if time.monotonic() >= deadline:
                            (args.state_dir / "job-lookup-response-hold-timeout").write_text("timeout", encoding="ascii")
                            break
                        time.sleep(0.005)
                    release = args.state_dir / "release-job-lookup-response"
                    if release.exists():
                        release.unlink()
                control = args.state_dir / "control-fail-next-job-lookup-response"
                if control.exists():
                    control.unlink()
                    (args.state_dir / "job-lookup-response-failed").write_text("response fault injected", encoding="ascii")
                    return super()._send(503, {"error": "receipt_store_unavailable"})
            if self.path == "/v1/jobs":
                drop_control = args.state_dir / "control-drop-next-job-response"
                if drop_control.exists():
                    drop_control.unlink()
                    (args.state_dir / "job-submit-response-dropped").write_text(
                        value.get("jobId", "accepted"), encoding="ascii")
                    self.close_connection = True
                    try:
                        self.connection.shutdown(2)
                    except OSError:
                        pass
                    return
            if self.path == "/v1/pair/revoke":
                counter = args.state_dir / "pair-revoke-response-count"
                with drop_lock:
                    count = int(counter.read_text(encoding="ascii")) if counter.exists() else 0
                    counter.write_text(str(count + 1), encoding="ascii")
            if self.path == "/v1/pair" and args.pair_response_delay_ms:
                marker = args.state_dir / "pair-response-received"
                marker.write_text("received", encoding="ascii")
                time.sleep(args.pair_response_delay_ms / 1000.0)
            should_drop = False
            with drop_lock:
                if drops.get(self.path, 0) > 0:
                    drops[self.path] -= 1
                    should_drop = True
            if should_drop:
                marker = args.state_dir / ("drop-" + self.path.rsplit("/", 1)[-1])
                marker.write_text("dropped-after-durable-transition", encoding="ascii")
                self.close_connection = True
                if self.path == "/v1/pair/revoke":
                    # Headers establish a successful HTTP response, but the JSON body is
                    # truncated. This prevents a transport-level retry from disguising
                    # whether the plugin retains the credential for its own retry.
                    data = json.dumps(value, separators=(",", ":"), allow_nan=False).encode()
                    self.send_response(status)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(data)))
                    self.send_header("Cache-Control", "no-store")
                    self.end_headers()
                    self.wfile.flush()
                try:
                    self.connection.shutdown(2)
                except OSError:
                    pass
                return
            super()._send(status, value)

    server = BoundedThreadingHTTPServer(("127.0.0.1", args.port), IntegrationHandler)
    stop = threading.Event()
    signal.signal(signal.SIGTERM, lambda _signum, _frame: stop.set())
    signal.signal(signal.SIGINT, lambda _signum, _frame: stop.set())
    runner = threading.Thread(target=server.serve_forever, daemon=True)
    runner.start()
    print(json.dumps({
        "event": "ready",
        "baseUrl": f"http://127.0.0.1:{server.server_port}",
        "backend": MOCK_NAME,
        "modelManifestDigest": MODEL_DIGEST,
    }), flush=True)
    try:
        while not stop.wait(0.05):
            if not runner.is_alive():
                raise RuntimeError("actual worker HTTP server thread exited")
    finally:
        server.shutdown()
        server.server_close()
        service.close()
        pairing.close()


if __name__ == "__main__":
    main()
