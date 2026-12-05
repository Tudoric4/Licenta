"""An inspection session with the real models on the GPU, through the HTTP API.

Skipped without CUDA or without the backbone weights. A tiny model is trained (one epoch, no
pretrained segmentation weights), loaded as a session, and what the endpoint answers must be
what ``Bundle.predict`` gives; closing the session must give the card's memory back. The
timings are printed (run with ``-s``).
"""

from __future__ import annotations

import time
from pathlib import Path

import numpy as np
import pytest
from fastapi.testclient import TestClient

torch = pytest.importorskip("torch")

from conftest import BASE_URL, TEST_PORT, JobControls, fake_job_kinds  # noqa: E402
from licenta_ml.models import backbone, segmentation  # noqa: E402
from licenta_ml.server.app import create_app  # noqa: E402
from licenta_ml.server.config import Settings  # noqa: E402
from licenta_ml.training.artifacts import load_bundle  # noqa: E402
from licenta_ml.training.params import TrainingParams  # noqa: E402
from licenta_ml.training.pipeline import ModelFactories, default_factories, run_training  # noqa: E402
from training_synthetic import RecordingContext, small_dataset  # noqa: E402

needs_cuda = pytest.mark.skipif(
    not torch.cuda.is_available() or not backbone.file_matches(backbone.default_weights_path()),
    reason="needs CUDA and the backbone weights",
)


@needs_cuda
def test_real_session_predicts_like_the_bundle_and_gives_the_memory_back(
    tmp_path: Path, token: str, capsys: pytest.CaptureFixture[str]
) -> None:
    dataset = small_dataset(tmp_path)
    real = default_factories()
    factories = ModelFactories(
        load_backbone=real.load_backbone,
        fit_patchcore=real.fit_patchcore,
        build_pretrained=lambda name, channels: segmentation.build_segmentation_model(name, channels, pretrained=False),
        loaders=real.loaders,
        weights_errors=real.weights_errors,
    )
    params = dataset.params(max_epochs=1)
    result = run_training(tmp_path, TrainingParams.model_validate(params), RecordingContext(), factories=factories, device="cuda")
    hashes = {key: entry["sha256"] for key, entry in result["models"].items()}
    body = {"model_dir": params["output_dir"], "sha256": hashes}

    settings = Settings(token=token.encode("ascii"), data_root=tmp_path, max_body_bytes=16 * 1024 * 1024)
    app = create_app(settings, port=TEST_PORT, job_kinds=fake_job_kinds(JobControls()))
    headers = {"Authorization": f"Bearer {token}"}
    torch.cuda.synchronize()
    before = torch.cuda.memory_allocated()
    with TestClient(app, base_url=BASE_URL, headers=headers, raise_server_exceptions=False) as client:
        started = time.perf_counter()
        response = client.post("/inference/sessions", json=body)
        total_ms = (time.perf_counter() - started) * 1000
        assert response.status_code == 201, response.text
        info = response.json()
        assert info["device"] == "cuda"
        held = torch.cuda.memory_allocated() - before
        assert held > 0

        bundle = load_bundle(tmp_path, params["output_dir"], hashes, "cuda", loaders=real.loaders)
        try:
            times: list[int] = []
            for image_id in sorted(dataset.ids(split="test")):
                path = next(i["path"] for i in dataset.images if i["id"] == image_id)
                by_path = client.post(f"/inference/sessions/{info['session_id']}/predict", json={"path": path})
                by_body = client.post(
                    f"/inference/sessions/{info['session_id']}/predict",
                    content=dataset.path_of(image_id).read_bytes(),
                    headers={"Content-Type": "image/png"},
                )
                assert by_path.status_code == by_body.status_code == 200, by_path.text
                one, other = by_path.json(), by_body.json()
                times.append(one["inference_ms"])
                assert {**one, "inference_ms": 0} == {**other, "inference_ms": 0}
                direct = bundle.predict([dataset.pixels[image_id]])[0]
                assert one["defect_probability"] == pytest.approx(direct.defect_probability, abs=1e-6)
                assert one["is_defect"] == direct.is_defect or abs(direct.defect_probability - bundle.threshold) < 1e-6
                assert one["is_defect"] == (one["defect_probability"] >= one["threshold"])
        finally:
            bundle.close()

        closed = client.delete(f"/inference/sessions/{info['session_id']}")
        assert closed.status_code == 200
        torch.cuda.synchronize()
        assert torch.cuda.memory_allocated() == before
    app.state.jobs.shutdown(2.0)
    with capsys.disabled():
        print(
            f"\n[inference] load {info['load_ms']} ms, warm-up {info['warmup_ms']} ms (request {total_ms:.0f} ms), "
            f"allocated by the session {held / 2**20:.0f} MiB, inference_ms per image {sorted(times)}"
        )
    assert isinstance(np.mean(times), float)
