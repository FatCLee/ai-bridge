"""Live-service checks using synthetic data; no model or detector mock is installed.

Run after starting both services. Successful gateway cases call the configured
real provider and create audit records in the configured store.
"""
import argparse
import json
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone, timedelta
from pathlib import Path


def request(url, body=None, headers=None):
    started = time.perf_counter()
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json", **(headers or {})})
    try:
        with urllib.request.urlopen(req, timeout=180) as response:
            status, raw = response.status, response.read().decode("utf-8")
    except urllib.error.HTTPError as error:
        status, raw = error.code, error.read().decode("utf-8", errors="replace")
    except (urllib.error.URLError, TimeoutError) as error:
        return 0, {"transport_error": str(error)}, round(time.perf_counter() - started, 3)
    try:
        payload = json.loads(raw)
    except json.JSONDecodeError:
        # Keep internal stack traces out of the report.
        payload = {"non_json_response": raw.splitlines()[0][:300] if raw else ""}
    return status, payload, round(time.perf_counter() - started, 3)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--model", required=True, help="A model supported by the configured real provider")
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    timestamp = datetime.now(timezone(timedelta(hours=8)))
    purpose = "manual_test_" + timestamp.strftime("%Y%m%d_%H%M%S")
    report = {"started_at": timestamp.isoformat(), "purpose_prefix": purpose, "model": args.model,
              "data": "Synthetic examples only; actual local detector and configured real provider.", "cases": []}

    def save():
        (args.output / "integration-results.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    def record(name, category, status, response, seconds, checks, input_data=None):
        passed = all(checks.values())
        report["cases"].append({"name": name, "category": category, "passed": passed,
                                "http_status": status, "seconds": seconds, "checks": checks,
                                "input": input_data, "response": response})
        save()
        print(f'{"PASS" if passed else "FAIL"} {name}: HTTP {status}, {seconds}s', flush=True)

    for name, base in [("bridge_health", "http://127.0.0.1:5000"), ("pii_health", "http://127.0.0.1:8000")]:
        status, payload, seconds = request(base + "/health")
        checks = {"HTTP 200": status == 200, "status ok": payload.get("status") == "ok"}
        if name == "pii_health":
            checks.update({f"{engine} active": payload.get(engine) is True for engine in ("rules", "presidio", "gliner")})
        record(name, "health", status, payload, seconds, checks)

    # Construct a format-valid ID solely for testing; it does not assert identity.
    id_prefix = "11010120000101001"
    weights = (7, 9, 10, 5, 8, 4, 2, 1, 6, 3, 7, 9, 10, 5, 8, 4, 2)
    synthetic_id = id_prefix + "10X98765432"[sum(int(n) * w for n, w in zip(id_prefix, weights)) % 11]
    samples = [
        ("detect_email", "Contact demo@example.com.", "en", "demo@example.com", {"email"}),
        ("detect_cn_phone", "测试手机：13800138000。", "zh", "13800138000", {"phone", "phone_number"}),
        ("detect_cn_id", "合成测试身份证号：" + synthetic_id, "zh", synthetic_id, {"identity_number", "government_id", "national_id_number"}),
        ("detect_passport", "Synthetic passport number: E12345678", "en", "E12345678", {"passport", "passport_number"}),
        ("detect_ssn", "Synthetic SSN: 123-45-6789", "en", "123-45-6789", {"us_ssn"}),
        ("detect_credential", "password=OnlyForTesting_2026!", "en", "OnlyForTesting_2026!", {"credential", "password"}),
        ("detect_unicode", "😀𠀀测试邮箱：unicode-demo@example.com", "zh", "unicode-demo@example.com", {"email"}),
    ]
    for name, text, language, value, types in samples:
        body = {"text": text, "language": language, "include_ner": True}
        status, payload, seconds = request("http://127.0.0.1:8000/analyze", body)
        entities = payload.get("entities", [])
        detected = any(entity.get("type") in types and value in text[entity.get("start", 0):entity.get("end", 0)] for entity in entities)
        valid_offsets = all(isinstance(e.get("start"), int) and isinstance(e.get("end"), int)
                            and 0 <= e["start"] < e["end"] <= len(text) for e in entities)
        record(name, "detection", status, payload, seconds,
               {"HTTP 200": status == 200, "expected sensitive value found": detected, "valid code point offsets": valid_offsets}, body)

    gateway_cases = [
        ("chat_plain", "Reply with the single word READY.", 200, "allow", None),
        ("chat_email", "Repeat exactly this email address without changes: demo@example.com", 200, "redact", "demo@example.com"),
        ("chat_unicode", "😀𠀀请原样重复这个邮箱，不要修改或解释：unicode-demo@example.com", 200, "redact", "unicode-demo@example.com"),
        ("block_password", "Summarize this test configuration: password=OnlyForTesting_2026!", 403, None, None),
        ("block_api_key", "Use this synthetic setting: api_key=synthetic-test-key-2026", 403, None, None),
        ("missing_context", "Reply READY.", 400, None, None),
        ("stream_unsupported", "Reply READY.", 403, None, None),
    ]
    for name, text, expected_status, decision, restored_value in gateway_cases:
        body = {"model": args.model, "messages": [{"role": "user", "content": text}], "stream": name == "stream_unsupported"}
        headers = {} if name == "missing_context" else {"X-AI-Caller": "demo-client", "X-AI-Purpose": purpose + "_" + name}
        status, payload, seconds = request("http://127.0.0.1:5000/v1/chat/completions", body, headers)
        checks = {"expected HTTP status": status == expected_status}
        if decision:
            meta = payload.get("gateway", {})
            checks.update({"expected decision": meta.get("decision") == decision,
                           "provider called": meta.get("externalProviderCalled") is True})
            if restored_value:
                content = (payload.get("choices") or [{}])[0].get("message", {}).get("content", "")
                checks.update({"exact value restored": restored_value in content,
                               "restoration metadata": restored_value in meta.get("restoredValues", []),
                               "no remaining gateway token": "[[AI_GW:" not in content})
        else:
            expected_code = "MISSING_GATEWAY_CONTEXT" if name == "missing_context" else "DATA_EGRESS_BLOCKED"
            checks["expected error code"] = payload.get("error", {}).get("code") == expected_code
        record(name, "gateway", status, payload, seconds, checks, {"body": body, "headers": headers})

    report["passed"] = sum(case["passed"] for case in report["cases"])
    report["total"] = len(report["cases"])
    report["finished_at"] = datetime.now(timezone(timedelta(hours=8))).isoformat()
    save()
    print(f'SUMMARY {report["passed"]}/{report["total"]}; purpose prefix: {purpose}', flush=True)
    if report["passed"] != report["total"]:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
