"""Process-level integration tests. Requires a Release build and Python 3.11+."""
from contextlib import ExitStack, contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import threading
import time
import unittest
from urllib.error import HTTPError
from urllib.request import ProxyHandler, build_opener


def get(url):
    try:
        response = build_opener(ProxyHandler({})).open(url, timeout=12)
    except HTTPError as error:
        response = error
    with response:
        body = response.read()
        if response.headers.get_content_type() == "application/json":
            body = json.loads(body)
        return response.status, body


@contextmanager
def serve(role, **overrides):
    env = {**os.environ, "ROLE": role, "LAB_DELAY_MS": "0",
           "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information", **overrides}
    with tempfile.TemporaryDirectory() as directory:
        log = Path(directory) / "out.log"
        with log.open("w") as output:
            proc = subprocess.Popen(
                ["dotnet", "bin/Release/net10.0/Benefits.dll", "--urls", "http://127.0.0.1:0"],
                stdout=output, stderr=subprocess.STDOUT, env=env)
            try:
                until = time.monotonic() + 35
                while proc.poll() is None and time.monotonic() < until:
                    match = re.search(r"Now listening on: (http://127[.]0[.]0[.]1:\d+)",
                                      log.read_text(errors="replace"))
                    if match:
                        base = match.group(1)
                        if get(base + "/health") != (200, {"role": role}):
                            raise RuntimeError("Unexpected service identity")
                        yield base
                        return
                    time.sleep(.04)
                raise RuntimeError(f"{role} failed to start. {log.read_text(errors='replace')[-1800:]}")
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=4)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()


@contextmanager
def fixture(respond):
    """Supply a deliberately faulty dependency over HTTP on an ephemeral port."""
    class Stub(BaseHTTPRequestHandler):
        def do_GET(self):
            code, data = respond(self.path)
            try:
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(json.dumps(data).encode())
            except (ConnectionResetError, BrokenPipeError):
                pass  # The deadline test cancels the request before the fixture responds.

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Stub) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            thread.join()


def bff(catalogue, enrollment, budget=3500):
    return serve("bff", CATALOGUE_URL=catalogue, ENROLLMENT_URL=enrollment, BUDGET_MS=str(budget))


def overview(base, group="grove"):
    return get(f"{base}/v1/groups/{group}/overview")


class BenefitsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.catalogue = cls.enterClassContext(serve("catalogue"))
        cls.enrollment = cls.enterClassContext(serve("enrollment"))
        cls.base = cls.enterClassContext(bff(cls.catalogue, cls.enrollment))

    def test_join_uses_plan_code_and_integer_money(self):
        status, data = overview(self.base)
        self.assertEqual(200, status)
        self.assertEqual(("complete", "ok"), (data["coverage"], data["enrollment"]))
        self.assertEqual([("core", 86), ("plus", 14)], [(r["plan"], r["seats"]) for r in data["rows"]])
        self.assertEqual(100, data["totalSeats"])
        self.assertEqual(2_460_000, data["totalHalalas"])

    def test_known_zero_survives_serialization(self):
        status, data = overview(self.base, "aster")
        self.assertEqual((200, "complete", 0, 0),
                         (status, data["coverage"], data["totalSeats"], data["totalHalalas"]))

    def assert_partial(self, response, reason):
        status, data = response
        self.assertEqual((200, "partial", reason), (status, data["coverage"], data["enrollment"]))
        self.assertIsNone(data["totalSeats"])
        self.assertIsNone(data["totalHalalas"])
        self.assertEqual([22_500, 37_500], [row["monthlyHalalas"] for row in data["rows"]])
        for row in data["rows"]:
            self.assertIsNone(row["seats"])
            self.assertIsNone(row["totalHalalas"])

    def test_never_join_across_revisions(self):
        self.assert_partial(overview(self.base, "mesa"), "revision_conflict")

    def test_missing_and_invalid_group(self):
        self.assertEqual(404, overview(self.base, "missing")[0])
        self.assertEqual(400, overview(self.base, "a-b")[0])

    def test_backends_only_serve_their_own_data(self):
        self.assertEqual(404, get(self.catalogue + "/v1/groups/grove/seats")[0])
        self.assertEqual(404, get(self.enrollment + "/v1/groups/grove/rates")[0])
        self.assertEqual(404, get(self.base + "/v1/groups/grove/seats")[0])
        self.assertIn(b"Monthly overview", get(self.base + "/")[1])
        self.assertIn(b"/v1/groups/", get(self.base + "/screen.js")[1])
        self.assertEqual(200, get(self.base + "/styles.css")[0])

    def test_slow_real_enrollment_is_optional(self):
        with serve("enrollment", LAB_DELAY_MS="6000") as slow, bff(self.catalogue, slow, 1500) as base:
            self.assert_partial(overview(base), "timeout")

    def test_catalogue_timeout_blocks_the_estimate(self):
        release = threading.Event()

        def delayed(_):
            release.wait(timeout=8)
            return 200, {}

        with fixture(delayed) as slow, bff(slow, self.enrollment, 1200) as base:
            try:
                self.assertEqual((504, {"dependency": "catalogue", "reason": "timeout"}),
                                 overview(base))
            finally:
                release.set()

    def test_missing_enrollment_is_not_a_missing_group(self):
        with fixture(lambda _: (404, {})) as missing, bff(self.catalogue, missing) as base:
            self.assert_partial(overview(base), "not_found")

    def test_required_and_optional_outages_differ(self):
        with fixture(lambda _: (503, {})) as failed:
            with bff(self.catalogue, failed) as base:
                self.assert_partial(overview(base), "unavailable")
            with bff(failed, self.enrollment) as base:
                self.assertEqual((502, {"dependency": "catalogue", "reason": "unavailable"}),
                                 overview(base))

    def test_reject_inconsistent_and_incomplete_seat_data(self):
        good = {"groupId": "grove", "rateRevision": 4, "counts": [
            {"code": "plus", "seats": 14}, {"code": "core", "seats": 86}]}
        core = good["counts"][1]
        bad = [
            {**good, "groupId": "aster"}, {**good, "counts": [core, core]},
            {**good, "counts": [core]}, {**good, "counts": [core, {"code": "plus"}]},
            {**good, "counts": [core, {"code": "plus", "seats": -1}]},
            {**good, "counts": [core, {"code": "wrong", "seats": 3}]},
        ]
        with fixture(lambda _: (200, snapshot)) as dependency, bff(self.catalogue, dependency) as base:
            for snapshot in bad:
                with self.subTest(snapshot=snapshot):
                    self.assert_partial(overview(base), "invalid_contract")

    def test_required_data_must_belong_to_requested_group(self):
        status, data = get(self.catalogue + "/v1/groups/aster/rates")
        with fixture(lambda _: (status, data)) as wrong, bff(wrong, self.enrollment) as base:
            self.assertEqual((502, {"dependency": "catalogue", "reason": "invalid_contract"}),
                             overview(base))

    def test_parallel_fanout_without_stopwatch_thresholds(self):
        # Each handler waits for the other to arrive. Sequential fetches would deadlock.
        barrier = threading.Barrier(2, timeout=3)

        def reply(path):
            try:
                barrier.wait()
            except threading.BrokenBarrierError:
                return 503, {}
            service = self.catalogue if path.endswith("/rates") else self.enrollment
            return get(service + path)

        with fixture(reply) as proxy, bff(proxy, proxy, 5000) as base:
            self.assertEqual("complete", overview(base)[1]["coverage"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
