"""Settings validation (docs/api.md, "Variabile de mediu")."""

from __future__ import annotations

from pathlib import Path

import pytest

from licenta_ml.server.config import (
    DATA_ROOT_ENV,
    DEFAULT_MAX_BODY_BYTES,
    MAX_BODY_ENV,
    PARENT_WATCH_ENV,
    TOKEN_ENV,
    Settings,
    SettingsError,
    load_settings,
)

TOKEN = "ab" * 32


def _env(tmp_path: Path, **overrides: str | None) -> dict[str, str]:
    env = {TOKEN_ENV: TOKEN, DATA_ROOT_ENV: str(tmp_path)}
    for key, value in overrides.items():
        if value is None:
            env.pop(key, None)
        else:
            env[key] = value
    return env


def test_valid_settings(tmp_path: Path) -> None:
    env = _env(tmp_path)
    settings = load_settings(env)
    assert settings.token == TOKEN.encode()
    assert settings.data_root == tmp_path.resolve()
    assert settings.parent_watch_stdin is False
    assert settings.max_body_bytes == DEFAULT_MAX_BODY_BYTES
    assert TOKEN_ENV not in env


def test_optional_values(tmp_path: Path) -> None:
    settings = load_settings(_env(tmp_path, **{PARENT_WATCH_ENV: "stdin", MAX_BODY_ENV: "1024"}))
    assert settings.parent_watch_stdin is True
    assert settings.max_body_bytes == 1024


def test_uppercase_hex_token_is_accepted(tmp_path: Path) -> None:
    assert load_settings(_env(tmp_path, **{TOKEN_ENV: "AB" * 32})).token == b"AB" * 32


def test_repr_hides_token(tmp_path: Path) -> None:
    settings = load_settings(_env(tmp_path))
    assert TOKEN not in repr(settings)
    assert isinstance(settings, Settings)


@pytest.mark.parametrize(
    "token",
    [None, "", "ab" * 31, "ab" * 33, "g" * 64, " " + "a" * 63, "a" * 63 + "\n", "ａ" * 64],
)
def test_invalid_token(tmp_path: Path, token: str | None) -> None:
    env = _env(tmp_path, **{TOKEN_ENV: token})
    with pytest.raises(SettingsError) as raised:
        load_settings(env)
    assert TOKEN_ENV not in env  # removed even when invalid
    if token:
        assert token not in str(raised.value)


@pytest.mark.parametrize("root", [None, "", "relative/dir", "C:data", "\\data", "a\x00b"])
def test_invalid_data_root(tmp_path: Path, root: str | None) -> None:
    with pytest.raises(SettingsError):
        load_settings(_env(tmp_path, **{DATA_ROOT_ENV: root}))


@pytest.mark.parametrize("watch", ["1", "true", "STDIN", "pipe"])
def test_invalid_parent_watch(tmp_path: Path, watch: str) -> None:
    with pytest.raises(SettingsError):
        load_settings(_env(tmp_path, **{PARENT_WATCH_ENV: watch}))


@pytest.mark.parametrize("limit", ["0", "-1", "abc", "1.5", " 10", "99999999999", "1073741825"])
def test_invalid_body_limit(tmp_path: Path, limit: str) -> None:
    with pytest.raises(SettingsError):
        load_settings(_env(tmp_path, **{MAX_BODY_ENV: limit}))
