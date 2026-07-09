"""Tests for the opt-in deep C/C++ enhancement (graphify.cpp_deep).

These tests exercise the parts that do NOT require libclang to be installed:
the activation gate, ID alignment with the tree-sitter extractor, and compile-unit
discovery (compile_commands.json + .vcxproj + heuristic). The libclang-dependent
parse/macro/crossmod stages are covered by tests guarded with a skip when the
`clang` binding is unavailable.
"""
from __future__ import annotations

import json
from pathlib import Path

import pytest


# ── Gate + ID alignment (no libclang needed) ─────────────────────────────────


def test_gate_off_by_default(monkeypatch):
    monkeypatch.delenv("GRAPHIFY_CPP_DEEP", raising=False)
    import graphify.cpp_deep as cd
    assert cd.is_enabled() is False


def test_gate_on_with_env(monkeypatch):
    monkeypatch.setenv("GRAPHIFY_CPP_DEEP", "1")
    import graphify.cpp_deep as cd
    assert cd.is_enabled() is True


def test_id_alignment_with_tree_sitter():
    """cpp_deep IDs must be byte-identical to the tree-sitter extractor's IDs, else
    the two passes fragment a symbol into disconnected nodes."""
    from graphify.cpp_deep.usr_id import file_symbol_id, type_id, member_symbol_id
    from graphify.extractors.base import _file_stem, _make_id

    # Free function.
    ts = _make_id(_file_stem(Path("src/foo.h")), "do_work")
    assert file_symbol_id("src/foo.h", "do_work") == ts

    # Type + member.
    ts_type = _make_id(_file_stem(Path("src/Widget.hpp")), "Widget")
    deep_type = type_id("src/Widget.hpp", ["Widget"])
    assert deep_type == ts_type
    ts_member = _make_id(ts_type, "render")
    assert member_symbol_id(deep_type, "render") == ts_member


# ── compile_db discovery ─────────────────────────────────────────────────────


_VCXPROJ = """<?xml version="1.0" encoding="utf-8"?>
<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <PropertyGroup><TargetName>MyLib</TargetName></PropertyGroup>
  <ItemDefinitionGroup><ClCompile>
    <AdditionalIncludeDirectories>include;%(AdditionalIncludeDirectories)</AdditionalIncludeDirectories>
    <PreprocessorDefinitions>WIN32;MYLIB_EXPORTS;%(PreprocessorDefinitions)</PreprocessorDefinitions>
    <LanguageStandard>stdcpp17</LanguageStandard>
  </ClCompile></ItemDefinitionGroup>
  <ItemGroup>
    <ClCompile Include="src/foo.c" />
    <ClCompile Include="src/bar.cpp" />
  </ItemGroup>
</Project>
"""


def _make_project(tmp_path: Path) -> None:
    (tmp_path / "src").mkdir()
    (tmp_path / "include").mkdir()
    (tmp_path / "src" / "foo.c").write_text("int foo(){return 0;}")
    (tmp_path / "src" / "bar.cpp").write_text("int bar(){return 1;}")
    (tmp_path / "include" / "foo.h").write_text("int foo();")


def test_compile_units_from_vcxproj(tmp_path):
    from graphify.cpp_deep.compile_db import obtain_compile_units

    _make_project(tmp_path)
    (tmp_path / "MyLib.vcxproj").write_text(_VCXPROJ)

    units = obtain_compile_units(
        [tmp_path / "src" / "foo.c", tmp_path / "src" / "bar.cpp"], tmp_path
    )
    assert units, "vcxproj should yield units"
    assert all(u.module == "MyLib" for u in units)
    # Include dir, defines present.
    assert any(a.startswith("-I") and a.endswith("include") for u in units for a in u.args)
    assert any("MYLIB_EXPORTS" in a for u in units for a in u.args)
    # C file must NOT inherit -std=c++17.
    foo = next(u for u in units if u.path.name == "foo.c")
    assert not any(a.startswith("-std=c++") for a in foo.args)
    bar = next(u for u in units if u.path.name == "bar.cpp")
    assert any(a == "-std=c++17" for a in bar.args)


def test_compile_units_from_compile_commands(tmp_path):
    from graphify.cpp_deep.compile_db import obtain_compile_units

    _make_project(tmp_path)
    ccj = [
        {
            "directory": str(tmp_path),
            "file": "src/foo.c",
            "command": "clang -I include -DFOO=1 -std=c11 -c src/foo.c",
        }
    ]
    (tmp_path / "compile_commands.json").write_text(json.dumps(ccj))

    units = obtain_compile_units([tmp_path / "src" / "foo.c"], tmp_path)
    assert len(units) == 1
    args = units[0].args
    assert "-DFOO=1" in args
    assert "-std=c11" in args
    assert any(a == "-I" or a.startswith("-I") for a in args)


def test_heuristic_fallback_when_no_build_system(tmp_path):
    from graphify.cpp_deep.compile_db import obtain_compile_units

    _make_project(tmp_path)  # no vcxproj, no compile_commands.json
    units = obtain_compile_units(
        [tmp_path / "src" / "foo.c", tmp_path / "src" / "bar.cpp"], tmp_path
    )
    assert len(units) == 2
    # Header dir should be an include root.
    assert any("include" in a for u in units for a in u.args)
