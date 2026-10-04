import contextlib
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import textwrap
import unittest
from unittest import mock

import smoke_test_output as smoke


WORKER_WITHOUT_FFMPEG = """
    import os, sys
    home = os.environ.get("BEUTL_HOME", "")
    first_start = os.path.isdir(home) and not os.listdir(home) and "LD_LIBRARY_PATH" not in os.environ
    sys.exit(2 if first_start and sys.argv[1:2] == ["--pipe"] and len(sys.argv) == 3 else 99)
"""

CEF_WORKER_WITHOUT_CEF = """
    import os, sys
    args = sys.argv[1:]
    cef_dir = args[args.index("--cef-dir") + 1] if "--cef-dir" in args else ""
    sys.exit(2 if args[:1] == ["--pipe"] and cef_dir and not os.path.exists(cef_dir) else 99)
"""

# Answers like the ModelContextProtocol SDK: a notification may come first, and the end of stdin ends the session.
MCP_HOST = """
    import json, os, sys
    request = json.loads(sys.stdin.readline())
    assert request["jsonrpc"] == "2.0" and request["method"] == "initialize", request
    assert os.path.isdir(os.environ["BEUTL_HOME"])
    print(json.dumps({"jsonrpc": "2.0", "method": "notifications/message", "params": {}}), flush=True)
    result = {"protocolVersion": "2025-06-18", "capabilities": {}, "serverInfo": {"name": "Fake", "version": "1.2"}}
    print(json.dumps({"jsonrpc": "2.0", "id": request["id"], "result": result}), flush=True)
    sys.stdin.read()
"""

AGENT_WORKER = """
    import json, os, sys
    assert sys.argv[1] == "--libnode" and os.path.isfile(sys.argv[2]), sys.argv
    request = json.loads(sys.stdin.readline())
    assert request == {"jsonrpc": "2.0", "id": 1, "method": "ping"}, request
    result = {"nodeVersion": "26.13.1", "processId": os.getpid()}
    print(json.dumps({"jsonrpc": "2.0", "id": 1, "result": result}), flush=True)
    request = json.loads(sys.stdin.readline())
    assert request == {"jsonrpc": "2.0", "id": 2, "method": "shutdown"}, request
    print(json.dumps({"jsonrpc": "2.0", "id": 2, "result": None}), flush=True)
    assert sys.stdin.read() == ""
"""


LIBNODE_NAME = "Microsoft.JavaScript.LibNode.linux-x64"


def restore_libnode(directory):
    """Names a Node.js package in the output, and puts it where NuGet would have restored it. Returns the folder of its version."""
    Path(directory, "libnode.json").write_text(json.dumps({"id": LIBNODE_NAME, "version": "1.2.3", "sha512": "c3Vt"}))
    restored = Path(directory, "packages", LIBNODE_NAME.lower(), "1.2.3")
    native = restored / "runtimes" / "linux-x64" / "native"
    native.mkdir(parents=True)
    (native / "libnode.so").touch()
    (restored / f"{LIBNODE_NAME.lower()}.1.2.3.nupkg.sha512").write_text("c3Vt")
    return restored


def answering(response, after="sys.stdin.read()"):
    return f"""
    import json, sys
    request = json.loads(sys.stdin.readline())
    {response}
    {after}
"""


@unittest.skipIf(os.name == "nt", "the fake helpers are shell scripts")
class SmokeTestOutputTests(unittest.TestCase):
    def run_main(self, worker=WORKER_WITHOUT_FFMPEG, mcp=MCP_HOST, agent=AGENT_WORKER, timeout=None, cef=CEF_WORKER_WITHOUT_CEF):
        """Runs main against fake helpers and returns (exit code, stdout, stderr)."""
        with tempfile.TemporaryDirectory() as directory:
            for name, body in ((smoke.WORKER, worker), (smoke.CEF_WORKER, cef), (smoke.MCP_HOST, mcp),
                               (smoke.AGENT_WORKER, agent)):
                if body is None:
                    continue
                script = Path(directory, f"{name}.py")
                script.write_text(textwrap.dedent(body))
                launcher = Path(directory, name)
                launcher.write_text(f'#!/bin/sh\nexec "{sys.executable}" "{script}" "$@"\n')
                launcher.chmod(0o755)
            restore_libnode(directory)
            arguments = [directory] if timeout is None else ["--timeout", str(timeout), directory]
            stdout, stderr = io.StringIO(), io.StringIO()
            code = 0
            packages = mock.patch.dict(os.environ, {"NUGET_PACKAGES": str(Path(directory, "packages"))})
            with packages, contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                try:
                    smoke.main(arguments)
                except SystemExit as exit:
                    code = exit.code
            return code, stdout.getvalue(), stderr.getvalue()

    def test_helpers_that_come_up_pass(self):
        with mock.patch.dict(os.environ, {"LD_LIBRARY_PATH": "/opt/ffmpeg/lib"}):
            code, stdout, _ = self.run_main()
        self.assertEqual(code, 0, stdout)
        lines = stdout.splitlines()
        self.assertEqual(lines[:3], [
            "Beutl.FFmpegWorker exited with 2 (FFmpeg was not found), as expected.",
            "Beutl.CefWorker exited with 2 (CEF is not installed), as expected.",
            "Beutl.AgentToolkit.Mcp answered initialize: Fake 1.2, protocol 2025-06-18.",
        ])
        self.assertEqual(len(lines), 4)
        self.assertRegex(lines[3], r"^Beutl\.Agents\.Worker answered ping: Node\.js 26\.13\.1, PID \d+\.$")

    def test_worker_that_cannot_initialize_fails_with_its_output(self):
        code, stdout, stderr = self.run_main(worker="""
            print("[ffmpeg:Error] Failed to initialize FFmpeg: Could not load file or assembly 'FFmpeg.AutoGen'")
            print("::error::from the worker")
            raise SystemExit(4)
        """)
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.FFmpegWorker exited with 4 (FFmpeg initialization failed); "
                      "expected exit code 2 (FFmpeg was not found).\n", stdout)
        self.assertIn("\n    [ffmpeg:Error] Failed to initialize FFmpeg: Could not load file or assembly", stdout)
        # The helper's lines are indented, so none of them is read as a workflow command.
        self.assertIn("\n    ::error::from the worker\n", stdout)
        self.assertRegex(stderr, r"^1 of 4 helpers did not come up from \S+\.\n$")

    def test_worker_that_finds_ffmpeg_names_the_machine(self):
        code, stdout, _ = self.run_main(worker="raise SystemExit(3)")
        self.assertEqual(code, 1)
        self.assertIn("exited with 3 (it found FFmpeg on this machine", stdout)

    def test_crashed_worker_fails(self):
        code, stdout, _ = self.run_main(worker="import os; os.abort()")
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.FFmpegWorker was killed by SIGABRT; expected exit code 2", stdout)

    def test_hanging_worker_times_out(self):
        code, stdout, _ = self.run_main(worker="import time; time.sleep(30)", timeout=1)
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.FFmpegWorker did not exit within 1 s.", stdout)

    def test_cef_worker_that_cannot_start_fails_with_its_output(self):
        code, stdout, _ = self.run_main(cef="""
            print("[cef:Error] CEF did not start.")
            raise SystemExit(4)
        """)
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.CefWorker exited with 4 (CEF did not start); expected exit code 2 "
                      "(CEF is not installed).\n", stdout)
        self.assertIn("\n    [cef:Error] CEF did not start.", stdout)

    def test_cef_worker_that_finds_cef_in_an_empty_folder_fails(self):
        code, stdout, _ = self.run_main(cef="raise SystemExit(3)")
        self.assertEqual(code, 1)
        self.assertIn("exited with 3 (it found CEF and waited for a host)", stdout)

    def test_hanging_cef_worker_times_out(self):
        code, stdout, _ = self.run_main(cef="import time; time.sleep(30)", timeout=1)
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.CefWorker did not exit within 1 s.", stdout)

    def test_error_response_fails(self):
        code, stdout, _ = self.run_main(mcp=answering(
            'print(json.dumps({"jsonrpc": "2.0", "id": request["id"], '
            '"error": {"code": -32603, "message": "boom"}}), flush=True)'))
        self.assertEqual(code, 1)
        self.assertIn('::error::Beutl.AgentToolkit.Mcp answered initialize with an error: '
                      '{"jsonrpc": "2.0", "id": 1, "error": {"code": -32603, "message": "boom"}}', stdout)

    def test_result_without_server_info_fails(self):
        code, stdout, _ = self.run_main(mcp=answering(
            'print(json.dumps({"jsonrpc": "2.0", "id": request["id"], "result": {}}), flush=True)'))
        self.assertEqual(code, 1)
        self.assertIn("answered initialize without a protocolVersion and serverInfo result", stdout)

    def test_log_line_on_stdout_fails(self):
        for line in ("info: Microsoft.Hosting.Lifetime[0]", '{"Level": "Information", "Message": "Started"}'):
            # The log line comes before a valid answer, which must not hide it.
            code, stdout, _ = self.run_main(mcp=answering(f"print({line!r}, flush=True)", after=f"""
    print(json.dumps({{"jsonrpc": "2.0", "id": request["id"], "result": {{
        "protocolVersion": "2025-06-18", "serverInfo": {{"name": "Fake"}}}}}}), flush=True)
    sys.stdin.read()"""))
            self.assertEqual(code, 1)
            self.assertIn(f"::error::Beutl.AgentToolkit.Mcp wrote a line that is not JSON-RPC to stdout: {line}\n",
                          stdout)

    def test_log_line_after_the_answer_fails(self):
        response = ('print(json.dumps({"jsonrpc": "2.0", "id": request["id"], "result": {'
                    '"protocolVersion": "2025-06-18", "serverInfo": {"name": "Fake"}}}), flush=True)')
        code, stdout, _ = self.run_main(mcp=answering(
            response, after='sys.stdin.read(); print("info: Application is shutting down...", flush=True)'))
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.AgentToolkit.Mcp wrote a line that is not JSON-RPC to stdout: "
                      "info: Application is shutting down...\n", stdout)

    def test_answer_without_the_json_rpc_version_fails(self):
        code, stdout, _ = self.run_main(mcp=answering(
            'print(json.dumps({"id": request["id"], "result": {"protocolVersion": "2025-06-18", '
            '"serverInfo": {"name": "Fake"}}}), flush=True)'))
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.AgentToolkit.Mcp wrote a line that is not JSON-RPC to stdout: "
                      '{"id": 1, "result":', stdout)

    def test_host_that_crashes_before_answering_fails_with_its_stderr(self):
        code, stdout, _ = self.run_main(mcp="""
            import os, sys
            sys.stderr.write("Unhandled exception. System.IO.FileNotFoundException: ModelContextProtocol.Core\\n")
            sys.stderr.flush()
            os.abort()
        """)
        self.assertEqual(code, 1)
        self.assertIn("::error::Beutl.AgentToolkit.Mcp was killed by SIGABRT before it answered initialize.\n"
                      "    Unhandled exception. System.IO.FileNotFoundException: ModelContextProtocol.Core\n", stdout)

