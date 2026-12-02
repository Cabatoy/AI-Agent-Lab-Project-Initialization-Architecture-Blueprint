"""Provider-independent client for the shared coordination protocol."""

import json
import secrets
import ssl
import urllib.error
import urllib.parse
import urllib.request


class CoordinationError(Exception):
    def __init__(self, status, message, body=None):
        super().__init__(message)
        self.status = status
        self.body = body


class CoordinationAdapter:
    def __init__(self, base_url, ca_file, cert_file, key_file):
        parsed = urllib.parse.urlsplit(base_url)
        if (parsed.scheme != "https" or not parsed.hostname or parsed.username
                or parsed.password or parsed.path not in ("", "/")
                or parsed.query or parsed.fragment):
            raise ValueError("base_url must be an HTTPS origin")
        self.base_url = base_url.rstrip("/")
        self.context = ssl.create_default_context(cafile=ca_file)
        self.context.load_cert_chain(cert_file, key_file)
        self.opener = urllib.request.build_opener(
            urllib.request.HTTPSHandler(context=self.context), _NoRedirect()
        )

    @staticmethod
    def new_lease():
        return secrets.token_urlsafe(32)

    def request(self, method, issue_number, operation="", payload=None):
        if not isinstance(issue_number, int) or isinstance(issue_number, bool) or issue_number < 1:
            raise ValueError("issue_number must be a positive integer")
        if operation not in ("", "claim", "heartbeat", "handover", "recover"):
            raise ValueError("unsupported operation")
        path = f"/v1/tasks/{issue_number}" + (f"/{operation}" if operation else "")
        data = None if payload is None else json.dumps(payload).encode()
        request = urllib.request.Request(
            self.base_url + path, data=data, method=method,
            headers={"Content-Type": "application/json"},
        )
        try:
            with self.opener.open(request, timeout=10) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            raw = error.read().decode("utf-8", "replace")
            error.close()
            body = None
            try:
                parsed = json.loads(raw)
            except ValueError:
                parsed = None
            if isinstance(parsed, dict):
                body = parsed
            raise CoordinationError(error.code, "coordination request rejected", body) from error


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise CoordinationError(code, "coordination redirects are not allowed")
