# Ripple 0.14.1 — evidence summary (sanitized)

Environment: Windows 11 x64, ripple 0.14.1+cd1ca32 (npm latest), pwsh 7.7.0,
MCP stdio client. No usernames, hostnames or human-typed commands retained.

## pwsh — issue #20

| pipeline | tool response | peek_console |
|---|---|---|
| `1 + 1` | echo line only, no `2` | `2` |
| `$x = 2; $x * 3` | `(no output)` | `6` |
| `Write-Output 5` | `5` | `5` |
| `Get-Date -Format "yyyy"` | `2026` | `2026` |

Reproduced 3/3 on fresh and standby consoles.

## python — issue #21

| pipeline | tool response | peek_console |
|---|---|---|
| `print("MARKER42")` | `(no output)` | `MARKER42` |
| `print("MARKER44")` | `(no output)` | `MARKER44` |

Fresh console, 3/3.

## Controls

- `bash`: `echo 42` -> `42`.
- Busy routing: `Start-Sleep -Seconds 12` with `timeout_seconds: 2` -> `Status: Busy`;
  the next `Write-Output "MARKER43"` ran on a second pwsh console and returned `MARKER43`.
- `exit` / `exit()`: console closes, reply is `died / Pipeline NOT executed`.
- `peek_console` rejects an adapter name and asks for display name or PID.

Raw probe transcripts were deleted because they contained local user/host names.
The scripts that produced them are kept next to this file.
