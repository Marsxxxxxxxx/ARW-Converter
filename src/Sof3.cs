using System;
using System.IO;

namespace ArwConverter
{
    // Sony full-size ARW 4.0 stores a 512x512 Bayer tile as four 256x256
    // components, predictor 1. No color conversion or demosaicing takes place.
    internal sealed class Sof3
    {
        internal const int Pitch = 8704, Rows = 6144, Count = 204;
        private const int LookupBits = 16;
        private static readonly byte[] Frame = Hex("FFD8FFC300140E0100010004011100021100031100041100FFC4");
        private static readonly byte[] Scan = Hex("FFDA000E040100020003000400010000");
        internal static readonly byte[] Standard = Hex(
            "FFD8FFC300140E0100010004011100021100031100041100FFC4002200000104020301010101010000000000000708060509040A030B0200010C0D0EFFDA000E040100020003000400010000");
        internal static readonly Sof3 Default = new Sof3(Standard);
        private readonly byte[] header;
        private readonly int[] symbols;
        private readonly int[] codes = new int[15], widths = new int[15];
        private readonly int lookup;
        private static readonly byte[] Categories = CategoriesForDifferences();

        private static byte[] Hex(string input)
        {
            byte[] bytes = new byte[input.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(input.Substring(i * 2, 2), 16);
            return bytes;
        }

        private static byte[] CategoriesForDifferences()
        {
            byte[] n = new byte[16384];
            for (int i = 1; i < n.Length; i++) n[i] = (byte)(1 + n[i >> 1]);
            return n;
        }

        internal static bool Match(byte[] data, int pos, byte[] pattern)
        {
            if (pos < 0 || pos > data.Length - pattern.Length) return false;
            for (int i = 0; i < pattern.Length; i++)
                if (data[pos + i] != pattern[i]) return false;
            return true;
        }

        internal static Sof3 Read(byte[] data, int pos, int available)
        {
            if (available < 62 || pos < 0 || pos > data.Length - available ||
                !Match(data, pos, Frame) || data[pos + 26] != 0 || data[pos + 28] != 0)
                throw new InvalidDataException("图块不是受支持的 14 位 SOF3。");
            int len = 26 + data[pos + 27] + Scan.Length;
            if (len < 62 || len > 76 || len > available || !Match(data, pos + len - Scan.Length, Scan))
                throw new InvalidDataException("不支持此 JPEG 预测器或分量布局。");
            if (Match(data, pos, Standard)) return Default;
            byte[] prefix = new byte[len];
            Buffer.BlockCopy(data, pos, prefix, 0, len);
            return new Sof3(prefix);
        }

        private Sof3(byte[] prefix)
        {
            header = prefix;
            for (int n = 1; n <= LookupBits; n++)
                if (prefix[28 + n] > 0) lookup = n;
            symbols = new int[1 << lookup];
            int code = 0, k = 45;
            for (int n = 1; n <= lookup; n++)
            {
                code <<= 1;
                for (int j = 0; j < prefix[28 + n]; j++, code++)
                {
                    if (k >= header.Length - Scan.Length || code >= (1 << n) - 1)
                        throw new InvalidDataException("JPEG 码表长度错误。");
                    int category = prefix[k++];
                    if (category > 14 || widths[category] != 0)
                        throw new InvalidDataException("JPEG 码表内容错误。");
                    codes[category] = code;
                    widths[category] = n;
                    int first = code << (lookup - n), end = (code + 1) << (lookup - n);
                    for (int p = first; p < end; p++) symbols[p] = (n << 8) | category;
                }
            }
            if (k != header.Length - Scan.Length) throw new InvalidDataException("JPEG 码表不完整。");
        }

        internal void SavePrefix(byte[] buffer, int pos)
        {
            Buffer.BlockCopy(header, 0, buffer, pos, header.Length);
        }

        private sealed class Reader
        {
            private readonly byte[] source;
            private readonly int end;
            private int pos, used;
            private uint bits;
            private readonly Sof3 codec;

            internal Reader(Sof3 codec, byte[] data, int start, int length)
            {
                this.codec = codec;
                source = data;
                pos = start + codec.header.Length;
                int limit = start + length;
                int eoi = limit;
                while (eoi > pos && data[eoi - 1] == 255) eoi--;
                if (limit - eoi > 15 || eoi < pos + 3 || data[eoi - 2] != 255 || data[eoi - 1] != 217)
                    throw new InvalidDataException("图块缺少结束符或填充错误。");
                end = eoi - 2;
            }

            private void Fill(int n)
            {
                while (used < n && pos < end)
                {
                    uint next = source[pos++];
                    if (next == 255 && (pos == end || source[pos++] != 0))
                        throw new InvalidDataException("意外的 JPEG 标记。");
                    bits = (bits << 8) | next;
                    used += 8;
                }
            }

            internal ushort Sample(int prediction)
            {
                int n = codec.lookup;
                if (used < n) Fill(n);
                int key = (int)(used < n ? bits << (n - used) : bits >> (used - n));
                int entry = codec.symbols[key & (codec.symbols.Length - 1)];
                used -= entry >> 8;
                if (entry == 0 || used < 0) throw new InvalidDataException("无效的 JPEG 差值。");
                int count = entry & 255;
                if (count == 0) return (ushort)prediction;
                if (used < count) Fill(count);
                used -= count;
                if (used < 0) throw new InvalidDataException("图块被截断。");
                int mask = (1 << count) - 1;
                int delta = (int)(bits >> used) & mask;
                if (delta < (1 << (count - 1))) delta -= mask;
                int value = prediction + delta;
                if ((uint)value > 16383) throw new InvalidDataException("采样超出 14 位范围。");
                return (ushort)value;
            }

            internal void Finish()
            {
                uint mask = (1u << used) - 1;
                if (pos != end || used > 7 || (bits & mask) != mask)
                    throw new InvalidDataException("图块尾部数据无法无损重建。");
            }
        }

        private sealed class Writer
        {
            internal readonly MemoryStream Stream = new MemoryStream(400000);
            private uint bits;
            private int used;
            private readonly Sof3 codec;

            internal Writer(Sof3 codec)
            {
                this.codec = codec;
                Stream.Write(codec.header, 0, codec.header.Length);
            }

            private void WriteBits(int value, int count)
            {
                bits = (bits << count) | (uint)value;
                used += count;
                while (used >= 8)
                {
                    used -= 8;
                    byte next = (byte)(bits >> used);
                    Stream.WriteByte(next);
                    if (next == 255) Stream.WriteByte(0);
                }
            }

            internal void Sample(int delta)
            {
                int n = Categories[Math.Abs(delta)];
                int width = codec.widths[n];
                if (width == 0) throw new InvalidDataException("码表无法表示此差值。");
                WriteBits(codec.codes[n], width);
                if (n != 0) WriteBits(delta < 0 ? delta + (1 << n) - 1 : delta, n);
            }

            internal byte[] Finish()
            {
                if (used > 0) WriteBits((1 << (8 - used)) - 1, 8 - used);
                Stream.WriteByte(255);
                Stream.WriteByte(217);
                while ((Stream.Length & 15) != 0) Stream.WriteByte(255);
                return Stream.ToArray();
            }
        }

        internal void Decode(byte[] source, int start, int size, ushort[] plane, int tile)
        {
            Reader r = new Reader(this, source, start, size);
            int origin = (tile / 17 * Pitch + tile % 17) * 512;
            for (int y = 0; y < 512; y += 2)
            {
                int i = origin + y * Pitch;
                int a = 8192, b = 8192, c = 8192, d = 8192;
                if (y > 0)
                {
                    a = plane[i - 2 * Pitch]; b = plane[i - 2 * Pitch + 1];
                    c = plane[i - Pitch]; d = plane[i - Pitch + 1];
                }
                for (int x = 0; x < 512; x += 2, i += 2)
                {
                    a = plane[i] = r.Sample(a);
                    b = plane[i + 1] = r.Sample(b);
                    c = plane[i + Pitch] = r.Sample(c);
                    d = plane[i + Pitch + 1] = r.Sample(d);
                }
            }
            r.Finish();
        }

        internal byte[] Encode(ushort[] plane, int tile)
        {
            Writer w = new Writer(this);
            int origin = (tile / 17 * Pitch + tile % 17) * 512;
            for (int y = 0; y < 512; y += 2)
            {
                int i = origin + y * Pitch;
                int a = 8192, b = 8192, c = 8192, d = 8192;
                if (y > 0)
                {
                    a = plane[i - 2 * Pitch]; b = plane[i - 2 * Pitch + 1];
                    c = plane[i - Pitch]; d = plane[i - Pitch + 1];
                }
                for (int x = 0; x < 512; x += 2, i += 2)
                {
                    w.Sample(plane[i] - a); a = plane[i];
                    w.Sample(plane[i + 1] - b); b = plane[i + 1];
                    w.Sample(plane[i + Pitch] - c); c = plane[i + Pitch];
                    w.Sample(plane[i + Pitch + 1] - d); d = plane[i + Pitch + 1];
                }
            }
            return w.Finish();
        }
    }
}
