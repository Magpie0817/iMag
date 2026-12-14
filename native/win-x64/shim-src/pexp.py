import struct
import sys


def pe_exports(path):
    data = open(path, "rb").read()
    if data[:2] != b"MZ":
        raise ValueError("not a PE file")
    e_lfanew = struct.unpack_from("<I", data, 0x3C)[0]
    if data[e_lfanew:e_lfanew + 4] != b"PE\0\0":
        raise ValueError("missing PE signature")
    coff = e_lfanew + 4
    num_sections = struct.unpack_from("<H", data, coff + 2)[0]
    size_opt = struct.unpack_from("<H", data, coff + 16)[0]
    opt = coff + 20
    magic = struct.unpack_from("<H", data, opt)[0]
    dd = opt + (96 if magic == 0x10B else 112)
    exp_rva, exp_size = struct.unpack_from("<II", data, dd)
    if exp_rva == 0:
        return []

    sec = opt + size_opt
    sections = []
    for i in range(num_sections):
        base = sec + i * 40
        vsize, vaddr, rawsize, rawptr = struct.unpack_from("<IIII", data, base + 8)
        sections.append((vaddr, max(vsize, rawsize), rawptr))

    def to_off(rva):
        for vaddr, size, rawptr in sections:
            if vaddr <= rva < vaddr + size:
                return rva - vaddr + rawptr
        return None

    off = to_off(exp_rva)
    if off is None:
        return []
    num_names = struct.unpack_from("<I", data, off + 24)[0]
    names_rva = struct.unpack_from("<I", data, off + 32)[0]
    names_off = to_off(names_rva)
    out = []
    for i in range(num_names):
        name_rva = struct.unpack_from("<I", data, names_off + i * 4)[0]
        name_off = to_off(name_rva)
        if name_off is None:
            continue
        end = data.index(b"\0", name_off)
        out.append(data[name_off:end].decode("ascii", "replace"))
    return sorted(set(out))


if __name__ == "__main__":
    a = set(pe_exports(sys.argv[1]))
    b = set(pe_exports(sys.argv[2]))
    print("旧库导出数 = %d，新库导出数 = %d" % (len(a), len(b)))
    missing = sorted(a - b)
    extra = sorted(b - a)
    print("\n旧库有、新库没有的（托管层可能调用）= %d" % len(missing))
    for m in missing:
        print("  - " + m)
    print("\n新库多出来的 = %d" % len(extra))
    for m in extra[:40]:
        print("  + " + m)
