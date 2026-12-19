"""Minimal D3D9 shader bytecode disassembler (SM 2.x/3.0), with CTAB constant names."""
import struct, sys
sys.path.insert(0, __import__('os').path.dirname(__file__))
from sdp import entries
OPS = {0:'nop',1:'mov',2:'add',3:'sub',4:'mad',5:'mul',6:'rcp',7:'rsq',8:'dp3',9:'dp4',10:'min',11:'max',12:'slt',13:'sge',14:'exp',15:'log',16:'lit',17:'dst',18:'lrp',19:'frc',20:'m4x4',21:'m4x3',22:'m3x4',23:'m3x3',24:'m3x2',25:'call',26:'callnz',27:'loop',28:'ret',29:'endloop',30:'label',31:'dcl',32:'pow',33:'crs',34:'sgn',35:'abs',36:'nrm',37:'sincos',38:'rep',39:'endrep',40:'if',41:'ifc',42:'else',43:'endif',44:'break',45:'breakc',46:'mova',47:'defb',48:'defi',64:'texcoord',65:'texkill',66:'texld',67:'texbem',80:'cnd',81:'def',88:'cmp',89:'bem',90:'dp2add',91:'dsx',92:'dsy',93:'texldd',94:'setp',95:'texldl',96:'breakp'}
REG = {0:'r',1:'v',2:'c',3:'t',4:'oPos',5:'oD',6:'o',7:'i',8:'oC',9:'oDepth',10:'s',14:'b',15:'aL',17:'vMisc',19:'p'}
SRCMOD = {0:'{}',1:'-{}',2:'{}_bias',3:'-{}_bias',4:'{}_bx2',5:'-{}_bx2',6:'1-{}',7:'{}_x2',8:'-{}_x2',9:'{}_dz',10:'{}_dw',11:'abs({})',12:'-abs({})',13:'!{}'}
def regname(t, names):
    rt = ((t >> 28) & 7) | ((t >> 8) & 0x18); n = t & 0x7FF
    base = f"{REG.get(rt, f'?{rt}')}{n}" if rt not in (4, 9) else REG[rt]
    if rt == 2 and n in names: base += f"<{names[n]}>"
    if rt == 10 and ('s', n) in names: base += f"<{names[('s', n)]}>"
    return base
def dst(t, names):
    mask = (t >> 16) & 0xF; mod = (t >> 20) & 0xF
    m = '' if mask == 0xF else '.' + ''.join(c for i, c in enumerate('xyzw') if mask >> i & 1)
    return ('_sat' if mod & 1 else '') + ('_pp' if mod & 2 else ''), regname(t, names) + m
def src(t, names):
    sw = (t >> 16) & 0xFF; mod = (t >> 24) & 0xF
    s = ''.join('xyzw'[(sw >> (2 * i)) & 3] for i in range(4))
    s = '' if s == 'xyzw' else '.' + (s[0] if len(set(s)) == 1 else s)
    return SRCMOD.get(mod, '?{}').format(regname(t, names) + s)
def ctab(data):
    names = {}
    base = 0
    _, _, _, count, info, _, _ = struct.unpack_from('<7I', data, base)
    for k in range(count):
        noff, rset, ridx, rcount, _, _, _ = struct.unpack_from('<IHHHHII', data, info + 20 * k)
        nm = data[noff:data.index(b'\0', noff)].decode()
        for j in range(rcount):
            names[('s', ridx + j) if rset == 3 else ridx + j] = nm + (f'[{j}]' if rcount > 1 else '')
    return names
def disasm(code):
    toks = struct.unpack(f'<{len(code)//4}I', code)
    ver = toks[0]; out = [f"{'ps' if ver >> 16 == 0xFFFF else 'vs'}_{(ver >> 8) & 0xFF}_{ver & 0xFF}"]
    names = {}; i = 1
    while i < len(toks):
        t = toks[i]; op = t & 0xFFFF
        if op == 0xFFFF: break
        if op == 0xFFFE:
            n = (t >> 16) & 0x7FFF; body = code[(i + 1) * 4:(i + 1 + n) * 4]
            if body[:4] == b'CTAB': names = ctab(body[4:])
            i += 1 + n; continue
        ln = (t >> 24) & 0xF
        if (ver & 0xFF00) < 0x200:  # SM1 doesn't store lengths: operand counts by opcode
            ln = {0:0,1:2,2:3,3:3,4:4,5:3,6:2,7:2,8:3,9:3,10:3,11:3,12:3,13:3,14:2,15:2,16:2,17:3,18:4,19:2,20:3,21:3,22:3,23:3,24:3,31:2,78:2,79:2,81:5,66:2,64:1,65:1}[op]
        args = toks[i + 1:i + 1 + ln]; name = OPS.get(op, f'op{op}')
        if op == 81: out.append(f"def {regname(args[0], names)}, " + ', '.join(f'{struct.unpack("<f", struct.pack("<I", a))[0]:g}' for a in args[1:5]))
        elif op == 31:
            mod, d = dst(args[1], names); usage = args[0]
            kind = {2:'_2d',3:'_cube',4:'_volume'}.get((usage >> 27) & 0xF, '') if ((args[1] >> 28) & 7 | (args[1] >> 8) & 0x18) == 10 else ''
            out.append(f"dcl{kind}{mod} {d}")
        elif args:
            mod, d = dst(args[0], names)
            ctrl = '_' + {1:'gt',2:'eq',3:'ge',4:'lt',5:'ne',6:'le'}[(t >> 16) & 7] if op in (41, 45, 94) else ''
            out.append(f"{name}{ctrl}{mod} {d}" + ''.join(', ' + src(a, names) for a in args[1:]))
        else: out.append(name)
        i += 1 + ln
    return out, names
if __name__ == '__main__':
    pkg, want = sys.argv[1], sys.argv[2]
    for n, b in entries(pkg):
        if n == want:
            lines, names = disasm(b)
            print('\n'.join(lines))
