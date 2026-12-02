"""Mutually authenticated HTTPS coordination service; no agent execution."""

import hashlib
import hmac
import json
import os
import re
import ssl
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import psycopg
from psycopg.types.json import Jsonb


MAX_BODY = 16384
TOKEN = re.compile(r"^[A-Za-z0-9_-]{43,128}$")
IDENTIFIER = re.compile(r"^[A-Za-z0-9._:-]{1,128}$")
PATH = re.compile(
    r"^/v1/tasks/([1-9][0-9]{0,17})(?:/(claim|heartbeat|handover|recover))?$"
)
HEAD = re.compile(r"^[0-9a-f]{7,64}$")
EVIDENCE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:/-]{7,255}$")
EVIDENCE_FORBIDDEN = ("secret", "password", "token", "bearer", "credential", "apikey", "api_key")


class Rejected(Exception):
    def __init__(self, status, message):
        self.status, self.message = status, message


def digest(value):
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True)


def lease_hash(value):
    if not isinstance(value, str) or not TOKEN.fullmatch(value):
        raise Rejected(400, "invalid lease")
    return digest(value)


def validate_evidence(value):
    if not isinstance(value, str) or not EVIDENCE.fullmatch(value):
        raise Rejected(400, "invalid evidence reference")
    lowered = value.lower().replace("-", "").replace("_", "")
    if any(word in lowered for word in EVIDENCE_FORBIDDEN):
        raise Rejected(400, "invalid evidence reference")


def contains_lease_material(value, lease, lease_digest):
    text = value if isinstance(value, str) else canonical(value)
    return lease in text or lease_digest in text


def parse_principals(principals):
    if not isinstance(principals, dict) or not principals:
        raise ValueError("at least one principal is required")
    agent_ids = set()
    for fingerprint, principal in principals.items():
        if not re.fullmatch(r"[0-9a-f]{64}", fingerprint) or not isinstance(principal, dict):
            raise ValueError("invalid principal configuration")
        keys = set(principal)
        if not {"agentId", "issues"} <= keys <= {"agentId", "issues", "recoverBlocked"}:
            raise ValueError("invalid principal configuration")
        if "recoverBlocked" in principal and type(principal["recoverBlocked"]) is not bool:
            raise ValueError("invalid principal configuration")
        agent = principal.get("agentId")
        issues = principal.get("issues")
        if (not isinstance(agent, str) or not IDENTIFIER.fullmatch(agent) or agent in agent_ids
                or not isinstance(issues, list) or not issues
                or any(type(issue) is not int or not 1 <= issue <= 999999999999999999 for issue in issues)):
            raise ValueError("invalid principal configuration")
        agent_ids.add(agent)
    return principals


def validate_database_dsn(dsn):
    connection_options = psycopg.conninfo.conninfo_to_dict(dsn)
    host = connection_options.get("host", "")
    if (connection_options.get("sslmode") != "verify-full" or not connection_options.get("sslrootcert")
            or not host or "/" in host or "," in host):
        raise ValueError("PostgreSQL requires one TCP host, sslmode=verify-full and sslrootcert")


def validate_handover(value, agent):
    if not isinstance(value, dict) or set(value) != {
        "sourceAgentId", "targetRequirements", "incompleteWork", "blockers", "lastVerifiedHead"
    } or value["sourceAgentId"] != agent or not isinstance(value["lastVerifiedHead"], str) \
            or not HEAD.fullmatch(value["lastVerifiedHead"]):
        raise Rejected(400, "invalid handover")
    for name in ("targetRequirements", "incompleteWork", "blockers"):
        items = value[name]
        if not isinstance(items, list) or len(items) > 32 or any(
            not isinstance(item, str) or not 1 <= len(item) <= 512 for item in items
        ):
            raise Rejected(400, "invalid handover")


def recover_blocked(cursor, agent, issue, data, token_hash, row):
    seconds = data["leaseSeconds"]
    if type(seconds) is not int or not 1 <= seconds <= 3600:
        raise Rejected(400, "leaseSeconds must be between 1 and 3600")
    recovery_id = data["recoveryId"]
    if not isinstance(recovery_id, str) or not IDENTIFIER.fullmatch(recovery_id):
        raise Rejected(400, "invalid recoveryId")
    evidence = data["evidenceReference"]
    validate_evidence(evidence)
    if contains_lease_material(evidence, data["leaseId"], token_hash):
        raise Rejected(400, "invalid evidence reference")
    cursor.execute("SELECT pg_advisory_xact_lock(hashtextextended(%s, 0))", (recovery_id,))
    cursor.execute(
        "SELECT agent_id, issue_number, lease_hash, evidence_reference "
        "FROM coordination_recoveries WHERE recovery_id = %s",
        (recovery_id,),
    )
    existing = cursor.fetchone()
    if existing is not None:
        if (existing[0] != agent or existing[1] != issue
                or not hmac.compare_digest(existing[2], token_hash) or existing[3] != evidence):
            raise Rejected(409, "recoveryId already used")
        if (row is None or row[3] != "claimed" or not row[5] or row[0] != agent
                or not hmac.compare_digest(row[1], token_hash)):
            raise Rejected(409, "recovery is no longer active")
        return {"issueNumber": issue, "agentId": agent, "state": "claimed",
                "leaseExpiresAt": row[2].isoformat(), "recoveryId": recovery_id}
    if row is not None and row[3] == "completed":
        raise Rejected(409, "task is terminal")
    if row is None or row[3] != "blocked":
        raise Rejected(409, "task is not blocked")
    cursor.execute(
        "INSERT INTO coordination_lease_tokens VALUES (%s, %s, %s) ON CONFLICT DO NOTHING",
        (token_hash, issue, agent),
    )
    if cursor.rowcount != 1:
        raise Rejected(409, "lease cannot be reused")
    cursor.execute(
        "UPDATE coordination_tasks SET agent_id = %s, lease_hash = %s, "
        "expires_at = clock_timestamp() + make_interval(secs => %s), state = 'claimed' "
        "WHERE issue_number = %s AND state = 'blocked' RETURNING expires_at",
        (agent, token_hash, seconds, issue),
    )
    updated = cursor.fetchone()
    if updated is None:
        raise Rejected(409, "task is not blocked")
    cursor.execute(
        "INSERT INTO coordination_recoveries "
        "(recovery_id, issue_number, agent_id, lease_hash, evidence_reference) "
        "VALUES (%s, %s, %s, %s, %s)",
        (recovery_id, issue, agent, token_hash, evidence),
    )
    return {"issueNumber": issue, "agentId": agent, "state": "claimed",
            "leaseExpiresAt": updated[0].isoformat(), "recoveryId": recovery_id}


def perform(connection, agent, issue, operation, data, *, authorized_recovery=False):
    if operation == "recover" and authorized_recovery is not True:
        raise Rejected(403, "recovery not authorized")
    with connection.transaction():
        with connection.cursor() as cursor:
            low = issue & 0xFFFFFFFF
            cursor.execute("SELECT pg_advisory_xact_lock(%s::integer, %s::integer)",
                           (issue >> 32, low if low < 0x80000000 else low - 0x100000000))
            cursor.execute(
                "SELECT agent_id, lease_hash, expires_at, state, handover, "
                "expires_at > clock_timestamp() FROM coordination_tasks WHERE issue_number = %s",
                (issue,),
            )
            row = cursor.fetchone()
            if operation == "read":
                if row is None:
                    raise Rejected(404, "task not found")
                return {"issueNumber": issue, "agentId": row[0], "leaseExpiresAt": row[2].isoformat(),
                        "state": row[3], "active": row[3] == "claimed" and bool(row[5]), "handover": row[4]}

            if not isinstance(data, dict):
                raise Rejected(400, "JSON object required")
            expected = {
                "claim": {"leaseId", "leaseSeconds"},
                "heartbeat": {"leaseId", "leaseSeconds"},
                "handover": {"leaseId", "eventId", "state", "handover"},
                "recover": {"leaseId", "leaseSeconds", "recoveryId", "evidenceReference"},
            }[operation]
            if set(data) != expected:
                raise Rejected(400, "invalid request fields")
            token_hash = lease_hash(data["leaseId"])
            if operation == "recover":
                return recover_blocked(cursor, agent, issue, data, token_hash, row)
            if operation in ("claim", "heartbeat"):
                seconds = data["leaseSeconds"]
                if type(seconds) is not int or not 1 <= seconds <= 3600:
                    raise Rejected(400, "leaseSeconds must be between 1 and 3600")
            else:
                event_id = data["eventId"]
                if not isinstance(event_id, str) or not IDENTIFIER.fullmatch(event_id):
                    raise Rejected(400, "invalid eventId")
                if data["state"] not in ("released", "blocked", "completed"):
                    raise Rejected(400, "invalid state")
                validate_handover(data["handover"], agent)
                if contains_lease_material(data["handover"], data["leaseId"], token_hash):
                    raise Rejected(400, "invalid handover")
                request_hash = digest(canonical({"issue": issue, "agent": agent, "body": data}))
                cursor.execute("SELECT pg_advisory_xact_lock(hashtextextended(%s, 0))", (event_id,))
                cursor.execute("SELECT agent_id, request_hash, response FROM coordination_events WHERE event_id = %s",
                               (event_id,))
                event = cursor.fetchone()
                if event is not None:
                    if event[0] != agent or not hmac.compare_digest(event[1], request_hash):
                        raise Rejected(409, "eventId already used")
                    return event[2]

            if operation == "claim":
                renewal = bool(row and row[3] == "claimed" and row[5])
                if row and row[3] in ("blocked", "completed"):
                    raise Rejected(409, "task is terminal")
                if row and row[3] == "claimed" and row[5]:
                    if row[0] != agent or not hmac.compare_digest(row[1], token_hash):
                        raise Rejected(409, "task already claimed")
                else:
                    cursor.execute(
                        "INSERT INTO coordination_lease_tokens VALUES (%s, %s, %s) ON CONFLICT DO NOTHING",
                        (token_hash, issue, agent),
                    )
                    if cursor.rowcount != 1:
                        raise Rejected(409, "lease cannot be reused")
                    cursor.execute(
                        "INSERT INTO coordination_tasks (issue_number, agent_id, lease_hash, expires_at, state) "
                        "VALUES (%s, %s, %s, clock_timestamp(), 'claimed') "
                        "ON CONFLICT (issue_number) DO UPDATE SET agent_id = EXCLUDED.agent_id, "
                        "lease_hash = EXCLUDED.lease_hash, state = 'claimed'",
                        (issue, agent, token_hash),
                    )
            elif not row or row[3] != "claimed" or not row[5] or row[0] != agent \
                    or not hmac.compare_digest(row[1], token_hash):
                raise Rejected(409, "active lease required")

            if operation in ("claim", "heartbeat"):
                cursor.execute(
                    "UPDATE coordination_tasks SET expires_at = clock_timestamp() + make_interval(secs => %s) "
                    "WHERE issue_number = %s AND state = 'claimed' AND agent_id = %s AND lease_hash = %s "
                    "AND (%s OR expires_at > clock_timestamp()) RETURNING expires_at",
                    (seconds, issue, agent, token_hash, operation == "claim" and not renewal),
                )
                updated = cursor.fetchone()
                if updated is None:
                    raise Rejected(409, "active lease required")
                return {"issueNumber": issue, "agentId": agent, "leaseExpiresAt": updated[0].isoformat(),
                        "state": "claimed"}
            cursor.execute(
                "UPDATE coordination_tasks SET state = %s, handover = %s WHERE issue_number = %s "
                "AND state = 'claimed' AND agent_id = %s AND lease_hash = %s "
                "AND expires_at > clock_timestamp()",
                (data["state"], Jsonb(data["handover"]), issue, agent, token_hash),
            )
            if cursor.rowcount != 1:
                raise Rejected(409, "active lease required")
            result = {"issueNumber": issue, "state": data["state"], "eventId": event_id}
            cursor.execute("INSERT INTO coordination_events VALUES (%s, %s, %s, %s)",
                           (event_id, agent, request_hash, Jsonb(result)))
            return result


class Handler(BaseHTTPRequestHandler):
    server_version = "HIC-Coordination"
    sys_version = ""

    def log_message(self, format, *args):
        pass

    def do_GET(self):
        self.handle_request("GET")

    def do_POST(self):
        self.handle_request("POST")

    def handle_request(self, method):
        try:
            self.connection.settimeout(10)
            match = PATH.fullmatch(self.path)
            if not match:
                raise Rejected(404, "not found")
            certificate = self.connection.getpeercert(binary_form=True)
            principal = self.server.principals.get(hashlib.sha256(certificate).hexdigest())
            if principal is None:
                raise Rejected(403, "unknown principal")
            issue, operation = int(match[1]), match[2]
            if issue not in principal["issues"]:
                raise Rejected(403, "task not authorized")
            if method == "GET" and operation is None:
                operation, data = "read", None
            elif method == "POST" and operation:
                if self.headers.get("Transfer-Encoding") is not None:
                    raise Rejected(400, "transfer encoding is not supported")
                lengths = self.headers.get_all("Content-Length", [])
                if len(lengths) != 1 or not lengths[0].isdigit() or not 0 < int(lengths[0]) <= MAX_BODY:
                    raise Rejected(400, "invalid content length")
                if self.headers.get_content_type() != "application/json":
                    raise Rejected(415, "JSON required")
                try:
                    data = json.loads(self.rfile.read(int(lengths[0])))
                except (ValueError, UnicodeDecodeError):
                    raise Rejected(400, "invalid JSON")
            else:
                raise Rejected(405, "method not allowed")
            authorized_recovery = operation == "recover" and principal.get("recoverBlocked") is True
            if operation == "recover" and not authorized_recovery:
                raise Rejected(403, "recovery not authorized")
            with psycopg.connect(self.server.dsn, connect_timeout=5) as connection:
                result = perform(
                    connection, principal["agentId"], issue, operation, data,
                    authorized_recovery=authorized_recovery,
                )
            self.respond(200, result)
        except Rejected as error:
            self.respond(error.status, {"error": error.message})
        except psycopg.Error:
            self.respond(503, {"error": "coordination store unavailable"})
        except Exception:
            self.respond(500, {"error": "coordination request failed"})

    def respond(self, status, result):
        body = json.dumps(result, separators=(",", ":")).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)


class CoordinationServer(ThreadingHTTPServer):
    def __init__(self, address, context):
        super().__init__(address, Handler)
        self.context = context

    def get_request(self):
        connection, address = super().get_request()
        return self.context.wrap_socket(connection, server_side=True, do_handshake_on_connect=False), address

    def process_request_thread(self, request, client_address):
        try:
            request.settimeout(10)
            request.do_handshake()
        except (ssl.SSLError, OSError):
            self.shutdown_request(request)
            return
        super().process_request_thread(request, client_address)

    def handle_error(self, request, client_address):
        sys.stderr.write("coordination request failed\n")


def main():
    with open(os.environ["HIC_COORDINATION_PRINCIPALS"], encoding="utf-8") as file:
        principals = parse_principals(json.load(file))
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(os.environ["HIC_COORDINATION_CERT"], os.environ["HIC_COORDINATION_KEY"])
    context.load_verify_locations(cafile=os.environ["HIC_COORDINATION_CLIENT_CA"])
    context.verify_mode = ssl.CERT_REQUIRED
    dsn = os.environ["HIC_COORDINATION_DATABASE"]
    validate_database_dsn(dsn)
    server = CoordinationServer((os.environ.get("HIC_COORDINATION_HOST", "127.0.0.1"),
                                 int(os.environ.get("HIC_COORDINATION_PORT", "8443"))), context)
    server.principals = principals
    server.dsn = dsn
    server.serve_forever()


if __name__ == "__main__":
    main()
