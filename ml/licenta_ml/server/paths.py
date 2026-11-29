"""Validation of relative paths received in requests (docs/api.md, "Căi de fișiere")."""

from __future__ import annotations

import unicodedata
from pathlib import Path
from typing import Final

MAX_PATH_LENGTH: Final = 1024
MAX_COMPONENT_BYTES: Final = 255

# Characters Windows forbids in file names (besides "/", "\" and ":", rejected separately).
_FORBIDDEN_CHARACTERS: Final = frozenset('<>"|?*\\:')
# Unicode categories rejected anywhere: control, format (e.g. bidi overrides, zero-width),
# surrogates, private use, unassigned, line and paragraph separators.
_FORBIDDEN_CATEGORIES: Final = frozenset({"Cc", "Cf", "Cs", "Co", "Cn", "Zl", "Zp"})

_RESERVED_NAMES: Final = frozenset(
    {"CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$"}
    | {f"{prefix}{digit}" for prefix in ("COM", "LPT") for digit in "0123456789¹²³"}
)


class InvalidPathError(ValueError):
    """The path is rejected. The message never contains the path itself."""

    def __init__(self) -> None:
        super().__init__("invalid path")


def resolve_in_root(root: Path, relative: str) -> Path:
    """Returns the absolute path of ``relative`` inside ``root`` or raises InvalidPathError.

    ``relative`` uses "/" as separator. The result is checked again after resolving symbolic
    links and junctions, so a link that points outside the root is rejected too.
    """
    if not isinstance(relative, str):
        raise InvalidPathError()
    _check_syntax(relative)
    normalized = unicodedata.normalize("NFKC", relative)
    if normalized != relative:
        # Compatibility forms (fullwidth dots, slashes...) must not hide a forbidden construct.
        _check_syntax(normalized)

    root_resolved = root.resolve()
    candidate = root_resolved.joinpath(*relative.split("/"))
    try:
        resolved = candidate.resolve()
    except (OSError, RuntimeError) as error:
        raise InvalidPathError() from error
    if not resolved.is_relative_to(root_resolved):
        raise InvalidPathError()
    return resolved


def _check_syntax(relative: str) -> None:
    if not relative or len(relative) > MAX_PATH_LENGTH:
        raise InvalidPathError()
    for character in relative:
        if character in _FORBIDDEN_CHARACTERS:
            raise InvalidPathError()
        if unicodedata.category(character) in _FORBIDDEN_CATEGORIES:
            raise InvalidPathError()
    if relative.startswith("/"):
        # Absolute POSIX path, or "//server/share" (UNC written with forward slashes).
        raise InvalidPathError()
    for component in relative.split("/"):
        _check_component(component)


def _check_component(component: str) -> None:
    if component in ("", ".", ".."):
        raise InvalidPathError()
    if component[-1] in " .":
        # Windows silently strips trailing dots and spaces, so "a." would alias "a".
        raise InvalidPathError()
    if len(component.encode("utf-8")) > MAX_COMPONENT_BYTES:
        raise InvalidPathError()
    stem = component.split(".", 1)[0].rstrip(" ").upper()
    if stem in _RESERVED_NAMES:
        raise InvalidPathError()
