// push-scripts.cs — create or update Grasshopper 1 script components from a plan.
// Not pasted: `python3 tooling/gh_push.py <files>` checks the sources, writes the
// plan, and prints the few lines that run this file inside mcp__rhino__run_csharp.
//
// "push"  creates or updates each component, then schedules a solution.
// "check" compares each component with its plan and reports what it computed. It
//         is a separate call because the solution runs after "push" returns.
//
// Rhino's script components are reached by reflection: RhinoCodePluginGH is loaded
// but a script cannot reference it.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Grasshopper.Kernel.Undo;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
const string NoHint = "No Type Hint";
var Inv = CultureInfo.InvariantCulture;

// Building or solving a script component replaces Console.Out, so keep the
// original and print everything at the end.
var console = Console.Out;
var report = new List<string>();
int good = 0, bad = 0;

var call = AppDomain.CurrentDomain.GetData("rhino-gh-kit.push") as string[];
try { Run(); }
catch (Exception ex) { bad++; report.Add("FAIL " + Reason(ex)); }
Console.SetOut(console);
report.Add(good + " ok, " + bad + " failed");
// The MCP server takes these phrases in the output to mean the call itself failed.
var printed = Regex.Replace(string.Join("\n", report), @"\berror (?=CS\d)", "", RegexOptions.IgnoreCase);
printed = Regex.Replace(printed, @"(Exception):|(Compile) (Error)", m => m.Groups[1].Success ? "Exception -" : "Compile-Error", RegexOptions.IgnoreCase);
Console.WriteLine(printed);

void Run()
{
  if (call == null || call.Length != 2) throw new Exception("run this through the script gh_push.py prints");
  var gh = Instances.ActiveCanvas?.Document;
  if (gh == null) throw new Exception("no Grasshopper document is open");
  if (gh.SolutionState == GH_ProcessStep.Process) throw new Exception("Grasshopper is solving — try again when it finishes");
  report.Add("document: " + gh.DisplayName);

  var resultPath = call[1] + ".result";
  using (var plan = JsonDocument.Parse(File.ReadAllText(call[1])))
  {
    var items = plan.RootElement.GetProperty("items").EnumerateArray().Select(e => new Item(e)).ToList();
    if (call[0] == "push") Push(gh, items, plan.RootElement.GetProperty("force").GetBoolean(), resultPath);
    else if (call[0] == "check") Check(gh, items, resultPath);
    else throw new Exception("unknown mode " + call[0]);
  }
}

// ------------------------------------------------------------------- push --

void Push(GH_Document gh, List<Item> items, bool force, string resultPath)
{
  if (!gh.Enabled || !GH_Document.EnableSolutions)
    report.Add("note: the solver is off, so nothing will compute until it is turned on");

  // Replacing a source closes its editor, and closing one whose page is still loading
  // can crash Rhino. Let it finish, before anything here is looked up or changed.
  if (force && items.Any(i => EditorsFor(gh, i)))
    for (var until = DateTime.Now.AddSeconds(3); DateTime.Now < until; System.Threading.Thread.Sleep(5)) Rhino.RhinoApp.Wait();

  // Choose every component before changing any, so a file cannot match one that an
  // earlier file in the same plan just created.
  var jobs = new List<(Item Item, IGH_Component Target)>();
  var claimed = new HashSet<Guid>();
  foreach (var item in items)
    try
    {
      var targets = Resolve(gh, item);
      if (targets.Count == 0) jobs.Add((item, null));
      foreach (var t in targets)
      {
        if (!claimed.Add(t.InstanceGuid)) throw new Exception("another file in this plan already goes to " + t.InstanceGuid);
        if (!force && EditorOpen(t)) throw new Exception("the script editor is open on " + t.InstanceGuid + " — close it first, or its unsaved edits are lost");
        jobs.Add((item, t));
      }
    }
    catch (Exception ex) { bad++; report.Add("FAIL " + item.Label + ": " + Reason(ex)); }

  var done = new List<string[]>();
  var changed = new List<IGH_Component>();
  var spot = FreeSpot(gh);
  bool freshPython = false;
  foreach (var (item, target) in jobs)
  {
    var notes = new List<string>();
    var comp = target;
    bool added = false, mutating = false;
    try
    {
      if (target == null)
      {
        comp = (IGH_Component)Activator.CreateInstance(ScriptType(item.Language));
        comp.CreateAttributes();
        // A pinned guid that is not on the canvas is created under that guid.
        var wanted = item.Target.Length > 3 ? item.Target : item.Target == "" ? item.Pin : "";
        if (wanted != "") ((GH_DocumentObject)comp).NewInstanceGuid(new Guid(wanted));
        comp.Attributes.Pivot = spot;
      }
      CheckTypes(comp, item);   // the last thing that can refuse, before anything changes

      if (target == null)
      {
        // Into the document before the source goes in: setting the source on a
        // detached component turns the Python list conversion off.
        gh.AddObject(comp, false);
        gh.UndoUtil.RecordAddObjectEvent("Push " + item.Name, comp);
        added = true;
        freshPython |= item.Language == "python";
      }
      else
      {
        gh.UndoUtil.RecordEvent("Push " + item.Name, new UndoPush(comp, gh.UndoUtil.CreateGenericObjectEvent("", comp)));
        Backup(comp, item, notes);
      }
      mutating = true;

      SyncSide(comp, item, true, notes);
      SyncSide(comp, item, false, notes);
      comp.Params.OnParametersChanged();
      ((IGH_VariableParameterComponent)comp).VariableParameterMaintenance();

      Reach.SetSource(comp, item.Source);

      Stamp(comp, item, notes);
      comp.Attributes.ExpireLayout();
      if (added)
      {
        comp.Attributes.PerformLayout();
        spot = new PointF(spot.X, comp.Attributes.Bounds.Bottom + 60f);
      }
      if (!added) comp.ExpireSolution(false);   // so "check" cannot mistake old results for new
      File.WriteAllText(LastPush(comp), item.Source);
      changed.Add(comp);
      done.Add(new[] { item.File, comp.InstanceGuid.ToString() });
      good++;
      report.Add((added ? "created " : "updated ") + comp.InstanceGuid + " " + item.Name + " (" + item.Label + ")");
    }
    catch (Exception ex)
    {
      bad++;
      report.Add("FAIL " + item.Label + ": " + Reason(ex));
      if (added) { gh.RemoveObject(comp, false); report.Add("  the new component was removed again"); }
      else if (mutating) report.Add("  " + comp.InstanceGuid + " is only partly updated — Undo in Grasshopper restores it");
    }
    report.AddRange(notes.Select(n => "  " + n));
  }
  File.WriteAllText(resultPath, JsonSerializer.Serialize(done));
  if (changed.Count == 0) return;

  // A new Python component needs a moment before its first solve: expiring it at
  // once can crash Rhino inside the Python runtime.
  gh.ScheduleSolution(freshPython ? 250 : 5, d => { foreach (var c in changed) c.ExpireSolution(false); });
  Instances.ActiveCanvas.Refresh();
  report.Add("solution scheduled — run again with \"check\" to see what each one computed");
}

List<IGH_Component> Resolve(GH_Document gh, Item item)
{
  var wantType = ScriptType(item.Language);
  var none = new List<IGH_Component>();
  if (item.Target == "new") return none;

  bool pinned = item.Target == "" && item.Pin != "";
  if (pinned || item.Target.Length > 3)
  {
    var id = new Guid(pinned ? item.Pin : item.Target);
    var found = gh.FindObject(id, true);
    if (found == null)
    {
      if (pinned) return none;
      throw new Exception("no component " + id + " in the open document");
    }
    if (found.GetType() != wantType)
      throw new Exception(id + " is a " + found.GetType().Name + ", not a " + wantType.Name
        + " — a push cannot change a component's language or edit a compiled one");
    return new List<IGH_Component> { (IGH_Component)found };
  }

  var named = gh.Objects.OfType<IGH_Component>().Where(c => c.GetType() == wantType && c.Name == item.Name).ToList();
  if (named.Count > 1 && item.Target != "all")
    throw new Exception(named.Count + " components are named '" + item.Name + "' — add =GUID, =all or =new to the file: "
      + string.Join(", ", named.Select(c => c.InstanceGuid)));
  if (named.Count == 0 && item.Target == "all") throw new Exception("no component is named '" + item.Name + "'");
  return named;
}

// Keep a copy of the source on the canvas when someone may have edited it there: it
// is not what the last push put in, or this machine has no record of one. Rhino
// rewrites the RunScript signature, so that part does not count as a difference.
void Backup(IGH_Component comp, Item item, List<string> notes)
{
  var old = Reach.Script(comp, "get_Text").Invoke(comp, null) as string;
  if (string.IsNullOrEmpty(old) || Body(old) == Body(item.Source)) return;
  var last = LastPush(comp);
  bool known = File.Exists(last);
  if (known && Body(old) == Body(File.ReadAllText(last))) return;
  var copy = Path.Combine(Path.GetDirectoryName(last), comp.InstanceGuid + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", Inv) + Path.GetExtension(item.File));
  File.WriteAllText(copy, old);
  notes.Add((known ? "REPLACED a source changed on the canvas since the last push, saved to " : "replaced a source this kit did not push, saved to ") + copy);
}

string LastPush(IGH_Component comp) => Path.Combine(Path.GetDirectoryName(call[1]), comp.InstanceGuid + ".last");

// ----------------------------------------------------------------- params --

// Wires live on the param objects, so a param that stays is the same object:
// matched by variable name, then a leftover of the same type is taken as a rename.
// The type has to match so that swapping one input for an unrelated one does not
// hand it the old one's wire. Python outputs carry no type, so there it cannot.
void SyncSide(IGH_Component comp, Item item, bool input, List<string> notes)
{
  var wants = input ? item.Inputs : item.Outputs;
  var side = input ? GH_ParameterSide.Input : GH_ParameterSide.Output;
  var label = input ? "input " : "output ";
  bool typed = input || item.Language != "python";
  Func<IGH_Param, int> wires = p => input ? p.SourceCount : p.Recipients.Count;

  var live = (input ? comp.Params.Input : comp.Params.Output).ToList();
  var stock = live.Where(p => !IsScriptParam(p)).ToList();   // the `out` text param, when shown
  var spare = live.Where(IsScriptParam).ToList();
  var order = new IGH_Param[wants.Count];
  for (int i = 0; i < wants.Count; i++)
  {
    order[i] = spare.FirstOrDefault(p => p.NickName == wants[i].Variable);
    if (order[i] != null) spare.Remove(order[i]);
  }
  for (int i = 0; i < wants.Count; i++)
  {
    if (order[i] != null) continue;
    var type = typed ? TypeFor(NewParam(comp, side, i), wants[i].Type) : null;
    var p = spare.FirstOrDefault(s => !typed || SelectedType(s) == type);
    if (p != null)
    {
      spare.Remove(p);
      if (wires(p) > 0) notes.Add("renamed " + label + p.NickName + " -> " + wants[i].Variable + " (" + wires(p) + " wire(s) kept)");
    }
    order[i] = p ?? NewParam(comp, side, i);
  }

  foreach (var p in spare)
  {
    if (wires(p) > 0) notes.Add("LOST WIRE: " + label + p.NickName + " was removed (" + wires(p) + " wire(s))");
    if (input) comp.Params.UnregisterInputParameter(p, true); else comp.Params.UnregisterOutputParameter(p, true);
  }
  foreach (var p in live.Except(spare))
    if (input) comp.Params.UnregisterInputParameter(p, false); else comp.Params.UnregisterOutputParameter(p, false);
  foreach (var p in stock.Concat(order))
    if (input) comp.Params.RegisterInputParam(p); else comp.Params.RegisterOutputParam(p);

  for (int i = 0; i < wants.Count; i++)
  {
    var p = order[i]; var w = wants[i];
    p.NickName = w.Variable;   // the identifier the script sees
    p.Name = w.Name;           // the label in the tooltip
    p.Access = w.Access;
    p.Optional = !input || w.Optional;
    Hints(p).GetType().GetMethod("Select", new[] { typeof(string) }).Invoke(Hints(p), new object[] { typed ? TypeFor(p, w.Type) : NoHint });
    if (input) Seed(p, w, notes);
  }
}

IGH_Param NewParam(IGH_Component comp, GH_ParameterSide side, int index)
{
  return ((IGH_VariableParameterComponent)comp).CreateParameter(side, index);
}

// A header default fills an empty input only: a value already there is the user's.
void Seed(IGH_Param p, Want w, List<string> notes)
{
  if (w.Default == null) return;
  var t = p.GetType();
  var stored = t.GetProperty("PersistentData").GetValue(p) as Grasshopper.Kernel.Data.IGH_Structure;
  if (stored != null && stored.DataCount > 0)
  {
    var has = string.Join(", ", stored.AllData(false).Select(g => g.ToString()));
    if (has != w.Default.ToString()) notes.Add("input " + w.Variable + " keeps its stored value " + has + " (header default: " + w.Default + ")");
    return;
  }
  // Append rather than SetPersistentData, which adds an undo step of its own.
  var append = stored?.GetType().GetMethods().FirstOrDefault(m => m.Name == "Append" && m.GetParameters().Length == 1
    && m.GetParameters()[0].ParameterType.IsInstanceOfType(w.Default));
  if (append == null) throw new Exception("input " + w.Variable + " cannot hold a default");
  append.Invoke(stored, new object[] { w.Default });
}

// ------------------------------------------------------------------ types --

bool IsScriptParam(IGH_Param p) => p.GetType().Name == "ScriptVariableParam";
object Hints(IGH_Param p) => p.GetType().GetProperty("TypeHints").GetValue(p);
List<string> TypeNames(IGH_Param p) => ((IEnumerable)Hints(p)).Cast<object>().Select(h => (string)h.GetType().GetProperty("TypeName").GetValue(h)).ToList();

string SelectedType(IGH_Param p)
{
  var c = Hints(p).GetType().GetMethod("GetSelected").Invoke(Hints(p), null);
  var name = c == null ? NoHint : (string)c.GetType().GetProperty("TypeName").GetValue(c);
  return name == "object" ? NoHint : name;   // what Python turns "No Type Hint" into
}

// The header's type as this param's language spells it, or null.
string TypeFor(IGH_Param p, string type)
{
  var t = type.ToLowerInvariant();
  string[] spellings;
  switch (t)
  {
    case "": case "none": case "object": return NoHint;
    case "double": case "float": spellings = new[] { t, "double", "float" }; break;
    case "string": case "str": spellings = new[] { t, "string", "str" }; break;
    case "point": case "vector": spellings = new[] { t + "3d" }; break;
    default: spellings = new[] { t }; break;
  }
  var names = TypeNames(p);
  return spellings.Select(s => names.FirstOrDefault(n => string.Equals(n, s, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(n => n != null);
}

void CheckTypes(IGH_Component comp, Item item)
{
  var probe = NewParam(comp, GH_ParameterSide.Input, 0);
  foreach (var w in item.Inputs.Concat(item.Language == "python" ? new List<Want>() : item.Outputs))
    if (TypeFor(probe, w.Type) == null)
      throw new Exception("'" + w.Variable + "' has type '" + w.Type + "', which this Rhino does not offer — use one of: " + string.Join(", ", TypeNames(probe)));
}

// --------------------------------------------------------------- identity --

// Each text goes in twice: the ordinary property shows now, and the Tooltip or
// ToolTip one is what the .gh file saves and restores.
void Stamp(IGH_Component comp, Item item, List<string> notes)
{
  Reach.Script(comp, "set_Name").Invoke(comp, new object[] { item.Name });
  Reach.Script(comp, "set_NickName").Invoke(comp, new object[] { item.Nickname });
  Reach.Script(comp, "set_Description").Invoke(comp, new object[] { item.Description });
  comp.Name = item.Name; comp.NickName = item.Nickname; comp.Description = item.Description;
  Member(comp, "Tooltip").SetValue(comp, item.Description);
  foreach (var (p, w) in Pairs(comp, item))
    if (w.Description != "") Member(p, "ToolTip").SetValue(p, w.Description);
  if (item.Icon == null) return;
  try { using (var file = new Bitmap(item.Icon)) ((GH_DocumentObject)comp).SetIconOverride(new Bitmap(file)); }
  catch (Exception ex) { notes.Add("icon skipped: " + Reason(ex)); }
}

IEnumerable<(IGH_Param Param, Want Want)> Pairs(IGH_Component comp, Item item)
{
  return comp.Params.Input.Where(IsScriptParam).Zip(item.Inputs, (p, w) => (p, w))
    .Concat(comp.Params.Output.Where(IsScriptParam).Zip(item.Outputs, (p, w) => (p, w)));
}

// ------------------------------------------------------------------ check --

void Check(GH_Document gh, List<Item> items, string resultPath)
{
  if (!File.Exists(resultPath)) throw new Exception("this plan has not been pushed yet");
  foreach (var pair in JsonSerializer.Deserialize<List<string[]>>(File.ReadAllText(resultPath)))
  {
    var item = items.First(i => i.File == pair[0]);
    var comp = gh.FindObject(new Guid(pair[1]), true) as IGH_Component;
    var head = pair[1] + " " + item.Name;
    if (comp == null) { bad++; report.Add("FAIL " + head + ": not in the open document"); continue; }

    var wrong = Differences(comp, item);
    var errors = comp.RuntimeMessages(GH_RuntimeMessageLevel.Error).ToList();
    if (errors.Count == 0) errors = HiddenErrors(comp);
    bool solved = comp.Phase == GH_SolutionPhase.Computed || comp.Phase == GH_SolutionPhase.Failed;
    bool ok = wrong.Count == 0 && errors.Count == 0 && solved;
    if (ok) good++; else bad++;
    report.Add((ok ? "ok " : "FAIL ") + head + (!solved ? ": not solved yet" + (comp.Locked ? ", it is disabled" : gh.Enabled && GH_Document.EnableSolutions ? ", check again" : ", the solver is off")
      : ": " + string.Join("; ", comp.Params.Output.Where(IsScriptParam).Select(p => p.NickName + " = " + Summary(p)))));
    report.AddRange(wrong.Select(w => "  MISMATCH " + w));
    report.AddRange(errors.Select(m => "  error: " + m));
    report.AddRange(comp.RuntimeMessages(GH_RuntimeMessageLevel.Warning).Select(m => "  warning: " + m));
    if (item.Language == "python")
      foreach (var p in Reach.Marshalling(comp).Where(p => !(bool)p.GetValue(comp)))
        report.Add("  note: " + p.Name + " is off" + (p.Name == "MarshOutputs" ? ", so a list output arrives as one item" : ""));
  }
}

// Rhino drops a compile error that sits too far down the file, which a header puts
// it: the component shows no error and gives nulls. The build flag still tells the
// truth, and compiling a copy with blank lines at the end brings the messages back.
List<string> HiddenErrors(IGH_Component comp)
{
  var script = Reach.Context(comp) is object c ? c.GetType().GetProperty("Script", Any).GetValue(c) : null;
  if (!(script?.GetType().GetProperty("HasBuildError")?.GetValue(script) is bool failed) || !failed) return new List<string>();
  var found = new List<string>();
  try
  {
    var copy = Activator.CreateInstance(comp.GetType());
    var context = Reach.Context(copy);
    context.GetType().GetProperty("EnforceParamsOnCreate", Any).SetValue(context, false);   // keep the signature as written
    var text = (string)Reach.Script(comp, "get_Text").Invoke(comp, null);
    Reach.SetSource(copy, text + new string('\n', text.Count(ch => ch == '\n') + 1));
    var methods = context.GetType().GetMethods(Any);
    var prepare = methods.First(m => m.Name == "PrepareContext" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum);
    var args = new object[] { prepare.Invoke(context, new[] { Enum.ToObject(prepare.GetParameters()[0].ParameterType, 0) }), null };
    methods.First(m => m.Name == "TryBuildCode" && m.GetParameters().Length == 2).Invoke(context, args);
    foreach (var d in (IEnumerable)args[1] ?? new object[0])
      found.Add(Regex.Replace(d.ToString(), @"\S+:///\S*?:\[(\d+):(\d+)\]", "at $1:$2"));
  }
  catch (Exception ex) { found.Add("(could not read the reason: " + Reason(ex) + ")"); }
  if (found.Count == 0) found.Add("it does not compile, and Rhino gives no reason");
  found[0] += "   [hidden on the canvas]";
  return found;
}

string Summary(IGH_Param p)
{
  var data = p.VolatileData;
  if (data.DataCount == 0) return "empty";
  var text = data.AllData(true).FirstOrDefault()?.ToString().Replace("\n", " ") ?? "null";
  if (text.Length > 40) text = text.Substring(0, 40) + "…";
  return data.DataCount == 1 ? text : data.DataCount + " items in " + data.PathCount + (data.PathCount == 1 ? " branch (" : " branches (") + text + ", …)";
}

List<string> Differences(IGH_Component comp, Item item)
{
  var d = new List<string>();
  Action<string, object, object> same = (what, has, want) => { if (!Equals(has, want)) d.Add(what + " is '" + has + "', expected '" + want + "'"); };
  same("name", comp.Name, item.Name);
  same("nickname", comp.NickName, item.Nickname);
  same("description", comp.Description, item.Description);
  same("saved description", Member(comp, "Tooltip").GetValue(comp), item.Description);
  same("inputs", string.Join(",", comp.Params.Input.Where(IsScriptParam).Select(p => p.NickName)), string.Join(",", item.Inputs.Select(w => w.Variable)));
  same("outputs", string.Join(",", comp.Params.Output.Where(IsScriptParam).Select(p => p.NickName)), string.Join(",", item.Outputs.Select(w => w.Variable)));
  foreach (var (p, w) in Pairs(comp, item))
  {
    bool input = comp.Params.Input.Contains(p);
    same(w.Variable + " label", p.Name, w.Name);
    same(w.Variable + " access", p.Access, w.Access);
    same(w.Variable + " optional", p.Optional, !input || w.Optional);
    same(w.Variable + " type", SelectedType(p), input || item.Language != "python" ? TypeFor(p, w.Type) : NoHint);
    if (w.Description != "") same(w.Variable + " description", Member(p, "ToolTip").GetValue(p), w.Description);
  }
  var text = Reach.Script(comp, "get_Text").Invoke(comp, null) as string;
  if (Body(text) != Body(item.Source)) d.Add("the source on the canvas is not the file's");
  return d;
}

// ---------------------------------------------------------------- helpers --

Type ScriptType(string language)
{
  var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "RhinoCodePluginGH");
  var t = asm?.GetType("RhinoCodePluginGH.Components." + (language == "python" ? "Python3Component" : "CSharpComponent"));
  if (t == null) throw new Exception("this Rhino has no " + language + " script component");
  return t;
}

PropertyInfo Member(object o, string name)
{
  for (var t = o.GetType(); t != null; t = t.BaseType)
  {
    var p = t.GetProperty(name, Any | BindingFlags.DeclaredOnly);
    if (p != null && p.CanWrite && p.PropertyType == typeof(string)) return p;
  }
  throw new Exception(o.GetType().Name + " has no " + name);
}

bool EditorsFor(GH_Document gh, Item item)
{
  try { return Resolve(gh, item).Any(EditorOpen); }
  catch { return false; }   // reported when the push resolves it again
}

bool EditorOpen(IGH_Component comp)
{
  var context = Reach.Context(comp);
  return context.GetType().GetProperty("HasVisibleEditor", Any)?.GetValue(context) is bool open && open;
}

// Source with the RunScript parameter list and all whitespace removed.
string Body(string source)
{
  return Regex.Replace(Regex.Replace(source ?? "", @"(void\s+RunScript\s*)\([^{]*\)", "$1"), @"\s+", "");
}

// Right of everything on the canvas, level with the top.
PointF FreeSpot(GH_Document gh)
{
  var boxes = gh.Objects.Where(o => o.Attributes != null).Select(o => o.Attributes.Bounds).ToList();
  return boxes.Count == 0 ? new PointF(200, 200) : new PointF(boxes.Max(b => b.Right) + 160f, boxes.Min(b => b.Top) + 40f);
}

string Reason(Exception ex)
{
  while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
  return ex.Message;
}

// Reflection into the script component, shared with UndoPush.
static class Reach
{
  const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

  public static MethodInfo Script(object comp, string name)
  {
    var face = comp.GetType().GetInterfaces().First(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent");
    return face.GetMethod(name) ?? throw new Exception("this Rhino's script component has no " + name);
  }

  public static object Context(object comp)
  {
    for (var t = comp.GetType(); t != null; t = t.BaseType)
      if (t.GetField("Context", Any | BindingFlags.DeclaredOnly) is FieldInfo f) return f.GetValue(comp);
    throw new Exception("this Rhino's script component has no Context");
  }

  public static List<PropertyInfo> Marshalling(object comp)
  {
    return new[] { "MarshInputs", "MarshOutputs", "MarshGuids" }.Select(n => comp.GetType().GetProperty(n)).Where(p => p != null && p.CanWrite).ToList();
  }

  // Setting the source can reset the marshalling switches, which are the user's.
  public static void SetSource(object comp, string source)
  {
    var kept = Marshalling(comp).Select(p => (Prop: p, Value: p.GetValue(comp))).ToList();
    Script(comp, "set_Text").Invoke(comp, new object[] { source });
    foreach (var k in kept) k.Prop.SetValue(comp, k.Value);
  }
}

// Grasshopper's own undo puts a script component's text and params back but leaves
// the newer compiled code running. Setting the text again makes it recompile.
class UndoPush : GH_UndoAction
{
  readonly Guid _id;
  readonly GH_UndoRecord _record;

  public UndoPush(IGH_Component comp, GH_UndoRecord record) { _id = comp.InstanceGuid; _record = record; }
  public override bool ExpiresSolution => true;
  protected override void Internal_Undo(GH_Document doc) { _record.Undo(doc); Recompile(doc); }
  protected override void Internal_Redo(GH_Document doc) { _record.Redo(doc); Recompile(doc); }

  void Recompile(GH_Document doc)
  {
    var comp = doc.FindObject(_id, true) as IGH_Component;
    if (comp == null) return;
    Reach.SetSource(comp, (string)Reach.Script(comp, "get_Text").Invoke(comp, null));
    comp.ExpireSolution(false);
  }
}

// ------------------------------------------------------------------- plan --

class Want
{
  public string Variable, Name, Type, Description;
  public GH_ParamAccess Access;
  public bool Optional;
  public IGH_Goo Default;

  public Want(JsonElement e)
  {
    Variable = e.GetProperty("variable").GetString();
    Name = e.GetProperty("name").GetString();
    Type = e.GetProperty("type").GetString();
    Description = e.GetProperty("description").GetString();
    Optional = e.GetProperty("optional").GetBoolean();
    Access = (GH_ParamAccess)Enum.Parse(typeof(GH_ParamAccess), e.GetProperty("access").GetString());
    var d = e.GetProperty("default");
    // The declared type picks the value's kind: 2 on a double input is a number.
    if (d.ValueKind == JsonValueKind.True || d.ValueKind == JsonValueKind.False) Default = new GH_Boolean(d.GetBoolean());
    else if (d.ValueKind == JsonValueKind.String) Default = new GH_String(d.GetString());
    else if (d.ValueKind == JsonValueKind.Number) Default = Type == "int" ? (IGH_Goo)new GH_Integer(d.GetInt32()) : new GH_Number(d.GetDouble());
  }
}

class Item
{
  public string File, Label, Language, Source, Target, Pin, Name, Nickname, Description, Icon;
  public List<Want> Inputs, Outputs;

  public Item(JsonElement e)
  {
    Func<string, string> s = k => e.GetProperty(k).GetString();
    File = s("file"); Label = System.IO.Path.GetFileName(File); Language = s("language"); Source = s("source");
    Target = s("target"); Pin = s("pin"); Name = s("name"); Nickname = s("nickname"); Description = s("description"); Icon = s("icon");
    Inputs = e.GetProperty("inputs").EnumerateArray().Select(p => new Want(p)).ToList();
    Outputs = e.GetProperty("outputs").EnumerateArray().Select(p => new Want(p)).ToList();
  }
}
