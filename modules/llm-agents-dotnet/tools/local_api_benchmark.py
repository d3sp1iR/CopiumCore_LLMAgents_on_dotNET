#!/usr/bin/env python3
"""Measure NFR-01 on an isolated deterministic CopiumCore stand."""
from __future__ import annotations

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from http.client import HTTPConnection, HTTPException, HTTPSConnection
import json
import math
from pathlib import Path
import platform
import subprocess
import time
from urllib.parse import urlsplit
from uuid import uuid4

PREFIX = "/api/llm/v1"
INPUT = "Проверь заявку req-17 и предложи шифр группы по решению комиссии"
TERMINAL = {"succeeded", "failed", "cancelled", "timedOut"}
AGENT = {
    "name": "NFR-01 local benchmark",
    "purpose": "Check execution contract",
    "modelProfile": "local-fixture",
    "systemInstruction": "Read the synthetic fixture",
    "toolAllowlist": ["getObject"],
    "memoryPolicy": {},
    "accessPolicy": {},
    "enabled": True,
}


def percentile(samples: list[float], fraction: float) -> float | None:
    return round(sorted(samples)[math.ceil(fraction * len(samples)) - 1], 3) if samples else None


@dataclass
class Series:
    post: list[float] = field(default_factory=list)
    get: list[float] = field(default_factory=list)
    statuses: Counter[str] = field(default_factory=Counter)

    def report(self) -> dict:
        return {
            "postAccepted": {"count": len(self.post), "p50Ms": percentile(self.post, .5), "p95Ms": percentile(self.post, .95)},
            "getStatus": {"count": len(self.get), "p50Ms": percentile(self.get, .5), "p95Ms": percentile(self.get, .95)},
            "counts": dict(sorted(self.statuses.items())),
        }


class Client:
    def __init__(self, url: str, user: str) -> None:
        endpoint = urlsplit(url)
        factory = HTTPSConnection if endpoint.scheme == "https" else HTTPConnection
        self.connection = factory(endpoint.hostname, endpoint.port, timeout=8)
        self.headers = {"X-User-Id": user, "X-Role": "operator", "Content-Type": "application/json"}
        self.root_path = endpoint.path.rstrip("/")

    def call(self, method: str, path: str, body: dict | None = None, key: str | None = None) -> tuple[int, dict, float]:
        headers = self.headers if key is None else {**self.headers, "Idempotency-Key": key}
        payload = json.dumps(body, ensure_ascii=False).encode() if body is not None else None
        start = time.perf_counter_ns()
        self.connection.request(method, self.root_path + PREFIX + path, payload, headers)
        response = self.connection.getresponse()
        content = response.read()
        elapsed = (time.perf_counter_ns() - start) / 1_000_000
        return response.status, json.loads(content), elapsed

    def close(self) -> None:
        self.connection.close()


def client_series(url: str, user: str, until: float, pause: float) -> Series:
    report = Series()
    client = Client(url, user)
    try:
        status, agent, _ = client.call("POST", "/agents", AGENT)
        if status != 201:
            raise RuntimeError(f"POST agent returned {status}: {agent.get('code')}")
        status, session, _ = client.call("POST", "/sessions", {"agentId": agent["id"]})
        if status != 201:
            raise RuntimeError(f"POST session returned {status}: {session.get('code')}")
        request = {"agentId": agent["id"], "sessionId": session["sessionId"], "taskId": "nfr-01", "input": INPUT}
        while time.monotonic() < until:
            try:
                status, run, elapsed = client.call("POST", "/runs", request, str(uuid4()))
            except (OSError, HTTPException, ValueError):
                client.close()
                report.statuses["POST transport error"] += 1
                time.sleep(pause)
                continue
            report.statuses[f"POST {status}"] += 1
            if status != 202:
                time.sleep(pause)
                continue

            report.post.append(elapsed)
            poll_deadline = time.monotonic() + 10
            while time.monotonic() < poll_deadline:
                try:
                    status, state, elapsed = client.call("GET", f"/runs/{run['runId']}")
                except (OSError, HTTPException, ValueError):
                    client.close()
                    report.statuses["GET transport error"] += 1
                    break
                report.statuses[f"GET {status}"] += 1
                if status != 200:
                    break
                report.get.append(elapsed)
                if state["status"] in TERMINAL:
                    report.statuses[state["status"]] += 1
                    break
                time.sleep(pause)
            else:
                report.statuses["poll timeout"] += 1
                break
            time.sleep(pause)
    finally:
        client.close()
    return report


def run_series(url: str, workers: int, seconds: float, pause: float) -> Series:
    until = time.monotonic() + seconds
    combined = Series()
    with ThreadPoolExecutor(max_workers=workers) as pool:
        futures = [pool.submit(client_series, url, f"benchmark-{index}", until, pause) for index in range(workers)]
        for future in futures:
            sample = future.result()
            combined.post.extend(sample.post)
            combined.get.extend(sample.get)
            combined.statuses.update(sample.statuses)
    return combined


def main() -> None:
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--url", default="http://127.0.0.1:5000")
    cli.add_argument("--clients", type=int, default=10)
    cli.add_argument("--warmup", type=float, default=60)
    cli.add_argument("--duration", type=float, default=300)
    cli.add_argument("--series", type=int, default=3)
    cli.add_argument("--pause", type=float, default=.15)
    cli.add_argument("--output", type=Path, required=True)
    args = cli.parse_args()
    if args.clients < 1 or args.warmup < 0 or args.duration <= 0 or args.series < 1 or args.pause <= 0:
        cli.error("Client count, duration, series count and pause must be positive; warmup cannot be negative.")

    if args.warmup:
        run_series(args.url, args.clients, args.warmup, args.pause)
    series = []
    for number in range(1, args.series + 1):
        measurement = run_series(args.url, args.clients, args.duration, args.pause).report()
        series.append(measurement)
        print(f"Series {number}: {measurement}", flush=True)
    threshold_passed = all(
        item["postAccepted"]["count"] > 0 and item["getStatus"]["count"] > 0 and
        item["postAccepted"]["p95Ms"] <= 250 and item["getStatus"]["p95Ms"] <= 150 and
        all(key in {"POST 202", "POST 429", "GET 200", "succeeded"} for key in item["counts"])
        for item in series
    )
    result = {
        "profile": "local-deterministic-fixture",
        "commit": subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip(),
        "workingTreeDirty": bool(subprocess.check_output(["git", "status", "--porcelain"], text=True).strip()),
        "platform": platform.platform(),
        "parameters": {key: value for key, value in vars(args).items() if key != "output"},
        "protocolMatchesNfr01": (args.clients, args.warmup, args.duration, args.series) == (10, 60, 300, 3),
        "p95AndOutcomeThresholdsPassed": threshold_passed,
        "series": series,
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")


if __name__ == "__main__":
    main()
