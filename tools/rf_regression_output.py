"""Stable field and artifact signatures for same-backend RF output."""

from contextlib import closing
import hashlib
import json
import sqlite3

from rf_regression_manifest import DIAGNOSTICS, file_stamp, fingerprint, read_json
import sqlite_compatibility


PLANES = (".tbc", "_chroma.tbc")


def json_digest(value):
    data = json.dumps(value, ensure_ascii=False, allow_nan=False, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(data.encode("utf-8")).hexdigest()


def field_signature(field, ordinal):
    if (not isinstance(field, dict) or type(field.get("seqNo")) is not int or field["seqNo"] < 1
            or type(field.get("isFirstField")) is not bool
            or type(field.get("fileLoc")) not in (int, float)
            or not 0 <= field["fileLoc"] <= (1 << 63) - 1):
        raise ValueError(f"Invalid field identity at output ordinal {ordinal}")
    identity = {"output_ordinal": ordinal, "seqNo": field["seqNo"],
                "fileLoc": field["fileLoc"], "isFirstField": field["isFirstField"]}
    for key in ("diskLoc", "isDuplicateField", "fieldPhaseID"):
        if key in field:
            identity[key] = field[key]
    identity["metadata_sha256"] = json_digest(field)
    return identity


def metadata_signature(path, contract):
    info = read_json(path)
    if not isinstance(info, dict) or not isinstance(info.get("videoParameters"), dict):
        raise ValueError("Output JSON lacks video parameters")
    video = info["videoParameters"]
    entries = info.get("fields")
    field_count = video.get("numberOfSequentialFields")
    if (not isinstance(entries, list) or len(entries) != contract.fields
            or type(field_count) is not int or field_count != contract.fields):
        found = len(entries) if isinstance(entries, list) else None
        raise ValueError(f"Output JSON has {found} fields and declares {field_count}, expected {contract.fields}")
    width, height = video.get("fieldWidth"), video.get("fieldHeight")
    if type(width) is not int or type(height) is not int or min(width, height) <= 0:
        raise ValueError("Invalid output field dimensions")
    fields = [field_signature(field, index) for index, field in enumerate(entries)]
    if contract.sequence == "strict":
        if any(field["seqNo"] != index + 1 for index, field in enumerate(fields)):
            raise ValueError("Output field sequence is out of order")
        if any(left["fileLoc"] >= right["fileLoc"] for left, right in zip(fields, fields[1:])):
            raise ValueError("Output RF positions must increase")
    return ({"normalized_sha256": json_digest(info), "bytes": path.stat().st_size},
            fields, {"width": width, "height": height})


def plane_signature(path, field_bytes, count):
    before = file_stamp(path)
    expected = field_bytes * count
    if before[2] != expected:
        raise ValueError(f"{path.name} contains {before[2]} bytes; expected {expected} from field geometry")
    whole = hashlib.sha256()
    per_field = []
    with path.open("rb") as stream:
        for _ in range(count):
            field = hashlib.sha256()
            remaining = field_bytes
            while remaining:
                block = stream.read(min(remaining, 1024 * 1024))
                if not block:
                    raise ValueError(f"Unexpected end of plane: {path}")
                remaining -= len(block)
                field.update(block)
                whole.update(block)
            per_field.append(field.hexdigest())
    if before != file_stamp(path):
        raise ValueError(f"Plane changed while hashing: {path}")
    return {"bytes": expected, "sha256": whole.hexdigest(), "fields": per_field}


def database_signature(path, fields):
    before = file_stamp(path)
    hashes = sqlite_compatibility.snapshot(path)
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as connection:
        rows = connection.execute(
            "SELECT field_id, file_loc, disk_loc, is_first_field FROM field_record ORDER BY capture_id, field_id"
        ).fetchall()
    if before != file_stamp(path):
        raise ValueError(f"SQLite output changed while checking: {path}")
    for index, (row, field) in enumerate(zip(rows, fields), start=0):
        field_id, file_loc, disk_loc, is_first = row
        if (field_id != index or file_loc != field["fileLoc"] or is_first != int(field["isFirstField"])
                or ("diskLoc" in field and disk_loc != field["diskLoc"])):
            raise ValueError(f"SQLite field row does not match TBC metadata at output ordinal {index}")
    if len(rows) != len(fields):
        raise ValueError(f"SQLite has {len(rows)} field rows; expected {len(fields)}")
    return {"bytes": before[2], "schema_sha256": hashes["schema_sha256"], "sql_dump_sha256": hashes["sql_dump_sha256"],
            "ordered_fields_sha256": json_digest(rows), "fields": len(rows)}


def signed_outputs(prefix, contract):
    artifacts = {}
    for path in prefix.parent.glob(prefix.name + "*"):
        suffix = path.name.removeprefix(prefix.name)
        if suffix in DIAGNOSTICS:
            continue
        if suffix not in contract.required and suffix not in contract.optional:
            raise ValueError(f"Undeclared capture output: {path.name}")
        if not file_stamp(path)[2] and suffix not in contract.allow_empty:
            raise ValueError(f"Empty capture output: {path.name}")
        artifacts[suffix] = path
    absent = contract.required - artifacts.keys()
    if absent:
        raise ValueError(f"Missing required capture output: {sorted(absent)}")

    metadata, fields, geometry = metadata_signature(artifacts[".tbc.json"], contract)
    signatures = {".tbc.json": metadata}
    for suffix, path in sorted(artifacts.items()):
        if suffix in PLANES:
            signatures[suffix] = plane_signature(path, 2 * geometry["width"] * geometry["height"], len(fields))
        elif suffix == ".tbc.db":
            signatures[suffix] = database_signature(path, fields)
        elif suffix != ".tbc.json":
            identity = fingerprint(path)
            signatures[suffix] = {"bytes": identity.stamp[2], "sha256": identity.sha256}
    return {"geometry": geometry, "fields": fields, "artifacts": signatures}


def require_equal_output(reference, candidate):
    if reference["geometry"] != candidate["geometry"]:
        raise ValueError("Output field geometry differs")
    for index, (first, second) in enumerate(zip(reference["fields"], candidate["fields"])):
        if first != second:
            raise ValueError(f"Output field identity or metadata differs at ordinal {index}")
    left, right = reference["artifacts"], candidate["artifacts"]
    if left.keys() != right.keys():
        raise ValueError(f"Optional output presence differs: {sorted(left.keys() ^ right.keys())}")
    for suffix in left:
        if suffix == ".tbc.json":
            if left[suffix]["normalized_sha256"] != right[suffix]["normalized_sha256"]:
                raise ValueError("Output TBC metadata differs")
        elif suffix == ".tbc.db":
            for key in ("schema_sha256", "sql_dump_sha256", "ordered_fields_sha256", "fields"):
                if left[suffix][key] != right[suffix][key]:
                    raise ValueError(f"SQLite output differs: {key}")
        elif left[suffix] != right[suffix]:
            for index, (first, second) in enumerate(zip(left[suffix].get("fields", ()), right[suffix].get("fields", ()))):
                if first != second:
                    raise ValueError(f"Output plane {suffix} differs at field ordinal {index}")
            raise ValueError(f"Capture output differs: {suffix}")
