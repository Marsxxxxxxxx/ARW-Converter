# ARW Converter

Batch conversion between **Uncompressed RAW** and **Lossless Compressed RAW (L)** for the original Sony α1 (ILCE-1). Windows x64, Chinese desktop interface and command line. Both formats stay in `.ARW`. Every output is read back, reversed and checked against the SHA-256 of the entire source file before it receives its final name.

**0.2.1 · 实验版**　适用于初代 Sony α1 全画幅 14 位照片。默认保留原件并另存。可选逐张原地替换，减少批量处理时的空间需求。建议先用副本测试自己的拍摄设置和显影软件，并保留独立备份。

## 快速开始

在装有 .NET Framework 4.8 的 64 位 Windows 上，下载并解压仓库，双击 `build.cmd`。构建使用 Windows 自带的 C# 编译器，不依赖 NuGet、Python 或 Visual Studio。

1. 打开 `bin\ARW Converter.exe`，拖入文件或一个文件夹。也可以粘贴目录路径，按 Enter 扫描。
2. 选择转换方向。只想给旧照片节省空间时，选 **转无损压缩 L**。
3. 确认独立的输出目录，点击 **开始转换**。勾选「包含子文件夹」会保留相对目录结构。
4. 点击 **打开输出**。每次运行都生成单独的 CSV，包含原文件、副本和反向重建文件的 SHA-256。

| 方向 | 未压缩输入 | 无损压缩 L 输入 |
| --- | --- | --- |
| 自动互转 | 压缩为 L | 展开为未压缩 |
| 转无损压缩 L | 压缩为 L | 跳过 |
| 转未压缩 | 跳过 | 展开为未压缩 |

**还原原文件**时，将未经修改的转换副本作为输入，选择自动互转，输出到新的空目录。程序识别内置还原记录，重建最初的文件并核对其 SHA-256。无需最初的源文件、CSV 或其他配套文件。还原针对文件内容，文件名、磁盘时间、权限和其他文件系统属性不在核对范围内。

## 批量失败处理

另存和原地替换都逐张处理。遇到不支持的 RAW 数据区布局、读取失败、校验失败或替换异常时，程序记录该张的结果，自动继续下一张。手动取消仍会停止队列。批次参数错误、目录扫描失败或 CSV 无法写入等影响整个批次的问题仍会中止操作。

批次结束后，勾选 **只看失败** 可查看失败项。悬停在对应行上可读完整原因。取消勾选即可查看全部结果。筛选仅影响显示，再次开始会处理完整队列。CSV 的 `Status` 和 `Detail` 两列保留每张的结果与原因。命令行会处理完整批次，再根据汇总结果返回退出码。

## 逐张原地替换

磁盘空间有限时，先选 **转无损压缩 L**，再勾选 **逐张原地替换**。勾选后「输出到」改为「报告目录」，照片仍写回各自原来的路径。「开始原地替换」会显示方向、来源和待检查数量，确认后才开始修改。

- 只处理明确指定的一个方向。重复相同方向会跳过已是目标格式的文件。复制模式仍支持自动互转。
- 每次只写一张临时 ARW，在源文件所在目录中暂存。写入前要求可用空间至少为实际目标文件大小加 1 MiB，并需为文件系统和日志留出余量。解压时文件会增大。
- 临时文件通过往返检查后，程序再次核对源文件标识、源哈希和候选文件哈希。替换时暂留旧文件，重新从原路径核验新文件，且旧文件与源哈希匹配后才删除临时回退文件。**完成后不留永久备份**。
- 仅支持本地 NTFS 普通文件。拒绝只读文件、硬链接和重解析点。启动前请关闭会写入原片的程序。处理期间不要移动目录、拔出存储设备或强制结束程序。
- 已完成的替换在取消后保留。取消时若已进入替换阶段，先完成本张核验或尝试回退。遇到同名的临时文件或回退文件时，仅将对应照片记为失败，保留现场并继续处理其他照片。
- 若出现断电或因占用而无法回退，请保留同名的 `.arwc.bak`、`.arwc.part` 和 `.arwc.pending`。先在其他位置备份这些文件及原路径上的文件，按 [恢复说明](FORMAT.md) 核验后再继续。

## 文件保护

- 另存模式要求输入与输出目录分离。原件不会被覆盖或删除。若已存在同名目标，程序直接跳过，并在报告中注明。跳过不代表该目标已通过验证。
- 写入临时文件并刷盘后，回读其内容，核对写入前后的 SHA-256。再从回读的副本反向转换，以原文件的长度和 SHA-256 验证结果。全部通过才会把临时文件重命名为目标 ARW。
- 可取消批次。已完成的文件保留，当前临时文件会清理。断电等异常中止后可能留下 `.part`，它不是已校验的成品。
- 请勿让第三方软件重写转换副本的元数据或重新保存 ARW。修改可能使还原信息失效。建议将编辑信息放在目录数据库或 XMP 文件中。程序不会复制或修改现有 XMP、HIF 和 JPEG。
- 往返校验证明交付副本能重建本次读取的字节。它无法判断原件在转换之前是否已损坏，也不能代替长期备份。

## 命令行 / CLI

Run `build.cmd` from the repository root. Use separate input and output directories. Keep the converted file unchanged for byte-exact recovery. Existing targets are skipped. Choose `compress` to save space, `expand` for uncompressed output, or `auto` to swap formats.

```powershell
.\bin\arw.exe compress --recursive -o "D:\Compressed" "D:\Source"
.\bin\arw.exe expand --recursive -o "D:\Restored" "D:\Compressed"
.\bin\arw.exe auto -o "D:\Converted" "D:\Source\A.ARW" "D:\Source\B.ARW"
```

退出码为 `0` 全部通过，`1` 至少一张失败，`2` 参数或批次错误，`3` 有跳过且无失败，`130` 取消。命令行只有指定 `--recursive` 才会扫描子目录。

**In-place mode replaces the selected files and keeps no permanent backup.** Use a fixed direction and keep an independent backup. The CLI starts immediately with `--in-place`. It rejects `auto` or `-o` in this mode. Reports default to the `logs` folder beside the executable. Use `--log-dir` to put them elsewhere.

```powershell
.\bin\arw.exe compress --in-place --recursive --log-dir "D:\Reports" "D:\TestCopies"
.\bin\arw.exe expand --in-place --log-dir "D:\Reports" "D:\TestCopies\One.ARW"
```

## 支持范围与实测

本版处理 ILCE-1 全画幅、默认裁切 8640 × 5760 的未压缩和无损 L 文件。普通有损压缩、无损 M/S、APS-C、其他机型和不支持的文件布局将被跳过或报错。对各固件、特殊拍摄模式和被其他软件改写过的文件，不能保证兼容。

下表使用 [raw.pixls.us](https://raw.pixls.us/) 两份独立的 CC0 机内原片。每行均以同一张照片验证往返。

| 样片 | 原格式 | 输入字节 | 输出字节 | 还原结果 |
| --- | --- | ---: | ---: | --- |
| 4466 | 无损压缩 L | 81,575,280 | 110,725,632 | 原文件 SHA-256 一致 |
| 4467 | 未压缩 | 113,224,192 | 83,782,592 | 原文件 SHA-256 一致 |

两张样片都用 LibRaw 0.22.2 交叉核对了 50,158,848 个原始采样、嵌入预览和 16 位 RGB 显影结果。Microsoft Raw Image Decoder 输出的 RGB24 数据也与各自原片一致。尚未验证 Lightroom Classic、Adobe Camera Raw、Imaging Edge 和相机回放。输出含本项目的还原信息，属于第三方生成的 ARW。

## 复现测试

```powershell
.\build.cmd -Test
.\tests\PublicSamples.ps1 -Samples "D:\Fixtures"
```

第一条命令构建程序并使用合成数据测试编解码、路径冲突、取消、损坏检测和文件还原。第二条命令是可选的实拍验证，需预先下载 [4466](https://raw.pixls.us/getfile.php/4466/nice/Sony%20-%20ILCE-1%20-%2014bit%20%284%3A3%29.ARW) 和 [4467](https://raw.pixls.us/getfile.php/4467/nice/Sony%20-%20ILCE-1%20-%2014bit%2014bit%20uncompressed%20%283%3A2%29.ARW)，分别命名为 `4466.ARW` 和 `4467.ARW`。脚本先核对公开文件哈希，再运行两个方向，检查每一份 CSV。测试输出目录显示在控制台。

[文件结构与还原流程](FORMAT.md) · [索尼 ILCE-1 RAW 文件类型](https://helpguide.sony.net/ilc/2420/v1/zh-cn/contents/201h_raw_file_type.html)

本项目独立开发，与 Sony 无隶属关系。
