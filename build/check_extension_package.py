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
