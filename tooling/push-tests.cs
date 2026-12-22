// push-tests.cs — the live half of the push tests, run inside Rhino.
// Not pasted: `python3 tooling/test_push.py --live` writes the test sources and prints
// the few lines that run this file inside mcp__rhino__run_csharp.
//
// Every test works in Grasshopper documents it opens and closes itself, and the canvas
// goes back to the document it was showing. Prints one FAIL line per failure, then a
// summary. What a push did is read off the live components here, not taken from the
// payload's own report.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grasshopper;
using Grasshopper.Kernel;
using Rhino.Runtime.Code;
using Rhino.Runtime.Code.Execution;
using Rhino.Runtime.Code.Languages;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

var console = Console.Out;
var call = (string[])AppDomain.CurrentDomain.GetData("rhino-gh-kit.push-tests");
var setup = JsonDocument.Parse(File.ReadAllText(call[0])).RootElement;
var payload = File.ReadAllText(call[1]);
var work = setup.GetProperty("work").GetString();
var pin = new Guid(setup.GetProperty("pin").GetString());

int passed = 0;
string current = "", said = "";
var failures = new List<string>();
var mine = new List<GH_Document>();
var before = Instances.ActiveCanvas?.Document;
int openBefore = Instances.DocumentServer.DocumentCount;
var clock = System.Diagnostics.Stopwatch.StartNew();

Test("the members the payload reaches by reflection exist", () =>
{
  foreach (var kind in new[] { "CSharpComponent", "Python3Component" })
  {
    var c = (IGH_Component)Activator.CreateInstance(Script(kind));
    var face = c.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent");
    foreach (var m in new[] { "get_Text", "set_Text", "set_Name", "set_NickName", "set_Description" })
      Check(kind + " " + m, face?.GetMethod(m) != null);
    foreach (var m in new[] { "MarshInputs", "MarshOutputs", "MarshGuids", "Tooltip" }) Check(kind + " " + m, Prop(c.GetType(), m) != null);
    var context = ContextOf(c);
    foreach (var m in new[] { "HasVisibleEditor", "EnforceParamsOnCreate", "Script" }) Check(kind + " Context." + m, Prop(context.GetType(), m) != null);
    foreach (var m in new[] { "PrepareContext", "TryBuildCode" }) Check(kind + " Context." + m, context.GetType().GetMethods(Any).Any(x => x.Name == m));
    var p = ((IGH_VariableParameterComponent)c).CreateParameter(GH_ParameterSide.Input, 0);
    foreach (var m in new[] { "TypeHints", "ToolTip", "PersistentData" }) Check("param " + m, Prop(p.GetType(), m) != null);
  }
});

Test("create", () =>
{
  Rig();
  Equal("Tgt.Sum", "73.3", Out("Tgt", "Sum"));
  Equal("Snk.Out", "146.6", Out("Snk", "Out"));
  Equal("Snk.Twice", "6", Out("Snk", "Twice"));
  Passes("create", 3);
});

Test("a Python list output is a list", () =>
{
  NewDoc(); Push("create"); Wire("Src.Nums", "Snk.In"); Wire("Src.R", "Snk.C"); Solve();
  Equal("items", "2.222,4.444,8", Out("Snk", "Out"));
  Equal("switches", "True/True/True", Switches("Snk"));
});

Test("change the body", () =>
{
  Rig(); Push("body"); Solve();
  Equal("Sum", "74.3", Out("Tgt", "Sum"));
  Equal("wires", "Numbers:1 Round:1 Scale:1 | Sum:1 Count:1", Wires("Tgt"));
  Passes("body", 1);
});

Test("reorder and add params", () =>
{
  Rig(); Push("reorder"); Solve();
  Equal("wires", "Scale:1 Numbers:1 Extra:0 Round:1 | Count:1 Sum:1 Note:0", Wires("Tgt"));
  Equal("Sum", "73.3", Out("Tgt", "Sum"));
  Equal("Note", "none", Out("Tgt", "Note"));
  Says("input Scale keeps its stored value 1 (header default: 3)");
  Passes("reorder", 1);
});

Test("rename params", () =>
{
  Rig();
  Find("Tgt").Params.Input[0].DataMapping = GH_DataMapping.Flatten;
  Find("Tgt").Params.Output.Last().DataMapping = GH_DataMapping.Graft;
  Push("rename"); Solve();
  Equal("wires", "Numbers:1 Digits:1 Factor:1 | Total:1 Count:1", Wires("Tgt"));
  Equal("Total", "73.3", Out("Tgt", "Total"));
  Equal("flatten kept", GH_DataMapping.Flatten, Find("Tgt").Params.Input[0].DataMapping);
  Equal("graft kept", GH_DataMapping.Graft, Find("Tgt").Params.Output.Last().DataMapping);
  Says("renamed input Round -> Digits (1 wire(s) kept)");
  Says("renamed output Sum -> Total (1 wire(s) kept)");
});

Test("replace a param with an unrelated one", () =>
{
  Rig(); Push("swap"); Solve();
  Equal("wires", "Numbers:1 Flag:0 Scale:1 | Sum:1 Count:1", Wires("Tgt"));
  Equal("the default is used", "73.33", Out("Tgt", "Sum"));
  Says("LOST WIRE: input Round was removed (1 wire(s))");
});

Test("retype a param and change its access", () =>
{
  Rig(); Push("retype"); Solve();
  Equal("wires", "Numbers:1 Round:1 Scale:1 | Sum:1 Count:1", Wires("Tgt"));
  Equal("access", GH_ParamAccess.item, Find("Tgt").Params.Input[0].Access);
  Equal("Sum runs per item", "5,5,5", Out("Tgt", "Sum"));
});

Test("remove every param", () =>
{
  Rig(); Push("no-params"); Solve();
  Equal("wires", " | ", Wires("Tgt"));
  Says("LOST WIRE: output Count was removed (1 wire(s))");
  Passes("no-params", 1);
});

Test("rename a Python output, with a switch off and `out` hidden", () =>
{
  Rig();
  var snk = Find("Snk");
  Prop(snk.GetType(), "MarshGuids").SetValue(snk, false);
  snk.Params.UnregisterOutputParameter(snk.Params.Output.First(p => !Scripted(p)), true);
  snk.Params.OnParametersChanged();
  Push("py-rename"); Solve();
  Equal("wires", "In:1 C:1 | Out2:0 Twice:0 More:0", Wires("Snk"));
  Equal("Out2", "146.6", Out("Snk", "Out2"));
  Equal("More", "a,b", Out("Snk", "More"));
  Equal("the user's switch is kept", "True/True/False", Switches("Snk"));
  Check("`out` stays hidden", snk.Params.Output.All(Scripted));
});

Test("undo and redo", () =>
{
  Rig(); Push("swap"); Solve();
  Undo(); Solve();
  Equal("undo restores the wires", "Numbers:1 Round:1 Scale:1 | Sum:1 Count:1", Wires("Tgt"));
  Equal("undo runs the old code", "73.3", Out("Tgt", "Sum"));
  Redo(); Solve();
  Equal("redo restores the params", "Numbers:1 Flag:0 Scale:1 | Sum:1 Count:1", Wires("Tgt"));
  Equal("redo runs the new code", "73.33", Out("Tgt", "Sum"));
  Undo(); Push("body"); Undo(); Solve();
  Equal("undo after a body change", "73.3", Out("Tgt", "Sum"));
  Push("py-rename"); Undo(); Solve();
  Equal("undo in Python", "146.6", Out("Snk", "Out"));
  Equal("switches after undo", "True/True/True", Switches("Snk"));
});

Test("one undo per component", () =>
{
  NewDoc(); Push("create"); Solve();
  Equal("steps", 3, Doc().UndoServer.UndoCount);
  Undo(); Undo(); Undo();
  Equal("undoing the creation", 0, Doc().ObjectCount);
  Redo(); Redo(); Redo();
  Equal("redoing it", 3, Doc().ObjectCount);
});

Test("errors are reported", () =>
{
  Rig();
  Push("compile"); Solve(); Fails("compile", "The name 'Nope' does not exist");
  Push("throw"); Solve(); Fails("throw", "boom here");
  Push("restore"); Solve(); Passes("restore", 1);
  Equal("runs again", "73.3", Out("Tgt", "Sum"));
  Push("py-syntax"); Solve(); Fails("py-syntax", "error:");
  Push("py-throw"); Solve(); Fails("py-throw", "nope");
  Push("restore-py"); Solve(); Passes("restore-py", 1);
});

Test("an edit made on the canvas is saved before it is replaced", () =>
{
  Rig(); Push("body");
  Check("a plain push says nothing about edits", !said.Contains("REPLACED"), said);
  SetText("Tgt", Text("Tgt").Replace("+ 1", "+ 41"));
  Push("restore"); Solve();
  var saved = Regex.Match(said, @"REPLACED a source changed on the canvas since the last push, saved to (\S+)").Groups[1].Value;
  Check("says so", saved != "", said);
  Check("the copy holds the edit", saved != "" && File.ReadAllText(saved).Contains("+ 41"));
  if (saved != "") File.Delete(saved);
});

Test("the script editor is open", () =>
{
  Rig();
  var context = ContextOf(Find("Tgt"));
  context.GetType().GetMethods(Any).First(m => m.Name == "OpenScript" && m.GetParameters().Length == 0).Invoke(context, null);
  Push("body");
  Says("the script editor is open");
  Check("the source is untouched", !Text("Tgt").Contains("+ 1"));
  Push("force"); Solve();
  Equal("--force pushes", "74.3", Out("Tgt", "Sum"));
  Check("the editor is closed", !(bool)Prop(context.GetType(), "HasVisibleEditor").GetValue(context));
});

Test("the solver is off", () =>
{
  Rig(); Doc().Enabled = false;
  Push("body"); Says("the solver is off");
  Fails("body", "not solved yet, the solver is off");
  Doc().Enabled = true; Solve();
  Passes("body", 1);
});

Test("a component reopened from a file", () =>
{
  Rig(); Reopen();
  Push("reorder"); Push("py-rename"); Solve();
  Equal("wires", "Scale:1 Numbers:1 Extra:0 Round:1 | Count:1 Sum:1 Note:0", Wires("Tgt"));
  Equal("Sum", "73.3", Out("Tgt", "Sum"));
  Equal("Out2", "146.6", Out("Snk", "Out2"));
  Undo(); Undo(); Solve();
  Equal("undo", "73.3", Out("Tgt", "Sum"));
});

Test("choosing the component", () =>
{
  NewDoc();
  Push("pin"); Check("a pinned guid is created", Doc().FindObject(pin, true) != null, said);
  Push("pin"); Equal("then updated", 1, Doc().ObjectCount);
  Push("other-language"); Says("cannot change a component's language");
  Push("no-such-guid"); Says("no component 11111111-2222-3333-4444-555555555555");
  Push("bad-type"); Says("'Bananas', which this Rhino does not offer");
  Equal("a refused file adds nothing", 1, Doc().ObjectCount);
  Push("new"); Push("new"); Equal("=new always adds", 3, Doc().ObjectCount);
  Push("body"); Says("2 components are named 'Tgt'");
  Push("all"); Says("2 ok, 0 failed");
});

Test("every example", () =>
{
  NewDoc(); Push("examples"); Solve();
  var plan = JsonDocument.Parse(File.ReadAllText(Plan("examples"))).RootElement.GetProperty("items").EnumerateArray().ToList();
  Equal("created", plan.Count, Doc().ObjectCount);
  foreach (var item in plan) Matches(item);
  OnlyBrokenBodyFails("examples");
  var fresh = Snapshot(true);
  Push("examples"); Solve();
  Equal("pushing again adds nothing", plan.Count, Doc().ObjectCount);
  Equal("pushing again changes nothing", fresh, Snapshot(true));
  fresh = Snapshot(false);
  Reopen(); Solve();
  Equal("saving and reopening changes nothing", fresh, Snapshot(false));
  foreach (var item in plan) Matches(item);
});

Instances.ActiveCanvas.Document = before;
current = "cleanup";
Equal("documents left open", 0, Instances.DocumentServer.DocumentCount - openBefore);
Console.SetOut(console);
foreach (var f in failures) Console.WriteLine(Safe("FAIL " + f));
Console.WriteLine(passed + " passed, " + failures.Count + " failed — Rhino " + Rhino.RhinoApp.Version + ", " + (int)clock.Elapsed.TotalSeconds + " s");

// ---------------------------------------------------------------- harness --

void Test(string name, Action body)
{
  current = name;
  try { body(); }
  catch (Exception ex)
  {
    while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
    Check("threw " + ex.GetType().Name, false, ex.Message);
  }
  foreach (var d in mine) { d.Enabled = false; Instances.DocumentServer.RemoveDocument(d); }
  mine.Clear();
}

void Check(string name, bool ok, string detail = null)
{
  if (ok) passed++;
  else failures.Add(current + " > " + name + (string.IsNullOrEmpty(detail) ? "" : "\n      " + detail.Trim().Replace("\n", "\n      ")));
}

void Equal<T>(string name, T expected, T actual)
{
  if (EqualityComparer<T>.Default.Equals(expected, actual)) { passed++; return; }
  string e = expected?.ToString() ?? "null", a = actual?.ToString() ?? "null";
  if (e.Length > 200 || a.Length > 200)   // too long to print: show the first difference
  {
    int i = 0;
    while (i < e.Length && i < a.Length && e[i] == a[i]) i++;
    Func<string, string> near = t => "…" + t.Substring(Math.Max(0, i - 80), Math.Min(t.Length, i + 120) - Math.Max(0, i - 80));
    e = near(e); a = near(a);
  }
  Check(name, false, "expected " + e + "\ngot      " + a);
}

// The MCP server takes these phrases in the output to mean the call itself failed.
string Safe(string s) => Regex.Replace(s, @"(error)\s(CS)|(Compile)\s(Error)|(Exception):", m => m.Value.Replace(" ", "-").Replace(":", " -"), RegexOptions.IgnoreCase);

// ------------------------------------------------------------------ steps --

GH_Document Doc() => mine.Last();
string Plan(string key) => setup.GetProperty("plans").GetProperty(key).GetString();

void Show(GH_Document d)
{
  mine.Add(d);
  Instances.DocumentServer.AddDocument(d);
  Instances.ActiveCanvas.Document = d;
}

void NewDoc() => Show(new GH_Document());

void Reopen()
{
  var path = Path.Combine(work, "reopen.gh");
  if (File.Exists(path)) File.Delete(path);
  if (!new GH_DocumentIO(Doc()).SaveQuiet(path)) throw new Exception("could not save " + path);
  var io = new GH_DocumentIO();
  if (!io.Open(path)) throw new Exception("could not open " + path);
  io.Document.Enabled = true;
  Show(io.Document);
  Solve();
}

void Run(string mode, string key)
{
  var text = new StringWriter();
  Console.SetOut(text);
  try
  {
    AppDomain.CurrentDomain.SetData("rhino-gh-kit.push", new[] { mode, Plan(key) });
    RhinoCode.Languages.QueryLatest(LanguageSpec.CSharp).CreateCode(payload).Run(new RunContext());
  }
  finally { Console.SetOut(console); }
  said = text.ToString();
}

void Push(string key) => Run("push", key);
void Solve() => Doc().NewSolution(false);
void Undo() => Doc().Undo();
void Redo() => Doc().Redo();
void Says(string part) => Check("says \"" + part + "\"", said.Contains(part), said);

void Passes(string key, int components)
{
  Run("check", key);
  Check("check " + key + " passes", said.Contains(components + " ok, 0 failed"), said);
}

void Fails(string key, string reason)
{
  Run("check", key);
  Check("check " + key + " fails with \"" + reason + "\"", said.Contains("FAIL ") && said.Contains(reason), said);
}

void OnlyBrokenBodyFails(string key)
{
  Run("check", key);
  var failed = said.Split('\n').Where(l => l.StartsWith("FAIL ")).ToList();
  Check("only Broken Body PY fails", failed.Count == 1 && failed[0].Contains("Broken Body PY"), string.Join("\n", failed));
}

// Src feeds Tgt, Tgt feeds Snk.
void Rig()
{
  NewDoc(); Push("create"); Solve();
  Wire("Src.Nums", "Tgt.Numbers"); Wire("Src.R", "Tgt.Round"); Wire("Src.F", "Tgt.Scale");
  Wire("Tgt.Sum", "Snk.In"); Wire("Tgt.Count", "Snk.C");
  Solve();
}

void Wire(string from, string to)
{
  var a = from.Split('.'); var b = to.Split('.');
  Find(b[0]).Params.Input.First(p => p.NickName == b[1]).AddSource(Find(a[0]).Params.Output.First(p => p.NickName == a[1]));
}

// --------------------------------------------------------------- readings --

Type Script(string kind) => AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "RhinoCodePluginGH").GetType("RhinoCodePluginGH.Components." + kind);
IGH_Component Find(string name) => Doc().Objects.OfType<IGH_Component>().First(c => c.Name == name);
bool Scripted(IGH_Param p) => p.GetType().Name == "ScriptVariableParam";
MethodInfo Face(IGH_Component c, string m) => c.GetType().GetInterfaces().First(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent").GetMethod(m);
string Text(string name) => (string)Face(Find(name), "get_Text").Invoke(Find(name), null);
void SetText(string name, string text) => Face(Find(name), "set_Text").Invoke(Find(name), new object[] { text });
string Data(IGH_Param p) => string.Join(",", p.VolatileData.AllData(false).Select(g => g?.ToString() ?? "null"));
string Out(string name, string output) => Data(Find(name).Params.Output.First(p => p.NickName == output));
string Switches(string name) => string.Join("/", new[] { "MarshInputs", "MarshOutputs", "MarshGuids" }.Select(m => Prop(Find(name).GetType(), m).GetValue(Find(name))));

string Wires(string name)
{
  var c = Find(name);
  return string.Join(" ", c.Params.Input.Select(p => p.NickName + ":" + p.SourceCount)) + " | "
    + string.Join(" ", c.Params.Output.Where(Scripted).Select(p => p.NickName + ":" + p.Recipients.Count));
}

PropertyInfo Prop(Type type, string name)
{
  for (var t = type; t != null; t = t.BaseType)
    if (t.GetProperty(name, Any | BindingFlags.DeclaredOnly) is PropertyInfo p) return p;
  return null;
}

object ContextOf(object c)
{
  for (var t = c.GetType(); t != null; t = t.BaseType)
    if (t.GetField("Context", Any | BindingFlags.DeclaredOnly) is FieldInfo f) return f.GetValue(c);
  throw new Exception("no Context field on " + c.GetType().Name);
}

string Hint(IGH_Param p)
{
  var hints = Prop(p.GetType(), "TypeHints").GetValue(p);
  var h = hints.GetType().GetMethod("GetSelected").Invoke(hints, null);
  return h == null ? "" : (string)h.GetType().GetProperty("TypeName").GetValue(h);
}

string Icon(IGH_Component c)
{
  var bmp = ((GH_DocumentObject)c).Icon_24x24;
  long h = 17;
  for (int x = 0; x < bmp.Width; x++) for (int y = 0; y < bmp.Height; y++) h = unchecked(h * 31 + bmp.GetPixel(x, y).ToArgb());
  return bmp.Width + "x" + bmp.Height + ":" + h;
}

// One example against what its header said, as the plan holds it.
void Matches(JsonElement item)
{
  Func<JsonElement, string, string> s = (e, k) => e.GetProperty(k).GetString();
  var name = s(item, "name");
  var python = s(item, "language") == "python";
  var c = Find(name);
  var bad = new List<string>();
  Action<string, object, object> same = (what, want, has) => { if (!Equals(want, has)) bad.Add(what + ": expected " + want + ", got " + has); };
  same("nickname", s(item, "nickname"), c.NickName);
  same("description", s(item, "description"), c.Description);
  if (python) same("switches", "True/True/True", Switches(name));
  if (item.GetProperty("icon").ValueKind != JsonValueKind.Null)
    Check(name + " has its own icon", Icon(c) != Icon((IGH_Component)Activator.CreateInstance(c.GetType())));
  foreach (var (side, live) in new[] { ("inputs", c.Params.Input), ("outputs", c.Params.Output) })
  {
    var wants = item.GetProperty(side).EnumerateArray().ToList();
    var has = live.Where(Scripted).ToList();
    same(side, string.Join(",", wants.Select(w => s(w, "variable"))), string.Join(",", has.Select(p => p.NickName)));
    if (bad.Count > 0) break;
    for (int i = 0; i < wants.Count; i++)
    {
      var v = s(wants[i], "variable");
      same(v + " label", s(wants[i], "name"), has[i].Name);
      same(v + " access", s(wants[i], "access"), has[i].Access.ToString());
      same(v + " tooltip", s(wants[i], "description"), has[i].Description);
      var type = s(wants[i], "type").ToLowerInvariant();
      if (type == "object" || type == "none" || type == "" || (python && side == "outputs")) type = "object";
      if (python && type == "double") type = "float";
      if (python && type == "string") type = "str";
      if (type == "point" || type == "vector") type += "3d";
      var hint = Hint(has[i]).ToLowerInvariant();
      if (hint == "no type hint" || hint == "") hint = "object";
      if (python && hint == "string") hint = "str";
      same(v + " type", type, hint);
      if (side == "inputs") same(v + " optional", wants[i].GetProperty("optional").GetBoolean(), has[i].Optional);
      var d = wants[i].GetProperty("default");
      if (d.ValueKind != JsonValueKind.Null) same(v + " has a stored default", 1, Stored(has[i]).Split(',').Count(x => x != ""));
    }
  }
  Check(name + " matches its header", bad.Count == 0, string.Join("\n", bad));
}

string Stored(IGH_Param p)
{
  var data = Prop(p.GetType(), "PersistentData")?.GetValue(p) as Grasshopper.Kernel.Data.IGH_Structure;
  return data == null ? "" : string.Join(",", data.AllData(false).Select(g => g.ToString()));
}

// Everything a push sets, one line per component. Icon pixels shift slightly when a
// file is saved, so they are left out of the comparison across a save.
string Snapshot(bool icons)
{
  Func<IGH_Param, string> p = x => x.NickName + "/" + x.Name + "/" + x.Description + "/" + x.Access + "/" + x.Optional + "/"
    + (Scripted(x) ? Hint(x) + "/" + Stored(x) : "") + "/" + x.VolatileDataCount;
  return string.Join("\n", Doc().Objects.OfType<IGH_Component>().OrderBy(c => c.Name).Select(c =>
    (c.Name + "|" + c.NickName + "|" + c.Description + "|" + Switches(c.Name) + "|" + (icons ? Icon(c) : "") + "|"
     + string.Join(";", c.Params.Input.Concat(c.Params.Output).Select(p)) + "|"
     + string.Join(";", c.RuntimeMessages(GH_RuntimeMessageLevel.Error)) + "|" + Text(c.Name)).Replace("\n", " ")));
}
