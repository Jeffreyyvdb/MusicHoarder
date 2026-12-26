"""
Streaming-FLAC acquisition sidecar for MusicHoarder.

A thin FastAPI wrapper around the `mornye` pip module (v2.2.8 — the active successor to
`SpotiFLAC`). MusicHoarder's C# side (`StreamingFlacDownloadProvider` /
`StreamingFlacSidecarClient`) treats this as an opaque HTTP service and owns ALL metadata — so this
wrapper runs with enrichment, lyrics, canvas, and artwork OFF and writes a single, untagged FLAC
into the shared staging volume.

Contract (must match StreamingFlacSidecarClient.cs):
  GET  /live     -> 200 {"status":"ok"}                                   # local container liveness (no upstream I/O)
                    503 {"status":"unhealthy","error":"..."}
  GET  /health   -> 200 {"status":"ok","providers":[...]}                 # upstream provider readiness
                    503 {"status":"unhealthy","providers":[],"error":"..."}
  POST /acquire  -> {"status":"ok","file":"<abs path>","provider":"tidal"}
                    {"status":"not_found","error":"no lossless source"}   # C# maps -> Missing (fall through)
                    {"status":"unavailable","error":"..."}                # C# maps -> ProviderUnavailable (fall
                                                                          # through, offer the track again later)
                    {"status":"error","error":"..."}                      # C# maps -> Failed (stop the chain)

Opt-in and off by default — see README.md. Although the only caller is MusicHoarder's own API (which
sends a GUID stem and the configured staging dir), the request fields are still validated here:
the write path is confined to SPOTIFLAC_STAGING_DIR and the filename is restricted to a safe charset,
so a malformed/hostile request can't traverse out of the staging volume, and error responses never
carry raw exception text.
"""

from __future__ import annotations

import asyncio
import contextvars
import logging
import os
import re
import shutil
import sys
import tempfile
import threading
import time
from contextlib import asynccontextmanager
from dataclasses import dataclass, field, replace
from typing import Any

import httpx
from fastapi import FastAPI
from fastapi.concurrency import run_in_threadpool
from fastapi.responses import JSONResponse
from pydantic import BaseModel

logging.basicConfig(level=logging.INFO)
logger = logging.getLogger("spotiflac-sidecar")

# Default lossless providers if a request doesn't specify. Amazon is out of scope (CENC decryption).
DEFAULT_SERVICES = ["qobuz", "tidal"]

# `mornye` 2.x ships without a built-in extension registry; default to the official unified registry
# so default configuration works out of the box. Override via SPOTIFLAC_REGISTRIES / MORNYE_REGISTRIES.
DEFAULT_REGISTRY_URL = "https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/registry-unified.json"

# Optional self-hosted backends (point at your own hifi-api / Qobuz-DL instead of the community relay).
TIDAL_CUSTOM_API = (os.environ.get("SPOTIFLAC_TIDAL_CUSTOM_API") or "").strip() or None
QOBUZ_LOCAL_API_URL = (os.environ.get("SPOTIFLAC_QOBUZ_LOCAL_API_URL") or "").strip() or None

# All writes are confined under this root (the shared staging volume, mounted at the same path the API
# sees). A request's output_dir must resolve to it or a subdirectory; anything else is rejected.
STAGING_ROOT = os.path.realpath(os.environ.get("SPOTIFLAC_STAGING_DIR", "/data/downloads"))

# Filenames are caller-supplied but must be a bare, safe stem (the API sends a GUID hex). This blocks
# path separators, "..", NUL, etc. before the value is ever used to build a filesystem path.
_STEM_RE = re.compile(r"^[A-Za-z0-9_-]{1,128}$")

_ISRC_RE = re.compile(r"^[A-Z]{2}[A-Z0-9]{3}[0-9]{7}$")
_SPOTIFY_TRACK_RE = re.compile(r"^https://open\.spotify\.com/track/([A-Za-z0-9]{22})(?:[?#].*)?$")
_URL_REDACT_RE = re.compile(r"https?://\S+", re.IGNORECASE)

# Per acquire: the (Spotify id, ISRC) the API sent. Context variable because acquires run concurrently
# in worker threads, each with its own event loop whose tasks inherit the thread's context.
_sent_isrc: contextvars.ContextVar[tuple[str, str] | None] = contextvars.ContextVar("sent_isrc", default=None)

_module_hooks_lock = threading.Lock()
_isrc_hook_installed = False

# Serializes ExtensionManager syncs so concurrent requests never race extracting extension archives.
_ext_sync_lock = threading.Lock()
_ext_last_sync_at: float = 0.0
_ext_last_sync_ok: bool = False
_EXT_SYNC_TTL_S = 3600.0
_EXT_SYNC_RETRY_S = 30.0

# The provider probe is real network I/O against the upstream backends, while /health is polled every
# 30s by the Docker HEALTHCHECK (10s timeout). Bound the entire probe under 8s and cache healthy
# probes for 5 minutes (empty/unhealthy probes expire after 30s so recovery is noticed promptly).
_PROBE_DEADLINE_S = 8.0
_PROBE_TIMEOUT_S = 5.0
_PROBE_TTL_S = 300.0
_PROBE_TTL_EMPTY_S = 30.0
_STARTUP_SYNC_TIMEOUT_S = 25.0

_probe_lock = asyncio.Lock()
_probe_cache: _HealthSnapshot | None = None

# Mornye's JSExtensionProvider wraps every checkAvailability failure as "Track not available: <reason>",
# even when <reason> is an HTTP 503 outage or Cloudflare block. Strip that prefix before classifying.
_TRACK_NOT_AVAILABLE_PREFIX_RE = re.compile(r"^\s*track\s+not\s+available\s*:\s*", re.IGNORECASE)

# Mornye's core/http.py converts EVERY HTTP 404 (including a dead relay or mirror URL) into
# TrackNotFoundError(provider, str(resp.url)), formatted as "Track not found for: https://...".
# Treat raw URL 404s as upstream/relay failures, never as confirmed catalog misses.
_URL_404_RE = re.compile(r"\btrack\s+not\s+found\s+for\s*:\s*https?://", re.IGNORECASE)

# Any of these patterns in a provider failure means an upstream outage, auth/session failure, network
# fault, rate limit, or broken configuration — NEVER a confirmed absence of the track.
# Patterns are anchored to transport/protocol terms so song titles like "500 Miles" don't false-match.
_UPSTREAM_OR_INFRA_RE = re.compile(
    r"(?:"
    r"\b(?:http|status)\s*[45]\d\d\b"
    r"|\(\s*(?:401|403|429|500|502|503|504)\s*\)"
    r"|\btrack\s+not\s+found\s+for\s*:\s*https?://"
    r"|auth[_\s-]*failed|\bunauthorized\b|\bforbidden\b"
    r"|rate[_\s-]*limit|too\s+many\s+requests"
    r"|network[_\s-]*error|\btimed?\s*out\b|\btimeout\b"
    r"|connection\s+(?:refused|reset|closed|aborted|timed?\s*out|error|failed)"
    r"|\bunreachable\b|\beconnrefused\b|\beconnreset\b|\benotfound\b"
    r"|dns\s+(?:error|failed|resolution|lookup)|(?:ssl|tls)\s+(?:error|handshake|certificate)|fetch\s+failed"
    r"|temporarily\s+unavailable|service\s+unavailable|bad\s+gateway|gateway\s+timeout|internal\s+server\s+error"
    r"|provider\s+error|upstream\s+(?:error|timeout|unavailable|failed|5\d\d)|api[_\s-]*error"
    r"|no\s+\w+\s+(?:api|mirror|download\s+source)|returned\s+a\s+usable|no\s+usable\s+(?:download|payload|source|mirror|endpoint)"
    r"|not\s+configured|not\s+installed|no\s+extension|no\s+provider|missing\s+extension|does\s+not\s+implement"
    r"|cloudflare|turnstile|just\s+a\s+moment|verification\s+paused|verification\s+required|signed\s+session|captcha"
    r"|(?:cloudflare|turnstile|bot)\s+challenge|(?:headless\s+)?(?:chromium|browser)\s+(?:failed|error|crash|launch)"
    r"|without\s+confirmation\s+that\s+the\s+requested\s+tier\s+is\s+unavailable"
    r")",
    re.IGNORECASE,
)

# The gateway in front of the providers refused or lost our signed session (its bot check failed, or
# mornye is pausing before the next verification). It holds for every track, and nothing was tried
# against this one. Kept to phrases that cannot be a track or artist name ("Turnstile" is a band).
_SESSION_FAILURE_RE = re.compile(
    r"(?:"
    r"verification\s+paused|\bverif(?:y|ication)[_\s]+required\b"
    r"|turnstile\s+(?:token|challenge)|cloudflare\s+challenge|just\s+a\s+moment\s*(?:\.{3}|…)"
    r"|signed\s+session|\bsession\.signedfetch\b|/v2/bootstrap\b"
    r")",
    re.IGNORECASE,
)
_SESSION_ERROR = "provider session unavailable"

# After a failed bot check mornye asks the gateway nothing for minutes to hours, for any track and any
# provider behind it. The other session failures can be one request that went wrong, so only this one
# may turn the gateway off for the songs that follow.
_SESSION_PAUSED_RE = re.compile(r"verification\s+paused", re.IGNORECASE)

# True from an acquire that met that pause until something gets past it. /acquire then skips the
# providers behind the gateway, and /health reports them: the gateway's own status page stays green when
# it refuses only this server. Process memory is enough: the first acquire after a restart sets it again.
_gateway_session_broken = False

# While it is broken a background task retries the song last turned away, so no song waits for the test.
# mornye's first pause is 5 minutes; a longer outage is asked about less often.
_SESSION_RETEST_MIN_S = 300.0
_SESSION_RETEST_MAX_S = 1800.0
_SESSION_RETEST_TIMEOUT_S = 300
_SESSION_RETEST_HANG_S = _SESSION_RETEST_TIMEOUT_S + 60.0
_session_retest_request: tuple[AcquireRequest, list[str]] | None = None
_session_retest_task: asyncio.Task[None] | None = None

# Affirmative indicators that a healthy provider searched for the track and confirmed it (or the
# requested lossless tier) does not exist in its catalog.
_CONFIRMED_NOT_FOUND_RE = re.compile(
    r"(?:"
    r"\btrack[_\s-]*not[_\s-]*found\b"
    r"|\bno\s+(?:verified\s+)?(?:[a-z0-9_-]+\s+)?track\s+match\s+found\b"
    r"|\bno\s+matching\s+track\b"
    r"|\bno\s+track\s+match\b"
    r"|\bprepared\s+[a-z0-9_-]+\s+track\s+no\s+longer\s+matched\b"
    r"|\bwrong\s+track\s*:"
    r"|\b(?:requested\s+)?(?:track|quality|codec)(?:\s+is)?\s+(?:not\s+available|unavailable|not\s+found)\b"
    r"|\b(?:catalog\s+)?quality\s+below\s+requested\b"
    r"|\bbelow\s+requested\s+quality\b"
    r"|\bno\s+lossless(?:\s+source)?\b"
    r"|\bnot\s+found\s+on\s+[a-z0-9_-]+\b"
    r"|\btrack\s+does\s+not\s+exist\b"
    r")",
    re.IGNORECASE,
)


@dataclass
class _HealthSnapshot:
    probed_at: float
    providers: list[str]
    unhealthy_providers: dict[str, str] = field(default_factory=dict)
    error: str | None = None


@dataclass
class _ProviderFailure:
    provider: str
    reason: str
    retryable: bool = False


@dataclass
class _AcquireOutcome:
    ok: bool = False
    provider: str | None = None
    failures: list[_ProviderFailure] = field(default_factory=list)
    no_providers: bool = False
    unexpected_error: str | None = None
    track_not_found_exception: bool = False
    hook_attached: bool = True
    services_count: int = 1


class AcquireRequest(BaseModel):
    spotify_url: str
    quality: str = "LOSSLESS"
    services: list[str] | None = None
    output_dir: str
    filename_stem: str
    timeout_s: int = 120
    # The track's ISRC as MusicHoarder knows it. Older API versions do not send it.
    isrc: str | None = None


@asynccontextmanager
async def _lifespan(_app: FastAPI):
    _apply_registry_env()
    try:
        await asyncio.wait_for(
            run_in_threadpool(_ensure_extensions_synced, True),
            timeout=_STARTUP_SYNC_TIMEOUT_S,
        )
    except Exception:  # startup sync is best-effort; /health and /acquire retry lazily.
        logger.warning("initial extension sync did not complete during startup", exc_info=True)
    yield


app = FastAPI(title="spotiflac-sidecar", lifespan=_lifespan)


def _redact_urls(text: str) -> str:
    """Strip URLs (which may contain credentials or signed query strings) before logging."""
    return _URL_REDACT_RE.sub("[url]", text or "")


def _configured_registries() -> list[str]:
    """Extension registry URLs to sync from (SPOTIFLAC_REGISTRIES -> MORNYE_REGISTRIES -> default)."""
    raw = os.environ.get("SPOTIFLAC_REGISTRIES") or os.environ.get("MORNYE_REGISTRIES") or DEFAULT_REGISTRY_URL
    urls = [u.strip() for u in raw.split(",") if u.strip()]
    return urls or [DEFAULT_REGISTRY_URL]


def _apply_registry_env() -> list[str]:
    """Ensure MORNYE_REGISTRIES is populated so mornye's ExtensionManager and utilities find the registry."""
    registries = _configured_registries()
    if os.environ.get("SPOTIFLAC_REGISTRIES") or not os.environ.get("MORNYE_REGISTRIES"):
        os.environ["MORNYE_REGISTRIES"] = ",".join(registries)
    return registries


def _normalize_service_name(name: str) -> str:
    """Normalize provider/extension ids like 'ext:tidal-web' or 'qobuz-web' to canonical service names."""
    cleaned = (name or "").strip().lower()
    if cleaned.startswith("ext:"):
        cleaned = cleaned[4:]
    for suffix in ("-web", "-py"):
        if cleaned.endswith(suffix):
            cleaned = cleaned[: -len(suffix)]
    return cleaned


def _canonical_spotify_track_url(url: str) -> str | None:
    """
    Validate a Spotify track URL and return its canonical ``https://open.spotify.com/track/<id>``
    form with any query string or fragment stripped, or None if invalid.
    """
    if not isinstance(url, str) or any(ch.isspace() for ch in url):
        return None
    match = _SPOTIFY_TRACK_RE.fullmatch(url)
    if match is None:
        return None
    return f"https://open.spotify.com/track/{match.group(1)}"


def _safe_output_path(output_dir: str, filename_stem: str) -> str | None:
    """
    Resolve the absolute FLAC path for this request, or None if it would escape the staging root or
    the filename isn't a safe bare stem. Both checks act as sanitizers before any path is used on disk.
    """
    if not _STEM_RE.fullmatch(filename_stem):
        return None

    base = os.path.realpath(output_dir)
    if base != STAGING_ROOT and not base.startswith(STAGING_ROOT + os.sep):
        return None

    candidate = os.path.realpath(os.path.join(base, filename_stem + ".flac"))
    if candidate != os.path.join(base, filename_stem + ".flac"):
        # realpath changed the string (symlink / traversal) — reject rather than follow it.
        return None
    if not candidate.startswith(STAGING_ROOT + os.sep):
        return None
    return candidate


def _ensure_extensions_synced(force: bool = False) -> bool:
    """
    Install/update mornye extensions from the configured registry, serialized by a lock and rate-limited
    by TTL so concurrent callers never race unpacking extension archives.

    A sync is considered complete only when `utilities` and every default lossless service extension
    are installed; partial installs retry after `_EXT_SYNC_RETRY_S` while healthy installs refresh
    every `_EXT_SYNC_TTL_S`.
    """
    global _ext_last_sync_at, _ext_last_sync_ok

    now = time.monotonic()
    ttl = _EXT_SYNC_TTL_S if _ext_last_sync_ok else _EXT_SYNC_RETRY_S
    if not force and _ext_last_sync_at > 0 and (now - _ext_last_sync_at) < ttl:
        return _ext_last_sync_ok

    with _ext_sync_lock:
        now = time.monotonic()
        ttl = _EXT_SYNC_TTL_S if _ext_last_sync_ok else _EXT_SYNC_RETRY_S
        if not force and _ext_last_sync_at > 0 and (now - _ext_last_sync_at) < ttl:
            return _ext_last_sync_ok

        _apply_registry_env()
        try:
            from mornye.extensions.manager import ExtensionManager

            ExtensionManager(auto_install_downloads=True)
            utilities_ok, installed_map = _installed_service_extensions()
            _ext_last_sync_ok = utilities_ok and all(svc in installed_map for svc in DEFAULT_SERVICES)
            if utilities_ok:
                _hook_signed_session_http1()
        except Exception:
            logger.warning("extension sync failed", exc_info=True)
            _ext_last_sync_ok = False
        finally:
            _ext_last_sync_at = time.monotonic()
        return _ext_last_sync_ok


def _installed_service_extensions() -> tuple[bool, dict[str, str]]:
    """
    Return (utilities_installed, {canonical_service: extension_name}) for currently installed extensions.
    """
    try:
        from mornye.extensions.catalog import canonical_service_name
        from mornye.extensions.manager import ExtensionManager

        manager = ExtensionManager(auto_install_downloads=False)
        installed = manager.list_installed()
    except Exception:
        logger.warning("failed to list installed mornye extensions", exc_info=True)
        return False, {}

    utilities_installed = False
    services: dict[str, str] = {}
    for ext in installed:
        ext_name = str(getattr(ext, "name", "") or "").strip()
        if not ext_name:
            continue
        if ext_name == "utilities":
            utilities_installed = True
            continue
        svc = _normalize_service_name(canonical_service_name(ext_name) or ext_name)
        if svc and svc not in services:
            services[svc] = ext_name
    return utilities_installed, services


def _custom_endpoint_for(service: str) -> str | None:
    if service == "tidal":
        return TIDAL_CUSTOM_API
    if service == "qobuz":
        return QOBUZ_LOCAL_API_URL
    return None


def _sanitize_health_detail(detail: str) -> str:
    """Keep health diagnostics concise and free of URLs, tokens, or stack traces."""
    raw = (detail or "").strip()
    if not raw:
        return "unavailable"
    low = raw.lower()
    m = re.search(r"\bhttp\s*(\d{3})\b", low)
    if m:
        return f"HTTP {m.group(1)}"
    if "timeout" in low or "timed out" in low:
        return "timeout"
    if "not installed" in low:
        return "not installed"
    if "unexpected content" in low:
        return "unexpected content"
    if any(tok in low for tok in ("connect", "dns", "refused", "reset", "eof", "fetch failed", "unreachable")):
        return "unreachable"
    return "unavailable"


async def _probe_custom_endpoint(url: str, timeout_s: float) -> tuple[bool, str]:
    """
    Probe a user-configured custom backend endpoint.

    Requires 2xx-3xx AND rejects HTML responses (such as reverse-proxy landing pages or captive
    portals) so a misconfigured URL doesn't report healthy.
    """
    bounded = max(1.0, timeout_s)
    try:
        async with httpx.AsyncClient(
            timeout=httpx.Timeout(
                connect=min(2.0, bounded), read=bounded, write=min(2.0, bounded), pool=min(2.0, bounded)
            ),
            follow_redirects=False,
            http2=False,
        ) as client:
            resp = await client.get(url, headers={"Accept": "application/json,text/plain"})
        content_type = (resp.headers.get("content-type") or "").lower()
        if "text/html" in content_type or "application/xhtml" in content_type:
            return False, "unexpected content"
        if 200 <= resp.status_code < 400:
            return True, f"HTTP {resp.status_code}"
        return False, f"HTTP {resp.status_code}"
    except httpx.TimeoutException:
        return False, "timeout"
    except Exception:
        return False, "unreachable"


@app.get("/live")
async def live():
    """
    Local container liveness check for Docker/Swarm HEALTHCHECK.

    Checks only local process/runtime health (never third-party provider reachability) so an
    upstream Tidal/Qobuz/GitHub outage never causes Swarm to kill-loop a healthy container or
    block stop-first rollouts.
    """
    if shutil.which("node") is None:
        return JSONResponse(
            status_code=503,
            content={"status": "unhealthy", "error": "node runtime not available"},
        )
    return {"status": "ok"}


@app.get("/health")
async def health():
    """
    Report which lossless providers are genuinely reachable and ready.

    Returns HTTP 200 with ``{"status": "ok", "providers": [...]}`` when at least one lossless
    provider is healthy, and HTTP 503 with ``{"status": "unhealthy", "providers": [], ...}`` when
    zero providers are working so MusicHoarder and operators can distinguish a working provider
    pool from an upstream outage or broken extension setup. Providers behind the gateway count as
    unhealthy while its session is broken, even when the gateway itself answers.
    """
    snapshot = _with_session_state(await _health_snapshot())
    if snapshot.providers:
        body: dict[str, Any] = {"status": "ok", "providers": list(snapshot.providers)}
        if snapshot.unhealthy_providers:
            body["unhealthy_providers"] = dict(snapshot.unhealthy_providers)
        return body

    body = {
        "status": "unhealthy",
        "providers": [],
        "error": snapshot.error or "no working lossless providers",
    }
    if snapshot.unhealthy_providers:
        body["unhealthy_providers"] = dict(snapshot.unhealthy_providers)
    return JSONResponse(status_code=503, content=body)


def _with_session_state(snapshot: _HealthSnapshot) -> _HealthSnapshot:
    """Applied on top of the cached probe, so a session outage shows at once."""
    if not _gateway_session_broken:
        return snapshot
    blocked = [svc for svc in snapshot.providers if _custom_endpoint_for(svc) is None]
    working = [svc for svc in snapshot.providers if svc not in blocked]
    return replace(
        snapshot,
        providers=working,
        unhealthy_providers={**snapshot.unhealthy_providers, **{svc: "session unavailable" for svc in blocked}},
        error=snapshot.error if working or not blocked else _SESSION_ERROR,
    )


async def _health_snapshot() -> _HealthSnapshot:
    """Cached health probe for DEFAULT_SERVICES. Never raises."""
    global _probe_cache

    fresh = _cached_health()
    if fresh is not None:
        return fresh

    async with _probe_lock:
        fresh = _cached_health()
        if fresh is not None:
            return fresh

        try:
            snapshot = await asyncio.wait_for(_probe_providers(), timeout=_PROBE_DEADLINE_S)
        except TimeoutError:
            logger.warning("health probe exceeded overall deadline of %.1fs", _PROBE_DEADLINE_S)
            snapshot = _HealthSnapshot(
                probed_at=time.monotonic(),
                providers=[],
                unhealthy_providers={svc: "timeout" for svc in DEFAULT_SERVICES},
                error="health probe timed out",
            )
        except Exception:
            logger.warning("health probe failed unexpectedly", exc_info=True)
            snapshot = _HealthSnapshot(
                probed_at=time.monotonic(),
                providers=[],
                unhealthy_providers={svc: "unavailable" for svc in DEFAULT_SERVICES},
                error="health probe failed",
            )

        _probe_cache = snapshot
        return snapshot


def _cached_health() -> _HealthSnapshot | None:
    cached = _probe_cache
    if cached is None:
        return None
    ttl = _PROBE_TTL_S if cached.providers else _PROBE_TTL_EMPTY_S
    return cached if (time.monotonic() - cached.probed_at) < ttl else None


async def _probe_providers() -> _HealthSnapshot:
    """Verify runtime prerequisites, installed extensions, and upstream serviceHealth."""
    deadline = time.monotonic() + _PROBE_DEADLINE_S

    if shutil.which("node") is None:
        return _HealthSnapshot(
            probed_at=time.monotonic(),
            providers=[],
            unhealthy_providers={svc: "node runtime missing" for svc in DEFAULT_SERVICES},
            error="node runtime not available",
        )

    utilities_ok, installed_map = await run_in_threadpool(_installed_service_extensions)
    # Sync if anything required is missing, or periodically once the sync TTL has elapsed.
    needs_sync = not utilities_ok or not all(svc in installed_map for svc in DEFAULT_SERVICES)
    if needs_sync or (time.monotonic() - _ext_last_sync_at) >= _EXT_SYNC_TTL_S:
        remaining = max(1.0, min(_PROBE_TIMEOUT_S, deadline - time.monotonic()))
        try:
            await asyncio.wait_for(
                run_in_threadpool(_ensure_extensions_synced, False),
                timeout=remaining,
            )
        except Exception:
            logger.warning("extension sync during health probe failed", exc_info=True)
        utilities_ok, installed_map = await run_in_threadpool(_installed_service_extensions)

    if not utilities_ok:
        return _HealthSnapshot(
            probed_at=time.monotonic(),
            providers=[],
            unhealthy_providers={svc: "utilities extension not installed" for svc in DEFAULT_SERVICES},
            error="utilities extension not installed",
        )

    installed_services = [svc for svc in DEFAULT_SERVICES if svc in installed_map]
    if not installed_services:
        return _HealthSnapshot(
            probed_at=time.monotonic(),
            providers=[],
            unhealthy_providers={svc: "not installed" for svc in DEFAULT_SERVICES},
            error="no lossless extensions installed",
        )

    # Probe custom endpoints (when configured) and default extension serviceHealth concurrently
    # within the shared probe deadline.
    custom_targets: dict[str, str] = {}
    default_ext_names: list[str] = []
    for svc in installed_services:
        custom_url = _custom_endpoint_for(svc)
        if custom_url:
            custom_targets[svc] = custom_url
        else:
            default_ext_names.append(installed_map[svc])

    remaining = max(1.0, min(_PROBE_TIMEOUT_S, deadline - time.monotonic()))

    async def _run_default_checks() -> dict[str, dict[str, Any]]:
        if not default_ext_names:
            return {}
        try:
            from mornye.core.health_check import run_extension_health_check

            rows = await asyncio.wait_for(
                run_extension_health_check(names=default_ext_names),
                timeout=remaining,
            )
            out: dict[str, dict[str, Any]] = {}
            for row in rows or []:
                svc = _normalize_service_name(str(row.get("service") or row.get("name") or ""))
                if svc:
                    out[svc] = row
            return out
        except Exception:
            logger.warning("extension health check failed", exc_info=True)
            return {}

    async def _run_custom_checks() -> dict[str, tuple[bool, str]]:
        if not custom_targets:
            return {}
        svcs = list(custom_targets.keys())
        results = await asyncio.gather(*(_probe_custom_endpoint(custom_targets[s], remaining) for s in svcs))
        return dict(zip(svcs, results, strict=True))

    rows_by_service, custom_results = await asyncio.gather(
        _run_default_checks(),
        _run_custom_checks(),
    )

    working: list[str] = []
    unhealthy: dict[str, str] = {}

    for svc in DEFAULT_SERVICES:
        if svc not in installed_map:
            unhealthy[svc] = "not installed"
            continue

        if svc in custom_results:
            custom_ok, custom_detail = custom_results[svc]
            if custom_ok:
                working.append(svc)
            else:
                unhealthy[svc] = _sanitize_health_detail(custom_detail)
            continue

        row = rows_by_service.get(svc)
        if row and row.get("ok"):
            working.append(svc)
            continue

        detail = ""
        if row and isinstance(row.get("checks"), list):
            for chk in row["checks"]:
                if isinstance(chk, dict) and not chk.get("ok"):
                    detail = str(chk.get("detail") or "")
                    if detail:
                        break
        unhealthy[svc] = _sanitize_health_detail(detail)

    return _HealthSnapshot(
        probed_at=time.monotonic(),
        providers=working,
        unhealthy_providers=unhealthy,
        error=None if working else "no working lossless providers",
    )


@app.post("/acquire")
async def acquire(req: AcquireRequest):
    """
    Acquire one Spotify track as a single lossless FLAC named ``{filename_stem}.flac`` inside the
    request's output_dir, which must resolve within the staging root.
    """
    global _gateway_session_broken

    canonical_url = _canonical_spotify_track_url(req.spotify_url)
    if canonical_url is None:
        logger.warning("rejected invalid spotify url (%r)", _redact_urls(req.spotify_url))
        return {"status": "error", "error": "invalid spotify url"}

    raw_services = req.services or DEFAULT_SERVICES
    services: list[str] = []
    for svc in raw_services:
        norm = _normalize_service_name(svc)
        if norm and norm not in services:
            services.append(norm)
    if not services:
        services = list(DEFAULT_SERVICES)

    output_path = _safe_output_path(req.output_dir, req.filename_stem)
    if output_path is None:
        logger.warning("rejected unsafe output path (dir=%r stem=%r)", req.output_dir, req.filename_stem)
        return {"status": "error", "error": "invalid output path"}

    os.makedirs(os.path.dirname(output_path), exist_ok=True)
    canonical_req = req.model_copy(update={"spotify_url": canonical_url})

    gateway_services = [svc for svc in services if _custom_endpoint_for(svc) is None]
    skipped_gateway = _gateway_session_broken and bool(gateway_services)
    if skipped_gateway:
        _retest_session_with(canonical_req, gateway_services)
        services = [svc for svc in services if svc not in gateway_services]
        if not services:
            return {"status": "unavailable", "error": _SESSION_ERROR}

    try:
        # Run off the event loop in an isolated worker thread with its own event loop so mornye's
        # per-loop NetworkManager cleanup cannot close another concurrent request's HTTP client.
        outcome = await run_in_threadpool(_run_mornye, canonical_req, services, output_path)
    except Exception:
        logger.warning("acquire failed unexpectedly for %s", _redact_urls(canonical_url), exc_info=True)
        return {"status": "error", "error": "acquisition failed"}

    if outcome.ok and await run_in_threadpool(_is_nonempty_file, output_path):
        provider = outcome.provider or services[0]
        if _custom_endpoint_for(provider) is None:
            _gateway_session_broken = False
        return {
            "status": "ok",
            "file": output_path,
            "provider": provider,
        }

    result = _classify_acquire_failure(canonical_url, outcome)
    if skipped_gateway:
        return {"status": "unavailable", "error": _SESSION_ERROR}
    if gateway_services and _is_session_paused(outcome):
        _gateway_session_broken = True
        _retest_session_with(canonical_req, gateway_services)
    return result


def _is_session_paused(outcome: _AcquireOutcome) -> bool:
    reasons = [f.reason for f in outcome.failures] + [outcome.unexpected_error or ""]
    return any(_SESSION_PAUSED_RE.search(reason) for reason in reasons)


def _retest_session_with(req: AcquireRequest, gateway_services: list[str]) -> None:
    """Make this song the one the next retest tries, and start the retests if none are running."""
    global _session_retest_request, _session_retest_task

    _session_retest_request = (req, gateway_services)
    if _session_retest_task is None or _session_retest_task.done():
        _session_retest_task = asyncio.create_task(_retest_gateway_session())


async def _retest_gateway_session() -> None:
    """
    Try a real acquire now and then until the gateway session works again. The file is thrown away.

    Anything but another session failure ends it, a hang or a crash included: the next song then finds
    out for itself, so a failing test can never keep the gateway switched off.
    """
    global _gateway_session_broken

    delay = _SESSION_RETEST_MIN_S
    while True:
        await asyncio.sleep(delay)
        if not _gateway_session_broken or _session_retest_request is None:
            return
        req, services = _session_retest_request
        try:
            with tempfile.TemporaryDirectory(prefix="session-retest-", ignore_cleanup_errors=True) as tmp:
                outcome = await asyncio.wait_for(
                    asyncio.to_thread(
                        _run_mornye,
                        req.model_copy(update={"timeout_s": _SESSION_RETEST_TIMEOUT_S}),
                        services,
                        os.path.join(tmp, req.filename_stem + ".flac"),
                    ),
                    timeout=_SESSION_RETEST_HANG_S,
                )
            still_broken = (
                not outcome.ok and _classify_acquire_failure(req.spotify_url, outcome)["status"] == "unavailable"
            )
        except Exception:
            logger.warning("gateway session retest failed", exc_info=True)
            still_broken = False
        if not still_broken:
            _gateway_session_broken = False
            logger.info("gateway session no longer reported broken; using its providers again")
            return
        delay = min(delay * 2, _SESSION_RETEST_MAX_S)


def _classify_acquire_failure(spotify_url: str, outcome: _AcquireOutcome) -> dict[str, str]:
    """
    Map a failed _AcquireOutcome to ``unavailable``, ``not_found`` or ``error``.

    ``unavailable`` wins over the other two: when a provider had no gateway session, that provider was
    never asked for the track, whatever another one said about it. Otherwise defaults to ``error``
    unless there is affirmative evidence that the track (or lossless tier) does not exist on every
    attempted provider and no provider suffered an upstream outage, auth, config, or transport failure.
    Never leaks raw exception text in the HTTP response and redacts URLs before logging.
    """
    safe_url = _redact_urls(spotify_url)

    if outcome.no_providers:
        logger.warning("acquire failed for %s: no lossless providers available", safe_url)
        return {"status": "error", "error": "no lossless providers available"}

    summary = "; ".join(f"{f.provider}: {_redact_urls(f.reason)}" for f in outcome.failures)

    session_failure = any(_SESSION_FAILURE_RE.search(f.reason) for f in outcome.failures) or bool(
        outcome.unexpected_error and _SESSION_FAILURE_RE.search(outcome.unexpected_error)
    )
    if session_failure:
        detail = summary or _redact_urls(outcome.unexpected_error or "")
        logger.warning("acquire failed for %s: %s (%s)", safe_url, _SESSION_ERROR, detail)
        return {"status": "unavailable", "error": _SESSION_ERROR}

    # Check any recorded provider failures BEFORE accepting a track_not_found_exception, so an
    # earlier provider outage (e.g. Qobuz 503) is never masked by a later TRACK_NOT_FOUND.
    has_non_not_found_recorded = any(
        f.provider in ("", "none") or f.retryable or not _is_confirmed_not_found(f.reason) for f in outcome.failures
    )
    if outcome.track_not_found_exception and not has_non_not_found_recorded:
        logger.info("track not found for %s", safe_url)
        return {"status": "not_found", "error": "no lossless source"}

    if outcome.unexpected_error is not None:
        redacted_err = _redact_urls(outcome.unexpected_error)
        logger.warning("acquire failed for %s: %s", safe_url, redacted_err)
        if _is_upstream_or_infra_error(outcome.unexpected_error) or any(
            f.retryable or _is_upstream_or_infra_error(f.reason) for f in outcome.failures
        ):
            return {"status": "error", "error": "upstream provider unavailable"}
        return {"status": "error", "error": "acquisition failed"}

    if not outcome.failures:
        logger.warning("acquire produced no file and no failure diagnostics for %s", safe_url)
        return {"status": "error", "error": "acquisition failed"}

    # If the per-provider failure recording hook could not be attached and multiple providers were
    # requested, report.failed only carries the last provider's error — refuse to declare not_found
    # because an earlier provider's outage may have been hidden.
    if not outcome.hook_attached and outcome.services_count > 1:
        logger.warning("acquire failed for %s with partial failure diagnostics (%s)", safe_url, summary)
        if any(f.retryable or _is_upstream_or_infra_error(f.reason) for f in outcome.failures):
            return {"status": "error", "error": "upstream provider unavailable"}
        return {"status": "error", "error": "acquisition failed"}

    if not has_non_not_found_recorded:
        logger.info("no lossless source for %s (%s)", safe_url, summary)
        return {"status": "not_found", "error": "no lossless source"}

    logger.warning("acquire failed for %s (%s)", safe_url, summary)
    if any(f.retryable or _is_upstream_or_infra_error(f.reason) for f in outcome.failures):
        return {"status": "error", "error": "upstream provider unavailable"}
    return {"status": "error", "error": "acquisition failed"}


def _is_wrong_track(cleaned: str) -> bool:
    """The provider delivered another song. The rest is names, which can read like an outage (Turnstile)."""
    return cleaned.lower().startswith("wrong track:")


def _is_upstream_or_infra_error(message: str) -> bool:
    cleaned = _TRACK_NOT_AVAILABLE_PREFIX_RE.sub("", (message or "").strip())
    if _is_wrong_track(cleaned):
        return False
    return bool(_URL_404_RE.search(cleaned) or _UPSTREAM_OR_INFRA_RE.search(cleaned))


def _is_confirmed_not_found(message: str) -> bool:
    """True only when the message positively indicates track/tier absence and NOT an upstream error."""
    cleaned = _TRACK_NOT_AVAILABLE_PREFIX_RE.sub("", (message or "").strip())
    if not cleaned:
        return False
    if _is_wrong_track(cleaned):
        return True
    if _URL_404_RE.search(cleaned) or _UPSTREAM_OR_INFRA_RE.search(cleaned):
        return False
    return bool(_CONFIRMED_NOT_FOUND_RE.search(cleaned))


def _run_mornye(req: AcquireRequest, services: list[str], output_path: str) -> _AcquireOutcome:
    _apply_registry_env()
    _install_module_hooks()
    token = _sent_isrc.set(_sent_isrc_for(req.spotify_url, req.isrc))
    try:
        return asyncio.run(_download_async(req, services, output_path))
    finally:
        _sent_isrc.reset(token)


async def _download_async(req: AcquireRequest, services: list[str], output_path: str) -> _AcquireOutcome:
    if shutil.which("node") is None:
        return _AcquireOutcome(no_providers=True, services_count=len(services))

    utilities_ok, installed_map = _installed_service_extensions()
    needs_sync = not utilities_ok or not all(svc in installed_map for svc in services)
    if needs_sync or (time.monotonic() - _ext_last_sync_at) >= _EXT_SYNC_TTL_S:
        _ensure_extensions_synced(force=False)
        utilities_ok, installed_map = _installed_service_extensions()

    if not utilities_ok or not any(svc in installed_map for svc in services):
        return _AcquireOutcome(no_providers=True, services_count=len(services))

    # Ensure the signed-session HTTP/1.1 patch is active before any extension runs.
    _hook_signed_session_http1()

    from mornye import AsyncMornye
    from mornye.application.provider_executor import ProviderResultError
    from mornye.core.config import DownloadRequest
    from mornye.core.errors import ErrorKind, MornyeError

    timeout_s = max(10, min(int(req.timeout_s or 120), 600))
    quality = (req.quality or "LOSSLESS").strip() or "LOSSLESS"
    recorded_failures: list[_ProviderFailure] = []
    hook_attached = False

    # Stage inside a per-request private directory under the already-validated output directory so
    # failed/concurrent acquires can never touch pre-existing files or collide on partial artifacts,
    # and promote to output_path atomically only after mornye reports a verified success.
    parent_dir = os.path.dirname(output_path)
    work_dir = tempfile.mkdtemp(prefix=f".{req.filename_stem}-", dir=parent_dir)
    staged_output_path = os.path.join(work_dir, req.filename_stem + ".flac")

    try:
        async with AsyncMornye(
            output_dir=work_dir,
            output_path=staged_output_path,  # exact single-file destination inside isolated work_dir
            services=services,
            quality=quality,
            allow_fallback=True,  # HI_RES -> LOSSLESS is fine; still lossless
            enrich_metadata=False,  # MusicHoarder owns metadata
            embed_lyrics=False,  # MusicHoarder owns lyrics
            save_canvas=False,
            save_animated_artwork=False,
            timeout_s=timeout_s,
            track_max_retries=1,
            tidal_custom_api=TIDAL_CUSTOM_API,
            qobuz_local_api_url=QOBUZ_LOCAL_API_URL,
            sync_extensions=False,  # synced above under _ext_sync_lock
        ) as client:
            _hook_signed_session_http1()

            # Capture every provider candidate's failure (DownloadService only keeps the final
            # candidate's error in report.failed, which would hide an earlier provider's 503 outage
            # behind a later provider's "track not found").
            executor = getattr(getattr(client, "_download_service", None), "_provider_executor", None)
            if executor is not None and hasattr(executor, "execute_with_retry"):
                orig_execute_with_retry = executor.execute_with_retry

                async def recording_execute_with_retry(provider: str, source: str, *args, **kwargs):
                    err = await orig_execute_with_retry(provider, source, *args, **kwargs)
                    if err is not None:
                        if isinstance(err, ProviderResultError):
                            res = err.result
                            recorded_failures.append(
                                _ProviderFailure(
                                    provider=_normalize_service_name(res.provider or provider),
                                    reason=str(res.error or "download failed"),
                                    retryable=False,
                                )
                            )
                        else:
                            is_retryable = bool(isinstance(err, MornyeError) and err.is_retryable()) or isinstance(
                                err, (asyncio.TimeoutError, TimeoutError, httpx.HTTPError)
                            )
                            recorded_failures.append(
                                _ProviderFailure(
                                    provider=_normalize_service_name(provider),
                                    reason=str(err) or type(err).__name__,
                                    retryable=is_retryable,
                                )
                            )
                    return err

                executor.execute_with_retry = recording_execute_with_retry
                hook_attached = True
            else:
                logger.warning("mornye internals changed; per-provider failure recording hook could not be attached")

            # Bound the entire acquisition (across retries and fallback providers) to timeout_s so
            # the sidecar returns before the C# client's timeout + 30s transport cutoff.
            report = await asyncio.wait_for(
                client.download_request(
                    DownloadRequest(
                        sources=[req.spotify_url],
                        config=client.application_config(),
                    )
                ),
                timeout=timeout_s,
            )

        # Require an explicit success in DownloadReport matching our staged FLAC before promoting.
        matching_success = await asyncio.to_thread(_promote_staged_output, report, staged_output_path, output_path)
        if matching_success is not None:
            winner = _normalize_service_name(getattr(matching_success, "provider", "") or services[0]) or services[0]
            return _AcquireOutcome(
                ok=True,
                provider=winner,
                hook_attached=hook_attached,
                services_count=len(services),
            )

        if not recorded_failures and getattr(report, "failed", None):
            for failure in report.failed:
                recorded_failures.append(
                    _ProviderFailure(
                        provider=_normalize_service_name(failure.provider or ""),
                        reason=str(failure.reason or "download_failed"),
                        retryable=bool(getattr(failure, "retryable", False)),
                    )
                )

        return _AcquireOutcome(
            ok=False,
            failures=recorded_failures,
            hook_attached=hook_attached,
            services_count=len(services),
        )
    except TimeoutError:
        return _AcquireOutcome(
            ok=False,
            failures=recorded_failures,
            unexpected_error="acquisition timed out",
            hook_attached=hook_attached,
            services_count=len(services),
        )
    except MornyeError as exc:
        if exc.kind == ErrorKind.TRACK_NOT_FOUND and not _is_upstream_or_infra_error(str(exc)):
            return _AcquireOutcome(
                ok=False,
                failures=recorded_failures,
                track_not_found_exception=True,
                hook_attached=hook_attached,
                services_count=len(services),
            )
        return _AcquireOutcome(
            ok=False,
            failures=recorded_failures,
            unexpected_error=str(exc),
            hook_attached=hook_attached,
            services_count=len(services),
        )
    except Exception as exc:
        return _AcquireOutcome(
            ok=False,
            failures=recorded_failures,
            unexpected_error=str(exc) or type(exc).__name__,
            hook_attached=hook_attached,
            services_count=len(services),
        )
    finally:
        shutil.rmtree(work_dir, ignore_errors=True)


def _is_nonempty_file(path: str) -> bool:
    return os.path.exists(path) and os.path.getsize(path) > 0


def _promote_staged_output(report: Any, staged_output_path: str, output_path: str) -> Any:
    expected_real = os.path.realpath(staged_output_path)
    matching_success = None
    for result in getattr(report, "succeeded", None) or []:
        res_path = getattr(result, "file_path", None)
        if res_path and os.path.realpath(str(res_path)) == expected_real:
            matching_success = result
            break

    if matching_success is not None and os.path.isfile(staged_output_path) and os.path.getsize(staged_output_path) > 0:
        os.replace(staged_output_path, output_path)
        return matching_success
    return None


def _sent_isrc_for(spotify_url: str, isrc: str | None) -> tuple[str, str] | None:
    """The (Spotify id, ISRC) pair to answer the module's ISRC lookup with, when both are valid."""
    match = _SPOTIFY_TRACK_RE.fullmatch(spotify_url)
    normalized = (isrc or "").strip().upper().replace("-", "")
    if match is None or not _ISRC_RE.fullmatch(normalized):
        return None
    return match.group(1), normalized


def _install_module_hooks() -> None:
    """
    Install runtime corrections to the pinned `mornye` module:

    - ISRC lookup answers with the ISRC MusicHoarder sent for that Spotify id. The module's own
      third-party ISRC lookup can come back empty and fall back to title search, which can pick the
      clean edition of an explicit track.
    """
    global _isrc_hook_installed
    with _module_hooks_lock:
        if _isrc_hook_installed:
            return
        _isrc_hook_installed = True
        _hook_isrc_lookup()


def _hook_isrc_lookup() -> None:
    try:
        from mornye.core.isrc_helper import IsrcHelper

        lookup = IsrcHelper.get_isrc_async
    except (ImportError, AttributeError):
        logger.warning("mornye changed; the ISRC the API sends is not used")
        return

    async def lookup_preferring_sent(self, track_id: str, *args, **kwargs) -> str:
        sent = _sent_isrc.get()
        if sent is not None and sent[0] == track_id:
            return sent[1]
        return await lookup(self, track_id, *args, **kwargs)

    helper_cls: Any = IsrcHelper
    helper_cls.get_isrc_async = lookup_preferring_sent


class _Http1HttpxProxy:
    """
    Module-scoped proxy for `httpx` that forces `http2=False` on `AsyncClient` while forwarding all
    other constructor kwargs (headers, timeout, limits, proxies, cookies) and attributes verbatim.
    """

    _spotiflac_http1_proxy = True

    def __getattr__(self, name: str) -> Any:
        return getattr(httpx, name)

    def AsyncClient(self, *args: Any, **kwargs: Any) -> httpx.AsyncClient:
        kwargs["http2"] = False
        return httpx.AsyncClient(*args, **kwargs)


_HTTP1_HTTPX_PROXY = _Http1HttpxProxy()


def _hook_signed_session_http1() -> bool:
    """
    Work around Cloudflare rejecting Python `h2` HTTP/2 fingerprints on the signed-session gateway
    with HTTP 403 ("Just a moment..."), which otherwise causes `/v2/bootstrap` to fail and trip a
    5-minute cooldown before Turnstile verification ever runs.

    Replaces the `httpx` module reference inside `signed_session_mobile` with `_HTTP1_HTTPX_PROXY`
    so every `httpx.AsyncClient(...)` call inside it uses `http2=False` without dropping any kwargs
    or mutating global `httpx`. Applied idempotently because `mornye` may reload `utilities`.
    """
    modules: list[Any] = []
    try:
        import mornye.core.signed_session_mobile as ssm_mod

        modules.append(ssm_mod)
    except Exception:
        logger.debug("could not import mornye.core.signed_session_mobile directly", exc_info=True)

    for name, mod in list(sys.modules.items()):
        if mod is not None and name.endswith("signed_session_mobile") and mod not in modules:
            modules.append(mod)

    patched_any = False
    for mod in modules:
        mod_httpx = getattr(mod, "httpx", None)
        if mod_httpx is None:
            continue
        if getattr(mod_httpx, "_spotiflac_http1_proxy", False):
            patched_any = True
            continue
        mod.httpx = _HTTP1_HTTPX_PROXY
        patched_any = True

    if not patched_any:
        logger.debug("signed_session_mobile not loaded yet; HTTP/1.1 workaround deferred")
    return patched_any
