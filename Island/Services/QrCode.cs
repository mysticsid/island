using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace Island.Services;

/// <summary>
/// Small QR code encoder (byte mode, error correction level M, versions 1–10, up to 213 bytes).
/// Enough for a link; no extra package needed.
/// </summary>
public static class QrCode
{
    // Level M: total codewords, error-correction codewords per block, number of blocks (index = version).
    static readonly int[] TotalCodewords = { 0, 26, 44, 70, 100, 134, 172, 196, 242, 292, 346 };
    static readonly int[] EccPerBlock = { 0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
    static readonly int[] Blocks = { 0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
    static readonly int[][] Align =
    {
        Array.Empty<int>(), Array.Empty<int>(), new[] { 6, 18 }, new[] { 6, 22 }, new[] { 6, 26 }, new[] { 6, 30 },
        new[] { 6, 34 }, new[] { 6, 22, 38 }, new[] { 6, 24, 42 }, new[] { 6, 26, 46 }, new[] { 6, 28, 50 },
    };

    /// <summary>Returns modules[y, x] (true = dark).</summary>
    public static bool[,] Encode(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        int version = 1;
        for (; version <= 10; version++)
        {
            int capBits = DataCodewords(version) * 8;
            int need = 4 + (version < 10 ? 8 : 16) + data.Length * 8;
            if (need <= capBits) break;
        }
        if (version > 10) throw new ArgumentException("Text too long for a QR code here");

        // ---- bit stream ----
        var bits = new List<bool>();
        void Put(int val, int len) { for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0); }
        Put(0b0100, 4);
        Put(data.Length, version < 10 ? 8 : 16);
        foreach (var b in data) Put(b, 8);
        int capacity = DataCodewords(version) * 8;
        Put(0, Math.Min(4, capacity - bits.Count));
        while (bits.Count % 8 != 0) bits.Add(false);
        for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Put(pad, 8);

        var dataCw = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++) if (bits[i]) dataCw[i >> 3] |= (byte)(1 << (7 - (i & 7)));

        byte[] all = AddEcc(dataCw, version);

        // ---- matrix ----
        int size = version * 4 + 17;
        var m = new bool[size, size];
        var fn = new bool[size, size];
        void Set(int x, int y, bool dark) { m[y, x] = dark; fn[y, x] = true; }

        for (int i = 0; i < size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        void Finder(int cx, int cy)
        {
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= size || y >= size) continue;
                    int d = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    Set(x, y, d != 2 && d != 4);
                }
        }
        Finder(3, 3); Finder(size - 4, 3); Finder(3, size - 4);

        var al = Align[version];
        for (int i = 0; i < al.Length; i++)
            for (int j = 0; j < al.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == al.Length - 1) || (i == al.Length - 1 && j == 0)) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        Set(al[i] + dx, al[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }

        DrawFormat(0, Set, size); // reserve the format areas
        if (version >= 7)
        {
            int rem = version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            long vbits = ((long)version << 12) | (long)rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((vbits >> i) & 1) != 0;
                int a = size - 11 + i % 3, b = i / 3;
                Set(a, b, bit);
                Set(b, a, bit);
            }
        }

        // zig-zag data placement
        int bitIndex = 0, totalBits = all.Length * 8;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (fn[y, x]) continue;
                    if (bitIndex < totalBits) m[y, x] = ((all[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                    bitIndex++;
                }
        }

        // pick the mask that's easiest to scan
        int bestMask = 0, bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            ApplyMask(m, fn, mask, size);
            DrawFormat(mask, (x, y, d) => m[y, x] = d, size);
            int p = Penalty(m, size);
            if (p < bestPenalty) { bestPenalty = p; bestMask = mask; }
            ApplyMask(m, fn, mask, size); // undo (XOR)
        }
        ApplyMask(m, fn, bestMask, size);
        DrawFormat(bestMask, (x, y, d) => m[y, x] = d, size);
        return m;
    }

    static int DataCodewords(int v) => TotalCodewords[v] - EccPerBlock[v] * Blocks[v];

    static void DrawFormat(int mask, Action<int, int, bool> set, int size)
    {
        int data = (0 << 3) | mask; // level M = 00
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;
        bool B(int i) => ((bits >> i) & 1) != 0;

        for (int i = 0; i <= 5; i++) set(8, i, B(i));
        set(8, 7, B(6));
        set(8, 8, B(7));
        set(7, 8, B(8));
        for (int i = 9; i < 15; i++) set(14 - i, 8, B(i));
        for (int i = 0; i < 8; i++) set(size - 1 - i, 8, B(i));
        for (int i = 8; i < 15; i++) set(8, size - 15 + i, B(i));
        set(8, size - 8, true); // always-dark module
    }

    static void ApplyMask(bool[,] m, bool[,] fn, int mask, int size)
    {
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                if (fn[y, x]) continue;
                bool inv = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (inv) m[y, x] = !m[y, x];
            }
    }

    static int Penalty(bool[,] m, int size)
    {
        int p = 0;
        // runs of 5+ same colour, rows and columns
        for (int pass = 0; pass < 2; pass++)
            for (int a = 0; a < size; a++)
            {
                int run = 1;
                for (int b = 1; b < size; b++)
                {
                    bool cur = pass == 0 ? m[a, b] : m[b, a], prev = pass == 0 ? m[a, b - 1] : m[b - 1, a];
                    if (cur == prev) { run++; if (run == 5) p += 3; else if (run > 5) p++; }
                    else run = 1;
                }
            }
        // 2x2 blocks
        for (int y = 0; y < size - 1; y++)
            for (int x = 0; x < size - 1; x++)
                if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1]) p += 3;
        // finder-like 1:1:3:1:1 patterns
        bool[] pat = { true, false, true, true, true, false, true };
        for (int pass = 0; pass < 2; pass++)
            for (int a = 0; a < size; a++)
                for (int b = 0; b + 7 <= size; b++)
                {
                    bool match = true;
                    for (int k = 0; k < 7 && match; k++) match = (pass == 0 ? m[a, b + k] : m[b + k, a]) == pat[k];
                    if (!match) continue;
                    bool lightBefore = true, lightAfter = true;
                    for (int k = 1; k <= 4; k++)
                    {
                        int i1 = b - k, i2 = b + 6 + k;
                        if (i1 >= 0 && (pass == 0 ? m[a, i1] : m[i1, a])) lightBefore = false;
                        if (i2 < size && (pass == 0 ? m[a, i2] : m[i2, a])) lightAfter = false;
                    }
                    if (lightBefore || lightAfter) p += 40;
                }
        // dark/light balance
        int dark = 0;
        foreach (bool v in m) if (v) dark++;
        int total = size * size;
        int k5 = Math.Abs(dark * 20 - total * 10) / total;
        p += k5 * 10;
        return p;
    }

    // ---- Reed–Solomon ----

    static byte[] AddEcc(byte[] data, int version)
    {
        int numBlocks = Blocks[version], ecLen = EccPerBlock[version], raw = TotalCodewords[version];
        int shortBlocks = numBlocks - raw % numBlocks;
        int shortLen = raw / numBlocks; // codewords in a short block, including ecc
        var divisor = Divisor(ecLen);

        var dataBlocks = new List<byte[]>();
        var eccBlocks = new List<byte[]>();
        int k = 0;
        for (int i = 0; i < numBlocks; i++)
        {
            int len = shortLen - ecLen + (i < shortBlocks ? 0 : 1);
            var d = new byte[len];
            Array.Copy(data, k, d, 0, len);
            k += len;
            dataBlocks.Add(d);
            eccBlocks.Add(Remainder(d, divisor));
        }

        var result = new List<byte>(raw);
        int maxData = shortLen - ecLen + 1;
        for (int i = 0; i < maxData; i++)
            foreach (var d in dataBlocks) if (i < d.Length) result.Add(d[i]);
        for (int i = 0; i < ecLen; i++)
            foreach (var e in eccBlocks) result.Add(e[i]);
        return result.ToArray();
    }

    static byte[] Divisor(int degree)
    {
        var r = new byte[degree];
        r[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                r[j] = Mul(r[j], root);
                if (j + 1 < degree) r[j] ^= r[j + 1];
            }
            root = Mul(root, 0x02);
        }
        return r;
    }

    static byte[] Remainder(byte[] data, byte[] divisor)
    {
        var r = new byte[divisor.Length];
        foreach (var b in data)
        {
            int factor = b ^ r[0];
            Array.Copy(r, 1, r, 0, r.Length - 1);
            r[^1] = 0;
            for (int i = 0; i < r.Length; i++) r[i] ^= Mul(divisor[i], factor);
        }
        return r;
    }

    static byte Mul(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    /// <summary>Crisp black-on-white image with a quiet border.</summary>
    public static DrawingImage ToImage(bool[,] m, int quiet = 2)
    {
        int size = m.GetLength(0);
        var g = new GeometryGroup();
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                if (m[y, x]) g.Children.Add(new RectangleGeometry(new Rect(x + quiet, y + quiet, 1, 1)));
        int full = size + quiet * 2;
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, full, full))));
        group.Children.Add(new GeometryDrawing(Brushes.Black, null, g));
        RenderOptions.SetEdgeMode(group, EdgeMode.Aliased);
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }
}
