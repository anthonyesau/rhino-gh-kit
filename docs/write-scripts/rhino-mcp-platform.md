# The Rhino MCP Platform

McNeel's first-party MCP server for Rhino — the one server this kit talks to. Nothing in
the kit routes through a third-party server.

Measured on **Rhino-MCP-Platform 0.2.1-wip** (Rhino 8.33, 2026-08-13) and re-measured
where marked on **0.3.0** (Rhino 8.35, 2026-09-30), macOS arm64. **0.4.0** was checked
against its source and live tool list (2026-11-04): no tool the kit uses was renamed,
added or removed, and `run_csharp` is unchanged, so the 0.3.0 measurements below were
not re-run. The Platform is pre-1.0 and its tool names are still moving — McNeel's own
shipped subagent definition already references pre-`g1_` names — so **treat a Platform
upgrade as requiring a tool-name re-check**, not a transparent bump.

- Docs: <https://mcneel.github.io/RhinoAI/> (they do not cover slots or the router)
- Source: <https://github.com/mcneel/RhinoAI>, tagged `plugin-v<version>`
- Rhino plugin: `RhinoAI.rhp` from 0.3.0 (`RhinoMcpPlatform` in 0.2.x), id
  `2668d7ed-f507-4a68-8295-8172147a0e39`

## Install and connect

It ships as a **Yak package**, so install it from Rhino's package manager
(`PackageManager` → search *Rhino-MCP-Platform*). **Tick "include pre-releases"** if you
want a prerelease build rather than the latest stable. It lands in the per-user package
tree:

```
~/Library/Application Support/McNeel/Rhinoceros/packages/<rhino-version>/Rhino-MCP-Platform/<platform-version>/
  router/<os-arch>/rhino-mcp-router     ← the payload the plugin stages (below)
```

Both `<rhino-version>` and `<platform-version>` are whatever is actually installed —
don't guess them. List the tree to find the real value:

```bash
ls ~/Library/Application\ Support/McNeel/Rhinoceros/packages/*/Rhino-MCP-Platform/
```

`<os-arch>` is the router build for the machine running Rhino (`osx-arm64`, `osx-x64`,
`win-x64`, …) — there is exactly one subfolder under `router/`.

Four Rhino commands come with it 📖 (0.4.0): **`MCPStart`** (start this document's
listener), **`MCPStatus`**, **`MCPConnect`**, and **`AI`**, which toggles the AI panel
(`AIPanel` is a hidden alias). `MCPSpawn` and the per-agent commands are hidden.

**`MCPConnect` writes the client config entry**: a bare command path to the copy of the
router the plugin stages at a version-free path.

```json
{ "mcpServers": { "rhino": {
    "command": "/Users/<you>/Library/Application Support/McNeel/Rhinoceros/ai/bin/rhino-mcp-router"
} } }
```

A config can point at the package path above instead, but that path embeds the Platform
version, so it breaks on the next update — as a connection error, not as "your config is
out of date", which is a slow thing to debug.

**The staged router is refreshed when the plugin loads, not when Yak installs an
update.** 📖 `RouterStaging.EnsureStaged` runs in the plugin's `OnLoad` (it loads at
Rhino startup) and copies the package's `router/<os-arch>/` folder over `ai/bin/`
wherever a file's size or modification time differs. ✅ So between installing an update
and restarting Rhino, `ai/bin/` still runs the previous router: on 2026-11-04, with
0.4.0 installed and Rhino not yet relaunched, `ai/bin/rhino-mcp-router` was
byte-identical to 0.3.0's. **After a Platform update, restart Rhino, then the MCP
client** — a router process already running keeps the binary it started with.

**Every Rhino version shares `ai/bin/`, and it holds the router of whichever Rhino
loaded the plugin last.** 📖 The staging test is "differs", not "newer", and `ai/` sits
above the per-version package trees, so a Rhino 9 still on 0.3.0 puts 0.3.0's router
back after Rhino 8 staged 0.4.0. Update the Platform in every Rhino version on the
machine. Not tried live. To see which router a config is getting:

```bash
shasum -a 256 ~/Library/Application\ Support/McNeel/Rhinoceros/ai/bin/rhino-mcp-router \
  ~/Library/Application\ Support/McNeel/Rhinoceros/packages/*/Rhino-MCP-Platform/*/router/*/rhino-mcp-router
```

### Slots: which Rhino a call reaches

✅ 0.3.0. The router manages **slots**, one per Rhino, each with an animal name
(`aardvark`, `armadillo`). A name is not a stable handle: the same name has been
seen on two different Rhino processes, and a restarted Rhino came back under a new
one. Read it from `list_slots` each session rather than remembering it. `list_slots`
returns them with `port`, `pid` and `adopted` — **`adopted: true` is a Rhino the user
started** (its listener advertised itself), `false` one the router spawned.

**A call with no `slot` argument can start a second Rhino.** Every tool takes an
optional `slot`; omitted, the call goes to "the Rhino you're already working in", and
if the router knows of none it **auto-spawns a new Rhino** and reports it as
`autoSpawnedSlot` in the result. A Rhino whose listener was never started is invisible
to the router, so it does not count: one session had the user's blank Rhino open, made
a bare `get_context`, and got a freshly spawned second Rhino instead. No setting to
disable auto-spawn was found in the router's flags or strings.

The router finds user-started Rhinos through files 📖: each listener writes
`<pid>-<port>.json` into `~/Library/Application Support/McNeel/Rhinoceros/ai/listeners/`,
rewrites it every 15 s, and writes a `.gone` file when it stops. **Load MCP server at
startup** in the Platform's settings panel (`AutoLoadMCP`, off by default) starts a
listener on every new or opened document, provided at least one agent is enabled in
the same panel. `MCPStart` is then unnecessary. Not tried live.

**So call `list_slots` first**, before any other Rhino tool in a session — it never
spawns. An empty list means no Rhino is listening: ask the user whether you may start one
with `spawn_slot` (once per session is enough), or have them run **`MCPStart`** in theirs,
rather than letting a bare call spawn one. With several slots, pass `slot` explicitly.

The same session saw a router-spawned slot come back as a **fresh Rhino under the same
name** after the MCP servers disconnected and reconnected — Grasshopper closed, plugins
unloaded. Not reproduced; treat state in a router-spawned Rhino as disposable.

**The port is whatever the slot reports, and it moves.** 📖 `RhinoAIHost.TryGetNextPort`
in `RhinoAI.rhp` (0.3.0 and 0.4.0) offers **10500** when this Rhino runs no server yet, and **one
above its own highest port** when it already runs one. A Rhino runs one server per
document, and on macOS each open window is its own document. If that candidate is
already taken, for example by another Rhino, the OS picks a **random free port**. It
does not try the next number up. A document reopened in the same window tries the port
its predecessor freed first, and prints *"Port N was unavailable; MCP server moved to …"*
when it can't have it. `AISettings.StartingPort` exists but nothing reads it. So never
hard-code a port: `list_slots` gives it, and you can confirm with:

```bash
lsof -nP -iTCP:<port> -sTCP:LISTEN
```

> **Don't register the kit's own `.mcp.json`.** The kit ships none, deliberately. Project
> scope shadows user scope, so a project-level `rhino` entry silently hides the user's
> Platform registration and the Platform never surfaces. The tools are plainly
> `mcp__rhino__*`, with no plugin namespacing to resolve.

## The tools

The kit uses these:

| Tool | Use |
|---|---|
| `list_slots` | Which Rhinos the router can reach. **First call of a session** — see [Slots](#slots-which-rhino-a-call-reaches). |
| `run_csharp` | Arbitrary C# against the live document. **The workhorse** — everything the kit does that isn't placing a component. |
| `g1_place_component` | Drop a component by proxy GUID (how a Script Forge gets onto a bare canvas). |
| `g1_get_canvas_graph` | Find objects and see what is wired to what. |
| `g1_solve_graph` | Force a deterministic solve. |
| `g1_search_components` | Look up a proxy GUID by name. |

The rest of the surface — `run_python`, `run_command`, `get_context`, `get_selection`,
`set_selection`, `list_objects`, `get_viewport_image`, `set_camera`, `zoom_to_*`,
`open_doc` / `save_doc` / `close_doc`, `spawn_slot` / `close_slot`,
`g1_connect` / `g1_connect_many` / `g1_apply_graph` / `g1_clear_canvas` /
`g1_describe_component` / `g1_place_slider` / `g1_start`, `ask_user` — exists and works;
the kit simply has no need of it, because a `run_csharp` payload reaches further.

`g1_get_canvas_graph` samples **one item per param**, so it is for *finding* a rig, not
reading one. A multi-line panel or a Script Forge `Log` comes back truncated to its first
line. Read values through `run_csharp` and `VolatileData`.

## Writing a `run_csharp` payload

Eight constraints, each of which has cost real time.

**1. It compiles against Grasshopper — but not against the script plugin.**
`using Grasshopper; using Grasshopper.Kernel;` resolve directly; no
`AppDomain.CurrentDomain.GetAssemblies()` preamble, which older kit payloads all carried.
`RhinoCodePluginGH` (`ScriptVariableParam`, `Python3Component`, `IScriptComponent`) is
**loaded but not referenced** — `using RhinoCodePluginGH.Parameters;` fails with `CS0246`
even though the assembly is right there. Reach those types by reflection, or by
`Type.GetType("RhinoCodePluginGH.Parameters.ScriptVariableParam, RhinoCodePluginGH")`,
which does resolve.

**2. It runs on the UI thread, outside a solution.** `ManagedThreadId = 1`,
`RhinoApp.InvokeRequired = False`. So mutate inline — but **defer `ExpireSolution` into
`ghdoc.ScheduleSolution(5, …)`**. Expiring an object mid-solution trips Grasshopper 8's
*object expired during a solution* guard and locks the canvas. The scheduled solution
fires on its own between MCP calls; `g1_solve_graph` is for determinism, not necessity.

**3. `__rhino_doc__` is the injected `RhinoDoc`: the document whose slot took the
call.** ✅ With one document open it is `RhinoDoc.ActiveDoc` too; with two (Rhino 8.36
Mac, 2026-10-31) each slot's `__rhino_doc__` was its own document while `ActiveDoc`
was the same one from both, so use `__rhino_doc__`. The Grasshopper handle is a
different thing entirely: `Grasshopper.Instances.ActiveCanvas.Document`. An empty
`__rhino_doc__` says nothing about the canvas.

**4. Results come back only as scraped stdout.** `Console.WriteLine` everything you want
to see. On 0.3.0 ✅ a clean run returns `{"payload":"<stdout>"}` and a failure
`{"payload":{"error":"Failed","message":"…"}}`. A `ScheduleSolution` callback fires
*after* the call returns, so nothing it computes can be printed — read post-solve state
in a second call. Stdout has no practical length cap (12.8 KB came back whole).

**Output from an assembly the payload loads needs no capturing** ✅ 0.3.0. Its
`Console.WriteLine` shares the payload's `Console.Out` and arrives in the result, so a
loader can call `asm.EntryPoint.Invoke(…)` without a `Console.SetOut` redirect.

**5. Never print the substrings `error CS`, `Compile Error` or `Exception:`.** The server
sniffs stdout for them ✅ (each one alone, 0.3.0; a bare `Exception` does not match) and,
on a match, reports the run as `"error":"Failed"` and puts the output in `message` —
**starting at the first line that matched. Every line before it is dropped.** Not a
cosmetic mislabel: a successful run is reported as a failure and the head of its report,
usually the part that says what happened, is gone. This is a live hazard whenever you
echo a Script Forge `Log`, compiler diagnostics or a stack trace: filter or mangle those
substrings first (`"error C" + "S"` is enough). A long report is safest written to a
file in the session scratchpad, with one summary line printed.

**6. A throw rolls nothing back.** Mutations made before an exception persist, on both the
Grasshopper and the Rhino side; stdout up to the throw is kept and the exception lands in
`error`. **Make payloads idempotent, or check state before re-running one**, because a
payload that fails halfway leaves a half-applied change.

**7. More than ~2000 characters of compile errors come back as `{"payload":"\n"}`** ✅
0.3.0 — no error, no stdout, nothing to say the payload never ran. Eleven short
`CS0103` errors (1950 characters) are reported; twelve (2126) vanish, as do six long
`CS1061`s. An empty result from a payload that prints on its first line means *it did
not compile*: cut it down, or fix the first error the compiler would report, and retry.

**8. Only the last `#r` directive takes effect** ✅ 0.3.0. With two `#r` lines naming
`Microsoft.CodeAnalysis.dll` and `Microsoft.CodeAnalysis.CSharp.dll` (both loaded in Rhino
but not referenced), the payload compiles against whichever came second — swap them and
the missing reference swaps too. A payload needing two unreferenced assemblies can't get
them this way: reach the second by reflection, or build a DLL with `dotnet build` and
load it (the recipe in [testing-in-grasshopper.md](../ship-a-plugin/testing-in-grasshopper.md)).

### Running a payload from disk

A long payload does not have to be pasted. Rhino can compile and run a file ✅ Platform
0.4.0, Rhino 8.38 and 9.2:

```csharp
using System; using System.IO;
using Rhino.Runtime.Code; using Rhino.Runtime.Code.Languages; using Rhino.Runtime.Code.Execution;
AppDomain.CurrentDomain.SetData("my.args", new[] { "push", "/abs/plan.json" });
RhinoCode.Languages.QueryLatest(LanguageSpec.CSharp).CreateCode(File.ReadAllText("/abs/payload.cs")).Run(new RunContext());
```

Its stdout comes back, and classes and local functions work. Four differences from a
pasted payload:

- **`__rhino_doc__` does not exist** in the file (`CS0103`). Pass the document in through
  `AppDomain.SetData`.
- A top-level `const` must be declared above the first call that uses it.
- Arithmetic is overflow-checked.
- Building or solving a script component replaces `Console.Out`. Keep the original and
  print at the end.

`gh_push.py` prints exactly this for `push-scripts.cs`.

## Opening a file in a spawned Rhino

On macOS a Rhino that `spawn_slot` starts opens with a blank Untitled document. Every
document is its own window with its own MCP listener, so once a file is open beside it
there are two slots, and a call without `slot`, or code that reads
`RhinoDoc.ActiveDoc`, lands in the wrong one. Close the blank one, but only once everything else is in place:

1. `spawn_slot`.
2. `_-Open "<path>"` from an Idle one-shot. It opens a **new** window and a new slot on
   the next port, so `list_slots` again afterwards.
3. Do all setup from the new document's slot first: load Grasshopper, open
   definitions, open panels.
4. Close the blank window **last**: `run_csharp`
   [`tooling/answer-dialogs.cs`](../../tooling/answer-dialogs.cs) with
   `mode = "close-untitled"` **into the new document's slot**. It refuses unless
   exactly one never-saved, empty document is open beside another, and refuses a call
   from the blank document's own slot, which would drop mid-close. It returns before
   the work runs on the next Idle; read each step in
   `~/Library/Logs/rhino-gh-kit-quit.log`.
5. `list_slots`. One slot is left, and it reads `adopted: true` (both did once the
   second window opened), so `close_slot` refuses it from then on: restart with
   `mode = "quit"` instead (next section).

Send nothing more unless it's needed. The first call after the blank window closed has
crashed Rhino when it targeted the closed document (`EXC_BAD_ACCESS` in
`CRhinoDoc::GetMRDocument`), the same crash `RunScript` gives in the table below.

The blank document can read `Modified == true` with nothing in it, for no known reason,
so the payload doesn't rely on `Modified == false`. It finds the window by its
`NSDocument` having no `FileUrl`, not by its title, which is localised and becomes
"Untitled 2" for a second one. ✅ The sequence it runs, measured by hand on Rhino 8.36
Mac, 2026-10-31, from the slot of a file opened with `_-Open`:

| step | result |
|---|---|
| `PerformClose(untitledWindow)` with `Modified == true` and no objects | an `NSSavePanel` sheet appears on the window. Its view tree in Rhino has no buttons, so `mode = "click"` can't answer it |
| `sheet.Cancel(sheet)` (`AttachedSheet` is `AppKit.NSSavePanel`) | the sheet closes and the window stays open |
| next Idle: `UpdateChangeCount(Cleared)`, `Modified = false`, `PerformClose(window)` | the window closes with no prompt; one slot is left (`adopted: true`), and the saved document is untouched (`Modified == false`) |

✅ The mode itself, same day: it closed a clean blank window, and a dirtied one with
its `NSSavePanel` already up, each leaving one slot and one unmodified document; it
refused a call from the blank document's slot and a call with no blank document
open; and `mode = "quit"` quit the Rhino afterwards.

## Restarting a spawned Rhino

Loading a new plugin build means quitting Rhino and starting a fresh one, and on macOS
the quit is where an agent gets stuck: a document with unsaved changes puts a
"save changes?" sheet (Save / Revert Changes / Cancel) on its window, a modified
Grasshopper document raises a modal of its own, and nothing the Platform offers can
answer either. Send [`tooling/answer-dialogs.cs`](../../tooling/answer-dialogs.cs) with
`mode = "quit"` instead. It discards every unsaved change, so it is **only for a Rhino
the agent spawned**, holding files the agent opened:

1. `list_slots`; note the spawned slot's `pid`.
2. `run_csharp` the payload with `mode = "quit"` into that slot. It prints the documents
   whose changes it discards, clears never-saved documents, then quits on the next Idle,
   pressing **Review Changes…** on the alert that two or more dirty documents raise, and
   **Revert Changes** on each document's sheet. The call may come back as an empty-JSON
   error as Rhino goes.
3. `ps -p <pid>` until it is gone, and read `~/Library/Logs/rhino-gh-kit-quit.log` for
   every dialog met and what was pressed. A dialog with none of those buttons is logged
   and left open, with Rhino still answering: `mode = "list"` shows it, and
   `mode = "click"` presses the right button.
4. `spawn_slot`, then reopen what the test needs.

✅ Measured on Rhino 8.36 Mac, 2026-10-31:

- **Rhino autosaves a dirty saved file in place.** About 30 s after an edit, and on
  closing its window, the edit was on disk with nobody saving. So the changes being
  "discarded" may already be in the file, and **Revert Changes** is what puts it back:
  it restored the scratch file byte for byte (hash, size and mtime).
- **Two or more dirty documents raise one app-modal alert first**: *"You have N Rhino 8
  documents with unconfirmed changes"* — Review Changes… / **Quit Anyway** / Cancel.
  Quit Anyway keeps every autosaved change and deletes untitled documents. Review
  Changes… leads to a sheet per document.
- **A never-saved document's prompt is an `NSSavePanel`** ("keep this new document?",
  Delete / Cancel / Save) drawn out of process: its view tree in Rhino is one empty
  `NSView`, so there is no button to press. The payload clears such a document's
  `NSDocument` change count before `_Exit`, which is safe only because it has no file.
- **Grasshopper asks last**, after every Rhino document has closed: a "Grasshopper
  multi-save" window lists each unsaved document with its own save button, and
  **Close** saves nothing. It appeared for a document cleared of `IsModified` earlier in
  the session, and for one `DocumentServer` had stopped enumerating, so the payload
  clears the flag again in the `_Exit` tick and presses Close on that window by title.
- **Each document hosts its own MCP listener.** Once the last Rhino document closes,
  no slot is left: a dialog that appears after that cannot be reached over MCP at all.

With all of this in, a spawned Rhino holding a dirty saved file, a dirty Untitled
document and a modified Grasshopper document quit in under a second with no click, and
the saved file came back byte for byte. With a Grasshopper document re-dirtied as
Rhino closed its documents, the multi-save window appeared and was closed in the same
second, and Rhino quit. What does **not** work, so don't reach for it:

| tried | result |
|---|---|
| `NSWindow.PerformClose` on a dirty saved document | no prompt; the edit is **saved into the file** |
| `RhinoApp.RunScript` from Idle after a document closed | Rhino crashes (`EXC_BAD_ACCESS` in `CRhinoDoc::GetMRDocument`) and the crash reporter fills the user's screen |
| `RhinoDoc.Modified = false`, then `_Exit` | the sheet still appears; a live plugin re-dirties the document in between |
| `NSDocument.UpdateChangeCount(Cleared)` on a saved document | no sheet, but the autosaved changes **stay in the file** |
| `RhinoApp.Exit()` | returns; Rhino keeps running |
| `RhinoApp.RunScript(serial, "_-Close", …)` | hangs for the 300 s MCP timeout and closes nothing |
| `close_slot` | refuses once the slot is re-adopted (`adopted: true`), as it is after closing the spawn's blank Untitled window |
| `kill <pid>` | macOS puts a "Rhino quit unexpectedly" report in front of the user |
| `doc.Save()` before quitting | writes behind the `NSDocument`'s back; a second one in a session raised "could not be autosaved" and "File Is Read-only" sheets |

The same payload answers any sheet or modal window, not only on quit: when a call
hangs or comes back empty, `mode = "list"` says what is open and what it offers. It
cannot answer a Rhino **getter** (`GetPoint`, `GetObject`…) waiting at the command line:
those take no clicks, and `run_csharp` returns empty payloads until a person finishes
or cancels them.

## Benchmarking is fair here

`run_csharp` runs on the **UI thread**, so a solve triggered through it carries no
threading penalty. The hazard to check for in any other server: macOS confines a
background thread's QoS — and the worker threads inheriting it — to efficiency cores, and
an identical solve measured 98 s backgrounded against 2.3 s on the UI thread. There is no
low-QoS thread here to inherit from.

Re-measured 2026-08-13 with a script component burning a fixed CPU load, solved via
`ExpireSolution(true)`:

| trigger | wall clock |
| --- | --- |
| `run_csharp`, Rhino **backgrounded** | 3216 / 3281 ms |
| `run_csharp`, Rhino **frontmost** | 3302 / 3296 ms |
| `RhinoApp.InvokeOnUiThread`, frontmost | 3253 / 3328 ms |

All within 3%, and the same component's `Parallel.For` section ran 4 units in ~680 ms
against 2.5 s serial — real multi-core throughput, so worker threads are not confined
either. Sustained raw compute matched: 5062 ms backgrounded vs 4992 ms frontmost, with no
decay across 5 s of background running (App Nap never engaged).

**So:** numbers from a `run_csharp`-triggered solve are reportable, backgrounded or not,
and `InvokeOnUiThread` buys nothing. Still *time* it rather than assuming — and remember
the solve is synchronous on the UI thread, so a slow one blocks the call until it
finishes.

## Gotchas that look like bugs

- **`ObjectTable.Count` is not the object count.** `__rhino_doc__.Objects.Count()` takes
  the `ICollection<T>` fast path and reports the **undo buffer** — it read 4 with exactly
  one object present, and 3 on a document the enumerator said was empty. Enumerate to
  check a document is clean; don't trust `Count`.
- **`GH_Document.SolutionLocked` does not exist.** The solver switch is
  `GH_Document.EnableSolutions` (**static** and writable); `GH_Document.Enabled` is the
  per-document one. Setting `EnableSolutions = true` **solves synchronously**, so it must
  live in its own calls bracketing a payload — pasted inside one, it runs a solution
  inline and defeats the `ScheduleSolution` deferral above.
- **`GH_DocumentIO.SaveQuiet(path)` does not rebind `FilePath`.** It is the safe way to
  snapshot a document to a scratch path for a reopen test without touching what the user
  has open. To bind a document you *did* mean to save there — one you created — set
  `doc.FilePath = path; doc.IsModified = false;` afterwards: both are public setters, and
  they give it its name and a clean state.
- **Opening Grasshopper can report `"error":"Failed"` and still work.** A `.gha` that fails
  to load prints *"An error occured during GHA assembly loading … Exception
  System.IO.FileLoadException: … Assembly with same name is already loaded"* and the
  sniffer (rule 5) turns the result into a failure, though the editor opens. The cause is
  the same library in two load paths — a loose `Libraries/<Name>.gha` beside an installed
  package of it. Tell the user which file; it is their install, not the payload's.
- **A payload that opens a menu or modal dialog does not return until a person closes
  it**, and the Platform abandons the call after 300 s. A context menu appears above
  every app and closes at the first click elsewhere; an Eto dialog opens *behind* the
  frontmost app, where nobody may notice it. Some Grasshopper APIs open one only when
  they fail, through `Tracing.Assert`, so check their preconditions first. Rhino keeps answering meanwhile: a later
  call runs nested inside the modal loop, against a half-finished operation. Drive the
  code path behind the UI instead — recipe and details in
  [gh-internals.md](../ship-a-plugin/gh-internals.md#menus-and-dialogs-block-the-call-that-opens-them).
  A dialog already open can be read and answered from that later call with
  [`tooling/answer-dialogs.cs`](../../tooling/answer-dialogs.cs) (`mode = "list"`, then
  `"click"`).
- **`screencapture` fails from the agent's shell** with *"could not create image from
  display"* (macOS screen-recording permission). Verify by reading state through
  `run_csharp`, or use the Platform's `get_viewport_image` for a Rhino viewport — not a
  shell screenshot of the Grasshopper window. A Grasshopper canvas renders to a PNG off
  screen with `GH_Canvas.GenerateHiResImageTile`
  ([recipe](../ship-a-plugin/gh-internals.md#rendering-the-canvas-to-an-image)).

## Related

- [`push-scripts`](../../skills/push-scripts/SKILL.md) — how script components reach the canvas over this server.
- [workflow.md](workflow.md) — the short form of the payload constraints, injected by
  the `gh-workflow-guard.sh` hook on a Grasshopper-flavored prompt.
