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
    "unsigned int": "uint",
    "long": "nint",
    "unsigned long": "nuint",
    "long long": "long",
    "unsigned long long": "ulong",
    "float": "float",
    "double": "double",
    "size_t": "nuint",
    # The fixed-width types are named before their aliases are followed: a C library makes int64_t a long (glibc does), which is
    # nint here, and CEF's callbacks are written with long.
    "int64_t": "long",
    "uint64_t": "ulong",
    "char16_t": "char",
    "wchar_t": "int",
    "_Bool": "byte",
    "bool": "byte",
}


def resolve_chain(q):
    return q

def split_params(s):
    out, depth, cur = [], 0, ""
    for ch in s:
        if ch == "(":
            depth += 1
        elif ch == ")":
            depth -= 1
        if ch == "," and depth == 0:
            out.append(cur.strip())
            cur = ""
        else:
            cur += ch
    if cur.strip():
        out.append(cur.strip())
    return out


typed = set()       # structs whose pointers are typed in the output
by_value = set()    # structs embedded by value in a selected struct


def map_type(q, context, collect_only=False):
    q = q.strip()
    # A calling convention that the target has (__stdcall of CEF_CALLBACK on 32-bit Windows) is printed after the function type;
    # every callback is called with the one convention the 64-bit targets have.
    q = re.sub(r"\s*__attribute__\(\(.*?\)\)\s*$", "", q)
    m = re.match(r"^(.*?)\s*\(\*\)\s*\((.*)\)$", q)
    if m:
        ret = map_type(m.group(1), context, collect_only)
        params_s = m.group(2).strip()
        params = [] if params_s in ("", "void") else [map_type(p, context, collect_only) for p in split_params(params_s)]
        return "delegate* unmanaged[Cdecl]<" + ", ".join(params + [ret]) + ">"
    if re.search(r"\[\d*\]$", q):
        raise Exception(f"array type {q} in {context}")
    q = re.sub(r"\b(const|volatile|restrict)\b", "", q)
    q = re.sub(r"\s+", " ", q).strip()
    stars = 0
    while q.endswith("*"):
        stars += 1
        q = q[:-1].strip()
    base = q
    if base.startswith("struct "):
        kind, name = "struct", base[7:]
    elif base.startswith("enum "):
        kind, name = "enum", base[5:]
    elif base in BUILTIN:
        kind, name = "builtin", base
    elif base in typedefs:
        if base in typedef_to_record:
            kind, name = "struct", typedef_to_record[base]
