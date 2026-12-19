"""Reads Oblivion shader packages (Data/Shaders/shaderpackageNNN.sdp): a 12-byte header (100, count, data size), then per entry a 256-byte name, a size and the DX9 bytecode.

Usage: python3 tools/sdp.py <package.sdp>...   lists the WATER entries of each package."""
import struct, sys, os
def entries(path):
    d = open(path,'rb').read()
    magic, count, size = struct.unpack_from('<III', d, 0)
    o = 12; out = []
    for _ in range(count):
        name = d[o:o+256].split(b'\0')[0].decode('latin1'); sz, = struct.unpack_from('<I', d, o+256)
        out.append((name, d[o+260:o+260+sz])); o += 260 + sz
    return out
if __name__ == '__main__':
    for p in sys.argv[1:]:
        names = [n for n, b in entries(p) if 'WATER' in n.upper()]
        print(os.path.basename(p), len(entries(p)), names)
