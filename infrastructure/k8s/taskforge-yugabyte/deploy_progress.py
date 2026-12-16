"""Metadata-only operator timings. Reserve stdout for command results (including JSON)."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import os
import sys
import threading
import time

_lock = threading.Lock()
_start = time.monotonic()
# The operator spawns the DB helper on the same host. Use one elapsed clock.
if os.environ.get('TF_OPERATOR_START_NS', '').isdigit():
    _start = min(_start, int(os.environ['TF_OPERATOR_START_NS']) / 1e9)


def start_ns():
    return str(round(_start * 1e9))


def log(message):
    with _lock:
        print(f"[{time.strftime('%H:%M:%S')} +{time.monotonic()-_start:7.2f}s] {message}",
              file=sys.stderr, flush=True)


@contextmanager
def step(label):
    start = time.monotonic()
    log("START "+label)
    result = "FAILED"
    try:
        yield
        result = "OK"
    finally:
        log(f"{result} {label} ({time.monotonic()-start:.3f}s)")


def parallel(values, action, limit=3):
    """Bound independent work, preserve result order and propagate the first error."""
    values = list(values)
    if not values:
        return []
    with ThreadPoolExecutor(max_workers=min(limit, len(values))) as pool:
        futures = [pool.submit(action, value) for value in values]
        try:
            return [future.result() for future in futures]
        except BaseException:
            for future in futures:
                future.cancel()
            raise
