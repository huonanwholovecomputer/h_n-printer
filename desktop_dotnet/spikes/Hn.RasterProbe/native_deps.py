"""Native-dependency facts for the PDFium binary that Docnet.Core ships.

Answers, from the binary itself rather than from documentation:
  * which DLLs pdfium.dll imports at load time (VC++ runtime? UCRT? system DLLs only?)
  * the PE subsystem / minimum-OS fields Windows will enforce
  * whether the package ships a separate redistributable that must be installed

Usage: python native_deps.py <path-to-pdfium.dll>
"""

import struct
import sys


def read_pe(path):
    with open(path, "rb") as fh:
        data = fh.read()

    if data[:2] != b"MZ":
        raise SystemExit("not a PE file (no MZ)")
    pe_off = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe_off:pe_off + 4] != b"PE\0\0":
        raise SystemExit("not a PE file (no PE signature)")

    coff = pe_off + 4
    machine, nsections, timestamp, _, _, opt_size, chars = struct.unpack_from("<HHIIIHH", data, coff)
    opt = coff + 20
    magic = struct.unpack_from("<H", data, opt)[0]
    is_pe32_plus = magic == 0x20B

    # Optional header fields of interest
    os_major, os_minor = struct.unpack_from("<HH", data, opt + 40)
    ss_major, ss_minor = struct.unpack_from("<H", data, opt + 48)[0], struct.unpack_from("<H", data, opt + 50)[0]
    subsystem = struct.unpack_from("<H", data, opt + 68)[0]
    dll_chars = struct.unpack_from("<H", data, opt + 70)[0]

    # Data directories start after the fixed optional-header prefix.
    dd_off = opt + (112 if is_pe32_plus else 96)
    import_rva, _ = struct.unpack_from("<II", data, dd_off + 8)  # entry 1 = import table

    # Section table -> RVA to file offset
    sec_off = opt + opt_size
    sections = []
    for i in range(nsections):
        base = sec_off + i * 40
        name = data[base:base + 8].rstrip(b"\0").decode("ascii", "replace")
        vsize, vaddr, rawsize, rawptr = struct.unpack_from("<IIII", data, base + 8)
        sections.append((name, vaddr, vsize, rawptr, rawsize))

    def rva_to_off(rva):
        for _, vaddr, vsize, rawptr, rawsize in sections:
            if vaddr <= rva < vaddr + max(vsize, rawsize):
                return rawptr + (rva - vaddr)
        return None

    imports = []
    off = rva_to_off(import_rva)
    if off:
        while True:
            desc = data[off:off + 20]
            if len(desc) < 20 or desc == b"\0" * 20:
                break
            name_rva = struct.unpack_from("<I", desc, 12)[0]
            if name_rva == 0:
                break
            n_off = rva_to_off(name_rva)
            if n_off is None:
                break
            end = data.index(b"\0", n_off)
            imports.append(data[n_off:end].decode("ascii", "replace"))
            off += 20

    return {
        "machine": hex(machine),
        "is_64bit": is_pe32_plus,
        "os_version": f"{os_major}.{os_minor}",
        "subsystem_version": f"{ss_major}.{ss_minor}",
        "subsystem": subsystem,
        "dll_characteristics": hex(dll_chars),
        "imports": imports,
        "file_bytes": len(data),
    }


def main():
    path = sys.argv[1]
    info = read_pe(path)

    print(f"binary={path.rsplit(chr(92), 1)[-1].rsplit('/', 1)[-1]}")
    print(f"fileBytes={info['file_bytes']}")
    print(f"machine={info['machine']} is64={info['is_64bit']}")
    print(f"PE_MajorOperatingSystemVersion={info['os_version']}")
    print(f"PE_MajorSubsystemVersion={info['subsystem_version']}")
    print(f"subsystem={info['subsystem']} (2=GUI 3=CUI)")
    print(f"importCount={len(info['imports'])}")
    for dll in info["imports"]:
        print(f"import={dll}")

    vcruntime = [d for d in info["imports"]
                 if d.lower().startswith(("msvcp", "vcruntime", "msvcr", "concrt", "api-ms-win-crt"))]
    print(f"msvc_or_ucrt_imports={vcruntime if vcruntime else 'NONE'}")


if __name__ == "__main__":
    main()
