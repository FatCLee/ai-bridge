"""Run the real local detection pipeline at decreasing thresholds on one fixture.

No external provider calls are made. The label list, rules, model and input stay
unchanged. Gateway overlap selection is reproduced to distinguish detecting an
entity from actually covering it with a nonblocked replacement plan.
"""
import argparse
import hashlib
import json
import os
import sys
import time
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--inventory", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--thresholds", type=float, nargs="+", default=[0.40, 0.30, 0.20, 0.10, 0.05, 0.01, 0.001, 0.0])
    args = parser.parse_args()
    engine_root = Path(__file__).resolve().parents[2] / "PII-Detect-Engine"
    sys.path.insert(0, str(engine_root))
    os.environ.setdefault("OFFLINE_MODE", "true")
    from pii_engine.config import load_config
    from pii_engine.detector import Detector
    from pii_engine.engines import gliner
    from pii_engine.schemas import AnalyzeRequest

    text = args.input.read_text(encoding="utf-8")
    inventory = json.loads(args.inventory.read_text(encoding="utf-8"))
    birthdays = [item for item in inventory if item["type"] == "date_of_birth"]
    args.output.mkdir(parents=True, exist_ok=True)
    report = {"input_sha256": hashlib.sha256(text.encode()).hexdigest(), "input_characters": len(text),
              "pipeline": "Actual configured rules + Presidio + GLiNER2; only the GLiNER2 threshold changes.",
              "rounds": [], "selected_threshold": None}
    previous = args.output / "sweep-results.json"
    if previous.exists():
        report = json.loads(previous.read_text(encoding="utf-8"))
        assert report["input_sha256"] == hashlib.sha256(text.encode()).hexdigest(), "Fixture changed"

    def save():
        (args.output / "sweep-results.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    def risk(entity):
        return 3 if entity.type.lower() in {"credential", "api_key", "password", "secret", "access_token", "private_key"} else (1 if entity.type.lower() == "email" else 2)

    def utf16_length(entity):
        return len(text[entity.start:entity.end].encode("utf-16-le")) // 2

    print("Loading the same local model and enabled detection engines...", flush=True)
    detector = Detector(load_config())
    assert detector.gliner and detector.gliner.available, "GLiNER2 must be available"
    report["engines"] = detector.engine_status()
    save()
    for threshold in args.thresholds:
        if any(row["threshold"] == threshold for row in report["rounds"]):
            continue
        gliner.GLINER_THRESHOLD = threshold
        started = time.perf_counter()
        payload = detector.analyze(AnalyzeRequest(text=text, language="zh", include_ner=True))
        seconds = round(time.perf_counter() - started, 3)
        entities = payload.entities
        (args.output / f"entities-{threshold:g}.json").write_text(payload.model_dump_json(indent=2), encoding="utf-8")
        invalid = [entity for entity in entities if not 0 <= entity.start < entity.end <= len(text)]
        selected = []
        for entity in sorted(entities, key=lambda entity: (-utf16_length(entity), -risk(entity), entity.type)):
            if entity in invalid:
                continue
            if not any(entity.start < other.end and other.start < entity.end for other in selected):
                selected.append(entity)
        selected.sort(key=lambda entity: entity.start)
        checks = []
        for item in birthdays:
            start = text.index(item["value"])
            end = start + len(item["value"])
            overlaps = [entity for entity in selected if entity.start < end and start < entity.end]
            checks.append({"value": item["value"], "customer": item["customer"],
                           "fully_covered": all(any(entity.start <= position < entity.end for entity in selected) for position in range(start, end)),
                           "overlapping_selected_entities": [entity.model_dump() for entity in overlaps],
                           "raw_date_of_birth_entities": [entity.model_dump() for entity in entities if entity.type == "date_of_birth" and entity.start < end and start < entity.end]})
        blocked = any(risk(entity) >= 3 for entity in selected)
        covered = sum(item["fully_covered"] for item in checks)
        row = {"threshold": threshold, "seconds": seconds, "raw_entity_count": len(entities),
               "selected_entity_count": len(selected), "date_of_birth_entity_count": sum(entity.type == "date_of_birth" for entity in entities),
               "covered_birthdays": covered, "total_birthdays": len(checks), "would_block": blocked,
               "would_fail_offset_validation": bool(invalid), "invalid_offset_entities": [entity.model_dump() for entity in invalid],
               "high_risk_selected": [entity.model_dump() for entity in selected if risk(entity) >= 3], "birthdays": checks}
        report["rounds"].append(row)
        save()
        print(f"threshold={threshold:g}: covered birthdays={covered}/{len(checks)}, raw date_of_birth={row['date_of_birth_entity_count']}, selected={len(selected)}, would_block={blocked}, {seconds}s", flush=True)
        if covered == len(checks) and not blocked and not invalid:
            report["selected_threshold"] = threshold
            save()
            print(f"CANDIDATE_THRESHOLD={threshold:g}; confirm using the real gateway and SQL outbound copy.", flush=True)
            break
    else:
        report["conclusion"] = "No tested threshold down to 0.0 produced a nonblocked replacement plan covering every birthday."
        save()
        print(report["conclusion"], flush=True)


if __name__ == "__main__":
    main()
