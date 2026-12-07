import logging
import os
import time

from fastapi import FastAPI, File, UploadFile, Request
from fastapi.responses import JSONResponse

from .similarity import ImageComparator


app = FastAPI(title="taskforge-image-analyzer", version="1.0.0")
logger = logging.getLogger("taskforge.image_analyzer")


def taskforge_debug_logs_enabled() -> bool:
    value = os.getenv("TASKFORGE_DEBUG_LOGS", "0").strip().lower()
    return value in {"1", "true", "yes", "on", "debug"}


@app.middleware("http")
async def taskforge_debug_request_log(request: Request, call_next):
    started = time.perf_counter()
    trace_id = f"image-analyzer-{time.time_ns()}"
    if taskforge_debug_logs_enabled():
        logger.info("[TFDBG IMAGE IN START] trace=%s", trace_id)
    try:
        response = await call_next(request)
    except Exception as error:
        logger.error("[TFDBG IMAGE IN EXCEPTION] trace=%s error_type=%s", trace_id, type(error).__name__)
        # Do not let the ASGI server dump exception messages containing upload data.
        response = JSONResponse(status_code=500, content={"error": "Image analysis failed"})
    elapsed_ms = (time.perf_counter() - started) * 1000
    response.headers["X-TaskForge-Trace-Id"] = trace_id
    if taskforge_debug_logs_enabled():
        logger.info("[TFDBG IMAGE IN END] trace=%s status=%s duration_ms=%.2f", trace_id, response.status_code, elapsed_ms)
    return response


_comparator: ImageComparator | None = None


@app.on_event("startup")
def _startup() -> None:
    logger.info("[taskforge-debug] logs=%s service=image-analyzer", "on" if taskforge_debug_logs_enabled() else "off")
    # Load model once on startup.
    global _comparator
    _comparator = ImageComparator()
    if taskforge_debug_logs_enabled():
        logger.info("[taskforge-debug] model loaded device=%s", _comparator.device_name)


@app.get("/health")
def health() -> dict:
    return {"ok": True}


@app.post("/compare")
async def compare(
    expected: UploadFile = File(...),
    actual: UploadFile = File(...),
    threshold: float = 0.90,
):
    if threshold < 0:
        threshold = 0.0
    if threshold > 1:
        threshold = 1.0

    exp_b = await expected.read()
    act_b = await actual.read()

    if taskforge_debug_logs_enabled():
        logger.info(
            "[TFDBG IMAGE COMPARE INPUT] service=image-analyzer expected_bytes=%d actual_bytes=%d threshold=%.4f",
            len(exp_b),
            len(act_b),
            threshold,
        )

    if _comparator is None:
        # Should not happen, but keep it safe.
        if taskforge_debug_logs_enabled():
            logger.error("[TFDBG IMAGE COMPARE ERROR] service=image-analyzer reason=model_not_loaded")
        return JSONResponse(status_code=503, content={"error": "Model not loaded"})

    r = _comparator.compare(exp_b, act_b)

    passed = r.combined_similarity >= threshold
    if taskforge_debug_logs_enabled():
        logger.info(
            "[TFDBG IMAGE COMPARE RESULT] service=image-analyzer passed=%s metric=combined_similarity threshold=%.4f clip=%.6f phash=%.6f combined=%.6f model=%s device=%s",
            passed,
            threshold,
            r.clip_similarity,
            r.phash_similarity,
            r.combined_similarity,
            r.model,
            _comparator.device_name,
        )

    return {
        "passed": passed,
        "threshold": threshold,
        "clip_similarity": round(r.clip_similarity, 6),
        "phash_similarity": round(r.phash_similarity, 6),
        "combined_similarity": round(r.combined_similarity, 6),
        "metric_used": "combined_similarity",
        "model": r.model,
        "device": _comparator.device_name,
    }
