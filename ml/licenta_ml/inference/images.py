"""Working copies received for inspection: by path below the data root or as a request body.

Both forms end in the same checks as the dataset reader (``dataset_quality/imaging.py``): the
size comes from the header and must be exactly 512x512 before anything is decoded, only the
PNG decoder is tried, the image is really decoded, the file or body is at most 8 MiB. On top of
that the bit depth must be 8 (Pillow would silently reduce a 16-bit RGB image).
"""

from __future__ import annotations

import struct
from pathlib import Path
from typing import Final

import numpy as np
import numpy.typing as npt

from licenta_ml.dataset_quality import imaging
from licenta_ml.dataset_quality.imaging import MAX_FILE_BYTES, UnreadableFileError
from licenta_ml.server.paths import resolve_in_root

__all__ = ["MAX_FILE_BYTES", "UnreadableFileError", "decode_png", "read_work_copy"]

_SIGNATURE: Final = b"\x89PNG\r\n\x1a\n"
_HEADER_BYTES: Final = 8 + 8 + 13  # signature, chunk header, IHDR content
_COLOR_TYPES: Final = frozenset({0, 2, 6})  # gray, RGB, RGBA (palette and gray+alpha refused)


def read_work_copy(root: Path, relative: str) -> npt.NDArray[np.uint8]:
    """The working copy at ``relative`` as an RGB array (512, 512, 3).

    Raises InvalidPathError for a path that is not allowed (also when a link leads out of
    ``root``) and UnreadableFileError for a missing, oversized or invalid file."""
    resolve_in_root(root, relative)
    return decode_png(imaging.read_work_bytes(root, relative))


def decode_png(data: bytes) -> npt.NDArray[np.uint8]:
    """A PNG held in memory as an RGB array (512, 512, 3); UnreadableFileError for anything else."""
    _check_header(data)
    return imaging.decode_work_bytes(data)


def _check_header(data: bytes) -> None:
    if len(data) < _HEADER_BYTES or data[:8] != _SIGNATURE or data[12:16] != b"IHDR":
        raise UnreadableFileError()
    (length,) = struct.unpack(">I", data[8:12])
    bit_depth, color_type = data[24], data[25]
    if length != 13 or bit_depth != 8 or color_type not in _COLOR_TYPES:
        raise UnreadableFileError()
