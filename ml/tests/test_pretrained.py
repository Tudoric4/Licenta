"""The registry of pretrained files: pinned, verifiable, no PyTorch on import."""

from __future__ import annotations

import re
import subprocess
import sys
import urllib.parse
from pathlib import Path

import pytest

from licenta_ml.models import backbone, pretrained
from licenta_ml.models.pretrained import MIT_B0, PRETRAINED_FILES, RESNET34, WIDE_RESNET50_2

_COMMIT = re.compile(r"[0-9a-f]{40}")


@pytest.mark.parametrize("module", ["licenta_ml.models.pretrained"])
def test_import_does_not_import_torch(module: str) -> None:
    code = f"import sys, {module}; print('torch' in sys.modules)"
    completed = subprocess.run(
        [sys.executable, "-I", "-c", code], capture_output=True, text=True, timeout=120, check=False
    )
    assert completed.returncode == 0, completed.stderr
    assert completed.stdout.strip() == "False"


@pytest.mark.parametrize("entry", list(PRETRAINED_FILES.values()), ids=list(PRETRAINED_FILES))
def test_every_entry_is_pinned_to_a_commit_of_hugging_face(entry: pretrained.PretrainedFile) -> None:
    parts = urllib.parse.urlsplit(entry.url)
    assert parts.scheme == "https" and parts.hostname == "huggingface.co"
    assert not parts.query and not parts.fragment
    assert _COMMIT.fullmatch(entry.revision)
    assert parts.path == f"/{entry.repository}/resolve/{entry.revision}/model.safetensors"
    assert re.fullmatch(r"[0-9a-f]{64}", entry.sha256)
    assert entry.size > 0
    assert entry.file_name.endswith(".safetensors")
    assert Path(entry.file_name).name == entry.file_name
    assert entry.license
    assert entry.label and "/" not in entry.label and "http" not in entry.label


def test_keys_and_file_names_are_unique() -> None:
    assert all(key == entry.key for key, entry in PRETRAINED_FILES.items())
    names = [entry.file_name for entry in PRETRAINED_FILES.values()]
    assert len(names) == len(set(names))


def test_backbone_entry_is_the_constants_of_backbone_py() -> None:
    assert WIDE_RESNET50_2.url == backbone.WEIGHTS_URL
    assert WIDE_RESNET50_2.file_name == backbone.WEIGHTS_FILE_NAME
    assert WIDE_RESNET50_2.size == backbone.WEIGHTS_SIZE
    assert WIDE_RESNET50_2.sha256 == backbone.WEIGHTS_SHA256
    assert WIDE_RESNET50_2.license == backbone.WEIGHTS_LICENSE
    assert WIDE_RESNET50_2.revision in backbone.WEIGHTS_URL
    assert pretrained.get("wide_resnet50_2") is WIDE_RESNET50_2


def test_resnet34_entry() -> None:
    assert pretrained.get("resnet34") is RESNET34
    assert RESNET34.repository == "timm/resnet34.a1_in1k"
    assert RESNET34.license == "Apache-2.0"
    assert RESNET34.size == 87_278_522


def test_mit_b0_entry_is_pinned_to_the_checked_conversion() -> None:
    assert pretrained.get("mit_b0") is MIT_B0
    assert MIT_B0.repository == "nvidia/mit-b0"
    assert MIT_B0.revision == "25ce79d97e6d9d509ed12e17cb2eb89b0a83a2dc"
    assert MIT_B0.size == 14_328_288
    assert "non-commercial" in MIT_B0.license


def test_default_path_is_in_ml_weights(tmp_path: Path) -> None:
    assert RESNET34.path() == backbone.default_weights_dir() / RESNET34.file_name
    assert RESNET34.path(tmp_path) == tmp_path / RESNET34.file_name
    assert not RESNET34.is_present(tmp_path)
    (tmp_path / RESNET34.file_name).write_bytes(b"x" * 16)
    assert not RESNET34.is_present(tmp_path)


@pytest.mark.parametrize("entry", [RESNET34, MIT_B0], ids=["resnet34", "mit_b0"])
def test_downloaded_file_matches_the_pin(entry: pretrained.PretrainedFile) -> None:
    if not entry.path().is_file():
        pytest.skip("weights not downloaded")
    assert entry.is_present()
