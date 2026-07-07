"""Intermediate records produced by the libclang pass, consumed by macro/crossmod/merge.

These are plain dataclasses (no clang types leak out) so the downstream stages —
and the tests — never need libclang imported. Every symbol carries both its Clang
USR (translation-unit-independent identity, used to link a call to the exact
definition across TUs/DLLs) and its Graphify canonical ``node_id`` (aligned to the
tree-sitter extractor so the two passes reinforce instead of fragment).
"""
from __future__ import annotations

from dataclasses import dataclass, field


@dataclass
class SymbolRecord:
    """A defined or declared C/C++ symbol (function, method, class/struct)."""

    usr: str                      # Clang USR — stable cross-TU identity
    node_id: str                  # Graphify canonical id (tree-sitter-aligned)
    label: str
    kind: str                     # "function" | "method" | "class" | "struct" | "macro"
    source_file: str              # repo-relative posix path
    line: int
    module: str = ""              # owning DLL/exe/lib target
    is_definition: bool = False
    parent_id: str = ""           # container node id (file or class) for a `contains`/`method` edge
    parent_relation: str = "contains"


@dataclass
class CallRecord:
    """A resolved call site: caller symbol -> callee (by USR when known)."""

    caller_id: str
    callee_usr: str = ""          # USR of the callee definition when clang resolved it
    callee_name: str = ""         # fallback bare name when USR is unavailable
    source_file: str = ""
    line: int = 0
    via_macro: str = ""           # macro node_id if this call originated inside a macro expansion


@dataclass
class MacroRecord:
    """A macro definition and (optionally) what its expansions call."""

    node_id: str
    label: str
    source_file: str
    line: int
    is_function_like: bool = False
    module: str = ""
    file_id: str = ""             # baseline-aligned id of the defining file node


@dataclass
class MacroUse:
    """A macro expansion site inside a function body (caller uses macro)."""

    caller_id: str
    macro_name: str
    source_file: str
    line: int


@dataclass
class TUResult:
    """Everything extracted from one translation unit."""

    path: str
    module: str = ""
    symbols: list[SymbolRecord] = field(default_factory=list)
    calls: list[CallRecord] = field(default_factory=list)
    macros: list[MacroRecord] = field(default_factory=list)
    macro_uses: list[MacroUse] = field(default_factory=list)
    # usr -> node_id for every symbol seen (definitions preferred), for cross-TU linking.
    usr_to_id: dict[str, str] = field(default_factory=dict)
    diagnostics: list[str] = field(default_factory=list)
