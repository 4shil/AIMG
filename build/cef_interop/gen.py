#!/usr/bin/env python3
"""Generates the C# declarations of the CEF C API structs that the worker uses.

Input is clang's JSON AST of the CEF `include/capi` headers (see regenerate.sh); output is one C# file
holding `unsafe struct` declarations whose layout is the one clang computes for the platform it ran on.
Function pointers keep their full signature, so the call sites need no casts.
"""
import json
import re
import sys

ast_path, out_path, namespace = sys.argv[1], sys.argv[2], sys.argv[3]
roots = [r.strip() for r in open(sys.argv[4]).read().split() if r.strip()]
header = sys.argv[5] if len(sys.argv) > 5 else ""

ast = json.load(open(ast_path))

typedefs = {}      # name -> qualType
records = {}       # record tag name (e.g. _cef_app_t) -> list of (field name, qualType)
enums = set()      # enum tag names
typedef_to_record = {}  # typedef name -> record tag
record_to_typedef = {}  # record tag -> typedef name


def collect(node):
    for item in node.get("inner", []):
        kind = item.get("kind")
        if kind == "TypedefDecl":
            typedefs[item["name"]] = item["type"]["qualType"]
        elif kind == "RecordDecl" and item.get("completeDefinition") and "name" in item:
            fields = []
            for f in item.get("inner", []):
                if f.get("kind") == "FieldDecl":
                    fields.append((f["name"], f["type"]["qualType"]))
                elif f.get("kind") in ("RecordDecl", "EnumDecl"):
                    pass
            records[item["name"]] = fields
        elif kind == "EnumDecl" and "name" in item:
            enums.add(item["name"])


collect(ast)
def chase(name):
    seen = 0
    q = typedefs.get(name)
    while q is not None and seen < 20:
        m = re.match(r"^struct (\w+)$", q)
        if m:
            return m.group(1)
        q = typedefs.get(q)
        seen += 1
    return None


for name in typedefs:
    rec = chase(name)
    if rec:
        typedef_to_record[name] = rec
for name in roots:
    if name in typedef_to_record:
        record_to_typedef[typedef_to_record[name]] = name
for name, rec in typedef_to_record.items():
    record_to_typedef.setdefault(rec, name)

BUILTIN = {
    "void": "void",
    "char": "byte",
    "signed char": "sbyte",
    "unsigned char": "byte",
    "short": "short",
    "unsigned short": "ushort",
    "int": "int",
