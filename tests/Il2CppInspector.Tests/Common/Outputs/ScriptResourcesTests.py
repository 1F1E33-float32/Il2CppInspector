import ast
import contextlib
import itertools
import io
import json
import os
import shutil
import sys
from pathlib import Path
import tempfile
import time
import traceback
import types
import unittest
from unittest.mock import Mock, call, patch


ROOT = Path(__file__).resolve().parents[4]
SCRIPTS = ROOT / "src/Common/Il2CppInspector.Common/Outputs/ScriptResources"
BADADDR = (1 << 64) - 1
shared = (SCRIPTS / "shared_base.py").read_text(encoding="utf-8-sig")
processor = (ROOT / "src/Plugins/Shared/Morax/RuntimeCaches.py").read_text()
shared = shared.replace("        # %GAME_METADATA_PROCESSOR%", processor)
BASE = {}
exec(compile(shared, "shared_base.py", "exec"), BASE)


class Backend:
    def __init__(self, enabled, fake, boundaries_only=False):
        self.apply_structures = enabled
        self.supports_fake_string_segment = fake
        self.function_boundaries_only = boundaries_only
        self.calls = []

    def __getattr__(self, name):
        def record(*args):
            self.calls.append((name, args))
            if name == "create_fake_segment":
                return 0x8000
            if name == "write_string":
                return len(args[1]) + 1
        return record


def metadata(legacy=False):
    function = {
        "virtualAddress": "0x1000", "name": "method", "signature": "void method()",
        "dotNetSignature": "Method()", "group": "Assembly/Type",
    }
    field = {
        "virtualAddress": "0x2000", "name": "field", "type": "struct Type *",
        "dotNetType": "Type", "value": "value", "count": 2,
    }
    literal = {"name": "literal", "string": "text"}
    literal.update({"ordinal": 0} if legacy else {"virtualAddress": "0x3000"})
    result = {name: [function.copy()] for name in (
        "methodDefinitions", "constructedGenericMethods", "customAttributesGenerators",
        "methodInvokers", "functionMetadata", "apis",
    )}
    result.update({name: [field.copy()] for name in (
        "typeInfoPointers", "typeRefPointers", "typeMetadata", "arrayMetadata",
        "fields", "fieldRvas", "moraxRuntimeCaches",
    )})
    result["methodInfoPointers"] = [{**function, "methodAddress": "0x1010"}]
    result["functionAddresses"] = ["0x1000", "0x1010"]
    result["stringLiterals"] = [literal]
    return result


def target_classes(name, header_path="il2cpp.h", **globals):
    source = (SCRIPTS / "Targets" / f"{name}.py").read_text(encoding="utf-8-sig")
    tree = ast.parse(source.replace("%TYPE_HEADER_RELATIVE_PATH%", header_path))
    body = [ast.ImportFrom(module="__future__", names=[ast.alias(name="annotations")], level=0)]
    body += [node for node in tree.body if isinstance(node, ast.ClassDef) and node.name.endswith(("DisassemblerInterface", "StatusHandler"))]
    namespace = {**BASE, "itertools": itertools,
                 "ida_idaapi": types.SimpleNamespace(BADADDR=BADADDR), **globals}
    exec(compile(ast.fix_missing_locations(ast.Module(body=body, type_ignores=[])), name, "exec"), namespace)
    return namespace


class ProgressBar:
    def __init__(self, total=None, **options):
        self.total = total
        self.n = 0
        self.start_t = time.time()

    def reset(self, total):
        self.total, self.n = total, 0

    def set_description_str(self, *args, **kwargs):
        pass

    def set_postfix_str(self, *args, **kwargs):
        pass

    def refresh(self):
        pass

    def close(self):
        pass

    @staticmethod
    def format_interval(seconds):
        return str(int(seconds))

    @staticmethod
    def write(message, file):
        file.write(message + "\n")


def terminal_classes(**globals):
    tree = ast.parse((SCRIPTS / "IDA_terminal.py").read_text(encoding="utf-8"))
    stages = next(node.value for node in tree.body if isinstance(node, ast.Assign)
                  and any(isinstance(target, ast.Name) and target.id == "STAGES" for target in node.targets))
    tree.body = [node for node in tree.body if isinstance(node, (ast.FunctionDef, ast.ClassDef))
                 or isinstance(node, ast.Assign) and not any(isinstance(target, ast.Name) and target.id == "exit_code" for target in node.targets)]
    namespace = target_classes("IDA")
    namespace.update(time=time, sys=sys, shutil=shutil, Path=Path, json=json, os=os,
                     tqdm=ProgressBar, contextlib=contextlib, traceback=traceback,
                     ida_auto=Mock(), ida_ida=Mock(),
                     ida_segment=Mock(spec=["segment_info_t", "get_segment_info", "get_first_segment_ea",
                                            "get_next_segment_ea", "get_segment_name"]),
                     ida_loader=Mock(), print=lambda *args, **kwargs: None)
    namespace.update(globals)
    for index, (name, _) in enumerate(ast.literal_eval(stages), 1):
        setattr(namespace["ida_auto"], name, index)
    exec(compile(tree, "IDA_terminal.py", "exec"), namespace)
    return namespace


def analysis_module(**globals):
    namespace = terminal_classes(**globals)
    namespace.pop("print")
    return namespace


class ScriptResourcesTests(unittest.TestCase):
    def test_wasm_ida_addresses_and_exact_function_boundaries(self):
        loader, segments = Mock(), Mock()
        loader.get_fileregion_ea.side_effect = lambda offset: 0x8000 + offset
        segments.get_segment_ea_by_name.return_value = 0x20000
        segments.segment_info_t.return_value = types.SimpleNamespace(start_ea=0x20000, end_ea=0x30000)
        segments.get_segment_info.return_value = True
        ns = target_classes("IDA", ida_loader=loader, ida_segment=segments)
        backend = ns["IDADisassemblerInterface"](Mock())
        backend.function_boundaries_only = True
        backend.define_function = Mock()
        context = ns["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"]))
        context.process_metadata({
            "wasmCodeAddressBase": "0x100000000",
            "functionAddresses": ["0x100000080", "0x0", "0x100000040"],
            "functionEndAddresses": {"0x100000040": "0x100000043", "0x100000080": "0x100000089"},
        })
        self.assertEqual(backend.define_function.call_args_list, [call(0x8040, 0x8043), call(0x8080, 0x8089)])
        self.assertEqual(context.parse_address({"virtualAddress": "0x400"}), 0x20400)
        self.assertEqual(context.from_hex("0x0"), 0)
        self.assertEqual(loader.get_fileregion_ea.call_args_list, [call(0x40), call(0x80)])
        loader.get_fileregion_ea.side_effect = None
        loader.get_fileregion_ea.return_value = BADADDR
        with self.assertRaisesRegex(ValueError, "code offset"):
            context.from_hex("0x100000100")
        with self.assertRaisesRegex(ValueError, "linear-memory"):
            context.from_hex("0x10000")
        segments.get_segment_ea_by_name.return_value = BADADDR
        with self.assertRaisesRegex(ValueError, "linmem"):
            context.from_hex("0x400")

    def test_terminal_resume_at_every_item_preserves_metadata_and_utf8_offsets(self):
        ns = terminal_classes()
        for legacy, fake, enabled, boundaries_only in (
            (False, True, True, False), (False, False, True, False),
            (True, True, True, False), (True, False, False, False),
            (False, True, True, True),
        ):
            data = metadata(legacy)
            for key in data:
                data[key] = data[key] * 2
            if not legacy:
                data["stringLiterals"][0] = {**data["stringLiterals"][0], "string": "测试"}

            def make_backend():
                backend = Backend(enabled, fake, boundaries_only)
                def write_string(address, value):
                    backend.calls.append(("write_string", (address, value)))
                    return len(value.encode("utf-8")) + 1
                backend.write_string = write_string
                return backend

            counter, backend = ns["CountingStatusHandler"](), make_backend()
            ns["CountingScriptContext"](backend, counter).process_metadata(data)
            self.assertEqual(backend.calls, [], "Counting must not modify the database")
            total = sum(count for _, count in counter.plan)

            def execute(backend, resume=None, stop=None):
                status = ns["TerminalStatusHandler"](io.StringIO(), resume)
                status.keys = None
                status.initialize()
                status.set_plan(counter.plan)
                update = status.update_progress
                def advance(progress=1):
                    update(progress)
                    if status.total_bar.n == stop:
                        raise ns["ImportCancelled"]()
                status.update_progress = advance
                context = ns["TerminalScriptContext"](backend, status)
                if stop is None:
                    context.process_metadata(data)
                    self.assertEqual(status.total_bar.n, total)
                else:
                    with self.assertRaises(ns["ImportCancelled"]):
                        context.process_metadata(data)
                status.shutdown()
                return status

            baseline = make_backend()
            execute(baseline)
            # Cache/segment setup is intentionally repeated on resuming a partial stage.
            def operations(backend):
                return [entry for entry in backend.calls if entry[0] not in ("cache_function_types", "create_fake_segment")]
            for stop in range(1, total + 1):
                with self.subTest(legacy=legacy, fake=fake, enabled=enabled, boundaries_only=boundaries_only, stop=stop):
                    backend = make_backend()
                    paused = execute(backend, stop=stop)
                    execute(backend, (paused.stage, paused.index))
                    self.assertEqual(operations(backend), operations(baseline))

    def test_terminal_completed_header_is_skipped_without_double_counting(self):
        ns = terminal_classes()
        status = ns["TerminalStatusHandler"](io.StringIO(), (0, 1))
        status.keys = None
        status.initialize()
        backend = ns["TerminalDisassemblerInterface"](status)
        status.update_step("Processing Types", 1)
        with patch.object(ns["IDADisassemblerInterface"], "import_type_definitions") as parse:
            backend.import_type_definitions()
        status.update_progress()
        parse.assert_not_called()
        self.assertEqual((status.index, status.total_bar.n), (1, 1))
        status.shutdown()

    def test_terminal_q_consumes_extended_keys_and_raises_without_enter(self):
        ns = terminal_classes()
        status = ns["TerminalStatusHandler"](io.StringIO())
        status.keys.console = Mock()
        status.keys.console.kbhit.side_effect = [True, True]
        status.keys.console.getwch.side_effect = [chr(224), "K", "Q"]
        with self.assertRaises(ns["ImportCancelled"]):
            status.check_cancelled()
        self.assertEqual(status.keys.console.getwch.call_count, 3)

    def test_terminal_checkpoint_saves_database_before_json_and_resumes_directly(self):
        auto = Mock(spec=["enable_auto"])
        auto.enable_auto.return_value = True
        ida = Mock(IDB_COMPRESSED=2, spec=["IDB_COMPRESSED", "inf_set_pack_mode"])
        ida.inf_set_pack_mode.return_value = 1
        database_flags = dict.fromkeys((1, 2, 4, 8), True)
        loader = Mock(DBFL_KILL=1, DBFL_COMP=2, DBFL_BAK=4, DBFL_TEMP=8, PATH_TYPE_IDB=1,
                      spec=["DBFL_KILL", "DBFL_COMP", "DBFL_BAK", "DBFL_TEMP", "PATH_TYPE_IDB",
                            "get_path", "save_database", "is_database_flag", "set_database_flag"])
        loader.is_database_flag.side_effect = database_flags.__getitem__
        loader.set_database_flag.side_effect = database_flags.__setitem__
        segment = Mock()
        segment.get_segm_qty.return_value = 1
        ns = terminal_classes(ida_auto=auto, ida_ida=ida, ida_loader=loader, ida_segment=segment)
        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / "il2cpp_t.progress.json"
            database = Path(directory) / "test.i64"
            checkpoint.write_text("previous")
            ns["ida_loader"].get_path.return_value = str(database)
            def save(*args):
                self.assertEqual(checkpoint.read_text(), "previous")
                self.assertEqual(args, (str(database), 0))
                self.assertFalse(any(database_flags.values()), "Live saves must disable backups and preserve open components")
                self.assertEqual(auto.enable_auto.call_args, call(False))
                self.assertEqual(ida.inf_set_pack_mode.call_args, call(2))
                return True
            ns["ida_loader"].save_database.side_effect = save
            # Pausing while replaying skipped stages must retain the later resume pointer.
            status = types.SimpleNamespace(stage=1, index=2, resume_stage=5, resume_index=7)
            self.assertTrue(ns["_save_checkpoint"](checkpoint, status))
            self.assertTrue(all(database_flags.values()))
            self.assertEqual(auto.enable_auto.call_args_list, [call(False), call(True)])
            self.assertEqual(ida.inf_set_pack_mode.call_args_list, [call(2), call(1)])

            record = json.loads(checkpoint.read_text())
            self.assertEqual(record, {"stage": 5, "index": 7})
            self.assertEqual(ns["_load_checkpoint"](checkpoint), (5, 7))
            ns["ida_loader"].save_database.side_effect = None
            moved_database = database.with_name("renamed.i64")
            loader.get_path.return_value = str(moved_database)
            loader.save_database.return_value = True
            self.assertTrue(ns["_save_checkpoint"](checkpoint, status))
            loader.save_database.assert_called_with(str(moved_database), 0)
            ns["ida_loader"].save_database.return_value = False
            before = checkpoint.read_bytes()
            auto.reset_mock()
            ida.reset_mock()
            self.assertFalse(ns["_save_checkpoint"](checkpoint, status))
            self.assertEqual(checkpoint.read_bytes(), before)
            self.assertEqual(auto.enable_auto.call_args_list, [call(False), call(True)])
            self.assertEqual(ida.inf_set_pack_mode.call_args_list, [call(2), call(1)])

            ns["ida_loader"].save_database.side_effect = OSError("Cannot write database")
            auto.reset_mock()
            ida.reset_mock()
            with self.assertRaisesRegex(OSError, "Cannot write database"):
                ns["_save_checkpoint"](checkpoint, status)
            self.assertEqual(checkpoint.read_bytes(), before)
            self.assertEqual(auto.enable_auto.call_args_list, [call(False), call(True)])
            self.assertEqual(ida.inf_set_pack_mode.call_args_list, [call(2), call(1)])

            # An empty database must never overwrite the destination or checkpoint.
            ns["ida_loader"].save_database.reset_mock()
            auto.reset_mock()
            segment.get_segm_qty.return_value = 0
            with self.assertRaisesRegex(ValueError, "empty database"):
                ns["_save_checkpoint"](checkpoint, status)
            self.assertEqual(checkpoint.read_bytes(), before)
            ns["ida_loader"].save_database.assert_not_called()
            auto.enable_auto.assert_not_called()

    def test_terminal_load_checkpoint_accepts_legacy_and_minimal_files_without_validation(self):
        ns = terminal_classes()
        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / "il2cpp_t.progress.json"
            self.assertIsNone(ns["_load_checkpoint"](checkpoint))
            legacy = dict(
                version=99,
                identity=dict(
                    database="other.i64",
                    input_sha256="deadbeef",
                    imagebase=0x1000,
                    script_sha256="changed",
                    metadata=dict(path="old.json", size=1, mtime_ns=2),
                    header=dict(path="old.h", size=3, mtime_ns=4),
                    settings=dict(apply_structures=False),
                ),
                commit="unmatched-marker",
                stage=3,
                index=2,
            )
            checkpoint.write_text(json.dumps(legacy))
            self.assertEqual(ns["_load_checkpoint"](checkpoint), (3, 2))
            checkpoint.write_text(json.dumps(dict(stage=4, index=9)))
            self.assertEqual(ns["_load_checkpoint"](checkpoint), (4, 9))
            for invalid in (dict(stage=-1, index=0), dict(stage=0, index=-1), dict(stage=True, index=0)):
                with self.subTest(invalid=invalid):
                    checkpoint.write_text(json.dumps(invalid))
                    with self.assertRaisesRegex(ValueError, "Invalid checkpoint position"):
                        ns["_load_checkpoint"](checkpoint)

    def test_terminal_q_unwinds_import_before_exit_and_failed_save_keeps_database_open(self):
        import sys
        for saved in (True, False):
            with self.subTest(saved=saved), tempfile.TemporaryDirectory() as directory:
                events = []
                out = io.StringIO()
                segment = Mock()
                segment.get_segm_qty.return_value = 1
                ns = terminal_classes(ida_pro=Mock(), ida_segment=segment)
                ns["__file__"] = str(Path(directory) / "il2cpp_t.py")
                Path(directory, "%JSON_METADATA_RELATIVE_PATH%").write_text(json.dumps({"addressMap": metadata()}))
                status = ns["TerminalStatusHandler"](out)
                def cancel():
                    if status.stage == 1 and status.index == 1:
                        raise ns["ImportCancelled"]("Paused by q.")
                status.check_cancelled = cancel
                backend = Backend(False, False)
                backend.get_script_directory = lambda: directory
                backend.on_start = lambda: events.append("start")
                backend.on_finish = lambda: events.append("finish")
                ns.update(_pick_stream=lambda: out, TerminalStatusHandler=lambda out: status,
                          TerminalDisassemblerInterface=lambda status: backend,
                          _load_checkpoint=lambda *args: None)
                def save(*args):
                    self.assertEqual(events, ["start", "finish"])
                    self.assertEqual((status.stage, status.index), (1, 1))
                    events.append("save")
                    return saved
                ns["_save_checkpoint"] = save
                ns["run_analysis"] = Mock(side_effect=AssertionError("Analysis must not run after a partial import"))
                stdout, stderr = sys.stdout, sys.stderr
                def exit_ida(code):
                    self.assertIs(sys.stdout, stdout)
                    self.assertIs(sys.stderr, stderr)
                    self.assertEqual(events, ["start", "finish", "save"])
                    self.assertEqual(code, 0)
                ns["ida_pro"].qexit.side_effect = exit_ida
                # Execute the generated entry point, including the SDK shutdown call.
                entry = ast.parse((SCRIPTS / "IDA_terminal.py").read_text())
                entry.body = entry.body[-2:]
                exec(compile(entry, "IDA_terminal.py", "exec"), ns)
                self.assertEqual(backend.calls, [
                    ("define_function", (0x1000, 0x1010)),
                    ("define_function", (0x1010, None)),
                    ("set_function_name", (0x1000, "method")),
                    ("set_function_comment", (0x1000, "Method()")),
                    ("add_function_to_group", (0x1000, "Assembly/Type")),
                ])
                ns["run_analysis"].assert_not_called()
                if saved:
                    ns["ida_pro"].qexit.assert_called_once_with(0)
                else:
                    ns["ida_pro"].qexit.assert_not_called()

    def test_analysis_completion_pause_and_error_restore_auto_and_filter_before_every_step(self):
        for outcome in ("done", "paused", "error"):
            for enabled in (False, True):
                with self.subTest(outcome=outcome, enabled=enabled):
                    ns = analysis_module()
                    auto = ns["ida_auto"]
                    auto.enable_auto.return_value = enabled
                    events = []
                    auto.auto_make_step.side_effect = lambda *args: events.append("step") or len(events) < 6
                    ns["excluded_ranges"] = Mock(return_value=[(0x1000, 0x1100)])
                    ns["filter_queues"] = lambda ranges: events.append(("filter", ranges))
                    progress = Mock()
                    ns["AnalysisProgress"] = Mock(return_value=progress)
                    ns["time"] = Mock()
                    ns["time"].monotonic.side_effect = itertools.count()
                    check = Mock()
                    if outcome == "paused":
                        check.side_effect = [None, ns["ImportCancelled"]()]
                    elif outcome == "error":
                        auto.auto_make_step.side_effect = RuntimeError("analysis failed")
                    out = io.StringIO()
                    self.assertEqual(ns["run_analysis"](out, check), (outcome, int(outcome == "error")))
                    self.assertEqual(auto.enable_auto.call_args_list, [call(True), call(enabled)])
                    ns["excluded_ranges"].assert_called_once_with({".upx0", ".tvm0"}, out)
                    progress.close.assert_called_once_with(outcome, 2 if outcome == "done" else int(outcome == "paused"))
                    if outcome == "done":
                        self.assertEqual(events, [("filter", [(0x1000, 0x1100)]), "step"] * 3)
                    if outcome == "error":
                        self.assertIn("analysis failed", out.getvalue())

    def test_analysis_filter_preserves_signature_queue_and_matches_exact_section_names(self):
        ns = analysis_module()
        segments = ns["ida_segment"]
        first = types.SimpleNamespace(start_ea=0, end_ea=0x100)
        segments.segment_info_t.return_value = first
        segments.get_first_segment_ea.return_value = 0
        segments.get_next_segment_ea.side_effect = [0x2000, BADADDR]
        segments.get_segment_name.side_effect = [".upx0", ".TVM0"]
        segments.get_segment_info.return_value = True
        out = io.StringIO()
        ranges = ns["excluded_ranges"]({".upx0", ".tvm0"}, out)
        self.assertEqual(ranges, [(0, 0x100)])
        segments.get_segment_info.assert_called_once_with(first, 0)
        self.assertEqual(segments.get_next_segment_ea.call_args_list, [call(0), call(0x2000)])
        self.assertIn("Section not found (exact name required): .tvm0", out.getvalue())
        ns["filter_queues"](ranges)
        auto = ns["ida_auto"]
        self.assertEqual(auto.auto_unmark.call_args_list,
                         [call(0, 0x100, kind) for kind in ns["BY_TYPE"] if kind != auto.AU_CHLB])

    def test_analysis_exclusions_handle_empty_database(self):
        ns = analysis_module()
        segments = ns["ida_segment"]
        segments.get_first_segment_ea.return_value = BADADDR
        self.assertEqual(ns["excluded_ranges"]({".upx0"}, io.StringIO()), [])
        segments.get_segment_name.assert_not_called()
        segments.get_segment_info.assert_not_called()
        segments.get_next_segment_ea.assert_not_called()

    def test_analysis_address_rejects_unmapped_and_invalid_addresses(self):
        ns = analysis_module()
        segments, auto = ns["ida_segment"], ns["ida_auto"]
        display = types.SimpleNamespace(type=auto.AU_CODE, ea=0x1000)
        segments.get_segment_info.return_value = False
        self.assertIsNone(ns["analysis_ea"](display))
        segments.get_segment_info.assert_called_once_with(segments.segment_info_t.return_value, 0x1000)
        segments.get_segment_info.reset_mock()
        for display.ea in (-1, BADADDR):
            self.assertIsNone(ns["analysis_ea"](display))
        segments.get_segment_info.assert_not_called()

    def test_analysis_progress_uses_linear_addresses_and_excludes_signature_indexes(self):
        ns = analysis_module()
        ida, auto, segments = ns["ida_ida"], ns["ida_auto"], ns["ida_segment"]
        base = 0x140000000
        ida.inf_get_min_ea.return_value = base
        ida.inf_get_max_ea.return_value = base + 0x1000
        segments.segment_info_t.return_value = types.SimpleNamespace(start_ea=base, end_ea=base + 0x1000)
        segments.get_segment_info.return_value = True
        progress = ns["AnalysisProgress"](io.StringIO())
        display = types.SimpleNamespace(type=auto.AU_USED, ea=base + 0x800)
        progress.refresh(display, 1)
        self.assertEqual((progress.ea, progress.address_bar.n), (base + 0x800, 0x800))
        display.ea = base + 0x100
        progress.refresh(display, 2)
        self.assertEqual(progress.address_bar.n, 0x100)
        segments.get_segment_info.reset_mock()
        display.type, display.ea = auto.AU_CHLB, 0
        progress.refresh(display, 3)
        self.assertIsNone(progress.ea)
        self.assertEqual(progress.address_bar.n, 0)
        segments.get_segment_info.assert_not_called()
        progress.close("paused", 3)
        self.assertLess(progress.stage_bar.n, ns["N"])
        progress.close("done", 3)
        self.assertEqual(progress.stage_bar.n, ns["N"])

    def test_terminal_analysis_runs_after_import_cleanup_and_before_save_including_resume(self):
        for outcome in ("done", "paused", "error", "setup-error", "setup-paused"):
            for resume in (False, True):
                with self.subTest(outcome=outcome, resume=resume), tempfile.TemporaryDirectory() as directory:
                    events = []
                    out = io.StringIO()
                    segment = Mock()
                    segment.get_segm_qty.return_value = 1
                    ns = terminal_classes(ida_segment=segment, ida_pro=Mock())
                    ns["__file__"] = str(Path(directory) / "il2cpp_t.py")
                    Path(directory, "%JSON_METADATA_RELATIVE_PATH%").write_text(json.dumps({"addressMap": metadata()}))
                    backend = Backend(False, False)
                    counter = ns["CountingStatusHandler"]()
                    ns["CountingScriptContext"](backend, counter).process_metadata(metadata())
                    completed_stage = len(counter.plan)
                    status = ns["TerminalStatusHandler"](out)
                    status.keys = None
                    backend.get_script_directory = lambda: directory
                    backend.on_start = lambda: events.append("start")
                    backend.on_finish = lambda: events.append("finish")
                    shutdown = status.shutdown
                    def close_import():
                        shutdown()
                        events.append("progress-closed")
                    status.shutdown = close_import
                    def analyze(stream, check):
                        self.assertIs(stream, out)
                        self.assertEqual(check, status.check_cancelled)
                        self.assertEqual(events, ["start", "finish", "progress-closed"])
                        self.assertEqual((status.stage, status.index), (completed_stage, 0))
                        if resume:
                            self.assertEqual(backend.calls, [])
                        else:
                            self.assertTrue(backend.calls)
                        events.append("analysis")
                        if outcome == "setup-paused":
                            raise KeyboardInterrupt()
                        if outcome == "setup-error":
                            raise RuntimeError("analysis setup failed")
                        return outcome, int(outcome == "error")
                    def save(*args):
                        self.assertEqual(events[-1], "analysis")
                        events.append("save")
                        self.assertEqual((status.stage, status.index), (completed_stage, 0))
                        return True
                    ns.update(_pick_stream=lambda: out, TerminalStatusHandler=lambda out: status,
                              TerminalDisassemblerInterface=lambda status: backend,
                              _load_checkpoint=lambda *args: (completed_stage, 0) if resume else None,
                              run_analysis=analyze, _save_checkpoint=save)
                    self.assertEqual(ns["run_terminal"](), int(outcome in ("error", "setup-error")))
                    self.assertEqual(events, ["start", "finish", "progress-closed", "analysis", "save"])

    def test_terminal_empty_database_is_rejected_before_import_or_save(self):
        segment = Mock()
        segment.get_segm_qty.return_value = 0
        ns = terminal_classes(ida_segment=segment, ida_pro=Mock())
        ns["__file__"] = "il2cpp_t.py"
        out = io.StringIO()
        ns["_pick_stream"] = lambda: out
        ns["_save_checkpoint"] = Mock()
        with patch.object(ns["TerminalDisassemblerInterface"], "on_start") as start:
            self.assertIsNone(ns["run_terminal"]())
        self.assertIn("empty database", out.getvalue())
        start.assert_not_called()
        ns["_save_checkpoint"].assert_not_called()
        ns["ida_pro"].qexit.assert_not_called()

    def test_function_boundaries_only_skips_all_annotations_and_plugin_metadata(self):
        for enabled, fake, legacy in itertools.product((False, True), repeat=3):
            with self.subTest(enabled=enabled, fake=fake, legacy=legacy):
                backend = Backend(enabled, fake, boundaries_only=True)
                status = Mock(spec=BASE["BaseStatusHandler"])
                data = metadata(legacy)
                data["functionAddresses"] = ["0x1010", "0x0000", "0x1000"]
                BASE["ScriptContext"](backend, status).process_metadata(data)
                self.assertEqual(backend.calls, [
                    ("define_function", (0x1000, 0x1010)),
                    ("define_function", (0x1010, None)),
                ])
                status.update_step.assert_called_once_with("Processing function boundaries", 3)
                self.assertEqual(status.update_progress.call_count, 3)

        backend = Backend(True, True, boundaries_only=True)
        BASE["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"])).process_metadata({"functionAddresses": []})
        self.assertEqual(backend.calls, [])

    def test_ida_function_boundaries_only_creates_functions_with_pdata_without_importing_types(self):
        ida = Mock(INFFL_AUTO=1)
        ida.inf_get_genflags.return_value = 3
        typeinfo, clang, segment, functions = Mock(), Mock(), Mock(), Mock()
        segment.get_segment_ea_by_name.return_value = 0
        namespace = target_classes("IDA", ida_ida=ida, ida_typeinf=typeinfo, ida_srclang=clang,
                                   ida_segment=segment, ida_funcs=functions, ida_bytes=Mock(), ida_ua=Mock(),
                                   IDACLANG_AVAILABLE=True, FOLDERS_AVAILABLE=True)
        backend = namespace["IDADisassemblerInterface"](Mock(spec=BASE["BaseStatusHandler"]))
        backend.function_boundaries_only = True
        backend.on_start()
        typeinfo.del_til.assert_not_called()
        typeinfo.idc_parse_types.assert_not_called()
        clang.parse_decls_with_parser.assert_not_called()
        backend.define_function(0x1000, 0x1010)
        functions.add_func.assert_called_once_with(0x1000, 0x1010)
        backend.on_finish()
        self.assertEqual(ida.inf_set_genflags.call_args_list, [call(2), call(3)])

    def test_ida_function_comments_resolve_function_start_and_skip_missing_functions(self):
        for start in (0, 0x1000, BADADDR):
            with self.subTest(start=start):
                functions = Mock(spec=["get_func_start", "set_func_cmt_ea"])
                functions.get_func_start.return_value = start
                ns = target_classes("IDA", ida_funcs=functions)
                backend = ns["IDADisassemblerInterface"](Mock())
                backend.set_function_comment(0x1010, "Function signature")
                functions.get_func_start.assert_called_once_with(0x1010)
                if start == BADADDR:
                    functions.set_func_cmt_ea.assert_not_called()
                else:
                    functions.set_func_cmt_ea.assert_called_once_with(start, "Function signature", True)

    def test_ida_pdata_lookup_handles_address_zero_and_missing_segments(self):
        for address in (0, BADADDR):
            with self.subTest(address=address):
                ida = Mock(INFFL_AUTO=1, DEMNAM_GCC3=1, DEMNAM_NAME=2)
                ida.inf_get_genflags.return_value = 1
                segment = Mock(spec=["get_segment_ea_by_name"])
                segment.get_segment_ea_by_name.return_value = address
                functions = Mock(spec=["add_func"])
                ns = target_classes("IDA", ida_ida=ida, ida_segment=segment,
                                    ida_funcs=functions, ida_bytes=Mock(), ida_ua=Mock(),
                                    FOLDERS_AVAILABLE=False)
                backend = ns["IDADisassemblerInterface"](Mock())
                backend.apply_structures = False
                backend.on_start()
                backend.define_function(0x1000, 0x1010)
                segment.get_segment_ea_by_name.assert_called_once_with(".pdata")
                if address == BADADDR:
                    functions.add_func.assert_called_once_with(0x1000, 0x1010)
                else:
                    functions.add_func.assert_not_called()

    def test_terminal_string_segment_creation_and_resume_use_address_api(self):
        for is_32_bit in (False, True):
            with self.subTest(is_32_bit=is_32_bit):
                info = Mock(spec=["start_ea", "end_ea", "set_perm"])
                info.start_ea, info.end_ea = 0x8000, 0x8100
                segment = Mock(spec=["get_segment_ea_by_name", "segment_info_t",
                                     "get_segment_info", "add_segm", "set_segment_addressing",
                                     "set_segment_info", "SEGPERM_READ"], SEGPERM_READ=4)
                segment.segment_info_t.return_value = info
                segment.get_segment_info.return_value = True
                segment.get_segment_ea_by_name.return_value = BADADDR
                ida = Mock()
                ida.inf_get_max_ea.return_value = 0x8000
                ns = terminal_classes(ida_ida=ida, ida_segment=segment)
                backend = ns["TerminalDisassemblerInterface"](Mock())
                backend._is_32_bit = is_32_bit
                self.assertEqual(backend.create_fake_segment(".strings", 0x100), 0x8000)
                segment.add_segm.assert_called_once_with(0, 0x8000, 0x8100, ".strings", "DATA")
                segment.set_segment_addressing.assert_called_once_with(0x8000, 1 if is_32_bit else 2)
                info.set_perm.assert_called_once_with(4)
                segment.set_segment_info.assert_called_once_with(info)
                segment.get_segment_ea_by_name.return_value = 0x8000
                self.assertEqual(backend.create_fake_segment(".strings", 0x100), 0x8000)
                self.assertEqual(segment.add_segm.call_count, 1)
                with self.assertRaisesRegex(ValueError, "smaller"):
                    backend.create_fake_segment(".strings", 0x101)
                segment.get_segment_info.return_value = False
                with self.assertRaisesRegex(RuntimeError, "existing string segment"):
                    backend.create_fake_segment(".strings", 0x100)

    def test_method_info_without_method_body_preserves_annotations_and_skips_reference(self):
        for enabled, method_address in itertools.product((False, True), (None, "0x00000000", "0x1010")):
            with self.subTest(enabled=enabled, method_address=method_address):
                backend = Backend(enabled, False)
                context = BASE["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"]))
                definition = {
                    "virtualAddress": "0x2000", "name": "MethodInfo_Publish",
                    "dotNetSignature": "Void Publish[CompleteMessage](CompleteMessage)",
                }
                if method_address is not None:
                    definition["methodAddress"] = method_address
                context.define_il_method_info(definition)
                self.assertIn(("set_data_name", (0x2000, definition["name"])), backend.calls)
                self.assertIn(("set_data_comment", (0x2000, definition["dotNetSignature"])), backend.calls)
                self.assertEqual(("set_data_type", (0x2000, "struct MethodInfo *")) in backend.calls, enabled)
                references = [args for name, args in backend.calls if name == "add_cross_reference"]
                self.assertEqual(references, [(0x1010, 0x2000)] if method_address == "0x1010" else [])

    def test_native_fields_with_null_managed_types_preserve_names_and_types(self):
        for enabled in (False, True):
            with self.subTest(enabled=enabled):
                backend = Backend(enabled, False)
                context = BASE["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"]))
                native = {"virtualAddress": "0x4000", "name": "NativeString_Tick", "type": "char *", "dotNetType": None}
                context.define_field_from_json(native)
                self.assertIn(("set_data_name", (0x4000, "NativeString_Tick")), backend.calls)
                self.assertEqual(("set_data_type", (0x4000, "char *")) in backend.calls, enabled)
                self.assertNotIn("set_data_comment", {name for name, _ in backend.calls})
                context.define_field_from_json(metadata()["typeInfoPointers"][0])
                self.assertIn(("set_data_comment", (0x2000, "Type")), backend.calls)

    def test_morax_native_caches_continue_to_type_references(self):
        processor = (ROOT / "src/Plugins/Shared/Morax/RuntimeCaches.py").read_text()
        source = (SCRIPTS / "shared_base.py").read_text(encoding="utf-8-sig")
        namespace = {}
        exec(compile(source.replace("        # %GAME_METADATA_PROCESSOR%", processor), "morax.py", "exec"), namespace)
        for enabled in (False, True):
            with self.subTest(enabled=enabled):
                data = metadata()
                data["moraxNativeStrings"] = [{"virtualAddress": "0x4000", "name": "NativeString_Tick", "type": "char *", "dotNetType": None, "length": 4, "value": "Tick"}]
                data["moraxEmptyArrays"] = [{"virtualAddress": "0x5000", "name": "EmptyArray_Int32", "type": "struct Int32__Array *", "dotNetType": "System.Int32[]", "length": 0, "subtype": 0}]
                data["typeRefPointers"][0].update(virtualAddress="0x6000", name="FollowingTypeRef")
                backend = Backend(enabled, False)
                namespace["ScriptContext"](backend, Mock(spec=namespace["BaseStatusHandler"])).process_metadata(data)
                names = [args for name, args in backend.calls if name == "set_data_name"]
                self.assertLess(names.index((0x5000, "EmptyArray_Int32")), names.index((0x4000, "NativeString_Tick")))
                self.assertLess(names.index((0x4000, "NativeString_Tick")), names.index((0x6000, "FollowingTypeRef")))
                self.assertIn(("set_data_comment", (0x5000, "System.Int32[]")), backend.calls)

    def test_empty_debug_symbol_arrays_preserve_data_application(self):
        data = metadata()
        for key in ("methodDefinitions", "constructedGenericMethods", "customAttributesGenerators", "methodInvokers", "functionAddresses", "functionMetadata", "apis"):
            data[key] = []
        for fake in (False, True):
            with self.subTest(fake=fake):
                backend = Backend(True, fake)
                context = BASE["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"]))
                context.process_metadata(data)
                calls = {name for name, _ in backend.calls}
                self.assertFalse(calls & {"define_function", "set_function_name", "set_function_type", "set_function_comment"})
                self.assertTrue({"set_data_name", "set_data_comment", "add_cross_reference", "set_data_type", "define_data_array"} <= calls)

    def test_generated_target_templates_compile(self):
        for path in (SCRIPTS / "Targets").glob("*.py"):
            with self.subTest(target=path.stem):
                compile(shared + "\n" + path.read_text(encoding="utf-8-sig"), path.name, "exec")

    def test_disabled_types_preserve_annotations_in_all_string_modes(self):
        typed = {"set_data_type", "set_function_type", "cache_function_types", "define_data_array", "import_c_typedef"}
        for legacy, fake in itertools.product((False, True), repeat=2):
            with self.subTest(legacy=legacy, fake=fake):
                backend = Backend(False, fake)
                BASE["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"])).process_metadata(metadata(legacy))
                calls = {name for name, _ in backend.calls}
                self.assertFalse(calls & typed)
                self.assertTrue({"define_function", "set_function_name", "set_function_comment", "set_data_name", "set_data_comment", "add_cross_reference"} <= calls)

    def test_enabled_types_and_incomplete_signatures(self):
        backend = Backend(True, False)
        backend.import_type_header = False
        context = BASE["ScriptContext"](backend, Mock(spec=BASE["BaseStatusHandler"]))
        context.process_metadata(metadata())
        calls = {name for name, _ in backend.calls}
        self.assertTrue({"set_data_type", "set_function_type", "cache_function_types", "define_data_array"} <= calls)
        self.assertTrue({"define_function", "set_function_name", "set_function_comment", "add_cross_reference"} <= calls)
        backend.calls.clear()
        context.define_il_method({**metadata()["methodDefinitions"][0], "signatureComplete": False})
        self.assertNotIn("set_function_type", {name for name, _ in backend.calls})
        context.process_metadata(metadata(legacy=True))
        self.assertIn("import_c_typedef", {name for name, _ in backend.calls})

    def test_ida_disabled_does_not_touch_type_libraries_or_parse_header(self):
        ida = Mock(INFFL_AUTO=1, DEMNAM_GCC3=1, DEMNAM_NAME=2)
        ida.inf_get_genflags.return_value = 1
        typeinfo, clang, segment = Mock(), Mock(), Mock()
        segment.get_segment_ea_by_name.return_value = BADADDR
        namespace = target_classes("IDA", ida_ida=ida, ida_typeinf=typeinfo, ida_srclang=clang,
                                   ida_segment=segment, IDACLANG_AVAILABLE=True, FOLDERS_AVAILABLE=False)
        backend = namespace["IDADisassemblerInterface"](Mock(spec=BASE["BaseStatusHandler"]))
        backend.apply_structures = False
        backend.on_start()
        typeinfo.del_til.assert_not_called()
        typeinfo.idc_parse_types.assert_not_called()
        clang.parse_decls_with_parser.assert_not_called()
        ida.inf_set_genflags.assert_called_once()
        backend.on_finish()
        self.assertEqual(ida.inf_set_genflags.call_count, 2)

    def test_ida_imports_header_only_when_a_header_path_is_generated(self):
        for header, use_clang, import_header in itertools.product(("", "il2cpp.h"), (False, True), (False, True)):
            with self.subTest(header=header, use_clang=use_clang, import_header=import_header):
                ida = Mock(INFFL_AUTO=1, DEMNAM_GCC3=1, DEMNAM_NAME=2)
                ida.inf_get_genflags.return_value = 1
                typeinfo, clang, segment = Mock(), Mock(), Mock()
                typeinfo.get_c_macros.return_value = "original"
                typeinfo.idc_parse_decl.return_value = (0, b"type", b"fields")
                typeinfo.idc_parse_types.return_value = 0
                clang.parse_decls_with_parser.return_value = 0
                segment.get_segment_ea_by_name.return_value = BADADDR
                namespace = target_classes("IDA", header_path=header, ida_ida=ida, ida_typeinf=typeinfo, ida_srclang=clang,
                                           ida_segment=segment, IDACLANG_AVAILABLE=use_clang, FOLDERS_AVAILABLE=False,
                                           DEFAULT_TIL=None, TINFO_DEFINITE=1, __file__=str(SCRIPTS / "fixture.py"))
                backend = namespace["IDADisassemblerInterface"](Mock(spec=BASE["BaseStatusHandler"]))
                backend.import_type_header = import_header
                backend.on_start()
                self.assertEqual(clang.parse_decls_with_parser.call_count, int(bool(header) and import_header and use_clang))
                self.assertEqual(typeinfo.idc_parse_types.call_count, int(bool(header) and import_header and not use_clang))
                self.assertEqual(typeinfo.del_til.called, bool(header) and import_header)
                backend.set_data_type(0x1000, "struct Type *")
                typeinfo.apply_type.assert_called_once()
                backend.on_finish()
                self.assertEqual(ida.inf_set_genflags.call_args.args, (1,))

    def test_ida_rejects_failed_header_import_before_applying_signatures(self):
        for use_clang, errors in ((True, 3), (True, -1), (False, 2)):
            with self.subTest(use_clang=use_clang, errors=errors):
                ida = Mock(INFFL_AUTO=1, DEMNAM_GCC3=1, DEMNAM_NAME=2)
                ida.inf_get_genflags.return_value = 3
                typeinfo, clang = Mock(), Mock()
                typeinfo.get_c_macros.return_value = "original"
                typeinfo.idc_parse_types.return_value = errors
                clang.parse_decls_with_parser.return_value = errors
                namespace = target_classes("IDA", header_path="il2cpp.h", ida_ida=ida, ida_typeinf=typeinfo, ida_srclang=clang,
                                           IDACLANG_AVAILABLE=use_clang, FOLDERS_AVAILABLE=False,
                                           __file__=str(SCRIPTS / "fixture.py"))
                status = Mock(spec=BASE["BaseStatusHandler"])
                backend = namespace["IDADisassemblerInterface"](status)
                context = BASE["ScriptContext"](backend, status)
                with contextlib.redirect_stdout(io.StringIO()) as output:
                    context.process()
                self.assertIn("Failed to import type header", output.getvalue())
                self.assertIn("il2cpp.h", output.getvalue())
                typeinfo.apply_type.assert_not_called()
                self.assertEqual(ida.inf_set_genflags.call_args.args, (3,))
                if not use_clang:
                    self.assertEqual(typeinfo.set_c_macros.call_args.args, ("original",))

    def test_binary_ninja_debug_uses_loaded_types_without_opening_header(self):
        view = Mock(address_size=8, endianness="little")
        view.get_data_var_at.return_value = None
        parser = Mock()
        namespace = target_classes("BinaryNinja", header_path="", bv=view, Endianness=types.SimpleNamespace(LittleEndian="little"),
                                   open=Mock(side_effect=AssertionError("Header was opened")), TypeParser=parser,
                                   Symbol=lambda *args: args, SymbolType=types.SimpleNamespace(DataSymbol="data"))
        backend = namespace["BinaryNinjaDisassemblerInterface"](Mock(spec=BASE["BaseStatusHandler"]))
        backend.on_start()
        parser.default.parse_types_from_source.assert_not_called()
        view.define_user_types.assert_not_called()
        backend.set_data_name(0x1000, "field")
        view.define_user_symbol.assert_called_once_with(("data", 0x1000, "field"))
        backend.on_finish()

    def test_ghidra_debug_preserves_image_base_and_uses_loaded_pointer_types(self):
        program = Mock()
        program.getExecutableFormat.return_value = "Executable and Linking Format (ELF)"
        get_types = Mock(return_value=["loaded-type"])
        namespace = target_classes("Ghidra", header_path="", currentProgram=program, getDataTypes=get_types, setAnalysisOption=Mock(),
                                   PointerDataType=lambda base, manager: ("pointer", base), VoidDataType=types.SimpleNamespace(dataType="void"))
        backend = namespace["GhidraDisassemblerInterface"].__new__(namespace["GhidraDisassemblerInterface"])
        backend.on_start()
        get_types.assert_not_called()
        program.setImageBase.assert_not_called()
        self.assertEqual(backend._get_data_type("struct Type **"), ("pointer", ("pointer", "loaded-type")))

    def test_binary_ninja_skips_header_with_types_enabled_or_disabled(self):
        for apply_types, boundaries_only in itertools.product((False, True), repeat=2):
            with self.subTest(apply_types=apply_types, boundaries_only=boundaries_only):
                view = Mock(address_size=8, endianness="little")
                parser = Mock()
                namespace = target_classes("BinaryNinja", bv=view, Endianness=types.SimpleNamespace(LittleEndian="little"), open=Mock(side_effect=AssertionError("Header was opened")),
                                           TypeParser=parser, Symbol=lambda *args: args, SymbolType=types.SimpleNamespace(DataSymbol="data"))
                backend = namespace["BinaryNinjaDisassemblerInterface"](Mock(spec=BASE["BaseStatusHandler"]))
                backend.apply_structures = apply_types
                backend.function_boundaries_only = boundaries_only
                backend.import_type_header = boundaries_only
                backend.on_start()
                parser.default.parse_types_from_source.assert_not_called()
                view.define_user_types.assert_not_called()
                loaded_var = Mock() if apply_types else None
                view.get_data_var_at.return_value = loaded_var
                backend.set_data_name(0x1000, "field")
                if apply_types:
                    self.assertEqual(loaded_var.name, "field")
                else:
                    view.define_user_symbol.assert_called_once_with(("data", 0x1000, "field"))
                backend.on_finish()
                view.commit_undo_actions.assert_called_once()

    def test_ghidra_skips_header_check_with_types_enabled_or_disabled(self):
        for apply_types, boundaries_only in itertools.product((False, True), repeat=2):
            with self.subTest(apply_types=apply_types, boundaries_only=boundaries_only):
                program = Mock()
                program.getExecutableFormat.return_value = "Portable Executable"
                get_types = Mock(side_effect=AssertionError("Types were queried"))
                namespace = target_classes("Ghidra", currentProgram=program, getDataTypes=get_types, setAnalysisOption=Mock())
                backend = namespace["GhidraDisassemblerInterface"].__new__(namespace["GhidraDisassemblerInterface"])
                backend.apply_structures = apply_types
                backend.function_boundaries_only = boundaries_only
                backend.import_type_header = boundaries_only
                backend.on_start()
                get_types.assert_not_called()


if __name__ == "__main__":
    unittest.main()
