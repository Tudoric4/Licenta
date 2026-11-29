"""Token, Host header, body limit and uniform error bodies on every route."""

from __future__ import annotations

from collections.abc import Iterator

import pytest
from fastapi.testclient import TestClient

from conftest import TEST_PORT, ClientFactory, assert_error

ROUTES = [
    ("GET", "/health"),
    ("GET", "/gpu"),
    ("POST", "/shutdown"),
    ("POST", "/jobs"),
    ("GET", "/jobs"),
    ("GET", "/jobs/0123456789abcdef0123456789abcdef"),
    ("DELETE", "/jobs/0123456789abcdef0123456789abcdef"),
    ("GET", "/does-not-exist"),  # unknown route
    ("DELETE", "/health"),  # wrong method
    ("GET", "/docs"),
    ("GET", "/openapi.json"),
]


@pytest.fixture
def anonymous(make_client: ClientFactory) -> TestClient:
    return make_client(authorized=False)


def _bad_headers(token: str) -> Iterator[dict[str, str]]:
    yield {}
    yield {"Authorization": f"Bearer {'0' * 64}"}
    yield {"Authorization": f"Bearer {token[:-1]}"}
    yield {"Authorization": f"Bearer {token}0"}
    yield {"Authorization": f"Basic {token}"}
    yield {"Authorization": token}
    yield {"Authorization": "Bearer "}
    yield {"Authorization": f"Bearer  {token}"}
    yield {"Authorization": f"Bearer {token.upper() if token != token.upper() else token.lower()}"}
    yield {"Authorization": "Bearer " + "a" * 5000}


@pytest.mark.parametrize(("method", "path"), ROUTES)
def test_requests_without_valid_token_get_401(
    anonymous: TestClient, token: str, method: str, path: str
) -> None:
    for headers in _bad_headers(token):
        response = anonymous.request(method, path, headers=headers)
        assert_error(response, 401, "unauthorized")
        assert token not in response.text


def test_401_takes_precedence_over_bad_host(anonymous: TestClient) -> None:
    response = anonymous.get("/health", headers={"Host": "evil.example"})
    assert_error(response, 401, "unauthorized")


def test_valid_token_is_accepted(client: TestClient) -> None:
    assert client.get("/health").status_code == 200


def test_scheme_is_case_insensitive(anonymous: TestClient, token: str) -> None:
    response = anonymous.get("/health", headers={"Authorization": f"bearer {token}"})
    assert response.status_code == 200


@pytest.mark.parametrize(
    "host",
    [
        "localhost",
        f"localhost:{TEST_PORT}",
        "127.0.0.1",
        f"127.0.0.1:{TEST_PORT + 1}",
        f"127.0.0.1:{TEST_PORT}.evil.example",
        "evil.example",
        f"[::1]:{TEST_PORT}",
    ],
)
def test_unexpected_host_gets_400(client: TestClient, host: str) -> None:
    assert_error(client.get("/health", headers={"Host": host}), 400, "bad_host")


def test_unknown_route_and_wrong_method_use_uniform_body(client: TestClient) -> None:
    assert_error(client.get("/does-not-exist"), 404, "not_found")
    assert_error(client.get("/docs"), 404, "not_found")
    assert_error(client.get("/openapi.json"), 404, "not_found")
    assert_error(client.get("/redoc"), 404, "not_found")
    response = client.delete("/health")
    assert_error(response, 405, "method_not_allowed")
    assert_error(client.put("/jobs"), 405, "method_not_allowed")


def test_no_cors_headers(client: TestClient) -> None:
    response = client.options(
        "/health",
        headers={"Origin": "https://evil.example", "Access-Control-Request-Method": "GET"},
    )
    assert "access-control-allow-origin" not in response.headers


def test_oversize_body_by_content_length_gets_413(client: TestClient) -> None:
    body = b"{" + b" " * 5000 + b"}"
    response = client.post("/jobs", content=body, headers={"Content-Type": "application/json"})
    assert_error(response, 413, "payload_too_large")


def test_oversize_streamed_body_gets_413(client: TestClient) -> None:
    def chunks() -> Iterator[bytes]:
        yield b'{"kind": "instant", "params": {"value": 1}, "x": "'
        for _ in range(10):
            yield b"a" * 1000
        yield b'"}'

    response = client.post("/jobs", content=chunks(), headers={"Content-Type": "application/json"})
    assert "content-length" not in {k.lower() for k in response.request.headers}
    assert_error(response, 413, "payload_too_large")


def test_body_under_limit_is_accepted(client: TestClient) -> None:
    response = client.post("/jobs", json={"kind": "instant", "params": {"value": 2}})
    assert response.status_code == 202


def test_invalid_content_length_is_rejected(client: TestClient) -> None:
    response = client.post(
        "/jobs", content=b"{}", headers={"Content-Type": "application/json", "Content-Length": "-1"}
    )
    assert response.status_code in (400, 422)


def test_unknown_field_is_rejected_without_echo(client: TestClient) -> None:
    response = client.post("/jobs", json={"kind": "instant", "sneaky_field": "VALUE-12345"})
    assert_error(response, 422, "invalid_request")
    assert "VALUE-12345" not in response.text
    assert "sneaky_field" not in response.text


def test_invalid_params_are_rejected_without_echo(client: TestClient) -> None:
    response = client.post("/jobs", json={"kind": "instant", "params": {"value": "NOT-AN-INT"}})
    assert_error(response, 422, "invalid_request")
    assert "NOT-AN-INT" not in response.text
    response = client.post("/jobs", json={"kind": "instant", "params": {"other": "XYZ-987"}})
    assert_error(response, 422, "invalid_request")
    assert "XYZ-987" not in response.text


@pytest.mark.parametrize(
    "body",
    [
        b"",
        b"not json SECRET-1",
        b"[]",
        b'{"kind": 5}',
        b'{"params": {}}',
        b'{"kind": "instant", "params": []}',
    ],
)
def test_malformed_bodies_get_422(client: TestClient, body: bytes) -> None:
    response = client.post("/jobs", content=body, headers={"Content-Type": "application/json"})
    assert_error(response, 422, "invalid_request")
    assert "SECRET-1" not in response.text


def test_unexpected_exception_gets_uniform_500(make_client: ClientFactory) -> None:
    client = make_client()

    @client.app.get("/explode")  # type: ignore[attr-defined]
    async def explode() -> None:
        raise RuntimeError("internal detail /secret/path")

    response = client.get("/explode")
    assert_error(response, 500, "internal_error")
    assert "secret" not in response.text
