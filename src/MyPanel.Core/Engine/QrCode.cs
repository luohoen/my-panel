using System.Text;

namespace MyPanel.Core.Engine;

/// <summary>
/// 极简二维码生成器（纯托管实现，零第三方依赖）：字节模式、纠错等级 L、版本 1–10，
/// 足够容纳 Cloudflare Tunnel 生成的 https://xxx.trycloudflare.com 地址。
/// 输出 N×N 布尔矩阵（true = 深色模块），界面直接按模块画方块即可。
/// </summary>
public static class QrCode
{
    // 版本 1–10、纠错等级 L 的分块表：(块数, 每块总码字数, 每块数据码字数)
    private static readonly (int Count, int Total, int Data)[][] Blocks =
    [
        [(1, 26, 19)],
        [(1, 44, 34)],
        [(1, 70, 55)],
        [(1, 100, 80)],
        [(1, 134, 108)],
        [(2, 86, 68)],
        [(2, 98, 78)],
        [(2, 121, 97)],
        [(2, 146, 116)],
        [(2, 86, 68), (2, 87, 69)]
    ];

    private static readonly int[][] AlignmentCenters =
    [
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46],
        [6, 28, 50]
    ];

    private static readonly byte[] ExpTable = new byte[512];
    private static readonly byte[] LogTable = new byte[256];
    private static bool _tablesReady;

    static QrCode()
    {
        // GF(256)，本原多项式 x^8 + x^4 + x^3 + x^2 + 1 (0x11D)
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            ExpTable[i] = (byte)x;
            LogTable[x] = (byte)i;
            x <<= 1;
            if (x >= 0x100) x ^= 0x11D;
        }
        for (var i = 255; i < ExpTable.Length; i++) ExpTable[i] = ExpTable[i - 255];
        _tablesReady = true;
    }

    /// <summary>把文本编码为二维码矩阵；超出容量时抛出 ArgumentException。</summary>
    public static bool[,] Encode(string text)
    {
        if (!_tablesReady) _ = ExpTable.Length; // 触发静态构造（防御性）
        var bytes = Encoding.UTF8.GetBytes(text ?? "");
        var version = ChooseVersion(bytes.Length);
        if (version == 0) throw new ArgumentException("内容过长，无法生成二维码", nameof(text));

        var allCodewords = AddErrorCorrection(bytes, version);
        return BuildMatrix(allCodewords, version);
    }

    /// <summary>矩阵边长（模块数）。</summary>
    public static int SizeOf(int version) => 17 + 4 * version;

    private static int ChooseVersion(int byteCount)
    {
        for (var v = 1; v <= Blocks.Length; v++)
        {
            var dataCodewords = Blocks[v - 1].Sum(b => b.Count * b.Data);
            var headerBits = 4 + (v <= 9 ? 8 : 16);
            if (headerBits + byteCount * 8 <= dataCodewords * 8) return v;
        }
        return 0;
    }

    private static byte[] BuildDataCodewords(byte[] payload, int version)
    {
        var groups = Blocks[version - 1];
        var dataCodewords = groups.Sum(g => g.Count * g.Data);
        var bits = new List<bool>(dataCodewords * 8);
        void Append(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }
        Append(0b0100, 4);
        Append(payload.Length, version <= 9 ? 8 : 16);
        foreach (var b in payload) Append(b, 8);
        var capacityBits = dataCodewords * 8;
        var terminator = Math.Min(4, capacityBits - bits.Count);
        for (var i = 0; i < terminator; i++) bits.Add(false);
        while (bits.Count % 8 != 0) bits.Add(false);

        var result = new List<byte>(dataCodewords);
        for (var i = 0; i < bits.Count; i += 8)
        {
            var value = 0;
            for (var j = 0; j < 8; j++) value = (value << 1) | (bits[i + j] ? 1 : 0);
            result.Add((byte)value);
        }
        var pad = new byte[] { 0xEC, 0x11 };
        for (var i = 0; result.Count < dataCodewords; i++) result.Add(pad[i % 2]);
        return result.ToArray();
    }

    /// <summary>按版本与掩码生成最终码字序列（数据交织 + 纠错交织）。</summary>
    private static byte[] AddErrorCorrection(byte[] payload, int version)
    {
        var groups = Blocks[version - 1];
        var data = BuildDataCodewords(payload, version);
        var blocks = new List<(byte[] Data, byte[] Ecc)>();
        var offset = 0;
        var eccLength = groups[0].Total - groups[0].Data;
        foreach (var group in groups)
        {
            for (var i = 0; i < group.Count; i++)
            {
                var blockData = data.AsSpan(offset, group.Data).ToArray();
                offset += group.Data;
                blocks.Add((blockData, ComputeEcc(blockData, eccLength)));
            }
        }

        var result = new List<byte>(blocks.Sum(b => b.Data.Length + b.Ecc.Length));
        var maxData = blocks.Max(b => b.Data.Length);
        for (var i = 0; i < maxData; i++)
            foreach (var block in blocks)
                if (i < block.Data.Length) result.Add(block.Data[i]);
        for (var i = 0; i < eccLength; i++)
            foreach (var block in blocks) result.Add(block.Ecc[i]);
        return result.ToArray();
    }

    private static byte[] ComputeEcc(byte[] data, int eccLength)
    {
        // 生成多项式 ∏(x - α^i)，最高项系数为 1
        var gen = new byte[eccLength + 1];
        gen[0] = 1;
        for (var i = 0; i < eccLength; i++)
        {
            var next = new byte[eccLength + 1];
            for (var j = 0; j <= i; j++)
            {
                next[j] ^= gen[j];
                next[j + 1] ^= GaloisMultiply(gen[j], ExpTable[i]);
            }
            gen = next;
        }

        var remainder = new byte[data.Length + eccLength];
        Array.Copy(data, remainder, data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            var factor = remainder[i];
            if (factor == 0) continue;
            for (var j = 0; j <= eccLength; j++)
                remainder[i + j] ^= GaloisMultiply(gen[j], factor);
        }
        return remainder[data.Length..];
    }

    private static byte GaloisMultiply(byte a, byte b)
    {
        if (a == 0 || b == 0) return 0;
        return ExpTable[LogTable[a] + LogTable[b]];
    }

    private static bool[,] BuildMatrix(byte[] codewords, int version)
    {
        var size = SizeOf(version);
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        void SetFunction(int row, int col, bool dark)
        {
            if (row < 0 || col < 0 || row >= size || col >= size) return;
            modules[row, col] = dark;
            isFunction[row, col] = true;
        }

        // 定位图案（含分隔符）：左上、右上、左下
        void PlaceFinder(int top, int left)
        {
            for (var r = -1; r <= 7; r++)
            for (var c = -1; c <= 7; c++)
            {
                var dark = r >= 0 && r <= 6 && c >= 0 && c <= 6 &&
                           (r == 0 || r == 6 || c == 0 || c == 6 ||
                            (r >= 2 && r <= 4 && c >= 2 && c <= 4));
                SetFunction(top + r, left + c, dark);
            }
        }
        PlaceFinder(0, 0);
        PlaceFinder(0, size - 7);
        PlaceFinder(size - 7, 0);

        // 校正图案
        var centers = AlignmentCenters[version - 1];
        foreach (var r in centers)
        foreach (var c in centers)
        {
            if (isFunction[r, c]) continue; // 与定位图案重叠的三个角跳过
            for (var dr = -2; dr <= 2; dr++)
            for (var dc = -2; dc <= 2; dc++)
                SetFunction(r + dr, c + dc, Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1);
        }

        // 时序图案
        for (var i = 8; i < size - 8; i++)
        {
            var dark = i % 2 == 0;
            if (!isFunction[6, i]) SetFunction(6, i, dark);
            if (!isFunction[i, 6]) SetFunction(i, 6, dark);
        }

        // 格式信息区域先占位（稍后写入真实值）
        for (var i = 0; i <= 8; i++)
        {
            if (i != 6) SetFunction(8, i, false);
            if (i != 6) SetFunction(i, 8, false);
        }
        for (var i = 0; i < 8; i++) SetFunction(8, size - 1 - i, false);
        for (var i = 0; i < 7; i++) SetFunction(size - 1 - i, 8, false);
        SetFunction(size - 8, 8, true); // 固定深色模块

        // 版本信息（版本 ≥ 7）
        if (version >= 7)
        {
            var rem = version;
            for (var i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            var bits = (version << 12) | rem;
            for (var i = 0; i < 18; i++)
            {
                var dark = ((bits >> i) & 1) != 0;
                var a = size - 11 + i % 3;
                var b = i / 3;
                SetFunction(b, a, dark);
                SetFunction(a, b, dark);
            }
        }

        // 把码字按 Z 字形填入数据区
        var dataBits = new List<bool>(codewords.Length * 8);
        foreach (var cw in codewords)
            for (var i = 7; i >= 0; i--)
                dataBits.Add(((cw >> i) & 1) != 0);

        var bitIndex = 0;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var col = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var row = upward ? size - 1 - vert : vert;
                    if (isFunction[row, col]) continue;
                    var dark = bitIndex < dataBits.Count && dataBits[bitIndex];
                    bitIndex++;
                    modules[row, col] = dark;
                }
            }
        }

        // 选掩码：对 8 种掩码逐一施加并打分，取分数最低者
        var bestMask = 0;
        var bestScore = int.MaxValue;
        var candidate = new bool[size, size];
        for (var mask = 0; mask < 8; mask++)
        {
            Array.Copy(modules, candidate, modules.Length);
            ApplyMask(candidate, isFunction, size, mask);
            var score = Penalty(candidate, size);
            if (score < bestScore)
            {
                bestScore = score;
                bestMask = mask;
            }
        }
        Array.Copy(modules, candidate, modules.Length); // 重新从原始矩阵生成最佳掩码结果
        ApplyMask(candidate, isFunction, size, bestMask);
        WriteFormatBits(candidate, size, bestMask);
        return candidate;
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        for (var row = 0; row < size; row++)
        for (var col = 0; col < size; col++)
        {
            if (isFunction[row, col]) continue;
            var invert = mask switch
            {
                0 => (col + row) % 2 == 0,
                1 => row % 2 == 0,
                2 => col % 3 == 0,
                3 => (col + row) % 3 == 0,
                4 => (col / 3 + row / 2) % 2 == 0,
                5 => col * row % 2 + col * row % 3 == 0,
                6 => (col * row % 2 + col * row % 3) % 2 == 0,
                7 => ((col + row) % 2 + col * row % 3) % 2 == 0,
                _ => false
            };
            if (invert) modules[row, col] = !modules[row, col];
        }
    }

    private static void WriteFormatBits(bool[,] modules, int size, int mask)
    {
        // 纠错等级 L 的格式位为 01
        var data = (1 << 3) | mask;
        var rem = data;
        for (var i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        var bits = ((data << 10) | rem) ^ 0x5412;

        bool Bit(int i) => ((bits >> i) & 1) != 0;
        // 第一份：左上角周围
        for (var i = 0; i <= 5; i++) modules[i, 8] = Bit(i);
        modules[7, 8] = Bit(6);
        modules[8, 8] = Bit(7);
        modules[8, 7] = Bit(8);
        for (var i = 9; i < 15; i++) modules[8, 14 - i] = Bit(i);
        // 第二份：右上与左下
        for (var i = 0; i < 8; i++) modules[8, size - 1 - i] = Bit(i);
        for (var i = 8; i < 15; i++) modules[size - 15 + i, 8] = Bit(i);
        modules[size - 8, 8] = true;
    }

    /// <summary>简化版掩码评分：连续同色、2×2 色块与黑白平衡；只用于挑选更易识别的掩码。</summary>
    private static int Penalty(bool[,] m, int size)
    {
        var score = 0;
        // 行 / 列连续同色 ≥ 5
        for (var i = 0; i < size; i++)
        {
            var rowRun = 1;
            var colRun = 1;
            for (var j = 1; j < size; j++)
            {
                if (m[i, j] == m[i, j - 1])
                {
                    rowRun++;
                    if (rowRun == 5) score += 3;
                    else if (rowRun > 5) score++;
                }
                else rowRun = 1;
                if (m[j, i] == m[j - 1, i])
                {
                    colRun++;
                    if (colRun == 5) score += 3;
                    else if (colRun > 5) score++;
                }
                else colRun = 1;
            }
        }
        // 2×2 同色块
        for (var r = 0; r < size - 1; r++)
        for (var c = 0; c < size - 1; c++)
        {
            var v = m[r, c];
            if (v == m[r, c + 1] && v == m[r + 1, c] && v == m[r + 1, c + 1]) score += 3;
        }
        // 黑白比例偏离 50% 的程度
        var dark = 0;
        for (var r = 0; r < size; r++)
        for (var c = 0; c < size; c++)
            if (m[r, c]) dark++;
        var percent = dark * 100 / (size * size);
        score += Math.Abs(percent - 50) / 5 * 10;
        return score;
    }
}
