"""Collect CPU time and peak resident memory for one child, outside the wall-time pass."""
from functools import partial
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time


def sampler(build_dir):
    if not sys.platform.startswith("linux"):
        return _sample
    helper = build_dir / "linux-process-usage"
    source = Path(__file__).with_name("linux-process-usage.c")
    subprocess.run(["cc", "-std=c11", "-O2", source, "-o", helper], check=True, timeout=60)
    return partial(linux_sample, helper)


def linux_sample(helper, command, cwd, env, timeout):
    # The extra descriptor keeps measurement data separate from the workload's stdout/stderr.
    with tempfile.TemporaryFile() as counters:
        fd = counters.fileno()
        with subprocess.Popen([helper, str(fd), *command], pass_fds=(fd,), start_new_session=True,
                              cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as proc:
            try:
                output, errors = proc.communicate(timeout=timeout)
            except subprocess.TimeoutExpired:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.communicate()
                raise
        result = subprocess.CompletedProcess(command, proc.returncode, output, errors)
        if result.returncode:
            return result, {}
        counters.seek(0)
        user, system, rss = counters.read().split()
        return result, metrics(float(user), float(system), int(rss) * 1024)


def metrics(user, system, peak):
    return {"user_cpu_seconds": user, "system_cpu_seconds": system,
            "cpu_seconds": user + system, "peak_rss_bytes": peak}


def windows_usage(process):
    import ctypes
    from ctypes import wintypes

    class MemoryCounters(ctypes.Structure):
        _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD)] + [
            (field, ctypes.c_size_t) for field in
            ("PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage", "QuotaPagedPoolUsage",
             "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage", "PagefileUsage", "PeakPagefileUsage")
        ]

    # Popen retains the Windows process handle after wait(), until this call returns.
    handle = wintypes.HANDLE(int(process._handle))
    counters = MemoryCounters()
    counters.cb = ctypes.sizeof(counters)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    values = [ctypes.c_uint64() for _ in range(4)]
    if not kernel.GetProcessTimes(handle, *(ctypes.byref(v) for v in values)):
        raise ctypes.WinError(ctypes.get_last_error())
    if not psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb):
        raise ctypes.WinError(ctypes.get_last_error())
    return values[3].value / 10_000_000, values[2].value / 10_000_000, counters.PeakWorkingSetSize


def _sample(command, cwd, env, timeout):
    with tempfile.TemporaryFile() as output, tempfile.TemporaryFile() as errors:
        with subprocess.Popen(command, cwd=cwd, env=env, stdout=output, stderr=errors) as child:
            if os.name == "nt":
                try:
                    child.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    child.kill()
                    raise
                user, system, peak = windows_usage(child)
            else:
                # wait4 returns this child's own peak. Polling only happens in the untimed pass.
                deadline = time.monotonic() + timeout
                while True:
                    pid, status, usage = os.wait4(child.pid, os.WNOHANG)
                    if pid:
                        child.returncode = os.waitstatus_to_exitcode(status)
                        break
                    if time.monotonic() >= deadline:
                        child.kill()
                        child.wait()
                        raise subprocess.TimeoutExpired(command, timeout)
                    time.sleep(0.005)
                user, system = usage.ru_utime, usage.ru_stime
                peak = usage.ru_maxrss * (1 if sys.platform == "darwin" else 1024)
            output.seek(0)
            errors.seek(0)
            result = subprocess.CompletedProcess(command, child.returncode, output.read(), errors.read())
    return result, metrics(user, system, peak)
