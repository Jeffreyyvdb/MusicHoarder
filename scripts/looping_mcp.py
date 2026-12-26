"""Client for the Looping inbox's MCP endpoint, for the inline Python in .github/workflows/looping.yml.

Reads LOOPING_URL and LOOPING_ADMIN_TOKEN from the environment. Standard library only.
"""

import json
import os
import urllib.parse
import urllib.request


class LoopingClient:
    """An initialized MCP session."""

    def __init__(self, client_name: str) -> None:
        base_url = os.environ["LOOPING_URL"]
        parsed = urllib.parse.urlparse(base_url)
        if parsed.scheme not in ("http", "https") or not parsed.netloc:
            raise ValueError(f"LOOPING_URL must use http or https with a host, got: {base_url!r}")
        self._url = f"{base_url.rstrip('/')}/mcp"
        self._token = os.environ["LOOPING_ADMIN_TOKEN"]
        self._session_id: str | None = None
        self._last_id = 0
        self._request(
            "initialize",
            {
                "protocolVersion": "2025-03-26",
                "capabilities": {},
                "clientInfo": {"name": client_name, "version": "1.0.0"},
            },
        )
        self._request("notifications/initialized", is_notification=True)

    def call_tool(self, name: str, arguments: dict) -> dict:
        res = self._request("tools/call", {"name": name, "arguments": arguments})
        if "error" in res:
            raise RuntimeError(f"MCP tool {name} failed: {res['error']}")
        result = res.get("result", {})
        if result.get("isError"):
            raise RuntimeError(f"MCP tool {name} returned error: {result}")
        return result

    def _request(self, method: str, params: dict | None = None, is_notification: bool = False) -> dict:
        body: dict = {"jsonrpc": "2.0", "method": method}
        if not is_notification:
            self._last_id += 1
            body["id"] = self._last_id
        if params is not None:
            body["params"] = params

        headers = {
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
            "Authorization": f"Bearer {self._token}",
        }
        if self._session_id:
            headers["Mcp-Session-Id"] = self._session_id

        request = urllib.request.Request(  # noqa: S310 - scheme validated in __init__
            self._url, data=json.dumps(body).encode("utf-8"), headers=headers, method="POST"
        )
        with urllib.request.urlopen(request, timeout=30) as resp:  # noqa: S310 - scheme validated in __init__
            self._session_id = resp.headers.get("Mcp-Session-Id") or self._session_id
            return _parse_body(resp.read(), resp.headers.get("Content-Type", ""))


def _parse_body(raw: bytes, content_type: str) -> dict:
    """The JSON-RPC answer, from plain JSON or from the last event of an event stream."""
    text = raw.decode("utf-8", errors="replace").strip()
    if "text/event-stream" in content_type.lower():
        events = [line[len("data:") :].strip() for line in text.splitlines() if line.startswith("data:")]
        text = next((event for event in reversed(events) if event), "")
    return json.loads(text) if text else {}
