"""The ``dataset_evaluation`` job through the HTTP API (docs/api.md)."""

from __future__ import annotations

import sys
import threading
import types
from pathlib import Path
from typing import Any

import numpy as np
import pytest
from fastapi.testclient import TestClient

from conftest import ClientFactory, assert_error, wait_for
from dq_synthetic import FakeDeep, SyntheticDataset, square_mask
from licenta_ml import __version__
from licenta_ml.dataset_quality import imaging
from licenta_ml.dataset_quality.types import GroupResult
from licenta_ml.server.config import Settings
from licenta_ml.server.job_kinds import default_job_kinds

SECRET = "C:/Users/someone/secret-folder"


@pytest.fixture
def settings(token: str, tmp_path: Path) -> Settings:
    """Same as the shared fixture, with room for a dataset in the request body."""
    root = tmp_path / "data"
    root.mkdir()
    return Settings(token=token.encode("ascii"), data_root=root, max_body_bytes=1024 * 1024)


@pytest.fixture
def fake_deep(monkeypatch: pytest.MonkeyPatch) -> FakeDeep:
    """Stands in for deep.py (PyTorch) everywhere the job imports it."""
    deep = FakeDeep(
        diversity=GroupResult.skipped("diversity", "not_enough_data"),
        estimate=GroupResult.skipped("estimate", "not_enough_data"),
        device=None,
    )
    module = types.ModuleType("licenta_ml.dataset_quality.deep")
    module.run_deep_checks = deep  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "licenta_ml.dataset_quality.deep", module)
    return deep


@pytest.fixture
def api(make_client: ClientFactory, settings: Settings, fake_deep: FakeDeep) -> TestClient:
    return make_client(job_kinds=default_job_kinds(settings))


@pytest.fixture
def dataset(settings: Settings) -> SyntheticDataset:
    dataset = SyntheticDataset(settings.data_root)
    for split in ("train", "train", "train", "test", "test"):
        dataset.add(split=split)  # type: ignore[arg-type]
    for split in ("train", "train", "test"):
        dataset.add(label="defect", split=split, mask=square_mask())  # type: ignore[arg-type]
    return dataset


def _final(client: TestClient, job_id: str) -> dict[str, Any]:
    wait_for(
        lambda: client.get(f"/jobs/{job_id}").json()["state"] in ("succeeded", "failed", "cancelled"),
        timeout=30,
    )
    return client.get(f"/jobs/{job_id}").json()


def test_job_succeeds_with_the_documented_result(api: TestClient, dataset: SyntheticDataset) -> None:
    response = api.post("/jobs", json={"kind": "dataset_evaluation", "params": dataset.params()})
    assert response.status_code == 202, response.text
    final = _final(api, response.json()["id"])
    assert final["state"] == "succeeded", final
    assert final["progress"] == 1.0
    assert final["stage"] == "estimating"
    result = final["result"]
    assert set(result) == {
        "engine_version", "score", "verdict", "duration_seconds", "device",
        "summary", "groups", "findings", "estimate",
    }
    assert result["engine_version"] == __version__
    assert isinstance(result["score"], int) and 0 <= result["score"] <= 100
    assert isinstance(result["duration_seconds"], float)
    assert result["device"] is None
    assert result["estimate"] is None
    assert result["summary"] == {
        "images": 8, "ok": 5, "defect": 3, "train": 5, "test": 3, "annotated": 3,
        "defect_types": [{"class_index": 1, "images": 3, "train": 2, "test": 1}],
    }
    assert [g["name"] for g in result["groups"]] == ["quantity", "quality", "diversity", "estimate"]
    assert result["groups"][2] == {"name": "diversity", "status": "skipped", "reason": "not_enough_data", "score": None}
    # Three test pictures for a minimum of four: the only finding.
    assert result["findings"] == [
        {
            "code": "test_set_too_small",
            "group": "quantity",
            "severity": "warning",
            "class_index": None,
            "values": {"have": 3, "need": 4, "missing": 1, "supported_permille": 292},
            "image_ids": [],
            "image_count": 0,
        }
    ]
    assert result["verdict"] == "yellow"
    # Quantity (1 + 1 + 0.75) / 3 = 91.67 -> 92, quality 100: (3680 + 2500) / 65 = 95.1 -> 89.
    assert result["groups"][0]["score"] == 92
    assert result["score"] == 89


def test_findings_in_the_api_result(api: TestClient, dataset: SyntheticDataset) -> None:
    dataset.add("missing")
    params = dataset.params(thresholds={
        "min_ok_images": 100, "min_images_per_defect_type": 2, "min_test_images": 3, "target_permille": 990,
    })
    final = _final(api, api.post("/jobs", json={"kind": "dataset_evaluation", "params": params}).json()["id"])
    result = final["result"]
    assert result["verdict"] == "red" and result["score"] <= 49
    assert [f["code"] for f in result["findings"]] == ["too_few_ok_images", "unreadable_image"]
    assert result["findings"][0]["values"] == {"have": 6, "need": 100, "missing": 94}
    assert result["findings"][1]["image_ids"] == [9] and result["findings"][1]["image_count"] == 1


@pytest.mark.parametrize(
    "mutate",
    [
        lambda p: p["images"][0].__setitem__("path", SECRET),
        lambda p: p["images"][0].__setitem__("path", p["images"][0]["path"].replace("/work/", "/work/../")),
        lambda p: p["images"][0].__setitem__("label", SECRET),
        lambda p: p["images"][0].__setitem__(SECRET, 1),
        lambda p: p["thresholds"].__setitem__("target_permille", 1000),
        lambda p: p.__setitem__("images", p["images"] + [p["images"][0]]),
    ],
    ids=["path", "dotdot", "label", "extra_field", "target", "repeated_id"],
)
def test_invalid_params_are_422_without_echo(api: TestClient, dataset: SyntheticDataset, mutate: Any) -> None:
    params = dataset.params()
    mutate(params)
    response = api.post("/jobs", json={"kind": "dataset_evaluation", "params": params})
    assert_error(response, 422, "invalid_request")
    assert SECRET not in response.text
    assert "projects/" not in response.text
    assert api.get("/jobs").json()["jobs"] == []


def test_cancellation_while_reading_images(
    api: TestClient, dataset: SyntheticDataset, monkeypatch: pytest.MonkeyPatch
) -> None:
    reading = threading.Event()
    release = threading.Event()
    real = imaging.load_work_image
    calls: list[int] = []

    def slow_load(root: Path, relative: str) -> np.ndarray:
        calls.append(1)
        if len(calls) == 2:
            reading.set()
            release.wait(5)
        return real(root, relative)

    monkeypatch.setattr(imaging, "load_work_image", slow_load)
    job = api.post("/jobs", json={"kind": "dataset_evaluation", "params": dataset.params()}).json()
    assert reading.wait(10)
    running = api.get(f"/jobs/{job['id']}").json()
    assert running["state"] == "running" and running["stage"] == "reading_images"
    assert api.delete(f"/jobs/{job['id']}").status_code == 202
    release.set()
    final = _final(api, job["id"])
    assert final["state"] == "cancelled"
    assert final["result"] is None
    assert len(calls) == 2  # stopped at the next image


def test_unexpected_error_fails_without_details(
    api: TestClient, dataset: SyntheticDataset, fake_deep: FakeDeep
) -> None:
    fake_deep.raise_error = RuntimeError(SECRET)
    final = _final(api, api.post("/jobs", json={"kind": "dataset_evaluation", "params": dataset.params()}).json()["id"])
    assert final["state"] == "failed"
    assert final["error"]["code"] == "internal_error"
    assert SECRET not in str(final)


def test_server_start_does_not_import_the_evaluation() -> None:
    import subprocess

    code = (
        "import sys, licenta_ml.server.app, licenta_ml.server.main; "
        "print(sorted(m for m in sys.modules if m.split('.')[0] in ('numpy', 'PIL', 'torch') "
        "or m.startswith('licenta_ml.dataset_quality.') and not m.endswith('.params')))"
    )
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "[]"

