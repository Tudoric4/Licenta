"""Downloads the pretrained weights once: ``python -I -m licenta_ml.tools.fetch_weights``.

Run by ``ml/setup.ps1``, never by the server. Standard library only. Every file of the registry
in ``licenta_ml/models/pretrained.py`` is handled in turn: a file already present with the
pinned size and SHA-256 is left alone, any other is downloaded. The only addresses ever
requested are the pinned URLs of the registry; redirects are followed only to HTTPS hosts of Hugging
Face (``huggingface.co`` / ``hf.co`` and their subdomains). At most the expected number of
bytes is accepted. The download goes to a ``.part`` file next to the target, is checked for
size and SHA-256, and only then renamed onto the target, so a half-written or tampered file
never carries the final name. A failed file does not stop the others. Exit code 0 only when
every file is present and verified at the end.
"""

from __future__ import annotations

import contextlib
import hashlib
import os
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Callable, Iterator, Sequence
from dataclasses import dataclass
from http.client import HTTPResponse
from pathlib import Path
from typing import IO, Final

from licenta_ml.models.backbone import (
    WEIGHTS_FILE_NAME,
    WEIGHTS_SHA256,
    WEIGHTS_SIZE,
    WEIGHTS_URL,
    default_weights_dir,
    file_matches,
)
from licenta_ml.models.pretrained import PRETRAINED_FILES

TIMEOUT_SECONDS: Final = 60
CHUNK_BYTES: Final = 1024 * 1024
ALLOWED_HOST_SUFFIXES: Final = ("huggingface.co", "hf.co")
MAX_REDIRECTS: Final = 5


@dataclass(frozen=True, slots=True)
class WeightsSpec:
    url: str = WEIGHTS_URL
    file_name: str = WEIGHTS_FILE_NAME
    size: int = WEIGHTS_SIZE
    sha256: str = WEIGHTS_SHA256
    label: str = "backbone weights"
    """Used in the messages: never a URL or a path."""


def registry_specs() -> tuple[WeightsSpec, ...]:
    """One spec per file of ``licenta_ml.models.pretrained.PRETRAINED_FILES``."""
    return tuple(
        WeightsSpec(
            url=entry.url,
            file_name=entry.file_name,
            size=entry.size,
            sha256=entry.sha256,
            label=entry.label,
        )
        for entry in PRETRAINED_FILES.values()
    )


class DownloadError(Exception):
    """A download failed. The message is a generic category, never a URL or path."""


def is_allowed_url(url: str) -> bool:
    """HTTPS, default port, and a host that is (a subdomain of) an allowed Hugging Face host."""
    try:
        parts = urllib.parse.urlsplit(url)
        port = parts.port
    except ValueError:
        return False
    host = (parts.hostname or "").lower().rstrip(".")
    if parts.scheme != "https" or port not in (None, 443) or parts.username or parts.password:
        return False
    return any(host == suffix or host.endswith("." + suffix) for suffix in ALLOWED_HOST_SUFFIXES)


class _RestrictedRedirectHandler(urllib.request.HTTPRedirectHandler):
    max_redirections = MAX_REDIRECTS

    def redirect_request(  # type: ignore[override]
        self,
        req: urllib.request.Request,
        fp: IO[bytes],
        code: int,
        msg: str,
        headers: object,
        newurl: str,
    ) -> urllib.request.Request | None:
        if not is_allowed_url(newurl):
            raise DownloadError("redirect refused")
        return super().redirect_request(req, fp, code, msg, headers, newurl)  # type: ignore[arg-type]


def build_opener() -> urllib.request.OpenerDirector:
    """An opener with HTTPS only (no http, ftp, file or data handlers) and checked redirects."""
    opener = urllib.request.OpenerDirector()
    for handler in (
        urllib.request.HTTPSHandler(context=ssl.create_default_context()),
        _RestrictedRedirectHandler(),
        urllib.request.HTTPDefaultErrorHandler(),
        urllib.request.HTTPErrorProcessor(),
        urllib.request.UnknownHandler(),  # any other scheme: URLError
    ):
        opener.add_handler(handler)
    return opener


OpenUrl = Callable[[str], contextlib.AbstractContextManager[IO[bytes]]]


def _default_open(url: str) -> contextlib.AbstractContextManager[IO[bytes]]:
    request = urllib.request.Request(url, headers={"User-Agent": "licenta-ml-setup"})
    response: HTTPResponse = build_opener().open(request, timeout=TIMEOUT_SECONDS)
    return contextlib.closing(response)  # type: ignore[return-value]


def download(spec: WeightsSpec, target: Path, open_url: OpenUrl = _default_open) -> None:
    """Downloads ``spec`` to ``target`` through ``target.part``. Raises DownloadError."""
    if not is_allowed_url(spec.url):
        raise DownloadError("address refused")
    partial = target.with_name(target.name + ".part")
    target.parent.mkdir(parents=True, exist_ok=True)
    with contextlib.suppress(FileNotFoundError):
        partial.unlink()
    done = False
    try:
        digest = hashlib.sha256()
        received = 0
        with open(partial, "xb") as output, open_url(spec.url) as response:
            final_url = getattr(response, "url", None) or spec.url
            if not is_allowed_url(final_url):
                raise DownloadError("redirect refused")
            length = _content_length(response)
            if length is not None and length != spec.size:
                raise DownloadError("unexpected size")
            for chunk in _chunks(response, spec.size):
                received += len(chunk)
                digest.update(chunk)
                output.write(chunk)
            output.flush()
            os.fsync(output.fileno())
        if received != spec.size:
            raise DownloadError("unexpected size")
        if digest.hexdigest() != spec.sha256:
            raise DownloadError("checksum mismatch")
        os.replace(partial, target)
        done = True
    except DownloadError:
        raise
    except (OSError, urllib.error.URLError, ValueError) as error:
        raise DownloadError("network or disk error") from error
    finally:
        if not done:
            with contextlib.suppress(OSError):
                partial.unlink()


def _content_length(response: IO[bytes]) -> int | None:
    headers = getattr(response, "headers", None)
    value = headers.get("Content-Length") if headers is not None else None
    if value is None:
        return None
    try:
        return int(value)
    except ValueError as error:
        raise DownloadError("unexpected size") from error


def _chunks(response: IO[bytes], limit: int) -> Iterator[bytes]:
    """The body in chunks; more than ``limit`` bytes is an error (one extra byte is read)."""
    remaining = limit + 1
    while True:
        chunk = response.read(min(CHUNK_BYTES, remaining))
        if not chunk:
            return
        remaining -= len(chunk)
        if remaining <= 0:
            raise DownloadError("unexpected size")
        yield chunk


def main(
    argv: Sequence[str] | None = None,
    *,
    spec: WeightsSpec | None = None,
    specs: Sequence[WeightsSpec] | None = None,
    weights_dir: Path | None = None,
    open_url: OpenUrl = _default_open,
) -> int:
    """Fetches ``specs`` (default: the whole registry; ``spec`` alone: just that one)."""
    del argv  # no options
    if spec is not None and specs is not None:
        raise ValueError("give spec or specs, not both")
    chosen = (spec,) if spec is not None else tuple(specs) if specs is not None else registry_specs()
    names = [item.file_name for item in chosen]
    if len(set(names)) != len(names) or any(Path(name).name != name for name in names):
        raise ValueError("file names must be distinct plain names")
    directory = weights_dir if weights_dir is not None else default_weights_dir()
    failed = 0
    for item in chosen:
        try:
            if not _fetch_one(item, directory, open_url):
                failed += 1
        except KeyboardInterrupt:
            print("Download cancelled.", file=sys.stderr)
            return 130
    return 1 if failed else 0


def _fetch_one(spec: WeightsSpec, directory: Path, open_url: OpenUrl) -> bool:
    label = spec.label[:1].upper() + spec.label[1:]
    target = directory / spec.file_name
    if file_matches(target, spec.size, spec.sha256):
        print(f"{label} already present and verified.")
        return True
    print(f"Downloading the {spec.label} ({spec.size // (1024 * 1024)} MiB)...")
    try:
        download(spec, target, open_url)
    except DownloadError as error:
        print(f"Could not download the {spec.label} ({error}).", file=sys.stderr)
        return False
    print(f"{label} downloaded and verified.")
    return True


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
