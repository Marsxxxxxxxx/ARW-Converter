using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace ArwConverter
{
    // Self-contained tests use generated samples. No camera files are included.
    internal static class Tests
    {
        private static void Require(bool ok, string label)
        {
            if (!ok) throw new Exception("FAIL " + label);
            Console.WriteLine("PASS " + label);
        }

        private static void Reject(Action op, string label)
        {
            try { op(); }
            catch (IOException) { Require(true, label); return; }
            catch (InvalidDataException) { Require(true, label); return; }
            catch (NotSupportedException) { Require(true, label); return; }
            catch (ArgumentException) { Require(true, label); return; }
            throw new Exception("FAIL accepted " + label);
        }

        private static void TestTiles()
        {
            ushort[] input = new ushort[512 * Sof3.Pitch];
            ushort[] output = new ushort[input.Length];
            var random = new Random(91);
            for (int test = 0; test < 3; test++)
            {
                for (int y = 0; y < 512; y++)
                    for (int x = 0; x < 512; x++)
                        input[y * Sof3.Pitch + x] = (ushort)(test == 0 ? 0 : test == 1 ?
                            ((x / 2 + y / 2) % 2 * 16383) : random.Next(16384));
                byte[] encoded = Sof3.Default.Encode(input, 0);
                Sof3.Read(encoded, 0, encoded.Length).Decode(encoded, 0, encoded.Length, output, 0);
                Require(input.SequenceEqual(output), "SOF3 Bayer pattern " + test);
                Reject(() => Sof3.Default.Decode(encoded, 0, encoded.Length - 16, output, 0), "truncated entropy stream");
                encoded[0] = 0;
                Reject(() => Sof3.Read(encoded, 0, encoded.Length), "invalid SOI");
            }
        }

        // Deliberately use offsets unrelated to the public examples.
        private static void Table(byte[] b, int pos, params int[] values)
        {
            Bytes.Put16(b, pos, values.Length / 4);
            for (int i = 0; i < values.Length; i += 4)
            {
                int t = pos + 2 + i * 3;
                Bytes.Put16(b, t, values[i]);
                Bytes.Put16(b, t + 2, values[i + 1]);
                Bytes.Put(b, t + 4, values[i + 2]);
                Bytes.Put(b, t + 8, values[i + 3]);
            }
        }

        private static byte[] Fixture()
        {
            const int start = 32768, bytes = 8672 * 5784 * 2;
            byte[] data = new byte[start + bytes];
            Bytes.Put(data, 0, 0x002a4949);
            Bytes.Put(data, 4, 8);
            Table(data, 8, 272,2,7,240, 330,4,1,3072, 34665,4,1,300);
            System.Text.Encoding.ASCII.GetBytes("ILCE-1\0").CopyTo(data, 240);
            Table(data, 300, 37500,7,128,672, 0x9102,5,1,614);
            Table(data, 672, 0x2029,3,1,1);
            Bytes.Put(data, 614, 7);
            Bytes.Put(data, 618, 1);
            Bytes.Put(data, 7400, 8640);
            Bytes.Put(data, 7404, 5760);
            Table(data, 3072, 256,3,1,8672, 257,3,1,5784, 258,3,1,14, 259,3,1,1,
                  262,3,1,32803, 277,3,1,1, 273,4,1,start, 278,3,1,5784, 279,4,1,bytes,
                  0x7000,3,1,0, 0xc620,4,2,7400, 0x7ffe,4,1,424242);
            for (int i = start; i < data.Length; i += 2)
                Bytes.Put16(data, i, ((i >> 3) ^ (i >> 13)) & 16383);
            return data;
        }

        private static void BatchTest()
        {
            string scratch = Path.Combine(Path.GetTempPath(), "arwc-" + Guid.NewGuid().ToString("N"));
            string src = Path.Combine(scratch, "src"), dst = Path.Combine(scratch, "out");
            string sub = Path.Combine(src, "nested"), file = Path.Combine(sub, "synthetic.ARW");
            Directory.CreateDirectory(sub);
            try
            {
                byte[] sample = Fixture();
                var hash = Bytes.Hash(sample);
                File.WriteAllBytes(file, sample);
                File.WriteAllText(Path.Combine(sub, "ignored.XMP"), "untouched");
                sample[240] = 0;
                Reject(() => new Arw(sample), "wrong camera");
                sample[240] = (byte)'I';
                Bytes.Put(sample, 7400, 5616);
                Reject(() => new Arw(sample), "reduced-size RAW");
                Bytes.Put(sample, 7400, 8640);
                string[] sources = { src };
                Require(Batch.Scan(sources, false).Count == 0, "optional recursion");
                var jobs = Batch.Scan(sources, true);
                Require(jobs.Count == 1, "non-RAW ignored");
                Reject(() => Batch.Assign(jobs, sources, src), "same folder");
                Reject(() => Batch.Assign(jobs, sources, sub), "overlapping folder");
                Batch.Assign(jobs, sources, dst);
                string target = jobs[0].Target;
                Require(!File.Exists(target) && Path.GetFileName(Path.GetDirectoryName(target)) == "nested",
                        "relative path retained");
                var skipped = Batch.Run(jobs, dst, Mode.Expand, CancellationToken.None, (i,s) => {}, r => {});
                Require(skipped.Skipped == 1 && !File.Exists(target), "direction filter");
                using (var cts = new CancellationTokenSource())
                {
                    var stopped = Batch.Run(jobs, dst, Mode.Auto, cts.Token, (i,s) => {
                        if (s == "写入临时副本") cts.Cancel();
                    }, r => {});
                    Require(stopped.Cancelled && !File.Exists(target) &&
                            !Directory.EnumerateFiles(dst, "*.part", SearchOption.AllDirectories).Any(), "cancel cleanup");
                }
                Report report = null;
                var converted = Batch.Run(jobs, dst, Mode.Compress, CancellationToken.None, (i,s) => {}, r => report = r);
                Require(converted.Passed == 1 && report.InputHash == Bytes.Hex(hash) &&
                    report.InputHash == report.ReturnHash && report.OutputHash == Bytes.Hex(Bytes.Hash(File.ReadAllBytes(target))),
                    "file round trip and three SHA-256 fields");
                var again = Batch.Run(jobs, dst, Mode.Auto, CancellationToken.None, (i,s) => {}, r => {});
                Require(again.Skipped == 1 && Bytes.Hash(File.ReadAllBytes(file)).SequenceEqual(hash), "no overwrite");
                var back = Batch.Scan(new[] { dst }, true);
                string restored = Path.Combine(scratch, "restored");
                Batch.Assign(back, new[] { dst }, restored);
                var reverse = Batch.Run(back, restored, Mode.Expand, CancellationToken.None, (i,s) => {}, r => {});
                Require(reverse.Passed == 1 && File.ReadAllBytes(back[0].Target).SequenceEqual(sample), "byte-for-byte restore");
                byte[] damaged = File.ReadAllBytes(target);
                damaged[10000] ^= 1;
                File.WriteAllBytes(target, damaged);
                string rejected = Path.Combine(scratch, "rejected");
                Batch.Assign(back, new[] { dst }, rejected);
                var failed = Batch.Run(back, rejected, Mode.Auto, CancellationToken.None, (i,s) => {}, r => {});
                Require(failed.Failed == 1 && !File.Exists(back[0].Target), "reject modified copy");
                MixedBatchTest(scratch, file, sample);
                ReplaceTest(src, scratch, file, hash);
            }
            finally
            {
                Directory.Delete(scratch, true);
            }
        }

        private static void MixedBatchTest(string scratch, string file, byte[] sample)
        {
            string root = Path.Combine(scratch, "mixed"), output = Path.Combine(scratch, "mixed-out");
            Directory.CreateDirectory(root);
            // Keep the TIFF header but truncate the strip to reproduce an unsupported RAW layout.
            string bad = Path.Combine(root, "b.ARW"), good = Path.Combine(root, "z.ARW");
            byte[] truncated = sample.Take(32769).ToArray();
            File.WriteAllBytes(bad, truncated);
            File.Copy(file, good);
            string[] inputs = { root };
            var jobs = Batch.Scan(inputs, true);
            Batch.Assign(jobs, inputs, output);
            var copy = Batch.Run(jobs, output, Mode.Compress, CancellationToken.None, (i,s) => {}, r => {});
            Require(copy.Failed == 1 && copy.Passed == 1 && !File.Exists(jobs[0].Target) &&
                    File.Exists(jobs[1].Target), "copy batch continues after unsupported RAW layout");

            string orphan = Path.Combine(root, "c.ARW.arwc.bak");
            string pending = Path.Combine(root, "d.ARW");
            File.WriteAllText(orphan, "keep backup");
            File.WriteAllText(pending, "keep original");
            File.WriteAllText(pending + Replacement.NoteSuffix, "keep note");
            jobs = Batch.Scan(inputs, true);
            Batch.AssignInPlace(jobs, Mode.Compress);
            var mixed = Batch.Run(jobs, output, Mode.Compress, CancellationToken.None, (i,s) => {}, r => {}, true);
            string[] lines = File.ReadAllLines(mixed.Log);
            Require(mixed.Failed == 3 && mixed.Passed == 1 && !mixed.Cancelled && lines.Length == 5 &&
                    lines[1].Contains("不支持此 RAW 数据区布局") && lines[2].Contains(orphan) &&
                    lines[3].Contains(pending + Replacement.NoteSuffix) && lines[4].Contains("通过"),
                    "consecutive failures logged in order, then a verified in-place conversion");
            Require(File.ReadAllBytes(bad).SequenceEqual(truncated) && File.ReadAllText(orphan) == "keep backup" &&
                    !File.Exists(Path.Combine(root, "c.ARW")) && File.ReadAllText(pending) == "keep original" &&
                    File.ReadAllText(pending + Replacement.NoteSuffix) == "keep note",
                    "invalid file and unresolved recovery data untouched");
            var repeat = Batch.Run(jobs, output, Mode.Compress, CancellationToken.None, (i,s) => {}, r => {}, true);
            Require(repeat.Failed == 3 && repeat.Skipped == 1 && repeat.Passed == 0,
                    "retry counts failures separately from completed files");
            var back = Batch.Run(jobs, output, Mode.Expand, CancellationToken.None, (i,s) => {}, r => {}, true);
            Require(back.Failed == 3 && back.Passed == 1 && File.ReadAllBytes(good).SequenceEqual(sample),
                    "expand continues and restores the later file byte for byte");
        }

        private static void ReplaceTest(string src, string scratch, string file, byte[] original)
        {
            var jobs = Batch.Scan(new[] { src }, true);
            string logs = Path.Combine(scratch, "logs");
            string parent = Path.GetDirectoryName(file);
            string sibling = Path.Combine(parent, "ignored.XMP");
            var time = File.GetLastWriteTimeUtc(file);
            Func<bool> clean = () => !Directory.EnumerateFiles(parent, "*.arwc.*").Any();
            Func<bool> intact = () => Bytes.Hash(File.ReadAllBytes(file)).SequenceEqual(original);
            Reject(() => Batch.AssignInPlace(jobs, Mode.Auto), "no auto-flip in place");
            Reject(() => Batch.AssignInPlace(jobs.Concat(jobs).ToList(), Mode.Compress), "duplicate input");
            File.WriteAllText(file + Replacement.BackupSuffix, "do not overwrite");
            Batch.AssignInPlace(jobs, Mode.Compress);
            var held = Batch.Run(jobs, logs, Mode.Compress, CancellationToken.None, (i,s) => {}, r => {}, true);
            Require(held.Failed == 1 && intact() && File.ReadAllText(file + Replacement.BackupSuffix) == "do not overwrite",
                    "existing recovery file blocks only the affected photo");
            File.Delete(file + Replacement.BackupSuffix);
            Batch.AssignInPlace(jobs, Mode.Compress);
            using (var cts = new CancellationTokenSource())
            {
                var stopped = Batch.Run(jobs, logs, Mode.Compress, cts.Token, (i,s) =>
                {
                    if (s == "准备替换") cts.Cancel();
                }, r => {}, true);
                Require(stopped.Cancelled && clean() && intact(), "cancel just before swap");
            }
            string second = Path.Combine(parent, "z.ARW");
            File.Copy(file, second);
            jobs = Batch.Scan(new[] { src }, true);
            Batch.AssignInPlace(jobs, Mode.Compress);
            int count = 0;
            bool injected = false;
            Report failure = null;
            var bad = Batch.Run(jobs, logs, Mode.Compress, CancellationToken.None, (i, s) =>
            {
                if (i == 0 && s == "替换后回读")
                {
                    using (var tamper = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        tamper.Position = 8192;
                        int value = tamper.ReadByte();
                        tamper.Position--;
                        tamper.WriteByte((byte)(value ^ 1));
                        tamper.Flush(true);
                        injected = true;
                    }
                }
            }, r => { count++; if (r.Index == 0) failure = r; }, true);
            if (failure != null) Console.WriteLine("Injected failure: " + failure.Detail);
            Require(injected && count == 2 && bad.Failed == 1 && bad.Passed == 1 && intact() && clean(),
                    "post-swap corruption rolls back one file and continues the batch");
            var undo = Batch.Run(jobs, logs, Mode.Expand, CancellationToken.None, (i,s) => {}, r => {}, true);
            Require(undo.Skipped == 1 && undo.Passed == 1 && Bytes.Hash(File.ReadAllBytes(second)).SequenceEqual(original),
                    "later file was converted and is reversible");

            bool single = true;
            var ok = Batch.Run(jobs, logs, Mode.Compress, CancellationToken.None, (i,s) =>
            {
                if (s == "读取原文件" && !clean()) single = false;
            }, r => {}, true);
            Require(single && ok.Passed == 2 && clean() && !intact(), "in-place batch releases space after each image");
            Require(File.GetLastWriteTimeUtc(file) == time && File.ReadAllText(sibling) == "untouched",
                    "timestamp and sidecar preserved");
            var repeated = Batch.Run(jobs, logs, Mode.Compress, CancellationToken.None, (i, s) => {}, r => {}, true);
            Require(repeated.Skipped == 2 && clean(), "repeat compress skips completed photos");
            var restored = Batch.Run(jobs, logs, Mode.Expand, CancellationToken.None, (i,s) => {}, r => {}, true);
            Require(restored.Passed == 2 && intact() && clean() && Bytes.Hash(File.ReadAllBytes(second)).SequenceEqual(original),
                    "in-place expansion restores both original files");
        }

        public static int Main()
        {
            try
            {
                TestTiles();
                BatchTest();
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
