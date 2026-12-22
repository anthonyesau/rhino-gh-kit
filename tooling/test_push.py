#!/usr/bin/env python3
"""Test the push: gh_push.py here, push-scripts.cs inside a live Rhino.

    python3 tooling/test_push.py           # no Rhino: refusals and plan contents (CI runs this)
    python3 tooling/test_push.py --live    # writes test sources, prints a script to send
                                           # through mcp__rhino__run_csharp

The live half is tooling/push-tests.cs. It works in Grasshopper documents it opens and
closes itself, and prints one FAIL line per failure, then a summary.
"""

import json
import os
import re
import subprocess
import sys
import tempfile

TOOLING = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(TOOLING)
FIXTURES = os.path.join(ROOT, "script-forge", "audit-fixtures")
EXAMPLES = os.path.join(ROOT, "examples")
WORK = os.path.join(tempfile.gettempdir(), "rhino-gh-kit-push-tests")
PIN = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"
# One has a broken header on purpose; the other shares its name with mystery-surprise.cs.
LEFT_OUT = {"broken-header-py.py", "mystery.cs"}
CS_TYPES = {("double", "list"): "List<double>"}


def push(*args, env=None):
    """Run the real command. -> (plan path or None, stdout, stderr, exit code)"""
    r = subprocess.run([sys.executable, os.path.join(TOOLING, "gh_push.py"), *args],
                       capture_output=True, text=True, env=env)
    m = re.search(r'SetData\([^{]*\{ "push", ("[^"]*") \}', r.stdout)
    return (json.loads(m.group(1)) if m else None), r.stdout, r.stderr, r.returncode


def source(folder, name, lang, inputs, outputs, body, **keys):
    """Write one component source. inputs: (name, type, access, {extra keys})."""
    header = json.dumps({
        "name": name, "description": "Test " + name, **keys,
        "inputs": [dict(name=n, type=t, access=a, description=n + " tip", **x) for n, t, a, x in inputs],
        "outputs": [dict(name=n, type=t, access=a, description=n + " tip") for n, t, a in outputs],
    }, indent=1)
    if lang == "py":
        text = '"""@component ' + header + '\n"""\n' + body + "\n"
    else:
        args = [CS_TYPES.get((t, a), t) + " " + n for n, t, a, _ in inputs]
        args += ["out object " + n for n, _, _ in outputs]
        text = ("/* @component " + header + " */\nusing System;\nusing System.Collections.Generic;\n"
                "using System.Linq;\nusing Grasshopper;\nusing Grasshopper.Kernel;\n\n"
                "public class Script_Instance : GH_ScriptInstance\n{\n  private void RunScript(\n    "
                + ",\n    ".join(args) + ")\n  {\n    " + body + "\n  }\n}\n")
    path = os.path.join(WORK, folder, name.lower() + "." + lang)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as fh:
        fh.write(text)
    return path


def example_files():
    return [os.path.join(EXAMPLES, f) for f in sorted(os.listdir(EXAMPLES))
            if f.endswith((".cs", ".py")) and f not in LEFT_OUT]


# ---------------------------------------------------------------- offline --

def offline():
    failures = []
    count = 0

    def check(name, ok, detail=""):
        nonlocal count
        count += 1
        if not ok:
            failures.append(f"FAIL {name}" + (f"\n      {detail.strip()}" if detail else ""))

    def refused(name, text, *args):
        plan, out, err, code = push(*args)
        check("refuses " + name, plan is None and out == "" and code == 1 and text in err, err or out)

    num = [("N", "double", "item", {})]
    out = [("R", "double", "item")]
    good = source("ok", "Good", "cs", num, out, "R = N;")
    twin = source("ok2", "Good", "cs", num, out, "R = N + 1;")

    for f in sorted(os.listdir(FIXTURES)):
        if f.startswith("err-") or f.startswith("headerless"):
            refused(f, f, os.path.join(FIXTURES, f))
    refused("a bad target", "is not a guid, 'new' or 'all'", good + "=oops")
    refused("a missing file", "nowhere.cs", os.path.join(WORK, "nowhere.cs"))
    refused("two files for one component", "same component", good, twin)
    refused("the whole batch when one file fails", "Nothing prepared", good, os.path.join(FIXTURES, "err-no-name.cs"))
    refused("a header language that disagrees with the extension", "disagrees",
            source("lang", "Lang", "cs", num, out, "R = N;", language="python"))
    odd = os.path.join(WORK, "odd.txt")
    with open(odd, "w", encoding="utf-8") as fh:
        fh.write("x")
    refused("another file type", "not a .cs or .py file", odd)

    plan, text, err, code = push(good + "=" + PIN, twin + "=new", "--force")
    check("two targets make one plan", plan is not None and code == 0, err)
    if plan:
        with open(plan, encoding="utf-8") as fh:
            data = json.load(fh)
        check("force is passed on", data["force"] is True)
        check("targets are passed on", [i["target"] for i in data["items"]] == [PIN, "new"])
        check("the script names a payload that exists",
              os.path.isfile(json.loads(re.search(r'ReadAllText\(("[^"]*")\)', text).group(1))))

    equals = source("a=new", "Equals", "cs", num, out, "R = N;")
    plan, _, err, _ = push(equals)
    check("a path may contain =", plan is not None, err)

    rich = source("rich", "Rich", "py",
                  [("Yes", "bool", "item", {"default": True}), ("Many", "double", "list", {"optional": False})],
                  [("Out", "double", "list")], "Out = Many", nickname="Rch", instanceGuid=PIN)
    plan, _, err, _ = push(rich)
    check("a rich header is accepted", plan is not None, err)
    if plan:
        with open(plan, encoding="utf-8") as fh:
            item = json.load(fh)["items"][0]
        check("identity", (item["name"], item["nickname"], item["pin"], item["language"]) == ("Rich", "Rch", PIN, "python"), str(item))
        check("default", item["inputs"][0]["default"] is True)
        check("optional", [p["optional"] for p in item["inputs"]] == [True, False])
        check("access", [p["access"] for p in item["inputs"]] == ["item", "list"])

    # Without sips an .svg icon is skipped with a warning, or its .png neighbour is used.
    svg = os.path.join(WORK, "icon", "i.svg")
    drawn = source("icon", "Drawn", "cs", num, out, "R = N;", icon="i.svg")
    with open(svg, "w", encoding="utf-8") as fh:
        fh.write('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><rect width="24" height="24"/></svg>')
    png = svg[:-3] + "png"
    if os.path.exists(png):
        os.remove(png)
    bare = {k: v for k, v in os.environ.items() if k != "PATH"}
    bare["PATH"] = os.path.join(WORK, "empty")
    plan, _, err, _ = push(drawn, env=bare)
    check("no sips: warns and carries on", plan is not None and "sips" in err, err)
    with open(png, "wb") as fh:
        fh.write(b"x")
    plan, _, err, _ = push(drawn, env=bare)
    check("no sips: uses the .png beside it", plan is not None and "sips" not in err, err)

    plan, _, err, _ = push(*[f + "=new" for f in example_files()])
    check("every example is accepted", plan is not None, err)

    print("\n".join(failures + [f"{count - len(failures)} passed, {len(failures)} failed"]))
    return 1 if failures else 0


# ------------------------------------------------------------------- live --

STUB = '''using System; using System.IO;
using Rhino.Runtime.Code; using Rhino.Runtime.Code.Languages; using Rhino.Runtime.Code.Execution;
AppDomain.CurrentDomain.SetData("rhino-gh-kit.push-tests", new[] {{ {setup}, {payload} }});
RhinoCode.Languages.QueryLatest(LanguageSpec.CSharp).CreateCode(File.ReadAllText({suite})).Run(new RunContext());'''


def live():
    """Write the sources push-tests.cs pushes, one plan per key, and print the script."""
    plans = {}

    def plan(key, *args):
        path, _, err, _ = push(*args)
        if path is None:
            raise SystemExit(f"could not prepare {key}:\n{err}")
        plans[key] = path

    numbers = ("Numbers", "double", "list", {})
    round_ = ("Round", "int", "item", {"default": 2})
    scale = ("Scale", "double", "item", {"default": 1.0})
    sum_, count = ("Sum", "double", "item"), ("Count", "int", "item")
    abc = [numbers, round_, scale]
    body = "Sum = Math.Round(Numbers.Sum() * Scale, Round); Count = Numbers.Count;"

    def tgt(folder, inputs, outputs, text, **k):
        return source(folder, "Tgt", "cs", inputs, outputs, text, **k)

    snk_in = [("In", "double", "list", {}), ("C", "int", "item", {})]
    snk_out = [("Out", "double", "list"), ("Twice", "int", "item")]

    def snk(folder, outputs, text):
        return source(folder, "Snk", "py", snk_in, outputs, text)

    src = source("base", "Src", "cs", [], [("Nums", "double", "list"), ("R", "int", "item"), ("F", "double", "item")],
                 "Nums = new List<double> { 1.111, 2.222, 4 }; R = 1; F = 10.0;")
    base = tgt("base", abc, [sum_, count], body)
    base_py = snk("base", snk_out, "Out = [v * 2 for v in In]\nTwice = C * 2")
    plan("create", src, base, base_py)
    plan("restore", base)
    plan("restore-py", base_py)
    plus = tgt("body", abc, [sum_, count], body.replace("Round);", "Round) + 1;"))
    plan("body", plus)
    plan("force", plus, "--force")
    plan("all", plus + "=all")
    plan("new", base + "=new")
    plan("no-such-guid", base + "=11111111-2222-3333-4444-555555555555")
    plan("reorder", tgt("reorder", [("Scale", "double", "item", {"default": 3.0}), numbers,
                                    ("Extra", "string", "item", {}), round_],
                        [count, sum_, ("Note", "string", "item")], body + ' Note = Extra ?? "none";'))
    plan("rename", tgt("rename", [numbers, ("Digits", "int", "item", {"default": 2}),
                                  ("Factor", "double", "item", {"default": 1.0})],
                       [("Total", "double", "item"), count],
                       "Total = Math.Round(Numbers.Sum() * Factor, Digits); Count = Numbers.Count;"))
    plan("swap", tgt("swap", [numbers, ("Flag", "bool", "item", {"default": True}), scale], [sum_, count],
                     "Sum = Flag ? Numbers.Sum() * Scale : 0; Count = Numbers.Count;"))
    plan("retype", tgt("retype", [("Numbers", "object", "item", {}), round_, scale], [sum_, count],
                       "Sum = 5; Count = 1;"))
    plan("no-params", tgt("no-params", [], [], 'Print("hi");'))
    plan("bad-type", tgt("bad-type", [("Numbers", "Bananas", "item", {})], [sum_], "Sum = 0;"))
    plan("compile", tgt("compile", abc, [sum_, count], "Sum = Nope; Count = 1;"))
    plan("throw", tgt("throw", abc, [sum_, count], 'Sum = 1; Count = 1; throw new Exception("boom here");'))
    plan("py-syntax", snk("py-syntax", snk_out, "Out = [v * 2 for v in In\nTwice = C * 2"))
    plan("py-throw", snk("py-throw", snk_out, "Out = 1\nTwice = C.nope"))
    plan("py-rename", snk("py-rename", [("Out2", "double", "list"), snk_out[1], ("More", "object", "list")],
                          "Out2 = [v * 2 for v in In]\nTwice = C * 2\nMore = ['a', 'b']"))
    plan("pin", source("pin", "Pinned", "cs", [scale], [sum_], "Sum = Scale;", instanceGuid=PIN))
    plan("other-language", source("pin", "Pinned", "py", [("Scale", "double", "item", {})], [sum_],
                                  "Sum = Scale", instanceGuid=PIN))
    plan("examples", *example_files())

    setup = os.path.join(WORK, "setup.json")
    with open(setup, "w", encoding="utf-8") as fh:
        json.dump({"work": WORK, "pin": PIN, "plans": plans}, fh, indent=1)
    print(STUB.format(setup=json.dumps(setup), payload=json.dumps(os.path.join(TOOLING, "push-scripts.cs")),
                      suite=json.dumps(os.path.join(TOOLING, "push-tests.cs"))))
    return 0


if __name__ == "__main__":
    os.makedirs(WORK, exist_ok=True)
    if sys.argv[1:] == ["--live"]:
        sys.exit(live())
    if sys.argv[1:]:
        sys.exit(__doc__)
    sys.exit(offline())
