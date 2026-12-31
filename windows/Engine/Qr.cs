namespace DirectCast.Engine;

/// <summary>QR version 1-M, alphanumeric (up to 20 characters), for the pairing code, and version 3-L for Android's wireless debugging (up to 53 characters).</summary>
static class Qr
{
    const string Alnum = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    public static bool[,] Encode(string text)
    {
        if (text.Length > 53) throw new ArgumentException("too long for version 3-L");
        bool small = text.Length <= 20 && text.All(c => Alnum.Contains(c));
        int size = small ? 21 : 29, dataLen = small ? 16 : 55, ecLen = small ? 10 : 15;
        var bits = new List<int>();
        void Put(int v, int n) { for (int i = n - 1; i >= 0; i--) bits.Add(v >> i & 1); }
        if (!small) { Put(4, 4); Put(text.Length, 8); foreach (var b in System.Text.Encoding.ASCII.GetBytes(text)) Put(b, 8); }
        else { Put(2, 4); Put(text.Length, 9); }
        for (int i = 0; small && i < text.Length; i += 2)
            if (i + 1 < text.Length) Put(Alnum.IndexOf(text[i]) * 45 + Alnum.IndexOf(text[i + 1]), 11); else Put(Alnum.IndexOf(text[i]), 6);
        Put(0, Math.Min(4, dataLen * 8 - bits.Count));
        while (bits.Count % 8 != 0) bits.Add(0);
        for (int p = 0; bits.Count < dataLen * 8; p++) Put(p % 2 == 0 ? 0xEC : 0x11, 8);
        var data = Enumerable.Range(0, dataLen).Select(i => (byte)bits.Skip(i * 8).Take(8).Aggregate(0, (a, b) => a << 1 | b)).ToArray();
        byte[] all = [.. data, .. ReedSolomon(data, ecLen)];

        bool[,]? best = null; int bestScore = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var m = Build(all, mask, size);
            int s = Penalty(m);
            if (s < bestScore) { bestScore = s; best = m; }
        }
        return best!;
    }

    static byte Mul(int a, int b) { int r = 0; for (; b > 0; b >>= 1) { if ((b & 1) == 1) r ^= a; a <<= 1; if (a > 255) a ^= 0x11D; } return (byte)r; }

    static byte[] ReedSolomon(byte[] data, int EcLen)
    {
        var g = new byte[EcLen]; g[^1] = 1; byte root = 1;
        for (int i = 0; i < EcLen; i++)
        {
            for (int j = 0; j < EcLen; j++) { g[j] = Mul(g[j], root); if (j + 1 < EcLen) g[j] ^= g[j + 1]; }
            root = Mul(root, 2);
        }
        var r = new byte[EcLen];
        foreach (var b in data)
        {
            byte f = (byte)(b ^ r[0]);
            Array.Copy(r, 1, r, 0, EcLen - 1); r[^1] = 0;
            for (int j = 0; j < EcLen; j++) r[j] ^= Mul(g[j], f);
        }
        return r;
    }

    static bool[,] Build(byte[] code, int mask, int Size)
    {
        var m = new bool[Size, Size]; var used = new bool[Size, Size]; // [row, col]
        void Set(int r, int c, bool v) { m[r, c] = v; used[r, c] = true; }
        foreach (var (R, C) in new[] { (0, 0), (0, Size - 7), (Size - 7, 0) })
            for (int r = -1; r <= 7; r++) for (int c = -1; c <= 7; c++)
            {
                if (R + r < 0 || R + r >= Size || C + c < 0 || C + c >= Size) continue;
                int d = Math.Max(Math.Abs(r - 3), Math.Abs(c - 3));
                Set(R + r, C + c, d is not 2 and not 4);
            }
        for (int i = 8; i < Size - 8; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        Set(Size - 8, 8, true);
        if (Size == 29) for (int r = -2; r <= 2; r++) for (int c = -2; c <= 2; c++) Set(22 + r, 22 + c, Math.Max(Math.Abs(r), Math.Abs(c)) != 1);

        int f = Size == 21 ? mask : 8 | mask, rem = f; // error level M = 00, L = 01
        for (int i = 0; i < 10; i++) rem = rem << 1 ^ (rem >> 9) * 0x537;
        int fmt = (f << 10 | rem) ^ 0x5412;
        for (int i = 0; i < 15; i++)
        {
            bool b = (fmt >> i & 1) == 1;
            if (i < 6) Set(i, 8, b); else if (i < 8) Set(i + 1, 8, b); else if (i == 8) Set(8, 7, b); else Set(8, 14 - i, b);
            if (i < 8) Set(8, Size - 1 - i, b); else Set(Size - 15 + i, 8, b);
        }

        int k = 0;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int v = 0; v < Size; v++) for (int j = 0; j < 2; j++)
            {
                int c = right - j, r = (right + 1 & 2) == 0 ? Size - 1 - v : v;
                if (used[r, c]) continue;
                bool bit = k < code.Length * 8 && (code[k >> 3] >> (7 - (k & 7)) & 1) == 1; k++;
                m[r, c] = bit ^ mask switch
                {
                    0 => (r + c) % 2 == 0, 1 => r % 2 == 0, 2 => c % 3 == 0, 3 => (r + c) % 3 == 0, 4 => (r / 2 + c / 3) % 2 == 0,
                    5 => r * c % 2 + r * c % 3 == 0, 6 => (r * c % 2 + r * c % 3) % 2 == 0, _ => ((r + c) % 2 + r * c % 3) % 2 == 0
                };
            }
        }
        return m;
    }

    static int Penalty(bool[,] m)
    {
        int s = 0, dark = 0, Size = m.GetLength(0);
        for (int a = 0; a < Size; a++)
            for (int dir = 0; dir < 2; dir++)
            {
                int run = 0; bool prev = false;
                for (int b = 0; b < Size; b++)
                {
                    bool v = dir == 0 ? m[a, b] : m[b, a];
                    run = b > 0 && v == prev ? run + 1 : 1; prev = v;
                    if (run == 5) s += 3; else if (run > 5) s++;
                }
            }
        for (int r = 0; r < Size; r++) for (int c = 0; c < Size; c++)
        {
            if (m[r, c]) dark++;
            if (r > 0 && c > 0 && m[r, c] == m[r - 1, c] && m[r, c] == m[r, c - 1] && m[r, c] == m[r - 1, c - 1]) s += 3;
        }
        return s + Math.Abs(dark * 20 - Size * Size * 10) / (Size * Size) * 10;
    }
}
