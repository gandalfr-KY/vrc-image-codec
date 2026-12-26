"""Check the single-item encoder contract independently of Unity. Not a MIAF certification tool."""

import argparse
from pathlib import Path
import struct
import subprocess


def require(condition, message):
    if not condition:
        raise ValueError(message)


def boxes(blob):
    pos = 0
    while pos < len(blob):
        require(len(blob) - pos >= 8, "short box header")
        size, kind = struct.unpack_from(">I4s", blob, pos)
        header = 8
        if size == 1:
            require(len(blob) - pos >= 16, "short large-size box header")
            size = struct.unpack_from(">Q", blob, pos + 8)[0]
            header += 8
        if size == 0:
            size = len(blob) - pos
        require(header <= size <= len(blob) - pos, "bad size for " + repr(kind))
        yield kind, blob[pos + header : pos + size]
        pos += size


def one(blob, name, full=False):
    matches = [payload for kind, payload in boxes(blob) if kind == name]
    require(len(matches) == 1, "missing or duplicate " + repr(name))
    if full:
        require(matches[0][:4] == bytes(4), "version/flags " + repr(name))
        return matches[0][4:]
    return matches[0]


def obus(payload):
    pos = 0
    while pos < len(payload):
        flags = payload[pos]
        pos += 1
        require(flags & 0x87 == 2, "expected sized, unlayered OBU")
        length = 0
        for index in range(8):
            require(pos < len(payload), "short OBU length")
            b = payload[pos]
            pos += 1
            length |= (b & 127) << (index * 7)
            if b < 128:
                break
        else:
            raise ValueError("invalid LEB128")
        require(length <= len(payload) - pos, "truncated OBU")
        yield flags >> 3, payload[pos : pos + length]
        pos += length


def check(blob):
    require(blob[4:8] == b"ftyp", "ftyp must be first")
    ftyp = one(blob, b"ftyp")
    require(len(ftyp) >= 8 and not len(ftyp) % 4, "malformed brand list")
    brands = {ftyp[i:i+4] for i in range(8, len(ftyp), 4)}
    require(ftyp[:4] == b"avif" and brands >= {b"avif", b"mif1", b"miaf"}, "brands")
    meta = one(blob, b"meta", True)
    require(one(meta, b"hdlr", True)[4:8] == b"pict", "handler")
    item = one(meta, b"pitm", True)
    require(len(item) == 2 and any(item), "primary item")
    info = one(meta, b"iinf", True)
    entry = one(info[2:], b"infe")
    require(info[:2] == b"\0\1" and entry[:12] == b"\2\0\0\0" + item + b"\0\0av01"
            and entry.endswith(b"\0"), "item info")
    loc = one(meta, b"iloc", True)
    require(loc[:10] == b"D\0\0\1" + item + b"\0\0\0\1", "location layout")
    start, length = struct.unpack(">II", loc[10:])
    payload = one(blob, b"mdat")
    require(start == len(blob) - len(payload) and length == len(payload)
            and blob[start:start+length] == payload, "extent")
    iprp = one(meta, b"iprp")
    props = one(iprp, b"ipco")
    assoc = one(iprp, b"ipma", True)
    require(assoc == b"\0\0\0\1" + item + bytes([4, 1, 2, 131, 4])
            and [t for t, _ in boxes(props)] == [b"ispe", b"pixi", b"av1C", b"colr"],
            "associations or essential av1C flag")
    w, h = struct.unpack(">II", one(props, b"ispe", True))
    require(16 <= w <= 1920 and 16 <= h <= 1920 and w*h <= 2073600, "size")
    require(one(props, b"pixi", True) == bytes([3, 8, 8, 8]), "pixel information")
    units = list(obus(payload))
    require([t for t, _ in units] == [2, 1, 6] and not units[0][1] and len(units[2][1]) > 8,
            "OBU layout")
    bits = "".join(f"{b:08b}" for b in units[1][1])

    def read(n):
        nonlocal bits
        require(len(bits) >= n, "truncated sequence header")
        out, bits = bits[:n], bits[n:]
        return int(out, 2)

    profile = read(3)
    profile_brands = brands & {b"MA1A", b"MA1B"}
    require(profile in (0, 1) and profile_brands == {b"MA1A" if profile else b"MA1B"}, "profile brand")
    require(read(2) == 3, "reduced still header")
    level = read(5)
    limits = [(0, 147456, 2048, 1152), (1, 278784, 2816, 1584), (4, 665856, 4352, 2448),
              (5, 1065024, 5504, 3096), (8, 2359296, 6144, 3456)]
    require(level == next(i for i, p, x, y in limits if w*h <= p and w <= x and h <= y), "level")
    xbits, ybits = read(4)+1, read(4)+1
    require((read(xbits)+1, read(ybits)+1) == (w, h), "AV1 and ispe dimensions")
    require(read(6) == 2 and read(1) == 0 and (profile or read(1) == 0), "tools/depth")
    require(read(1) == 1, "color description")
    color = (read(8), read(8), read(8), read(1) << 7)
    require(color == (1, 13, 6, 128) and one(props, b"colr") == struct.pack(">4sHHHB", b"nclx", *color),
            "nclx vs AV1")
    pos = 0 if profile else read(2)
    require(pos == 0 and read(2) == 0 and read(1) == 1 and len(bits) < 8 and "1" not in bits,
            "sample position / trailing bits")
    require(one(props, b"av1C") == bytes([129, (profile << 5) | level, 0 if profile else 12, 0]),
            "av1C vs sequence")
    return w, h, "444" if profile else "420"


def validate(path, ffmpeg, libraries):
    w, h, sampling = check(path.read_bytes())
    subprocess.run([ffmpeg, "-v", "error", "-xerror", "-i", str(path), "-frames:v", "1",
                    "-f", "null", "-"], check=True)
    if libraries:
        import av
        from PIL import Image

        with Image.open(path) as image:
            image.load()
            require(image.size == (w, h), "libavif dimensions")
        with av.open(str(path)) as container:
            require(container.streams.video[0].codec_context.name == "libdav1d", "PyAV needs dav1d")
            frame = next(container.decode(video=0))
            require((frame.width, frame.height) == (w, h) and frame.format.name == "yuv" + sampling + "p",
                    "dav1d output")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--libraries", action="store_true", help="Also use PyAV/dav1d and Pillow/libavif")
    args = parser.parse_args()
    paths = sorted(args.directory.glob("*.avif"))
    require(paths, "no AVIF files")
    for path in paths:
        try:
            validate(path, args.ffmpeg, args.libraries)
        except Exception as exc:
            raise SystemExit(f"{path.name}: {exc}") from exc
    print(f"Verified {len(paths)} encoder files")
