"""Server settings read from the environment (docs/api.md, "Variabile de mediu")."""

from __future__ import annotations

import re
from collections.abc import MutableMapping
from dataclasses import dataclass, field
from pathlib import Path

TOKEN_ENV = "LICENTA_ML_TOKEN"  # noqa: S105 (variable name, not a secret)
DATA_ROOT_ENV = "LICENTA_ML_DATA_ROOT"
PARENT_WATCH_ENV = "LICENTA_ML_PARENT_WATCH"
MAX_BODY_ENV = "LICENTA_ML_MAX_BODY_BYTES"

DEFAULT_MAX_BODY_BYTES = 32 * 1024 * 1024
# Upper bound for the configurable limit; a larger value is a configuration mistake.
MAX_ALLOWED_BODY_BYTES = 1024 * 1024 * 1024

_TOKEN_PATTERN = re.compile(r"[0-9a-fA-F]{64}")
_INTEGER_PATTERN = re.compile(r"[0-9]{1,10}")


class SettingsError(Exception):
    """The environment does not describe a valid configuration. Never carries values."""


@dataclass(frozen=True, slots=True)
class Settings:
    token: bytes = field(repr=False)
    data_root: Path
    parent_watch_stdin: bool = False
    max_body_bytes: int = DEFAULT_MAX_BODY_BYTES


def load_settings(environ: MutableMapping[str, str]) -> Settings:
    """Reads the settings and removes the token from ``environ`` in every case."""
    token = environ.pop(TOKEN_ENV, None)
    if token is None or _TOKEN_PATTERN.fullmatch(token) is None:
        raise SettingsError(TOKEN_ENV)

    raw_root = environ.get(DATA_ROOT_ENV, "")
    # Path.is_absolute rejects drive-relative ("C:data") and rooted ("\data") paths on Windows.
    if not raw_root or "\x00" in raw_root or not Path(raw_root).is_absolute():
        raise SettingsError(DATA_ROOT_ENV)

    watch = environ.get(PARENT_WATCH_ENV, "")
    if watch not in ("", "stdin"):
        raise SettingsError(PARENT_WATCH_ENV)

    raw_limit = environ.get(MAX_BODY_ENV, "")
    if raw_limit:
        if _INTEGER_PATTERN.fullmatch(raw_limit) is None:
            raise SettingsError(MAX_BODY_ENV)
        max_body = int(raw_limit)
        if not 1 <= max_body <= MAX_ALLOWED_BODY_BYTES:
            raise SettingsError(MAX_BODY_ENV)
    else:
        max_body = DEFAULT_MAX_BODY_BYTES

    return Settings(
        token=token.encode("ascii"),
        data_root=Path(raw_root).resolve(),
        parent_watch_stdin=watch == "stdin",
        max_body_bytes=max_body,
    )
