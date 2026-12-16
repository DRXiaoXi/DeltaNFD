"""Content-only validation. No external parser, subprocess, file or device access.

ICC checks mirror the desktop's two disjoint readers: the editable SDR matrix/TRC
IccDocument and the native-original Mhc2Profile. We do not execute a transform,
build a renderer or rewrite a single byte. The workshop has a tighter byte cap.
"""
import base64
import binascii
from decimal import Decimal, InvalidOperation
import hashlib
import json
import math
import re
import struct
import unicodedata

LIMITS = {"icc": 4 * 1024 * 1024, "icm": 4 * 1024 * 1024, "nvidia": 16 * 1024}


class InvalidContent(ValueError):
    pass


def need(condition, message):
    if not condition:
        raise InvalidContent(message)


def plain_name(value):
    need(type(value) is str, "invalid name")
    # Do not silently trim a control character out of an otherwise valid string.
    need(not any(unicodedata.category(c) in {"Cc", "Cs"} for c in value), "invalid name")
    value = value.strip()
    need(1 <= len(value) <= 64, "invalid name length")
    return value


def decode_title(header):
    need(isinstance(header, str) and len(header) <= 1024 and re.fullmatch(r"[A-Za-z0-9_-]+", header), "invalid title")
    try:
        b = base64.b64decode(header + "=" * (-len(header) % 4), altchars=b"-_", validate=True)
        need(base64.urlsafe_b64encode(b).rstrip(b"=").decode("ascii") == header, "invalid title encoding")
        return plain_name(b.decode("utf-8", "strict"))
    except (UnicodeError, binascii.Error) as exc:
        raise InvalidContent("invalid title encoding") from exc


def _object(pairs):
    result = {}
    for key, value in pairs:
        need(key not in result, "duplicate JSON field")
        result[key] = value
    return result


def _keys(value, fields):
    need(type(value) is dict and value.keys() == set(fields.split()), "unexpected JSON structure")


def _integer(value, low, high):
    need(type(value) is int and low <= value <= high, "invalid integer setting")


def _reject_constant(_):
    raise InvalidContent("invalid JSON number")


def _nvidia(raw):
    try:
        doc = json.loads(raw.decode("utf-8", "strict"), object_pairs_hook=_object,
                         parse_constant=_reject_constant, parse_float=Decimal)
        _keys(doc, "format version name channels digitalVibrance hue")
        need(doc["format"] == "deltanfd.nvidia-color", "invalid format")
        _integer(doc["version"], 1, 1)
        plain_name(doc["name"])
        _integer(doc["digitalVibrance"], 0, 100)
        _integer(doc["hue"], 0, 359)
        _keys(doc["channels"], "red green blue")
        for channel in doc["channels"].values():
            _keys(channel, "brightness contrast gamma")
            _integer(channel["brightness"], 0, 100)
            _integer(channel["contrast"], 0, 100)
            gamma = channel["gamma"]
            need(type(gamma) in (int, Decimal) and Decimal("0.30") <= gamma <= Decimal("2.80"), "invalid gamma")
    except (ValueError, UnicodeError, InvalidOperation, RecursionError) as exc:
        raise InvalidContent("invalid NVIDIA preset") from exc


def _u16(b, p):
    return struct.unpack_from(">H", b, p)[0]


def _u32(b, p):
    return struct.unpack_from(">I", b, p)[0]


def _fixed(b, p):
    return struct.unpack_from(">i", b, p)[0] / 65536.0


def _sig(b, p=0):
    return bytes(b[p:p + 4])


def _sized(b, n):
    need(n <= len(b) <= ((n + 3) & ~3) and not any(b[n:]), "invalid tag length or padding")


def _ranges(ranges):
    last_end = 0
    for start, end in sorted(set(ranges)):
        need(start >= last_end, "partially overlapping elements")
        last_end = end


def _utf16(b, legacy=False):
    if legacy and len(b) >= 2 and _u16(b, 0) == 0xfffe:
        return bytes(b[2:]).decode("utf-16-le", "strict")
    return bytes(b).decode("utf-16-be", "strict")


def _mluc(b):
    need(16 <= len(b) <= 1 << 20 and _u32(b, 4) == 0, "invalid mluc")
    count, stride = struct.unpack_from(">II", b, 8)
    end = 16 + count * 12
    need(count <= 1024 and stride == 12 and end <= len(b), "invalid mluc directory")
    locales, ranges = set(), set()
    for p in range(16, end, 12):
        loc, size, offset = struct.unpack_from(">III", b, p)
        need(loc not in locales and size % 2 == 0 and end <= offset <= offset + size <= len(b), "invalid mluc record")
        locales.add(loc)
        if size:
            ranges.add((offset, offset + size))
    _ranges(ranges)
    for start, stop in ranges:
        _utf16(b[start:stop])


def _desc(b):
    need(12 <= len(b) <= 1 << 20, "invalid v2 description")
    ascii_size = _u32(b, 8)
    p = 12 + ascii_size
    need(ascii_size > 0 and p + 8 <= len(b), "invalid v2 description")
    script = p + 8 + 2 * _u32(b, p + 4)
    need(script + 3 <= len(b) and b[script + 2] <= 67 and script + 3 + b[script + 2] <= len(b), "invalid v2 script record")
    _utf16(b[p + 8:script], legacy=True)


def _dictionary(b):
    need(16 <= len(b) <= 1 << 20 and _u32(b, 4) == 0, "invalid dict")
    count, stride = struct.unpack_from(">II", b, 8)
    end = 16 + count * stride
    need(count <= 4096 and stride in (16, 24, 32) and end <= len(b), "invalid dict directory")
    parts = set()
    for p in range(16, end, stride):
        for k in range(0, stride, 8):
            offset, size = struct.unpack_from(">II", b, p + k)
            if not (offset or size):
                continue
            need(end <= offset <= offset + size <= len(b) and (k >= 16 or size % 2 == 0), "invalid dict element")
            if size:
                parts.add((offset, offset + size, k < 16))
    _ranges((a, z) for a, z, _ in parts)
    for a, z, text in parts:
        if text:
            _utf16(b[a:z])
        elif z - a >= 8 and _sig(b, a) == b"mluc":
            _mluc(b[a:z])


def _curve(b):
    need(len(b) >= 12 and _u32(b, 4) == 0, "invalid TRC")
    if _sig(b) == b"curv":
        count = _u32(b, 8)
        need(count <= 65536, "oversized TRC")
        _sized(b, 12 + 2 * count)
        if count == 1:
            need(_u16(b, 12) > 0, "invalid gamma TRC")
        elif count >= 2:
            first = last = _u16(b, 12)
            for (value,) in struct.iter_unpack(">H", b[14:12 + count * 2]):
                need(value >= last, "non-monotonic TRC")
                last = value
            need(last > first, "constant TRC")
        return
    need(_sig(b) == b"para", "unsupported TRC type")
    typ, reserved = struct.unpack_from(">HH", b, 8)
    need(typ <= 4 and reserved == 0, "invalid parametric TRC")
    n = (1, 3, 4, 5, 7)[typ]
    _sized(b, 12 + 4 * n)
    p = [_fixed(b, i) for i in range(12, 12 + 4 * n, 4)] + [0.] * (7 - n)
    need(p[0] > 0, "invalid TRC exponent")
    if typ == 0:
        return
    need(p[1] > 0 and (typ < 3 or p[3] >= 0), "invalid TRC slope")
    threshold = -p[2] / p[1] if typ < 3 else p[4]
    # The two branches are individually nondecreasing by the preceding slope checks.
    # Their extrema and the only possible reversal are therefore at the endpoints
    # or immediately across their join. Find that join on the *client's* 16-bit grid.
    lo, hi = 0, 65536
    while lo < hi:
        mid = (lo + hi) // 2
        if mid / 65535.0 >= threshold:
            hi = mid
        else:
            lo = mid + 1
    previous, maximum, first = None, 0., None
    tolerance = 2 / 65535
    for i in sorted({0, 65535, max(0, lo - 1), min(65535, lo)}):
        x = i / 65535.0
        if x >= threshold:
            v = p[1] * x + p[2]
            need(v >= -tolerance, "invalid TRC base")
            y = math.pow(max(0., v), p[0]) + (p[3] if typ == 2 else p[5] if typ == 4 else 0.)
        else:
            y = 0. if typ == 1 else p[3] if typ == 2 else p[3] * x + (p[6] if typ == 4 else 0.)
        need(math.isfinite(y) and -tolerance <= y <= 1 + tolerance, "TRC outside SDR")
        if previous is not None and y + 1e-12 < previous:
            need(typ >= 3 and i == lo and previous - y <= 4 / 65535, "non-monotonic parametric TRC")
        previous = y
        maximum = max(maximum, min(1., max(0., y)))
        if first is None:
            first = maximum
    need(maximum > first, "constant parametric TRC")


def _vcgt(b):
    need(len(b) >= 12 and _sig(b) == b"vcgt" and _u32(b, 4) == 0, "invalid vcgt header")
    typ = _u32(b, 8)
    if typ == 0:
        need(len(b) >= 18, "short vcgt")
        channels, points, width = struct.unpack_from(">HHH", b, 12)
        need(channels in (1, 3) and points >= 2 and width in (1, 2), "invalid vcgt table")
        _sized(b, 18 + channels * points * width)
        for c in range(channels):
            start = 18 + c * points * width
            last = -1
            for (v,) in struct.iter_unpack(">B" if width == 1 else ">H", b[start:start + points * width]):
                need(v >= last, "non-monotonic vcgt")
                last = v
    elif typ == 1:
        _sized(b, 48)
        for p in (12, 24, 36):
            need(_fixed(b, p) > 0 and 0 <= _fixed(b, p + 4) <= _fixed(b, p + 8) <= 1, "invalid vcgt formula")
    else:
        raise InvalidContent("unknown vcgt type")


def _mhc2_data(b):
    """Check the native MHC2Type in place. Offsets are relative to this tag, not the ICC file."""
    need(len(b) >= 36 and _sig(b) == b"MHC2" and _u32(b, 4) == 0, "invalid MHC2 header")
    count = _u32(b, 8)
    need(count <= 4096, "oversized MHC2 LUT")
    low, peak = _fixed(b, 12), _fixed(b, 16)
    matrix, *channels = struct.unpack_from(">4I", b, 20)

    def region(start, size):
        need(start >= 36 and start % 4 == 0 and start + size <= len(b), "invalid MHC2 offset or extent")
        return start, start + size

    # The optional matrix is 12 *signed* fixed-point words, not an sf32 tag or
    # a diagonal gamma ramp. Its fourth column is ignored by Windows, not rewritten.
    mat = region(matrix, 48) if matrix else None
    # A zero channel offset references no table; preserve the original for WCS
    # rather than manufacturing an identity ramp. Even when count is zero, a
    # non-null pointer must designate a real, aligned sf32 header within this tag.
    tables = {region(off, 8 + 4 * count) for off in channels if off}
    # Only complete RGB table sharing is meaningful, not a matrix/table alias.
    if mat:
        need(mat not in tables, "MHC2 matrix aliases a LUT")
    _ranges(tables | ({mat} if mat else set()))
    for start, stop in tables:
        need(_sig(b, start) == b"sf32" and _u32(b, start + 4) == 0, "invalid MHC2 LUT type")
        for (value,) in struct.iter_unpack(">i", b[start + 8:stop]):
            need(0 <= value <= 65536, "MHC2 LUT sample outside [0,1]")
    return low, peak


def _mhc2_curve_size(b):
    # This may be the first curve in a packed array. Validate geometry, not
    # invertibility for the SDR editor. The native loader owns the transform.
    need(len(b) >= 12 and _u32(b, 4) == 0, "invalid native ICC curve")
    if _sig(b) == b"curv":
        count = _u32(b, 8)
        size = 12 + 2 * count
        need(size <= len(b) and (count != 1 or _u16(b, 12) > 0), "invalid native ICC curve data")
    else:
        typ, reserved = struct.unpack_from(">HH", b, 8)
        need(_sig(b) == b"para" and typ <= 4 and reserved == 0, "invalid native parametric curve")
        size = 12 + 4 * (1, 3, 4, 5, 7)[typ]
        need(size <= len(b) and _fixed(b, 12) > 0, "invalid native parametric curve data")
    return size


def _mhc2_legacy_lut(b, sixteen):
    header, width = (52, 2) if sixteen else (48, 1)
    need(len(b) >= header, "short native color LUT")
    ins, outs, grid, reserved = b[8:12]
    need(1 <= ins <= 15 and 1 <= outs <= 15 and grid >= 2 and not reserved, "invalid native LUT grid")
    in_table, out_table = struct.unpack_from(">2H", b, 48) if sixteen else (256, 256)
    need(min(in_table, out_table) >= 2, "invalid native LUT curve sizes")
    _sized(b, header + (ins * in_table + grid ** ins * outs + outs * out_table) * width)


def _mhc2_multi_lut(b, reverse):
    need(len(b) >= 32, "short native multi-stage LUT")
    ins, outs = b[8:10]
    need(1 <= ins <= 15 and 1 <= outs <= 15 and _u16(b, 10) == 0, "invalid native multi-stage LUT channels")
    regions = []
    for slot, start in enumerate(struct.unpack_from(">5I", b, 12)):
        if not start:
            continue
        need(32 <= start <= len(b) and start % 4 == 0, "invalid native stage offset")
        if slot == 1:
            size = 48
        elif slot == 3:
            lut = b[start:]
            need(len(lut) >= 20 and lut[16] in (1, 2) and not any(lut[17:20]), "invalid native CLUT header")
            need(min(lut[:ins]) >= 2, "invalid native CLUT dimensions")
            size = 20 + math.prod(lut[:ins]) * outs * lut[16]
        else:
            size = 0
            curves = ins if (slot == 4) != reverse else outs
            for i in range(curves):
                size += _mhc2_curve_size(b[start + size:])
                if i + 1 < curves:
                    size = (size + 3) & ~3
        need(start + size <= len(b), "invalid native stage size")
        regions.append((start, start + size))
    _ranges(regions)


def _mhc2_element_list(b):
    need(len(b) >= 16, "short native element list")
    ins, outs, count = struct.unpack_from(">HHI", b, 8)
    end = 16 + count * 8
    need(ins and outs and count <= 4096 and end <= len(b), "invalid native element directory")
    regions = []
    for off, size in struct.iter_unpack(">II", b[16:end]):
        need(off % 4 == 0 and off >= end and size >= 12 and off + size <= len(b), "invalid native element extent")
        need(_u32(b, off + 4) == 0, "invalid native element header")
        regions.append((off, off + size))
    _ranges(regions)


def _mhc2_payload(typ, b):
    # Exactly one inspection per fully shared top-level payload. Known ICC containers
    # are bounds-checked but not executed. Unknown private elements remain opaque.
    if typ == b"mluc":
        _mluc(b)
    elif typ == b"desc":
        _desc(b)
    elif typ == b"dict":
        _dictionary(b)
    elif typ in (b"curv", b"para"):
        _sized(b, _mhc2_curve_size(b))
    elif typ == b"cicp":
        _sized(b, 12)
        need(b[11] in (0, 1), "invalid native CICP range")
    elif typ == b"sf32":
        need((len(b) - 8) % 4 == 0, "invalid native fixed-point array")
    elif typ == b"XYZ ":
        need(len(b) >= 20 and (len(b) - 8) % 12 == 0, "invalid native XYZ array")
    elif typ == b"text":
        need(len(b) >= 9, "invalid native text")
    elif typ in (b"mft1", b"mft2"):
        _mhc2_legacy_lut(b, typ == b"mft2")
    elif typ in (b"mAB ", b"mBA "):
        _mhc2_multi_lut(b, typ == b"mBA ")
    elif typ == b"mpet":
        _mhc2_element_list(b)
    elif typ == b"vcgt":
        need(len(b) >= 12, "short native vcgt")
        mode = _u32(b, 8)
        if mode == 1:
            _sized(b, 48)
        else:
            need(mode == 0 and len(b) >= 18, "invalid native vcgt table")
            channels, points, width = struct.unpack_from(">3H", b, 12)
            need(channels and points and width, "invalid native vcgt dimensions")
            _sized(b, 18 + channels * points * width)
    else:
        return
    need(_u32(b, 4) == 0, "nonzero native tag reserved field")


def _mhc2_profile(tags, regions):
    """Native original path, separate from the SDR matrix/TRC editing path below."""
    low, peak = _mhc2_data(tags[b"MHC2"])
    for name in (b"rXYZ", b"gXYZ", b"bXYZ", b"wtpt", b"lumi"):
        need(name in tags, "missing MHC2 display metadata")
        tag = tags[name]
        _sized(tag, 20)
        need(_sig(tag) == b"XYZ " and _u32(tag, 4) == 0, "invalid MHC2 XYZ metadata")
        x, y, z = struct.unpack_from(">3i", tag, 8)
        if name == b"lumi":
            need(0 <= low < y / 65536.0 <= peak, "invalid MHC2 display luminance")
        else:
            need(y > 0 and x + y + z > 0, "invalid MHC2 chromaticity")
            if name == b"wtpt":
                need(x > 0 and z > 0, "invalid MHC2 white point")

    seen = set()
    for name, tag in tags.items():
        typ = _sig(tag)
        # Legacy/native displays can supply v2 with localized Unicode names;
        # dispatch by actual type here only. The public workshop title is independent.
        if name == b"desc":
            need(typ in (b"mluc", b"desc"), "invalid MHC2 description type")
        elif name == b"cprt":
            need(typ in (b"text", b"mluc"), "invalid MHC2 copyright type")
        elif name in (b"cicp", b"vcgt"):
            need(typ == name, "mismatched native tag type")
        elif name in (b"rTRC", b"gTRC", b"bTRC"):
            need(typ in (b"curv", b"para"), "invalid native TRC type")
        elif name == b"chad":
            need(typ == b"sf32", "invalid native chromatic adaptation type")
            _sized(tag, 44)
        elif name == b"bkpt":
            need(typ == b"XYZ ", "invalid native black point type")
            _sized(tag, 20)
        elif name[:3] in (b"A2B", b"B2A"):
            need(typ in (b"mft1", b"mft2", b"mAB ", b"mBA "), "invalid native color transform type")
        elif name[:3] in (b"D2B", b"B2D"):
            need(typ == b"mpet", "invalid native multi-process transform type")
        if regions[name] not in seen:
            seen.add(regions[name])
            _mhc2_payload(typ, tag)


def _icc(raw):
    b = memoryview(raw)
    need(len(b) >= 132 and _u32(b, 0) == len(b) and _sig(b, 36) == b"acsp", "invalid ICC header")
    pcs = _sig(b, 20)
    need(b[8] in (2, 4) and bytes(b[12:20]) == b"mntrRGB " and pcs in (b"XYZ ", b"Lab "), "expected v2/v4 RGB display profile")
    need(_u32(b, 64) <= 3 and all(abs(_fixed(b, p) - ref) <= .001 for p, ref in ((68, .9642), (72, 1.), (76, .8249))), "invalid ICC PCS")
    if b[8] == 4 and any(b[84:100]):
        digest = hashlib.md5(usedforsecurity=False)  # Required by ICC; the transport digest is SHA-256.
        for part in (b[:44], bytes(4), b[48:64], bytes(4), b[68:84], bytes(16), b[100:]):
            digest.update(part)
        need(digest.digest() == bytes(b[84:100]), "wrong ICC profile ID")
    count = _u32(b, 128)
    end = 132 + count * 12
    need(1 <= count <= 1024 and end <= len(b), "invalid ICC tag directory")
    regions, tags = {}, {}
    for p in range(132, end, 12):
        name, off, size = struct.unpack_from(">4sII", b, p)
        need(name not in tags and off % 4 == 0 and off >= end and size >= 8 and off + size <= len(b), "invalid ICC tag entry")
        regions[name] = (off, off + size)
        tags[name] = b[off:off + size]
    _ranges(regions.values())
    need(all((name == b"MHC2") == (_sig(tag) == b"MHC2") for name, tag in tags.items()), "mismatched MHC2 tag signature")
    if b"MHC2" in tags:
        _mhc2_profile(tags, regions)
        return
    # Nothing below this boundary is relaxed for ordinary SDR editor profiles.
    need(pcs == b"XYZ ", "expected XYZ PCS for an SDR matrix profile")
    need(all(x in tags for x in b"desc cprt wtpt rXYZ gXYZ bXYZ rTRC gTRC bTRC".split()), "missing RGB matrix/TRC tags")
    seen = set()
    for name, tag in tags.items():
        typ = _sig(tag)
        need(name[:3] not in (b"A2B", b"B2A", b"B2D", b"D2B") and name != b"MS00" and
             typ not in (b"mft1", b"mft2", b"mAB ", b"mBA ", b"mpet"), "unsupported ICC pipeline")
        if name == b"cicp":
            _sized(tag, 12)
            need(typ == name and _u32(tag, 4) == 0 and tag[9] in (1, 2, 4, 5, 6, 7, 8, 13, 14, 15) and
                 bytes(tag[10:12]) == b"\x00\x01", "unsupported CICP")
        if regions[name] not in seen:
            seen.add(regions[name])
            if typ == b"mluc":
                _mluc(tag)
            elif typ == b"desc":
                _desc(tag)
            elif typ == b"dict":
                _dictionary(tag)
    need(_sig(tags[b"desc"]) == (b"mluc" if b[8] == 4 else b"desc"), "invalid ICC description")
    need((_sig(tags[b"cprt"]) == b"mluc" if b[8] == 4 else _sig(tags[b"cprt"]) == b"text" and len(tags[b"cprt"]) >= 9), "invalid ICC copyright")
    if b"chad" in tags:
        chad = tags[b"chad"]
        _sized(chad, 44)
        need(_sig(chad) == b"sf32" and _u32(chad, 4) == 0, "invalid chad")
    if b"vcgt" in tags:
        _vcgt(tags[b"vcgt"])
    columns = []
    for name in (b"wtpt", b"rXYZ", b"gXYZ", b"bXYZ"):
        v = tags[name]
        _sized(v, 20)
        need(_sig(v) == b"XYZ " and _u32(v, 4) == 0, "invalid XYZ element")
        col = tuple(_fixed(v, k) for k in (8, 12, 16))
        if name == b"wtpt":
            need(min(col) > 0, "invalid white point")
        else:
            need(max(map(abs, col)) <= 8, "out-of-range matrix")
            columns.append(col)
    (a, d, g), (c2, e, h), (c, f, i) = columns
    det = a * (e * i - f * h) + c2 * (f * g - d * i) + c * (d * h - e * g)
    need(abs(det) >= 1e-8, "singular RGB matrix")
    for off, stop in {regions[name] for name in (b"rTRC", b"gTRC", b"bTRC")}:
        _curve(b[off:stop])


def validate(kind, raw):
    need(kind in LIMITS and 0 < len(raw) <= LIMITS[kind], "unsupported kind or size")
    if kind == "nvidia":
        _nvidia(raw)
    else:
        try:
            _icc(raw)
        except (UnicodeError, struct.error, OverflowError) as exc:
            raise InvalidContent("invalid ICC data") from exc
