"""Build records for the macOS and Linux packages, so a release check can tie each package to its source.

  python3 build-record.py source <folder>   SHA-256 of the source tree: every file except build output, by path
  python3 build-record.py image <folder>    every entry of a mounted disk image: file <sha> / link <target> / dir
  python3 build-record.py sha <file>        SHA-256 of one file

Used by build.sh and build-linux.sh. Paths use "/" and are sorted by their UTF-8 bytes.
"""
import hashlib
import os
import sys

# Build output, never source: the same folders the release check skips.
SKIPPED = {"publish", "output", "artifacts", "dist", "LandMark.App/publish", "LandMark.App/dist"}


def sha(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def walk(root):
    for top, dirs, names in os.walk(root):
        here = os.path.relpath(top, root).replace(os.sep, "/")
        here = "" if here == "." else here + "/"
        dirs.sort()
        for name in sorted(dirs + names):
            yield here + name, os.path.join(top, name)


def source(root):
    entries = []
    for top, dirs, names in os.walk(root):
        here = os.path.relpath(top, root).replace(os.sep, "/")
        here = "" if here == "." else here + "/"
        dirs[:] = [d for d in dirs if here + d not in SKIPPED and d not in ("bin", "obj")]
        for name in names:
            path = os.path.join(top, name)
            if os.path.islink(path):
                sys.exit("Unexpected link in the source: " + here + name)
            entries.append((here + name, sha(path)))
    entries.sort(key=lambda e: e[0].encode())
    return hashlib.sha256("".join("%s %s\n" % (digest, name) for name, digest in entries).encode()).hexdigest()


def image(root):
    lines = []
    for name, path in walk(root):
        if os.path.islink(path):
            lines.append("link %s %s" % (os.readlink(path), name))
        elif os.path.isdir(path):
            lines.append("dir %s" % name)
        else:
            lines.append("file %s %s" % (sha(path), name))
    return "\n".join(sorted(lines, key=lambda line: line.split(" ")[-1].encode()))


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[1] not in ("source", "image", "sha"):
        sys.exit(__doc__)
    print({"source": source, "image": image, "sha": sha}[sys.argv[1]](sys.argv[2]))
