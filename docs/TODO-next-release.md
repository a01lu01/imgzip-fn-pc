# 下一版本统一修复待办清单

记录日期：2026-12-03
基线版本：`0.5.0`（`8a2129c`，`build/test.ps1` 74 组 C# + 5 组 NAS Bash 通过）
当前状态：**本清单只归档待办，暂未修改任何代码。**

---

## 一、用户反馈功能修复

- [ ] **自动跳过动图（方案 B）**
  - **已确认方案**：直接忽略所有 `.gif`，并对 `.webp`（检查 `RIFF....WEBP` + `VP8X` + 第 20 字节 `ANIM` 位）与 `.png`（检查首个 `IDAT` 前是否存在 `acTL` 块）做零依赖文件头检测；识别为动图的一律跳过不压缩。
  - **复制联动**：跳过项计入 `skipped`；单文件夹且勾选「复制其他文件」时自动原样复制保留，未勾选时仅跳过。
  - **界面与文档**：文件选择器移除 `.gif`，提示文案改为说明「自动跳过动图」（同步 `MainWindow.xaml.cs`、`MainViewModel.cs`、`README.md`、`docs/PROTOCOL.md`）。
  - 详见 [UI-ISSUES-0.5.0-followup.md](UI-ISSUES-0.5.0-followup.md#L705-L755)。

---

## 二、代码审查项 — P0 高危（4 项）

- [ ] **1. `cancel` / `inspect` 覆盖 `run` 进程句柄与 `WorkerPid`**
  - **位置**：`src/ImgZip.Core/WorkerClient.cs:31-39,77`
  - **问题**：`tracked` 包含 `"run" or "inspect" or "cancel"`。同一 `JobId` 发起 `cancel`/`inspect` 时会用短命控制进程顶掉 `running[jobId]` 中正在运行的 `run` 进程，并通过 `ProcessStarted` 改写 `task.WorkerPid` 与磁盘记录；退出后还会删掉 `running[jobId]`，导致关窗强杀或崩溃恢复误判任务已停、后台留下孤儿进程树。
  - **修复方向**：仅对 `request.Operation == "run"` 登记 `running` 并触发 `ProcessStarted`。

- [ ] **2. 强制关闭对 NAS 任务与无 PID `unknown` 任务误判为已停止并删记录**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:534-560`、`src/ImgZip.Core/WorkerClient.cs:102`
  - **问题**：
    - NAS 远端运行在独立 `setsid` 会话中，点 X 仅杀掉本机 `powershell.exe` / `ssh.exe` 即返回 `true`，随即写出 `cancelled`、删记录并释放名额，但远端仍在运行（违背 `docs/PROTOCOL.md` 约定）。
    - `WorkerClient.cs:102` 对 `processId <= 0` 直接返回 `true`，导致缺少 PID 的运行中或恢复任务在强关时被误当成已停止删除。
  - **修复方向**：NAS 任务强关应走远端 `cancel`（未确认停止则保留 `unknown` 与记录）；`RunDispatched && WorkerPid <= 0` 时返回 `false`（未确认）。

- [ ] **3. `TaskCoordinator.RememberProcess` 绕过 `taskGate` 并发读写，存在字典竞态与终态记录复活风险**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:31-45`
  - **问题**：`RememberProcess` 在 `ExecuteAsync` 线程无锁读取非线程安全的 `taskIndex`，并 fire-and-forget 调用 `PersistProcessAsync`。若任务极快结束，`FinalizeTaskAsync` 刚删掉记录，滞后的 `PersistProcessAsync` 可能把 `launching` 记录重新写回磁盘导致下次重启任务复活；且 `Record()` 读 `task.Failures.ToArray()` 也有跨线程集合修改隐患。
  - **修复方向**：将 `RememberProcess` 切入 `UpdateTasksAsync`（`taskGate` 内）串行执行，写盘前二次校验 `!task.TerminalConfirmed && !task.Finalized`。

- [ ] **4. 一窗一任务下的重启恢复缺陷（多条恢复任务被吞 + 单条已中断任务锁死冷启动窗口）**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:198-245`、`src/ImgZip.App/MainWindow.xaml:78-80`、`src/ImgZip.App/MainWindow.xaml.cs:283`
  - **问题**：
    - 窗口改为单任务卡片（`CurrentTask`）后，若重启存在 ≥ 2 条未结束记录，`RecoverTasksAsync` 循环调 `AttachTask(task, null)` 会不断覆盖首个窗口的 `CurrentTask`，前面任务在 UI 上失踪却仍占名额、关窗也杀不到。
    - 若重启只有 1 条已死亡（`interrupted`）记录，先被挂上 `CurrentTask` 后再被清理移出；因 `CurrentTask` 具有粘性，冷启动唯一窗口会永久锁定为只读，甚至后续无参双击图标也会触发 `RevealAll` 而无法开出新草稿。
  - **修复方向**：按 `docs/FEATURES-one-task-per-window.md` 补齐多条恢复任务的展示或按任务开窗机制；已确认死亡并自动清理的 `interrupted` 记录改为窗口 `InfoBar` 提示，不占死 `CurrentTask`。

---

## 三、代码审查项 — P1 中危（5 项）

- [ ] **5. `WorkerClient.TerminateAsync` 跨线程提前 `Dispose()` 正在被 `ExecuteAsync` 使用的 `Process`**
  - **位置**：`src/ImgZip.Core/WorkerClient.cs:29,88-99`
  - **问题**：`ExecuteAsync` 使用 `using var process` 并在退出后读取 `WaitForExitAsync` / `ExitCode`，而 `TerminateAsync` 第 99 行 `finally` 把同一 `tracked` 实例提前 `Dispose()`，存在跨线程 `ObjectDisposedException` 竞态。
  - **修复方向**：`tracked` 由 `ExecuteAsync` 的 `using` 独占释放，`TerminateAsync` 仅释放自建的 `adopted`。

- [ ] **6. NAS worker 未 `wait` 回收子进程且远端任务目录永不清理**
  - **位置**：`worker/nas-worker.sh:33,360-382`
  - **问题**：后台 `run_one &` 结束后主循环只用 `kill -0 "$pid"` 判断存活而不调用 `wait "$pid"`；僵尸进程（`Z`）对 `kill -0` 仍返回 0，有导致主循环卡死或 `cancelled()` 等满 5 秒误报 `unknown` 的风险。另外远端 `$HOME/.cache/imgzip/jobs/<jobId>` 从未清理。
  - **修复方向**：显式 `wait` 收割后台子进程，并为远端已完成/过期 `jobs/` 目录补充清理策略。

- [ ] **7. 多窗口配置覆盖两处隐患**
  - **位置**：`src/ImgZip.Core/MainViewModel.cs:206-215,356-358`
  - **问题**：
    - 每个新窗口 `InitializeAsync()` 都重读磁盘并无条件调用 `Coordinator.AdoptConfig(Config)`，可能回滚前一个窗口更新的内存配置或覆盖临时主题。
    - `SaveConnectionAsync` 合并权威配置时只保留了 `Theme` 和 `CopySkippedFiles`，漏保留 `LastEngine`，保存连接设置或导入旧配置时会把最新的 `LastEngine` 覆盖掉。
  - **修复方向**：后续窗口优先沿用协调者已加载配置（或仅首次初始化采纳磁盘配置）；`SaveConnectionAsync` 一并保留 `LastEngine`。

- [ ] **8. 多窗口 `Report()` 永远发给首个窗口（`Default`）**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:120,307,333`
  - **问题**：在窗口 B 提交重复来源时，`TryFocusDuplicate` 调用 `Report(...)` 把提示发给了窗口 A，窗口 B 无任何反馈；任意窗口启动任务成功后的 `Report("")` 也会误清窗口 A 正显示的错误提示。
  - **修复方向**：`Report` 增加目标 `Attachment? owner` 参数，按发起窗口路由。

- [ ] **9. 高级设置「并行线程」输入框被无条件覆写，实为无效控件**
  - **位置**：`src/ImgZip.App/MainWindow.xaml:65`、`src/ImgZip.Core/TaskCoordinator.cs:363-366`
  - **问题**：修改高级设置中的「并行线程」既不切 `custom` 预设，任务拿到名额时 `WaitForSlotAsync` 还会直接把 `Options.Threads` 覆写为 `cores / activePc`（PC）或 `EffectiveNasConcurrency`（NAS）。
  - **修复方向**：移除该控件（性能并发已统一收敛至「设置」对话框），或明确改为对单个 PC 任务的线程上限生效。

---

## 四、代码审查项 — P2 低危（4 项）

- [ ] **10. `ResumeTaskAsync` 仍将 `ResultSummary` 设为 `"排队等待执行"`**
  - **位置**：`src/ImgZip.Core/TaskCoordinator.cs:320`
  - **问题**：任务恢复跑起来后，卡片会同时显示「正在压缩…」与「排队等待执行」（复现问题 1b 文案矛盾）。
  - **修复方向**：改为空串 `""`。

- [ ] **11. `ClearSources()` 未清空 `fallbackNotice`**
  - **位置**：`src/ImgZip.Core/MainViewModel.cs:252-257`
  - **问题**：清空来源后，空草稿的引擎栏仍残留上一次「来源在本机，已临时切到 PC（记住的偏好是 NAS）」提示。
  - **修复方向**：在 `ClearSources()` 中清空 `fallbackNotice` 并触发属性变更通知。

- [ ] **12. `WindowReveal` P/Invoke 回调委托显式持久化**
  - **位置**：`src/ImgZip.App/WindowReveal.cs:46-52`
  - **问题**：`SetWindowSubclass` / `RemoveWindowSubclass` 直接传方法组 `Proc`；虽然静态方法组通常有编译器缓存，显式字段持有可彻底保证非托管函数指针地址一致。
  - **修复方向**：提取为 `private static readonly SubclassProc SubclassDelegate = Proc;`。

- [ ] **13. 边界加固小项**
  - `src/ImgZip.App/App.xaml.cs:155`：关闭最后一个窗口调用 `Exit()` 前未调 `broker?.Dispose()`。
  - `src/ImgZip.Core/TaskCoordinator.cs:165-180`：`UpdateTasksAsync` 应处理 `Dispatch`（如 `DispatcherQueue.TryEnqueue` 返回 `false`）在关窗临界时序下回调不执行导致 `TaskCompletionSource` 挂起的隐患。
  - `worker/imgzip-worker.ps1:263-291`：评估组批时每 150ms 轮询 `$Stage` 搬移产物与引擎执行 `--keep-dates` 写回文件时间的并发时序窗口。

---

## 五、统一修复时的验证纪律

1. 每项修复按 [TESTING.md](TESTING.md) 配套自动化检查与变异验证（记得修改/还原后刷新文件时间戳以防 MSBuild 跳过编译）。
2. 全量通过 `pwsh -NoProfile -File build/test.ps1` 及相应脚本/实机测试。
3. 所有改动完成并执行 `git commit` 后，再运行 `build/windows.ps1` 构建安装包（确保安装包版本戳指向最新提交）。
