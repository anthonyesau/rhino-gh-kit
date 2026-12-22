#!/usr/bin/env python3
"""Validate component sources and prepare a push onto the Grasshopper canvas.

    python3 tooling/gh_push.py a.cs b.py                  # update by identity, else create
    python3 tooling/gh_push.py a.cs=GUID b.py=new c.cs=all

Prints a short script to paste into mcp__rhino__run_csharp. Rhino then reads the
plan this wrote and runs tooling/push-scripts.cs, so neither the payload nor the
source passes through the conversation. Run the printed script twice: once with
"push", then, after the canvas has solved, with "check".

The part after `=` says which component each file goes to:

    (nothing)  the header's instanceGuid, else the one script component with the
               header's name and language, else a new component
    GUID       that component
    new        always a new component
    all        every script component with the header's name and language

Nothing is written unless every file passes the same checks as
`gh_meta.py --check`. The header is parsed here and only here: the payload is
handed resolved values.
"""

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import gh_meta  # noqa: E402

PAYLOAD = os.path.join(os.path.dirname(os.path.abspath(__file__)), "push-scripts.cs")
WORK = os.path.join(tempfile.gettempdir(), "rhino-gh-kit-push")
LANGUAGES = {".cs": "csharp", ".py": "python"}
SPELLINGS = {"python": "python", "python3": "python", "py": "python",
             "csharp": "csharp", "cs": "csharp", "c#": "csharp"}
GUID = re.compile(r"[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}", re.I)


def split_target(arg):
    """`path=target` -> (path, target). A path may itself contain `=`."""
    path, eq, target = arg.rpartition("=")
    if eq and (target in ("new", "all") or GUID.fullmatch(target)):
        return path, target
    if eq and not os.path.exists(arg):
        raise ValueError(f"{arg}: {target!r} is not a guid, 'new' or 'all'")
    return arg, ""


def icon_png(value, source, warn):
    """The header's icon as the path of a PNG, or None with a warning."""
    if not value:
        return None
    value = value.strip()
    if value.lower().startswith(("base64:", "data:")):
        import base64
        try:
            data = base64.b64decode(re.split(r"base64[:,]", value, maxsplit=1)[1])
        except (IndexError, ValueError) as e:
            warn(f"embedded icon does not decode ({e}), icon skipped")
            return None
        out = os.path.join(WORK, hashlib.sha1(data).hexdigest()[:16] + ".png")
        with open(out, "wb") as fh:
            fh.write(data)
        return out
    path = os.path.join(os.path.dirname(source), os.path.expanduser(value))
    if not os.path.isfile(path):
        warn(f"icon not found: {path}")
        return None
    if path.lower().endswith(".png"):
        return path
    if not path.lower().endswith(".svg"):
        warn(f"icon must be .svg or .png: {path}")
        return None
    if not shutil.which("sips"):
        beside = os.path.splitext(path)[0] + ".png"
        if os.path.isfile(beside):
            return beside
        warn("an .svg icon needs macOS sips, or a .png of the same name beside it")
        return None
    with open(path, "rb") as fh:
        out = os.path.join(WORK, hashlib.sha1(fh.read()).hexdigest()[:16] + ".png")
    run = subprocess.run(["sips", "-s", "format", "png", "-z", "24", "24", path, "--out", out],
                         capture_output=True, text=True)
    if run.returncode or not os.path.isfile(out):
        warn(f"could not rasterize {path}: {run.stderr.strip()}")
        return None
    return out


def plan_item(path, target, warn):
    """One file -> the dict push-scripts.cs reads. Raises ValueError/HeaderError."""
    path = os.path.realpath(path)
    language = LANGUAGES.get(os.path.splitext(path)[1].lower())
    if language is None:
        raise ValueError(f"{path}: not a .cs or .py file")
    meta = gh_meta.parse_header(path)
    declared = meta.get("language")
    if declared and SPELLINGS.get(declared.lower()) != language:
        raise ValueError(f"{path}: header language {declared!r} disagrees with the file extension")
    problems = gh_meta.check_meta(path, meta)
    if problems:
        raise ValueError("\n".join(problems))
    for w in meta.get("warnings", []):
        warn(w)
    pin = meta.get("instance_guid") or ""
    if pin and not GUID.fullmatch(pin.strip()):
        raise ValueError(f"{path}: header instanceGuid is not a guid")
    with open(path, encoding="utf-8-sig") as fh:
        source = fh.read()

    def side(params):
        return [{"variable": p["variableName"], "name": p["name"], "type": p["hint"],
                 "access": p["access"], "description": p["description"],
                 "optional": p["optional"], "default": p["default"]} for p in params]

    return {"file": path, "language": language, "source": source, "target": target,
            "pin": pin.strip(), "name": meta["name"],
            "nickname": meta.get("nickname") or meta["name"],
            "description": meta["description"],
            "icon": icon_png(meta.get("icon"), path, warn),
            "inputs": side(meta["inputs"]), "outputs": side(meta["outputs"])}


STUB = '''using System; using System.IO;
using Rhino.Runtime.Code; using Rhino.Runtime.Code.Languages; using Rhino.Runtime.Code.Execution;
AppDomain.CurrentDomain.SetData("rhino-gh-kit.push", new[] {{ "push", {plan} }});  // then again with "check"
RhinoCode.Languages.QueryLatest(LanguageSpec.CSharp).CreateCode(File.ReadAllText({payload})).Run(new RunContext());'''


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("files", nargs="+", metavar="FILE[=TARGET]")
    ap.add_argument("--force", action="store_true",
                    help="push even where the script editor is open on the component "
                         "(its unsaved edits are lost)")
    args = ap.parse_args(argv)

    os.makedirs(WORK, exist_ok=True)
    items, failed, seen = [], False, {}
    for arg in args.files:
        try:
            path, target = split_target(arg)
            label = os.path.basename(path)
            item = plan_item(path, target, lambda m: print(f"warning: {label}: {m}", file=sys.stderr))
            key = target.lower() if GUID.fullmatch(target) else \
                (item["pin"].lower() if item["pin"] and not target else (item["name"], item["language"]))
            if target != "new" and key in seen:
                raise ValueError(f"{path}: goes to the same component as {seen[key]}")
            seen[key] = path
            items.append(item)
        except (ValueError, OSError, gh_meta.HeaderError) as e:
            print(f"FAIL {e}", file=sys.stderr)
            failed = True
    if failed:
        print("Nothing prepared. Fix the files above first.", file=sys.stderr)
        return 1

    body = json.dumps({"force": args.force, "items": items})
    plan = os.path.join(WORK, "plan-" + hashlib.sha1(
        (body + str(os.getpid())).encode()).hexdigest()[:12] + ".json")
    with open(plan, "w", encoding="utf-8") as fh:
        fh.write(body)
    print(STUB.format(plan=json.dumps(plan), payload=json.dumps(PAYLOAD)))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
