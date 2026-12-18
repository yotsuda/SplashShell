# splashshell Python REPL integration — installs OSC 633 emission into sys.ps1
# so splashshell can track command boundaries the same way it does for pwsh / bash.
#
# Event sequence per command (after the first prompt):
#   >>> user types something → Enter →
#   Python reads + compiles + execs the statement →
#   output is written to stdout →
#   Python re-renders the prompt by calling str(sys.ps1) →
#   our __str__ returns "OSC D;0  OSC P;Cwd=...  OSC A  >>> " →
#   splashshell's OscParser sees the markers and resolves the command.
#
# No OSC B / OSC C — Python has no stdlib-level pre-input hook, and we
# paper over the missing "command started" marker by having the worker
# call SkipCommandStartMarker (same trick used for cmd.exe which has the
# same limitation). Input echo is stripped deterministically from the
# captured window using the byte-match strategy.
#
# Exit codes: Python REPL has no per-expression exit code. OSC D carries
# 1 when the command raised an exception (the REPL, having printed its
# traceback, keeps it in sys.last_exc / sys.last_value), else 0.

import sys
import os

_SP_ESC = "\x1b"
_SP_BEL = "\x07"

def _sp_osc(code):
    return "{esc}]633;{code}{bel}".format(esc=_SP_ESC, code=code, bel=_SP_BEL)


_sp_last_cwd = None
_sp_first_prompt = True
_sp_seen_exc = None


def _sp_current_exc():
    # sys.last_exc is 3.12+; sys.last_value is older, and still set.
    exc = getattr(sys, "last_exc", None)
    return exc if exc is not None else getattr(sys, "last_value", None)


class _SplashShellPS1:
    """sys.ps1 replacement — Python re-evaluates str(sys.ps1) on every
    prompt render when the object isn't a plain str, so __str__ becomes
    our per-prompt hook. See sys.ps1 docs:
    "If a non-string object is assigned to either variable, its str()
     is re-evaluated each time the interpreter prepares to read a new
     interactive command."
    """

    def __str__(self):
        global _sp_last_cwd, _sp_first_prompt, _sp_seen_exc
        parts = []
        exc = _sp_current_exc()
        raised = exc is not None and exc is not _sp_seen_exc
        _sp_seen_exc = exc
        if not _sp_first_prompt:
            # A command just finished: 1 if it left a new exception.
            parts.append(_sp_osc("D;1" if raised else "D;0"))
        _sp_first_prompt = False

        try:
            cwd = os.getcwd()
        except OSError:
            cwd = None
        if cwd is not None and cwd != _sp_last_cwd:
            parts.append(_sp_osc("P;Cwd=" + cwd))
            _sp_last_cwd = cwd

        parts.append(_sp_osc("A"))
        parts.append(">>> ")
        return "".join(parts)


class _SplashShellPS2:
    """Continuation prompt ('... '). No markers — continuation lines are
    part of a multi-line input, not command boundaries."""

    def __str__(self):
        return "... "


sys.ps1 = _SplashShellPS1()
sys.ps2 = _SplashShellPS2()


def _splashshell_exec_file(path):
    """Exec a splashshell-written tempfile in the REPL's __main__ scope, then
    delete it. Used by splashshell's multi-line command delivery path:
    instead of typing a def/class/if block into the REPL (which the
    parser-based REPL would need a trailing blank line to close), splashshell
    writes the whole block to a tempfile and sends
    _splashshell_exec_file(r"...") as a single-line call. Definitions leak
    into the REPL namespace because we pass globals() as the exec
    namespace — same as if the user had typed them directly.
    """
    import os as _os
    try:
        with open(path, "rb") as f:
            src = f.read()
        import ast as _ast
        try:
            tree = _ast.parse(src, path)
            # Show the value of a final expression, as the prompt would.
            last = tree.body.pop() if tree.body and isinstance(tree.body[-1], _ast.Expr) else None
            exec(compile(tree, path, "exec"), globals())
            if last is not None:
                exec(compile(_ast.Interactive([last]), path, "single"), globals())
        except Exception as e:
            # Print the traceback from the command's own frames, without this
            # function and the line that called it, and keep the exception
            # where the REPL would, so the prompt reports the failure.
            import traceback as _tb
            tb = e.__traceback__
            while tb is not None and tb.tb_frame.f_code.co_filename != path:
                tb = tb.tb_next
            _tb.print_exception(type(e), e, tb)
            sys.last_type, sys.last_value, sys.last_traceback = type(e), e, tb
            if sys.version_info >= (3, 12):
                sys.last_exc = e
    finally:
        try:
            _os.unlink(path)
        except Exception:
            pass


# Self-delete the tempfile so a long-running splashshell process doesn't
# leave stale integration files scattered across TEMP. On Windows,
# Python has already closed the file by the time this line runs (the
# script is read into memory and compiled before execution begins).
try:
    os.unlink(__file__)
except Exception:
    pass
