"""Durable intent reservations shared by stdio and HTTP, with no saved game text or images."""

import hashlib
import json
from contextlib import closing
from pathlib import Path
import sqlite3
from uuid import NAMESPACE_URL, UUID, uuid4, uuid5

DB = Path(__file__).resolve().parent / ".runtime" / "actions.sqlite3"
# Only failures known to precede execution. Never infer safety from a lost reply.
NOT_SENT = {"offline", "not_installed", "invalid_key", "wrong_endpoint", "version_mismatch",
            "game_unresponsive", "profile_changed", "profile_unavailable", "not_found", "frame_unavailable"}


def connect():
    conn = sqlite3.connect(DB, timeout=2, isolation_level=None)
    conn.execute("PRAGMA synchronous=FULL")
    conn.execute("CREATE TABLE IF NOT EXISTS actions (id TEXT PRIMARY KEY, digest TEXT NOT NULL, result TEXT)")
    conn.execute("""CREATE TABLE IF NOT EXISTS scoped_actions (
        scope TEXT NOT NULL, id TEXT NOT NULL, digest TEXT NOT NULL, edit TEXT, result TEXT,
        PRIMARY KEY(scope,id))""")
    conn.execute("CREATE INDEX IF NOT EXISTS by_edit ON scoped_actions(scope,edit) WHERE edit IS NOT NULL")
    return conn


def read(row, rid):
    if row is None:
        return {"request_id": rid, "status": "not_found"}
    data = json.loads(row[1]) if row[1] else {
        "status": "uncertain",
        "message": "已登记，仍在执行或回执中断。请观察现场，不要重发。",
    }
    return {**data, "request_id": rid, "replayed": True}


def lookup(request_id: UUID, *, scope: str):
    rid = str(request_id)
    with closing(connect()) as db:
        return read(db.execute("SELECT digest,result FROM scoped_actions WHERE scope=? AND id=?",
                               (scope, rid)).fetchone(), rid)


def reserve(db, scope, request_id, digest, edit):
    # Serialize selection of the latest edit and insertion across HTTP and stdio.
    # Commit before I/O so a crash still leaves the intent reserved.
    with db:
        db.execute("BEGIN IMMEDIATE")
        rid = str(request_id or uuid5(NAMESPACE_URL, "outer-wilds-mcp:" + digest))
        if edit and not request_id:
            # A -> B -> A is a new edit. A -> A is a retry. Extracting a movie
            # frame always uses the stable reservation to avoid duplicate photos.
            last = db.execute("""SELECT id,digest FROM scoped_actions WHERE scope=? AND edit=?
                                 ORDER BY rowid DESC LIMIT 1""", (scope, edit)).fetchone()
            rid = last[0] if last and last[1] == digest else str(uuid4())
        row = db.execute("SELECT digest,result FROM scoped_actions WHERE scope=? AND id=?", (scope, rid)).fetchone()
        if row:
            if row[0] != digest:
                return {"status": "request_id_conflict", "request_id": rid}
            prior = read(row, rid)
            if prior["status"] not in NOT_SENT:
                return prior
            db.execute("UPDATE scoped_actions SET result=NULL WHERE scope=? AND id=?", (scope, rid))
        else:
            # Old reservations cannot be attributed. Keep them as a duplicate
            # barrier without returning any historical fields to a new profile.
            legacy = db.execute("SELECT result FROM actions WHERE id=?", (rid,)).fetchone()
            if legacy and (not legacy[0] or json.loads(legacy[0])["status"] not in NOT_SENT):
                return {"status": "legacy_request", "request_id": rid, "dispatched": False}
            db.execute("INSERT INTO scoped_actions(scope,id,digest,edit) VALUES (?,?,?,?)",
                       (scope, rid, digest, edit))
        return rid


def run(request_id: UUID | None, request: dict, send, *, scope: str):
    # The wire correlation ID is derived from this reservation, never part of its payload.
    request = {k: v for k, v in request.items() if k not in {"intent_id", "receipt_scope"}}
    body = json.dumps(request, sort_keys=True, separators=(",", ":"), allow_nan=False)
    digest = hashlib.sha256(body.encode()).hexdigest()
    edit = request["memory_id"] if request["op"] == "save" and request.get("frame_ms") is None else None
    with closing(connect()) as db:
        rid = reserve(db, scope, request_id, digest, edit)
        if isinstance(rid, dict):
            return rid
        try:
            result = send({**request, "intent_id": rid, "receipt_scope": scope})
            if result["status"] in NOT_SENT:
                result = {**result, "dispatched": False}
            summary = {k: v for k, v in result.items() if k in {
                "status", "action", "option", "elapsed_ms", "in_conversation", "outcome", "held",
                "displacement_m", "aim_error_deg", "cockpit_ready_ms", "bridge_version", "token_reason", "transition", "stopped_on",
                "audio_status", "audio_ms", "page_count", "photos_taken", "recording_id", "memory_id", "media_ids", "turned_right_deg", "turned_up_deg"
            }}
            if isinstance(result.get("turn"), dict):
                summary["turn"] = {k: v for k, v in result["turn"].items() if k in
                                   ("requested_right_deg", "requested_up_deg", "actual_right_deg", "actual_up_deg", "error_deg", "pitch_limited")}
            if result.get("steps"):
                summary["steps"] = [{k: step[k] for k in ("action", "status", "elapsed_ms", "displacement_m")
                                     if k in step} for step in result["steps"][:8]]
            after = result.get("after") or {}
            if after:
                summary["observed"] = {k: after[k] for k in ("status", "mode", "held", "waking") if k in after}
            db.execute("UPDATE scoped_actions SET result=? WHERE scope=? AND id=?", (json.dumps(summary), scope, rid))
            return {**result, "request_id": rid, "replayed": False}
        except Exception:
            return {"request_id": rid, "status": "uncertain", "message": "请重新观察现场，不要重发。"}
