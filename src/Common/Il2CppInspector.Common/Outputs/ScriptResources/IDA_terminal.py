# Terminal-only additions. The regular IDA implementation above supplies the API calls.
import contextlib
import shutil
import sys
import time
import traceback
from pathlib import Path

import ida_auto
import ida_ida
import ida_idaapi
import ida_loader
import ida_segment
from tqdm import tqdm


# Exact, case-sensitive IDA segment names excluded in addition to the defaults.
SKIP_SECTIONS = set()  # Example: {".upx", "UPX0", "UPX1"}
REFRESH_INTERVAL = 0.1
KEY_INTERVAL = 0.05
PROGRESS_COLUMNS = 150
DEFAULT_SKIP_SECTIONS = (".upx0", ".tvm0")
STAGES = [
    ("AU_UNK", "UNK    "),
    ("AU_CODE", "CODE   "),
    ("AU_WEAK", "WEAK   "),
    ("AU_PROC", "PROC   "),
    ("AU_TAIL", "TAIL   "),
    ("AU_FCHUNK", "FCHUNK "),
    ("AU_USED", "USED   "),
    ("AU_USD2", "USD2   "),
    ("AU_TYPE", "TYPE   "),
    ("AU_LIBF", "LIBF   "),
    ("AU_LBF2", "LBF2   "),
    ("AU_LBF3", "LBF3   "),
    ("AU_CHLB", "CHLB   "),
    ("AU_FINAL", "FINAL  "),
]
N = len(STAGES)
BY_TYPE = {getattr(ida_auto, name): (idx, label) for idx, (name, label) in enumerate(STAGES)}
# AU_CHLB entries are signature indexes, not addresses, even at address zero.
ADDRESS_QUEUES = tuple(kind for kind in BY_TYPE if kind != ida_auto.AU_CHLB)


def _pick_stream():
    """Bypass IDAPythonStdOut and write to the actual process console."""
    out = getattr(sys, "__stdout__", None)
    if out is not None:
        try:
            # Localized Windows errors and Unicode paths must not abort saving
            # when redirected stdout uses a different Windows code page.
            if hasattr(out, "reconfigure"):
                out.reconfigure(errors="backslashreplace")
            out.write("")
            out.flush()
            return out
        except Exception:
            pass
    try:
        import ctypes

        cp = ctypes.windll.kernel32.GetConsoleOutputCP()
        enc = "utf-8" if cp == 65001 else "cp%d" % cp
        out = open("CONOUT$", "w", buffering=1, encoding=enc, errors="replace")
        out.write("")
        out.flush()
        return out
    except Exception:
        return sys.stderr


def analysis_ea(display):
    """Return a valid linear EA, excluding signature indexes and invalid values."""
    ea = int(display.ea)
    if display.type == ida_auto.AU_CHLB or not 0 <= ea < ida_idaapi.BADADDR:
        return None
    seg = ida_segment.segment_info_t()
    if not ida_segment.get_segment_info(seg, ea) or not seg.start_ea <= ea < seg.end_ea:
        return None
    # Already a linear address (VA for PE): do not add imagebase or truncate.
    return ea


class ImportCancelled(Exception):
    pass


class ConsoleKeys:
    def __init__(self, out):
        self.out = out
        try:
            import msvcrt

            self.console = msvcrt
        except ImportError:
            self.console = None
            print("Console q input is unavailable on this platform.", file=out, flush=True)

    def quit_requested(self):
        if self.console is None:
            return False
        try:
            while self.console.kbhit():
                key = self.console.getwch()
                if key in (chr(0), chr(224)):
                    # Consume the second byte of a Windows extended key.
                    self.console.getwch()
                elif key.lower() == "q":
                    return True
        except OSError as error:
            self.console = None
            print("Console input unavailable: %s" % error, file=self.out, flush=True)
        return False

    def check_cancelled(self):
        if self.quit_requested():
            raise ImportCancelled("Paused by q.")


def excluded_ranges(names, out):
    ranges = []
    found = set()
    seg = ida_segment.segment_info_t()
    ea = ida_segment.get_first_segment_ea()
    while ea != ida_idaapi.BADADDR:
        name = ida_segment.get_segment_name(ea)
        if name in names and ida_segment.get_segment_info(seg, ea):
            ranges.append((seg.start_ea, seg.end_ea))
            found.add(name)
            print("Skip queued analysis: %s [0x%X, 0x%X)" % (name, seg.start_ea, seg.end_ea), file=out, flush=True)
        ea = ida_segment.get_next_segment_ea(ea)
    for name in sorted(names - found):
        print("Section not found (exact name required): %s" % name, file=out, flush=True)
    return ranges


def filter_queues(ranges):
    # Repeat before EVERY step: other analysis may enqueue these addresses again.
    # Keep original bytes, segment metadata, and already-created analysis intact.
    for start, end in ranges:
        for kind in ADDRESS_QUEUES:
            ida_auto.auto_unmark(start, end, kind)


class AnalysisProgress:
    def __init__(self, out):
        self.start_ea = ida_ida.inf_get_min_ea()
        self.end_ea = max(self.start_ea, ida_ida.inf_get_max_ea() - 1)
        self.ea = None
        self.stage = "AU_NONE"
        self.out = out
        options = dict(
            ncols=PROGRESS_COLUMNS,
            dynamic_ncols=False,
            ascii=True,
            leave=True,
            file=out,
            bar_format="{bar}| {percentage:6.2f}% {desc}",
        )
        # Defer the initial draw until both rows have the same padded text width.
        self.address_bar = tqdm(total=max(1, self.end_ea - self.start_ea), position=0, delay=float("inf"), **options)
        self.stage_bar = tqdm(total=N, position=1, delay=float("inf"), **options)
        self.render(0)

    def render(self, steps):
        # Reserve the last console column to prevent automatic line wrapping.
        columns = shutil.get_terminal_size(fallback=(PROGRESS_COLUMNS + 1, 24)).columns
        width = max(1, min(PROGRESS_COLUMNS, columns - 1))
        # All text is ASCII; equal padded text lengths imply equal bar lengths.
        text_width = min(44, max(0, width - 14))
        address = "EA=0x%016X" % self.ea if self.ea is not None else "EA=--"
        stage = "STAGE=%-7s %02d/%02d steps=%d" % (self.stage, self.stage_bar.n, N, steps)
        for bar, text in ((self.address_bar, address), (self.stage_bar, stage)):
            bar.ncols = width
            bar.set_description_str(text[:text_width].ljust(text_width), refresh=False)
            bar.refresh()

    def refresh(self, display, steps):
        # get_auto_state() resets to AU_NONE between steps; use the snapshot.
        if ida_auto.get_auto_display(display):
            if display.type in BY_TYPE:
                idx, label = BY_TYPE[display.type]
                self.stage = label.strip()
                # Stage order is an estimate; revisiting a queue does not reset it.
                self.stage_bar.n = max(self.stage_bar.n, idx)
            self.ea = analysis_ea(display)
            # This is an address cursor, so queue revisits may move it backwards.
            self.address_bar.n = min(max(self.ea - self.start_ea, 0), self.address_bar.total) if self.ea is not None else 0
        self.render(steps)

    def close(self, status, steps):
        self.stage = status
        if status == "done":
            self.stage_bar.n = N
        self.render(steps)
        # Close top to bottom: each close writes its final row and a newline.
        for bar in (self.address_bar, self.stage_bar):
            bar.delay = 0
            bar.close()


def run_analysis(out, check_cancelled=None, skip_sections=None):
    """Drain IDA's analysis queues, returning (status, exit_code) without saving or closing."""
    names = SKIP_SECTIONS | set(DEFAULT_SKIP_SECTIONS if skip_sections is None else skip_sections)
    ranges = excluded_ranges(names, out) if names else []
    if check_cancelled is None:
        check_cancelled = ConsoleKeys(out).check_cancelled
    print("Press q to stop analysis, save, and close (no Enter needed).", file=out, flush=True)
    progress = AnalysisProgress(out)
    steps = 0
    last_refresh = 0.0
    next_key_check = 0.0
    started = time.monotonic()
    display = ida_auto.auto_display_t()
    status = "paused"
    exit_code = 0
    auto_enabled = ida_auto.enable_auto(True)
    try:
        while True:
            now = time.monotonic()
            if now >= next_key_check:
                check_cancelled()
                next_key_check = now + KEY_INTERVAL
            filter_queues(ranges)
            if not ida_auto.auto_make_step(0, ida_idaapi.BADADDR):
                status = "done"
                break
            steps += 1
            now = time.monotonic()
            if now - last_refresh >= REFRESH_INTERVAL:
                progress.refresh(display, steps)
                last_refresh = now
    except (ImportCancelled, KeyboardInterrupt):
        # Python-delivered Ctrl+C also takes the save path; q is preferred.
        status = "paused"
    except Exception as error:
        status = "error"
        exit_code = 1
        tqdm.write("Analysis error: %s" % error, file=out)
    finally:
        try:
            progress.close(status, steps)
        finally:
            ida_auto.enable_auto(auto_enabled)
    print("%s: steps=%d elapsed=%.1fs" % (status, steps, time.monotonic() - started), file=out, flush=True)
    return status, exit_code


class ConsoleWriter:
    def __init__(self, out):
        self.out = out
        self.pending = ""

    def write(self, message):
        self.pending += message
        while "\n" in self.pending:
            line, self.pending = self.pending.split("\n", 1)
            tqdm.write(line, file=self.out)
        return len(message)

    def flush(self):
        if self.pending:
            tqdm.write(self.pending, file=self.out)
            self.pending = ""
        self.out.flush()


class CheckpointError(ValueError):
    pass


class TerminalStatusHandler(BaseStatusHandler):
    def __init__(self, out, resume=None):
        self.out = out
        self.resume_stage, self.resume_index = resume or (0, 0)
        self.stage = -1
        self.index = 0
        self.max_items = 0
        self.completed_items = 0
        self.last_refresh = 0.0
        self.next_key_check = 0.0
        self.stage_bar = None
        self.total_bar = None
        self.keys = ConsoleKeys(out)

    def initialize(self):
        options = dict(
            ncols=PROGRESS_COLUMNS,
            ascii=True,
            leave=True,
            mininterval=REFRESH_INTERVAL,
            file=self.out,
            # Pad and cap both text fields so the two bars have identical lengths.
            bar_format="{bar}| {desc:40.40} {percentage:3.0f}% {postfix:54.54}",
        )
        self.stage_bar = tqdm(total=0, desc="Initializing", position=0, **options)
        self.total_bar = tqdm(total=None, desc="Total", position=1, **options)
        print("Press q to pause, save the database/checkpoint, and close (no Enter needed).")

    def check_cancelled(self):
        now = time.monotonic()
        if now < self.next_key_check:
            return
        self.next_key_check = now + KEY_INTERVAL
        if self.keys is not None:
            self.keys.check_cancelled()

    @property
    def active(self):
        return self.stage >= self.resume_stage and self.index < self.max_items

    def show_step(self, name, total=1, initial=0):
        self.stage_bar.set_description_str(name, refresh=False)
        self.stage_bar.set_postfix_str("", refresh=False)
        self.stage_bar.reset(total=total)
        self.stage_bar.n = initial
        self.refresh(force=True)

    def update_step(self, name, max_items=0):
        if self.stage >= 0:
            self.completed_items += self.max_items
        self.stage += 1
        self.max_items = max_items
        self.index = max_items if self.stage < self.resume_stage else self.resume_index if self.stage == self.resume_stage else 0
        if not 0 <= self.index <= max_items:
            raise CheckpointError("Checkpoint item index is outside the current stage.")
        self.total_bar.n = self.completed_items + self.index
        self.show_step(name, max_items, self.index)
        self.check_cancelled()

    def update_progress(self, progress=1):
        if not self.active:
            return
        self.index += progress
        self.stage_bar.n = self.index
        self.total_bar.n = self.completed_items + self.index
        self.refresh(force=self.index == self.max_items)
        # The item is committed before checking q; a partial item is replayed.
        self.check_cancelled()

    def set_plan(self, plan):
        if self.resume_stage > len(plan):
            raise CheckpointError("Checkpoint stage is outside the current import plan.")
        limit = plan[self.resume_stage][1] if self.resume_stage < len(plan) else 0
        if not 0 <= self.resume_index <= limit:
            raise CheckpointError("Checkpoint item index is outside the import plan.")
        self.total_bar.total = sum(count for _, count in plan)
        self.refresh(force=True)

    def refresh(self, force=False):
        now = time.monotonic()
        if not force and now - self.last_refresh < REFRESH_INTERVAL:
            return
        self.last_refresh = now
        for bar in (self.stage_bar, self.total_bar):
            total = "?" if bar.total is None else str(bar.total)
            elapsed = tqdm.format_interval(time.time() - bar.start_t)
            bar.set_postfix_str(f"items={bar.n}/{total} elapsed={elapsed}", refresh=False)
            bar.refresh()

    def shutdown(self):
        if self.stage_bar is not None:
            self.refresh(force=True)
            self.stage_bar.close()
            self.total_bar.close()


class CountingStatusHandler(BaseStatusHandler):
    def __init__(self):
        self.plan = []

    def update_step(self, name, max_items=0):
        self.plan.append((name, max_items))


class CountingScriptContext(ScriptContext):
    def iter_items(self, items):
        return ()

    def should_process_step(self):
        return False


class TerminalDisassemblerInterface(IDADisassemblerInterface):
    def import_type_definitions(self):
        if self._status.active:
            super().import_type_definitions()

    def create_fake_segment(self, name, size):
        # Resume into the saved segment instead of appending a second copy.
        start = ida_segment.get_segment_ea_by_name(name)
        if start != ida_idaapi.BADADDR:
            segment = ida_segment.segment_info_t()
            if not ida_segment.get_segment_info(segment, start):
                raise RuntimeError("Cannot read the existing string segment.")
            if segment.end_ea - segment.start_ea < size:
                raise ValueError("Existing string segment is smaller than the import requires.")
            return start
        return super().create_fake_segment(name, size)


class TerminalScriptContext(ScriptContext):
    def iter_items(self, items):
        if self._status.active:
            start = self._status.index
            for item in itertools.islice(items, start, None):
                self._status.check_cancelled()
                yield item

    def should_process_step(self):
        return self._status.active

    def skipped_items(self):
        return self._status.index


def _load_checkpoint(path):
    if not path.exists():
        return None
    record = json.loads(path.read_text(encoding="utf-8"))
    stage, index = record["stage"], record["index"]
    if type(stage) is not int or type(index) is not int or stage < 0 or index < 0:
        raise ValueError("Invalid checkpoint position.")
    print(f"Resuming stage={stage}, next item={index} from {path}")
    return stage, index


def _save_checkpoint(path, status):
    destination = Path(ida_loader.get_path(ida_loader.PATH_TYPE_IDB))
    if ida_segment.get_segm_qty() == 0:
        raise ValueError("Cannot save an empty database; refusing to overwrite the database or checkpoint.")
    # SDK save_database: flags=0 uses the current database flags. Temporarily
    # disable backups and keep live database components available for cleanup.
    database_flags = {flag: ida_loader.is_database_flag(flag) for flag in (ida_loader.DBFL_KILL, ida_loader.DBFL_COMP, ida_loader.DBFL_BAK, ida_loader.DBFL_TEMP)}
    auto_enabled = ida_auto.enable_auto(False)
    pack_mode = ida_ida.inf_set_pack_mode(ida_ida.IDB_COMPRESSED)
    try:
        for flag in database_flags:
            ida_loader.set_database_flag(flag, False)
        print(f"Saving compressed database: {destination}")
        if not ida_loader.save_database(str(destination), 0):
            print("Save failed. Database remains open; the checkpoint JSON was not advanced.")
            return False
    finally:
        for flag, enabled in database_flags.items():
            ida_loader.set_database_flag(flag, enabled)
        ida_ida.inf_set_pack_mode(pack_mode)
        ida_auto.enable_auto(auto_enabled)
    stage, index = max(0, status.stage), status.index
    if status.stage < status.resume_stage:
        stage, index = status.resume_stage, status.resume_index
    record = dict(stage=stage, index=index)
    # Commit JSON only after the database has reached disk.
    temporary = path.with_name(path.name + ".tmp")
    with temporary.open("w", encoding="utf-8", newline="\n") as stream:
        json.dump(record, stream, ensure_ascii=False, indent=2)
        stream.write("\n")
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(temporary, path)
    print(f"Database saved: {destination}")
    print(f"Checkpoint saved: {path} (stage={record['stage']}, next item={record['index']})")
    return True


def run_terminal():
    out = _pick_stream()
    writer = ConsoleWriter(out)
    with contextlib.redirect_stdout(writer), contextlib.redirect_stderr(writer):
        status = TerminalStatusHandler(out)
        backend = TerminalDisassemblerInterface(status)
        context = TerminalScriptContext(backend, status)
        checkpoint = Path(__file__).with_suffix(".progress.json")
        try:
            if ida_segment.get_segm_qty() == 0:
                raise ValueError("Cannot import into an empty database. Open the binary or its existing database before running the script; do not use -t.")
            resume = _load_checkpoint(checkpoint)
        except Exception:
            traceback.print_exc(file=out)
            return
        if resume is not None:
            status.resume_stage, status.resume_index = resume
        header = "%TYPE_HEADER_RELATIVE_PATH%"
        imports_header = bool(header and backend.apply_structures and backend.import_type_header and not backend.function_boundaries_only)
        started = time.monotonic()
        backend_started = False
        import_complete = False
        exit_code = 0
        status.initialize()
        try:
            backend_started = True
            backend.on_start()
            status.show_step("Loading JSON metadata")
            status.check_cancelled()
            metadata_path = Path(backend.get_script_directory()) / "%JSON_METADATA_RELATIVE_PATH%"
            with metadata_path.open("r", encoding="utf-8") as stream:
                metadata = json.load(stream)["addressMap"]
            counter = CountingStatusHandler()
            CountingScriptContext(backend, counter).process_metadata(metadata)
            plan = ([("Processing Types", 1)] if imports_header else []) + counter.plan
            status.set_plan(plan)
            context.process_metadata(metadata)
            status.stage, status.index = len(plan), 0
            import_complete = True
            status.total_bar.n = status.total_bar.total
            status.show_step("Complete", initial=1)
            print(f"Import complete. Elapsed: {time.monotonic() - started:.1f}s")
        except (ImportCancelled, KeyboardInterrupt):
            print("Import paused; saving the next item for resume.")
        except CheckpointError:
            traceback.print_exc(file=out)
            return
        except Exception:
            exit_code = 1
            traceback.print_exc(file=out)
        finally:
            try:
                if backend_started:
                    backend.on_finish()
            finally:
                status.shutdown()
        if import_complete:
            try:
                _, exit_code = run_analysis(out, status.check_cancelled)
            except (ImportCancelled, KeyboardInterrupt):
                print("Analysis paused; saving the database for resume.")
            except Exception:
                exit_code = 1
                traceback.print_exc(file=out)
        try:
            saved = _save_checkpoint(checkpoint, status)
        except Exception:
            traceback.print_exc(file=out)
            print("Save did not finish. Database remains open.")
            saved = False
        writer.flush()
        if saved:
            return exit_code


# qexit shuts down the UI, kernel and IDAPython. Unwind the import frames and
# restore stdout/stderr before invoking it, including on the q cancellation path.
exit_code = run_terminal()
if exit_code is not None:
    ida_pro.qexit(exit_code)
