#!/usr/bin/env python3
"""Read a Lua 5.1 bytecode file and print its functions, constants and code.

Usage: lua51dump.py FILE [--find NAME] [--proto INDEX]
Without options it prints one line per function: index, line range, params and
the constants it uses. --find NAME lists every function whose code loads that
global or whose constants contain the name, and prints its code. --proto N
prints the code of one function.
"""
import struct
import sys

MAGIC = b"\x1bLua"
NUMBER_SIZE = 8

OPS = {
    0: "MOVE", 1: "LOADK", 2: "LOADBOOL", 3: "LOADNIL", 4: "GETUPVAL",
    5: "GETGLOBAL", 6: "GETTABLE", 7: "SETGLOBAL", 8: "SETUPVAL",
    9: "SETTABLE", 10: "NEWTABLE", 11: "SELF", 12: "ADD", 13: "SUB",
    14: "MUL", 15: "DIV", 16: "MOD", 17: "POW", 18: "UNM", 19: "NOT",
    20: "LEN", 21: "CONCAT", 22: "JMP", 23: "EQ", 24: "LT", 25: "LE",
    26: "TEST", 27: "TESTSET", 28: "CALL", 29: "TAILCALL", 30: "RETURN",
    31: "FORLOOP", 32: "FORPREP", 33: "TFORLOOP", 34: "SETLIST",
    35: "CLOSE", 36: "CLOSURE", 37: "VARARG",
}
RK = 1 << 8


class Reader:
    def __init__(self, data, pos=0):
        self.d = data
        self.p = pos

    def byte(self):
        b = self.d[self.p]
        self.p += 1
        return b

    def u32(self):
        v = struct.unpack_from("<I", self.d, self.p)[0]
        self.p += 4
        return v

    def str(self):
        n = self.u32()
        if n == 0:
            return ""
        s = self.d[self.p:self.p + n - 1]
        self.p += n
        return s.decode("latin-1")


def read_proto(r, protos, src_names):
    source = r.str()
    line_def = r.u32()
    last_line = r.u32()
    nups = r.byte()
    numparams = r.byte()
    is_vararg = r.byte()
    maxstack = r.byte()
    ncode = r.u32()
    code = [r.u32() for _ in range(ncode)]
    nk = r.u32()
    consts = []
    for _ in range(nk):
        t = r.byte()
        if t == 0:
            consts.append(("nil", ""))
        elif t == 1:
            consts.append(("bool", r.byte() != 0))
        elif t == 3:
            if NUMBER_SIZE == 4:
                consts.append(("num", struct.unpack_from("<f", r.d, r.p)[0]))
            else:
                consts.append(("num", struct.unpack_from("<d", r.d, r.p)[0]))
            r.p += NUMBER_SIZE
        elif t == 4:
            consts.append(("str", r.str()))
        else:
            raise ValueError("bad constant type %d" % t)
    nprotos = r.u32()
    children = []
    for _ in range(nprotos):
        children.append(read_proto(r, protos, src_names))
    # debug
    nlines = r.u32()
    lines = [r.u32() for _ in range(nlines)]
    nloc = r.u32()
    for _ in range(nloc):
        r.str()
        r.u32()
        r.u32()
    nup = r.u32()
    for _ in range(nup):
        r.str()
    proto = {
        "index": len(protos),
        "source": source,
        "line": line_def,
        "lastline": last_line,
        "nups": nups,
        "params": numparams,
        "vararg": is_vararg,
        "stack": maxstack,
        "code": code,
        "consts": consts,
        "children": [c["index"] for c in children],
        "lines": lines,
    }
    protos.append(proto)
    return proto


def kc(p, i):
    """Constant i as text (no RK handling)."""
    if i < len(p["consts"]):
        t, v = p["consts"][i]
        return "nil" if t == "nil" else (repr(v) if t == "str" else str(v))
    return "K%d" % i


def kstr(p, i):
    """Operand B/C as text: a register, or a constant when the RK bit is set."""
    if i & RK:
        return kc(p, i & 0xFF)
    return "R%d" % i


def dump(p, protos):
    out = []
    src = p["source"] or "?"
    out.append("function %d  %s  lines %d-%d  params %d  vararg %d  nups %d  stack %d  children %s"
               % (p["index"], src, p["line"], p["lastline"], p["params"], p["vararg"],
                  p["nups"], p["stack"], p["children"]))
    out.append("  constants: " + ", ".join(
        "%r" % (v,) if t == "str" else str(v) for t, v in p["consts"]))
    for pc, ins in enumerate(p["code"]):
        op = ins & 0x3F
        a = (ins >> 6) & 0xFF
        c = (ins >> 14) & 0x1FF
        b = (ins >> 23) & 0x1FF
        bx = (ins >> 14) & 0x3FFFF
        sbx = bx - 131071
        name = OPS.get(op, "OP%d" % op)
        line = p["lines"][pc] if pc < len(p["lines"]) else 0
        if op in (5, 7):                      # GETGLOBAL / SETGLOBAL
            arg = kc(p, bx)
        elif op in (2,):
            arg = "A=%d B=%d C=%d" % (a, b, c)
        elif op in (1,):                      # LOADK
            arg = "A=%d K=%s" % (a, kc(p, bx))
        elif op in (22,):                     # JMP
            arg = "to %d" % (pc + 1 + sbx)
        elif op in (36,):                     # CLOSURE
            arg = "A=%d proto %s" % (a, p["children"][bx] if bx < len(p["children"]) else "?")
        elif op in (6, 9):                    # GETTABLE / SETTABLE
            arg = "A=%d B=%s C=%s" % (a, kstr(p, b), kstr(p, c))
        elif op in (12, 13, 14, 15, 16, 17, 21, 23, 24, 25, 11):
            arg = "A=%d B=%s C=%s" % (a, kstr(p, b), kstr(p, c))
        else:
            arg = "A=%d B=%d C=%d" % (a, b, c)
        out.append("  %4d [%4d] %-10s %s" % (pc, line, name, arg))
    return "\n".join(out)


def main():
    path = sys.argv[1]
    data = open(path, "rb").read()
    assert data[:4] == MAGIC, "not a Lua chunk"
    r = Reader(data, 4)
    version = r.byte()
    fmt = r.byte()
    endian = r.byte()
    sizes = [r.byte() for _ in range(4)]   # int, size_t, instruction, number
    integral = r.byte()
    global NUMBER_SIZE
    NUMBER_SIZE = sizes[3]
    assert version == 0x51 and endian == 1 and sizes[:3] == [4, 4, 4] and NUMBER_SIZE in (4, 8), \
        "only 32-bit little-endian Lua 5.1 chunks are supported"
    protos = []
    read_proto(r, protos, None)
    mode = "list"
    arg = None
    if "--find" in sys.argv:
        mode, arg = "find", sys.argv[sys.argv.index("--find") + 1]
    elif "--consts" in sys.argv:
        mode, arg = "consts", sys.argv[sys.argv.index("--consts") + 1]
    elif "--proto" in sys.argv:
        mode, arg = "proto", int(sys.argv[sys.argv.index("--proto") + 1])
    if mode == "list":
        for p in protos:
            print("%4d  lines %4d-%4d  params %d  consts: %s"
                  % (p["index"], p["line"], p["lastline"], p["params"],
                     ", ".join(v if t == "str" else str(v) for t, v in p["consts"])[:160]))
    elif mode == "proto":
        print(dump(protos[arg], protos))
    elif mode == "consts":
        for p in protos:
            text = "\n".join(str(v) for t, v in p["consts"] if t == "str")
            if arg in text:
                print("function %d lines %d-%d" % (p["index"], p["line"], p["lastline"]))
                for i, (t, v) in enumerate(p["consts"]):
                    print("  K%-3d %-4s %r" % (i, t, v))
    else:
        hits = 0
        for p in protos:
            text = " ".join(str(v) for t, v in p["consts"] if t == "str")
            if arg in text:
                hits += 1
                print(dump(p, protos))
                print()
        print("# %d function(s) mention %s" % (hits, arg))


if __name__ == "__main__":
    main()
