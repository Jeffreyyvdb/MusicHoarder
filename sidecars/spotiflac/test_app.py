"""Unit tests for the spotiflac sidecar HTTP wrapper and error/health classification."""

from __future__ import annotations

import asyncio
import os
import sys
import tempfile
import threading
import time
import types
import unittest
from collections.abc import Callable
from pathlib import Path
from typing import Any
from unittest import mock

import httpx

import app as sidecar


class SafeOutputPathTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self._orig_root = sidecar.STAGING_ROOT
        sidecar.STAGING_ROOT = os.path.realpath(self._tmp.name)

    def tearDown(self) -> None:
        sidecar.STAGING_ROOT = self._orig_root
        self._tmp.cleanup()

    def test_valid_path_in_staging_root_and_subdir(self) -> None:
        p1 = sidecar._safe_output_path(sidecar.STAGING_ROOT, "abc123_DEF-9")
        self.assertEqual(p1, os.path.join(sidecar.STAGING_ROOT, "abc123_DEF-9.flac"))

        sub = os.path.join(sidecar.STAGING_ROOT, "nested")
        os.makedirs(sub, exist_ok=True)
        p2 = sidecar._safe_output_path(sub, "track01")
        self.assertEqual(p2, os.path.join(sub, "track01.flac"))

    def test_rejects_traversal_and_unsafe_stems(self) -> None:
        self.assertIsNone(sidecar._safe_output_path("/etc", "track01"))
        self.assertIsNone(sidecar._safe_output_path(sidecar.STAGING_ROOT + "/..", "track01"))
        self.assertIsNone(sidecar._safe_output_path(sidecar.STAGING_ROOT, "../escape"))
        self.assertIsNone(sidecar._safe_output_path(sidecar.STAGING_ROOT, "a/b"))
        self.assertIsNone(sidecar._safe_output_path(sidecar.STAGING_ROOT, "has.dot"))
        self.assertIsNone(sidecar._safe_output_path(sidecar.STAGING_ROOT, ""))

    def test_rejects_symlink_escape(self) -> None:
        outside = tempfile.TemporaryDirectory()
        try:
            link_path = os.path.join(sidecar.STAGING_ROOT, "evil.flac")
            os.symlink(os.path.join(outside.name, "target.flac"), link_path)
            self.assertIsNone(sidecar._safe_output_path(sidecar.STAGING_ROOT, "evil"))
        finally:
            outside.cleanup()


class HelpersAndHooksTests(unittest.TestCase):
    def test_sent_isrc_for(self) -> None:
        url = "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv?si=abc"
        self.assertEqual(
            sidecar._sent_isrc_for(url, "gb-um7-10-29604"),
            ("4u7EnebtmKWzUH433cf5Qv", "GBUM71029604"),
        )
        self.assertIsNone(sidecar._sent_isrc_for(url, "invalid"))
        self.assertIsNone(sidecar._sent_isrc_for("https://example.com/track/123", "GBUM71029604"))

    def test_hook_signed_session_http1_patches_idempotently_and_preserves_kwargs(self) -> None:
        fake_mod: Any = types.ModuleType("mornye.extensions_plugins.test_signed_session_mobile")
        fake_mod.httpx = httpx

        def make_client():
            return fake_mod.httpx.AsyncClient(
                headers={"User-Agent": "Test/1.0"},
                timeout=15.0,
                http2=True,
                follow_redirects=True,
            )

        fake_mod.make_client = make_client

        with mock.patch.dict(sys.modules, {"mornye.extensions_plugins.test_signed_session_mobile": fake_mod}):
            self.assertTrue(sidecar._hook_signed_session_http1())
            self.assertIs(fake_mod.httpx, sidecar._HTTP1_HTTPX_PROXY)

            # Calling again is idempotent and does not mutate global httpx.
            self.assertTrue(sidecar._hook_signed_session_http1())
            self.assertIs(fake_mod.httpx, sidecar._HTTP1_HTTPX_PROXY)
            self.assertFalse(getattr(httpx, "_spotiflac_http1_proxy", False))

            client = fake_mod.make_client()
            try:
                self.assertIsInstance(client, httpx.AsyncClient)
                self.assertEqual(client.headers.get("user-agent"), "Test/1.0")
                self.assertEqual(client.timeout, httpx.Timeout(15.0))
                self.assertTrue(client.follow_redirects)
                self.assertFalse(getattr(client._transport._pool, "_http2", False))
                # Non-AsyncClient httpx attributes pass through unchanged.
                self.assertIs(fake_mod.httpx.Timeout, httpx.Timeout)
            finally:
                asyncio.run(client.aclose())

    def test_isrc_hook_returns_sent_isrc_for_matching_track(self) -> None:
        from mornye.core.isrc_helper import IsrcHelper

        sidecar._install_module_hooks()
        helper = IsrcHelper(http_client=None)
        token = sidecar._sent_isrc.set(("4u7EnebtmKWzUH433cf5Qv", "GBUM71029604"))
        try:
            got = asyncio.run(helper.get_isrc_async("4u7EnebtmKWzUH433cf5Qv"))
            self.assertEqual(got, "GBUM71029604")
        finally:
            sidecar._sent_isrc.reset(token)


class FailureClassificationTests(unittest.TestCase):
    def test_confirmed_not_found_on_all_providers(self) -> None:
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[
                sidecar._ProviderFailure("qobuz", "Track not available: No verified Qobuz track match found"),
                sidecar._ProviderFailure("tidal", "Track not available: No verified TIDAL track match found"),
            ],
            services_count=2,
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "not_found", "error": "no lossless source"})

    def test_confirmed_not_found_with_numeric_track_title(self) -> None:
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[
                sidecar._ProviderFailure(
                    "qobuz",
                    "Track not available: No verified Qobuz track match found for '500 Miles'",
                ),
            ],
            services_count=1,
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "not_found", "error": "no lossless source"})

    def test_track_not_found_exception_maps_to_not_found_when_no_outage_recorded(self) -> None:
        outcome = sidecar._AcquireOutcome(ok=False, track_not_found_exception=True)
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "not_found", "error": "no lossless source"})

    def test_track_not_found_exception_does_not_mask_prior_provider_outage(self) -> None:
        outcome = sidecar._AcquireOutcome(
            ok=False,
            track_not_found_exception=True,
            failures=[
                sidecar._ProviderFailure("qobuz", "Track not available: HTTP 503: Provider temporarily unavailable"),
            ],
            services_count=2,
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "error", "error": "upstream provider unavailable"})

    def test_upstream_outages_never_map_to_not_found(self) -> None:
        outage_messages = [
            "qobuz: [qobuz] AUTH_FAILED: Forbidden (403)",
            "tidal: [tidal] UNAVAILABLE: no Tidal APIs configured",
            "[tidal] TRACK_NOT_FOUND: Track not found for: https://relay.example/v2/track?token=secret",
            "Track not available: HTTP 503: Provider temporarily unavailable",
            "Track not available: HTTP 403 for https://www.qobuz.com/us-en/search/tracks/x",
            "No TIDAL mirror returned a usable download payload: HTTP 502",
            "Quality HI_RES failed without confirmation that the requested tier is unavailable | timeout",
            "Rate limited — retry after 30s",
        ]
        for msg in outage_messages:
            with self.subTest(msg=msg):
                outcome = sidecar._AcquireOutcome(
                    ok=False,
                    failures=[sidecar._ProviderFailure("tidal", msg)],
                )
                res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
                self.assertEqual(res["status"], "error", f"Misclassified as not_found: {msg}")
                self.assertEqual(res["error"], "upstream provider unavailable")
                # Must never leak raw error detail into HTTP response
                self.assertNotIn("503", res["error"])
                self.assertNotIn("403", res["error"])
                self.assertNotIn("secret", res["error"])

    def test_session_failures_map_to_unavailable(self) -> None:
        # The first five are verbatim shapes from a real outage: the gateway's bot check stopped
        # issuing tokens, so nothing was tried against any track.
        session_messages = [
            "All Qobuz download providers failed: zarz-v2@6: verification paused after a failed attempt — "
            "next try in 3 h 59 min",
            "No TIDAL download source returned a usable payload | LOSSLESS API attempt 1: verification paused "
            "after a failed attempt — next try in 5 min; LOSSLESS mirror attempt 1: No TIDAL mirror returned a "
            "usable download payload",
            "Turnstile token not obtained after 3 attempts",
            "Bridge timeout for session.signedFetch",
            "VERIFY_REQUIRED",
            "Client error '403 Forbidden' for url 'https://gateway.example/v2/bootstrap'",
            "Track not available: HTTP 403 Forbidden (Just a moment...)",
            "Signed session bootstrap failed: Cloudflare challenge",
        ]
        for msg in session_messages:
            for outcome in (
                sidecar._AcquireOutcome(failures=[sidecar._ProviderFailure("tidal", msg)]),
                sidecar._AcquireOutcome(unexpected_error=msg),
            ):
                with self.subTest(msg=msg, unexpected=outcome.unexpected_error is not None):
                    res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
                    self.assertEqual(res, {"status": "unavailable", "error": "provider session unavailable"})

    def test_one_provider_without_a_session_makes_the_whole_acquire_unavailable(self) -> None:
        # Whatever the other provider said, the one behind the broken session was never asked, so
        # neither not_found nor a counted error would be true.
        paused = sidecar._ProviderFailure("tidal", "verification paused after a failed attempt — next try in 5 min")
        for other in (
            "Track not available: No verified Qobuz track match found",
            "Wrong track: different recording: asked for ISRC AAAAA0000001, got AAAAA0000002",
            "zarz-v2@6: HTTP 503: Upstream request failed",
            "Track not available: HTTP 403 for https://www.qobuz.com/us-en/search/tracks/x",
        ):
            with self.subTest(other=other):
                outcome = sidecar._AcquireOutcome(
                    failures=[sidecar._ProviderFailure("qobuz", other), paused], services_count=2
                )
                res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
                self.assertEqual(res["status"], "unavailable")

    def test_track_and_artist_names_do_not_look_like_a_session_failure(self) -> None:
        for name in ("Turnstile - Holiday", "Just a Moment", "Captcha"):
            with self.subTest(name=name):
                outcome = sidecar._AcquireOutcome(
                    failures=[sidecar._ProviderFailure("tidal", f"Wrong track: got '{name}'")]
                )
                res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
                self.assertNotEqual(res["status"], "unavailable")

    def test_missing_search_query_maps_to_error_not_not_found(self) -> None:
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[sidecar._ProviderFailure("tidal", "Track not available: No TIDAL search query available")],
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "error", "error": "acquisition failed"})

    def test_mixed_outage_and_not_found_returns_error(self) -> None:
        # Qobuz had a 503 outage; Tidal genuinely didn't have the track.
        # Because Qobuz was down, we cannot claim "no lossless source".
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[
                sidecar._ProviderFailure("qobuz", "Track not available: HTTP 503: Provider temporarily unavailable"),
                sidecar._ProviderFailure("tidal", "Track not available: No verified TIDAL track match found"),
            ],
            services_count=2,
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "error", "error": "upstream provider unavailable"})

    def test_unattached_hook_with_multiple_services_never_returns_not_found(self) -> None:
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[
                sidecar._ProviderFailure("tidal", "Track not available: No verified TIDAL track match found"),
            ],
            hook_attached=False,
            services_count=2,
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "error", "error": "acquisition failed"})

    def test_failure_logging_redacts_urls_and_secrets(self) -> None:
        sentinel = "TOPSECRET_TOKEN_XYZ"
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[
                sidecar._ProviderFailure(
                    "tidal",
                    f"[tidal] TRACK_NOT_FOUND: Track not found for: https://mirror.internal/dl?sig={sentinel}",
                ),
            ],
        )
        with self.assertLogs(sidecar.logger, level="WARNING") as cm:
            res = sidecar._classify_acquire_failure(
                f"https://open.spotify.com/track/abc?si={sentinel}",
                outcome,
            )
        self.assertEqual(res, {"status": "error", "error": "upstream provider unavailable"})
        joined_logs = "\n".join(cm.output)
        self.assertNotIn(sentinel, joined_logs)
        self.assertIn("[url]", joined_logs)

    def test_empty_outcome_without_diagnostics_returns_error_not_not_found(self) -> None:
        outcome = sidecar._AcquireOutcome(ok=False, failures=[])
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res, {"status": "error", "error": "acquisition failed"})

    def test_internal_failure_returns_generic_acquisition_failed(self) -> None:
        for msg in (
            "download_failed",
            "Download returned no usable audio (segments unmergeable)",
            "Validation failed: truncated",
        ):
            with self.subTest(msg=msg):
                outcome = sidecar._AcquireOutcome(
                    ok=False,
                    failures=[sidecar._ProviderFailure("tidal", msg)],
                )
                res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
                self.assertEqual(res, {"status": "error", "error": "acquisition failed"})

    def test_provider_none_never_maps_to_not_found(self) -> None:
        outcome = sidecar._AcquireOutcome(
            ok=False,
            failures=[sidecar._ProviderFailure("none", "track not found")],
        )
        res = sidecar._classify_acquire_failure("https://open.spotify.com/track/abc", outcome)
        self.assertEqual(res["status"], "error")


class HealthEndpointTests(unittest.TestCase):
    def setUp(self) -> None:
        sidecar._probe_cache = None
        sidecar._ext_last_sync_at = time.monotonic()
        sidecar._ext_last_sync_ok = True
        self._orig_tidal = sidecar.TIDAL_CUSTOM_API
        self._orig_qobuz = sidecar.QOBUZ_LOCAL_API_URL
        sidecar.TIDAL_CUSTOM_API = None
        sidecar.QOBUZ_LOCAL_API_URL = None
        sidecar._gateway_session_broken = False

    def tearDown(self) -> None:
        sidecar._probe_cache = None
        sidecar._gateway_session_broken = False
        sidecar.TIDAL_CUSTOM_API = self._orig_tidal
        sidecar.QOBUZ_LOCAL_API_URL = self._orig_qobuz

    def _run_get(self, path: str):
        async def _call():
            transport = httpx.ASGITransport(app=sidecar.app)
            async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
                return await client.get(path)

        return asyncio.run(_call())

    def _run_health(self):
        return self._run_get("/health")

    def test_live_200_without_upstream_probe(self) -> None:
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(sidecar, "_health_snapshot", side_effect=AssertionError("must not probe upstreams")),
        ):
            resp = self._run_get("/live")

        self.assertEqual(resp.status_code, 200)
        self.assertEqual(resp.json(), {"status": "ok"})

    def test_live_503_when_node_missing(self) -> None:
        with mock.patch.object(sidecar.shutil, "which", return_value=None):
            resp = self._run_get("/live")

        self.assertEqual(resp.status_code, 503)
        self.assertEqual(resp.json(), {"status": "unhealthy", "error": "node runtime not available"})

    def test_health_200_when_at_least_one_provider_healthy(self) -> None:
        fake_rows = [
            {
                "name": "qobuz-web",
                "service": "qobuz",
                "ok": False,
                "checks": [{"ok": False, "detail": "HTTP 503"}],
            },
            {
                "name": "tidal-web",
                "service": "tidal",
                "ok": True,
                "checks": [{"ok": True, "detail": "HTTP 200"}],
            },
        ]
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"qobuz": "qobuz-web", "tidal": "tidal-web"}),
            ),
            mock.patch(
                "mornye.core.health_check.run_extension_health_check", new=mock.AsyncMock(return_value=fake_rows)
            ),
        ):
            resp = self._run_health()

        self.assertEqual(resp.status_code, 200)
        self.assertEqual(
            resp.json(),
            {
                "status": "ok",
                "providers": ["tidal"],
                "unhealthy_providers": {"qobuz": "HTTP 503"},
            },
        )

    def test_health_503_when_all_providers_down(self) -> None:
        fake_rows = [
            {
                "name": "qobuz-web",
                "service": "qobuz",
                "ok": False,
                "checks": [{"ok": False, "detail": "HTTP 503"}],
            },
            {
                "name": "tidal-web",
                "service": "tidal",
                "ok": False,
                "checks": [{"ok": False, "detail": "HTTP 503"}],
            },
        ]
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"qobuz": "qobuz-web", "tidal": "tidal-web"}),
            ),
            mock.patch(
                "mornye.core.health_check.run_extension_health_check", new=mock.AsyncMock(return_value=fake_rows)
            ),
        ):
            resp = self._run_health()

        self.assertEqual(resp.status_code, 503)
        body = resp.json()
        self.assertEqual(body["status"], "unhealthy")
        self.assertEqual(body["providers"], [])
        self.assertEqual(body["unhealthy_providers"], {"qobuz": "HTTP 503", "tidal": "HTTP 503"})

    def _acquire(self, outcome: Any) -> dict[str, Any]:
        with tempfile.TemporaryDirectory() as tmp:
            root = os.path.realpath(tmp)

            def fake_run(_req, _services, output_path):
                if outcome.ok:
                    Path(output_path).write_bytes(b"fLaC")
                return outcome

            async def _call():
                transport = httpx.ASGITransport(app=sidecar.app)
                async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
                    return await client.post(
                        "/acquire",
                        json={
                            "spotify_url": "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
                            "output_dir": root,
                            "filename_stem": "abc",
                        },
                    )

            with (
                mock.patch.object(sidecar, "STAGING_ROOT", root),
                mock.patch.object(sidecar, "_run_mornye", side_effect=fake_run),
            ):
                return asyncio.run(_call()).json()

    def _health_with_everything_reachable(self):
        rows: list[dict[str, Any]] = [
            {"name": f"{svc}-web", "service": svc, "ok": True, "checks": []} for svc in ("qobuz", "tidal")
        ]
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"qobuz": "qobuz-web", "tidal": "tidal-web"}),
            ),
            mock.patch("mornye.core.health_check.run_extension_health_check", new=mock.AsyncMock(return_value=rows)),
            mock.patch.object(sidecar, "_probe_custom_endpoint", new=mock.AsyncMock(return_value=(True, "HTTP 200"))),
        ):
            return self._run_health()

    _PAUSED = "verification paused after a failed attempt — next try in 5 min"

    def test_health_503_while_the_gateway_session_is_broken_and_200_after_it_recovers(self) -> None:
        # The gateway's status page stays green when it only refuses this server a session, and a
        # healthy probe is cached for minutes. Neither may hide the outage.
        self.assertEqual(self._health_with_everything_reachable().status_code, 200)

        res = self._acquire(sidecar._AcquireOutcome(failures=[sidecar._ProviderFailure("tidal", self._PAUSED)]))
        self.assertEqual(res["status"], "unavailable")

        broken = self._health_with_everything_reachable()
        self.assertEqual(broken.status_code, 503)
        self.assertEqual(
            broken.json(),
            {
                "status": "unhealthy",
                "providers": [],
                "error": "provider session unavailable",
                "unhealthy_providers": {"qobuz": "session unavailable", "tidal": "session unavailable"},
            },
        )
        with mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"):
            self.assertEqual(self._run_get("/live").status_code, 200)  # a restart would not help

        recovered = sidecar._AcquireOutcome(ok=True, provider="tidal")
        with (
            mock.patch.object(sidecar, "_run_mornye", return_value=recovered),
            mock.patch.object(sidecar, "_SESSION_RETEST_MIN_S", 0.0),
        ):
            asyncio.run(sidecar._retest_gateway_session())
        self.assertEqual(self._health_with_everything_reachable().status_code, 200)

    def test_a_custom_endpoint_stays_healthy_and_proves_nothing_about_the_session(self) -> None:
        sidecar.QOBUZ_LOCAL_API_URL = "http://qobuz.internal"
        self._acquire(sidecar._AcquireOutcome(failures=[sidecar._ProviderFailure("tidal", self._PAUSED)]))
        self._acquire(sidecar._AcquireOutcome(ok=True, provider="qobuz"))

        resp = self._health_with_everything_reachable()

        self.assertEqual(resp.status_code, 200)
        self.assertEqual(
            resp.json(),
            {"status": "ok", "providers": ["qobuz"], "unhealthy_providers": {"tidal": "session unavailable"}},
        )

    def test_health_503_when_utilities_missing(self) -> None:
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(sidecar, "_ensure_extensions_synced", return_value=False),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(False, {"tidal": "tidal-web"}),
            ),
        ):
            resp = self._run_health()

        self.assertEqual(resp.status_code, 503)
        body = resp.json()
        self.assertEqual(body["status"], "unhealthy")
        self.assertEqual(body["providers"], [])
        self.assertEqual(body["error"], "utilities extension not installed")

    def test_health_probes_custom_endpoint_directly_not_default_registry(self) -> None:
        sidecar.TIDAL_CUSTOM_API = "https://hifi.internal"
        fake_rows = [
            {"name": "qobuz-web", "service": "qobuz", "ok": False, "checks": [{"ok": False, "detail": "HTTP 503"}]},
            # Even if default tidal-web were returned green, custom endpoint failure must win.
            {"name": "tidal-web", "service": "tidal", "ok": True, "checks": [{"ok": True, "detail": "HTTP 200"}]},
        ]
        health_check_mock = mock.AsyncMock(return_value=fake_rows)
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"qobuz": "qobuz-web", "tidal": "tidal-web"}),
            ),
            mock.patch("mornye.core.health_check.run_extension_health_check", new=health_check_mock),
            mock.patch.object(
                sidecar, "_probe_custom_endpoint", new=mock.AsyncMock(return_value=(False, "unexpected content"))
            ),
        ):
            resp = self._run_health()

        # Default check should only have been asked about qobuz-web, not tidal-web.
        health_check_mock.assert_awaited_once_with(names=["qobuz-web"])
        self.assertEqual(resp.status_code, 503)
        self.assertEqual(resp.json()["unhealthy_providers"]["tidal"], "unexpected content")

    def test_probe_custom_endpoint_rejects_html_landing_pages(self) -> None:
        html_resp = httpx.Response(200, headers={"content-type": "text/html; charset=utf-8"}, text="<html>ok</html>")
        json_resp = httpx.Response(200, headers={"content-type": "application/json"}, text="{}")

        with mock.patch.object(httpx.AsyncClient, "get", new=mock.AsyncMock(return_value=html_resp)):
            ok, detail = asyncio.run(sidecar._probe_custom_endpoint("https://hifi.internal", 3.0))
        self.assertFalse(ok)
        self.assertEqual(detail, "unexpected content")

        with mock.patch.object(httpx.AsyncClient, "get", new=mock.AsyncMock(return_value=json_resp)):
            ok, detail = asyncio.run(sidecar._probe_custom_endpoint("https://hifi.internal", 3.0))
        self.assertTrue(ok)
        self.assertEqual(detail, "HTTP 200")

    def test_health_cache_ttl_differs_for_empty_vs_healthy(self) -> None:
        now = time.monotonic()
        sidecar._probe_cache = sidecar._HealthSnapshot(probed_at=now - 60.0, providers=["tidal"])
        self.assertIsNotNone(sidecar._cached_health())

        sidecar._probe_cache = sidecar._HealthSnapshot(probed_at=now - 60.0, providers=[])
        self.assertIsNone(sidecar._cached_health())


class AcquireEndpointTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self._orig_root = sidecar.STAGING_ROOT
        sidecar.STAGING_ROOT = os.path.realpath(self._tmp.name)

    def tearDown(self) -> None:
        sidecar.STAGING_ROOT = self._orig_root
        self._tmp.cleanup()

    def _post_acquire(self, payload: dict):
        async def _call():
            transport = httpx.ASGITransport(app=sidecar.app)
            async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
                return await client.post("/acquire", json=payload)

        return asyncio.run(_call())

    def test_acquire_success_reports_actual_winning_provider(self) -> None:
        def fake_run(req, services, output_path):
            with open(output_path, "wb") as f:
                f.write(b"fLaC" + b"\x00" * 64)
            return sidecar._AcquireOutcome(ok=True, provider="tidal")

        with mock.patch.object(sidecar, "_run_mornye", side_effect=fake_run):
            resp = self._post_acquire(
                {
                    "spotify_url": "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
                    "services": ["qobuz", "tidal"],
                    "output_dir": sidecar.STAGING_ROOT,
                    "filename_stem": "track123",
                }
            )

        self.assertEqual(resp.status_code, 200)
        self.assertEqual(
            resp.json(),
            {
                "status": "ok",
                "file": os.path.join(sidecar.STAGING_ROOT, "track123.flac"),
                "provider": "tidal",
            },
        )

    def test_acquire_rejects_unsafe_output_path(self) -> None:
        resp = self._post_acquire(
            {
                "spotify_url": "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
                "output_dir": "/tmp",
                "filename_stem": "track789",
            }
        )
        self.assertEqual(resp.status_code, 200)
        self.assertEqual(resp.json(), {"status": "error", "error": "invalid output path"})

    def test_acquire_rejects_invalid_spotify_urls_without_creating_dirs_or_calling_mornye(self) -> None:
        invalid_urls = [
            "http://127.0.0.1:9/marker",
            "https://example.com/track/4u7EnebtmKWzUH433cf5Qv",
            "http://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            "https://open.spotify.com/album/4u7EnebtmKWzUH433cf5Qv",
            "https://open.spotify.com/playlist/4u7EnebtmKWzUH433cf5Qv",
            "https://open.spotify.com/track/tooshort",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv/extra",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv\n",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv ",
            " https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv?si=abc ",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv?si=a\nb",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv?si=a\rb",
            "",
        ]

        for idx, bad_url in enumerate(invalid_urls):
            probe_subdir = os.path.join(sidecar.STAGING_ROOT, f"probe-{idx}")
            with (
                mock.patch.object(sidecar, "_run_mornye") as run_mock,
                self.assertLogs(sidecar.logger, level="WARNING") as logs,
            ):
                resp = self._post_acquire(
                    {
                        "spotify_url": bad_url,
                        "output_dir": probe_subdir,
                        "filename_stem": "test-marker",
                    }
                )
            with self.subTest(bad_url=bad_url):
                self.assertEqual(resp.status_code, 200)
                self.assertEqual(resp.json(), {"status": "error", "error": "invalid spotify url"})
                self.assertFalse(os.path.exists(probe_subdir))
                run_mock.assert_not_called()
                if bad_url.startswith(("http://", "https://")):
                    self.assertNotIn("127.0.0.1", "\n".join(logs.output))
                    self.assertNotIn("example.com", "\n".join(logs.output))

    def test_acquire_strips_query_and_fragment_from_valid_spotify_url(self) -> None:
        seen_urls: list[str] = []

        def fake_run(req, services, output_path):
            seen_urls.append(req.spotify_url)
            with open(output_path, "wb") as f:
                f.write(b"fLaC" + b"\x00" * 64)
            return sidecar._AcquireOutcome(ok=True, provider="qobuz")

        for raw_url in (
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv?si=deadbeef1234",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv?si=deadbeef1234#section",
            "https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv#section",
        ):
            with mock.patch.object(sidecar, "_run_mornye", side_effect=fake_run):
                resp = self._post_acquire(
                    {
                        "spotify_url": raw_url,
                        "services": ["qobuz"],
                        "output_dir": sidecar.STAGING_ROOT,
                        "filename_stem": "track456",
                    }
                )
            with self.subTest(raw_url=raw_url):
                self.assertEqual(resp.status_code, 200)
                self.assertEqual(
                    resp.json(),
                    {
                        "status": "ok",
                        "file": os.path.join(sidecar.STAGING_ROOT, "track456.flac"),
                        "provider": "qobuz",
                    },
                )

        self.assertEqual(
            seen_urls,
            ["https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv"] * 4,
        )


class BrokenSessionTests(unittest.IsolatedAsyncioTestCase):
    """While mornye pauses the gateway session, songs skip its providers and a background retest ends it."""

    PAUSED = "verification paused after a failed attempt — next try in 5 min"

    def setUp(self) -> None:
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        for name, value in {
            "STAGING_ROOT": os.path.realpath(tmp.name),
            "TIDAL_CUSTOM_API": None,
            "QOBUZ_LOCAL_API_URL": None,
            "_gateway_session_broken": False,
            "_session_retest_task": None,
            "_session_retest_request": None,
            "_SESSION_RETEST_MIN_S": 3600.0,
            "_run_mornye": self._run_mornye,
        }.items():
            patcher = mock.patch.object(sidecar, name, value)
            patcher.start()
            self.addCleanup(patcher.stop)
        self.calls: list[tuple[str, list[str], str]] = []
        self.answer: Any = lambda _services: self._failed(self.PAUSED)

    @staticmethod
    def _failed(reason: str, provider: str = "tidal") -> sidecar._AcquireOutcome:
        return sidecar._AcquireOutcome(failures=[sidecar._ProviderFailure(provider, reason)])

    def _run_mornye(self, req, services, output_path):
        self.calls.append((req.filename_stem, services, output_path))
        outcome = self.answer(services)
        if outcome.ok:
            Path(output_path).write_bytes(b"fLaC")
        return outcome

    async def _acquire(self, stem: str = "song") -> str:
        req = sidecar.AcquireRequest(
            spotify_url="https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            services=["qobuz", "tidal"],
            output_dir=sidecar.STAGING_ROOT,
            filename_stem=stem,
        )
        return (await sidecar.acquire(req))["status"]

    @staticmethod
    async def _until(condition: Callable[[], bool]) -> None:
        async with asyncio.timeout(5):
            while not condition():  # noqa: ASYNC110 - the state under test has no event to wait on
                await asyncio.sleep(0.005)

    async def _until_session_is_back(self) -> None:
        await self._until(lambda: not sidecar._gateway_session_broken)

    async def test_songs_after_a_paused_session_are_answered_without_an_attempt(self) -> None:
        self.assertEqual(await self._acquire("first"), "unavailable")
        self.assertEqual(await asyncio.gather(*(self._acquire(f"song{i}") for i in range(5))), ["unavailable"] * 5)
        self.assertEqual([stem for stem, _, _ in self.calls], ["first"])

    async def test_one_song_that_fails_does_not_skip_the_next(self) -> None:
        for reason in (
            "Track not available: No verified TIDAL track match found",
            "Track not available: HTTP 503",
            "Bridge timeout for session.signedFetch",
            "Wrong track: got 'Turnstile - Holiday'",
        ):
            with self.subTest(reason=reason):
                self.answer = lambda _services, reason=reason: self._failed(reason)
                self.assertNotEqual(await self._acquire(), "ok")
                self.answer = lambda _services: sidecar._AcquireOutcome(ok=True, provider="tidal")
                self.assertEqual(await self._acquire(), "ok")

    async def test_a_custom_endpoint_is_still_asked_and_its_miss_is_not_final(self) -> None:
        sidecar.QOBUZ_LOCAL_API_URL = "http://qobuz.internal"
        await self._acquire()

        self.answer = lambda _services: sidecar._AcquireOutcome(ok=True, provider="qobuz")
        self.assertEqual(await self._acquire(), "ok")
        self.assertEqual(self.calls[-1][1], ["qobuz"])
        self.assertTrue(sidecar._gateway_session_broken)

        self.answer = lambda _services: self._failed("No verified Qobuz track match found", "qobuz")
        self.assertEqual(await self._acquire(), "unavailable")  # tidal was never asked

    async def test_the_retest_brings_the_providers_back_and_leaves_no_file(self) -> None:
        sidecar._SESSION_RETEST_MIN_S = 0.05
        await self._acquire("first")
        await self._acquire("latest")
        self.answer = lambda _services: sidecar._AcquireOutcome(ok=True, provider="tidal")
        await self._until_session_is_back()

        stem, services, path = self.calls[-1]
        self.assertEqual((stem, services), ("latest", ["qobuz", "tidal"]))
        self.assertFalse(path.startswith(sidecar.STAGING_ROOT))
        self.assertFalse(await asyncio.to_thread(Path(path).parent.exists))
        self.assertEqual(await self._acquire(), "ok")

    async def test_retests_repeat_while_the_session_stays_broken(self) -> None:
        sidecar._SESSION_RETEST_MIN_S = 0.01
        await self._acquire()
        await self._until(lambda: len(self.calls) >= 4)
        self.assertTrue(sidecar._gateway_session_broken)
        # A miss is an answer from behind the gateway, so the session works.
        self.answer = lambda _services: self._failed("No verified TIDAL track match found")
        await self._until_session_is_back()

    async def test_songs_are_not_held_up_by_a_hanging_retest_and_it_cannot_block_recovery(self) -> None:
        release = threading.Event()
        self.addCleanup(release.set)

        def hang_when_retested(_services):
            if len(self.calls) > 1:
                release.wait(10)
            return self._failed(self.PAUSED)

        self.answer = hang_when_retested
        with (
            mock.patch.object(sidecar, "_SESSION_RETEST_MIN_S", 0.0),
            mock.patch.object(sidecar, "_SESSION_RETEST_HANG_S", 0.5),
        ):
            await self._acquire()
            await self._until(lambda: len(self.calls) == 2)
            self.assertEqual(await self._acquire(), "unavailable")
            self.assertEqual(len(self.calls), 2)
            await self._until_session_is_back()
        release.set()


class DownloadAsyncTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self._orig_root = sidecar.STAGING_ROOT
        sidecar.STAGING_ROOT = os.path.realpath(self._tmp.name)
        sidecar._ext_last_sync_at = time.monotonic()
        sidecar._ext_last_sync_ok = True

    def tearDown(self) -> None:
        sidecar.STAGING_ROOT = self._orig_root
        self._tmp.cleanup()

    def _make_fake_client(self, download_behavior):
        class _FakeExecutor:
            async def execute_with_retry(self, provider: str, source: str, *args, **kwargs):
                return None

        class _FakeClient:
            def __init__(self, **kwargs) -> None:
                self.kwargs = kwargs
                self._download_service = types.SimpleNamespace(_provider_executor=_FakeExecutor())

            async def __aenter__(self):
                return self

            async def __aexit__(self, exc_type, exc, tb):
                return False

            def application_config(self):
                return types.SimpleNamespace()

            async def download_request(self, request):
                return await download_behavior(self, request)

        return _FakeClient

    def test_failed_report_never_returns_ok_even_when_file_exists_and_preserves_existing_file(self) -> None:
        output_path = os.path.join(self._tmp.name, "sharedstem.flac")
        with open(output_path, "wb") as f:
            f.write(b"EXISTING_FILE_BYTES")

        async def fake_download(client, request):
            # Simulate Mornye writing a corrupt partial file into its staged output_path AND reporting failure.
            await asyncio.to_thread(Path(client.kwargs["output_path"]).write_bytes, b"CORRUPT_PARTIAL")
            return types.SimpleNamespace(
                succeeded=[],
                failed=[
                    types.SimpleNamespace(provider="tidal", reason="Validation failed: truncated", retryable=False)
                ],
            )

        req = sidecar.AcquireRequest(
            spotify_url="https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            services=["tidal"],
            output_dir=self._tmp.name,
            filename_stem="sharedstem",
        )
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"tidal": "tidal-web"}),
            ),
            mock.patch.object(sidecar, "_hook_signed_session_http1", return_value=True),
            mock.patch("mornye.AsyncMornye", new=self._make_fake_client(fake_download)),
        ):
            outcome = asyncio.run(sidecar._download_async(req, ["tidal"], output_path))

        self.assertFalse(outcome.ok)
        self.assertEqual(len(outcome.failures), 1)
        # Pre-existing file at the same stem must remain completely intact.
        with open(output_path, "rb") as rf:
            self.assertEqual(rf.read(), b"EXISTING_FILE_BYTES")
        # Isolated temp directory must have been cleaned up.
        self.assertEqual(os.listdir(self._tmp.name), ["sharedstem.flac"])

    def test_succeeded_report_promotes_staged_file_atomically_and_cleans_workdir(self) -> None:
        output_path = os.path.join(self._tmp.name, "goodtrack.flac")

        async def fake_download(client, request):
            staged = client.kwargs["output_path"]
            await asyncio.to_thread(Path(staged).write_bytes, b"fLaC" + b"\x01" * 128)
            # Also leave a stray temp segment inside work_dir to verify cleanup.
            await asyncio.to_thread(Path(os.path.join(client.kwargs["output_dir"], "segment.m4a")).write_bytes, b"temp")
            return types.SimpleNamespace(
                succeeded=[types.SimpleNamespace(provider="ext:tidal-web", file_path=staged)],
                failed=[],
            )

        req = sidecar.AcquireRequest(
            spotify_url="https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            services=["qobuz", "tidal"],
            output_dir=self._tmp.name,
            filename_stem="goodtrack",
        )
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"qobuz": "qobuz-web", "tidal": "tidal-web"}),
            ),
            mock.patch.object(sidecar, "_hook_signed_session_http1", return_value=True),
            mock.patch("mornye.AsyncMornye", new=self._make_fake_client(fake_download)),
        ):
            outcome = asyncio.run(sidecar._download_async(req, ["qobuz", "tidal"], output_path))

        self.assertTrue(outcome.ok)
        self.assertEqual(outcome.provider, "tidal")
        self.assertTrue(os.path.isfile(output_path))
        self.assertEqual(os.listdir(self._tmp.name), ["goodtrack.flac"])

    def test_url_404_track_not_found_error_is_classified_as_upstream_error(self) -> None:
        from mornye.core.errors import TrackNotFoundError

        output_path = os.path.join(self._tmp.name, "relay404.flac")

        async def fake_download(client, request):
            raise TrackNotFoundError("tidal", "https://dead-relay.example/v2/track")

        req = sidecar.AcquireRequest(
            spotify_url="https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            services=["tidal"],
            output_dir=self._tmp.name,
            filename_stem="relay404",
        )
        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"tidal": "tidal-web"}),
            ),
            mock.patch.object(sidecar, "_hook_signed_session_http1", return_value=True),
            mock.patch("mornye.AsyncMornye", new=self._make_fake_client(fake_download)),
        ):
            outcome = asyncio.run(sidecar._download_async(req, ["tidal"], output_path))

        self.assertFalse(outcome.ok)
        self.assertFalse(outcome.track_not_found_exception)
        res = sidecar._classify_acquire_failure(req.spotify_url, outcome)
        self.assertEqual(res, {"status": "error", "error": "upstream provider unavailable"})

    def test_overall_timeout_bounds_download_and_cleans_workdir(self) -> None:
        output_path = os.path.join(self._tmp.name, "slowtrack.flac")

        async def slow_download(client, request):
            await asyncio.sleep(5.0)
            return types.SimpleNamespace(succeeded=[], failed=[])

        req = sidecar.AcquireRequest(
            spotify_url="https://open.spotify.com/track/4u7EnebtmKWzUH433cf5Qv",
            services=["qobuz", "tidal"],
            output_dir=self._tmp.name,
            filename_stem="slowtrack",
            timeout_s=10,
        )
        orig_wait_for = asyncio.wait_for

        async def fast_wait_for(coro, **_kwargs):
            return await orig_wait_for(coro, timeout=0.05)

        with (
            mock.patch.object(sidecar.shutil, "which", return_value="/usr/bin/node"),
            mock.patch.object(
                sidecar,
                "_installed_service_extensions",
                return_value=(True, {"qobuz": "qobuz-web", "tidal": "tidal-web"}),
            ),
            mock.patch.object(sidecar, "_hook_signed_session_http1", return_value=True),
            mock.patch("mornye.AsyncMornye", new=self._make_fake_client(slow_download)),
            mock.patch.object(sidecar.asyncio, "wait_for", side_effect=fast_wait_for),
        ):
            outcome = asyncio.run(sidecar._download_async(req, ["qobuz", "tidal"], output_path))

        self.assertFalse(outcome.ok)
        self.assertEqual(outcome.unexpected_error, "acquisition timed out")
        res = sidecar._classify_acquire_failure(req.spotify_url, outcome)
        self.assertEqual(res, {"status": "error", "error": "upstream provider unavailable"})
        self.assertEqual(os.listdir(self._tmp.name), [])


if __name__ == "__main__":
    unittest.main()
