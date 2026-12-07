"""Stage the first formal Windows package from the verified 1.7.5 payload."""
import hashlib
import json
import shutil
import sys
from pathlib import Path

payload, work = map(Path, sys.argv[1:])
release = work / "release"
release.mkdir(exist_ok=True)
baseline = json.loads((payload.parent / "candidate-manifest.json").read_text(encoding="utf-8-sig"))
versions = work / "stamped"
compiled = work / "built"
replacements = {name: versions / name for name in ("Yingyu.exe", "Yingyu.dll", "Yingyu.Core.dll")}
replacements.update({name: compiled / name for name in
                     ("Yingyu.Update.dll", "Yingyu.Update.pdb", "Yingyu.Update.deps.json")})

def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()

assert {p.relative_to(payload).as_posix() for p in payload.rglob("*") if p.is_file()} == set(baseline)
for name, checksum in baseline.items():
    previous = payload / name
    target = release / name
    assert digest(previous) == checksum, name
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(replacements.get(name, previous), target)

deps = release / "Yingyu.deps.json"
document = json.loads(deps.read_text(encoding="utf-8-sig"))
patched = 0
for targets in document["targets"].values():
    if "Yingyu/1.7.5" not in targets:
        continue
    patched += 1
    app = targets.pop("Yingyu/1.7.5")
    app["dependencies"]["Yingyu.Update"] = "0.0.1"
    targets["Yingyu/0.0.1"] = app
    update = targets.pop("Yingyu.Update/1.7.5")
    update["runtime"]["Yingyu.Update.dll"]["fileVersion"] = "0.0.1.0"
    targets["Yingyu.Update/0.0.1"] = update
assert patched == 1
for component in ("Yingyu", "Yingyu.Update"):
    document["libraries"][f"{component}/0.0.1"] = document["libraries"].pop(f"{component}/1.7.5")
deps.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

hashes = {name: digest(release / name) for name in baseline}
changed = sorted(name for name, checksum in hashes.items() if checksum != baseline[name])
assert len(hashes) == 948 and set(changed) == set(replacements) | {"Yingyu.deps.json"}, changed
assert not any(name.startswith(("Cache/", "Data/")) for name in hashes)
manifest = {"files": len(hashes), "changed": changed, "payloadSha256": hashes}
(work / "payload-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
print(f"{len(hashes)} files, changed: {', '.join(changed)}")
