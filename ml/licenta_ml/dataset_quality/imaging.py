"""Reads the files of a dataset: working copies and masks (docs/api.md, "dataset_evaluation").

Every file comes from below the data root, by a relative path that was validated when the job
was accepted. It is still treated as hostile: resolved again (links), size-limited before it is
read, decoded only as PNG and only when its header says exactly 512x512.
"""

from __future__ import annotations

import io
import os
import stat
from pathlib import Path
from typing import Final

import numpy as np
import numpy.typing as npt
from PIL import Image

from licenta_ml.dataset_quality.types import WORK_SIZE
from licenta_ml.server.paths import InvalidPathError, resolve_in_root

MAX_FILE_BYTES: Final = 8 * 1024 * 1024
"""A 512x512 PNG is far below this; anything larger is not one of the application's files."""

_WORK_MODES: Final = frozenset({"RGB", "RGBA", "L"})


class UnreadableFileError(Exception):
    """The file is missing, outside the root, too large or not the expected PNG. No details."""

    def __init__(self) -> None:
        super().__init__("unreadable file")


def load_work_image(root: Path, relative: str) -> npt.NDArray[np.uint8]:
    """The working copy as an RGB array of shape (512, 512, 3)."""
    image = _decode(_read(root, relative), _WORK_MODES)
    try:
        return np.asarray(image.convert("RGB"), dtype=np.uint8)
    finally:
        image.close()


def load_mask(root: Path, relative: str) -> npt.NDArray[np.uint8]:
    """The mask as an array of shape (512, 512): 0 is background, k is defect type k."""
    image = _decode(_read(root, relative), frozenset({"L"}))
    try:
        return np.asarray(image, dtype=np.uint8)
    finally:
        image.close()


def read_work_bytes(root: Path, relative: str) -> bytes:
    """The bytes of a working copy: path re-resolved under ``root``, regular file, size-limited."""
    return _read(root, relative)


def decode_work_bytes(data: bytes) -> npt.NDArray[np.uint8]:
    """A working copy already in memory (a request body) as an RGB array of shape (512, 512, 3).

    Same checks as ``load_work_image``; ``data`` must not be larger than ``MAX_FILE_BYTES``."""
    if not data or len(data) > MAX_FILE_BYTES:
        raise UnreadableFileError()
    image = _decode(data, _WORK_MODES)
    try:
        return np.asarray(image.convert("RGB"), dtype=np.uint8)
    finally:
        image.close()


def _read(root: Path, relative: str) -> bytes:
    try:
        path = resolve_in_root(root, relative)
        with open(path, "rb") as file:
            status = os.fstat(file.fileno())
            if not stat.S_ISREG(status.st_mode) or status.st_size > MAX_FILE_BYTES:
                raise UnreadableFileError()
            # One byte more than allowed: a file that grew after fstat is still refused.
            data = file.read(MAX_FILE_BYTES + 1)
    except (InvalidPathError, OSError) as error:
        raise UnreadableFileError() from error
    if not data or len(data) > MAX_FILE_BYTES:
        raise UnreadableFileError()
    return data


def _decode(data: bytes, modes: frozenset[str]) -> Image.Image:
    try:
        # Only the PNG decoder is ever tried, whatever the content claims to be.
        image = Image.open(io.BytesIO(data), formats=("PNG",))
    except Exception as error:  # noqa: BLE001 (any decoder failure means "not our file")
        raise UnreadableFileError() from error
    try:
        # The size comes from the header: nothing larger than 512x512 is ever decoded.
        if image.size != (WORK_SIZE, WORK_SIZE) or image.mode not in modes:
            raise UnreadableFileError()
        image.load()
    except UnreadableFileError:
        image.close()
        raise
    except Exception as error:  # noqa: BLE001 (truncated or corrupt data)
        image.close()
        raise UnreadableFileError() from error
    return image
