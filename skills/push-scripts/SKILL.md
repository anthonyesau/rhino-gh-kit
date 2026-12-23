---
name: push-scripts
description: Push Grasshopper script components from `.cs` / `.py` files onto the live canvas. THE default way for an agent to create or update C# and Python 3 script components — source, params, type hints, access, defaults, identity, tooltips and icon all set from the `@component` header, wires kept, several files per push, then a check of what each component computed. Needs only the Rhino MCP; no Script Forge on the canvas. Use whenever source needs to reach the canvas — a new component, a changed param list, a re-push after editing a file, or the user asking to push, forge, update or sync a script. SKIP when the user asks to drive a Script Forge they already have on the canvas (that's `forge-push`) and for setting values on sliders, panels or inputs (that's `set-param-value`).
allowed-tools: mcp__rhino__list_slots, mcp__rhino__run_csharp, mcp__rhino__g1_start, Bash, Read, Edit, Write
---

# Push script components onto the canvas

`gh_push.py` checks the files and writes a plan; `push-scripts.cs` carries it out inside
Rhino. Neither the payload nor the source passes through the conversation: you send four
printed lines.

Grasshopper 1 only. Works on whichever document is open on the canvas, and prints its name.

## Procedure

### 1. Prepare

```bash
python3 "${CLAUDE_PLUGIN_ROOT}/tooling/gh_push.py" list-stats.cs range-split.py
```

This runs the same checks as `gh_meta.py --check`. If any file fails, nothing is prepared.
On success it prints a short C# script.

`=` after a file says which component it goes to:

| Argument | Goes to |
|---|---|
| `a.cs` | the header's `instanceGuid`; else the one script component with the header's name and language; else a new one |
| `a.cs=GUID` | that component |
| `a.cs=new` | always a new component |
| `a.cs=all` | every script component with the header's name and language |

A header `instanceGuid` that is not on the canvas is created under that guid.

### 2. Push

`mcp__rhino__list_slots` first (`${CLAUDE_PLUGIN_ROOT}/docs/write-scripts/workflow.md` says why), then send the
printed script through `mcp__rhino__run_csharp`, unchanged.

Read every line that comes back:

- `renamed input Places -> Digits (1 wire(s) kept)` — a rename was recognised.
- **`LOST WIRE: …`** — a wired param is gone. Tell the user, unless they asked for it.
- `keeps its stored value 3 (header default: 5)` — a default only fills an empty input.
- **`REPLACED a source changed on the canvas …, saved to <file>`** — somebody edited the
  component on the canvas. Read the saved copy and tell the user what was replaced.
- `FAIL …` — that file changed nothing, unless the line says the component is partly updated.

### 3. Check

Send the same script again with `"push"` changed to `"check"`. It has to be a second call:
the canvas solves after the first one returns.

`ok` means the component matches its file, solved, and raised no error; the line shows what
each output holds. `ok` does not mean the values are right, so read them. `not solved yet,
check again` means just that.

## What it refuses

- **The script editor is open on the component.** A push closes it and loses unsaved edits.
  Ask the user to close it. `--force` overrides, after a 3-second wait; use it only when
  they say so.
- **Two components share the name.** The guids are listed: use `=GUID` or `=all`.
- **The languages differ**, or the target is a compiled component.
- **A type this Rhino does not offer.** The valid ones are listed.

## Notes

- **Wires follow the variable name.** A leftover param of the same type is taken as a
  rename, so renaming *and* retyping one param in a single push drops its wire: push twice.
- **One Undo in Grasshopper takes back one component's push**, compiled code included.
- **Compile errors marked `[hidden on the canvas]`** are real. Rhino drops a C# error that
  sits too far down the file and only shows nulls, so trust the check over the component.
- **Python outputs get no type hint**; a Python component's list-conversion switches are
  left as the user set them, and the check says so when one is off.
- **Icons** resolve against the source file's folder. `.svg` needs macOS `sips`, or a `.png`
  of the same name beside it. A missing icon is a warning.
- **Never improvise a `set_Text` payload instead.** On its own it leaves the params behind,
  can switch off Python's list conversion, and breaks Undo.
- The Rhino tools are missing — stop and ask the user to start the server.
- No slot is listed — ask the user, once per session, whether you may spawn a Rhino
  (`${CLAUDE_PLUGIN_ROOT}/docs/write-scripts/workflow.md`).

Header grammar: `${CLAUDE_PLUGIN_ROOT}/docs/write-scripts/header-reference.md`. After a Rhino
update, or an edit to either file, run the tests: `${CLAUDE_PLUGIN_ROOT}/tooling/README.md`,
"Testing the push".
