"""Regenerates the tweak list in README.md between the TWEAKS markers."""
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TWEAKS_DIR = ROOT / "ffxiv_bundledtweaks" / "Tweaks"
README = ROOT / "README.md"
START, END = "<!-- TWEAKS:START -->", "<!-- TWEAKS:END -->"
EXCLUDED = {"DebugLogging"}  # class names

# "a" + "b" + $"c" ... ; interpolated pieces are only accepted without holes
LITERAL = r'\$?"(?:[^"\\]|\\.)*"'
CONCAT = r'\s*=>\s*(' + LITERAL + r'(?:\s*\+\s*' + LITERAL + r')*)\s*;'
NAME_RE = re.compile(r'override\s+string\s+Name' + CONCAT)
DESC_RE = re.compile(r'override\s+string\s+Description' + CONCAT)
DESC_ANY_RE = re.compile(r'override\s+string\s+Description\b')
CLASS_RE = re.compile(r'((?:\[[^\]]*\]\s*)*)(?:\w+\s+)*class\s+(\w+)')
# strings are matched first so "//" inside them (urls etc.) survives
COMMENT_RE = re.compile(r'''((?:\$@|@\$?)"(?:[^"]|"")*"|\$?"(?:[^"\\\n]|\\.)*"|'(?:[^'\\]|\\.)*')|//[^\n]*|/\*[\s\S]*?\*/''')


def unescape(expr: str) -> str | None:
    parts = re.findall(r'(\$?)"((?:[^"\\]|\\.)*)"', expr)
    if any(interp and re.search(r'(?<!\{)\{(?!\{)', s) for interp, s in parts):
        return None
    s = "".join(s.replace("{{", "{").replace("}}", "}") if interp else s for interp, s in parts)
    s = re.sub(r'\\(.)', lambda m: {"n": " ", "t": " "}.get(m.group(1), m.group(1)), s)
    return re.sub(r'\s+', ' ', s).strip()


def main() -> int:
    names, descs, disabled, bad_desc = {}, {}, set(), set()

    for path in TWEAKS_DIR.rglob("*.cs"):
        src = COMMENT_RE.sub(lambda m: m.group(1) or "", path.read_text(encoding="utf-8"))
        classes = list(CLASS_RE.finditer(src))

        def owner(pos: int) -> str | None:
            return next((c.group(2) for c in reversed(classes) if c.start(2) < pos), None)

        for c in classes:
            if re.search(r'\[\s*Disabled\b', c.group(1)):
                disabled.add(c.group(2))
        for m in NAME_RE.finditer(src):
            if (cls := owner(m.start())) and (name := unescape(m.group(1))):
                names[cls] = name
        for m in DESC_ANY_RE.finditer(src):
            cls = owner(m.start())
            if not cls:
                continue
            if (d := DESC_RE.match(src, m.start())) and (desc := unescape(d.group(1))) is not None:
                descs[cls] = desc
            else:
                bad_desc.add(cls)

    for cls in sorted(bad_desc & names.keys()):
        print(f"::warning::{cls}.Description isn't made of plain string literals; listing name only")

    tweaks = sorted(((names[c], descs.get(c)) for c in names if c not in disabled | EXCLUDED), key=lambda t: t[0].casefold())
    lines = [f"- **{n}**" + (f" - {d}" if d else "") for n, d in tweaks]

    readme = README.read_text(encoding="utf-8")
    if START not in readme or END not in readme:
        print(f"::error::README.md is missing {START} / {END} markers")
        return 1
    head, rest = readme.split(START, 1)
    _, tail = rest.split(END, 1)
    new = f"{head}{START}\n" + "\n".join(lines) + f"\n{END}{tail}"

    if new != readme:
        README.write_text(new, encoding="utf-8", newline="\n")
        print(f"README updated ({len(tweaks)} tweaks)")
    else:
        print("README already up to date")
    return 0


if __name__ == "__main__":
    sys.exit(main())
