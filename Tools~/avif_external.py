"""External AVIF and container tests. Requires NumPy, FFmpeg and a prepared ClientSim bench."""

import argparse
import json
from pathlib import Path
import struct
import subprocess
import sys

import numpy as np

from avif_check import boxes, one, obus, require
from benchmark import ROOT, prepare


def pack(fmt, *args):
    return struct.pack(">" + fmt, *args)


def box(kind, payload, large=False):
    name = kind.encode("ascii")
    if large:
        return pack("I4sQ", 1, name, len(payload)+16) + payload
    return pack("I4s", len(payload)+8, name) + payload


def full(name, payload, version=0, flags=0):
    return box(name, pack("I", version << 24 | flags) + payload)


def leb(n):
    return bytes([n]) if n < 128 else bytes([128 | (n & 127)]) + leb(n >> 7)


def obu(t, data):
    return bytes([t << 3 | 2]) + leb(len(data)) + data


def wrap(source, transform=b"", grid=False, idat=False, split=False, matrix=6, limited=False,
         adjust_frame=None, tile_sources=None):
    """Repackage one coded item or compose a two-by-two grid of coded items."""
    data = one(source, b"mdat")
    meta = one(source, b"meta", True)
    props = one(one(meta, b"iprp"), b"ipco")
    w, h = struct.unpack(">II", one(props, b"ispe", True))
    if adjust_frame:
        data = b"".join(obu(t, adjust_frame(body) if t == 6 else body) for t, body in obus(data))
    if split:
        # The package encoder uses one 64x64-superblock tile, a 68-bit
        # frame header for w,h >64 (two tile spacing flags), then byte alignment.
        units = dict(obus(data))
        frame = units[6]
        bits = 4 + (w > 64) + (h > 64) + 8 + 1 + 16 + 19 + 2 + 2 + 12 + 2
        size = (bits + 7) // 8
        hdr = bytearray(frame[:size])
        if bits % 8:
            hdr[-1] |= 128 >> (bits % 8)
        else:
            hdr.append(128)
        data = (obu(1, units[1]) + obu(5, b"\x04\xb5\x01\x80") + obu(3, hdr)
                + obu(4, frame[size:]) + obu(15, b"\x80"))
    width, height = (w * 2 - 8, h * 2 - 6) if grid else (w, h)
    desc = pack("BBBBHH", 0, 0, 1, 1, width, height) if grid else b""
    ids = [70001 + i for i in range(5 if grid else 1)]
    items = []
    properties = [
        full("ispe", pack("II", w, h)),
        full("pixi", one(props, b"pixi", True)),
        box("av1C", one(props, b"av1C")),
        box("colr", pack("4sHHHB", b"nclx", 1, 13, matrix, 0 if limited else 128)),
        full("ispe", pack("II", width, height)),
    ]
    associations = []
    for i, item in enumerate(ids):
        kind = b"grid" if grid and i == 0 else b"av01"
        items.append(full("infe", pack("IH4sB", item, 0, kind, 0), 3, int(i != 0)))
        a = [5, 2, 4] if kind == b"grid" else [1, 2, 32771, 4]
        if i == 0 and transform:
            for name, body in boxes(transform):
                properties.append(box(name.decode(), body))
                a.append(32768 + len(properties))
        associations.append(pack("IB", item, len(a)) + pack("H" * len(a), *a))
    iref = full("iref", box("dimg", pack("IH4I", ids[0], 4, *ids[1:])), 1) if grid else b""
    iprp = box("iprp", box("ipco", b"".join(properties)) +
               full("ipma", pack("I", len(ids)) + b"".join(associations), 1, 1))
    prefix = (box("ftyp", b"mif1" + bytes(4) + b"avifmif1miaf") + box("free", bytes(7)) +
              box("uuid", bytes(16), True))
    base = 0 if idat else len(prefix) + 16
    records = []
    content = desc
    for i, item in enumerate(ids):
        if grid and i == 0:
            spans = [(0, len(desc))]
        else:
            if tile_sources:
                data = one(tile_sources[i-1], b"mdat")
            cut = len(data) // 2
            spans = [(len(content), cut), (len(content) + cut + 5, len(data) - cut)]
            content += data[:cut] + b"gap!!" + data[cut:]
        records.append(pack("IHHQH", item, int(idat), 0, base, len(spans)) +
                       b"".join(pack("QI", *s) for s in spans))
    iloc = full("iloc", pack("BBI", 0x84, 0x80, len(ids)) + b"".join(records), 2)
    metadata = (full("hdlr", one(meta, b"hdlr", True)) + full("pitm", pack("I", ids[0]), 1)
                + iloc + full("iinf", pack("I", len(ids)) + b"".join(items), 1) + iref + iprp)
    return (prefix + (b"" if idat else box("mdat", content, True)) +
            full("meta", metadata + (box("idat", content) if idat else b"")))


def generate(project, ffmpeg):
    prepare(project)
    directory = project / "Logs/CodecExternal"
    inputs = directory / "inputs"
    inputs.mkdir(exist_ok=True, parents=True)
    rows = []

    def case(name, content, w, h, fmt="420", matrix=6, limited=False, source=None, op="", reject=False):
        (inputs / (name + ".avif")).write_bytes(content)
        rows.append(dict(id=name, width=w, height=h, fmt=fmt, matrix=matrix, limited=limited,
                         source=str(source or ("inputs/" + name + ".avif")), op=op, reject=reject))

    image = ROOT / "Tests~/Images/library.png"
    def encode(name, w, h, fmt="420", opts=(), matrix=1, limited=True, flat=False):
        path = inputs / (name + ".avif")
        space = {1: "bt709", 6: "smpte170m", 9: "bt2020nc"}[matrix]
        source = ["-f", "lavfi", "-i", f"color=c=teal:size={w}x{h}"] if flat else ["-i", str(image)]
        subprocess.run([ffmpeg, "-v", "error", "-y", *source, "-vf",
                        f"scale={w}:{h}:out_color_matrix={space}:out_range={'tv' if limited else 'pc'}",
                        "-pix_fmt", "gray" if fmt == "400" else "yuv" + fmt + "p",
                        "-c:v", "libaom-av1", "-frames:v", "1", "-threads", "4",
                        "-color_range", "tv" if limited else "pc", "-colorspace", space, *opts, str(path)],
                       check=True)
        meta = one(path.read_bytes(), b"meta", True)
        color = one(one(one(meta, b"iprp"), b"ipco"), b"colr")
        require(color.startswith(b"nclx"), "missing fixture color data")
        # FFmpeg writes full-range monochrome even when the requested range was limited.
        case(name, path.read_bytes(), w, h, fmt, matrix, not bool(color[10] & 128))
        return path.read_bytes()

    first = encode("aom-default", 256, 144)
    encode("aom-qmatrix", 128, 96, opts=["-aom-params", "enable-qm=1:qm-min=5:qm-max=5"])
    encode("aom-segments", 128, 96, opts=["-aq-mode", "1"])
    encode("aom-still", 128, 96, opts=["-still-picture", "1"])
    encode("aom-444", 128, 96, "444", matrix=6, limited=False)
    encode("aom-422", 96, 64, "422")
    encode("aom-gray", 96, 64, "400")
    encode("aom-odd", 321, 181)
    encode("aom-500", 500, 333)
    encode("aom-portrait", 97, 173)
    encode("aom-tiles", 256, 256, opts=["-tiles", "2x2"])
    encode("aom-groups", 256, 256, opts=["-tiles", "2x2", "-aom-params",
                                       "num-tile-groups=4:cdf-update-mode=0"])
    encode("aom-128sb", 1920, 1080, opts=["-aom-params", "sb-size=128:enable-cdef=0"], flat=True)
    encode("aom-lossless", 64, 64, opts=["-crf", "0"])
    encode("aom-flat", 64, 64, flat=True)
    encode("aom-flat-gray", 64, 64, "400", flat=True)
    # Deterministic screen content exercises both Y and joint UV palette maps.
    swatches = np.array([[35, 90, 80], [20, 151, 107], [120, 240, 20], [213, 40, 186]], np.uint8)
    cells = np.random.default_rng(50).choice(swatches, (48, 64))
    for sampling in ("420", "444"):
        name = "aom-palette" + sampling
        path = inputs / (name + ".avif")
        subprocess.run([ffmpeg, "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24",
                        "-s", "128x96", "-i", "-", "-vf", "scale=out_color_matrix=bt709:out_range=tv",
                        "-colorspace", "bt709", "-color_range", "tv", "-pix_fmt", f"yuv{sampling}p",
                        "-c:v", "libaom-av1", "-threads", "4", "-aom-params",
                        "tune-content=screen:enable-intrabc=0", str(path)],
                       input=cells.repeat(2, axis=0).repeat(2, axis=1).tobytes(), check=True)
        case(name, path.read_bytes(), 128, 96, sampling, 1, True)
    identity = inputs / "aom-identity.avif"
    subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(image), "-vf", "scale=97:81",
                    "-pix_fmt", "gbrp", "-c:v", "libaom-av1", "-frames:v", "1", "-threads", "4",
                    "-colorspace", "rgb", "-color_trc", "iec61966-2-1", "-color_primaries", "bt709",
                    "-color_range", "pc", "-crf", "0", str(identity)], check=True)
    case("aom-identity", identity.read_bytes(), 97, 81, "444", 0)
    try:
        from PIL import Image, features
        if features.check("avif"):
            path = inputs / "pillow-libavif.avif"
            with Image.open(image) as source:
                source.convert("RGB").resize((160, 90)).save(path, quality=65, subsampling="4:2:0")
            case("pillow-libavif", path.read_bytes(), 160, 90)
    except ImportError:
        pass
    try:
        import av
        from PIL import Image
    except ImportError:
        av = None
    if av and "libsvtav1" in av.codecs_available:
        path = inputs / "svt-deltaq.avif"
        with Image.open(image) as source, av.open(str(path), "w", format="avif") as mux:
            stream = mux.add_stream("libsvtav1", rate=1)
            context = stream.codec_context
            context.width, context.height, context.pix_fmt = 128, 96, "yuv420p"
            context.options = {"preset": "8", "crf": "32", "svtav1-params": "lp=2"}
            frame = av.VideoFrame.from_ndarray(np.asarray(source.convert("RGB").resize((128, 96))), format="rgb24")
            for packet in stream.encode(frame):
                mux.mux(packet)
            for packet in stream.encode():
                mux.mux(packet)
        case("svt-deltaq", path.read_bytes(), 128, 96, limited=True)
    grid_paths = ["inputs/aom-default.avif"]
    coded_tiles = [first]
    for i, color in enumerate(("red", "green", "blue")):
        path = inputs / f"grid-source-{i}.avif"
        subprocess.run([ffmpeg, "-v", "error", "-y", "-f", "lavfi", "-i", f"color=c={color}:size=256x144",
                        "-pix_fmt", "yuv420p", "-c:v", "libaom-av1", "-frames:v", "1", "-threads", "4",
                        "-colorspace", "bt709", "-color_range", "tv", str(path)], check=True)
        grid_paths.append("inputs/" + path.name)
        coded_tiles.append(path.read_bytes())
    case("aom-grid", wrap(first, grid=True, matrix=1, limited=True, tile_sources=coded_tiles), 256, 144,
         matrix=1, limited=True, source=grid_paths[0], op="grid")
    rows[-1]["sources"] = grid_paths
    deep = inputs / "bad-10bit.avif"
    subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(image), "-vf", "scale=96:64",
                    "-pix_fmt", "yuv420p10le", "-c:v", "libaom-av1", "-frames:v", "1", "-threads", "4",
                    str(deep)], check=True)
    case("bad-10bit", deep.read_bytes(), 0, 0, reject=True)
    src = "library-321x181-AVIF-420-q60.avif"
    own = project / "Logs/CodecOdd" / src
    require(own.exists(), "Run the odd-dimension matrix before generating the rewrap tests.")
    raw = own.read_bytes()
    crop = box("clap", pack("8i", 255, 1, 133, 1, -3, 1, 2, 1))
    for name, kwargs in [
        ("padded", dict(adjust_frame=lambda frame: frame + bytes(8))),
        ("after", {}), ("idat", dict(idat=True)), ("split", dict(split=True)),
        ("grid", dict(grid=True, idat=True)), ("crop", dict(transform=crop)),
        ("mirror0", dict(transform=box("imir", bytes([0])))),
        ("mirror1", dict(transform=box("imir", bytes([1])))),
        ("rotate1", dict(transform=box("irot", bytes([1])))),
        ("rotate2", dict(transform=box("irot", bytes([2])))),
        ("rotate3", dict(transform=box("irot", bytes([3])))),
        ("combined", dict(transform=crop + box("irot", bytes([1])) + box("imir", bytes([0])))),
        ("709", dict(matrix=1, limited=True)), ("2020", dict(matrix=9, limited=True)),
    ]:
        case("wrap-" + name, wrap(raw, **kwargs), 321, 181, matrix=kwargs.get("matrix", 6),
             limited=kwargs.get("limited", False), source="../CodecOdd/" + src, op=name)
    for name, content in [("truncated", raw[:-4]), ("avis", raw.replace(b"avif", b"avis")),
                          ("gpu-entropy", wrap(raw, adjust_frame=lambda frame: frame[:12])),
                          ("intra-entropy", wrap(first, adjust_frame=lambda frame: frame[:40])),
                          ("depth", raw.replace(b"pixi" + bytes(4) + b"\x03\x08", b"pixi" + bytes(4) + b"\x03\x0a")),
                          ("invalid", pack("I4sQ", 1, b"ftyp", 1 << 40)),
                          ("size", raw.replace(b"ispe" + bytes(4) + pack("II", 321, 181),
                                               b"ispe" + bytes(4) + pack("II", 1920, 1081))),
                          ("extent", wrap(raw, idat=True).replace(pack("QI", 0, len(one(raw, b"mdat"))//2),
                                                                 pack("QI", 1 << 29, 100)))]:
        case("bad-" + name, content, 0, 0, reject=True)
    write_manifest(directory, rows)


def replay(project):
    """Isolate a decoder change by reusing the benchmark's exact AVIF streams."""
    import shutil

    prepare(project)
    directory = project / "Logs/CodecReplay"
    inputs = directory / "inputs"
    inputs.mkdir(exist_ok=True, parents=True)
    cases = []
    for suite, expected in (("CodecBenchmark", 90), ("CodecOdd", 6)):
        source = project / "Logs" / suite
        rows = [json.loads(line) for line in (source / "measurements.jsonl").read_text().splitlines()]
        images = [row for row in rows if row["codec"] == "AVIF"]
        require(len(images) == expected, "Incomplete AVIF suite " + suite)
        for row in images:
            name = row["id"] + ".avif"
            require(Path(name).name == name and not row["error"], "Invalid benchmark source " + name)
            shutil.copyfile(source / name, inputs / name)
            cases.append(dict(id=row["id"], width=row["width"], height=row["height"], fmt=row["sampling"],
                              source="inputs/" + name, matrix=6, limited=False))
    write_manifest(directory, cases)


def write_manifest(directory, rows):
    (directory / "cases.json").write_text(json.dumps(rows, indent=2))
    (directory / "files.txt").write_text("".join(row["id"] + ".avif\n" for row in rows))


def reference(path, row, ffmpeg):
    w, h, fmt = row["width"], row["height"], row["fmt"]
    raw = subprocess.check_output([ffmpeg, "-v", "error", "-xerror", "-threads", "1", "-i", str(path),
                                   "-frames:v", "1", "-f", "rawvideo", "-"])
    values = np.frombuffer(raw, np.uint8).astype(float)
    if row["matrix"] == 0:
        return values.reshape(3, h, w)[[2, 0, 1]].transpose(1, 2, 0)  # GBR planar
    y = values[:w*h].reshape(h, w)
    u = v = np.zeros_like(y)
    if fmt != "400":
        sx, sy = (1 if fmt == "444" else 2), (2 if fmt == "420" else 1)
        u, v = (values[w*h:].reshape(2, (h+sy-1)//sy, (w+sx-1)//sx)
                .repeat(sy, 1).repeat(sx, 2)[:, :h, :w] - 128)
    if row["limited"]:
        y, u, v = (y-16)*255/219, u*255/224, v*255/224
    kr, kb = {1: (.2126, .0722), 6: (.299, .114), 9: (.2627, .0593)}[row["matrix"]]
    r, b = y + 2*(1-kr)*v, y + 2*(1-kb)*u
    g = (y - kr*r - kb*b)/(1-kr-kb)
    rgb = np.floor(np.stack((r, g, b), -1) + .5).clip(0, 255)
    op = row.get("op", "")
    if op == "grid":
        if row.get("sources"):
            tiles = [rgb] + [reference(path.parent / Path(source).name, dict(row, op=""), ffmpeg)
                             for source in row["sources"][1:]]
            rgb = np.vstack((np.hstack(tiles[:2]), np.hstack(tiles[2:])))[:-6, :-8]
        else:
            rgb = np.tile(rgb, (2, 2, 1))[:-6, :-8]
    if op in ("crop", "combined"):
        rgb = rgb[26:159, 30:285]
    if op.startswith("rotate") or op == "combined":
        rgb = np.rot90(rgb, 1 if op == "combined" else int(op[-1]))
    if op in ("mirror0", "combined"):
        rgb = np.fliplr(rgb)
    if op == "mirror1":
        rgb = np.flipud(rgb)
    return rgb


def verify(project, ffmpeg, suite):
    directory = project / "Logs" / suite
    require((directory / "done.txt").is_file(), "Incomplete ClientSim run")
    measures = [json.loads(line) for line in (directory / "measurements.jsonl").read_text().splitlines()]
    if suite == "CodecOdd":
        require(len(measures) == 6, "Expected 6 odd-dimension tests")
        cases = [dict(id=m["id"], width=m["width"], height=m["height"], fmt=m["sampling"],
                      source=m["id"]+".avif", matrix=6, limited=False) for m in measures]
    else:
        cases = json.loads((directory / "cases.json").read_text())
    by_name = {m["id"]: m for m in measures}
    require(len(measures) == len(by_name) == len(cases) and set(by_name) == {c["id"] for c in cases},
            "Incomplete or stale fixture set")
    for row in cases:
        key = row["id"]
        m = by_name[key]
        status = "rejected" if m["error"] else "decoded"
        if row.get("reject"):
            row["passed"] = bool(m["error"])
        else:
            rgb = reference(directory / row["source"], row, ffmpeg)
            row["passed"] = False
            if not m["error"]:
                require(rgb.shape[:2] == (m["height"], m["width"]), key + " dimensions")
                pixels = np.fromfile(directory / (key + ".rgba"), np.uint8).reshape(*rgb.shape[:2], 4)
                delta = pixels[::-1, :, :3] - rgb
                row["max"] = int(np.abs(delta).max())
                row["rms"] = float(np.sqrt(np.mean(delta**2)))
                row["passed"] = row["max"] <= 3 and row["rms"] <= 1.5
                status += f" max={row['max']} rms={row['rms']:.4f}"
        row.update(seconds=m["decodeSeconds"], error=m["error"])
        print(f"{key:20} {row['seconds']:.3f}s {status} {row['error']}")
    (directory / "results.json").write_text(json.dumps(cases, indent=2))
    failed = sum(not c["passed"] for c in cases)
    print(f"{len(cases)-failed}/{len(cases)} expectations met")
    if failed:
        raise SystemExit(1)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["generate", "run", "verify"])
    parser.add_argument("project", type=Path)
    suites = parser.add_mutually_exclusive_group()
    suites.add_argument("--odd", action="store_true")
    suites.add_argument("--replay", action="store_true", help="Recheck the 90 standard and 6 odd AVIF streams")
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--unity", type=Path)
    args = parser.parse_args()
    project = args.project.resolve()
    suite = "CodecReplay" if args.replay else "CodecOdd" if args.odd else "CodecExternal"
    if args.action != "verify":
        if args.replay:
            replay(project)
        elif args.odd:
            prepare(project)
            import shutil
            shutil.copytree(ROOT / "Tests~/Images", project / "Logs/CodecOdd/images", dirs_exist_ok=True)
        else:
            generate(project, args.ffmpeg)
    if args.action == "run":
        if not args.unity:
            parser.error("--unity is required to run ClientSim")
        subprocess.run([str(args.unity), "-batchmode", *(["-force-d3d11"] if sys.platform == "win32" else []),
                        "-projectPath", str(project), "-executeMethod", "CodecBenchmarkSetup.Run",
                        "-" + suite[0].lower() + suite[1:], "-logFile", str(project / "Logs" / suite / "editor.log")],
                       check=True)
    if args.action != "generate":
        verify(project, args.ffmpeg, suite)
