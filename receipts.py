"""Durable intent reservations shared by stdio and HTTP, with no saved game text or images."""

import hashlib
import json
from contextlib import closing
from pathlib import Path
import sqlite3
from uuid import NAMESPACE_URL, UUID, uuid5

DB = Path(__file__).resolve().parent / ".runtime" / "actions.sqlite3"


def connect():
    conn = sqlite3.connect(DB, timeout=2, isolation_level=None)
    conn.execute("PRAGMA synchronous=FULL")
    conn.execute("CREATE TABLE IF NOT EXISTS actions (id TEXT PRIMARY KEY, digest TEXT NOT NULL, result TEXT)")
    return conn


def read(row, rid):
    if row is None:
        return {"request_id": rid, "status": "not_found"}
    data = json.loads(row[1]) if row[1] else {
        "status": "uncertain",
        "message": "已登记，仍在执行或回执中断。请观察现场，不要重发。",
    }
    return {**data, "request_id": rid, "replayed": True}


def lookup(request_id: UUID):
    rid = str(request_id)
    with closing(connect()) as db:
        return read(db.execute("SELECT digest,result FROM actions WHERE id=?", (rid,)).fetchone(), rid)


def run(request_id: UUID | None, request: dict, send):
    # The wire correlation ID is derived from this reservation, never part of its payload.
    request = {k: v for k, v in request.items() if k != "intent_id"}
    body = json.dumps(request, sort_keys=True, separators=(",", ":"), allow_nan=False)
    digest = hashlib.sha256(body.encode()).hexdigest()
    rid = str(request_id or uuid5(NAMESPACE_URL, "outer-wilds-mcp:" + digest))
    with closing(connect()) as db:
        # One autocommitted INSERT before the first byte is sent. A process crash,
        # client cancellation, or lost acknowledgement never releases the reservation.
        if db.execute("INSERT OR IGNORE INTO actions(id,digest) VALUES (?,?)", (rid, digest)).rowcount != 1:
            row = db.execute("SELECT digest,result FROM actions WHERE id=?", (rid,)).fetchone()
            if not row or row[0] != digest:
                return {"status": "request_id_conflict", "request_id": rid}
            return read(row, rid)
        try:
            result = send({**request, "intent_id": rid})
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
            db.execute("UPDATE actions SET result=? WHERE id=?", (json.dumps(summary), rid))
            return {**result, "request_id": rid, "replayed": False}
        except Exception:
            return {"request_id": rid, "status": "uncertain", "message": "请重新观察现场，不要重发。"}
