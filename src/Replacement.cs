using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ArwConverter
{
    // One transaction per source. No file is ever opened with FileMode.Truncate.
    internal sealed class Replacement
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Info
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);

        private static Info Identity(FileStream stream)
        {
            Info info;
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out info))
                throw new IOException("无法核实文件标识。");
            if (info.Links != 1 || (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
                throw new IOException("拒绝替换只读文件、硬链接或重解析点。");
            return info;
        }

        private static bool Same(Info a, Info b)
        {
            return a.Volume == b.Volume && a.IdHigh == b.IdHigh && a.IdLow == b.IdLow;
        }

        private static string Hash(FileStream file)
        {
            file.Position = 0;
            using (var sha = new SHA256Cng()) return Bytes.Hex(sha.ComputeHash(file));
        }

        private static FileStream Open(string path, bool shareDelete)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, shareDelete ?
                FileShare.Read | FileShare.Delete : FileShare.Read, 65536, FileOptions.SequentialScan);
        }

        internal const string PartSuffix = ".arwc.part", BackupSuffix = ".arwc.bak", NoteSuffix = ".arwc.pending";
        internal static readonly string DefaultLogs = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
        private readonly string path, backup, note;
        internal readonly string Part;
        private readonly Info before;
        private Info candidate;
        private readonly DateTime lastWrite;
        private bool staged, noteCreated, started;

        internal Replacement(string path, FileStream source, int length)
        {
            this.path = path;
            Part = path + PartSuffix;
            backup = path + BackupSuffix;
            note = path + NoteSuffix;
            CheckClear(path);
            var drive = new DriveInfo(Path.GetPathRoot(path));
            if ((drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) ||
                !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("原地替换需要本地 NTFS 卷。");
            if (drive.AvailableFreeSpace < length + 1024L * 1024L)
                throw new IOException(string.Format("可用空间不足。当前照片需要约 {0:N1} MiB 临时空间。", length / 1048576.0 + 1));
            before = Identity(source);
            lastWrite = File.GetLastWriteTimeUtc(path);
        }

        internal static void CheckClear(string path)
        {
            foreach (var suffix in new[] { PartSuffix, BackupSuffix, NoteSuffix })
                if (File.Exists(path + suffix) || Directory.Exists(path + suffix))
                    throw new IOException("发现未清理的替换文件，已停止。请保留并核对 " + path + suffix);
        }

        internal void Stage(FileStream file)
        {
            candidate = Identity(file);
            if (candidate.Volume != before.Volume || Same(candidate, before))
                throw new IOException("临时文件与源文件不在同卷或标识重复。");
            staged = true;
        }

        private void WriteNote(Report r)
        {
            using (var file = new FileStream(note, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                noteCreated = true;
                byte[] body = Encoding.ASCII.GetBytes("ARW Converter 1\r\nOriginalSHA256=" + r.InputHash +
                    "\r\nOutputSHA256=" + r.OutputHash + "\r\nRoundTripSHA256=" + r.ReturnHash + "\r\n");
                file.Write(body, 0, body.Length);
                file.Flush(true);
            }
        }

        // A caller may cancel until the swap begins. From then on the transaction
        // must verify its final name or attempt recovery before yielding control.
        internal void Commit(Report r, CancellationToken token, Action<string> step)
        {
            if (!staged) throw new InvalidOperationException("临时文件未就绪。");
            step("替换前核对源文件");
            Batch.CheckParents(Path.GetDirectoryName(path));
            using (var guard = Open(path, true))
            {
                if (!Same(before, Identity(guard)) || Hash(guard) != r.InputHash)
                    throw new IOException("源文件已变化，拒绝替换。");
                using (var pending = Open(Part, false))
                {
                    if (!Same(candidate, Identity(pending)) || Hash(pending) != r.OutputHash)
                        throw new IOException("临时文件已变化，拒绝替换。");
                }
                File.SetLastWriteTimeUtc(Part, lastWrite);
                WriteNote(r);
                step("准备替换");
                token.ThrowIfCancellationRequested();
                if (File.Exists(backup) || Directory.Exists(backup)) throw new IOException("回退路径被占用。");
                using (var check = Open(path, true))
                    if (!Same(before, Identity(check))) throw new IOException("源文件标识已变化。");
                started = true;
                try
                {
                    File.Replace(Part, path, backup, false);
                    step("替换后回读");
                    using (var final = Open(path, false))
                    {
                        if (!Same(candidate, Identity(final)) || Hash(final) != r.OutputHash)
                            throw new IOException("替换后哈希或标识不一致。");
                        using (var old = Open(backup, true))
                        {
                            if (!Same(before, Identity(old)) || Hash(old) != r.InputHash)
                                throw new IOException("回退文件与原件不符。");
                            File.Delete(backup);
                        }
                    }
                }
                catch (Exception ex)
                {
                    guard.Dispose();
                    string recovery;
                    try { recovery = RollBack(r); }
                    catch (Exception error)
                    {
                        throw new IOException("请保留所有文件并人工核对 " + path + "。替换异常 " +
                            ex.Message + "，回退异常 " + error.Message);
                    }
                    throw new IOException(ex.Message + " " + recovery);
                }
            }
            try { File.Delete(note); }
            catch (IOException) { throw new IOException("替换已验证，未能清理记录 " + note); }
            catch (UnauthorizedAccessException) { throw new IOException("替换已验证，未能清理记录 " + note); }
        }

        // ReplaceFile can fail at different points. Never discard an unrecognized file.
        private string RollBack(Report r)
        {
            if (File.Exists(backup))
            {
                using (var old = Open(backup, true))
                    if (!Same(before, Identity(old)) || Hash(old) != r.InputHash)
                        throw new IOException("回退文件无法核实。");
                if (!File.Exists(path))
                    File.Move(backup, path);
                else
                {
                    using (var current = Open(path, true))
                        if (!Same(candidate, Identity(current)) || File.Exists(Part))
                            throw new IOException("目标已被其他程序修改。");
                    File.Replace(backup, path, Part, false);
                }
            }
            using (var original = Open(path, false))
            {
                if (!Same(before, Identity(original)) || Hash(original) != r.InputHash)
                    throw new IOException("原文件状态无法核实。");
                if (File.Exists(Part))
                {
                    using (var part = Open(Part, true))
                    {
                        if (!Same(candidate, Identity(part))) throw new IOException("临时文件标识变化。");
                        File.Delete(Part);
                    }
                }
                File.Delete(note);
            }
            return "原文件已保留，SHA-256 一致。";
        }

        internal void CleanBeforeCommit()
        {
            if (started) return;
            if (noteCreated) File.Delete(note);
            if (staged && File.Exists(Part))
            {
                using (var part = Open(Part, true))
                    if (Same(candidate, Identity(part))) File.Delete(Part);
            }
        }
    }
}
