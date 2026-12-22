"""Bundle contracts/money.openapi.yaml + contracts/common/*.yaml into one JSON file for Scalar.

Scalar cannot follow external $ref ('./common/schemas.yaml#/...'), so every external component
is copied into the money document's components and the $ref is rewritten to '#/components/...'.
Run after any contract change:  python scripts/bundle_contract.py
"""
import json
import sys
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / "contracts" / "money.openapi.yaml"
TARGET = ROOT / "src" / "StudRp.Money.Api" / "wwwroot" / "openapi" / "money.json"

docs: dict[Path, dict] = {}


def load(path: Path) -> dict:
    path = path.resolve()
    if path not in docs:
        docs[path] = yaml.safe_load(path.read_text(encoding="utf-8"))
    return docs[path]


def bundle() -> dict:
    root = load(SOURCE)
    components = root.setdefault("components", {})
    origin: dict[tuple[str, str], Path] = {}  # (kind, name) -> file it came from, to detect clashes

    def import_component(file: Path, kind: str, name: str) -> str:
        key = (kind, name)
        if key in origin:
            if origin[key] != file.resolve():
                sys.exit(f"Name clash: components/{kind}/{name} exists in {origin[key]} and {file}")
            return f"#/components/{kind}/{name}"
        origin[key] = file.resolve()
        node = load(file)["components"][kind][name]
        components.setdefault(kind, {})[name] = rewrite(node, file)
        return f"#/components/{kind}/{name}"

    def rewrite(node, file: Path):
        if isinstance(node, list):
            return [rewrite(item, file) for item in node]
        if not isinstance(node, dict):
            return node
        ref = node.get("$ref")
        if isinstance(ref, str):
            target_file, _, pointer = ref.partition("#")
            target = (file.parent / target_file) if target_file else file
            _, comp, kind, name = pointer.split("/", 3)
            assert comp == "components", ref
            if target.resolve() == SOURCE.resolve():
                return node
            return {**{k: rewrite(v, file) for k, v in node.items() if k != "$ref"},
                    "$ref": import_component(target, kind, name)}
        return {k: rewrite(v, file) for k, v in node.items()}

    # Money's own components that are just an alias of a common one (e.g. securitySchemes.bearerAuth).
    for kind, items in list(components.items()):
        for name, node in list(items.items()):
            if isinstance(node, dict) and set(node) == {"$ref"} and not node["$ref"].startswith("#"):
                target_file, _, pointer = node["$ref"].partition("#")
                _, _, ref_kind, ref_name = pointer.split("/", 3)
                if (ref_kind, ref_name) == (kind, name):
                    del items[name]
                    import_component(SOURCE.parent / target_file, kind, name)
                    continue
            origin.setdefault((kind, name), SOURCE.resolve())

    for key in [k for k in root if k != "components"]:
        root[key] = rewrite(root[key], SOURCE)
    for kind, items in list(components.items()):
        for name in list(items):
            if origin.get((kind, name)) == SOURCE.resolve():
                items[name] = rewrite(items[name], SOURCE)
    return root


def check_no_external_refs(node, path="$"):
    if isinstance(node, dict):
        ref = node.get("$ref")
        assert not (isinstance(ref, str) and not ref.startswith("#")), f"external $ref left at {path}: {ref}"
        for k, v in node.items():
            check_no_external_refs(v, f"{path}.{k}")
    elif isinstance(node, list):
        for i, v in enumerate(node):
            check_no_external_refs(v, f"{path}[{i}]")


if __name__ == "__main__":
    result = bundle()
    check_no_external_refs(result)
    TARGET.parent.mkdir(parents=True, exist_ok=True)
    TARGET.write_text(json.dumps(result, ensure_ascii=False, indent=2, default=str), encoding="utf-8")
    print(f"Bundled -> {TARGET.relative_to(ROOT)} ({len(result['paths'])} paths)")
