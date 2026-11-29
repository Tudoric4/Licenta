"""Importing the app and serving /health and /gpu never imports PyTorch (fresh interpreter)."""

from __future__ import annotations

import json
import subprocess
import sys
import textwrap

import pytest

# Importing __main__ would run the server, so the entry point is checked through main.py.
SCRIPT = textwrap.dedent(
    """
    import json, secrets, sys, tempfile
    from pathlib import Path

    from fastapi.testclient import TestClient

    import licenta_ml.server.main  # noqa: F401
    from licenta_ml.server.app import create_app
    from licenta_ml.server.config import Settings

    class FakeNvml:
        NVML_TEMPERATURE_GPU = 0
        def nvmlInit(self): raise RuntimeError("no driver")
        def nvmlShutdown(self): pass

    token = secrets.token_hex(32)
    settings = Settings(token=token.encode(), data_root=Path(tempfile.gettempdir()))
    headers = {"Authorization": "Bearer " + token}
    results = {}
    for label, nvml in (("fake", FakeNvml()), ("real", None)):
        app = create_app(settings, port=1234, nvml=nvml)
        with TestClient(app, base_url="http://127.0.0.1:1234", headers=headers) as client:
            assert client.get("/health").json()["torch_loaded"] is False
            results[label] = client.get("/gpu").json()["available"]
            assert client.get("/health").json()["torch_loaded"] is False
        app.state.jobs.shutdown(1)
    loaded = sorted(name for name in sys.modules if name == "torch" or name.startswith("torch."))
    print(json.dumps({"torch_modules": loaded, "gpu": results}))
    """
)


def test_app_health_and_gpu_do_not_import_torch() -> None:
    completed = subprocess.run(
        [sys.executable, "-I", "-X", "utf8", "-c", SCRIPT],
        capture_output=True,
        text=True,
        timeout=120,
        check=False,
    )
    assert completed.returncode == 0, completed.stderr
    report = json.loads(completed.stdout.strip().splitlines()[-1])
    assert report["torch_modules"] == []
    assert report["gpu"]["fake"] is False


@pytest.mark.parametrize("module", ["licenta_ml.server.app", "licenta_ml.server.main"])
def test_import_does_not_import_torch(module: str) -> None:
    code = f"import sys, {module}; print('torch' in sys.modules)"
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "False"
