using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ArwConverter
{
    internal sealed class Job
    {
        public string Source, Relative, Target;
        public readonly string ScanError;
        public Job(string path, string relative, string scanError = null)
        {
            Source = path;
            Relative = relative;
            ScanError = scanError;
        }
    }

    internal sealed class Report
    {
        public int Index;
        public long Original, Written;
        public string Action = "", Status = "失败", Detail = "", InputHash = "", OutputHash = "", ReturnHash = "";
        public bool Verified { get { return Status == "通过"; } }
    }

    internal sealed class Summary
    {
        public int Passed, Failed, Skipped;
        public long Delta;
        public string Log;
        public bool Cancelled;
        public override string ToString()
        {
            return string.Format("{0}通过 {1}   跳过 {2}   失败 {3}   {4} {5:N1} MiB",
                Cancelled ? "已取消   " : "", Passed, Skipped, Failed, Delta < 0 ? "增加" : "节省",
                Math.Abs(Delta) / 1048576.0);
        }
    }

    internal static class Batch
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static string Below(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }

        private static void NoLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("请直接选择本地文件或目录，不能经由链接访问 " + path);
        }

        internal static void CheckParents(string path)
        {
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (dir.Exists) NoLink(dir.FullName);
        }

        private static void Walk(List<Job> jobs, string root, string current, bool deep, string prefix)
        {
            NoLink(current);
            foreach (string f in Directory.EnumerateFiles(current))
            {
                // If the machine lost power between the two renames the ARW
                // may be absent. Do not silently hide the original in a .bak.
                if (f.EndsWith(".arw" + Replacement.BackupSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    string expected = f.Substring(0, f.Length - Replacement.BackupSuffix.Length);
                    if (!File.Exists(expected))
                        jobs.Add(new Job(expected, prefix + expected.Substring(root.Length),
                            "原路径缺少 ARW，请保留并核对回退文件 " + f));
                    continue;
                }
                if (!Paths.Equals(Path.GetExtension(f), ".arw")) continue;
                jobs.Add(new Job(f, prefix + f.Substring(root.Length)));
            }
            if (!deep) return;
            foreach (string child in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                Walk(jobs, root, child, true, prefix);
            }
        }

        internal static List<Job> Scan(IEnumerable<string> inputs, bool recursive)
        {
            var jobs = new List<Job>();
            var paths = inputs.Select(p => Path.GetFullPath(p)).Distinct(Paths).ToArray();
            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                {
                    string root = Below(p);
                    CheckParents(root);
                    string prefix = paths.Length == 1 ? "" : new DirectoryInfo(p).Name + Path.DirectorySeparatorChar;
                    Walk(jobs, root, root, recursive, prefix);
                }
                else
                {
                    if (!Paths.Equals(Path.GetExtension(p), ".arw"))
                        throw new IOException("请选择 ARW 文件或文件夹 " + p);
                    jobs.Add(new Job(p, Path.GetFileName(p)));
                }
            }
            return jobs.OrderBy(j => j.Relative, Paths).ToList();
        }

        internal static void Assign(List<Job> jobs, IEnumerable<string> inputs, string output)
        {
            if (jobs.Count == 0) throw new IOException("没有找到 ARW 文件。");
            if (string.IsNullOrWhiteSpace(output)) throw new IOException("请选择独立的输出目录。");
            string dest = Below(output);
            CheckParents(dest);
            foreach (string input in inputs)
            {
                if (Directory.Exists(input))
                {
                    string root = Below(input);
                    if (dest.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                        root.StartsWith(dest, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("输入和输出目录请分开放置，不能相同或互相包含。");
                }
                else if (Paths.Equals(Below(Path.GetDirectoryName(Path.GetFullPath(input))), dest))
                    throw new IOException("请将副本保存在另一个目录。");
            }
            var targets = new HashSet<string>(Paths);
            foreach (var j in jobs)
            {
                j.Target = Path.GetFullPath(Path.Combine(dest, j.Relative));
                if (!j.Target.StartsWith(dest, StringComparison.OrdinalIgnoreCase) ||
                    Paths.Equals(j.Target, j.Source) || !targets.Add(j.Target))
                    throw new IOException("输出路径冲突，请分批转换 " + j.Relative);
            }
        }

        internal static void AssignInPlace(List<Job> jobs, Mode mode)
        {
            if (mode == Mode.Auto) throw new ArgumentException("原地替换需指定压缩或解压方向。");
            if (jobs.Count == 0) throw new IOException("没有找到 ARW 文件。");
            var sources = new HashSet<string>(Paths);
            foreach (var j in jobs)
            {
                if (!sources.Add(j.Source)) throw new IOException("输入重复，请移除嵌套的目录或文件。");
                if (!Paths.Equals(Path.GetExtension(j.Source), ".arw") || j.Source.IndexOf(':', 2) >= 0)
                    throw new IOException("文件名不支持原地替换。");
                j.Target = j.Source;
            }
        }

        internal static byte[] ReadAll(FileStream stream)
        {
            if (stream.Length < 1024 || stream.Length > Arw.MaxBytes)
                throw new InvalidDataException("文件大小超出 ILCE-1 支持范围。");
            byte[] bytes = new byte[(int)stream.Length];
            stream.Position = 0;
            for (int pos = 0; pos < bytes.Length; )
            {
                int n = stream.Read(bytes, pos, bytes.Length - pos);
                if (n == 0) throw new EndOfStreamException("文件读取不完整。");
                pos += n;
            }
            return bytes;
        }

        // The reverse pass consumes bytes read from the flushed output on disk.
        private static void ConvertOne(Job job, Mode mode, Report r, CancellationToken token,
                                       Action<string> step, bool inPlace)
        {
            step("读取原文件");
            if (job.ScanError != null) throw new IOException(job.ScanError);
            string folder = Path.GetDirectoryName(job.Target);
            CheckParents(folder);
            // A pending recovery belongs to this source only. Check even on a
            // same-direction retry, before classifying the file as a skip.
            if (inPlace) Replacement.CheckClear(job.Source);
            if (!inPlace && (File.Exists(job.Target) || Directory.Exists(job.Target)))
            {
                r.Status = "跳过"; r.Detail = "目标已存在，未覆盖"; return;
            }
            CheckParents(Path.GetDirectoryName(job.Source));
            NoLink(job.Source);
            using (var input = new FileStream(job.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
            {
                byte[] original = ReadAll(input);
                r.Original = original.Length;
                var arw = new Arw(original);
                if ((mode == Mode.Compress && arw.Compressed) || (mode == Mode.Expand && !arw.Compressed))
                {
                    r.Status = "跳过"; r.Detail = "已是目标格式"; return;
                }
                r.Action = arw.Compressed ? "转未压缩" : "转无损 L";
                if (arw.Restoring) r.Action += " · 还原";
                if (inPlace) r.Action += " · 原地";
                byte[] digest = Bytes.Hash(original);
                r.InputHash = Bytes.Hex(digest);
                step(r.Action);
                byte[] converted = arw.Convert(digest, token);
                token.ThrowIfCancellationRequested();
                r.OutputHash = Bytes.Hex(Bytes.Hash(converted));
                Directory.CreateDirectory(folder);
                CheckParents(folder);
                var replacement = inPlace ? new Replacement(job.Source, input, converted.Length) : null;
                string part = inPlace ? replacement.Part : Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".part");
                bool ownsTemp = false;
                try
                {
                    using (var disk = new FileStream(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536))
                    {
                        ownsTemp = true;
                        if (inPlace) replacement.Stage(disk);
                        step("写入临时副本");
                        disk.Write(converted, 0, converted.Length);
                        disk.Flush(true);
                        token.ThrowIfCancellationRequested();
                        step("回读并反向重建");
                        byte[] readback = ReadAll(disk);
                        byte[] check = Bytes.Hash(readback);
                        Bytes.Check(r.OutputHash == Bytes.Hex(check), "磁盘回读 SHA-256 不符。");
                        var reverse = new Arw(readback);
                        Bytes.Check(reverse.Compressed != arw.Compressed && reverse.Restoring != arw.Restoring,
                                    "转换后的文件格式与预期不符。");
                        byte[] restored = reverse.Convert(check, token);
                        step("核对 SHA-256");
                        r.ReturnHash = Bytes.Hex(Bytes.Hash(restored));
                        Bytes.Check(r.ReturnHash == r.InputHash && restored.Length == original.Length,
                                    "往返 SHA-256 不一致，拒绝输出。");
                    }
                    token.ThrowIfCancellationRequested();
                    if (inPlace)
                    {
                        input.Dispose();
                        replacement.Commit(r, token, step);
                    }
                    else File.Move(part, job.Target);
                    ownsTemp = false;
                    r.Written = converted.Length;
                    r.Status = "通过";
                    r.Detail = inPlace ? "已原地替换，往返和最终文件 SHA-256 一致" : "SHA-256 一致";
                }
                finally
                {
                    if (ownsTemp && inPlace) replacement.CleanBeforeCommit();
                    else if (ownsTemp) File.Delete(part);
                }
            }
        }

        private static string Csv(string field)
        {
            if (field.Length > 0 && "=+-@\t\r\n".Contains(field[0])) field = "'" + field;
            return "\"" + field.Replace("\"", "\"\"") + "\"";
        }

        internal static Summary Run(List<Job> jobs, string output, Mode mode, CancellationToken token,
                                    Action<int, string> progress, Action<Report> finished, bool inPlace = false)
        {
            if (inPlace && (mode == Mode.Auto || jobs.Any(j => !Paths.Equals(j.Source, j.Target))))
                throw new ArgumentException("原地替换方向或目标无效。");
            Directory.CreateDirectory(output);
            CheckParents(output);
            var summary = new Summary();
            summary.Log = Path.Combine(Path.GetFullPath(output), (inPlace ? "ARW-in-place-" : "ARW-") +
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 8) + ".csv");
            using (var log = new StreamWriter(new FileStream(summary.Log, FileMode.CreateNew,
                                               FileAccess.Write, FileShare.Read), new UTF8Encoding(true)))
            {
                log.AutoFlush = true;
                log.WriteLine("File,Action,Status,InputBytes,OutputBytes,OriginalSHA256,OutputSHA256,RoundTripSHA256,Detail");
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (token.IsCancellationRequested) { summary.Cancelled = true; break; }
                    var r = new Report { Index = i };
                    try
                    {
                        ConvertOne(jobs[i], mode, r, token, s => progress(r.Index, s), inPlace);
                    }
                    catch (OperationCanceledException)
                    {
                        r.Status = "取消"; r.Detail = "未交付当前文件"; summary.Cancelled = true;
                    }
                    catch (NotSupportedException ex) { r.Status = "跳过"; r.Detail = ex.Message; }
                    catch (Exception ex)
                    {
                        r.Detail = ex.GetBaseException().Message;
                    }
                    if (r.Verified) { summary.Passed++; summary.Delta += r.Original - r.Written; }
                    else if (r.Status == "跳过") summary.Skipped++;
                    else if (!summary.Cancelled) summary.Failed++;
                    log.WriteLine(string.Join(",", new[] { inPlace ? jobs[i].Source : jobs[i].Relative, r.Action, r.Status,
                        r.Original.ToString(), r.Written.ToString(), r.InputHash, r.OutputHash, r.ReturnHash, r.Detail }.Select(Csv)));
                    finished(r);
                    if (summary.Cancelled) break;
                }
            }
            return summary;
        }
    }
}
