"""Unit tests for scripts/looping_mcp.py."""

import json
import os
import unittest
from unittest import mock

import looping_mcp


class _FakeResponse:
    def __init__(self, body: bytes, content_type: str = "application/json", session_id: str | None = None) -> None:
        self._body = body
        self.headers: dict[str, str] = {"Content-Type": content_type}
        if session_id is not None:
            self.headers["Mcp-Session-Id"] = session_id

    def read(self) -> bytes:
        return self._body

    def __enter__(self) -> "_FakeResponse":
        return self

    def __exit__(self, *args: object) -> None:
        return None


class LoopingClientUrlValidationTests(unittest.TestCase):
    def test_accepts_valid_http_and_https_urls(self) -> None:
        cases = [
            ("http://localhost:8080", "http://localhost:8080/mcp"),
            ("https://looping.example.com/", "https://looping.example.com/mcp"),
            ("https://looping.example.com/base///", "https://looping.example.com/base/mcp"),
            ("HTTPS://looping.example.com/", "HTTPS://looping.example.com/mcp"),
        ]
        for raw_url, expected_url in cases:
            with self.subTest(raw_url=raw_url):
                responses = [
                    _FakeResponse(json.dumps({"jsonrpc": "2.0", "id": 1, "result": {}}).encode(), session_id="sess-1"),
                    _FakeResponse(b""),
                ]
                with (
                    mock.patch.dict(os.environ, {"LOOPING_URL": raw_url, "LOOPING_ADMIN_TOKEN": "test-bearer"}),
                    mock.patch("urllib.request.urlopen", side_effect=responses) as urlopen_mock,
                ):
                    client = looping_mcp.LoopingClient("test-client")

                self.assertEqual(client._url, expected_url)
                self.assertEqual(urlopen_mock.call_count, 2)
                first_request = urlopen_mock.call_args_list[0].args[0]
                self.assertEqual(first_request.full_url, expected_url)

    def test_rejects_disallowed_schemes_and_hostless_urls(self) -> None:
        invalid_urls = [
            "file:///etc/passwd",
            "ftp://looping.example.com",
            "javascript:alert(1)",
            "https://",
            "http:///only-path",
            "looping.example.com",
            "",
        ]
        for raw_url in invalid_urls:
            with self.subTest(raw_url=raw_url):
                with (
                    mock.patch.dict(os.environ, {"LOOPING_URL": raw_url, "LOOPING_ADMIN_TOKEN": "test-bearer"}),
                    mock.patch("urllib.request.urlopen") as urlopen_mock,
                    self.assertRaises(ValueError),
                ):
                    looping_mcp.LoopingClient("test-client")
                urlopen_mock.assert_not_called()


class ParseBodyTests(unittest.TestCase):
    def test_parses_plain_json_response(self) -> None:
        raw = json.dumps({"jsonrpc": "2.0", "id": 1, "result": {"ok": True}}).encode("utf-8")
        self.assertEqual(
            looping_mcp._parse_body(raw, "application/json"),
            {"jsonrpc": "2.0", "id": 1, "result": {"ok": True}},
        )

    def test_returns_empty_dict_for_blank_body(self) -> None:
        self.assertEqual(looping_mcp._parse_body(b"   \n", "application/json"), {})

    def test_parses_last_non_empty_event_stream_payload(self) -> None:
        stream = (
            b"event: message\n"
            b'data: {"jsonrpc": "2.0", "id": 1, "result": {"step": 1}}\n\n'
            b"event: message\n"
            b'data: {"jsonrpc": "2.0", "id": 1, "result": {"step": 2}}\n\n'
            b"data: \n"
        )
        self.assertEqual(
            looping_mcp._parse_body(stream, "Text/Event-Stream; charset=utf-8"),
            {"jsonrpc": "2.0", "id": 1, "result": {"step": 2}},
        )

    def test_returns_empty_dict_for_event_stream_without_data(self) -> None:
        self.assertEqual(looping_mcp._parse_body(b": keep-alive\n\n", "text/event-stream"), {})


if __name__ == "__main__":
    unittest.main()
