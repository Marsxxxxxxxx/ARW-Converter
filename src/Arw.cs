using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ArwConverter
{
    internal enum Mode { Auto, Compress, Expand }

    internal static class Bytes
    {
        internal static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
        internal static int Read(byte[] b, int p) { return BitConverter.ToInt32(b, p); }
        internal static int Short(byte[] b, int p) { return BitConverter.ToUInt16(b, p); }
        internal static void Put(byte[] b, int p, int n)
        {
            b[p] = (byte)n; b[p + 1] = (byte)(n >> 8);
            b[p + 2] = (byte)(n >> 16); b[p + 3] = (byte)(n >> 24);
        }
        internal static void Put16(byte[] b, int p, int n)
        {
            b[p] = (byte)n; b[p + 1] = (byte)(n >> 8);
        }
        internal static byte[] Hash(byte[] data)
        {
            using (var sha = new SHA256Cng()) return sha.ComputeHash(data);
        }
        internal static string Hex(byte[] hash) { return BitConverter.ToString(hash).Replace("-", ""); }
    }

    // Classic little-endian TIFF. Values point to the four-byte IFD value slot.
    internal class DirectoryTable
    {
        internal readonly int Start, Count;
        private readonly Dictionary<int, int> fields = new Dictionary<int, int>();
        private readonly byte[] data;

        internal DirectoryTable(byte[] bytes, int offset)
        {
            data = bytes;
            Start = offset;
            Bytes.Check(offset >= 8 && offset <= data.Length - 6, "目录偏移无效。");
            Count = Bytes.Short(data, offset);
            Bytes.Check(Count > 0 && Count <= 1024 && offset <= data.Length - 6 - 12 * Count, "目录长度无效。");
            for (int i = 0; i < Count; i++)
            {
                int p = offset + 2 + 12 * i, key = Bytes.Short(data, p);
                Bytes.Check(!fields.ContainsKey(key), "目录含重复标签。");
                fields.Add(key, p + 8);
            }
        }

        internal bool Has(int tag) { return fields.ContainsKey(tag); }

        internal int Slot(int tag, int type, int count)
        {
            int p;
            if (!fields.TryGetValue(tag, out p) || Bytes.Short(data, p - 6) != type ||
                (count != -1 && Bytes.Read(data, p - 4) != count))
                throw new NotSupportedException("不支持的 TIFF 标签布局 0x" + tag.ToString("X4"));
            return p;
        }

        internal int Long(int tag) { return Bytes.Read(data, Slot(tag, 4, 1)); }
        internal int Short(int tag) { return Bytes.Short(data, Slot(tag, 3, 1)); }
        internal int Pointer(int tag, int type, int count, int size)
        {
            int p = Bytes.Read(data, Slot(tag, type, count));
            Bytes.Check(p >= 8 && p <= data.Length - size, "标签指向文件范围外。");
            return p;
        }
    }

    internal sealed class Arw
    {
        internal const int MaxBytes = 224 * 1024 * 1024;
        private const int Width = 8672, Height = 5784, StripSize = Width * Height * 2;
        private const int Page = 24576, Record = 1536, Prefixes = 4096, Stride = 80;
        private const int TilePositions = 2048, TileSizes = TilePositions + Sof3.Count * 4;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ARWCV001");
        private static readonly int[] ExtraTags = { 0x7038, 322, 323, 324, 325 };

        private readonly byte[] data;
        private readonly DirectoryTable root, sub;
        private readonly int rawStart, modeSlot, bitsSlot;
        private readonly int[] offsets = new int[Sof3.Count], sizes = new int[Sof3.Count];
        private readonly int[] order = Enumerable.Range(0, Sof3.Count).ToArray();
        internal readonly bool Compressed, Restoring;

        internal Arw(byte[] file)
        {
            data = file;
            Bytes.Check(BitConverter.IsLittleEndian && data.Length >= 1024 && data.Length <= MaxBytes &&
                        Bytes.Read(data, 0) == 0x002a4949, "无效的 ARW 文件头或长度。");
            root = new DirectoryTable(data, Bytes.Read(data, 4));
            int model = root.Pointer(272, 2, -1, 7);
            if (Bytes.Read(data, root.Slot(272, 2, -1) - 4) != 7 ||
                !Sof3.Match(data, model, Encoding.ASCII.GetBytes("ILCE-1\0")))
                throw new NotSupportedException("仅支持 Sony ILCE-1 初代。");
            sub = new DirectoryTable(data, root.Long(330));
            int compression = sub.Short(259);
            Compressed = compression == 7;
            if ((!Compressed && compression != 1) || sub.Short(258) != 14 ||
                sub.Short(262) != 32803 || sub.Short(277) != 1 ||
                sub.Short(256) != (Compressed ? Sof3.Pitch : Width) ||
                sub.Short(257) != (Compressed ? Sof3.Rows : Height) ||
                sub.Short(0x7000) != (Compressed ? 4 : 0))
                throw new NotSupportedException("仅支持全画幅 14 位未压缩和无损压缩 L。");
            int crop = sub.Pointer(0xc620, 4, 2, 8);
            if (Bytes.Read(data, crop) != 8640 || Bytes.Read(data, crop + 4) != 5760)
                throw new NotSupportedException("不支持此 RAW 裁切尺寸。");
            rawStart = sub.Long(273);
            Bytes.Check(rawStart > 4096 && rawStart < data.Length &&
                sub.Long(279) == data.Length - rawStart && sub.Short(278) == sub.Short(257) &&
                sub.Count <= 110 && sub.Start + 6 + 12 * sub.Count <= rawStart &&
                Bytes.Read(data, sub.Start + 2 + 12 * sub.Count) == 0, "不支持此 RAW 数据区布局。");
            var exif = new DirectoryTable(data, root.Long(34665));
            var maker = new DirectoryTable(data, exif.Pointer(37500, 7, -1, 6));
            modeSlot = maker.Slot(0x2029, 3, 1);
            bitsSlot = exif.Pointer(0x9102, 5, 1, 8);
            Restoring = rawStart - sub.Start == Page;
            int end = Restoring ? sub.Start : rawStart;
            Bytes.Check(modeSlot + 2 <= end && bitsSlot + 8 <= end && root.Slot(330, 4, 1) + 4 <= end,
                        "元数据超出文件头。");
            if (Restoring)
                Bytes.Check(Sof3.Match(data, sub.Start + Record, Magic), "还原记录丢失或版本不兼容。");
            if (Compressed) ReadTiles();
            else Bytes.Check(data.Length - rawStart == StripSize && !ExtraTags.Any(sub.Has),
                             "未压缩 RAW 数据区异常。");
        }

        private void ReadTiles()
        {
            int dims = sub.Pointer(0x7038, 4, 2, 8);
            Bytes.Check(sub.Short(322) == 512 && sub.Short(323) == 512 &&
                Bytes.Read(data, dims) == 8664 && Bytes.Read(data, dims + 4) == Height, "图块布局不受支持。");
            int a = sub.Pointer(324, 4, Sof3.Count, Sof3.Count * 4);
            int b = sub.Pointer(325, 4, Sof3.Count, Sof3.Count * 4);
            Bytes.Check(Math.Max(a, b) + Sof3.Count * 4 <= rawStart, "图块表偏移异常。");
            for (int i = 0; i < Sof3.Count; i++)
            {
                offsets[i] = Bytes.Read(data, a + 4 * i);
                sizes[i] = Bytes.Read(data, b + 4 * i);
                Bytes.Check(sizes[i] >= 80 && sizes[i] <= 2100000 && sizes[i] % 16 == 0 &&
                    offsets[i] >= rawStart && offsets[i] <= data.Length - sizes[i], "图块越界或截断。");
            }
            Array.Sort(order, (i, j) => offsets[i].CompareTo(offsets[j]));
            int next = rawStart;
            foreach (int i in order)
            {
                Bytes.Check(offsets[i] == next, "图块重叠或含未知间隙。");
                next += sizes[i];
            }
            Bytes.Check(next == data.Length, "发现多余的 RAW 数据。");
        }

        // Preserve the original IFD and all unknown fields. A new SubIFD lives in
        // a separate page before the pixel stream. Every pointer is file-relative.
        private byte[] MakeHeader(byte[] sourceHash)
        {
            int page = rawStart, record = page + Record;
            byte[] header = new byte[rawStart + Page];
            Buffer.BlockCopy(data, 0, header, 0, rawStart);
            Magic.CopyTo(header, record);
            Bytes.Put(header, record + 8, sub.Start);
            Buffer.BlockCopy(data, modeSlot, header, record + 12, 2);
            Buffer.BlockCopy(data, bitsSlot, header, record + 14, 8);
            sourceHash.CopyTo(header, record + 22);
            Bytes.Put(header, root.Slot(330, 4, 1), page);
            Bytes.Put16(header, modeSlot, Compressed ? 1 : 2);
            Bytes.Put(header, bitsSlot, Compressed ? 7 : 3);
            Bytes.Put(header, bitsSlot + 4, 1);

            int p = page + 2;
            for (int i = 0; i < sub.Count; i++)
            {
                int src = sub.Start + 2 + i * 12;
                if (ExtraTags.Contains(Bytes.Short(data, src))) continue;
                Buffer.BlockCopy(data, src, header, p, 12);
                p += 12;
            }
            if (!Compressed)
            {
                int[] values = {page + 1900, 512, 512, page + TilePositions, page + TileSizes};
                int[] counts = {2, 1, 1, Sof3.Count, Sof3.Count};
                for (int i = 0; i < ExtraTags.Length; i++, p += 12)
                {
                    Bytes.Put16(header, p, ExtraTags[i]);
                    Bytes.Put16(header, p + 2, counts[i] == 1 ? 3 : 4);
                    Bytes.Put(header, p + 4, counts[i]);
                    Bytes.Put(header, p + 8, values[i]);
                }
                Bytes.Put(header, page + 1900, 8664);
                Bytes.Put(header, page + 1904, Height);
            }
            Bytes.Put16(header, page, (p - page - 2) / 12);
            var to = new DirectoryTable(header, page);
            Bytes.Put16(header, to.Slot(256, 3, 1), Compressed ? Width : Sof3.Pitch);
            Bytes.Put16(header, to.Slot(257, 3, 1), Compressed ? Height : Sof3.Rows);
            Bytes.Put16(header, to.Slot(278, 3, 1), Compressed ? Height : Sof3.Rows);
            Bytes.Put16(header, to.Slot(259, 3, 1), Compressed ? 1 : 7);
            Bytes.Put16(header, to.Slot(0x7000, 3, 1), Compressed ? 0 : 4);
            Bytes.Put(header, to.Slot(273, 4, 1), header.Length);
            Bytes.Put(header, to.Slot(279, 4, 1), Compressed ? StripSize : 0);
            return header;
        }

        private byte[] OriginalHeader()
        {
            int record = sub.Start + Record;
            byte[] header = new byte[sub.Start];
            Buffer.BlockCopy(data, 0, header, 0, header.Length);
            Bytes.Put(header, root.Slot(330, 4, 1), Bytes.Read(data, record + 8));
            Buffer.BlockCopy(data, record + 12, header, modeSlot, 2);
            Buffer.BlockCopy(data, record + 14, header, bitsSlot, 8);
            return header;
        }

        private byte[] Expand(byte[] header, ParallelOptions options)
        {
            ushort[] plane = new ushort[Sof3.Pitch * Sof3.Rows];
            Parallel.For(0, Sof3.Count, options, i =>
            {
                var codec = Sof3.Read(data, offsets[i], sizes[i]);
                if (!Restoring) codec.SavePrefix(header, rawStart + Prefixes + i * Stride);
                codec.Decode(data, offsets[i], sizes[i], plane, i);
            });
            if (!Restoring)
                for (int i = 0; i < order.Length; i++) header[rawStart + Prefixes + i * Stride + 79] = (byte)order[i];
            byte[] result = new byte[header.Length + StripSize];
            header.CopyTo(result, 0);
            for (int y = 0; y < Sof3.Rows; y++)
            {
                int keep = y < Height ? Width : 0;
                for (int x = keep; x < Sof3.Pitch; x++)
                    if (plane[y * Sof3.Pitch + x] != 0)
                        throw new InvalidDataException("图块补齐区域非零，无法安全移除。");
                if (keep != 0)
                    Buffer.BlockCopy(plane, y * Sof3.Pitch * 2, result, header.Length + y * Width * 2, Width * 2);
            }
            return result;
        }

        private byte[] Compress(byte[] header, ParallelOptions options)
        {
            ushort[] plane = new ushort[Sof3.Pitch * Sof3.Rows];
            for (int y = 0; y < Height; y++)
            {
                Buffer.BlockCopy(data, rawStart + y * Width * 2, plane, y * Sof3.Pitch * 2, Width * 2);
                for (int x = 0; x < Width; x++)
                    if (plane[y * Sof3.Pitch + x] > 16383) throw new InvalidDataException("超出 14 位采样范围。");
            }
            var tiles = new byte[Sof3.Count][];
            var sequence = new int[Sof3.Count];
            Parallel.For(0, Sof3.Count, options, i =>
            {
                int pos = sub.Start + Prefixes + i * Stride;
                var codec = Restoring ? Sof3.Read(data, pos, 76) : Sof3.Default;
                tiles[i] = codec.Encode(plane, i);
                sequence[i] = Restoring ? data[pos + 79] : i / 12 + i % 12 * 17;
            });
            Bytes.Check(sequence.All(i => i < Sof3.Count) && sequence.Distinct().Count() == Sof3.Count,
                        "还原记录中的图块顺序损坏。");
            int total = tiles.Sum(t => t.Length);
            Bytes.Check(total <= MaxBytes - header.Length, "生成的文件过大。");
            byte[] result = new byte[header.Length + total];
            int dest = header.Length;
            foreach (int i in sequence)
            {
                if (!Restoring)
                {
                    Bytes.Put(header, rawStart + TilePositions + i * 4, dest);
                    Bytes.Put(header, rawStart + TileSizes + i * 4, tiles[i].Length);
                }
                tiles[i].CopyTo(result, dest);
                dest += tiles[i].Length;
            }
            if (!Restoring)
                Bytes.Put(header, new DirectoryTable(header, rawStart).Slot(279, 4, 1), total);
            header.CopyTo(result, 0);
            return result;
        }

        internal byte[] Convert(byte[] sourceHash, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(6, Environment.ProcessorCount),
                                                CancellationToken = token };
            byte[] header = Restoring ? OriginalHeader() : MakeHeader(sourceHash);
            byte[] result = Compressed ? Expand(header, options) : Compress(header, options);
            if (Restoring)
                Bytes.Check(Sof3.Match(data, sub.Start + Record + 22, Bytes.Hash(result)),
                            "与内置原文件 SHA-256 不符。副本可能已被编辑或损坏。");
            return result;
        }
    }
}
