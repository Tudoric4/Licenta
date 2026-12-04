"""The weights downloader, without network (an injected ``open_url``)."""

from __future__ import annotations

import hashlib
import io
import urllib.request
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from typing import IO

import pytest

from licenta_ml.tools import fetch_weights
from licenta_ml.tools.fetch_weights import DownloadError, WeightsSpec, is_allowed_url, main

PAYLOAD = bytes(range(256)) * 4096 + b"tail"  # 1 MiB + 4 bytes: more than one chunk
SPEC = WeightsSpec(
    url="https://huggingface.co/timm/x/resolve/abc/model.safetensors",
    file_name="weights.safetensors",
    size=len(PAYLOAD),
    sha256=hashlib.sha256(PAYLOAD).hexdigest(),
)


class FakeResponse(io.BytesIO):
    def __init__(self, body: bytes, url: str, length: str | None) -> None:
        super().__init__(body)
        self.url = url
        self.headers = {} if length is None else {"Content-Length": length}


def opener(
    body: bytes = PAYLOAD,
    *,
    final_url: str | None = None,
    length: str | None = str(len(PAYLOAD)),
    error: Exception | None = None,
    calls: list[str] | None = None,
):  # type: ignore[no-untyped-def]
    @contextmanager
    def open_url(url: str) -> Iterator[IO[bytes]]:
        if calls is not None:
            calls.append(url)
        if error is not None:
            raise error
        yield FakeResponse(body, final_url or url, length)

    return open_url


def leftovers(directory: Path) -> list[str]:
    return sorted(p.name for p in directory.iterdir()) if directory.exists() else []


def test_downloads_verifies_and_renames(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    calls: list[str] = []
    assert main(spec=SPEC, weights_dir=tmp_path, open_url=opener(calls=calls)) == 0
    assert calls == [SPEC.url]
    assert (tmp_path / SPEC.file_name).read_bytes() == PAYLOAD
    assert leftovers(tmp_path) == [SPEC.file_name]
    assert "verified" in capsys.readouterr().out


def test_existing_correct_file_is_not_downloaded_again(tmp_path: Path) -> None:
    (tmp_path / SPEC.file_name).write_bytes(PAYLOAD)
    calls: list[str] = []
    assert main(spec=SPEC, weights_dir=tmp_path, open_url=opener(calls=calls)) == 0
    assert calls == []


def test_existing_wrong_file_is_replaced(tmp_path: Path) -> None:
    (tmp_path / SPEC.file_name).write_bytes(b"x" * len(PAYLOAD))
    assert main(spec=SPEC, weights_dir=tmp_path, open_url=opener()) == 0
    assert (tmp_path / SPEC.file_name).read_bytes() == PAYLOAD


def test_stale_partial_file_is_replaced(tmp_path: Path) -> None:
    (tmp_path / (SPEC.file_name + ".part")).write_bytes(b"old")
    assert main(spec=SPEC, weights_dir=tmp_path, open_url=opener()) == 0
    assert leftovers(tmp_path) == [SPEC.file_name]


@pytest.mark.parametrize(
    ("body", "length"),
    [
        (PAYLOAD[:-1] + b"X", str(len(PAYLOAD))),  # wrong hash
        (PAYLOAD[:-1], None),  # one byte short
        (PAYLOAD + b"more", None),  # longer than expected, no Content-Length
        (PAYLOAD, str(len(PAYLOAD) + 1)),  # announced size wrong
        (PAYLOAD, "abc"),  # unparsable Content-Length
    ],
)
def test_bad_body_fails_and_leaves_nothing(
    tmp_path: Path, body: bytes, length: str | None, capsys: pytest.CaptureFixture[str]
) -> None:
    assert main(spec=SPEC, weights_dir=tmp_path, open_url=opener(body, length=length)) == 1
    assert leftovers(tmp_path) == []
    err = capsys.readouterr().err
    assert "Could not download" in err
    assert str(tmp_path) not in err and SPEC.url not in err


def test_too_long_body_stops_reading_at_the_limit(tmp_path: Path) -> None:
    class Endless(io.RawIOBase):
        url = SPEC.url
        headers: dict[str, str] = {}
        served = 0

        def readable(self) -> bool:
            return True

        def read(self, size: int = -1) -> bytes:
            Endless.served += size
            return b"\0" * size

    @contextmanager
    def open_url(url: str) -> Iterator[IO[bytes]]:
        yield Endless()  # type: ignore[misc]

    assert main(spec=SPEC, weights_dir=tmp_path, open_url=open_url) == 1
    assert Endless.served <= SPEC.size + 1 + fetch_weights.CHUNK_BYTES
    assert leftovers(tmp_path) == []


def test_network_error_fails_cleanly(tmp_path: Path) -> None:
    assert main(spec=SPEC, weights_dir=tmp_path, open_url=opener(error=OSError("boom"))) == 1
    assert leftovers(tmp_path) == []


def test_redirect_to_another_host_is_refused(tmp_path: Path) -> None:
    result = main(
        spec=SPEC, weights_dir=tmp_path, open_url=opener(final_url="https://evil.example/model")
    )
    assert result == 1
    assert leftovers(tmp_path) == []


def test_only_https_urls_of_hugging_face_are_allowed() -> None:
    assert is_allowed_url("https://huggingface.co/a")
    assert is_allowed_url("https://cdn-lfs.huggingface.co/a?x=1")
    assert is_allowed_url("https://cas-bridge.xethub.hf.co/a")
    assert is_allowed_url("https://HF.CO/a")
    assert not is_allowed_url("http://huggingface.co/a")
    assert not is_allowed_url("ftp://huggingface.co/a")
    assert not is_allowed_url("file:///C:/weights")
    assert not is_allowed_url("https://evilhuggingface.co/a")
    assert not is_allowed_url("https://huggingface.co.evil.example/a")
    assert not is_allowed_url("https://user:pw@huggingface.co/a")
    assert not is_allowed_url("https://huggingface.co:8443/a")
    assert not is_allowed_url("https://huggingface.co:notaport/a")


def test_pinned_url_is_allowed() -> None:
    assert is_allowed_url(fetch_weights.WEIGHTS_URL)


def test_disallowed_spec_url_is_never_opened(tmp_path: Path) -> None:
    calls: list[str] = []
    spec = WeightsSpec(url="http://huggingface.co/x", file_name="w", size=1, sha256="0" * 64)
    assert main(spec=spec, weights_dir=tmp_path, open_url=opener(calls=calls)) == 1
    assert calls == []


def test_redirect_handler_refuses_non_hugging_face_targets() -> None:
    handler = fetch_weights._RestrictedRedirectHandler()
    request = urllib.request.Request(SPEC.url)
    with pytest.raises(DownloadError):
        handler.redirect_request(request, io.BytesIO(), 302, "Found", {}, "http://huggingface.co/x")
    with pytest.raises(DownloadError):
        handler.redirect_request(request, io.BytesIO(), 302, "Found", {}, "https://evil.example/x")
    allowed = handler.redirect_request(
        request, io.BytesIO(), 302, "Found", {}, "https://cdn-lfs.huggingface.co/x"
    )
    assert allowed is not None and allowed.full_url == "https://cdn-lfs.huggingface.co/x"


def test_opener_has_no_plain_http_file_or_ftp_handlers() -> None:
    built = fetch_weights.build_opener()
    kinds = {type(handler) for handler in built.handlers}
    assert urllib.request.HTTPSHandler in kinds
    for forbidden in (
        urllib.request.HTTPHandler,
        urllib.request.FileHandler,
        urllib.request.FTPHandler,
        urllib.request.DataHandler,
        urllib.request.ProxyHandler,
    ):
        assert forbidden not in kinds
    with pytest.raises(urllib.error.URLError):
        built.open("http://127.0.0.1:9/never", timeout=1)


# --- several files (the registry of licenta_ml/models/pretrained.py) ---------------------------

SECOND_PAYLOAD = b"second file" * 5000
SECOND = WeightsSpec(
    url="https://huggingface.co/timm/y/resolve/def/model.safetensors",
    file_name="second.safetensors",
    size=len(SECOND_PAYLOAD),
    sha256=hashlib.sha256(SECOND_PAYLOAD).hexdigest(),
    label="second weights",
)


def multi_opener(bodies: dict[str, bytes], calls: list[str]):  # type: ignore[no-untyped-def]
    @contextmanager
    def open_url(url: str) -> Iterator[IO[bytes]]:
        calls.append(url)
        yield FakeResponse(bodies[url], url, None)

    return open_url


def test_every_file_is_downloaded(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    calls: list[str] = []
    bodies = {SPEC.url: PAYLOAD, SECOND.url: SECOND_PAYLOAD}
    result = main(specs=[SPEC, SECOND], weights_dir=tmp_path, open_url=multi_opener(bodies, calls))
    assert result == 0
    assert calls == [SPEC.url, SECOND.url]
    assert (tmp_path / SPEC.file_name).read_bytes() == PAYLOAD
    assert (tmp_path / SECOND.file_name).read_bytes() == SECOND_PAYLOAD
    assert leftovers(tmp_path) == sorted([SPEC.file_name, SECOND.file_name])
    assert "Second weights downloaded and verified." in capsys.readouterr().out


def test_a_correct_file_is_not_downloaded_again_among_several(tmp_path: Path) -> None:
    (tmp_path / SPEC.file_name).write_bytes(PAYLOAD)
    calls: list[str] = []
    bodies = {SPEC.url: PAYLOAD, SECOND.url: SECOND_PAYLOAD}
    result = main(specs=[SPEC, SECOND], weights_dir=tmp_path, open_url=multi_opener(bodies, calls))
    assert result == 0
    assert calls == [SECOND.url]


def test_wrong_hash_on_the_second_file_fails_and_leaves_no_final_file(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    calls: list[str] = []
    bodies = {SPEC.url: PAYLOAD, SECOND.url: SECOND_PAYLOAD[:-1] + b"X"}
    result = main(specs=[SPEC, SECOND], weights_dir=tmp_path, open_url=multi_opener(bodies, calls))
    assert result == 1
    assert leftovers(tmp_path) == [SPEC.file_name]  # the first one is fine and kept
    err = capsys.readouterr().err
    assert "Could not download the second weights (checksum mismatch)." in err
    assert str(tmp_path) not in err and SECOND.url not in err and SECOND.file_name not in err


def test_a_failing_first_file_does_not_stop_the_second(tmp_path: Path) -> None:
    calls: list[str] = []
    bodies = {SPEC.url: b"short", SECOND.url: SECOND_PAYLOAD}
    result = main(specs=[SPEC, SECOND], weights_dir=tmp_path, open_url=multi_opener(bodies, calls))
    assert result == 1
    assert calls == [SPEC.url, SECOND.url]
    assert leftovers(tmp_path) == [SECOND.file_name]


def test_default_is_the_whole_registry(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    from licenta_ml.models.pretrained import PRETRAINED_FILES

    specs = fetch_weights.registry_specs()
    assert [s.file_name for s in specs] == [e.file_name for e in PRETRAINED_FILES.values()]
    assert [(s.url, s.size, s.sha256) for s in specs] == [
        (e.url, e.size, e.sha256) for e in PRETRAINED_FILES.values()
    ]
    assert specs[0] == WeightsSpec()  # the backbone keeps its defaults and messages
    for spec in specs:
        assert is_allowed_url(spec.url)
    for spec in specs:
        (tmp_path / spec.file_name).write_bytes(b"")
    monkeypatch.setattr(fetch_weights, "file_matches", lambda path, size, sha256: True)
    calls: list[str] = []
    assert main(weights_dir=tmp_path, open_url=opener(calls=calls)) == 0
    assert calls == []


@pytest.mark.parametrize(
    "specs",
    [
        [SPEC, SPEC],  # the same file twice
        [WeightsSpec(url=SPEC.url, file_name="../escape.safetensors", size=1, sha256="0" * 64)],
        [WeightsSpec(url=SPEC.url, file_name="sub/w.safetensors", size=1, sha256="0" * 64)],
    ],
)
def test_bad_file_names_are_refused(tmp_path: Path, specs: list[WeightsSpec]) -> None:
    calls: list[str] = []
    with pytest.raises(ValueError):
        main(specs=specs, weights_dir=tmp_path, open_url=opener(calls=calls))
    assert calls == []


def test_spec_and_specs_together_are_refused(tmp_path: Path) -> None:
    with pytest.raises(ValueError):
        main(spec=SPEC, specs=[SECOND], weights_dir=tmp_path, open_url=opener())
