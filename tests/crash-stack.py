"""List module offsets on a failed CI smoke process's exception stack.

Read only the local Windows minidump. Do not upload process memory.
Stack words can include saved pointers as well as return addresses.
"""
import struct
import sys
from pathlib import Path

data = Path(sys.argv[1]).read_bytes()


def read(offset, fmt="I"):
    return struct.unpack_from("<" + fmt, data, offset)


count, directory = read(8, "II")
streams = {}
for i in range(count):
    kind, size, rva = read(directory + 12*i, "III")
    streams[kind] = rva

modules = []
for i in range(read(streams[4])[0]):
    entry = streams[4] + 4 + 108*i
    base, size = read(entry, "QI")
    name = read(entry + 20)[0]
    path = data[name+4:name+4+read(name)[0]].decode("utf-16-le")
    modules.append((base, base+size, Path(path).name))

thread = read(streams[6])[0]
for i in range(read(streams[3])[0]):
    entry = streams[3] + 4 + 48*i
    if read(entry)[0] != thread:
        continue
    size, start = read(entry+32, "II")
    print("Exception stack module pointers (not unwound):")
    for offset in range(0, min(size, 8192), 8):
        value = read(start+offset, "Q")[0]
        for base, end, name in modules:
            if base <= value < end:
                print(f"{offset:04x} {name}+0x{value-base:x}")
                break
