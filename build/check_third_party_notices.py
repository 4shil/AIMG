"""Check the runtime NuGet dependency graph of each distributed executable against its notices."""
import fnmatch
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROJECTS = ("Beutl", "Beutl.FFmpegWorker", "Beutl.CefWorker", "Beutl.PackageTools.UI", "Beutl.ExceptionHandler",
            "Beutl.AgentToolkit.Mcp", "Beutl.Agents.Worker")


def runtime_packages(assets):
    packages = set()
    groups = assets["projectFileDependencyGroups"]
    rid_frameworks = {target.split("/")[0] for target in assets["targets"] if "/" in target}
    for target, libraries in assets["targets"].items():
        # A portable target can list native assets for Android and other platforms we never publish.
        # Prefer NuGet's RID-specific selections whenever the restore provides them.
        if target in rid_frameworks:
            continue
        framework = target.partition("/")[0]
        by_id = {key.split("/")[0].lower(): (key.split("/")[0], value) for key, value in libraries.items()}
        pending = [dep.split()[0].lower() for dep in groups[framework]]
        seen = set()
        while pending:
