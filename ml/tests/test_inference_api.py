"""Inspection sessions through the HTTP API, with the tiny fake models on the CPU.

A model is trained once (fake models, the same dataset as the training tests); the server then
loads it from disk exactly as the application would, and the predictions of the endpoint are
compared with ``Bundle.predict`` and with what the training job's test evaluation produced.
"""

from __future__ import annotations

import base64
import io
import os
import struct
import subprocess
import threading
import zlib
from collections.abc import Callable, Iterator, Mapping
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import numpy as np
import pytest
from fastapi.testclient import TestClient
from PIL import Image

from conftest import BASE_URL, TEST_PORT, JobControls, assert_error, fake_job_kinds, wait_for
from licenta_ml.inference import engine as engine_module
from licenta_ml.server.app import create_app
from licenta_ml.server.config import Settings
from licenta_ml.training import artifacts
from licenta_ml.training.artifacts import FILE_NAMES, load_bundle
from licenta_ml.training.params import TrainingParams
from licenta_ml.training.pipeline import run_training
from training_synthetic import FakeLog, RecordingContext, TrainingDataset, fake_factories, png_bytes, small_dataset

SECRET = "C:/Users/someone/secret-folder"
MAX_BODY = 12 * 1024 * 1024
PREDICT_FIELDS = {
    "is_defect", "defect_probability", "threshold", "defect_type", "scores", "defect_pixels", "mask_png", "inference_ms",
}
SESSION_FIELDS = {"session_id", "device", "classes", "threshold", "load_ms", "warmup_ms"}


@dataclass
class Trained:
    dataset: TrainingDataset
    params: dict[str, Any]
    result: dict[str, Any]
    test_predictions: list[Any]

    @property
    def model_dir(self) -> str:
        return str(self.params["output_dir"])

    @property
    def hashes(self) -> dict[str, str]:
        return {key: entry["sha256"] for key, entry in self.result["models"].items()}

    @property
    def open_body(self) -> dict[str, Any]:
        return {"model_dir": self.model_dir, "sha256": self.hashes}

    def path(self, image_id: int) -> str:
        return next(image["path"] for image in self.dataset.images if image["id"] == image_id)


@pytest.fixture(scope="module")
def trained(tmp_path_factory: pytest.TempPathFactory) -> Iterator[Trained]:
    dataset = small_dataset(tmp_path_factory.mktemp("inference"))
    params = dataset.params(max_epochs=2)
    recorded: list[Any] = []
    original = artifacts.Bundle.predict

    def recording(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        predictions = original(self, images, check_cancelled)
        recorded.extend(predictions)
        return predictions

    patch = pytest.MonkeyPatch()
    patch.setattr(artifacts.Bundle, "predict", recording)
    try:
        result = run_training(
            dataset.root, TrainingParams.model_validate(params), RecordingContext(),
            factories=fake_factories(), device="cpu",
        )
    finally:
        patch.undo()
    yield Trained(dataset, params, result, recorded)


@pytest.fixture
def settings(token: str, trained: Trained) -> Settings:
    return Settings(token=token.encode("ascii"), data_root=trained.dataset.root, max_body_bytes=MAX_BODY)


@dataclass
class Server:
    client: TestClient
    log: FakeLog
    controls: JobControls

    def open(self, trained: Trained) -> dict[str, Any]:
        response = self.client.post("/inference/sessions", json=trained.open_body)
        assert response.status_code == 201, response.text
        return dict(response.json())

    def predict_path(self, session_id: str, path: str) -> Any:
        return self.client.post(f"/inference/sessions/{session_id}/predict", json={"path": path})

    def predict_body(self, session_id: str, data: bytes, content_type: str = "image/png") -> Any:
        return self.client.post(
            f"/inference/sessions/{session_id}/predict", content=data, headers={"Content-Type": content_type}
        )


@pytest.fixture
def server(settings: Settings, token: str, controls: JobControls) -> Iterator[Server]:
    log = FakeLog()
    app = create_app(
        settings,
        port=TEST_PORT,
        job_kinds=fake_job_kinds(controls),
        inference_loaders=fake_factories(log=log).loaders,
        inference_device="cpu",
    )
    client = TestClient(
        app, base_url=BASE_URL, headers={"Authorization": f"Bearer {token}"}, raise_server_exceptions=False
    )
    yield Server(client, log, controls)
    app.state.inference.close_for_shutdown()
    app.state.jobs.shutdown(2.0)
    client.close()


def _without_time(body: Mapping[str, Any]) -> dict[str, Any]:
    return {key: value for key, value in body.items() if key != "inference_ms"}


def _assert_same(body: Mapping[str, Any], reference: Any, *, exact: bool) -> None:
    def same(a: float, b: float) -> bool:
        return a == b if exact else a == pytest.approx(b, rel=1e-5, abs=1e-5)

    assert same(body["defect_probability"], reference.defect_probability)
    assert body["is_defect"] == reference.is_defect
    assert body["defect_type"] == reference.defect_type
    assert body["scores"].keys() == dict(reference.scores).keys()
    for name, value in reference.scores.items():
        assert same(body["scores"][name], value), (name, body["scores"][name], value)
    mask = _mask(body)
    expected_pixels = int(np.count_nonzero(reference.class_map))
    assert body["defect_pixels"] == expected_pixels
    if expected_pixels:
        assert mask is not None and np.array_equal(mask, reference.class_map)
    else:
        assert mask is None


def _mask(body: Mapping[str, Any]) -> np.ndarray[Any, Any] | None:
    if body["mask_png"] is None:
        return None
    image = Image.open(io.BytesIO(base64.b64decode(body["mask_png"], validate=True)), formats=("PNG",))
    assert image.mode == "L" and image.size == (512, 512)
    return np.asarray(image)


# ---- the session --------------------------------------------------------------------------------


def test_open_session(server: Server, trained: Trained) -> None:
    info = server.open(trained)
    assert set(info) == SESSION_FIELDS
    assert len(info["session_id"]) == 32 and info["session_id"] == info["session_id"].lower()
    assert info["device"] == "cpu" and info["classes"] == [1, 2]
    assert isinstance(info["load_ms"], int) and isinstance(info["warmup_ms"], int)
    bundle = load_bundle(trained.dataset.root, trained.model_dir, trained.hashes, "cpu", loaders=fake_factories().loaders)
    try:
        assert info["threshold"] == bundle.threshold
    finally:
        bundle.close()
    assert server.client.get("/health").json()["inference_session_id"] == info["session_id"]


def test_health_without_a_session(server: Server) -> None:
    assert server.client.get("/health").json()["inference_session_id"] is None


def test_prediction_equals_bundle_and_training_test_evaluation(server: Server, trained: Trained) -> None:
    info = server.open(trained)
    bundle = load_bundle(trained.dataset.root, trained.model_dir, trained.hashes, "cpu", loaders=fake_factories().loaders)
    test_ids = sorted(trained.dataset.ids(split="test"))
    assert len(trained.test_predictions) == len(test_ids) == 8
    try:
        for image_id, during_training in zip(test_ids, trained.test_predictions, strict=True):
            response = server.predict_path(info["session_id"], trained.path(image_id))
            assert response.status_code == 200, response.text
            body = response.json()
            assert set(body) == PREDICT_FIELDS
            direct = bundle.predict([trained.dataset.pixels[image_id]])[0]
            # The same image through the same code: bit for bit.
            _assert_same(body, direct, exact=True)
            # The training job predicted the eight test images as one batch; a batch of one
            # may differ in the last bits of the float32 convolutions, never in the verdict.
            _assert_same(body, during_training, exact=False)
            assert body["threshold"] == bundle.threshold == info["threshold"]
            assert body["is_defect"] == (body["defect_probability"] >= body["threshold"])
            assert isinstance(body["inference_ms"], int) and body["inference_ms"] >= 0
    finally:
        bundle.close()


def test_path_and_body_give_identical_results(server: Server, trained: Trained) -> None:
    session_id = server.open(trained)["session_id"]
    for image_id in trained.dataset.ids()[:6]:
        by_path = server.predict_path(session_id, trained.path(image_id))
        data = trained.dataset.path_of(image_id).read_bytes()
        by_body = server.predict_body(session_id, data)
        by_body_charset = server.predict_body(session_id, data, "image/PNG; charset=binary")
        assert by_path.status_code == by_body.status_code == by_body_charset.status_code == 200
        assert _without_time(by_path.json()) == _without_time(by_body.json()) == _without_time(by_body_charset.json())


def test_gray_and_rgba_forms_are_accepted(server: Server, trained: Trained) -> None:
    session_id = server.open(trained)["session_id"]
    grey = trained.dataset.pixels[1][:, :, 0]
    rgb = np.repeat(grey[:, :, None], 3, axis=2)
    rgba = np.concatenate([rgb, np.full((512, 512, 1), 255, dtype=np.uint8)], axis=2)
    results = [server.predict_body(session_id, png_bytes(array)) for array in (grey, rgb, rgba)]
    assert [r.status_code for r in results] == [200, 200, 200]
    assert _without_time(results[0].json()) == _without_time(results[1].json()) == _without_time(results[2].json())


def test_mask_helper_encodes_the_class_map() -> None:
    class Fake:
        defect_probability = 0.9
        is_defect = True
        defect_type = 2
        scores = {"patchcore": 3.0, "segformer": 0.5, "unetpp": 0.25}
        class_map = np.zeros((512, 512), dtype=np.uint8)

    Fake.class_map[10:20, 5:9] = 2
    Fake.class_map[100, 100] = 1
    result = engine_module._result(Fake, 0.5, 7)
    assert result.defect_pixels == 41 and result.inference_ms == 7 and result.threshold == 0.5
    assert np.array_equal(_mask({"mask_png": result.mask_png}), Fake.class_map)
    Fake.class_map = np.zeros((512, 512), dtype=np.uint8)
    empty = engine_module._result(Fake, 0.5, 1)
    assert empty.defect_pixels == 0 and empty.mask_png is None


def test_non_finite_prediction_is_refused() -> None:
    class Fake:
        defect_probability = float("nan")
        is_defect = False
        defect_type = None
        scores: Mapping[str, float] = {"patchcore": 1.0}
        class_map = np.zeros((512, 512), dtype=np.uint8)

    with pytest.raises(ValueError):
        engine_module._result(Fake, 0.5, 1)


# ---- errors of the session ------------------------------------------------------------------------


@pytest.mark.parametrize(
    "mutate",
    [
        lambda b: b.__setitem__("model_dir", SECRET),
        lambda b: b.__setitem__("model_dir", "projects/" + "0" * 32 + "/models/../" + "0" * 32),
        lambda b: b.__setitem__("model_dir", b["model_dir"].upper()),
        lambda b: b.__setitem__(SECRET, 1),
        lambda b: b.__delitem__("sha256"),
        lambda b: b["sha256"].__setitem__("meta", "A" * 64),
        lambda b: b["sha256"].__setitem__("meta", "ab"),
        lambda b: b["sha256"].__delitem__("unetpp"),
        lambda b: b["sha256"].__setitem__("extra", "0" * 64),
        lambda b: b.__setitem__("sha256", None),
    ],
    ids=["secret_dir", "dotdot", "upper", "extra_field", "no_hashes", "upper_hash", "short_hash", "missing_hash", "extra_hash", "null"],
)
def test_malformed_open_request_is_invalid_request(server: Server, trained: Trained, mutate: Callable[[dict[str, Any]], None]) -> None:
    body = {"model_dir": trained.model_dir, "sha256": dict(trained.hashes)}
    mutate(body)
    response = server.client.post("/inference/sessions", json=body)
    assert_error(response, 422, "invalid_request")
    assert SECRET not in response.text
    assert server.client.get("/health").json()["inference_session_id"] is None


def test_wrong_hash_is_model_unavailable(server: Server, trained: Trained) -> None:
    for key in FILE_NAMES:
        body = trained.open_body
        body["sha256"][key] = "0" * 64
        response = server.client.post("/inference/sessions", json=body)
        assert_error(response, 422, "model_unavailable")
        assert trained.model_dir not in response.text and "0" * 64 not in response.text


def test_missing_model_is_model_unavailable(server: Server, trained: Trained) -> None:
    body = trained.open_body
    body["model_dir"] = f"projects/{'0' * 32}/models/{'1' * 32}"
    assert_error(server.client.post("/inference/sessions", json=body), 422, "model_unavailable")
    # The device was given back: a job can start.
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 202


def test_a_missing_file_of_the_model_is_model_unavailable(server: Server, trained: Trained, tmp_path: Path) -> None:
    folder = trained.dataset.root.joinpath(*trained.model_dir.split("/"))
    moved = folder / FILE_NAMES["meta"]
    backup = tmp_path / "meta.json"
    moved.replace(backup)
    try:
        assert_error(server.client.post("/inference/sessions", json=trained.open_body), 422, "model_unavailable")
    finally:
        backup.replace(moved)


def test_pytorch_unavailable(server: Server, trained: Trained, monkeypatch: pytest.MonkeyPatch) -> None:
    from licenta_ml.models import backbone

    def missing() -> Any:
        raise ImportError("no torch")

    monkeypatch.setattr(backbone, "import_torch", missing)
    assert_error(server.client.post("/inference/sessions", json=trained.open_body), 503, "pytorch_unavailable")
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 202


@pytest.mark.parametrize("failure", ["cuda", "plain", "memory_error"])
def test_out_of_memory_while_loading(server: Server, trained: Trained, failure: str, settings: Settings, token: str, controls: JobControls) -> None:
    import torch

    def exhausted(*_: Any) -> Any:
        if failure == "cuda":
            raise torch.cuda.OutOfMemoryError("CUDA out of memory. Tried to allocate 2 GiB")
        if failure == "plain":
            raise RuntimeError("[enforce fail at alloc_cpu.cpp] DefaultCPUAllocator: not enough memory")
        raise MemoryError()

    loaders = fake_factories().loaders
    from dataclasses import replace

    app = create_app(
        settings, port=TEST_PORT, job_kinds=fake_job_kinds(controls),
        inference_loaders=replace(loaders, build_segmentation=exhausted), inference_device="cpu",
    )
    with TestClient(app, base_url=BASE_URL, headers={"Authorization": f"Bearer {token}"}, raise_server_exceptions=False) as client:
        response = client.post("/inference/sessions", json=trained.open_body)
        assert_error(response, 507, "out_of_memory")
        assert client.post("/jobs", json={"kind": "instant"}).status_code == 202
    app.state.jobs.shutdown(2.0)


def test_load_after_the_deadline_is_closed_and_releases_the_device(
    settings: Settings, token: str, controls: JobControls, trained: Trained, monkeypatch: pytest.MonkeyPatch
) -> None:
    # A negative deadline: any load ends after it.
    monkeypatch.setattr(engine_module, "LOAD_DEADLINE_SECONDS", -1.0)
    log = FakeLog()
    app = create_app(
        settings, port=TEST_PORT, job_kinds=fake_job_kinds(controls),
        inference_loaders=fake_factories(log=log).loaders, inference_device="cpu",
    )
    with TestClient(app, base_url=BASE_URL, headers={"Authorization": f"Bearer {token}"}, raise_server_exceptions=False) as client:
        assert_error(client.post("/inference/sessions", json=trained.open_body), 504, "load_timeout")
        assert client.get("/health").json()["inference_session_id"] is None
        assert log.backbones and all(b.closed for b in log.backbones)
        assert client.post("/jobs", json={"kind": "instant"}).status_code == 202
    app.state.jobs.shutdown(2.0)


def test_engine_measures_the_deadline_from_entering_open(
    settings: Settings, controls: JobControls, trained: Trained
) -> None:
    from licenta_ml.server.jobs import JobManager

    log = FakeLog()
    ticks = iter([0.0, 151.0, 152.0])  # entering open, then after the load
    jobs = JobManager(fake_job_kinds(controls))
    engine = engine_module.InferenceEngine(
        settings.data_root, jobs, loaders=fake_factories(log=log).loaders, device="cpu",
        clock=lambda: next(ticks),
    )
    with pytest.raises(engine_module.LoadTimeoutError):
        engine.open(trained.model_dir, trained.hashes)
    assert engine.session_id is None
    assert all(b.closed for b in log.backbones)
    jobs.submit("instant", {})  # the reservation was released
    jobs.shutdown(2.0)

    # Just inside the deadline the session is kept.
    ticks = iter([0.0, 149.0, 150.0])
    engine = engine_module.InferenceEngine(
        settings.data_root, JobManager(fake_job_kinds(controls)), loaders=fake_factories(log=log).loaders,
        device="cpu", clock=lambda: next(ticks),
    )
    info = engine.open(trained.model_dir, trained.hashes)
    assert engine.session_id == info.session_id
    engine.close_for_shutdown()


def test_failed_replacement_leaves_no_session(server: Server, trained: Trained) -> None:
    first = server.open(trained)
    bad = trained.open_body
    bad["sha256"]["patchcore"] = "f" * 64
    assert_error(server.client.post("/inference/sessions", json=bad), 422, "model_unavailable")
    assert server.client.get("/health").json()["inference_session_id"] is None
    assert_error(server.predict_path(first["session_id"], trained.path(1)), 404, "session_not_found")
    assert all(b.closed for b in server.log.backbones)
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 202


# ---- errors of predict ----------------------------------------------------------------------------


def _chunk(kind: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def raw_png(width: int, height: int, bit_depth: int, color_type: int, *, rows: bool = True) -> bytes:
    """A PNG written by hand (all-zero pixels), for the forms Pillow cannot write."""
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[color_type]
    row_bytes = (width * channels * bit_depth + 7) // 8
    data = zlib.compress(b"".join(b"\x00" + bytes(row_bytes) for _ in range(height))) if rows else zlib.compress(b"")
    out = b"\x89PNG\r\n\x1a\n" + _chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, bit_depth, color_type, 0, 0, 0))
    if color_type == 3:
        out += _chunk(b"PLTE", bytes(3 * 256))
    return out + _chunk(b"IDAT", data) + _chunk(b"IEND", b"")


def test_raw_png_helper_produces_decodable_files() -> None:
    assert Image.open(io.BytesIO(raw_png(512, 512, 8, 2))).size == (512, 512)  # the control of the cases below


@pytest.fixture
def valid_png(trained: Trained) -> bytes:
    return trained.dataset.path_of(1).read_bytes()


def _invalid_bodies(valid: bytes) -> dict[str, bytes]:
    jpeg = io.BytesIO()
    Image.new("RGB", (512, 512)).save(jpeg, format="JPEG")
    return {
        "wrong_size": png_bytes(np.zeros((256, 256, 3), dtype=np.uint8)),
        "wrong_aspect": png_bytes(np.zeros((512, 511, 3), dtype=np.uint8)),
        "rgb16": raw_png(512, 512, 16, 2),
        "gray16": raw_png(512, 512, 16, 0),
        "palette": raw_png(512, 512, 8, 3),
        "gray_alpha": raw_png(512, 512, 8, 4),
        "bomb_header": raw_png(30000, 30000, 8, 2, rows=False),
        "truncated": valid[: len(valid) // 2],
        "header_only": valid[:33],
        "jpeg": jpeg.getvalue(),
        "text": b"not an image at all",
        "empty": b"",
        "signature_only": b"\x89PNG\r\n\x1a\n",
        "oversized": valid + bytes(8 * 1024 * 1024),
    }


@pytest.mark.parametrize(
    "name",
    ["wrong_size", "wrong_aspect", "rgb16", "gray16", "palette", "gray_alpha", "bomb_header", "truncated",
     "header_only", "jpeg", "text", "empty", "signature_only", "oversized"],
)
def test_invalid_images_in_the_body(server: Server, trained: Trained, valid_png: bytes, name: str) -> None:
    session_id = server.open(trained)["session_id"]
    response = server.predict_body(session_id, _invalid_bodies(valid_png)[name])
    assert_error(response, 422, "invalid_image")
    # The session is still usable.
    assert server.predict_body(session_id, valid_png).status_code == 200


@pytest.mark.parametrize(
    "name", ["wrong_size", "rgb16", "gray16", "truncated", "jpeg", "text", "empty", "oversized"]
)
def test_invalid_images_by_path(server: Server, trained: Trained, valid_png: bytes, name: str) -> None:
    session_id = server.open(trained)["session_id"]
    relative = f"projects/{'0f8fad5bd9cb469fa16570867728950e'}/inspections/{'a' * 32}.png"
    target = trained.dataset.root.joinpath(*relative.split("/"))
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(_invalid_bodies(valid_png)[name])
    try:
        assert_error(server.predict_path(session_id, relative), 422, "invalid_image")
    finally:
        target.unlink()


def test_body_larger_than_the_server_limit_is_413(server: Server, trained: Trained) -> None:
    session_id = server.open(trained)["session_id"]
    response = server.predict_body(session_id, bytes(MAX_BODY + 1))
    assert_error(response, 413, "payload_too_large")


def test_missing_file_and_directory_are_invalid_image(server: Server, trained: Trained) -> None:
    session_id = server.open(trained)["session_id"]
    assert_error(server.predict_path(session_id, f"projects/{'0' * 32}/inspections/{'b' * 32}.png"), 422, "invalid_image")
    assert_error(server.predict_path(session_id, f"projects/{trained.dataset.project}/work"), 422, "invalid_image")


@pytest.mark.parametrize(
    "path",
    ["../outside.png", "projects/../../x.png", "/etc/passwd", "C:/Windows/win.ini", "projects\\x.png", "//server/share/x.png",
     "projects/a/./b.png", "projects//b.png", "projects/ab.png.", "projects/CON/x.png", "projects/x\u0000.png",
     "x" * 2000],
)
def test_paths_that_are_not_allowed(server: Server, trained: Trained, path: str) -> None:
    session_id = server.open(trained)["session_id"]
    response = server.predict_path(session_id, path)
    assert response.status_code == 422, response.text
    assert response.json()["error"]["code"] in {"invalid_path", "invalid_request"}
    assert path[:30] not in response.text or path.startswith("x")


def test_a_link_leading_out_of_the_root_is_invalid_path(server: Server, trained: Trained, tmp_path: Path, valid_png: bytes) -> None:
    outside = tmp_path / "outside"
    outside.mkdir()
    (outside / "secret.png").write_bytes(valid_png)
    link = trained.dataset.root / "projects" / "link"
    try:
        os.symlink(outside, link, target_is_directory=True)
    except (OSError, NotImplementedError):
        # No privilege for symbolic links: a junction leads out of the root just the same.
        made = subprocess.run(["cmd", "/c", "mklink", "/J", str(link), str(outside)], capture_output=True, check=False) if os.name == "nt" else None
        if made is None or made.returncode != 0:
            pytest.skip("links are not available")
    try:
        session_id = server.open(trained)["session_id"]
        assert_error(server.predict_path(session_id, "projects/link/secret.png"), 422, "invalid_path")
    finally:
        try:
            link.unlink()
        except OSError:
            os.rmdir(link)  # a junction


@pytest.mark.parametrize(
    "body",
    [b"", b"not json", b"[]", b'{"path": 1}', b'{"path": ""}', b'{}', b'{"path": "a", "extra": 1}', b'{"path": null}',
     b'\xff\xfe', b'{"path": "' + b"a" * 5000 + b'"}'],
)
def test_malformed_path_requests(server: Server, trained: Trained, body: bytes) -> None:
    session_id = server.open(trained)["session_id"]
    response = server.predict_body(session_id, body, "application/json")
    assert_error(response, 422, "invalid_request")


@pytest.mark.parametrize("content_type", [None, "text/plain", "image/jpeg", "application/octet-stream", "multipart/form-data"])
def test_unsupported_media_type(server: Server, trained: Trained, content_type: str | None, valid_png: bytes) -> None:
    session_id = server.open(trained)["session_id"]
    headers = {} if content_type is None else {"Content-Type": content_type}
    response = server.client.post(f"/inference/sessions/{session_id}/predict", content=valid_png, headers=headers)
    assert_error(response, 415, "unsupported_media_type")


def test_unknown_and_malformed_session_ids(server: Server, trained: Trained, valid_png: bytes) -> None:
    server.open(trained)
    for session_id in ("0" * 32, "f" * 32, "abc", "A" * 32, "0" * 33, "%20", "0" * 31 + "g"):
        assert_error(server.predict_path(session_id, trained.path(1)), 404, "session_not_found")
        assert_error(server.predict_body(session_id, valid_png), 404, "session_not_found")
        assert_error(server.client.delete(f"/inference/sessions/{session_id}"), 404, "session_not_found")
    # An unknown session wins over an invalid body.
    assert_error(server.predict_body("0" * 32, b"junk"), 404, "session_not_found")


def test_prediction_out_of_memory_keeps_the_session(server: Server, trained: Trained, monkeypatch: pytest.MonkeyPatch) -> None:
    session_id = server.open(trained)["session_id"]
    original = artifacts.Bundle.predict
    failures = ["CUDA error: out of memory", "DefaultCPUAllocator: not enough memory"]

    def exhausted(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        if failures:
            raise RuntimeError(failures.pop(0))
        return original(self, images, check_cancelled)

    monkeypatch.setattr(artifacts.Bundle, "predict", exhausted)
    assert_error(server.predict_path(session_id, trained.path(1)), 507, "out_of_memory")
    assert_error(server.predict_path(session_id, trained.path(1)), 507, "out_of_memory")
    assert server.predict_path(session_id, trained.path(1)).status_code == 200


def test_unexpected_failure_is_internal_error_without_details(server: Server, trained: Trained, monkeypatch: pytest.MonkeyPatch) -> None:
    session_id = server.open(trained)["session_id"]

    def broken(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        raise RuntimeError(f"secret detail {SECRET}")

    monkeypatch.setattr(artifacts.Bundle, "predict", broken)
    response = server.predict_path(session_id, trained.path(1))
    assert_error(response, 500, "internal_error")
    assert "secret" not in response.text and SECRET not in response.text


def test_no_error_echoes_what_was_received(server: Server, trained: Trained) -> None:
    session_id = server.open(trained)["session_id"]
    for path in (f"../{SECRET}", f"projects/{SECRET}/x.png", SECRET):
        response = server.predict_path(session_id, path)
        assert response.status_code == 422 and SECRET not in response.text and "secret-folder" not in response.text


# ---- the lifetime ---------------------------------------------------------------------------------


def test_close_releases_the_models_and_the_device(server: Server, trained: Trained) -> None:
    info = server.open(trained)
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 409
    response = server.client.delete(f"/inference/sessions/{info['session_id']}")
    assert response.status_code == 200 and response.json() == {"closed": True}
    assert server.log.backbones and all(b.closed for b in server.log.backbones)
    assert server.log.patchcores and all(p.closed for p in server.log.patchcores)
    assert server.client.get("/health").json()["inference_session_id"] is None
    assert_error(server.predict_path(info["session_id"], trained.path(1)), 404, "session_not_found")
    assert_error(server.client.delete(f"/inference/sessions/{info['session_id']}"), 404, "session_not_found")
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 202


def test_a_second_session_replaces_the_first(server: Server, trained: Trained) -> None:
    first = server.open(trained)
    opened = len(server.log.backbones)
    second = server.open(trained)
    assert first["session_id"] != second["session_id"]
    assert server.log.backbones[opened - 1].closed  # the first one's backbone left before...
    assert not server.log.backbones[-1].closed  # ...the second one's is in use
    assert_error(server.predict_path(first["session_id"], trained.path(1)), 404, "session_not_found")
    assert_error(server.client.delete(f"/inference/sessions/{first['session_id']}"), 404, "session_not_found")
    assert server.predict_path(second["session_id"], trained.path(1)).status_code == 200
    assert server.client.get("/health").json()["inference_session_id"] == second["session_id"]
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 409


def test_close_waits_for_the_running_prediction(server: Server, trained: Trained, monkeypatch: pytest.MonkeyPatch) -> None:
    session_id = server.open(trained)["session_id"]
    entered, release = threading.Event(), threading.Event()
    original = artifacts.Bundle.predict

    def gated(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        entered.set()
        assert release.wait(10)
        return original(self, images, check_cancelled)

    monkeypatch.setattr(artifacts.Bundle, "predict", gated)
    results: dict[str, Any] = {}

    def run_predict() -> None:
        results["predict"] = server.predict_path(session_id, trained.path(1))

    def run_close() -> None:
        results["close"] = server.client.delete(f"/inference/sessions/{session_id}")

    predictor = threading.Thread(target=run_predict)
    predictor.start()
    assert entered.wait(10)
    closer = threading.Thread(target=run_close)
    closer.start()
    closer.join(0.5)
    assert closer.is_alive() and not any(b.closed for b in server.log.backbones)  # waiting
    release.set()
    predictor.join(10)
    closer.join(10)
    assert results["predict"].status_code == 200
    assert results["close"].status_code == 200
    assert all(b.closed for b in server.log.backbones)


def test_requests_of_a_session_run_one_at_a_time(server: Server, trained: Trained, monkeypatch: pytest.MonkeyPatch) -> None:
    session_id = server.open(trained)["session_id"]
    original = artifacts.Bundle.predict
    guard = threading.Lock()
    state = {"running": 0, "max": 0}

    def measured(self: Any, images: Any, check_cancelled: Any = None) -> Any:
        with guard:
            state["running"] += 1
            state["max"] = max(state["max"], state["running"])
        try:
            threading.Event().wait(0.02)
            return original(self, images, check_cancelled)
        finally:
            with guard:
                state["running"] -= 1

    monkeypatch.setattr(artifacts.Bundle, "predict", measured)
    statuses: list[int] = []

    def run() -> None:
        statuses.append(server.predict_path(session_id, trained.path(1)).status_code)

    threads = [threading.Thread(target=run) for _ in range(8)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join(30)
    assert statuses == [200] * 8 and state["max"] == 1


# ---- sessions and jobs exclude each other -------------------------------------------------------------


def test_session_is_refused_while_a_job_is_active(server: Server, trained: Trained) -> None:
    job = server.client.post("/jobs", json={"kind": "controlled"}).json()
    assert server.controls.started.wait(5)
    assert_error(server.client.post("/inference/sessions", json=trained.open_body), 409, "gpu_busy")
    server.controls.release.set()
    wait_for(lambda: server.client.get(f"/jobs/{job['id']}").json()["state"] == "succeeded")
    server.open(trained)


def test_job_is_refused_while_a_session_exists_and_runs_after_close(server: Server, trained: Trained) -> None:
    info = server.open(trained)
    assert_error(server.client.post("/jobs", json={"kind": "instant"}), 409, "gpu_busy")
    assert_error(server.client.post("/jobs", json={"kind": "controlled"}), 409, "gpu_busy")
    server.client.delete(f"/inference/sessions/{info['session_id']}")
    assert server.client.post("/jobs", json={"kind": "instant"}).status_code == 202


def test_a_replacement_session_keeps_the_device(server: Server, trained: Trained) -> None:
    server.open(trained)
    server.open(trained)
    assert_error(server.client.post("/jobs", json={"kind": "instant"}), 409, "gpu_busy")


def test_race_between_a_job_and_a_session_has_one_winner(server: Server, trained: Trained) -> None:
    other = TestClient(
        server.client.app, base_url=BASE_URL, headers=dict(server.client.headers), raise_server_exceptions=False
    )
    wins = {"job": 0, "session": 0}
    for _ in range(25):
        server.controls.started.clear()
        server.controls.release.clear()
        barrier = threading.Barrier(2)
        out: dict[str, Any] = {}

        def start_job() -> None:
            barrier.wait()
            out["job"] = server.client.post("/jobs", json={"kind": "controlled"})

        def start_session() -> None:
            barrier.wait()
            out["session"] = other.post("/inference/sessions", json=trained.open_body)

        threads = [threading.Thread(target=start_job), threading.Thread(target=start_session)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(30)
        job_ok, session_ok = out["job"].status_code == 202, out["session"].status_code == 201
        assert job_ok != session_ok, (out["job"].text, out["session"].text)
        if job_ok:
            wins["job"] += 1
            assert_error(out["session"], 409, "gpu_busy")
            assert server.controls.started.wait(5)
            server.controls.release.set()
            wait_for(lambda: server.client.get("/health").json()["active_job_id"] is None)
        else:
            wins["session"] += 1
            assert_error(out["job"], 409, "gpu_busy")
            assert server.client.delete(f"/inference/sessions/{out['session'].json()['session_id']}").status_code == 200
        assert server.client.get("/health").json()["inference_session_id"] is None
    assert wins["job"] + wins["session"] == 25
    other.close()


# ---- shutdown -----------------------------------------------------------------------------------------


def test_shutdown_request_closes_the_session(server: Server, trained: Trained) -> None:
    info = server.open(trained)
    assert server.client.post("/shutdown").status_code == 202
    assert all(b.closed for b in server.log.backbones) and server.log.backbones
    assert server.client.get("/health").json()["inference_session_id"] is None
    assert_error(server.predict_path(info["session_id"], trained.path(1)), 404, "session_not_found")


def test_lifecycle_shutdown_closes_the_session_and_refuses_new_ones(server: Server, trained: Trained) -> None:
    server.open(trained)
    server.client.app.state.lifecycle.shutdown()  # type: ignore[attr-defined]
    assert all(b.closed for b in server.log.backbones) and server.log.backbones
    assert_error(server.client.post("/inference/sessions", json=trained.open_body), 503, "shutting_down")


def test_session_cannot_be_opened_after_shutdown_began(server: Server, trained: Trained) -> None:
    server.client.app.state.jobs.begin_shutdown()  # type: ignore[attr-defined]
    assert_error(server.client.post("/inference/sessions", json=trained.open_body), 503, "shutting_down")
    assert server.client.get("/health").json()["inference_session_id"] is None
