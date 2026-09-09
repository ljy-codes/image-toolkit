"""Offline worker acceptance; explicit local model, no downloads or user-data writes."""
import argparse
import ctypes
from ctypes import wintypes
import json
from pathlib import Path
import subprocess
import threading
import time


class MemoryCounters(ctypes.Structure):
    _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD)] + [
        (name, ctypes.c_size_t) for name in (
            "PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage",
            "QuotaPagedPoolUsage", "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage",
            "PagefileUsage", "PeakPagefileUsage", "PrivateUsage")]


def run_case(worker, model, prompt, cancel_after=None):
    request = json.dumps({"ModelPath": str(model), "Prompt": prompt, "MaxTokens": 512})
    process = subprocess.Popen([str(worker)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW)
    started = time.monotonic()
    peak = 0
    peak_working_set = 0
    finished = threading.Event()
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD]

    def sample():
        nonlocal peak, peak_working_set
        while not finished.wait(0.05):
            counters = MemoryCounters()
            counters.cb = ctypes.sizeof(counters)
            if psapi.GetProcessMemoryInfo(int(process._handle), ctypes.byref(counters), counters.cb):
                peak = max(peak, counters.PrivateUsage)
                peak_working_set = max(peak_working_set, counters.WorkingSetSize)

    sampler = threading.Thread(target=sample, daemon=True)
    sampler.start()
    cancelled = False
    try:
        stdout, stderr = process.communicate(request.encode("utf-8"), timeout=cancel_after or 180)
    except subprocess.TimeoutExpired:
        process.kill()
        stdout, stderr = process.communicate(timeout=15)
        cancelled = cancel_after is not None
        if not cancelled:
            raise RuntimeError("Worker exceeded 180 second acceptance deadline")
    finally:
        finished.set()
        sampler.join()
        if process.poll() is None:
            process.kill()
            process.wait(timeout=15)
    response = None if cancelled else json.loads(stdout.decode("utf-8-sig"))
    result = dict(seconds=round(time.monotonic() - started, 2),
                  peakPrivateMiB=round(peak / 1048576, 2), exitCode=process.returncode,
                  peakWorkingSetMiB=round(peak_working_set / 1048576, 2),
                  cancelled=cancelled, stderrBytes=len(stderr), response=response)
    if not cancelled and (process.returncode != 0 or response.get("ErrorCode") or not response.get("Answer")):
        raise RuntimeError(json.dumps(result, ensure_ascii=False))
    return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--worker", type=Path, required=True)
    parser.add_argument("--model", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    cases = [
        "苏影枢产品说明：压缩目标M只能1到10整数，K只能1到1024整数，1M=1024K；"
        "达不到目标不生成超标输出。用户问：500K压缩失败了怎么办？请给三条建议，不编造已经操作。",
        "苏影枢支持PNG透明背景，JPEG不支持透明度，图片模型是BiRefNet HR Matting。"
        "用户问：抠图后背景变白了，应该如何检查？只能基于描述回答，不能声称看过图片。",
    ]
    results = [run_case(args.worker, args.model, prompt) for prompt in cases]
    results.append(run_case(args.worker, args.model, "请详细解释图片压缩的各种参数。", cancel_after=1.5))
    # Verify a cancelled native inference does not poison the next process.
    results.append(run_case(args.worker, args.model, "请用一句话说明PNG是否支持透明背景。"))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(results, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
