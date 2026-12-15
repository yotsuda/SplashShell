# SplashShell — REPL-sharing MCP for AI Co-Driving

<div align="center">
  <img src="https://github.com/user-attachments/assets/1343f694-1c05-4899-9faa-d2b1138aa3ba" alt="social-image" width="640" />
</div>

**A REPL-sharing MCP server for AI that actually holds a session.** Shell, Python, Node, a language debugger — whatever you'd open a REPL window for, splashshell keeps it live between tool calls. Load `Import-Module Az` once and let AI run 50 follow-up cmdlets in milliseconds each. Watch every command happen in a real terminal window — the same one you can type into yourself.

## Install

No runtime prerequisite — splashshell ships as a self-contained NativeAOT binary (~15–17 MB) for Windows x64, Linux x64 and macOS arm64. `npx` fetches it on first run.

```bash
claude mcp add-json splash -s user '{"command":"npx","args":["-y","splashshell@latest"]}'
```

<details>
<summary>Claude Desktop</summary>

Add to `%APPDATA%\Claude\claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "splash": {
      "command": "npx",
      "args": ["-y", "splashshell@latest"]
    }
  }
}
```

The `@latest` tag is important: without it, npx will happily keep reusing a stale cached copy even after a new version ships.

</details>

<details>
<summary>OpenCode</summary>

Add to `~/.config/opencode/opencode.jsonc` (`%USERPROFILE%\.config\opencode\opencode.jsonc` on Windows), or to a project's `opencode.json` to use it in that project only:

```json
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "splash": {
      "type": "local",
      "command": ["npx", "-y", "splashshell@latest"],
      "timeout": 180000
    }
  }
}
```

OpenCode gives up on a tool call after 60 seconds unless the entry sets `timeout` (in milliseconds); `execute_command` accepts `timeout_seconds` up to 170. `opencode mcp add splash -- npx -y splashshell@latest` also works, but it does not write `timeout`; without it, the result of a command that runs past 60 seconds comes with the next tool call instead.

</details>

<details>
<summary>Windows: keep console windows from taking the keyboard focus</summary>

A new console window can take the keyboard focus from the window you are typing in, so your keystrokes land in the console: always when Windows Terminal is the default terminal (Windows 11), and on some systems with the classic console too. Add `--console-launch minimized` to the arguments, and consoles open minimized in the taskbar instead, never taking the focus; open one from the taskbar to watch it:

```bash
claude mcp add-json splash -s user '{"command":"npx","args":["-y","splashshell@latest","--console-launch","minimized"]}'
```

</details>

<details>
<summary>Leave out the file tools</summary>

If your client has file tools of its own, `--tools shell` leaves out splashshell's (`read_file`, `write_file`, `edit_file`, `find_files`, `search_files`): only the console tools and `list_shells` are offered, and the tool list is about a quarter smaller.

```bash
claude mcp add-json splash -s user '{"command":"npx","args":["-y","splashshell@latest","--tools","shell"]}'
```

</details>

## Why splashshell?

splashshell gives AI a **stateful and visible** REPL session — the same window you can read along with and type into yourself. That combination unlocks workflows other MCP servers can't support: secrets the AI never sees, full PowerShell module ecosystems, real debugger sessions.

### Sensitive operations stay sensitive

When a command needs a passphrase, MFA code, or other secret — `Read-Host -AsSecureString`, `gpg --sign`, `ssh-add`, `sudo`, cloud CLI MFA prompts — you type it directly into the visible window. The keystrokes go to the running program, not to the terminal output stream the AI sees. The AI orchestrates the workflow ("run the publish build, sign with my key, then push the tag") but never sees the secret itself.

This is impossible with stdin-piped MCP shells, where the AI must somehow supply the secret. Interactive build pipelines that involve code-signing keys, hardware token PINs, or two-factor codes work naturally on splashshell — the human stays in the loop only for the moment that requires them, and the AI handles everything around it.

### PowerShell becomes a first-class AI environment

Session persistence helps every shell, but for **PowerShell it's transformative**. Most MCP shell servers spin up a fresh subshell per command — which makes real PowerShell workflows impractical:

- **10,000+ modules on [PowerShell Gallery](https://www.powershellgallery.com/).** Az (Azure), AWS.Tools, Microsoft.Graph (Entra ID / M365), ExchangeOnlineManagement, PnP.PowerShell, SqlServer, ActiveDirectory — plus every CLI in PATH (git, docker, kubectl, terraform, gh, az, aws, gcloud) and full access to .NET types.
- **30–70 second cold imports, paid once.** `Import-Module Az.Compute, Az.Storage, Az.Network` can take over a minute on the first call. A subshell-per-command MCP server pays that cost on *every* command and the AI gives up on Azure workflows entirely. With splashshell, the AI imports once and every subsequent cmdlet runs in milliseconds.
- **Live .NET object graphs.** PowerShell pipes rich objects, not text. After `$vms = Get-AzVM -Status`, the AI can chain arbitrary follow-ups against the live object — filter, group, drill into nested properties — without re-hitting Azure. In a one-shot MCP server, that object vanishes the moment the command returns.
- **Interactive build-up of complex work.** Set a variable, inspect it, reshape it, feed it back into the next cmdlet. Build a multi-step workflow one command at a time with every previous step's result still in scope.

```powershell
# Command 1 — cold import, paid once for the whole session
Import-Module Az.Compute, Az.Storage

# Command 2 — instant; capture into a variable
$vms = Get-AzVM -Status

# Command 3 — instant; same session, $vms still in scope
$vms | Where-Object PowerState -eq "VM running" |
    Group-Object Location | Sort-Object Count -Descending
```

PowerShell on splashshell is the difference between **"AI can answer one-off questions"** and **"AI can do real infrastructure work."** bash and cmd are fully supported too, but pwsh is where splashshell shines.

### Full transparency, in both directions

splashshell opens a **real, visible terminal window**. You see every AI command as it runs — same characters, same output, same prompt — and you can type into the same window yourself at any time. When a command hangs on an interactive prompt, stalls in watch mode, or just needs a Ctrl+C, the AI can read what's currently on the screen and send keystrokes (Enter, y/n, arrow keys, Ctrl+C) back to the running command — diagnosing and responding without human intervention.

### 20 adapters: shells, language REPLs, and debuggers

splashshell ships **20 adapters** — 4 shells, 13 language REPLs, 3 debuggers — each with the same persistence, OSC 633 lifecycle tracking, and shared-terminal transparency:

- **Shells (4)**: pwsh / powershell, bash, zsh, cmd
- **REPLs (13)**: Python, Node.js, Deno (TypeScript), Lua, Racket, CCL / ABCL / SBCL (Common Lisp), Babashka (Clojure), jshell (Java), groovysh (Groovy), F# Interactive, SQLite3
- **Debuggers (3)**: pdb (Python), perldb (Perl), jdb (Java) — driven via a unified `commands.debugger` vocabulary (step_in / step_over / continue / print / backtrace / breakpoint_set / ...) so AI agents drive any debugger with the same operation names regardless of underlying syntax

Tell the AI to drive a `groovysh` REPL for Spring Boot exploration, a `sqlite3` session for ad-hoc data shaping, or a `perldb` breakpoint loop to chase a bug in a live Perl program — all via the same `execute_command`.

## Tools

| Tool | Description |
|------|-------------|
| `list_shells` | Enumerate every adapter this splashshell build accepts as the `shell` argument — shells, REPLs, and debuggers — with their resolved executable paths and any startup load issues. Use before `start_console` to see what's available, or to diagnose an unrecognized shell name. |
| `start_console` | Open a visible terminal. Pick a shell (bash, pwsh, powershell, cmd) or any registered REPL / debugger adapter. Reuses an existing standby of the same adapter unless `reason` is provided. |
| `execute_command` | Run a pipeline. Optionally target a specific `shell`. Times out cleanly with output cached for `wait_for_completion`; timeout responses include a `partialOutput` snapshot for immediate diagnosis. |
| `wait_for_completion` | Block until busy consoles finish and retrieve cached output. |
| `peek_console` | Read-only snapshot of what a console is displaying. Windows reads the screen buffer directly; Linux/macOS uses a VT interpreter. Reports busy/idle state, running command, and elapsed time. |
| `send_input` | Send raw keystrokes to a **busy** console's PTY input. `\r` for Enter, `\u0003` for Ctrl+C, `\u001b[A` for arrow up, etc. Max 256 chars. |
| `close_console` | Close a console: its shell ends and its window closes. A busy console is closed only with `force`. (Killing the process instead can leave the window open with an exit-code message.) |

Plus Claude Code–compatible file primitives: `read_file`, `write_file`, `edit_file`, `search_files`, `find_files`.

Status lines include console name, shell family, exit code, duration, and cwd:

```
✓ #12345 Sapphire (bash) | Status: Completed | Pipeline: ls /tmp | Duration: 0.6s | Location: /tmp
```

## Reliability features

- **Auto-routing when busy**: each console tracks its own cwd; when the active one is busy, the AI is routed to a sibling at the same cwd automatically
- **Console re-claim**: consoles outlive their parent MCP process — AI client restarts don't kill loaded modules or variables
- **Cwd drift detection**: a manual `cd` in the terminal triggers a verification warning before the AI runs in the wrong place
- **Sub-agent isolation**: parallel AI agents get their own consoles, no cross-contamination
- **Multi-line PowerShell**: heredocs, `foreach`, `try`/`catch`, nested scriptblocks all work via tempfile dot-sourcing

> **Architecture diagram, full routing matrix, and source**: see [yotsuda/SplashShell](https://github.com/yotsuda/SplashShell#readme).

## Platform support

**Windows** is the primary target (ConPTY + Named Pipe, fully tested). Unix PTY fallback for Linux/macOS is experimental.

## Known limitations

- **cmd.exe exit codes come through a visible wrapper** — cmd's `PROMPT` can't expand `%ERRORLEVEL%` when it is shown, so each AI command runs as `prompt %SPLASHSHELL_PROMPT%& <command> & "%SPLASHSHELL_DONE%"`, which writes the exit code into the prompt; you see that line in the console. A false `if` reports `Finished (exit code unavailable)`.
- **Don't `Remove-Module PSReadLine -Force` inside a pwsh session** — PSReadLine's background reader threads survive module unload and steal console input, hanging the next AI command. Not recoverable.

## Migration

Back to `splashshell` at v0.15.0. First shipped as `splashshell` for v0.1.0–v0.5.0, then `@ytsuda/splash` for v0.7.0 and `@ytsuda/ripple` for v0.8.0–v0.14.1. Both `@ytsuda/ripple` and `@ytsuda/splash` are deprecated; uninstall them and install `splashshell` to keep receiving updates. Rename the `ripple` entry in your MCP config to `splash`, and move custom adapters from `~/.ripple/adapters` to `~/.splashshell/adapters`.

## License

MIT. Full release notes and source at [yotsuda/SplashShell](https://github.com/yotsuda/SplashShell).
