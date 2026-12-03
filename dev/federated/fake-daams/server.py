"""Stands in for DAAMS's permit read API (Lake Admin getPermitValidity) on the dev stack: GET /api/permits/<number>/ answers
from permits.json, in DAAMS's PermitValidity shape (number, state, valid, startDate, endDate). Numbers match ignoring case.

The orchestrator sends its key in X-API-Key; a wrong or missing key gets 401, an unknown permit 404. An endDate of
"TOMORROW" is answered as tomorrow's date (UTC), so a permit ends the day after it is tested.
"""
import datetime
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote

PERMITS = json.load(open(os.path.join(os.path.dirname(__file__), "permits.json")))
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

    def answer(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
