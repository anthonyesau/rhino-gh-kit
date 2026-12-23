# Grasshopper internals for canvas tools

A compiled plugin that does more than register components — one that reaches into
clusters, swaps another object's attributes, or adds to the canvas's menus — runs into
Grasshopper behaviour the SDK does not document. This doc collects what has been
established about it.

Measured on **Rhino / Grasshopper 8.35.26251, macOS arm64**, with the internals read
from `Grasshopper.dll` decompiled (see [Reading Grasshopper's source](#reading-grasshoppers-source)).
Private members named here are not API: re-check them after a Rhino update.

- ✅ — measured live, driving the real code path (dialogs answered by a person)
- 📖 — read in the decompiled source: the mechanism behind a measured effect

## Clusters

> **Scope:** the kit records how Grasshopper behaves, clusters included. It doesn't fix
> cluster bugs or go looking for them.

A cluster (`GH_Cluster`) wraps a private inner document, `m_internalDocument`, whose
Cluster Input / Output hooks (`GH_ClusterInputHook` / `GH_ClusterOutputHook`) become
the cluster component's params. Copies sharing a `DocumentId` are **entangled**: an
edit committed to one is meant to reach them all.

### Renaming a hook never reaches the cluster's params

✅ Rename a hook inside a cluster and commit it (Save & Close, or `DocumentModified`
from code), and the cluster component keeps the old param names on every entangled
copy — measured through the editor's real Save & Close. Saving and reopening the
file does not fix it either.

`GH_Cluster.UpdateDocument` 📖 rebuilds the params but **reuses** every param whose
hook still exists, found through the private `m_mapping` (a param ↔ hook
`HookParamMap`), and copies no names. Hook → param names are copied only by
`CreateInput` / `CreateOutput`, which run for new hooks only. `GH_Cluster.Read` calls
`UpdateDocument` too, so reopening the file does not fix it.

**Fix** ✅ — copy the names across yourself. Once copied, they survive a save and
reopen, because the reused params keep them:

```csharp
var BF = BindingFlags.NonPublic | BindingFlags.Instance;
var inner = (GH_Document)typeof(GH_Cluster).GetField("m_internalDocument", BF).GetValue(cluster);
var map = typeof(GH_Cluster).GetField("m_mapping", BF).GetValue(cluster);
var getHook = map.GetType().GetMethods()
    .First(m => m.Name == "get_Hook" && m.GetParameters()[0].ParameterType == typeof(Guid));
foreach (var p in cluster.Params.Input.Concat(cluster.Params.Output))
{
    var hook = inner.FindObject((Guid)getHook.Invoke(map, new object[] { p.InstanceGuid }), false);
    if (hook == null) continue;
    p.Name = hook.Name; p.NickName = hook.NickName; p.Description = hook.Description;
}
cluster.Attributes.ExpireLayout();
cluster.OnPingDocument()?.DestroyAttributeCache();
```

**To rename a hook from code, set `CustomName` and `CustomNickName`** ✅ (and
`CustomDescription`). The hook's `Name` / `NickName` / `Description` getters return
the custom value when one is set, else the connected param's. The plain setters write
a base field that the getter ignores while a custom value exists, so they appear to do
nothing.

### Entanglement reaches only one document's top level

✅ A committed edit (`GH_Cluster.DocumentModified`) updates the copies returned by
`OwnerDocument.FindClusters(DocumentId)` 📖, a non-recursive scan of the owning
document's top-level objects. Entangled copies nested inside other clusters, or in
other open documents, keep their old contents and silently diverge.

**Workaround** ✅ — do what `DocumentModified` does for its own family. Write the
committed inner document into a `GH_LooseChunk` once, and give each other copy a
fresh `GH_Document` read from it through the public `UpdateDocument`. Then re-sync
the param names, because `UpdateDocument` reuses params (above).

```csharp
var chunk = new GH_LooseChunk("Document");
committedInner.Write(chunk);
foreach (var copy in strayCopies)
{
    var fresh = new GH_Document();
    fresh.Read(chunk);
    copy.UpdateDocument(fresh);
    // then copy hook names onto the params, as above
}
```

**Comparing serialized bytes is a sound "already in sync" test** ✅
(`chunk.Serialize_Binary()`). Serializing an inner document is deterministic, and
every copy rebuilt by a commit serializes byte-identical. A copy just pasted with
`MutateAllIds` can differ from its original until the next commit, so read a mismatch
as "resync", never as "diverged" — a false mismatch costs only a redundant resync.

**A document built in code never byte-matches its own copy** ✅ — until it has been
written and read back once. An in-memory `GH_Document` serializes its `Name` as `""`
where every read-back copy says `"unnamed"`, and attributes never laid out keep their
default bounds (150 × 20) where a read-back copy's are laid out. A cluster made with
`CreateFromDocument(inMemoryDoc)` therefore never matches an entangled copy of itself.
The first round trip is the only one that changes anything; after it, every further
copy is byte-identical. Tools and test fixtures that assemble cluster contents in code
should round-trip the document once before `CreateFromDocument`:

```csharp
var chunk = new GH_LooseChunk("Document");
built.Write(chunk);
var read = new GH_LooseChunk("Document");
read.Deserialize_Binary(chunk.Serialize_Binary());
var doc = new GH_Document();
doc.Read(read);          // use this, not `built`
```

A cluster made on the canvas (select ▸ Cluster) and then copied does byte-match — the
problem is specific to documents assembled in code.

### A cluster commit raises no event of its own

✅ The only signal is the undo record `DocumentModified` pushes after rebuilding the
family, named **`"Cluster Change"`**. Subscribe to `GH_Document.UndoStateChanged` on
every server document — cluster-editor documents included — and filter on
`e.Operation == GH_UndoOperation.RecordAdded` and `e.Record.Name == "Cluster Change"`.

The record holds one `GH_GenericObjectAction` per rebuilt cluster. Its target is the
private field `m_object_id` on `GH_GenericObjectAction`; resolve it with
`doc.FindObject(id, false)`. Most other object actions — persistent data, nickname
changes — derive from `GH_ObjectUndoAction`, which has its **own, separate** private
`Guid m_object_id` ✅. Walk the action's type hierarchy for a `Guid` field of that name
to cover both. `FindObject(id, topLevelOnly: false)` resolves a component's **param**
too ✅, so a record leads to the exact input it changed.

`UndoStateChanged` for `Undo` / `Redo` fires **after** the record has been applied ✅
(`GH_UndoServer.PerformUndo`), so a handler sees the restored state. Undo restores into
the **same `GH_Cluster` instance** ✅ — `FindObject` returns the same reference — but
reads its whole inner document back, so **clusters nested inside it are new objects**
after an undo or redo. Re-fetch a nested cluster from the parent's inner document
rather than holding a reference across one.

Record counts and names are on `doc.UndoServer` (`UndoCount`, `FirstUndoName`,
`UndoNames`), not on `doc.UndoUtil`.

### The undo action holds the other side of the commit

`GH_GenericObjectAction` derives from `GH_ArchivedUndoAction`, whose protected
`byte[] m_data` is the object serialized into a `GH_LooseChunk("data")` 📖. Each undo
and redo swaps it with the live state (`Internal_Redo` just calls `Internal_Undo`), so
**after any operation it holds the state from the other side of it**: the "before"
after a commit or a redo, the "after" after an undo. A detached copy reads back ✅:

```csharp
var mData = typeof(GH_ArchivedUndoAction).GetField("m_data", BindingFlags.NonPublic | BindingFlags.Instance);
var chunk = new GH_LooseChunk("data");
chunk.Deserialize_Binary((byte[])mData.GetValue(action));
var before = new GH_Cluster(); before.CreateAttributes();
before.Read(chunk);   // in no document, with its full inner document
```

This is how to tell what a commit actually changed — for instance, which nested
clusters differ between "before" and "after" by `DocumentId` and serialized bytes.
That comparison is stable between a read-back "before" and a freshly committed "after"
✅.

### A cluster's inputs: their type, and matching them across copies

`GH_Cluster.CreateInput(hook)` 📖 makes each new input param as:

- a duplicate of the hook's **single recipient's** param type — a `Param_Number` when
  the hook feeds a Number param;
- with several recipients, the type they share, emitted by the component server;
- otherwise a `Param_GenericObject`;

then sets `Optional = true` and a new `InstanceGuid`. So a cluster input can hold
persistent data ("defaults") exactly when that type can, and the type is decided inside
the cluster.

Entangled copies are read from the same serialized contents, so **their hooks share
`InstanceGuid`s** ✅. `m_mapping.get_Hook(paramGuid)` ([above](#renaming-a-hook-never-reaches-the-clusters-params))
gives the hook id, and that id finds the same input on another copy even after params
were reordered.

### Which file a document belongs to

A cluster editor's document has `Owner` = the cluster (see
[below](#grasshoppers-own-ui-handlers-can-be-driven-from-code)), and so does a
cluster's **inner** document 📖 (`Owner = this`, `Nested = true`). A cluster nested in
another answers `OnPingDocument()` with the **inner** document ✅ — whichever document
it was added to. So one loop finds the top-level document — the file — for any
document: a top-level one, an editor, an editor opened inside an editor, or an inner
document ✅:

```csharp
static GH_Document FileOf(GH_Document doc)
{
    for (int i = 0; doc != null && i < 64; i++)
    {
        if (!(doc.Owner is GH_Cluster owner)) return doc;
        var parent = owner.OnPingDocument();
        if (parent == null || ReferenceEquals(parent, doc)) return doc;
        doc = parent;
    }
    return doc;
}
```

Any "only in this file" scope needs it: editing a nested cluster from inside its
parent's editor commits in the *editor* document, so treating editors as separate files
cuts the main document off.

### Removing a cluster from a document destroys its contents

✅ `GH_Cluster.RemovedFromDocument` disposes `m_internalDocument` and nulls it.
`tempDoc.RemoveObject(c)` followed by `target.AddObject(c)` leaves a cluster with no
contents and `DocumentId == Guid.Empty`. To move objects between documents use
`target.MergeDocument(source)`, which is how Grasshopper's own paste does it.

### Copy, paste and entanglement from code

✅ Each measured live:

- **`GH_ClipboardType.Local` belongs to one `GH_DocumentIO` instance** (the instance
  field `m_localClipboard`). `Copy` and `Paste` must go through the same instance —
  a second instance's `Paste` returns `false`. The system clipboard is left alone.
- **`MutateAllIds()` keeps each cluster's `DocumentId`**, so pasted copies stay
  entangled with their original.
- **To disentangle, assign `GH_Cluster.DocumentId`** (public setter).
  `GH_Document.SetDocumentID` is internal.

### Reading a cluster's contents without UI

✅ `GH_Cluster.Document(password)` returns `null` for a password-protected cluster
unless given the right password; it never prompts (`RequestPassword` is the method
that shows a dialog). To read contents regardless of a password, read the private
`m_internalDocument`.

### Copies of a stale cluster are stale too

`GH_Cluster` is an `IGH_VariableParameterComponent`, so `Read` 📖 restores its params as
saved, and `UpdateDocument` then reuses them through `m_mapping`. A cluster whose
param names were [stale](#renaming-a-hook-never-reaches-the-clusters-params) when it
was copied, saved or made into a User Object arrives with the same stale names ✅ —
measured for a paste and a User Object. Fix them on arrival, in an
[`ObjectsAdded` handler](#objectsadded-fires-before-the-undo-record-and-the-solve).

**Making a cluster User Object from code** ✅: `GH_UserObject.SetDataFromObject(cluster)`
leaves `BaseGuid` empty. Set `uo.BaseGuid = GH_Cluster.ClusterComponentId` yourself,
then check `Instances.ComponentServer.EmitObject(uo.BaseGuid) != null` before calling
`InstantiateObject()`. With no base type it fails through `Tracing.Assert`, which
opens a [modal dialog](#menus-and-dialogs-block-the-call-that-opens-them) ✅.

### Explode Cluster loses output wires on undo, and input values always

**Undoing an explode brings the cluster back with its outputs unwired** ✅.
`GH_Cluster.ExplodeCluster` 📖 first moves every wire leaving the outputs onto the
exploded params (`ReplaceSource` on each recipient) and records nothing for it. Only
then does it build `GH_RemoveObjectAction(this)`, which snapshots the wires the cluster
has left: its inputs. Undo re-adds the cluster from that snapshot, and removing the
exploded objects takes the downstream wires with them. Redo is fine.

**Fix** ✅ — add the missing action to Grasshopper's own record:

1. Before exploding, note each output wire as `new GH_WireTopology(output, recipient)`,
   which keeps both ids and the wire's index among the recipient's sources.
2. Call `ExplodeCluster()`, catching the record named **`"Explode Cluster"`** from
   `UndoStateChanged` (`RecordAdded`).
3. `record.Actions.Insert(0, action)` — `Actions` is a public `IList`. The action's
   `Internal_Undo` calls `EnsureConnection(doc)` on each wire, lowest source index
   first, and ignores the exception it throws when an end is gone; its `Internal_Redo`
   does nothing.

A record undoes its actions **last to first**, so the action at index 0 runs once the
cluster is back and the exploded objects are gone, and each wire returns at its old
source index.

To cover the right-click item, replace it with one that does what Grasshopper's
`MenuExplodeClusterClicked` 📖 does: the public `RequestPassword`, the explode, a canvas
redraw, then `NewSolution(false)`.

**Values set on the cluster's inputs are dropped** ✅. For each input, `ExplodeCluster` 📖
copies only the input's sources onto the params its hook fed, never its persistent data.
With nothing wired into the input, those params fall back to whatever persistent data
they hold themselves, so the exploded contents can compute a different result.

## Referenced clusters

A cluster can reference a `.ghcluster`, `.gh` or `.ghx` file (`FilePath` is set). Its
right-click menu then offers Update when the file has changed, and committing an edit
rewrites the file ([below](#grasshoppers-own-ui-handlers-can-be-driven-from-code)).

### Importing a `.ghcluster` drops its name, description and icon

✅ Drag a `.ghcluster` onto the canvas, or use File ▸ Insert Cluster Into File…, and
the new cluster is called "Cluster", with the default description and icon, whatever
the file was exported as.

Both paths call `new GH_Cluster().CreateFromFilePath(path)` 📖, and its
`ReadGhClusterFile` reads the file into a temporary cluster and copies across only the
author, the password and the inner document. The identity is still in the file: a
`.ghcluster` is a `GH_LooseChunk("Cluster")` written by `GH_Cluster.Write`, with `Name`,
`NickName`, `Description` and the `IconOverride` bitmap at its root ✅. **Fix** ✅:

```csharp
var root = new GH_LooseChunk("Cluster");
root.Deserialize_Binary(File.ReadAllBytes(cluster.FilePath));
string name = null, nick = null, desc = null;
if (root.TryGetString("Name", ref name)) cluster.Name = name;
if (root.TryGetString("NickName", ref nick)) cluster.NickName = nick;
if (root.TryGetString("Description", ref desc)) cluster.Description = desc;
if (root.ItemExists("IconOverride")) cluster.SetIconOverride(root.GetDrawingBitmap("IconOverride"));
```

The import is referenced (`FilePath` set, `UpToDate`), and it **keeps the file's inner
`DocumentId`** ✅. So every import of one file is in one entangled family, and so is the
cluster the file was exported from, if it is in the same document.

Grasshopper does not load `.ghcluster` files as toolbar items:
`GH_ComponentServer.LoadGHCLUSTER` returns `false` 📖.

### File state lives in the internal `GH_ClusterFile`

`GH_Cluster.FilePath` and `Synchronisation` are read from the private field `m_file`,
an internal `GH_ClusterFile` 📖 with `Path`, `Hash` (a `Guid` hash of the file),
`Synchronization` and `UpdateToCurrentFile()`. Setting `Path` resets the hash to
`Guid.Empty` and the state to `Unset`. The getter computes the state once, caches it
in the private `m_sync` and recomputes only while that is `Unset`. A `GH_FileWatcher`
sets `m_sync = OutOfDate` when the file's hash changes.

- **Copying contents into another copy that references the same file leaves its old
  hash** ✅. After `UpdateDocument`, the copy still reads `OutOfDate`, a false badge,
  until `UpdateToCurrentFile()` is called on its `m_file`.
- **A commit records before it writes** ✅. `DocumentModified` pushes
  `"Cluster Change"` and only then writes the file and calls `UpdateToCurrentFile()`
  on the family. A `RecordAdded` handler still sees the old file, so defer any hash
  work, for example to `RhinoApp.Idle`.
- **Watcher callbacks wait for the UI thread** 📖: `GH_FileWatcher` marshals them
  through `Control.Invoke` on the editor. A `run_csharp` payload holds that thread, so
  a file change is never seen inside the call that made it ✅. That holds even after
  two seconds of `Application.DoEvents()`; the change shows from the next call on. A
  copy whose state was never read computes it fresh. A test that needs `OutOfDate`
  inside one call has to set `m_sync` itself.

### Update leaves the param names stale

✅ Right-click ▸ Update on an out-of-date cluster (`MenuUpdateReferenceClicked`) calls
`CreateFromFilePath` on every member of the family. That runs `UpdateDocument`, which
[reuses params](#renaming-a-hook-never-reaches-the-clusters-params), so a hook
renamed in the file is renamed inside every copy but not on the component. It records
**`"Update Cluster"`**, with one `GH_GenericObjectAction` per member, so handle it
like [`"Cluster Change"`](#a-cluster-commit-raises-no-event-of-its-own). Like a
commit, it reaches only the [top level of one document](#entanglement-reaches-only-one-documents-top-level):
a referenced copy nested in another cluster keeps the old contents and stays
`OutOfDate` ✅.

On a cluster whose file is missing, Update opens a file dialog instead, re-targets the
family, and records **`"Reference Cluster"`** with one `GH_GenericObjectAction` per
member ✅.

**Update throws if any copy in the family references no file** ✅. That happens after
a plain Export… whose file is then imported into the same document, because the import
[keeps the `DocumentId`](#importing-a-ghcluster-drops-its-name-description-and-icon).
That member reaches `CreateFromFilePath(null)`, which throws `ArgumentNullException`,
and no undo record is pushed. Any members before it in document order have already
been re-read 📖.

### Four operations give a new `DocumentId`, and none reaches nested copies

| menu item | undo record | what gets a new `DocumentId` |
|---|---|---|
| Properties… | `"Cluster Properties"` | the top-level family, which also takes the edited name ✅ |
| Internalise | `"Cluster Frabbing"` (sic) | the top-level family, which also drops its file reference ✅ |
| Export & Reference… | `"Plünk Cluster"` (sic) | **only the clicked copy** ✅ |
| Disentangle | `"Disassociate Cluster"` | the clicked copy ✅ |

A copy nested inside another cluster keeps the old id in every case ✅, so it silently
leaves the family. Properties is the surprising one: **renaming a cluster disentangles
its nested copies.**

**Export & Reference disentangles the clicked copy from every other copy** ✅.
`MenuExportAndLinkClicked` 📖 sets the clicked copy's `DocumentId` *before* it asks for
the family, so the family is that one copy. The other top-level copies keep the old id
and no file reference. Its `GH_ClusterDocumentIdAction` is also created after the
change, so it holds the new id: undo takes the file reference away again but **never
restores the old id** ✅. If you need the old id, note it before the operation, for example when the
cluster's context menu opens.

Each record holds, per member, a `GH_Cluster.GH_ClusterDocumentIdAction` (public),
paired with a `GH_ClusterPropertiesUndoAction` for Properties or a
`GH_ClusterReferenceAction` for Internalise and Export & Reference ✅. Disentangle's
record holds the id action alone ✅. Its private `Guid m_id` is the id from
the other side of the operation, swapped on every undo and redo 📖. Its target is the
`GH_ObjectUndoAction`'s own private `m_object_id` ([above](#a-cluster-commit-raises-no-event-of-its-own)).

## Params and persistent data

### `SolutionExpired` is raised on the top-level object only

`GH_DocumentObject.OnSolutionExpired` 📖 raises the event on the object itself only
while its attributes are top-level; otherwise it forwards to
`Attributes.GetTopLevel.DocObject.OnSolutionExpired`. So **a component's input or output
param never raises `SolutionExpired`** ✅ — a listener on `cluster.Params.Input[0]` never
fires, however often the param expires. Subscribe to the owning component and check
which param changed.

### Setting persistent data: the undo record comes first

Every way of setting a param's persistent data 📖 — `SetPersistentData` (all
overloads), Set one / Set multiple, Manage collection, Clear values, the multiline
editor, Internalise data — records the undo event **first**, then changes
`PersistentData`, then raises `OnObjectChanged` and expires. So an `UndoStateChanged`
handler that sees `RecordAdded` for such a record still reads the **old** value. The
reliable after-change signal is the owning component's next `SolutionExpired`.

For **Undo and Redo** it is the other way round: `GH_PersistentDataAction` restores the
data before `UndoStateChanged` reports the operation, so a handler can act at once.

**Pattern** ✅ — on `RecordAdded`, arm a one-shot `SolutionExpired` handler on the owning
component that unsubscribes on its first fire. Keep armed handlers in a dictionary so
`Detach` can remove any that never fired. On Undo and Redo, act immediately.

Two traps 📖✅:

- **`SetPersistentData(T)` and `SetPersistentData(IEnumerable<T>)` append** to the
  existing data (as does `params object[]`, which forwards to the list overload). Only
  `SetPersistentData(GH_Structure<T>)` replaces it.
- **Clearing `PersistentData` yourself before `SetPersistentData(item)`** puts the clear
  *before* the undo snapshot, so undo restores the cleared state, not the old value. To
  replace a value with working undo, build a `GH_Structure<T>` and use that overload.

### Small traps

- **`GH_Document.AddObject` marks the document modified** ✅, so a test cannot assert
  "not modified" on a fixture it just populated.
- **`GH_SettingsServer.ConstainsEntry(string)`** is Grasshopper's spelling; there is no
  `ContainsKey`. `DeleteValue(key)` restores "absent" ✅.

## Adding and pasting objects

### `ObjectsAdded` fires before the undo record and the solve

`GH_Document.AddObject(obj, update)` 📖 runs `AddedToDocument`, then raises
`ObjectsAdded`, then starts `NewSolution` when `update` is true. A handler runs before
the solve ✅. `MergeDocument` raises `ObjectsAdded` once at its end 📖.

Grasshopper's callers record their undo step **after** the add 📖: the editor's Paste
(`MergeDocument`, then `RecordAddObjectEvent("Paste", …)`) and Insert Clusters
(`AddObject`, then `"Insert Clusters"`). So a handler runs before that record exists
✅. A `GH_AddObjectAction` serializes its object only when it is undone 📖, so **a
handler's changes need no undo record of their own**: undo then redo brings back the
object as the handler left it ✅.

### Pasting from code needs `MutateAllIds()`

✅ `target.MergeDocument(clip)` throws `ArgumentException: An item with the same key
has already been added` when an object or param in `clip` has an id that `target`
already holds. It throws only once `target` has built its lookup cache, which any
`FindObject` call does. And it throws **after** the object has been added to
`target`'s object list, while the object is still listed in `clip`, so it leaves a
broken document.

The usual way to get there is a cluster `Read` from another cluster's chunk. Its
params keep their `InstanceGuid`s even after `NewInstanceGuid()` on the cluster ✅.
Call `clip.MutateAllIds()` first, as the editor's paste does 📖. That keeps each
cluster's `DocumentId` ✅, so the paste stays [entangled](#copy-paste-and-entanglement-from-code).

### Copied objects keep proxy sources

✅ An object copied on its own with `GH_DocumentIO` keeps each wired input's sources as
`GH_ProxyParameter`s, each with its own `InstanceGuid` and a `ProxyGuid` naming the
original source. `SourceCount` counts them and `Sources[i]` returns them. What happens
next depends on how the copy is added:

- `MergeDocument(doc)` resolves and removes proxies, so the copy is **wired to the
  original's source** at once when that source is in the document ✅. That overload
  means `resolveProxies: true, removeProxies: true`.
- `MergeDocument(doc, false, false)` and `AddObject` leave the proxies in place ✅.

A proxy left in place turns into a real wire whenever `GH_Document.RepairProxySources()`
runs. That happens on the **redo of any `GH_AddObjectAction`**, an unrelated one
included ✅ (an undo does not ✅), in `MergeDocument` with `resolveProxies`, and when a
document is read 📖. So a wire can appear long after the paste: after an unrelated
⌘⇧Z, or on reopening the file. `param.RemoveAllSources()` removes proxies too ✅. Call
it in `ObjectsAdded` to place a copy unwired.

## Canvas UI

### Adding context-menu items to objects you don't own

Grasshopper has no extension point for another object's context menu:
`GH_Canvas.Canvas_MouseUp` 📖 builds it inline from `DocObject.AppendMenuItems`. Before
that, though, it offers the mouse-up to the object's attributes
(`MouseUp_InactiveObject` → `RespondToMouseUp`), and a `GH_ObjectResponse.Handled`
result ends the event.

**Recipe** ✅ — swap in a subclass of the object's own attributes class (for clusters,
`GH_ClusterAttributes`, which is public and unsealed) and override
`RespondToMouseUp`. On a context click:

1. Build the menu the way the canvas does: `AppendMenuItems` into a
   `GH_CanvasMenuStrip`. That class is internal, so create it with
   `Activator.CreateInstance(type, nonPublic: true)`. Its `ProcessCmdKey` routes
   Enter to the item under focus, which is what commits an edit in the nickname box
   ✅. Each character typed there records its own undo.
2. Insert your items.
3. Show the menu and return `Handled`.

```csharp
public override GH_ObjectResponse RespondToMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e)
{
    bool context = e.Button == MouseButtons.Right
        || (e.Button == MouseButtons.Left && Control.ModifierKeys == Keys.MacControl);
    if (!context) return base.RespondToMouseUp(sender, e);
    var type = typeof(GH_Canvas).Assembly.GetType("Grasshopper.GUI.Canvas.GH_CanvasMenuStrip");
    var menu = (ContextMenuStrip)Activator.CreateInstance(type, nonPublic: true);
    Owner.AppendMenuItems(menu);
    GH_DocumentObject.Menu_AppendSeparator(menu);
    GH_DocumentObject.Menu_AppendItem(menu, "My item", OnMyItem);
    menu.Show(sender, e.ControlLocation);
    return GH_ObjectResponse.Handled;
}
```

The resulting menu is the stock one (Enabled, Bake…, Edit Cluster…, … Help…) with
the new items after it.

**A context click**, as the canvas tests it ✅: `MouseButtons.Right`, or
`MouseButtons.Left` with `Control.ModifierKeys == Keys.MacControl` — a real Ctrl-click
arrives exactly so. The decompiled source shows the modifier as the literal `524288`.

**When swapping attributes, re-link every param** ✅ —
`p.Attributes = new GH_LinkedParamAttributes(p, newAttrs)`. Layout alone does not show
the need: the component positions its params itself, so they draw in the right
place either way. But an un-relinked param's `GetTopLevel` is still the discarded
attributes, so anything walking from a param up to its component — selection state
among it — reaches an orphan. Carry over `Pivot` and `Selected` too.

**Attributes are not serialized by type** ✅: a document written and read back holds
plain `GH_ClusterAttributes`, so a saved file carries no trace of the swap. Re-apply
it on all three of these ✅:

- `DocumentServer.DocumentAdded` — a document arriving in the server (a file
  opening, the cluster editor opening) raises this and no per-object event;
- `GH_Document.ObjectsAdded` — `AddObject`, paste (`MergeDocument`) and undoing a
  delete each raise it;
- `GH_Canvas.DocumentChanged` — fires as the canvas switches to and from a cluster
  editor; a backstop for the other two.

### Menu item tooltips never show on macOS

✅ On Rhino 8 for Mac, hovering over a Grasshopper menu item shows nothing, even when
`ToolStripItem.ToolTipText` is set and reads back from the item. This happens on
items added to the editor's main menu, on items added to an object's right-click
menu (`GH_CanvasMenuStrip`), and on Grasshopper's own items. Both menus are native
`NSMenu`s on macOS, and the tooltip does not reach them. Whether the same tooltips
show on Windows has not been checked.

- **Put nothing a user needs into a tooltip.** A Mac user never sees it.
- **Put anything essential in the item's text.** A count goes in the name ("Refresh 3
  Labels"), not in the tooltip.
- **Name each item so it makes sense with no explanation.** For a Mac user, the only
  other place to find out what it does is the plugin's own docs.
- Setting the tooltip anyway costs nothing, and it may give Windows users extra detail.

### Menus and dialogs block the call that opens them

✅ Rhino's macOS WinForms shim implements `ToolStripDropDown.Show` as a native
`NSMenu` pop-up, and Eto's `ShowModal` runs a modal session; both are synchronous.
A `run_csharp` payload that opens either waits until a person closes it, and the
Platform gives up on the call after 300 s while Rhino goes on waiting. Neither stops
Rhino answering: a later `run_csharp` call runs on the UI thread **nested inside the
modal loop**, with the half-finished operation still on the stack beneath it — so
it reads state mid-operation.

They surface differently, which matters when the person at the keyboard is in
another app:

| opened by the payload | appears | closes when |
|---|---|---|
| a context menu (`NSMenu`) | above every app, over the canvas | an item is chosen, Enter in the name box, Escape, or a click anywhere else |
| an Eto dialog (a password prompt, the "save changes?" prompt) | **behind** the frontmost app | a person switches to Rhino and answers it |

The corollary is useful: if such a call returns, no menu or dialog is still open.

**Some Grasshopper APIs report failure with a modal.** `Tracing.Assert` ✅ shows a
"Grasshopper breakpoint" dialog with the message, a call stack, a "Do not show this
message again" box and a Close button. It blocks the call in the same way, and the API
returns its failure value only once a person closes it. Check
preconditions before calling an API that reports failure this way, such as
[`GH_UserObject.InstantiateObject`](#copies-of-a-stale-cluster-are-stale-too). If a
`run_csharp` call times out, assume a dialog is open and ask the person before
retrying.

**For live tests**, give the plugin a static interceptor that receives the built
menu instead of showing it (`if (Interceptor != null) Interceptor(menu); else
menu.Show(…)`), then drive the real path through the private `Canvas_MouseUp`:

```csharp
var ctl = canvas.Viewport.ProjectPoint(centreOfTargetInCanvasSpace);
typeof(GH_Canvas).GetMethod("Canvas_MouseUp", BindingFlags.NonPublic | BindingFlags.Instance)
    .Invoke(canvas, new object[] { canvas, new MouseEventArgs(MouseButtons.Right, 1, (int)ctl.X, (int)ctl.Y, 0) });
```

The target need not be on screen. **Lay a newly added object out before
hit-testing it**: until `Attributes.PerformLayout()` runs, its `Bounds` are a stale
default at the canvas origin (150 × 20), not where its pivot says.

When a test does need a person to answer a dialog, open it from a one-shot timer
(`RhinoApp.InvokeOnUiThread` from a `System.Threading.Timer`) so the payload returns
at once, tell them to switch to Rhino, and read the outcome in a later call.

### Grasshopper's own UI handlers can be driven from code

✅ For exercising the real paths in a test:

- **`GH_Cluster.EditClusterAsSeparateDocument()`** (public) opens the cluster
  editor: the canvas switches to a new server document whose `Owner` is the cluster,
  keeping the hooks' `InstanceGuid`s.
- **`GH_Canvas.MenuSaveClusterReturnToParentClicked(null, EventArgs.Empty)`**
  (private) is the editor's **Save & Close**. It runs `UpdateAllSubsidiaries`,
  `CloseAllSubsidiaries`, then `DocumentModified` (the `"Cluster Change"` record),
  then returns the canvas to the parent and removes the editor document. Params are
  reused, so wires survive. `DocumentModified` also **rewrites the file** when the
  cluster is linked to a `.gh`, `.ghx` or `.ghcluster` (measured for `.gh` and
  `.ghcluster`; an unlinked cluster writes nothing) — only drive it on a cluster you
  created.
- **`cluster.DocumentModified(editedDoc)`** commits without opening the editor ✅, where
  `editedDoc = GH_Document.DuplicateDocument(<m_internalDocument>)`, then edited. It
  rebuilds the family in the owning document and pushes `"Cluster Change"`
  (`UndoStateChanged`: `ClearRedoStack`, then `RecordAdded`). It is what Save & Close
  calls, minus the editor, and needs no canvas; the file-rewrite caveat above applies.
- **A right-click without a mouse** ✅: call
  `attrs.RespondToMouseUp(canvas, new GH_CanvasMouseEvent(controlPoint, canvasPoint, MouseButtons.Right, 1, 0))`
  at the centre of the object's own `Bounds` — that constructor needs no viewport. Run
  `ExpireLayout()` and `PerformLayout()` first or `Bounds` may be stale. With a menu
  interceptor ([above](#menus-and-dialogs-block-the-call-that-opens-them)) it returns
  the built `ToolStripDropDown`, and `item.PerformClick()` runs the real handler. Set
  `canvas.Document` to the object's document for the duration (handlers check
  `sender.IsDocument`) and restore it after.
- **`MenuDiscardClusterReturnToParentClicked`** is **Discard & Close**, and it asks
  first: `GH_DocumentIO.SubsidiaryDocumentSavePrompt` shows "Do you want to save the
  changes?" (No / Yes / Cancel), which blocks the call [as above](#menus-and-dialogs-block-the-call-that-opens-them).
  **No** closes the editor without committing, **Yes** is Save & Close, **Cancel**
  stays in the editor.
- **Opening the editor on a password-protected cluster prompts for the password**
  (`RequestPassword`, an Eto dialog). **Cancel** opens nothing.

**If Save & Close or Update does rename a cluster's params, or a nested copy follows
a commit, an installed canvas tool is fixing [the rename problem](#renaming-a-hook-never-reaches-the-clusters-params)
or [the top-level limit](#entanglement-reaches-only-one-documents-top-level)**.
Switch it off before measuring stock behaviour. A tool built to the
[test-load recipe](#testing-a-canvas-tool-without-a-restart) has a static `Detach()`
for that and an `Attach()` to restore it. List what is loaded with
`Instances.ComponentServer.Libraries` (skip `IsCoreLibrary`).

### The canvas search box

Double-clicking empty canvas opens `GH_PopupSearchDialog`, the box that places a
component by name.

**It has no extension point, but a canvas validator runs just before it opens.**
`GH_Canvas.ShowComponentSearchBox(Point screen)` 📖 asks every canvas validator
`CanShowComponentSearchBox(at)`, then creates the dialog and shows it, all in one call.
Nothing is raised once the dialog exists. To act on it, subclass `GH_CanvasValidator`,
add it with `canvas.AddValidator(v)` (which hands it the canvas), return `true`, and
post the work with `Canvas.BeginInvoke`. By the time that runs, the dialog is open ✅.

- **A validator gets screen coordinates from `ShowComponentSearchBox`** ✅. A
  double-click asks the validators **twice** ✅: first with the canvas location, then
  again inside the parameterless `ShowComponentSearchBox()` with `Cursor.Position`, in
  screen coordinates. So a synthesized double-click opens the box at the real cursor.
  Whatever a validator starts has to be idempotent.
- **Work posted with `BeginInvoke` does not run inside the `run_csharp` call that
  opened the box** ✅, because the payload holds the UI thread. It has run by the next
  call.

Useful private members of the dialog 📖:

| member | what |
|---|---|
| `txtSearch` | the `TextBox` (an internal property); setting `Text` re-lists at once ✅ |
| `HitList` | `List<GH_Hit>`, the results; `GH_Hit` is a private nested class with fields `_Weight`, `_Cluster`, `_Proxy`, `_Region` |
| `SelectedIndex` | the highlighted result |
| `InsertComponent()` | places the selected result and closes the box ✅ |
| `PopulateHitListFromServer(string)`, `PopulateHitListFromClusters(string)` | the two listing passes |
| `m_implied` | set when the text is a number, `=…` or similar |
| `_inserted` | set at the start of `InsertComponent`, before `AddObject` |
| `ItemHeight` | static, the row height |

A `TextChanged` handler added after construction runs after the dialog's own, so it
can re-order or replace the results.

**The box also lists the document's clusters, badly.** `PopulateHitListFromClusters`
lists the current document's top-level clusters as "Name (cluster)" ✅, with three
bugs:

- **Every entangled copy is a separate result** ✅, with nothing to tell them apart.
  The method builds a `HashSet<Guid>` of `DocumentId`s, apparently to list each family
  once, but never adds to it 📖.
- **It adds one result per word typed** ✅, each weighted against the whole text with
  a growing weight. The duplicates with lower weights usually fall off the visible
  list.
- **Clusters that don't match are listed too** ✅, at weight 0, below everything else
  when there is room.

The only report found is an unanswered forum post,
<https://discourse.mcneel.com/t/hide-cluster-from-text-search-list/141062>.

**Placing a cluster from the box pastes a full copy of the one picked, and records no
undo** ✅. `InsertComponent` copies, pastes and `MutateAllIds()`s the picked cluster,
then calls `AddObject` 📖. So the new copy:

- stays entangled with the copy picked (the same `DocumentId`), which is the intent;
- keeps that copy's input sources as [proxies](#copied-objects-keep-proxy-sources),
  which become real wires at the next redo or reopen;
- keeps that copy's input persistent data and its nickname;
- gets **no undo step**. A component placed from the box records `"Add <Name>"`
  through `InstantiateNewObject` 📖.

**To drive it from `run_csharp`** ✅: call
`canvas.ShowComponentSearchBox(canvas.PointToScreen(pt))`, find the dialog in
`Application.OpenForms` ([below](#finding-a-dialog-grasshopper-opened)), set
`txtSearch.Text`, read `HitList`, then set `SelectedIndex` and invoke
`InsertComponent()` by reflection. If you don't insert, close it with
`dialog.Close()`. To see anything a validator posted, open the box in one call and
work with it in the next.

### A cluster editor's canvas color

`GH_Painter.DrawCanvasFill` and `DrawCanvasGrid` 📖 hard-code the background to
(165, 185, 235) and the grid to (0, 0, 100) for any document with an `Owner`, whatever
`GH_Skin` says. So no skin setting changes it. `DrawBackground` 📖 skips both on a mono
canvas (`GH_Skin.canvas_mono`) and in `GH_CanvasMode.Thumbnail`.

**To change it, paint over it** ✅ (Rhino 8.36). `GH_Canvas.Regen_DrawBackGround` 📖
raises `CanvasPaintBackground` after the painter finishes and before groups, wires and
objects. An opaque fill in that handler replaces Grasshopper's. It covers the grid and
the shaded edge too, so draw your own grid, and call the private
`GH_Painter.DrawCanvasShadowEdge(GH_Viewport, RectangleF)` for the edge.

`GenerateHiResImageTile` [below](#rendering-the-canvas-to-an-image) 📖 clears to the
color it is given and draws only the middle ground: no canvas fill or grid, and no
`CanvasPaintBackground`. So it cannot show or check a color painted this way.

### Rhino's color picker

✅ Measured on Rhino 8.36. In Rhino, `Eto.Forms.ColorDialog` is handled by
`Rhino.UI.Controls.RhinoColorDialogHandler`.

- **It is modal.** `ShowDialog` holds a `run_csharp` call until a person answers it
  ([above](#menus-and-dialogs-block-the-call-that-opens-them)).
- **`ColorChanged` fires as the person picks,** so a handler can preview the color
  live.
- **Cancel restores the color through `ColorChanged` too.** So that event never means
  "chosen". Decide that from what `ShowDialog` returns.

Opening it from a `RhinoApp.Idle` one-shot gave **two pickers in a row, and no canvas
repaint in the first**. The plugin's real menu item gave one picker with a working
preview. The cause is unknown, and the one-shot timer
[above](#menus-and-dialogs-block-the-call-that-opens-them) was not tried. Test the
preview through the real menu item.

### Finding a dialog Grasshopper opened

✅ On macOS, `Form.OwnedForms` is empty under Rhino's WinForms shim, even for a form
shown with `Show(owner)` whose `Owner` reads back as that owner. Find it in
`Application.OpenForms` instead, by type name (`GH_PopupSearchDialog`, for example).

### Rendering the canvas to an image

✅ `GH_Canvas.GenerateHiResImageTile(GH_Viewport vp, Color background)` renders any part
of a document to a `Bitmap`, off screen. It checks a result visually without a
screenshot, which the agent's shell [cannot take](../write-scripts/rhino-mcp-platform.md#gotchas-that-look-like-bugs):

```csharp
var bb = doc.BoundingBox(false);
var vp = new GH_Viewport(canvas.Viewport) { Zoom = 1f };
vp.Width = (int)bb.Width + 40; vp.Height = (int)bb.Height + 40;
vp.Tx = (int)(-bb.X + 20); vp.Ty = (int)(-bb.Y + 20);
canvas.GenerateHiResImageTile(vp, Color.White).Save(pngPath);
```

It draws whatever document the canvas is showing 📖, so set `canvas.Document = doc`
first, and restore it afterwards. An exception inside the drawing pipeline opens a
modal message box 📖, which blocks the call
[like any dialog](#menus-and-dialogs-block-the-call-that-opens-them).

## Testing a canvas tool without a restart

✅ An installed `.gha` needs a Rhino restart to change, but a build can be *test-loaded*
alongside it. Load it into a fresh, uniquely named `AssemblyLoadContext`; Grasshopper
and RhinoCommon still resolve from the default context, so its types are the live
canvas's types.

```csharp
var alc = new AssemblyLoadContext("MyTool-test-" + n);
var asm = alc.LoadFromStream(new MemoryStream(File.ReadAllBytes("/path/to/build/MyTool.gha")));
asm.GetType("MyTool.Priority").GetMethod("Attach").Invoke(null, null);
AppDomain.CurrentDomain.SetData("mytool.asm", asm);   // reachable from the next run_csharp call
```

To iterate, fetch the previous `Assembly` back from `GetData`, call its `Detach()`,
and load the next build under a new context name. The same assembly name loads
again without complaint.

**Load from bytes, not with `LoadFromAssemblyPath`.** ✅ While an assembly loaded from
a path is still alive, loading that path into a new context returns the **old build**,
even though the file has changed. That was seen on Rhino 8.36, and it reproduces in a
plain .NET 8 console app. A different path loads the new build, and so does
`LoadFromStream`. A stream-loaded assembly's `Location` is empty, so read nothing
relative to it.

**Confirm the load by reflecting on something only the new build has.** A version
number proves nothing unless it was bumped.

This needs the plugin to expose **idempotent public static `Attach()` / `Detach()`**
— subscribe and unsubscribe events, install and remove menus, restore any swapped
attributes — with its `GH_AssemblyPriority.PriorityLoad` calling `Attach()`. Put the
test hooks (an interceptor like the one above) on the same static class, so a test
reaches them by reflection off the stashed `Assembly`.

Limits ✅:

- **Nothing is registered with Grasshopper.** The test copy is absent from
  `ComponentServer.Libraries`, and a `GH_Component` inside it gets no proxy
  (`EmitObjectProxy(guid)` is null). So it suits canvas tools and priority-load
  behaviour, **not component libraries**.
- **`new AssemblyLoadContext(name)` is not collectible**: every build loaded that way
  stays in the process until Rhino quits. Pass `isCollectible: true` instead and
  `Unload()` it after `Detach()` ✅: the context then disappears from
  `AssemblyLoadContext.All`. That is proven only for builds that detach everything
  they attached. Handlers or attributes left on live objects keep the context alive,
  and whether unloading is then safe or merely leaks is untested.
- Whatever a build did not undo in `Detach` stays in effect.

**A smoke run of the Release build** ✅ follows the same shape: detach the installed
copy, load the build into a collectible context, `Attach`, drive scratch documents,
then `Detach`, restore any settings, `Unload`, and re-attach the installed copy. A test
suite built as its own assembly is the next step up — see
[testing-in-grasshopper.md](testing-in-grasshopper.md).

## Reading Grasshopper's source

Most of this doc came from decompiling. `ilspycmd` (8.2) targets .NET 6; with only
.NET 8 or 10 installed it refuses to start unless told to roll forward:

```bash
export DOTNET_ROLL_FORWARD=Major
RC="/Applications/Rhino 8.app/Contents/Frameworks/RhCore.framework"
ilspycmd -t Grasshopper.Kernel.Special.GH_Cluster \
  "$RC/Versions/A/Resources/ManagedPlugIns/GrasshopperPlugin.rhp/Grasshopper.dll"
ilspycmd -t System.Windows.Forms.ToolStripDropDown \
  "$RC/Resources/System.Windows.Forms.dll"      # the macOS WinForms shim
```

`-t <FullTypeName>` decompiles one type, which is enough for targeted reading. The
shim is the answer to "how does this actually behave on a Mac".

To search across types, decompile the whole assembly as a project:
`ilspycmd -p -o <dir> <dll>` writes one `.cs` file per type, about 1,500 for
Grasshopper, in a few seconds. Then grep it, for example for an undo record's name or
for every caller of a method.

### Checking a member across Rhino versions

The `RhinoCommon` and `Grasshopper` NuGet packages hold a build of each DLL per service
release, so a reflection target can be checked against many versions without installing
any of them. `RhinoCommon` also carries `Rhino.UI.dll` and `Eto.dll`.

```bash
ilspycmd -t Grasshopper.Kernel.Special.GH_Cluster \
  ~/.nuget/packages/grasshopper/8.21.25188.17001/lib/net7.0/Grasshopper.dll
```

✅ **Private names are kept in all of them, but method bodies are not:**

| DLL | 8.19 | 8.21 | 8.35 |
|---|---|---|---|
| `Grasshopper.dll` | real | real | real |
| `GH_IO.dll` | real | real | real |
| `RhinoCommon.dll` | `throw null` | `throw null` | real |
| `Rhino.UI.dll` | `throw null` | `throw null` | real |

So a name check works on every one, and a body can be read only where there is one.
Check that a body is there before reasoning from it. A package's DLL may not be the
same build as the file Rhino for Mac loads, so a match is evidence that the member
exists in that release, and a live run is still the proof.

## Related

- [dotnet-build.md](dotnet-build.md) — building the `.gha` in the first place.
- [testing-in-grasshopper.md](testing-in-grasshopper.md) — a test suite that exercises
  all of this from a separately built assembly.
- [../write-scripts/rhino-mcp-platform.md](../write-scripts/rhino-mcp-platform.md) —
  the `run_csharp` payload constraints every live test here runs under.
