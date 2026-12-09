"""Adds (or replaces) one version entry in manifest.json, newest first."""
import argparse
import json
from datetime import datetime, timezone
from pathlib import Path

GUID = "84a90dcf-3d6b-4588-ba8f-dd7730cdf42d"

parser = argparse.ArgumentParser()
for name in ("version", "checksum", "url", "abi", "owner", "changelog"):
    parser.add_argument(f"--{name}", required=True)
args = parser.parse_args()

path = Path("manifest.json")
manifest = json.loads(path.read_text(encoding="utf-8")) if path.exists() else []

plugin = next((p for p in manifest if p.get("guid") == GUID), None)
if plugin is None:
    plugin = {
        "guid": GUID,
        "name": "Ad Roll",
        "category": "General",
        "versions": [],
    }
    manifest.append(plugin)

plugin["owner"] = args.owner
plugin["description"] = "Plays a rotation of your own short ads before and during videos."
plugin["overview"] = "Pre-roll and mid-roll ads from a folder you choose."

versions = [v for v in plugin.get("versions", []) if v.get("version") != args.version]
versions.insert(0, {
    "version": args.version,
    "changelog": args.changelog,
    "targetAbi": args.abi,
    "sourceUrl": args.url,
    "checksum": args.checksum,
    "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
})
plugin["versions"] = versions

path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
print(f"manifest.json: Ad Roll {args.version}")
