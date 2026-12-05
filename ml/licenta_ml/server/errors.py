"""Uniform error bodies (docs/api.md, "Erori")."""

from __future__ import annotations

import json
from typing import Final

# Stable code -> (HTTP status, generic English message). Messages never contain received values.
ERRORS: Final[dict[str, tuple[int, str]]] = {
    "bad_host": (400, "Unexpected Host header."),
    "unauthorized": (401, "Unauthorized."),
    "not_found": (404, "The resource does not exist."),
    "job_not_found": (404, "The job does not exist."),
    "session_not_found": (404, "The inspection session does not exist."),
    "method_not_allowed": (405, "Method not allowed."),
    "gpu_busy": (409, "Another job or an inspection session is already using the device."),
    "payload_too_large": (413, "The request body is too large."),
    "unsupported_media_type": (415, "The content type is not supported."),
    "invalid_request": (422, "The request is invalid."),
    "invalid_path": (422, "The path is not allowed."),
    "unknown_job_kind": (422, "Unknown job kind."),
    "invalid_image": (422, "The image is not a valid working copy."),
    "model_unavailable": (422, "The model cannot be loaded."),
    "internal_error": (500, "An unexpected error occurred."),
    "shutting_down": (503, "The server is shutting down."),
    "load_timeout": (504, "Loading the model took too long."),
    "pytorch_unavailable": (503, "PyTorch is not available."),
    "out_of_memory": (507, "Not enough memory."),
}


# Codes a job may end with besides ``internal_error`` (docs/api.md, "Tipul training",
# "Tipul model_evaluation"). They
# appear only in the ``error`` of a Job object, never as HTTP responses: no status here.
JOB_ERRORS: Final[dict[str, str]] = {
    "not_enough_data": "The data does not meet the minimum conditions.",
    "dataset_unreadable": "An image or a mask is missing or is not the expected file.",
    "torch_unavailable": "PyTorch is not available.",
    "weights_unavailable": "A pretrained weights file is missing or does not match.",
    "out_of_memory": "Not enough memory.",
    "model_unavailable": "The model cannot be loaded.",
    "output_unavailable": "The output folder already exists or cannot be written.",
}


class ApiError(Exception):
    """Raised by endpoints; turned into the uniform error body by the app."""

    def __init__(self, code: str) -> None:
        if code not in ERRORS:
            raise ValueError("unknown error code")
        super().__init__(code)
        self.code = code
        self.status, self.message = ERRORS[code]


def error_payload(code: str) -> dict[str, dict[str, str]]:
    return {"error": {"code": code, "message": ERRORS[code][1]}}


def error_body_bytes(code: str) -> bytes:
    return json.dumps(error_payload(code), separators=(",", ":")).encode("utf-8")


def status_of(code: str) -> int:
    return ERRORS[code][0]
