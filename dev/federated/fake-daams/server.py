"""Stands in for DAAMS's permit read API (Lake Admin getPermitValidity) on the dev stack: GET /api/permits/<number>/ answers
from permits.json, in DAAMS's PermitValidity shape (number, state, valid, startDate, endDate, and for a federated study's
permit the hospitals it covers with their datasets). Numbers match ignoring case.

The orchestrator sends its key in X-API-Key; a wrong or missing key gets 401, an unknown permit 404. An endDate of
"TOMORROW" is answered as tomorrow's date (UTC), so a permit ends the day after it is tested.
"""
import datetime
import json
import os
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote

PERMITS = json.load(open(os.path.join(os.path.dirname(__file__), "permits.json")))
LOCK = threading.Lock()
API_KEY = os.environ["DAAMS_API_KEY"]


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.headers.get("X-API-Key") != API_KEY:
            return self.answer(401, {"error": "invalid key"})
        prefix = "/api/permits/"
        if not self.path.startswith(prefix) or not self.path.endswith("/"):
            return self.answer(404, {"error": "not found"})
        number = unquote(self.path[len(prefix):-1]).upper()
        permit = next((p for n, p in PERMITS.items() if n.upper() == number), None)
        if permit is None:
            return self.answer(404, {"error": "unknown permit"})
        if permit.get("endDate") == "TOMORROW":
            tomorrow = datetime.datetime.now(datetime.timezone.utc).date() + datetime.timedelta(days=1)
            permit = dict(permit, endDate=tomorrow.isoformat())
        return self.answer(200, permit)

    # Dev only, for the integration tests that make a dataset with a fresh name: POST /api/permits/<number>/hospitals with
    # {"taxNumber": ..., "dataset": ...} adds that dataset to that hospital of the permit (in memory, until a restart).
    def do_POST(self):
        if self.headers.get("X-API-Key") != API_KEY:
            return self.answer(401, {"error": "invalid key"})
        prefix, suffix = "/api/permits/", "/hospitals"
        if not self.path.startswith(prefix) or not self.path.endswith(suffix):
            return self.answer(404, {"error": "not found"})
        number = unquote(self.path[len(prefix):-len(suffix)]).upper()
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length") or 0)) or b"{}")
        with LOCK:
            permit = next((p for n, p in PERMITS.items() if n.upper() == number), None)
            if permit is None or "hospitals" not in permit:
                return self.answer(404, {"error": "unknown federated permit"})
            hospital = next((h for h in permit["hospitals"] if h["taxNumber"] == body["taxNumber"]), None)
            if hospital is None:
                hospital = {"taxNumber": body["taxNumber"], "datasets": []}
                permit["hospitals"].append(hospital)
            if body["dataset"] not in hospital["datasets"]:
                hospital["datasets"].append(body["dataset"])
        return self.answer(200, permit)

    def answer(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
