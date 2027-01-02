# 下一版本统一修复待办清单

记录日期：2026-12-03（2026-12-26 合并第二轮代码审查）
基线版本：`0.5.0`（`ff611a1`，`build/test.ps1` 74 组 C# + 5 组 NAS Bash 通过）
当前状态：0.5.1 对应的 25 项待办已全部完成发版；0.5.2 待办进行中（TS 封装的 Core 地基与 PC/NAS 执行层已于 `a0dc000`、`9a55098` 提交，剩余图片文件头魔数识别、WinUI 界面联动、右键菜单统一与发版打包）。

---

## 零、0.5.2 新待办（0.5.1 发版后新发现）

- [x] **按文件头魔数识别真实图片格式（修复假 `.jpg` 真 PNG 未转码及伪装后缀动图绕过检测）**
  - **记录日期**：2027-01-02
  - **现象与实测**：来源文件实际为 PNG（文件头 `89 50 4E 47 0D 0A 1A 0A`，`3649 × 5473`，17.25 MB），但扩展名被改成了 `.jpg`。使用「收藏 JPEG」预设（q90 / 长边 4000）压缩后产出仍为 PNG（`2667 × 4000`，5.32 MB），远大于平常约 1 MB 的 JPEG 体积；同参数显式传 `--format jpeg` 给 `caesiumclt` 实测仅 **1.18 MB**（-93.1%，真实 JPEG `FF D8 FF E0`）。
  - **根因**：PC 端（`worker/imgzip-worker.ps1:171-173,376-380`）与 NAS 端（`worker/nas-worker.sh:301-303`）均只按文件扩展名决定是否省略 `--format` 及组批分组，看到 `.jpg` 与目标 `jpeg` 同名便省略 `--format jpeg`；同理，按扩展名分流也可能让「后缀改为 `.jpg` 的真 GIF / 动图 WebP / APNG」绕过 0.5.1 的动图跳过检测。
  - **修复方向**：PC 与 NAS 统一增加零依赖文件头魔数探测（读前 12–21 字节：`FF D8 FF` → `jpeg`、`89 50 4E 47` → `png`、`RIFF....WEBP` → `webp`、`GIF87a`/`GIF89a` → `gif`；读头失败或测试占位文件无法匹配魔数时回退到扩展名）：
    1. 清单阶段按**真实格式**判定是否跳过动图（真实为 `gif`、动图 `webp` 或 APNG 即使后缀是 `.jpg` 也自动跳过，勾选「复制其他文件」时原样保留）。
    2. 组批分组与 `--format` 传参依据**真实格式**而非扩展名：`format != "keep" && format != realFormat` 时强制传 `--format`（让假 `.jpg` 真 PNG 真正转为 JPEG，同时让假 `.png` 真 JPEG 在目标 `jpeg` 时正确省略 `--format` 避免引擎拒转）。
  - **测试要点**：在 `tests/ImgZip.Tests/Program.cs` 与 `tests/nas-worker-copy.sh` 覆盖「后缀 `.jpg` 实际 PNG 头在 `format=jpeg` 时传入 `--format jpeg`」「后缀 `.png` 实际 JPEG 头在 `format=jpeg` 时不传 `--format`」「后缀 `.jpg` 实际 GIF89a 头自动跳过/原样复制」，并执行变异验证。

- [ ] **新增右键/窗口封装 `.ts` 视频为 `.mp4` 功能（基于 `ffmpeg` 无损 remux）**
  - **记录日期**：2027-01-02
  - **参考工作流**：对目标目录内 `.ts` 文件（或选中的 `.ts` 文件）输出同目录同名 `.mp4`，目标已存在则跳过；核心命令 `ffmpeg -hide_banner -loglevel error -stats -i <in.ts> -c copy -bsf:a aac_adtstoasc -movflags +faststart <out.mp4>`；失败时清理残缺输出。
  - **已确认的产品决策**：
    - **`ffmpeg` 来源**：直接调用系统 `PATH` 中的 `ffmpeg`（PC 端读本机 `PATH`，NAS 端读远端 `PATH`；均不随安装包内置，未检测到时给出明确安装/配置提示）。
    - **入口与按钮统一**：不新增第二个右键菜单项，将现有 3 处右键菜单文案由「使用 ImgZip 压缩图片」改为「**使用 ImgZip 压缩**」；来源进入窗口后统一复用同一个开始/发送任务按钮。
    - **双引擎同步支持**：PC 引擎与 NAS 引擎均支持 TS 无损封装；NAS 路径自动沿用现有 SMB → Linux 路径映射，通过 SSH 在 NAS 本地调远端 `ffmpeg` 原地封装，避免大体积 `.ts` 经 SMB 往返。
  - **结合 ImgZip 架构的调整方案**：
    1. **右键菜单与来源路由（`installer/ImgZip.iss`、`MainViewModel.cs`）**：右键菜单仍沿用现有的 `--path "%1"` / `"%V"` 与 `InstanceBroker` 转发，仅更新文案为「使用 ImgZip 压缩」；来源进入窗口后由 `resolve` 识别待处理内容（纯图片 → 图片压缩模式；纯 `.ts` → 自动切为 TS 封装模式；同时含图片与 `.ts` 时允许在窗口内切换任务类型），仍由同一个开始按钮提交任务。拖放和界面选择 `.ts` 文件/文件夹也随之原生支持。
    2. **双引擎执行层与原子落盘（`worker/imgzip-worker.ps1`、`worker/nas-worker.sh`）**：复用 `TaskCoordinator` 的名额分配、任务进度、取消、强制关闭与进程树/远端 `setsid` 清理机制；PC 与 NAS 端 `ffmpeg` 均先输出到同目录隐藏临时文件（显式指定 `-f mp4`，如 `.imgzip-<jobId>-<index>.tmp.mp4`），成功后再原子重命名为 `<name>.mp4`，避免中途取消或报错留下残缺 `.mp4` 被下次误判“已存在”；目标 `.mp4` 已存在计入 `skipped`；取消/强关时自动清理所有未完成临时文件。
    3. **音频流兼容兜底**：`-bsf:a aac_adtstoasc` 仅适用于 AAC-ADTS 音轨，若遇无音轨或非 AAC 音轨的 `.ts` 导致该滤镜报错，需自动回退为不带 `-bsf:a aac_adtstoasc` 重试（或先探测音轨编码）；PC 与 NAS 两侧行为一致。
    4. **默认行为**：对齐原脚本习惯——默认仅扫描当前层 `.ts`（可选勾选是否包含子目录）、保留原 `.ts` 文件、跳过已存在 `.mp4`。
  - **实施进度（2027-01-02 更新，供接手参考）**：
    - [x] **Batch 1 — Core 协议、探测隔离与地基**（已提交 `a0dc000`，尚未 push）：`Models.cs`（`CompressionOptions.TaskKind`、`WorkerRequest.FfmpegPath`、`WorkerEvent.PcFfmpegAvailable`/`NasFfmpegAvailable`、`Display.Summary`）、`MainViewModel.cs`（来源识别 `DetectSourceKind`、`SelectTaskKind`、`HasMixedSourceKinds`、`IsImageTask`/`IsRemuxTsTask`、`OutputHeading`、隔离探测文案）、`TaskCoordinator.cs` & `CompressionTaskViewModel.cs`（TS 强制 `Threads=1`、按 `(Sources, TaskKind)` 去重）、`ForceClose.cs`（`StagingCleaner` 递归清理 `.imgzip-<jobId>-*.tmp.mp4`）。
    - [x] **Batch 2 — PC & NAS 双端 `ffmpeg` 执行层**（已提交 `9a55098`，尚未 push）：`worker/imgzip-worker.ps1`（`Resolve-FfmpegPath` 含注册表 User/Machine `PATH` 兜底、`probe` 独立 `pcFfmpegAvailable`、`Run-LocalRemuxTs`、非 AAC 自动回退、NAS 共享根目录 `openOutput` 映射修复）、`worker/nas-worker.sh`（`resolve_ffmpeg`、`probe` 独立 `nasFfmpegAvailable`、`TASK_KIND=remux-ts` 串行执行与取消清理 `$job_dir/temps`）、假 `ffmpeg` 替身与全套自动化测试（`build/test.ps1` 96 项 C# + 11 项 NAS Bash 全绿，4 项变异验证命中）。
    - [x] **Batch 3 — 图片文件头魔数识别**：PC（`Get-RealImageFormat`）与 NAS（`detect_real_format`）统一按文件头魔数决定 `--format` 传参与伪装后缀动图跳过，97 项 C# 测试全绿并通过变异验证。
    - [ ] **Batch 4（待接手）— WinUI 界面联动、右键菜单统一、文档与 0.5.2 发版**：
      1. `src/ImgZip.App/MainWindow.xaml`（**务必保留 UTF-8 带 BOM + CRLF**）与 `MainWindow.xaml.cs`：绑定 `IsImageTask`/`IsRemuxTsTask`/`HasMixedSourceKinds`/`OutputHeading`，混合目录提供模式切换按钮，TS 模式下隐藏图片预设与高级设置并展示 TS 封装说明；文件选择器加入 `.ts` 扩展名并将「添加图片」调整为「添加文件」；更新标题/提示文案。
      2. `installer/ImgZip.iss`：将现有 3 处右键菜单文案由「使用 ImgZip 压缩图片」统一改为「使用 ImgZip 压缩」。
      3. 同步更新 `docs/PROTOCOL.md`、`README.md`、`docs/TODO-next-release.md`，真机验证真实 `.ts`（PC & NAS）与假 `.jpg` 真 PNG 压缩。
      4. 严格按「先升 `Directory.Build.props` & `src/ImgZip.App/app.manifest` 到 `0.5.2` 并 `git commit`，再运行 `pwsh -NoProfile -File build/windows.ps1 -CompilerPath .tools/inno/ISCC.exe`」顺序打包。

---

> 以下一至六节为已随 `0.5.1`（`0668d8b`）发版完成的 25 项归档记录。

## 一、用户反馈功能修复

- [x] **自动跳过动图（方案 B）**
  - **已确认方案**：直接忽略所有 `.gif`，并对 `.webp`（检查 `RIFF....WEBP` + `VP8X` + 第 20 字节 `ANIM` 位）与 `.png`（检查首个 `IDAT` 前是否存在 `acTL` 块）做零依赖文件头检测；识别为动图的一律跳过不压缩。
  - **复制联动**：跳过项计入 `skipped`；单文件夹且勾选「复制其他文件」时自动原样复制保留，未勾选时仅跳过。
  - **界面与文档**：文件选择器移除 `.gif`，提示文案改为说明「自动跳过动图」（同步 `MainWindow.xaml.cs`、`MainViewModel.cs`、`README.md`、`docs/PROTOCOL.md`）。
  - 详见 [UI-ISSUES-0.5.0-followup.md](UI-ISSUES-0.5.0-followup.md#L705-L755)。

---

## 二、代码审查项 — P0 高危（6 项）

- [x] **1. `cancel` / `inspect` 覆盖 `run` 进程句柄与 `WorkerPid`**
  - **位置**：`src/ImgZip.Core/WorkerClient.cs:31-39,77`
  - **问题**：`tracked` 包含 `"run" or "inspect" or "cancel"`。同一 `JobId` 发起 `cancel`/`inspect` 时会用短命控制进程顶掉 `running[jobId]` 中正在运行的 `run` 进程，并通过 `ProcessStarted` 改写 `task.WorkerPid` 与磁盘记录；退出后还会删掉 `running[jobId]`，导致关窗强杀或崩溃恢复误判任务已停、后台留下孤儿进程树。
  - **修复方向**：仅对 `request.Operation == "run"` 登记 `running` 并触发 `ProcessStarted`。

- [x] **2. 强制关闭对 NAS 任务与无 PID `unknown` 任务误判为已停止并删记录**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:534-560`、`src/ImgZip.Core/WorkerClient.cs:102`
  - **问题**：
    - NAS 远端运行在独立 `setsid` 会话中，点 X 仅杀掉本机 `powershell.exe` / `ssh.exe` 即返回 `true`，随即写出 `cancelled`、删记录并释放名额，但远端仍在运行（违背 `docs/PROTOCOL.md` 约定）。
    - `WorkerClient.cs:102` 对 `processId <= 0` 直接返回 `true`，导致缺少 PID 的运行中或恢复任务在强关时被误当成已停止删除。
  - **修复方向**：NAS 任务强关应走远端 `cancel`（未确认停止则保留 `unknown` 与记录）；`RunDispatched && WorkerPid <= 0` 时返回 `false`（未确认）。

- [x] **3. `TaskCoordinator.RememberProcess` 绕过 `taskGate` 并发读写，存在字典竞态与终态记录复活风险**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:31-45`
  - **问题**：`RememberProcess` 在 `ExecuteAsync` 线程无锁读取非线程安全的 `taskIndex`，并 fire-and-forget 调用 `PersistProcessAsync`。若任务极快结束，`FinalizeTaskAsync` 刚删掉记录，滞后的 `PersistProcessAsync` 可能把 `launching` 记录重新写回磁盘导致下次重启任务复活；且 `Record()` 读 `task.Failures.ToArray()` 也有跨线程集合修改隐患。
  - **修复方向**：将 `RememberProcess` 切入 `UpdateTasksAsync`（`taskGate` 内）串行执行，写盘前二次校验 `!task.TerminalConfirmed && !task.Finalized`。

- [x] **4. 一窗一任务下的重启恢复缺陷（多条恢复任务被吞 + 单条已中断任务锁死冷启动窗口）**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:198-245`、`src/ImgZip.App/MainWindow.xaml:78-80`、`src/ImgZip.App/MainWindow.xaml.cs:283`
  - **问题**：
    - 窗口改为单任务卡片（`CurrentTask`）后，若重启存在 ≥ 2 条未结束记录，`RecoverTasksAsync` 循环调 `AttachTask(task, null)` 会不断覆盖首个窗口的 `CurrentTask`，前面任务在 UI 上失踪却仍占名额、关窗也杀不到。
    - 若重启只有 1 条已死亡（`interrupted`）记录，先被挂上 `CurrentTask` 后再被清理移出；因 `CurrentTask` 具有粘性，冷启动唯一窗口会永久锁定为只读，甚至后续无参双击图标也会触发 `RevealAll` 而无法开出新草稿。
  - **修复方向**：按 `docs/FEATURES-one-task-per-window.md` 补齐多条恢复任务的展示或按任务开窗机制；已确认死亡并自动清理的 `interrupted` 记录改为窗口 `InfoBar` 提示，不占死 `CurrentTask`。

- [x] **5. PC「复制其他文件」遇到 `ReadOnly`（只读）属性文件 100% 复制失败（已实测复现）**
  - **位置**：`worker/imgzip-worker.ps1:310-314`
  - **问题**：`[IO.File]::Copy` 会把源文件的 `ReadOnly` 属性一并复制给临时文件，紧接着调用 `SetLastWriteTimeUtc` 必抛 `UnauthorizedAccessException`（Access is denied），导致任务降级为 `partial` / `failed`。
  - **修复方向**：Copy 后先将临时文件设为 `Normal` 属性，完成时间写回与 `Move` 后再恢复 `$basicAttributes`。

- [x] **6. 强制关闭产生「进程未能确认停止 / 暂存目录无法删除」告警时窗口立即关闭，用户看不到提示**
  - **位置**：`src/ImgZip.App/MainWindow.xaml.cs:289-292`、`src/ImgZip.Core/MainViewModel.Tasks.cs:73-86`
  - **问题**：`MainViewModel.ForceCloseAsync()` 将未确认停止与清理失败写入 `Message`，但 `Window_Closing` 丢弃了返回值并直接 `Close()` 销毁窗口。
  - **修复方向**：检查返回的 `ForceCloseReport`，在 `!report.FullyStopped || report.CleanupErrors.Count > 0` 时先弹窗或停留窗口展示提示后再由用户确认关闭。

---

## 三、代码审查项 — P1 中危（11 项）

- [x] **7. `WorkerClient.TerminateAsync` 跨线程提前 `Dispose()` 正在被 `ExecuteAsync` 使用的 `Process`**
  - **位置**：`src/ImgZip.Core/WorkerClient.cs:29,88-99`
  - **问题**：`ExecuteAsync` 使用 `using var process` 并在退出后读取 `WaitForExitAsync` / `ExitCode`，而 `TerminateAsync` 第 99 行 `finally` 把同一 `tracked` 实例提前 `Dispose()`，存在跨线程 `ObjectDisposedException` 竞态。
  - **修复方向**：`tracked` 由 `ExecuteAsync` 的 `using` 独占释放，`TerminateAsync` 仅释放自建的 `adopted`。

- [x] **8. NAS worker 未 `wait` 回收子进程且远端任务目录永不清理**
  - **位置**：`worker/nas-worker.sh:33,360-382`
  - **问题**：后台 `run_one &` 结束后主循环只用 `kill -0 "$pid"` 判断存活而不调用 `wait "$pid"`；僵尸进程（`Z`）对 `kill -0` 仍返回 0，有导致主循环卡死或 `cancelled()` 等满 5 秒误报 `unknown` 的风险。另外远端 `$HOME/.cache/imgzip/jobs/<jobId>` 从未清理。
  - **修复方向**：显式 `wait` 收割后台子进程，并为远端已完成/过期 `jobs/` 目录补充清理策略。

- [x] **9. 多窗口配置覆盖两处隐患**
  - **位置**：`src/ImgZip.Core/MainViewModel.cs:206-215,356-358`
  - **问题**：
    - 每个新窗口 `InitializeAsync()` 都重读磁盘并无条件调用 `Coordinator.AdoptConfig(Config)`，可能回滚前一个窗口更新的内存配置或覆盖临时主题。
    - `SaveConnectionAsync` 合并权威配置时只保留了 `Theme` 和 `CopySkippedFiles`，漏保留 `LastEngine`，保存连接设置或导入旧配置时会把最新的 `LastEngine` 覆盖掉。
  - **修复方向**：后续窗口优先沿用协调者已加载配置（或仅首次初始化采纳磁盘配置）；`SaveConnectionAsync` 一并保留 `LastEngine`。

- [x] **10. 多窗口 `Report()` 永远发给首个窗口（`Default`）**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:120,307,333`
  - **问题**：在窗口 B 提交重复来源时，`TryFocusDuplicate` 调用 `Report(...)` 把提示发给了窗口 A，窗口 B 无任何反馈；任意窗口启动任务成功后的 `Report("")` 也会误清窗口 A 正显示的错误提示。
  - **修复方向**：`Report` 增加目标 `Attachment? owner` 参数，按发起窗口路由。

- [x] **11. 高级设置「并行线程」输入框被无条件覆写，实为无效控件**
  - **位置**：`src/ImgZip.App/MainWindow.xaml:65`、`src/ImgZip.Core/TaskCoordinator.cs:363-366`
  - **问题**：修改高级设置中的「并行线程」既不切 `custom` 预设，任务拿到名额时 `WaitForSlotAsync` 还会直接把 `Options.Threads` 覆写为 `cores / activePc`（PC）或 `EffectiveNasConcurrency`（NAS）。
  - **修复方向**：移除该控件（性能并发已统一收敛至「设置」对话框），或明确改为对单个 PC 任务的线程上限生效。

- [x] **12. NAS 任务取消时 `cleanup_stage` 漏清所有并行子任务的 `.imgzip-<jobId>-*` 暂存目录**
  - **位置**：`worker/nas-worker.sh:25-27,37-46,380`
  - **问题**：并发池中各 `run_one` 子 shell 创建各自的 `$output/.imgzip-$JOB_ID-$index`，父 shell 的 `$stage` 在并发循环期间一直为空，取消进入 `cancelled()` 时无法清理任何被中断子任务的暂存目录。
  - **修复方向**：在 `cancelled()` 中清理 `"$output"/.imgzip-"$JOB_ID"-*`。

- [x] **13. PC 失败详情正则漏掉 `.*`，把 `caesiumclt` 具体错误原因全部截断**
  - **位置**：`worker/imgzip-worker.ps1:429`
  - **问题**：正则 `'(?m)^\[(?:Error|Skipped)\]\s+' + [regex]::Escape($src) + '\s+->'` 未匹配 `->` 之后的内容，导致 `$Matches[0]` 在 `->` 处截断，失败详情丢失具体原因。
  - **修复方向**：正则末尾补上 `.*$`。

- [x] **14. PC 批次 `finally` 清理 `$stage` 失败会穿透中断整个任务，甚至把全成功任务报成 `failed`**
  - **位置**：`worker/imgzip-worker.ps1:449`
  - **问题**：`finally` 中的 `Remove-Item -LiteralPath $stage -Recurse -Force` 未捕获异常；若临时目录被杀毒软件或索引服务短暂占用，异常会打断剩余批次并落入顶层 `catch`，可能将全成功的任务标为 `failed`。
  - **修复方向**：短重试 + 捕获异常仅写 stderr 诊断，不覆盖任务终态。

- [x] **15. NAS `copy_file` 缺少落盘重名自动编号，且并行 `run_one` 创建大小写冲突子目录存在竞态**
  - **位置**：`worker/nas-worker.sh:227-239,326-334`
  - **问题**：`copy_file` 直接执行 `ln -- "$temporary" "$target"`，若目标名已被动态编号占用会直接失败；并行 `run_one` 并发 `case_match` + `mkdir -p` 处理仅大小写不同的子目录时，可能在 Linux 分区同时建出两个目录，影响 Windows SMB 访问。
  - **修复方向**：`copy_file` 增加落盘重名自动编号兜底；子目录创建串行化或在进入并发池前预建。

- [x] **16. NAS Samba 配置解析对 `path=/vol1/...`（无空格）及行首尾空白/`\r` 敏感**
  - **位置**：`worker/nas-worker.sh:74`
  - **问题**：`awk` 匹配条件 `tolower($0)==tolower(sec)` 与 `tolower($1)=="path"` 在等号前无空格、节名带缩进或行尾含空白/`\r` 时会解析失败或拼出带尾随空格的路径。
  - **修复方向**：解析前去除 `\r` 与首尾空白，并按 `=` 切分键名匹配 `path`。

- [x] **17. 打开 NAS 输出目录同步调 `Directory.Exists`，共享离线/休眠时会冻结所有窗口 UI**
  - **位置**：`src/ImgZip.App/MainWindow.xaml.cs:251-261`（另见 `src/ImgZip.Core/MainViewModel.cs:176-180` 每次 `NotifyDerived` 同步查 `DriveInfo.DriveType`）
  - **问题**：`OpenFolder` 在 UI 线程同步检查 UNC 路径，共享不可达时 SMB 超时会卡死整个 WinUI 进程；映射盘属性每次属性通知重复同步查询也易带来阻塞。
  - **修复方向**：路径可达性检测移至后台线程（`Task.Run`），并缓存映射盘网络属性。

---

## 四、代码审查项 — P2 低危（7 项）

- [x] **18. `ResumeTaskAsync` 仍将 `ResultSummary` 设为 `"排队等待执行"`**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:320`
  - **问题**：任务恢复跑起来后，卡片会同时显示「正在压缩…」与「排队等待执行」（复现问题 1b 文案矛盾）。
  - **修复方向**：改为空串 `""`。

- [x] **19. `ClearSources()` 未清空 `fallbackNotice`**
  - **位置**：`src/ImgZip.Core/MainViewModel.cs:252-257`
  - **问题**：清空来源后，空草稿的引擎栏仍残留上一次「来源在本机，已临时切到 PC（记住的偏好是 NAS）」提示。
  - **修复方向**：在 `ClearSources()` 中清空 `fallbackNotice` 并触发属性变更通知。

- [x] **20. `WindowReveal` P/Invoke 回调委托显式持久化**
  - **位置**：`src/ImgZip.App/WindowReveal.cs:46-52`
  - **问题**：`SetWindowSubclass` / `RemoveWindowSubclass` 直接传方法组 `Proc`；虽然静态方法组通常有编译器缓存，显式字段持有可彻底保证非托管函数指针地址一致。
  - **修复方向**：提取为 `private static readonly SubclassProc SubclassDelegate = Proc;`。

- [x] **21. 边界加固小项**
  - `src/ImgZip.App/App.xaml.cs:155`：关闭最后一个窗口调用 `Exit()` 前未调 `broker?.Dispose()`。
  - `src/ImgZip.Core/TaskCoordinator.cs:165-180`：`UpdateTasksAsync` 应处理 `Dispatch`（如 `DispatcherQueue.TryEnqueue` 返回 `false`）在关窗临界时序下回调不执行导致 `TaskCompletionSource` 挂起的隐患。
  - `worker/imgzip-worker.ps1:263-291`：评估组批时每 150ms 轮询 `$Stage` 搬移产物与引擎执行 `--keep-dates` 写回文件时间的并发时序窗口。

- [x] **22. 非首实例管道转发超时未捕获导致未处理崩溃；超 64 KB 多选路径静默丢弃**
  - **位置**：`src/ImgZip.App/App.xaml.cs:44-48`、`src/ImgZip.App/InstanceBroker.cs:44`
  - **问题**：`try { await broker.SendAsync(paths); } finally { Exit(); }` 缺少 `catch`，首实例卡死或正在退出时二实例超时会在 `async void OnLaunched` 触发未处理异常；`ListenAsync` 对超过 65536 字符的多选路径静默丢弃。
  - **修复方向**：转发时捕获超时与 IO 异常并温和退出或提示；评估提高或分块传输管道消息上限。

- [x] **23. 失败 / 取消 / 部分失败任务关窗后永不从协调者内存移除，且 `QueueCancellation` 未 `Dispose`**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:466-467`、`src/ImgZip.Core/CompressionTaskViewModel.cs:36`
  - **问题**：`FinalizeTaskAsync` 仅移除 `succeeded` / `dryRun` / `emptyResult`，其余终态任务在对应窗口关闭后仍一直留在 `Coordinator.Tasks` 与 `taskIndex` 中，直至应用退出。
  - **修复方向**：对应窗口关闭且任务已终态确认时从协调者移除，并在收尾时释放 `QueueCancellation`。

- [x] **24. 输入校验与陈旧代码杂项**
  - `src/ImgZip.Core/MainViewModel.cs:229-238`：选源阶段未拦截驱动器根目录（如 `D:\`）与不存在的路径；清空高级设置 `NumberBox` 时 `AdvancedSummary` 会渲染出 `NaN`。
  - `src/ImgZip.App/app.manifest:3`：`assemblyIdentity version` 仍为 `0.2.0.0`。
  - `src/ImgZip.App/MainWindow.xaml.cs:24`：残留未使用的 `GetDpiForWindow` P/Invoke 声明。

---

## 五、统一修复时的验证纪律

1. 每项修复按 [TESTING.md](TESTING.md) 配套自动化检查与变异验证（记得修改/还原后刷新文件时间戳以防 MSBuild 跳过编译）。
2. 全量通过 `pwsh -NoProfile -File build/test.ps1` 及相应脚本/实机测试。
3. 所有改动完成并执行 `git commit` 后，再运行 `build/windows.ps1` 构建安装包（确保安装包版本戳指向最新提交）。

---

## 六、分批修复与提交计划

按风险与模块内聚拆成 6 个独立可验证、可回滚的批次，每批单独测试、变异验证并独立提交：

| 批次 | 内容与对应编号 | 主要涉及文件 |
| --- | --- | --- |
| **Batch 1** | P0 执行层追踪、强关安全与持久化串行（#1、#2、#3、#7） | `src/ImgZip.Core/WorkerClient.cs`、`src/ImgZip.Core/TaskCoordinator.cs`、`tests/ImgZip.Tests/` |
| **Batch 2** | P0+P1 PC Worker 复制只读文件、错误正则与暂存清理（#5、#13、#14、#21 中 PC 轮询评估） | `worker/imgzip-worker.ps1`、`tests/ImgZip.Tests/Program.cs` |
| **Batch 3** | P1 NAS Worker 僵尸收割、取消清理、复制编号与 Samba 解析（#8、#12、#15、#16） | `worker/nas-worker.sh`、`tests/nas-worker-*.sh` |
| **Batch 4** | 核心功能：自动跳过动图 — 方案 B（GIF 忽略 + WebP/APNG 零依赖头检测 + 复制联动 + UI/文档同步） | `worker/imgzip-worker.ps1`、`worker/nas-worker.sh`、`src/ImgZip.App/MainWindow.xaml.cs`、`src/ImgZip.Core/MainViewModel.cs`、`README.md`、`docs/PROTOCOL.md`、`tests/` |
| **Batch 5** | P0+P1+P2 重启恢复、强关告警、多窗口配置/提示路由与内存释放（#4、#6、#9、#10、#18、#19、#21 中 `TryEnqueue`、#23） | `src/ImgZip.Core/TaskCoordinator.cs`、`src/ImgZip.Core/MainViewModel.cs`、`src/ImgZip.Core/CompressionTaskViewModel.cs`、`src/ImgZip.App/MainWindow.xaml.cs`、`tests/` |
| **Batch 6** | P1+P2 UI 清理、异步打开目录、单实例加固与收尾杂项（#11、#17、#20、#21 中 `broker.Dispose`、#22、#24） | `src/ImgZip.App/MainWindow.xaml(.cs)`、`src/ImgZip.App/App.xaml.cs`、`src/ImgZip.App/WindowReveal.cs`、`src/ImgZip.App/InstanceBroker.cs`、`src/ImgZip.App/app.manifest`、`src/ImgZip.Core/MainViewModel.cs` |

**执行顺序与收尾**：每批修复完成即更新本清单勾选并单独 `git commit`；全部 6 批完成后跑全量 `build/test.ps1`、确认 Release 构建（含 XAML 编译）通过，并按需执行 `build/windows.ps1` 打包验证。
