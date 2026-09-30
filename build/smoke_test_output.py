#!/usr/bin/env python3
"""Start the helper executables of a published Beutl output and check that each one comes up.

Nuke merges the helpers into the app's publish output and skips every file the app already has.
A file the merge leaves out, or a copy the helper cannot load, can pass the build and fail only at runtime.

- Beutl.FFmpegWorker, with an empty BEUTL_HOME, must exit with 2 (FFmpeg not found), which the app
  answers by offering to install FFmpeg. Exit code 4 means the worker started but could not initialize.
- Beutl.CefWorker, pointed at a folder with no CEF in it, must exit with 2 (CEF is not installed), which the
  application answers by offering to download CEF. It never downloads anything itself.
- Beutl.AgentToolkit.Mcp must answer a JSON-RPC initialize request on stdio with a result, write
  nothing but JSON-RPC messages to stdout, and exit with 0 when its stdin closes, as it does when an
  agent stops it.
- Beutl.Agents.Worker must come without Node.js, which the application downloads when an agent first needs it.
  Given the package that libnode.json names, which the build has restored, it must load Node.js and the bridge,
  answer JSON-RPC ping and shutdown requests on stdio, and exit with 0 when its stdin closes.
"""

import argparse
import json
import os
import queue
import signal
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path


WORKER = "Beutl.FFmpegWorker"
CEF_WORKER = "Beutl.CefWorker"
MCP_HOST = "Beutl.AgentToolkit.Mcp"
AGENT_WORKER = "Beutl.Agents.Worker"
LIBNODE_PACKAGE = "libnode.json"

# The exit codes of src/Beutl.FFmpegWorker/Program.cs.
FFMPEG_NOT_FOUND = 2
WORKER_EXIT_CODES = {
    1: "it rejected its arguments",
    FFMPEG_NOT_FOUND: "FFmpeg was not found",
    3: "it found FFmpeg on this machine and waited for a host; run the check where FFmpeg 8 is not installed",
    4: "FFmpeg initialization failed",
}

# The exit codes of src/Beutl.CefWorker/Program.cs.
CEF_NOT_INSTALLED = 2
CEF_WORKER_EXIT_CODES = {
    1: "it rejected its arguments",
    CEF_NOT_INSTALLED: "CEF is not installed",
    3: "it found CEF and waited for a host",
    4: "CEF did not start",
    5: "the installed CEF is not the build the worker was made for",
}

INITIALIZE = {
    "jsonrpc": "2.0",
    "id": 1,
    "method": "initialize",
    "params": {
        "protocolVersion": "2025-06-18",
        "capabilities": {},
        "clientInfo": {"name": "beutl-smoke-test", "version": "1.0.0"},
    },
}
PING = {"jsonrpc": "2.0", "id": 1, "method": "ping"}
SHUTDOWN = {"jsonrpc": "2.0", "id": 2, "method": "shutdown"}

# The longest a helper may take to shut down.
SHUTDOWN_SECONDS = 10


class Failure(Exception):
    """A helper did not come up. Carries the helper's output for the log."""

    def __init__(self, message, output=""):
        super().__init__(message)
        self.output = output


def executable(directory, name):
    return directory / (f"{name}.exe" if os.name == "nt" else name)


def helper_environment(home):
    """The environment of a first start: an empty profile and no library path the worker searches for FFmpeg."""
    environment = dict(os.environ)
    environment["BEUTL_HOME"] = str(home)
    environment.pop("LD_LIBRARY_PATH", None)
    return environment


def describe_exit(code, meanings=None):
    if code < 0:
        try:
            return f"was killed by {signal.Signals(-code).name}"
        except ValueError:
            return f"was killed by signal {-code}"
    meaning = (meanings or {}).get(code)
    return f"exited with {code} ({meaning})" if meaning else f"exited with {code}"


def decode(*streams):
    return "".join(stream.decode("utf-8", "replace") for stream in streams if stream)


def check_worker(path, home, timeout):
    """Starts the worker as the app does on a machine without FFmpeg and expects exit code 2."""
    try:
        result = subprocess.run(
            [str(path), "--pipe", f"beutl-smoke-test-{os.getpid()}"],
            env=helper_environment(home), cwd=home, stdin=subprocess.DEVNULL, capture_output=True, timeout=timeout)
    except subprocess.TimeoutExpired as error:
        raise Failure(f"{WORKER} did not exit within {timeout:g} s.", decode(error.stdout, error.stderr))
    except OSError as error:
        raise Failure(f"{WORKER} could not be started: {error}")
    if result.returncode != FFMPEG_NOT_FOUND:
        raise Failure(f"{WORKER} {describe_exit(result.returncode, WORKER_EXIT_CODES)}; "
                      f"expected exit code {FFMPEG_NOT_FOUND} ({WORKER_EXIT_CODES[FFMPEG_NOT_FOUND]}).",
                      decode(result.stdout, result.stderr))
    return f"{WORKER} {describe_exit(FFMPEG_NOT_FOUND, WORKER_EXIT_CODES)}, as expected."


def check_cef_worker(path, home, timeout):
    """Starts the HTML renderer on a machine without CEF and expects exit code 2, before it asks for anything."""
    try:
