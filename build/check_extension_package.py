#!/usr/bin/env python3
"""Build and pack a minimal extension against the packed Beutl SDK, as an author would, and check its package.

No other job consumes the packed SDK, so packaging mistakes reached authors only after a release (#1648, #2730).
"""

import argparse
import os
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ElementTree
import zipfile
from pathlib import Path
from xml.sax.saxutils import escape


NAME = "MinimalExtension"

# Packages that only run at build time; Beutl's installer cannot resolve them as dependencies.
BUILD_ONLY = {"beutl.engine.sourcegenerators"}

PROJECT = """<Project Sdk="Beutl.Extensibility.Sdk/{version}">
  <PropertyGroup>
    <Version>1.0.0</Version>
    <Authors>ci</Authors>
  </PropertyGroup>
</Project>
"""

# Resource comes from the source generator that the SDK references.
SOURCE = """using Beutl;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;

namespace MinimalExtension;

[Export]
public sealed class MinimalExtension : Extension;

public sealed partial class Dim : FilterEffect
{
    public Dim()
    {
        ScanProperties<Dim>();
    }

    public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(50f);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            context.Saturate(Amount / 100f);
        }
    }
}

internal static class Waits
{
    public static async Task YieldAsync() => await Task.Yield();
}
"""

# Without the SDK's runtime async, the compiler gives Waits.YieldAsync a state machine type named <YieldAsync>d__N.
STATE_MACHINE = b"<YieldAsync>d__"

NUGET_CONFIG = """<configuration>
  <packageSources>
    <clear />
    <add key="artifacts" value="{artifacts}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
"""


def check_package(nupkg, artifacts, version):
    """Returns the problems in the extension package at nupkg."""
    with zipfile.ZipFile(nupkg) as package:
        files = package.namelist()
        nuspec = ElementTree.fromstring(package.read(f"{NAME}.nuspec"))
        assemblies = [package.read(file) for file in files if file.startswith("lib/") and file.endswith(f"/{NAME}.dll")]
    dependencies = [
        (element.get("id"), element.get("version"))
        for element in nuspec.iter()
        if element.tag.rsplit("}", 1)[-1] == "dependency"
    ]
    packed = {path.name.lower() for path in Path(artifacts).glob("*.nupkg")}

