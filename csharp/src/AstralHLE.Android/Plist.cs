// Port of Plist.kt: reads binary (bplist00) and XML Info.plist files.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace AstralHLE.Android;

/// <summary>Reads binary (bplist00) and XML Info.plist files.</summary>
public static class Plist
{
    public static Dictionary<string, object> Parse(byte[] data)
    {
        bool isBinary = data.Length > 8 && Encoding.ASCII.GetString(data, 0, 8) == "bplist00";
        return isBinary ? new Bin(data).Root() : ParseXml(data);
    }

    public static Dictionary<string, object> parse(byte[] data) => Parse(data);

    private sealed class Bin
    {
        private readonly byte[] d;
        private readonly int offSize;
        private readonly int refSize;
        private readonly long topObj;
        private readonly long offTable;

        public Bin(byte[] d)
        {
            this.d = d;
            int t = d.Length - 32;
            offSize = d[t + 6] & 0xff;
            refSize = d[t + 7] & 0xff;
            topObj = be(t + 16, 8);
            offTable = be(t + 24, 8);
        }

        public long be(int pos, int n)
        {
            long r = 0L;
            for (int i = 0; i < n; i++) r = (r << 8) | (long)(d[pos + i] & 0xff);
            return r;
        }

        public Dictionary<string, object> Root()
        {
            object o = obj((int)topObj, 0);
            return o as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        private int offset(int i) => (int)be((int)(offTable + (long)i * offSize), offSize);

        private object obj(int i, int depth)
        {
            if (depth > 32) return null;
            int p = offset(i);
            int marker = d[p] & 0xff;
            int hi = marker >> 4;
            int lo = marker & 0xf;
            p++;
            // returns (count, position of first element)
            int count = lo;
            int start = p;
            if ((hi == 0x5 || hi == 0x6 || hi == 0xA || hi == 0xD) && lo == 0xf)
            {
                int sz = 1 << (d[p] & 0xf);
                count = (int)be(p + 1, sz);
                start = p + 1 + sz;
            }
            switch (hi)
            {
                case 0x0:
                    if (lo == 8) return false;
                    if (lo == 9) return true;
                    return null;
                case 0x1:
                    return be(p, 1 << lo);
                case 0x2:
                    if (lo == 2) return BitConverter.Int32BitsToSingle((int)be(p, 4));
                    return BitConverter.Int64BitsToDouble(be(p, 8));
                case 0x5:
                    return Encoding.ASCII.GetString(d, start, count);
                case 0x6:
                    return Encoding.BigEndianUnicode.GetString(d, start, count * 2);
                case 0xA:
                {
                    var l = new List<object>(count);
                    for (int k = 0; k < count; k++) l.Add(obj((int)be(start + k * refSize, refSize), depth + 1));
                    return l;
                }
                case 0xD:
                {
                    var m = new Dictionary<string, object>();
                    for (int k = 0; k < count; k++)
                    {
                        string key = obj((int)be(start + k * refSize, refSize), depth + 1) as string;
                        if (key == null) continue;
                        m[key] = obj((int)be(start + (count + k) * refSize, refSize), depth + 1);
                    }
                    return m;
                }
                default:
                    return null;
            }
        }
    }

    private static Dictionary<string, object> ParseXml(byte[] data)
    {
        try
        {
            var doc = XDocument.Load(new MemoryStream(data));
            var dict = doc.Root?.Element("dict");
            if (dict == null) return new Dictionary<string, object>();
            return ReadDict(dict);
        }
        catch
        {
            return new Dictionary<string, object>();
        }
    }

    private static Dictionary<string, object> ReadDict(XElement dict)
    {
        var m = new Dictionary<string, object>();
        var children = dict.Elements().ToList();
        int i = 0;
        while (i + 1 < children.Count)
        {
            string key = children[i].Value;
            i++;
            m[key] = ReadValue(children[i]);
            i++;
        }
        return m;
    }

    private static List<object> ReadArray(XElement array)
    {
        var l = new List<object>();
        foreach (var e in array.Elements()) l.Add(ReadValue(e));
        return l;
    }

    private static object ReadValue(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "dict": return ReadDict(e);
            case "array": return ReadArray(e);
            case "string": return e.Value;
            case "integer":
                return long.TryParse(e.Value.Trim(), out long v) ? (object)v : null;
            case "true": return true;
            case "false": return false;
            default: return null;
        }
    }
}
