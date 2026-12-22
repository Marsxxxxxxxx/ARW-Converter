using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace ArwConverter
{
    internal static class Cli
    {
        private const string Usage = "arw.exe auto|compress|expand -o OUTPUT [--recursive] FILE_OR_FOLDER [...]";
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length == 0 || args[0] == "--help") { Console.WriteLine(Usage); return 0; }
            try
            {
                Mode mode;
                switch (args[0])
                {
                    case "auto": mode = Mode.Auto; break;
                    case "compress": mode = Mode.Compress; break;
                    case "expand": mode = Mode.Expand; break;
                    default: throw new ArgumentException(Usage);
                }
                bool recursive = false;
                string output = null;
                var sources = new List<string>();
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "-o" && i + 1 < args.Length && output == null) output = args[++i];
                    else if (args[i] == "--recursive") recursive = true;
                    else if (args[i].StartsWith("-")) throw new ArgumentException(Usage);
                    else sources.Add(args[i]);
                }
                if (output == null || sources.Count == 0) throw new ArgumentException(Usage);
                var cancel = new CancellationTokenSource();
                Console.CancelKeyPress += (sender, ev) => { ev.Cancel = true; cancel.Cancel(); };
                var jobs = Batch.Scan(sources, recursive);
                Batch.Assign(jobs, sources, output);
                var summary = Batch.Run(jobs, output, mode, cancel.Token, (index, stage) => { }, r =>
                    Console.WriteLine("[{0}/{1}] {2}  {3}  {4}  {5}", r.Index + 1, jobs.Count,
                                      jobs[r.Index].Relative, r.Action, r.Status, r.Detail));
                Console.WriteLine(summary);
                Console.WriteLine(summary.Log);
                return summary.Cancelled ? 130 : summary.Failed > 0 ? 1 : summary.Skipped > 0 ? 3 : 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e.GetBaseException().Message); return 2; }
        }
    }
}
