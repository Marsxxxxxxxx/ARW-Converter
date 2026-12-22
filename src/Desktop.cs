using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Forms = System.Windows.Forms;

namespace ArwConverter
{
    public class QueueRow
    {
        public string File { get; set; }
        public string Action { get; set; }
        public string Before { get; set; }
        public string After { get; set; }
        public string Status { get; set; }
        public string Color { get; set; }
        public string Hint { get; set; }
    }

    internal sealed class Desktop
    {
        private readonly Window ui;
        private readonly ObservableCollection<QueueRow> rows = new ObservableCollection<QueueRow>();
        private string[] inputs = new string[0];
        private List<Job> jobs = new List<Job>();
        private string suggestion = "", lastOutput;
        private CancellationTokenSource cancel;
        private bool scanning;
        private T Get<T>(string key) where T : class { return (T)ui.FindName(key); }
        private Button Btn(string name) { return Get<Button>(name); }
        private TextBox Output { get { return Get<TextBox>("Output"); } }
        private ProgressBar Bar { get { return Get<ProgressBar>("Bar"); } }
        private bool Busy { get { return scanning || cancel != null; } }

        [STAThread]
        public static void Main(string[] args)
        {
            try
            {
                var app = new Application();
                var desktop = new Desktop();
                if (args.Length != 0) desktop.ui.Loaded += (s, e) => desktop.SelectFiles(args);
                app.Run(desktop.ui);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "ARW Converter", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private Desktop()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                ui = (Window)XamlReader.Load(stream);
            Get<DataGrid>("Rows").ItemsSource = rows;
            var source = Get<TextBox>("Source");
            source.TextChanged += (s, e) =>
            {
                if (Busy) return;
                inputs = new string[0];
                jobs.Clear();
                rows.Clear();
                Bar.Value = 0;
                Message("输入单个文件或目录路径后按 Enter。");
                UpdateControls();
            };
            source.KeyDown += (s, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Enter || Busy || string.IsNullOrWhiteSpace(source.Text)) return;
                e.Handled = true;
                SelectFiles(new[] { source.Text.Trim().Trim('"') });
            };
            Btn("Files").Click += (s, e) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Sony RAW (*.ARW)|*.ARW" };
                if (dialog.ShowDialog(ui) == true) SelectFiles(dialog.FileNames);
            };
            Btn("Folder").Click += (s, e) => PickFolder(false);
            Btn("Destination").Click += (s, e) => PickFolder(true);
            Btn("Run").Click += (s, e) => StartOrCancel();
            Btn("Open").Click += (s, e) =>
            {
                try
                {
                    if (Directory.Exists(lastOutput))
                        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + lastOutput + "\"") { UseShellExecute = false });
                    else Message("输出目录已移动。");
                }
                catch (Exception ex) { Message(ex.Message); }
            };
            Get<CheckBox>("Recursive").Click += (s, e) => { if (inputs.Length > 0) SelectFiles(inputs); };
            Output.TextChanged += (s, e) => UpdateControls();
            ui.PreviewDragOver += (s, e) =>
            {
                e.Effects = !Busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            ui.PreviewDrop += (s, e) =>
            {
                if (Busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                e.Handled = true;
                var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (Output.IsMouseOver && paths.Length == 1 && Directory.Exists(paths[0]))
                    Output.Text = paths[0];
                else SelectFiles(paths);
            };
            ui.Closing += (s, e) =>
            {
                if (cancel != null) { e.Cancel = true; StartOrCancel(); }
            };
        }

        private void PickFolder(bool destination)
        {
            using (var dialog = new Forms.FolderBrowserDialog())
            {
                dialog.Description = destination ? "选择独立输出目录" : "选择包含 ARW 的目录";
                dialog.ShowNewFolderButton = destination;
                if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
                if (destination) Output.Text = dialog.SelectedPath;
                else SelectFiles(new[] { dialog.SelectedPath });
            }
        }

        private void Message(string text)
        {
            Get<TextBlock>("State").Text = text;
            Get<TextBlock>("State").ToolTip = text;
        }

        private void UpdateControls()
        {
            Get<Grid>("Options").IsEnabled = !Busy;
            Btn("Run").Content = cancel == null ? "开始转换" : "取消转换";
            Btn("Run").IsEnabled = cancel != null ? !cancel.IsCancellationRequested :
                !scanning && jobs.Count != 0 && !string.IsNullOrWhiteSpace(Output.Text);
            Btn("Open").IsEnabled = !Busy && lastOutput != null;
            Get<TextBlock>("Queue").Text = "转换队列   " + jobs.Count;
            Get<StackPanel>("Empty").Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static QueueRow Pending(Job j)
        {
            return new QueueRow { File = j.Relative, Status = "等待转换", Color = "#66728C", Hint = j.Source };
        }

        private async void SelectFiles(string[] paths)
        {
            if (Busy || paths.Length == 0) return;
            scanning = true;
            lastOutput = null;
            inputs = paths;
            jobs.Clear();
            rows.Clear();
            Bar.Value = 0;
            Message("正在扫描文件…");
            UpdateControls();
            try
            {
                string first = Path.GetFullPath(paths[0]);
                Get<TextBox>("Source").Text = paths.Length == 1 ? first : string.Format("已选择 {0} 项", paths.Length);
                if (Output.Text == suggestion || string.IsNullOrWhiteSpace(Output.Text))
                {
                    suggestion = Directory.Exists(first) ? (Path.GetPathRoot(first) == first ? "" : first.TrimEnd('\\') + "-ARW") :
                        Path.Combine(Path.GetDirectoryName(first), "ARW Output");
                    Output.Text = suggestion;
                }
                bool deep = Get<CheckBox>("Recursive").IsChecked == true;
                jobs = await Task.Run(() => Batch.Scan(paths, deep));
                foreach (var j in jobs) rows.Add(Pending(j));
                Message(jobs.Count == 0 ? "没有找到 ARW 文件。" : "请确认转换方向与输出目录。转换完成后将生成 CSV 校验记录。");
            }
            catch (Exception ex) { Message(ex.GetBaseException().Message); }
            finally { scanning = false; UpdateControls(); }
        }

        private static string Size(long bytes)
        {
            return bytes == 0 ? "—" : (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB";
        }

        private void OnProgress(int i, string stage)
        {
            var current = Pending(jobs[i]);
            current.Status = stage;
            current.Color = "#594DC4";
            rows[i] = current;
            Message(string.Format("{0} / {1}     {2}    ·    {3}", i + 1, jobs.Count, stage, jobs[i].Relative));
            Get<DataGrid>("Rows").ScrollIntoView(current);
        }

        private void OnFinish(Report r)
        {
            rows[r.Index] = new QueueRow
            {
                File = jobs[r.Index].Relative, Before = Size(r.Original), After = Size(r.Written), Action = r.Action,
                Status = r.Verified ? "✓  SHA-256 一致" : r.Status + " · " + r.Detail,
                Hint = jobs[r.Index].Relative + "\n" + r.Detail + (r.Verified ? "\n原文件及还原文件\n" + r.InputHash : ""),
                Color = r.Verified ? "#117055" : r.Status == "失败" ? "#B12D4A" : "#95601E"
            };
            Bar.Value = r.Index + 1;
        }

        private async void StartOrCancel()
        {
            if (cancel != null)
            {
                cancel.Cancel();
                Message("正在取消，已完成的副本会保留。");
                UpdateControls();
                return;
            }
            if (scanning || jobs.Count == 0) return;
            try
            {
                string destination = Output.Text.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(destination)) throw new IOException("请选择输出目录。");
                string output = Path.GetFullPath(destination);
                Batch.Assign(jobs, inputs, output);
                var mode = Get<RadioButton>("Compress").IsChecked == true ? Mode.Compress :
                    Get<RadioButton>("Expand").IsChecked == true ? Mode.Expand : Mode.Auto;
                cancel = new CancellationTokenSource();
                var token = cancel.Token;
                Bar.Maximum = jobs.Count;
                Bar.Value = 0;
                for (int i = 0; i < jobs.Count; i++) rows[i] = Pending(jobs[i]);
                UpdateControls();
                var result = await Task.Run(() => Batch.Run(jobs, output, mode, token,
                    (i, s) => ui.Dispatcher.Invoke(() => OnProgress(i, s)),
                    r => ui.Dispatcher.Invoke(() => OnFinish(r))));
                lastOutput = output;
                Message(result.ToString());
                Get<TextBlock>("State").ToolTip = result.Log;
            }
            catch (Exception ex)
            {
                Message(ex.GetBaseException().Message);
                MessageBox.Show(ui, ex.GetBaseException().Message, "ARW Converter", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                if (cancel != null) cancel.Dispose();
                cancel = null;
                UpdateControls();
            }
        }
    }
}
