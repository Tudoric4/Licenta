"""``resolve_in_root``: every rejection rule of docs/api.md, "Căi de fișiere"."""

from __future__ import annotations

import os
import sys
from pathlib import Path

import pytest

from licenta_ml.server.paths import InvalidPathError, resolve_in_root


@pytest.fixture
def root(tmp_path: Path) -> Path:
    root = tmp_path / "data"
    root.mkdir()
    return root


@pytest.mark.parametrize(
    "relative",
    [
        "images/a.png",
        "a",
        "projects/p1/images/defect 01.png",
        "x/y/z/w.json",
        "names with spaces/inside",
        "dir.with.dots/file.tar.gz",
        "ünïcödé/fișier.png",
        "CONSOLE.txt",
        "COM10",
        "LPT10.txt",
        "nul_file",
        "auxiliary/x",
        ".hidden",
        "...a",
        "a..b",
        " leading",
    ],
)
def test_accepts_valid_paths(root: Path, relative: str) -> None:
    resolved = resolve_in_root(root, relative)
    assert resolved == root.resolve().joinpath(*relative.split("/"))
    assert resolved.is_relative_to(root.resolve())


def test_result_does_not_need_to_exist(root: Path) -> None:
    assert not resolve_in_root(root, "new/file.png").exists()


@pytest.mark.parametrize(
    "relative",
    [
        # empty, over-long, empty components
        "",
        "a" * 1025,
        "a/" + "b" * 256,
        "a//b",
        "a/",
        "./a",
        "a/./b",
        # parent components
        "..",
        "../a",
        "a/../../b",
        "a/..",
        "a/../b",
        # absolute, UNC, drive letters
        "/etc/passwd",
        "//server/share/x",
        "\\\\server\\share\\x",
        "\\\\?\\C:\\Windows",
        "\\Windows",
        "C:\\Windows\\win.ini",
        "C:/Windows/win.ini",
        "C:relative",
        "c:",
        # backslash tricks
        "a\\..\\..\\b",
        "..\\a",
        "a\\b",
        # NTFS alternate data streams
        "file.txt:hidden",
        "file.txt::$DATA",
        # control characters, NUL, format characters
        "a\x00b",
        "a\nb",
        "a\rb",
        "a\tb",
        "a\x1fb",
        "a\x7fb",
        "a\u202eb",  # right-to-left override
        "a\u200bb",  # zero-width space
        "a\u2028b",
        # characters Windows forbids
        "a<b",
        "a>b",
        'a"b',
        "a|b",
        "a?b",
        "a*b",
        # trailing dots and spaces
        "a.",
        "a ",
        "dir./file",
        "dir /file",
        "...",
        # reserved device names, any case, with or without extension
        "CON",
        "con",
        "Con.txt",
        "PRN",
        "AUX.png",
        "NUL",
        "nul.tar.gz",
        "COM1",
        "com9.log",
        "LPT1",
        "lpt5.txt",
        "COM\u00b9",
        "COM0",
        "lpt0.txt",
        "CONIN$",
        "CONOUT$",
        "dir/CON/file",
        "dir/aux",
        "CON .txt",
        # fullwidth compatibility forms that normalise to forbidden constructs
        "\uff0e\uff0e/a",
        "a\uff3cb",
        "a\uff1ab",
        "\uff0fetc",
    ],
)
def test_rejects(root: Path, relative: str) -> None:
    with pytest.raises(InvalidPathError) as raised:
        resolve_in_root(root, relative)
    assert relative not in str(raised.value) or relative == ""


def test_rejects_non_string(root: Path) -> None:
    with pytest.raises(InvalidPathError):
        resolve_in_root(root, None)  # type: ignore[arg-type]
    with pytest.raises(InvalidPathError):
        resolve_in_root(root, b"a")  # type: ignore[arg-type]


def _try_symlink(link: Path, target: Path) -> None:
    try:
        os.symlink(target, link, target_is_directory=target.is_dir())
    except (OSError, NotImplementedError) as error:
        pytest.skip(f"the OS refused to create a symbolic link: {error}")


def test_rejects_symlink_escaping_root(root: Path, tmp_path: Path) -> None:
    outside = tmp_path / "outside"
    outside.mkdir()
    (outside / "secret.txt").write_text("x")
    _try_symlink(root / "link", outside)
    with pytest.raises(InvalidPathError):
        resolve_in_root(root, "link/secret.txt")
    with pytest.raises(InvalidPathError):
        resolve_in_root(root, "link")


def test_rejects_file_symlink_escaping_root(root: Path, tmp_path: Path) -> None:
    outside = tmp_path / "secret.txt"
    outside.write_text("x")
    _try_symlink(root / "file-link", outside)
    with pytest.raises(InvalidPathError):
        resolve_in_root(root, "file-link")


def test_accepts_symlink_inside_root(root: Path) -> None:
    (root / "real").mkdir()
    _try_symlink(root / "alias", root / "real")
    assert resolve_in_root(root, "alias/x.png") == (root / "real" / "x.png").resolve()


@pytest.mark.skipif(sys.platform != "win32", reason="junctions exist only on Windows")
def test_rejects_junction_escaping_root(root: Path, tmp_path: Path) -> None:
    import subprocess

    outside = tmp_path / "outside-junction"
    outside.mkdir()
    completed = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(root / "junction"), str(outside)],
        capture_output=True,
        check=False,
    )
    if completed.returncode != 0:
        pytest.skip("could not create a junction")
    with pytest.raises(InvalidPathError):
        resolve_in_root(root, "junction/file.txt")


def test_root_given_through_a_symlink(tmp_path: Path) -> None:
    real = tmp_path / "real-root"
    real.mkdir()
    _try_symlink(tmp_path / "root-link", real)
    assert resolve_in_root(tmp_path / "root-link", "a/b") == real.resolve() / "a" / "b"
