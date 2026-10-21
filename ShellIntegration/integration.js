// splashshell Node.js REPL integration — installs OSC 633 emission into the
// repl.start() prompt rendering so splashshell can track command boundaries
// the same way it does for pwsh / bash / python.
//
// Node has no `-i script.js` flag (unlike Python's `python -i script.py`),
// so the launch convention is just `node integration.js`. This file calls
// repl.start() to begin the interactive REPL and then customises it.
//
// OSC bytes are written out-of-band via process.stdout.write *before*
// the original displayPrompt paints the visible "> ". Putting them
// inside the prompt string (via setPrompt) miscomputes the visible
// cursor on Windows: Node's readline strips OSC escapes when computing
// prompt width, but ConPTY advances its tracked cursor for every byte
// it doesn't recognise as a terminal command, so readline-vs-ConPTY
// desync after the first prompt and every keystroke lands at the
// wrong column. Writing the bytes out-of-band keeps the prompt string
// a clean "> " for readline's width math and emits OSC as a zero-width
// side channel.
//
// The "before" ordering matters for AI-facing output: splashshell's
// CommandOutputRenderer caps the command-output window at the OSC A
// position, so OSC A firing AFTER the visible "> " would leak the
// prompt char into every node command's response (the original cause
// of the trailing "> " noise). Emitting OSC A first makes the cap
// land RIGHT BEFORE the prompt — clean output. OSC sequences are
// zero-width so writing them at any cursor position is safe.
//
// Multi-line command bodies arrive via splashshell's tempfile delivery as
// `await _splashshell_exec_file("...")`. The helper is async + top-level
// await so const/let/class declarations evaluated through the REPL's
// own server.eval() leak into the REPL context the way they would for
// directly typed input.

const repl = require("repl");
const fs = require("fs");

const ESC = "\x1b";
const BEL = "\x07";
const osc = (code) => `${ESC}]633;${code}${BEL}`;

let _splashshellFirstPrompt = true;
let _splashshellLastCwd = null;

function _splashshellOscPrefix() {
    const parts = [];
    if (!_splashshellFirstPrompt) {
        // A command (or the integration loader) just finished. Node's
        // REPL doesn't surface a per-expression exit code, so emit D;0
        // unconditionally — same convention Python uses.
        parts.push(osc("D;0"));
    }
    _splashshellFirstPrompt = false;

    let cwd;
    try { cwd = process.cwd(); } catch { cwd = null; }
    if (cwd && cwd !== _splashshellLastCwd) {
        parts.push(osc("P;Cwd=" + cwd));
        _splashshellLastCwd = cwd;
    }

    parts.push(osc("A"));
    return parts.join("");
}

const VISIBLE_PROMPT = "> ";

const server = repl.start({
    prompt: VISIBLE_PROMPT,
    useColors: true,
    terminal: true,
    ignoreUndefined: false,
});

// Fire the very first PromptStart event manually so splashshell's worker
// observes it and flips _ready. The constructor's first displayPrompt
// already ran with the plain prompt above (before this line executed),
// and we can't intercept it without monkey-patching the prototype, so
// just emit the OSC bytes here. They're zero-width — they don't
// disturb the cursor that readline just positioned at column 2.
process.stdout.write(_splashshellOscPrefix());

const _splashshellOriginalDisplayPrompt = server.displayPrompt.bind(server);
server.displayPrompt = function (preserveCursor) {
    // Emit OSC bytes BEFORE the visible prompt so OSC A's position
    // caps the command-output window RIGHT BEFORE the "> " — without
    // this, the prompt char leaks into every command's MCP response.
    // OSC is zero-width — the subsequent displayPrompt still positions
    // the cursor correctly.
    process.stdout.write(_splashshellOscPrefix());
    return _splashshellOriginalDisplayPrompt(preserveCursor);
};

// Multi-line command delivery. splashshell writes the body to a tempfile and
// sends `await _splashshell_exec_file("path")` as a single line. We re-eval
// the body through the REPL's own server.eval, which handles top-level
// const/let/class scoping the same way directly typed input does. The
// finally block deletes the tempfile so interrupted commands don't
// leak files into TEMP.
//
// The helper is attached to server.context (the REPL's vm context) and
// NOT to the Node `global` — they're different objects. REPL user code
// resolves identifiers against server.context, so a plain `global.foo`
// assignment from this file would be invisible at the prompt.
server.context._splashshell_exec_file = function (p) {
    return new Promise((resolve, reject) => {
        let body;
        try {
            body = fs.readFileSync(p, "utf8");
        } catch (err) {
            try { fs.unlinkSync(p); } catch {}
            return reject(err);
        }
        server.eval(body, server.context, p, (err, result) => {
            try { fs.unlinkSync(p); } catch {}
            if (err) reject(err);
            else resolve(result);
        });
    });
};

// Self-delete the integration tempfile. Node has already read this file
// into memory and compiled it by the time this line executes, so the
// unlink is safe on Windows (and a no-op if the file is already gone).
try { fs.unlinkSync(__filename); } catch {}
