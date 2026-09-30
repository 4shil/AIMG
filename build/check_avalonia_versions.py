"""Check that the Avalonia packages published as one release are pinned to one version."""
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PINS = "Directory.Packages.props"
# AvaloniaUI/Avalonia publishes these together. Avalonia.Desktop brings in the platform backends, and a backend
# from one release can fail to load next to the core of another: under Avalonia 12.2.1, Avalonia.Native 12.2.0
# threw TypeLoadException on the first paint. Dependabot's grouped update has left Avalonia.Desktop and
# Avalonia.Themes.Fluent a release behind more than once, and the headless UI tests never load a backend.
# Avalonia.Controls.DataGrid, ItemsRepeater and WebView have versions of their own and are not listed.
