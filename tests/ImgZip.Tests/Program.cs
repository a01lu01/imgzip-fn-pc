using System.Diagnostics;
using System.Text.Json;
using ImgZip.Core;

using var ui = new SerialTestContext();
SynchronizationContext.SetSynchronizationContext(ui);
var testRun = RunTestsAsync();
ui.Pump(testRun);
testRun.GetAwaiter().GetResult();

async Task RunTestsAsync()
{
var root = Path.GetFullPath(args.Length > 0 ? args[0] : ".");
var scratch = Path.Combine(root, "artifacts", "tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
var checks = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task WaitUntilAsync(Func<bool> condition, string message, int timeoutMs = 10000)
{
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
    while (!condition())
    {
        if (DateTime.UtcNow >= deadline) throw new TimeoutException(message);
        await Task.Delay(20);
    }
}
async Task Test(string name, Func<Task> test)
{
    await test(); checks++; Console.WriteLine($"PASS {name}");
}
await Test("config import, defaults, atomic save and theme persistence", async () =>
{
    var legacy = Path.Combine(scratch, "legacy.json");
    var original = """{"server":"192.168.1.10","user":"nas","keyPath":"C:\\密钥\\id_nas","nasHosts":["NAS"]}""";
    await File.WriteAllTextAsync(legacy, original);
    var imported = await ConfigStore.ImportAsync(legacy);
    Check(imported.Port == 22 && imported.Theme == "system" && imported.NasConcurrency == 2, "Legacy defaults changed");
    Check(new AppConfig { NasConcurrency = 0 }.Normalize().NasConcurrency == 2 && new AppConfig { NasConcurrency = 9 }.Normalize().NasConcurrency == 2, "NAS concurrency normalization failed");
    var store = new ConfigStore(Path.Combine(scratch, "config"));
    await store.SaveAsync(imported with { Theme = "dark", NasConcurrency = 3 });
    var persisted = await store.LoadAsync();
    Check(persisted.Theme == "dark" && persisted.NasConcurrency == 3, "Theme or NAS concurrency not persisted");
    Check(await File.ReadAllTextAsync(legacy) == original, "Import modified the original");
    Check(!Directory.EnumerateFiles(store.DirectoryPath, "*.tmp").Any(), "Temporary configuration leaked");
    Check(Wire.Decode<AppConfig>("""{"theme":"invalid"}""").Normalize().Theme == "system", "Invalid theme not normalized");
});
await Test("engine mode defaults to auto for legacy configs and normalizes invalid values", async () =>
{
    // 0.4.0 阶段 0：本次只引入字段与兜底，不改 SetSourcesAsync 的引擎判定逻辑。
    // 旧配置缺字段时必须等价于 auto，升级零行为变化。
    var store = new ConfigStore(Path.Combine(scratch, "engine-mode"));
    Directory.CreateDirectory(store.DirectoryPath);
    await File.WriteAllTextAsync(store.FilePath, """{"server":"192.168.1.10","user":"nas","keyPath":"C:\\key\\id_nas"}""");
    var legacy = await store.LoadAsync();
    Check(legacy.EngineMode == "auto", $"Legacy config should default to auto, got '{legacy.EngineMode}'");
    Check(legacy.LastEngine == "pc", $"Legacy config should default LastEngine to pc, got '{legacy.LastEngine}'");

    var defaults = new AppConfig();
    Check(defaults.EngineMode == "auto" && defaults.LastEngine == "pc", "AppConfig defaults changed");

    Check(Wire.Decode<AppConfig>("""{"engineMode":"bogus"}""").Normalize().EngineMode == "auto", "Invalid engine mode not normalized");
    Check(Wire.Decode<AppConfig>("""{"lastEngine":"mac"}""").Normalize().LastEngine == "pc", "Invalid last engine not normalized");
    Check(Wire.Decode<AppConfig>("""{"engineMode":null,"lastEngine":null}""").Normalize() is { EngineMode: "auto", LastEngine: "pc" }, "Null engine fields not normalized");
    Check(new AppConfig { EngineMode = "last", LastEngine = "nas" }.Normalize() is { EngineMode: "last", LastEngine: "nas" }, "Valid engine mode or last engine was dropped");
    Check(new AppConfig { EngineMode = "fixedPc" }.Normalize().EngineMode == "fixedPc", "fixedPc engine mode was dropped");

    await store.SaveAsync(new AppConfig { EngineMode = "last", LastEngine = "nas" });
    var persisted = await store.LoadAsync();
    Check(persisted is { EngineMode: "last", LastEngine: "nas" }, "Engine mode or last engine not persisted");
});
await Test("copy skipped files preference persists in config", async () =>
{
    var store = new ConfigStore(Path.Combine(scratch, "copy-preference"));
    Directory.CreateDirectory(store.DirectoryPath);
    await File.WriteAllTextAsync(store.FilePath, """{"copySkippedFiles":true}""");
    var loaded = await store.LoadAsync();
    var property = typeof(AppConfig).GetProperty("CopySkippedFiles");
    Check(property is not null, "CopySkippedFiles config property is missing");
    Check((bool)property!.GetValue(loaded)!, "CopySkippedFiles preference was not loaded");
    await store.SaveAsync(loaded);
    Check((bool)property.GetValue(await store.LoadAsync())!, "CopySkippedFiles preference was not persisted");
});
await Test("presets, parameter exclusivity and validation", () =>
{
    var custom = new CompressionOptions { Lossless = true, MaxSize = 100, NoUpscale = false };
    var preset = CompressionOptions.ForPreset("webp-share", custom);
    Check(preset.Quality == 80 && preset.Pixels == 2560 && preset.Format == "webp" && !preset.Lossless && preset.MaxSize == 0 && preset.NoUpscale, "Preset mismatch");
    Check((custom with { Quality = -1, MaxSize = -1 }).Validate() is null, "Disabled options should not be used");
    Check((preset with { Threads = 0 }).Validate() is not null, "Invalid threads accepted");
    Check((preset with { Quality = 101 }).Validate() is not null, "Invalid quality accepted");
    Check((preset with { Resize = "none", Pixels = 0 }).Validate() is null, "No-resize rejected");
    Check((preset with { Format = "unknown" }).Validate() is not null, "Unknown format accepted");
    return Task.CompletedTask;
});
await Test("protocol rejects wrong identity, version, counters and malformed JSON", () =>
{
    var id = Guid.NewGuid().ToString("N");
    foreach (var invalid in new[] { "bad-json", Wire.Encode(new WorkerEvent { JobId = "wrong", Type = "phase" }), Wire.Encode(new WorkerEvent { Version = 2, JobId = id, Type = "phase" }), Wire.Encode(new WorkerEvent { JobId = id, Type = "file", Total = 1, Completed = 2 }) })
    {
        var rejected = false;
        try { WorkerEvent.Parse(invalid, id); } catch (Exception ex) when (ex is JsonException or InvalidDataException) { rejected = true; }
        Check(rejected, "Bad protocol accepted");
    }
    var valid = WorkerEvent.Parse(Wire.Encode(new WorkerEvent { JobId = id, Type = "finished", State = "partial", Total = 3, Completed = 3, Succeeded = 2, Failed = 1, BeforeBytes = 100, AfterBytes = 120 }), id);
    Check(Display.Summary(valid).Contains("增加"), "Larger output reported as savings");
    return Task.CompletedTask;
});
await Test("unknown task retained; draft stays editable; inspection recovers", async () =>
{
    var mock = new FakeWorker();
    var store = new ConfigStore(Path.Combine(scratch, "vm"));
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();
    var path = Path.Combine(scratch, "vm-image.jpg"); await File.WriteAllTextAsync(path, "image");
    await vm.SetSourcesAsync([path]);
    await vm.StartAsync();
    Check(vm.IsUnknown && vm.CurrentTask?.IsUnknown == true, "Unknown task was not retained");
    Check(Directory.GetFiles(Path.Combine(store.DirectoryPath, "tasks"), "*.json").Length == 1, "Unresolved task record missing");
    // 任务已承办：草稿区仍显示可读信息，但不再可编辑——窗口一窗一任务，改了也不会生效。
    Check(!vm.CanEdit && vm.ShowDraft, "Draft should be visible but frozen while a task is unresolved");
    vm.ClearSources(); Check(vm.SourcePath == path, "Draft changed while a task was unresolved");
    await vm.InspectAsync(); Check(vm.State == "succeeded" && vm.CurrentTask is { IsUnknown: false }, "Inspection did not recover");
    Check(!File.Exists(Path.Combine(store.DirectoryPath, "active-job.json")), "Confirmed task marker retained");
    var jobId = mock.JobId;
    vm.Apply(new WorkerEvent { JobId = jobId, Type = "finished", State = "unknown" });
    Check(vm.State == "succeeded", "Late unknown replaced confirmed success");
    // 终结后草稿区仍然可见（窗口活多久就显示多久），但依旧不可编辑、也不能再启动。
    Check(vm.ShowDraft && !vm.ShowDraftHint && !vm.CanEdit && !vm.ShowStartButton,
        "Draft did not stay visible and read-only after the task was confirmed");
    mock.PauseRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = new MainViewModel(mock, store, "unused", null, null, vm.Coordinator);
    await second.InitializeAsync();
    await second.SetSourcesAsync([path]);
    await second.SetSourcesAsync([Path.Combine(scratch, "replacement.jpg")]);
    Check(second.SourcePath.EndsWith("replacement.jpg"), "Draft should accept new sources before its task starts");
    var running = second.StartAsync();
    await second.SetSourcesAsync([path]);
    Check(second.SourcePath.EndsWith("replacement.jpg"), "Draft changed while its task ran");
    mock.PauseRun.SetResult(); await running;
});

await Test("PC concurrency respects configured limit and queues the rest", async () =>
{
    var mock = new FakeWorker { HoldRuns = true, RunState = "succeeded" };
    var store = new ConfigStore(Path.Combine(scratch, "mt"));
    await store.SaveAsync(new AppConfig { PcConcurrency = 2 });
    var first = new MainViewModel(mock, store, "unused");
    await first.InitializeAsync();
    var windows = new List<MainViewModel> { first };
    for (var i = 1; i < 3; i++)
    {
        var window = new MainViewModel(mock, store, "unused", null, null, first.Coordinator);
        await window.InitializeAsync();
        windows.Add(window);
    }
    var runs = new List<Task>();
    for (var i = 0; i < 3; i++)
    {
        var source = Path.Combine(scratch, $"mt{i}.jpg"); await File.WriteAllTextAsync(source, "image");
        await windows[i].SetSourcesAsync([source]);
        runs.Add(windows[i].StartAsync());
    }
    await WaitUntilAsync(() => mock.MaxActiveRuns == 2 && windows.Count(w => w.CurrentTask?.IsQueued == true) == 1,
        $"PC concurrency limit not reached: active={mock.ActiveRuns}, max={mock.MaxActiveRuns}");
    Check(mock.MaxActiveRuns == 2, $"PC concurrency limit not respected: {mock.MaxActiveRuns}");
    Check(windows.Count(w => w.CurrentTask?.IsQueued == true) == 1, "Excess PC task should stay queued");
    mock.ReleaseRuns();
    await Task.WhenAll(runs);
});

await Test("NAS tasks serialize; PC tasks may run alongside", async () =>
{
    var mock = new FakeWorker { HoldRuns = true, RunState = "succeeded" };
    var store = new ConfigStore(Path.Combine(scratch, "mt-nas"));
    await store.SaveAsync(new AppConfig { PcConcurrency = 2 });
    var disk = new TaskStore(store.DirectoryPath);
    foreach (var source in new[] { @"\\nas.local\photos\a.jpg", @"\\nas.local\photos\b.jpg" })
        await disk.SaveAsync(new TaskRecord { Request = new() { Engine = "nas", Sources = [source], StateDirectory = store.DirectoryPath } });
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();
    Check(vm.Coordinator.Tasks.All(t => t.CanResume), "Recovered queue must wait for user");
    var runs = vm.Coordinator.Tasks.ToArray().Select(vm.ResumeTaskAsync).ToList();
    var pc = new MainViewModel(mock, store, "unused", null, disk, vm.Coordinator);
    await pc.InitializeAsync();
    await pc.SetSourcesAsync([Path.Combine(scratch, "alongside.jpg")]);
    runs.Add(pc.StartAsync());
    await WaitUntilAsync(() => mock.MaxActiveNas == 1 && mock.ActiveRuns == 2,
        $"PC/NAS concurrency not reached: maxNas={mock.MaxActiveNas}, active={mock.ActiveRuns}, requests={mock.RunRequests.Count}");
    Check(mock.MaxActiveNas == 1 && mock.RunRequests.Count(r => r.Engine == "nas") == 1, "NAS test must start exactly one task before release");
    Check(mock.ActiveRuns == 2, "PC should run alongside NAS");
    mock.ReleaseRuns();
    await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(10));
    Check(mock.RunRequests.Count(r => r.Engine == "nas") == 2, "Both NAS requests must actually execute");
});

await Test("NAS engine concurrency comes from NAS setting and detected core cap", async () =>
{
    var mock = new FakeWorker { HoldRuns = true, RunState = "succeeded", NasCores = 2, NasMemoryMb = 2048 };
    var store = new ConfigStore(Path.Combine(scratch, "nas-limit"));
    await store.SaveAsync(new AppConfig { PcConcurrency = 3, NasConcurrency = 4, Server = "nas.local", User = "nas", KeyPath = "C:\\key", NasHosts = ["nas.local"] });
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();
    await vm.SetSourcesAsync([@"\\nas.local\photos\shot.jpg"]);
    Check(vm.EffectiveNasConcurrency == 2, $"NAS setting not clamped to detected cores: {vm.EffectiveNasConcurrency}");
    var run = vm.StartAsync();
    await WaitUntilAsync(() => mock.RunRequests.Count == 1, "NAS task did not start");
    Check(mock.RunRequests[0].Options.Threads == 2 && mock.RunRequests[0].Options.Threads != Environment.ProcessorCount,
        $"NAS task inherited PC concurrency: {mock.RunRequests[0].Options.Threads}");
    mock.ReleaseRuns();
    await run;
});

await Test("NAS concurrency setting does not change PC task thread allocation", async () =>
{
    var mock = new FakeWorker { HoldRuns = true, RunState = "succeeded" };
    var store = new ConfigStore(Path.Combine(scratch, "pc-independent"));
    await store.SaveAsync(new AppConfig { PcConcurrency = 2, NasConcurrency = 1 });
    var first = new MainViewModel(mock, store, "unused");
    await first.InitializeAsync();
    var second = new MainViewModel(mock, store, "unused", null, null, first.Coordinator);
    await second.InitializeAsync();
    var windows = new[] { first, second };
    var runs = new List<Task>();
    for (var i = 0; i < 2; i++)
    {
        var source = Path.Combine(scratch, $"pc-independent-{i}.jpg");
        await File.WriteAllTextAsync(source, "image");
        await windows[i].SetSourcesAsync([source]);
        runs.Add(windows[i].StartAsync());
    }
    await WaitUntilAsync(() => mock.RunRequests.Count == 2, "Both PC tasks did not start");
    var expectedFirst = Math.Max(1, Environment.ProcessorCount);
    var expectedSecond = Math.Max(1, Environment.ProcessorCount / 2);
    var threads = mock.RunRequests.Select(r => r.Options.Threads).OrderByDescending(value => value).ToArray();
    Check(first.EffectivePcConcurrency == 2 && threads.SequenceEqual([expectedFirst, expectedSecond]),
        $"PC thread allocation changed with NAS setting: {string.Join(",", threads)}");
    mock.ReleaseRuns();
    await Task.WhenAll(runs);
});

await Test("copy preference applies to folders but not file sources", async () =>
{
    var mock = new FakeWorker { HoldRuns = true, RunState = "succeeded" };
    var store = new ConfigStore(Path.Combine(scratch, "copy-source"));
    await store.SaveAsync(new AppConfig { CopySkippedFiles = true });
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();
    var folder = Path.Combine(scratch, "copy-source-folder");
    Directory.CreateDirectory(folder);
    await vm.SetSourcesAsync([folder]);
    var folderRun = vm.StartAsync();
    await WaitUntilAsync(() => mock.RunRequests.Count == 1, "Folder task did not start");
    Check(mock.RunRequests[0].Options.CopySkippedFiles, "Folder task did not apply copy preference");
    mock.ReleaseRuns();
    await folderRun;

    var replacement = Path.Combine(scratch, "copy-source-image.jpg");
    await File.WriteAllTextAsync(replacement, "image");
    // 一窗一任务：第二个来源要由另一个窗口承接，同一窗口承办后草稿已冻结。
    var fileWindow = new MainViewModel(mock, store, "unused", null, null, vm.Coordinator);
    await fileWindow.InitializeAsync();
    await fileWindow.SetSourcesAsync([replacement]);
    var fileRun = fileWindow.StartAsync();
    await WaitUntilAsync(() => mock.RunRequests.Count == 2, "File task did not start");
    Check(!mock.RunRequests[1].Options.CopySkippedFiles, "File task incorrectly enabled folder-only copy option");
    mock.ReleaseRuns();
    await fileRun;
});

await Test("saving connection settings preserves copy preference", async () =>
{
    var mock = new FakeWorker();
    var store = new ConfigStore(Path.Combine(scratch, "copy-connection"));
    await store.SaveAsync(new AppConfig { CopySkippedFiles = true });
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();
    await vm.SaveConnectionAsync(new AppConfig { Server = "nas.local", User = "nas", KeyPath = "C:\\key", NasHosts = ["nas.local"] });
    Check((await store.LoadAsync()).CopySkippedFiles, "Saving connection settings reset copy preference");
});

await Test("copy events update task progress and failures", () =>
{
    var task = new CompressionTaskViewModel(new() { Engine = "pc", Sources = ["folder"] }, 0);
    task.Apply(new WorkerEvent { JobId = task.JobId, Type = "manifest", Total = 1, CopyTotal = 2 });
    task.Apply(new WorkerEvent { JobId = task.JobId, Type = "copy", State = "copied", CopyTotal = 2, CopyCompleted = 1, Copied = 1, CopiedBytes = 1024, Path = "a.mov" });
    var property = typeof(CompressionTaskViewModel).GetProperty("CopyProgressText");
    Check(property is not null, "CopyProgressText property is missing");
    Check(((string)property!.GetValue(task)!).Contains("1 / 2") && ((string)property.GetValue(task)!).Contains("1.0 KB"), "Copy progress text incorrect");
    task.Apply(new WorkerEvent { JobId = task.JobId, Type = "copy", State = "failed", CopyTotal = 2, CopyCompleted = 2, Copied = 1, CopyFailed = 1, CopiedBytes = 1024, Path = "b.mov", Message = "locked" });
    Check(task.HasFailures && task.Failures.Single().Contains("复制失败") && task.Failures.Single().Contains("locked"), "Copy failure was not surfaced");
    return Task.CompletedTask;
});
await Test("a running task carries no result summary yet", () =>
{
    // 结果摘要只在终态有意义。默认值若是「排队等待执行」，任务跑起来之后卡片会
    // 一边写「正在压缩…」一边写「排队等待执行」，自相矛盾。
    var task = new CompressionTaskViewModel(new() { Engine = "pc", Sources = ["folder"] }, 0);
    Check(!task.HasResultSummary && task.ResultSummary.Length == 0, "Fresh task should not claim a result yet");
    task.Apply(new WorkerEvent { JobId = task.JobId, Type = "manifest", Total = 2 });
    Check(!task.HasResultSummary, "Running task should not carry a result summary");
    task.Apply(new WorkerEvent { JobId = task.JobId, Type = "finished", State = "succeeded", Total = 2, Completed = 2, Succeeded = 2 });
    Check(task.HasResultSummary, "Finished task should carry a result summary");
    return Task.CompletedTask;
});
await Test("dry run summary reports planned copied files", () =>
{
    var summary = Display.Summary(new WorkerEvent { Type = "finished", State = "dryRun", DryRun = true, Total = 2, CopyTotal = 3, Skipped = 3 });
    Check(summary.Contains("其他文件 3"), summary);
    return Task.CompletedTask;
});

await Test("successful task record is cleaned up and removed from the list", async () =>
{
    var mock = new FakeWorker { RunState = "succeeded" };
    var store = new ConfigStore(Path.Combine(scratch, "cleanup"));
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();
    var source = Path.Combine(scratch, "cleanup.jpg"); await File.WriteAllTextAsync(source, "image");
    await vm.SetSourcesAsync([source]);
    await vm.StartAsync();
    Check(vm.Coordinator.Tasks.Count == 0 && vm.CurrentTask is { State: "succeeded" },
        "Successful task was not removed from the pool");
    Check(!Directory.EnumerateFiles(Path.Combine(store.DirectoryPath, "tasks"), "*.json").Any(), "Task record should be deleted");
});

await Test("engine picker honours mode and eligibility", () =>
{
    // 阶段 6：PickEngine 把「模式决定的候选」和「来源资格」分开，资格是硬约束。
    // auto
    Check(MainViewModel.PickEngine("auto", true, "pc") == 1, "auto should pick NAS for eligible source");
    Check(MainViewModel.PickEngine("auto", false, "nas") == 0, "auto should pick PC for local source");
    // fixedPc
    Check(MainViewModel.PickEngine("fixedPc", true, "nas") == 0, "fixedPc should ignore eligibility and preference");
    // last
    Check(MainViewModel.PickEngine("last", true, "nas") == 1, "last should reuse the remembered NAS");
    Check(MainViewModel.PickEngine("last", true, "pc") == 0, "last should reuse the remembered PC");
    Check(MainViewModel.PickEngine("last", false, "nas") == 0, "last should fall back when NAS is not eligible");
    // 未知模式按 auto 处理
    Check(MainViewModel.PickEngine("garbage", true, "pc") == 1, "unknown mode should behave like auto");
    Check(MainViewModel.PickEngine("garbage", false, "nas") == 0, "unknown mode should behave like auto");
    // eligibility 是硬约束：fixedPc 之外，任何模式下 NAS 不可达都不能选 NAS
    Check(MainViewModel.PickEngine("last", false, "pc") == 0, "ineligible source should never select NAS");
    return Task.CompletedTask;
});

await RecallTests.RunAsync(Test);

await LifecycleTests.RunAsync(scratch, Test);

var shell = Environment.GetEnvironmentVariable("IMGZIP_TEST_PWSH") ?? (OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe") : Path.Combine(root, ".tools/pwsh/pwsh"));
if (!File.Exists(shell)) throw new Exception("PowerShell test runtime missing: " + shell);
var engineDirectory = Path.Combine(root, "tests/ImgZip.FakeEngine/bin/Release/net10.0");
string engine;
if (OperatingSystem.IsWindows()) engine = Path.Combine(engineDirectory, "ImgZip.FakeEngine.exe");
else
{
    engine = Path.Combine(scratch, "fake-engine");
    string Sh(string value) => "'" + value.Replace("'", "'\\''") + "'";
    await File.WriteAllTextAsync(engine, $"#!/bin/sh\nexec {Sh(Path.Combine(root, ".tools/dotnet/dotnet"))} {Sh(Path.Combine(engineDirectory, "ImgZip.FakeEngine.dll"))} \"$@\"\n");
    File.SetUnixFileMode(engine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}
var client = new WorkerClient(shell, Path.Combine(root, "worker/imgzip-worker.ps1"));
WorkerRequest Request(string[] paths, CompressionOptions? options = null) => new()
{
    Sources = paths, Options = options ?? new(), EnginePath = engine,
    StateDirectory = Path.Combine(scratch, "worker-state")
};
async Task<List<WorkerEvent>> Execute(WorkerRequest request)
{
    var events = new List<WorkerEvent>(); await client.ExecuteAsync(request, events.Add);
    return events;
}
async Task<string> Folder(string name, params string[] files)
{
    var directory = Path.Combine(scratch, name); Directory.CreateDirectory(directory);
    foreach (var file in files)
    {
        var path = Path.Combine(directory, file); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)65, 100).ToArray());
    }
    return directory;
}
await Test("real PowerShell worker: dry run creates no output or engine result", async () =>
{
    var source = await Folder("dry", "good.jpg", "sub/nested.png", "note.txt");
    var events = await Execute(Request([source], new() { DryRun = true, Recurse = false }));
    var last = events.Last(); Check(last.State == "dryRun" && last.Total == 1 && last.Skipped == 1, Wire.Encode(last));
    Check(!Directory.Exists(source + "_compressed"), "Dry run created output");
    events = await Execute(Request([source], new() { DryRun = true, Recurse = true }));
    Check(events.Last().Total == 2, "Recursive manifest failed");
});
await Test("real PowerShell worker: copies skipped regular files after compression", async () =>
{
    var source = await Folder("copy-other", "good.jpg", "note.txt", "sub/nested.txt");
    var options = Wire.Decode<CompressionOptions>("""{"format":"jpeg","quality":90,"resize":"none","pixels":0,"copySkippedFiles":true}""");
    var events = await Execute(Request([source], options));
    var last = events.Last();
    Check(last.State == "succeeded", Wire.Encode(last));
    Check(File.Exists(Path.Combine(last.Output, "note.txt")), "Skipped file was not copied");
    Check(!File.Exists(Path.Combine(last.Output, "sub/nested.txt")), "Non-recursive copy entered a subdirectory");
});
await Test("real PowerShell worker: recursive copy preserves directories and reports progress", async () =>
{
    var source = await Folder("copy-recursive", "good.jpg", "note.txt", "sub/nested.txt");
    var events = await Execute(Request([source], new() { CopySkippedFiles = true, Recurse = true, Format = "jpeg", Resize = "none", Pixels = 0 }));
    var last = events.Last();
    var copies = events.Where(e => e.Type == "copy").ToArray();
    Check(last.State == "succeeded" && copies.Length == 2, Wire.Encode(last));
    Check(File.Exists(Path.Combine(last.Output, "note.txt")) && File.Exists(Path.Combine(last.Output, "sub/nested.txt")), "Recursive copied files missing");
    var total = typeof(WorkerEvent).GetProperty("CopyTotal");
    var completed = typeof(WorkerEvent).GetProperty("CopyCompleted");
    var copied = typeof(WorkerEvent).GetProperty("Copied");
    var failed = typeof(WorkerEvent).GetProperty("CopyFailed");
    Check(total is not null && completed is not null && copied is not null && failed is not null, "Copy progress protocol fields are missing");
    Check((int)total!.GetValue(last)! == 2 && (int)completed!.GetValue(last)! == 2 && (int)copied!.GetValue(last)! == 2 && (int)failed!.GetValue(last)! == 0, "Copy progress counters incorrect");
});
await Test("real PowerShell worker: copy-only folder preserves ordinary hidden files", async () =>
{
    var source = await Folder("copy-only", "Thumbs.db", ".hidden.txt", "video.mov");
    var events = await Execute(Request([source], new() { CopySkippedFiles = true }));
    var last = events.Last();
    Check(last.State == "succeeded" && last.Total == 0 && last.CopyTotal == 3 && last.Copied == 3, Wire.Encode(last));
    Check(File.Exists(Path.Combine(last.Output, "Thumbs.db")) && File.Exists(Path.Combine(last.Output, ".hidden.txt")) && File.Exists(Path.Combine(last.Output, "video.mov")), "Copy-only output incomplete");
});
await Test("real PowerShell worker: copy failure makes a partial archive", async () =>
{
    if (!OperatingSystem.IsWindows()) return;
    var source = await Folder("copy-fail", "good.jpg", "open.raw", "locked.raw");
    var openSource = Path.Combine(source, "open.raw");
    var expectedTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(openSource, expectedTime);
    using var locked = new FileStream(Path.Combine(source, "locked.raw"), FileMode.Open, FileAccess.Read, FileShare.None);
    var events = await Execute(Request([source], new() { CopySkippedFiles = true }));
    var last = events.Last();
    Check(last.State == "partial" && last.CopyTotal == 2 && last.Copied == 1 && last.CopyFailed == 1, Wire.Encode(last));
    Check(File.Exists(Path.Combine(last.Output, "open.raw")), "Successful copy was removed");
    Check(File.GetLastWriteTimeUtc(Path.Combine(last.Output, "open.raw")) == expectedTime, "Copied timestamp was not preserved");
    Check(events.Any(e => e.Type == "copy" && e.State == "failed" && e.Path.EndsWith("locked.raw")), "Copy failure event missing");
});
await Test("real PowerShell worker: copies ReadOnly skipped files and preserves timestamp and attribute", async () =>
{
    if (!OperatingSystem.IsWindows()) return;
    var source = await Folder("copy-readonly", "note.txt");
    var notePath = Path.Combine(source, "note.txt");
    var expectedTime = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(notePath, expectedTime);
    File.SetAttributes(notePath, FileAttributes.ReadOnly);
    string? targetPath = null;
    try
    {
        var events = await Execute(Request([source], new() { CopySkippedFiles = true }));
        var last = events.Last();
        Check(last.State == "succeeded" && last.CopyTotal == 1 && last.Copied == 1 && last.CopyFailed == 0, Wire.Encode(last));
        targetPath = Path.Combine(last.Output, "note.txt");
        Check(File.Exists(targetPath), "ReadOnly skipped file was not copied");
        Check(File.GetLastWriteTimeUtc(targetPath) == expectedTime, "ReadOnly copied timestamp was not preserved");
        Check((File.GetAttributes(targetPath) & FileAttributes.ReadOnly) != 0, "ReadOnly attribute was not preserved on target");
    }
    finally
    {
        if (File.Exists(notePath)) File.SetAttributes(notePath, FileAttributes.Normal);
        if (targetPath is not null && File.Exists(targetPath)) File.SetAttributes(targetPath, FileAttributes.Normal);
    }
});
await Test("real PowerShell worker: preserves full error detail after arrow in failure events", async () =>
{
    var source = await Folder("error-detail", "fail.jpg");
    var events = await Execute(Request([source]));
    var failed = events.Single(e => e.Type == "file" && e.State == "failed");
    Check(failed.Message.Contains("-> Decoder failure fixture", StringComparison.Ordinal), $"Error reason after arrow was truncated: '{failed.Message}'");
});
byte[] MakeWebpFixture(byte vp8xFlags)
{
    var bytes = new byte[30];
    System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
    BitConverter.GetBytes(22u).CopyTo(bytes, 4);
    System.Text.Encoding.ASCII.GetBytes("WEBP").CopyTo(bytes, 8);
    System.Text.Encoding.ASCII.GetBytes("VP8X").CopyTo(bytes, 12);
    BitConverter.GetBytes(10u).CopyTo(bytes, 16);
    bytes[20] = vp8xFlags;
    return bytes;
}
byte[] MakePngChunk(string type, byte[] data)
{
    var chunk = new byte[8 + data.Length + 4];
    var len = (uint)data.Length;
    chunk[0] = (byte)(len >> 24); chunk[1] = (byte)(len >> 16); chunk[2] = (byte)(len >> 8); chunk[3] = (byte)len;
    System.Text.Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
    data.CopyTo(chunk, 8);
    return chunk;
}
byte[] MakePngFixture(bool animated)
{
    byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    var chunks = new List<byte[]> { sig, MakePngChunk("IHDR", new byte[13]) };
    if (animated) chunks.Add(MakePngChunk("acTL", new byte[8]));
    chunks.Add(MakePngChunk("IDAT", [1, 2, 3, 4]));
    chunks.Add(MakePngChunk("IEND", []));
    return chunks.SelectMany(c => c).ToArray();
}
async Task<string> MakeAnimatedFixtureFolder(string name)
{
    var dir = Path.Combine(scratch, name);
    Directory.CreateDirectory(dir);
    await File.WriteAllBytesAsync(Path.Combine(dir, "anim.gif"), System.Text.Encoding.ASCII.GetBytes("GIF89a0123456789012345"));
    await File.WriteAllBytesAsync(Path.Combine(dir, "anim.webp"), MakeWebpFixture(0x02));
    await File.WriteAllBytesAsync(Path.Combine(dir, "static.webp"), MakeWebpFixture(0x00));
    await File.WriteAllBytesAsync(Path.Combine(dir, "anim.png"), MakePngFixture(true));
    await File.WriteAllBytesAsync(Path.Combine(dir, "static.png"), MakePngFixture(false));
    return dir;
}
await Test("real PowerShell worker: skips GIF, animated WebP, and APNG while compressing static images", async () =>
{
    var source = await MakeAnimatedFixtureFolder("anim-skip");
    var events = await Execute(Request([source], new() { Format = "keep", CopySkippedFiles = false }));
    var last = events.Last();
    Check(last.State == "succeeded" && last.Total == 2 && last.Succeeded == 2 && last.Skipped == 3, Wire.Encode(last));
    var names = Directory.GetFiles(last.Output).Select(Path.GetFileName).Order().ToArray();
    Check(names.SequenceEqual(["static.png", "static.webp"]), $"Unexpected outputs: {string.Join(",", names)}");
});
await Test("real PowerShell worker: copies skipped animated images verbatim when CopySkippedFiles is enabled", async () =>
{
    var source = await MakeAnimatedFixtureFolder("anim-copy");
    var events = await Execute(Request([source], new() { Format = "keep", CopySkippedFiles = true }));
    var last = events.Last();
    Check(last.State == "succeeded" && last.Total == 2 && last.Succeeded == 2 && last.CopyTotal == 3 && last.Copied == 3, Wire.Encode(last));
    foreach (var anim in new[] { "anim.gif", "anim.webp", "anim.png" })
    {
        var srcBytes = await File.ReadAllBytesAsync(Path.Combine(source, anim));
        var dstBytes = await File.ReadAllBytesAsync(Path.Combine(last.Output, anim));
        Check(srcBytes.SequenceEqual(dstBytes), $"Animated image was altered instead of copied verbatim: {anim}");
    }
});
await Test("real PowerShell worker: detects real image format by magic header for --format and disguised animations", async () =>
{
    var dir = Path.Combine(scratch, "magic-header");
    Directory.CreateDirectory(dir);
    byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01];
    var pngBytes = MakePngFixture(false);
    var apngBytes = MakePngFixture(true);
    var animWebpBytes = MakeWebpFixture(0x02);
    var gifBytes = System.Text.Encoding.ASCII.GetBytes("GIF89a0123456789012345");
    await File.WriteAllBytesAsync(Path.Combine(dir, "fake-png.jpg"), pngBytes);
    await File.WriteAllBytesAsync(Path.Combine(dir, "fake-jpeg.png"), jpegBytes);
    await File.WriteAllBytesAsync(Path.Combine(dir, "fake-gif.jpg"), gifBytes);
    await File.WriteAllBytesAsync(Path.Combine(dir, "fake-apng.jpg"), apngBytes);
    await File.WriteAllBytesAsync(Path.Combine(dir, "fake-animwebp.jpg"), animWebpBytes);

    var events = await Execute(Request([dir], new() { Format = "jpeg", CopySkippedFiles = true }));
    var last = events.Last();
    Check(last.State == "succeeded" && last.Total == 2 && last.Succeeded == 2 && last.Skipped == 3 && last.CopyTotal == 3 && last.Copied == 3, Wire.Encode(last));
    var fakePngOut = await File.ReadAllBytesAsync(Path.Combine(last.Output, "fake-png.jpg"));
    Check(fakePngOut.Length >= 3 && fakePngOut[0] == 0xFF && fakePngOut[1] == 0xD8 && fakePngOut[2] == 0xFF,
        "Disguised PNG with .jpg extension was not passed --format jpeg");
    Check(File.Exists(Path.Combine(last.Output, "fake-jpeg.jpg")),
        "Disguised JPEG with .png extension did not succeed without --format jpeg");
    foreach (var disguised in new[] { "fake-gif.jpg", "fake-apng.jpg", "fake-animwebp.jpg" })
    {
        var srcBytes = await File.ReadAllBytesAsync(Path.Combine(dir, disguised));
        var dstBytes = await File.ReadAllBytesAsync(Path.Combine(last.Output, disguised));
        Check(srcBytes.SequenceEqual(dstBytes), $"Disguised animated image was not copied verbatim: {disguised}");
    }
});
await Test("real worker: Unicode, spaces, special characters and same-format handling", async () =>
{
    var special = OperatingSystem.IsWindows() ? "旅途 ' $ & 한글.jpg" : "旅途 ' \" $ & 한글.jpg";
    var source = await Folder("unicode", special);
    var events = await Execute(Request([source])); var last = events.Last();
    Check(last.State == "succeeded" && last.Succeeded == 1 && last.BeforeBytes == 100 && last.AfterBytes == 50, Wire.Encode(last));
    Check(new FileInfo(Path.Combine(source, special)).Length == 100, "Original image modified");
});
await Test("real worker: existing output, conversion collisions and partial failure accounting", async () =>
{
    var source = await Folder("mixed", "same.jpg", "SAME.png", "fail.jpg", "empty.jpg");
    Directory.CreateDirectory(source + "_compressed"); await File.WriteAllBytesAsync(Path.Combine(source + "_compressed", "old.jpg"), new byte[4000]);
    var events = await Execute(Request([source])); var last = events.Last();
    Check(last.State == "partial" && last.Succeeded == 2 && last.Failed == 2, Wire.Encode(last));
    Check(last.BeforeBytes == 200 && last.AfterBytes == 100, "Old files or failed sources counted");
    Check(last.Output.EndsWith("_compressed_2"), "Existing output reused");
    Check(Directory.GetFiles(last.Output).Length == 2, "Conversion collision overwrote output");
    Check(Directory.GetFiles(last.Output).Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2, "Case-equivalent output names were not disambiguated");
    Check(!Directory.EnumerateDirectories(last.Output, ".imgzip-*").Any(), "Staging directory retained");
});
await Test("real worker: lossless omits incompatible arguments and recursion preserves directories", async () =>
{
    var source = await Folder("recursive", "one.png", "sub/two.webp");
    var events = await Execute(Request([source], new() { Format = "keep", Resize = "none", Pixels = 0, Lossless = true, Quality = -1, MaxSize = -1, Recurse = true }));
    var last = events.Last(); Check(last.State == "succeeded" && last.Succeeded == 2, Wire.Encode(last));
    Check(File.Exists(Path.Combine(last.Output, "sub/two.webp")), "Directory structure lost");
});
await Test("real worker: cancellation confirms child exit and preserves a durable terminal record", async () =>
{
    var source = await Folder("cancel", "slow.jpg");
    var request = Request([source]);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var events = new List<WorkerEvent>();
    var run = client.ExecuteAsync(request, e => { events.Add(e); if (e.Type == "manifest") started.TrySetResult(); });
    await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await Task.Delay(800);
    var cancellation = await Execute(request with { Operation = "cancel" });
    Check(cancellation.Any(e => e.Type == "cancelRequested"), "No cancellation request acknowledgement");
    await run.WaitAsync(TimeSpan.FromSeconds(15));
    Check(events.Last().State == "cancelled", Wire.Encode(events.Last()));
    var inspected = await Execute(request with { Operation = "inspect" });
    Check(inspected.Last().State == "cancelled", "Durable status lost");
    if (Directory.Exists(events.Last().Output)) Check(!Directory.EnumerateFiles(events.Last().Output, "*", SearchOption.AllDirectories).Any(), "Cancelled partial output published");
});
await Test("NAS transport fixture: escaped paths, output mapping and connection/engine distinction", async () =>
{
    var key = Path.Combine(scratch, "private-key-reference"); await File.WriteAllTextAsync(key, "fixture, not a key");
    var request = Request([@"\\NAS\photos\trip\旅途 ' $ & 한글.jpg"]) with
    {
        Engine = "nas", SshPath = engine,
        Config = new() { Server = "NAS", User = "nas", KeyPath = key, Port = 2222, NasHosts = ["NAS"] }
    };
    var events = await Execute(request); var last = events.Last();
    Check(last.State == "succeeded", Wire.Encode(last));
    Check(events.Single(e => e.Type == "file").Path == "/vol1/photo/trip/旅途 ' $ & 한글.jpg", "Remote path was corrupted");
    Check(last.OpenOutput == @"\\NAS\photos\trip_compressed", "NAS result was not mapped back to UNC: " + last.OpenOutput);
    var probe = await Execute(request with { Operation = "probe", Config = request.Config with { Server = "missing" } });
    Check(probe.Last().Connected && !probe.Last().NasAvailable, "Connection and engine readiness conflated");
});
await Test("NAS transport fixture: auth and unreachable errors are distinguished", async () =>
{
    var key = Path.Combine(scratch, "private-key-reference");
    var request = Request([@"\\NAS\photos\trip\probe.jpg"]) with
    {
        Engine = "nas", SshPath = engine,
        Config = new() { Server = "NAS", User = "nas", KeyPath = key, Port = 2222, NasHosts = ["NAS"] }
    };
    var auth = await Execute(request with { Operation = "probe", Config = request.Config with { Server = "authfail" } });
    Check(auth.Last().State == "failed" && auth.Last().Message.Contains("NAS 认证失败"), Wire.Encode(auth.Last()));
    var offline = await Execute(request with { Operation = "probe", Config = request.Config with { Server = "offline" } });
    Check(offline.Last().State == "failed" && offline.Last().Message.Contains("NAS 不可达"), Wire.Encode(offline.Last()));
});
await Test("NAS transport fixture: disconnect and unconfirmed cancel remain unknown; inspection recovers", async () =>
{
    var key = Path.Combine(scratch, "private-key-reference");
    var request = Request([@"\\NAS\photos\trip\disconnect.jpg"]) with
    {
        Engine = "nas", SshPath = engine,
        Config = new() { Server = "NAS", User = "nas", KeyPath = key, NasHosts = ["NAS"] }
    };
    var events = await Execute(request); Check(events.Last().State == "unknown", "Disconnect falsely completed the job");
    var cancelled = await Execute(request with { Operation = "cancel" }); Check(cancelled.Last().State == "unknown", "Unconfirmed cancel falsely acknowledged");
    var recovered = await Execute(request with { Operation = "inspect" }); Check(recovered.Last().State == "succeeded", "Inspection could not recover");
});
await Test("client detects malformed and interrupted worker streams", async () =>
{
    var script = Path.Combine(scratch, "bad-worker.ps1");
    await File.WriteAllTextAsync(script, "[Console]::In.ReadLine() > $null; [Console]::Out.WriteLine('not-json')");
    var broken = new WorkerClient(shell, script);
    var rejected = false;
    try { await broken.ExecuteAsync(Request([]), _ => { }); } catch (InvalidDataException) { rejected = true; }
    Check(rejected, "Malformed stream accepted");
    await File.WriteAllTextAsync(script, "[Console]::In.ReadLine() > $null; exit 0");
    rejected = false;
    try { await broken.ExecuteAsync(Request([]), _ => { }); } catch (IOException) { rejected = true; }
    Check(rejected, "Silent exit accepted as completion");
    await File.WriteAllTextAsync(script, "$r=[Console]::In.ReadLine() | ConvertFrom-Json; @{version=1;jobId=$r.jobId;type='finished';state='succeeded'} | ConvertTo-Json -Compress; [Console]::Out.WriteLine('not-json')");
    var receivedFinal = false; rejected = false;
    try { await broken.ExecuteAsync(Request([]), e => receivedFinal |= e.Type == "finished"); } catch (InvalidDataException) { rejected = true; }
    Check(rejected && !receivedFinal, "Success delivered before the entire stream was validated");
});
await Test("cancel and inspect do not overwrite tracked run process", async () =>
{
    var source = await Folder("track-run-only", "slow.jpg");
    var request = Request([source]);
    var tracker = new WorkerClient(shell, Path.Combine(root, "worker", "imgzip-worker.ps1"));
    var startedEvents = new List<(string JobId, int Pid, DateTimeOffset StartedAt)>();
    tracker.ProcessStarted += (jobId, pid, at) => startedEvents.Add((jobId, pid, at));
    var manifestReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var run = tracker.ExecuteAsync(request, e => { if (e.Type == "manifest") manifestReady.TrySetResult(); });
    await manifestReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await Task.Delay(300);
    await tracker.ExecuteAsync(request with { Operation = "inspect" }, _ => { });
    Check(startedEvents.Count == 1, $"Control operation overwrote tracked process: count={startedEvents.Count}");
    var terminated = await tracker.TerminateAsync(request.JobId, startedEvents[0].Pid, startedEvents[0].StartedAt);
    Check(terminated, "Tracked run process could not be terminated after inspect");
    var runFaulted = false;
    try { await run.WaitAsync(TimeSpan.FromSeconds(15)); }
    catch (ObjectDisposedException) { throw; }
    catch (Exception) { runFaulted = true; }
    Check(runFaulted || run.IsCompleted, "Run did not settle after termination");
});
await Test("worker client refuses unconfirmed termination without a process id", async () =>
{
    var tracker = new WorkerClient(shell, Path.Combine(root, "worker", "imgzip-worker.ps1"));
    var stopped = await tracker.TerminateAsync(Guid.NewGuid().ToString("N"), 0, default);
    Check(!stopped, "TerminateAsync treated missing PID as confirmed stopped");
});
await Test("source validation rejects drive root and AdvancedSummary handles NaN", async () =>
{
    var store = new ConfigStore(Path.Combine(scratch, "ui-validation"));
    var vm = new MainViewModel(new FakeWorker(), store, "unused");
    await vm.InitializeAsync();
    var rootDir = OperatingSystem.IsWindows() ? @"C:\" : "/";
    await vm.SetSourcesAsync([rootDir]);
    Check(!vm.HasSources && vm.Message.Contains("磁盘根目录"), $"Drive root was not rejected: '{vm.Message}'");
    vm.Quality = double.NaN;
    vm.Pixels = double.NaN;
    Check(!vm.AdvancedSummary.Contains("NaN", StringComparison.Ordinal), $"AdvancedSummary rendered NaN: '{vm.AdvancedSummary}'");
});
await Test("remux-ts options, legacy defaults, and Display.Summary", () =>
{
    var legacy = Wire.Decode<CompressionOptions>("""{"format":"jpeg","quality":90}""");
    Check(legacy.TaskKind == "image", $"Legacy options should default to image, got '{legacy.TaskKind}'");
    Check((new CompressionOptions { TaskKind = "remux-ts", Format = "invalid" }).Validate() is null, "remux-ts should not be blocked by image-only fields");
    Check((new CompressionOptions { TaskKind = "bogus" }).Validate() is not null, "Invalid TaskKind accepted");
    var id = Guid.NewGuid().ToString("N");
    var remuxDone = WorkerEvent.Parse(Wire.Encode(new WorkerEvent { JobId = id, Type = "finished", State = "succeeded", Total = 2, Completed = 2, Succeeded = 2, Skipped = 1, BeforeBytes = 10_000_000, AfterBytes = 9_950_000 }), id);
    var summary = Display.Summary(remuxDone, "remux-ts");
    Check(summary.Contains("封装体积") && !summary.Contains("节省") && !summary.Contains("增加"), $"Unexpected remux summary: {summary}");
    var remuxDry = WorkerEvent.Parse(Wire.Encode(new WorkerEvent { JobId = id, Type = "finished", State = "dryRun", Total = 3, Skipped = 1, DryRun = true }), id);
    Check(Display.Summary(remuxDry, "remux-ts").Contains("TS 视频"), "Remux dryRun summary missing TS label");
    return Task.CompletedTask;
});
await Test("source kind detection, mode switch, and isolated ffmpeg probe readiness", async () =>
{
    var tsDir = Path.Combine(scratch, "ts-only-dir");
    Directory.CreateDirectory(tsDir);
    await File.WriteAllTextAsync(Path.Combine(tsDir, "clip.ts"), "ts");
    var mixedDir = Path.Combine(scratch, "mixed-media-dir");
    Directory.CreateDirectory(mixedDir);
    await File.WriteAllTextAsync(Path.Combine(mixedDir, "clip.ts"), "ts");
    await File.WriteAllTextAsync(Path.Combine(mixedDir, "photo.jpg"), "jpg");

    var mock = new FakeWorker { PcAvailable = true, PcFfmpegAvailable = false, NasAvailable = true, NasFfmpegAvailable = false };
    var store = new ConfigStore(Path.Combine(scratch, "remux-probe"));
    await store.SaveAsync(new AppConfig { Server = "nas.local", User = "nas", KeyPath = "C:\\key", NasHosts = ["nas.local"], EngineMode = "auto" });
    var vm = new MainViewModel(mock, store, "unused");
    await vm.InitializeAsync();

    // 纯 TS 目录自动切为 remux-ts；此时 PC 有 caesiumclt 但缺 ffmpeg，应禁用开始按钮（预演时放行）
    await vm.SetSourcesAsync([tsDir]);
    Check(vm.IsRemuxTsTask && !vm.HasMixedSourceKinds, $"Pure TS folder not detected: kind={vm.TaskKind}, mixed={vm.HasMixedSourceKinds}");
    Check(vm.StartText == "开始封装" && vm.OutputHeading == "输出到源目录" && !vm.CanCopySkippedFiles, "TS draft presentation mismatch");
    Check(!vm.CanStart && vm.EngineStatus.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase), $"PC without ffmpeg should block TS start: canStart={vm.CanStart}, status={vm.EngineStatus}");
    vm.DryRun = true;
    Check(vm.CanStart && vm.StartText == "开始预演", "DryRun should still allow TS start without ffmpeg");
    vm.DryRun = false;

    // 反转能力位：缺 caesiumclt 但有 ffmpeg → TS 允许启动，切回图片被挡住
    mock.PcAvailable = false; mock.PcFfmpegAvailable = true;
    await vm.SetSourcesAsync([mixedDir]);
    Check(vm.IsImageTask && vm.HasMixedSourceKinds, $"Mixed folder detection mismatch: kind={vm.TaskKind}, mixed={vm.HasMixedSourceKinds}");
    Check(!vm.CanStart, "Image mode should stay blocked when caesiumclt is missing");
    vm.SelectTaskKind("remux-ts");
    Check(vm.IsRemuxTsTask && vm.CanStart && vm.EngineStatus.Contains("FFmpeg 就绪"), $"Switching to TS should become ready: canStart={vm.CanStart}, status={vm.EngineStatus}");

    // NAS 探测隔离：NAS 有 caesiumclt 但缺 ffmpeg，TS 模式提示缺 ffmpeg，切回图片仍显示就绪
    await vm.SetSourcesAsync([@"\\nas.local\video\movie.ts"]);
    Check(vm.IsRemuxTsTask && vm.EngineIndex == 1 && vm.EngineStatus.Contains("未检测到 ffmpeg"), $"NAS missing ffmpeg not reported: '{vm.EngineStatus}'");
    vm.SelectTaskKind("image");
    Check(vm.EngineStatus.Contains("NAS 引擎就绪"), $"NAS image readiness should remain unaffected: '{vm.EngineStatus}'");
});
await Test("remux-ts forces single-thread serial I/O and coexists with image task on same folder", async () =>
{
    var dir = Path.Combine(scratch, "coexist-dir");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Combine(dir, "a.jpg"), "jpg");
    await File.WriteAllTextAsync(Path.Combine(dir, "b.ts"), "ts");
    var mock = new FakeWorker { HoldRuns = true, RunState = "succeeded", NasCores = 4 };
    var store = new ConfigStore(Path.Combine(scratch, "remux-coord"));
    await store.SaveAsync(new AppConfig { PcConcurrency = 2, NasConcurrency = 4 });
    var imgVm = new MainViewModel(mock, store, "unused");
    await imgVm.InitializeAsync();
    await imgVm.SetSourcesAsync([dir]);
    var imgRun = imgVm.StartAsync();

    var tsVm = new MainViewModel(mock, store, "unused", null, null, imgVm.Coordinator);
    await tsVm.InitializeAsync();
    await tsVm.SetSourcesAsync([dir]);
    tsVm.SelectTaskKind("remux-ts");
    var tsRun = tsVm.StartAsync();

    await WaitUntilAsync(() => mock.RunRequests.Count == 2, $"Expected both image and remux-ts tasks to dispatch, got {mock.RunRequests.Count}");
    var tsReq = mock.RunRequests.Single(r => r.Options.TaskKind == "remux-ts");
    Check(tsReq.Options.Threads == 1 && !tsReq.Options.CopySkippedFiles, $"remux-ts options wrong: threads={tsReq.Options.Threads}, copy={tsReq.Options.CopySkippedFiles}");
    Check(tsVm.CurrentTask?.ConcurrencyText.Contains("顺序封装") == true, $"Unexpected concurrency text: '{tsVm.CurrentTask?.ConcurrencyText}'");

    // 同一目录同 TaskKind 仍应被去重拦截
    var dupVm = new MainViewModel(mock, store, "unused", null, null, imgVm.Coordinator);
    await dupVm.InitializeAsync();
    await dupVm.SetSourcesAsync([dir]);
    dupVm.SelectTaskKind("remux-ts");
    await dupVm.StartAsync();
    Check(dupVm.Message.Contains("已在任务列表中"), $"Duplicate remux-ts was not rejected: '{dupVm.Message}'");

    mock.ReleaseRuns();
    await Task.WhenAll(imgRun, tsRun);
});
await Test("StagingCleaner sweeps recursive .tmp.mp4 for remux-ts without touching other jobs or final mp4", async () =>
{
    var dir = Path.Combine(scratch, "clean-ts");
    var sub = Path.Combine(dir, "sub");
    Directory.CreateDirectory(sub);
    var jobId = "11111111111111111111111111111111";
    var otherId = "22222222222222222222222222222222";
    var mineRoot = Path.Combine(dir, $".imgzip-{jobId}-0.tmp.mp4");
    var mineSub = Path.Combine(sub, $".imgzip-{jobId}-1.tmp.mp4");
    var otherTmp = Path.Combine(sub, $".imgzip-{otherId}-0.tmp.mp4");
    var finalMp4 = Path.Combine(sub, "movie.mp4");
    await File.WriteAllTextAsync(mineRoot, "half");
    await File.WriteAllTextAsync(mineSub, "half");
    await File.WriteAllTextAsync(otherTmp, "other");
    await File.WriteAllTextAsync(finalMp4, "done");

    var errors = StagingCleaner.SweepSources([dir], jobId, "remux-ts");
    Check(errors.Count == 0, "Unexpected cleanup errors");
    Check(!File.Exists(mineRoot) && !File.Exists(mineSub), "Target job .tmp.mp4 files were not cleaned");
    Check(File.Exists(otherTmp) && File.Exists(finalMp4), "StagingCleaner deleted unrelated files");
});
await Test("real PowerShell worker: remux-ts probes ffmpeg, skips existing mp4, falls back on non-AAC, and cleans failed temp", async () =>
{
    var missingProbe = await Execute(Request([]) with { Operation = "probe", FfmpegPath = Path.Combine(scratch, "no-such-ffmpeg.exe") });
    Check(missingProbe.Last().PcAvailable && !missingProbe.Last().PcFfmpegAvailable, $"Missing ffmpeg probe mismatch: {Wire.Encode(missingProbe.Last())}");
    var readyProbe = await Execute(Request([]) with { Operation = "probe", FfmpegPath = engine });
    Check(readyProbe.Last().PcAvailable && readyProbe.Last().PcFfmpegAvailable, $"Ready ffmpeg probe mismatch: {Wire.Encode(readyProbe.Last())}");

    var source = await Folder("remux-main", "ok.ts", "exist.ts", "exist.mp4", "nonaac.ts", "fail.ts", "ignored.jpg", "sub/nested.ts");
    await File.WriteAllTextAsync(Path.Combine(source, "exist.mp4"), "keep-me");
    var events = await Execute(Request([source], new() { TaskKind = "remux-ts", Recurse = false }) with { FfmpegPath = engine });
    var last = events.Last();
    Check(last.State == "partial" && last.Total == 3 && last.Succeeded == 2 && last.Failed == 1 && last.Skipped == 1, Wire.Encode(last));
    Check(last.Output == source, $"Remux output should be source directory: {last.Output}");
    Check(await File.ReadAllTextAsync(Path.Combine(source, "ok.mp4")) == "mp4-with-aac-bsf", "ok.mp4 did not use aac_adtstoasc");
    Check(await File.ReadAllTextAsync(Path.Combine(source, "nonaac.mp4")) == "mp4-without-aac-bsf", "nonaac.mp4 did not fall back without aac_adtstoasc");
    Check(await File.ReadAllTextAsync(Path.Combine(source, "exist.mp4")) == "keep-me", "Existing mp4 was overwritten");
    Check(!File.Exists(Path.Combine(source, "fail.mp4")), "Failed ts published an mp4");
    Check(!File.Exists(Path.Combine(source, "sub", "nested.mp4")), "Non-recursive remux entered subdirectory");
    Check(!Directory.EnumerateFiles(source, ".imgzip-*.tmp.mp4", SearchOption.AllDirectories).Any(), "Temporary .tmp.mp4 leaked after failure");

    // 开启递归后子目录 nested.ts 应被封装，根目录已存在的 3 个 mp4 全部跳过（fail.ts 仍失败）
    var recEvents = await Execute(Request([source], new() { TaskKind = "remux-ts", Recurse = true }) with { FfmpegPath = engine });
    Check(File.Exists(Path.Combine(source, "sub", "nested.mp4")), "Recursive remux missed subdirectory ts");
    Check(recEvents.Last().Skipped == 3, $"Expected 3 skipped existing mp4s on recursive rerun: {Wire.Encode(recEvents.Last())}");
});
await Test("real PowerShell worker: remux-ts dryRun, all-skipped, missing ffmpeg, and cancellation cleanup", async () =>
{
    var dryDir = await Folder("remux-dry", "one.ts", "done.ts", "done.mp4");
    var dryEvents = await Execute(Request([dryDir], new() { TaskKind = "remux-ts", DryRun = true }) with { FfmpegPath = Path.Combine(scratch, "no-such-ffmpeg.exe") });
    Check(dryEvents.Last().State == "dryRun" && dryEvents.Last().Total == 1 && dryEvents.Last().Skipped == 1, Wire.Encode(dryEvents.Last()));
    Check(!File.Exists(Path.Combine(dryDir, "one.mp4")), "Dry run created mp4");

    var missingEvents = await Execute(Request([dryDir], new() { TaskKind = "remux-ts" }) with { FfmpegPath = Path.Combine(scratch, "no-such-ffmpeg.exe") });
    Check(missingEvents.Last().State == "failed" && missingEvents.Last().Message.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase), Wire.Encode(missingEvents.Last()));

    var allSkipDir = await Folder("remux-allskip", "a.ts", "a.mp4");
    var skipEvents = await Execute(Request([allSkipDir], new() { TaskKind = "remux-ts" }) with { FfmpegPath = engine });
    Check(skipEvents.Last().State == "succeeded" && skipEvents.Last().Total == 0 && skipEvents.Last().Skipped == 1, Wire.Encode(skipEvents.Last()));

    var cancelDir = await Folder("remux-cancel", "slow.ts");
    var cancelReq = Request([cancelDir], new() { TaskKind = "remux-ts" }) with { FfmpegPath = engine };
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelEvents = new List<WorkerEvent>();
    var run = client.ExecuteAsync(cancelReq, e => { cancelEvents.Add(e); if (e.Type == "manifest") started.TrySetResult(); });
    await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await Task.Delay(800);
    await Execute(cancelReq with { Operation = "cancel" });
    await run.WaitAsync(TimeSpan.FromSeconds(15));
    Check(cancelEvents.Last().State == "cancelled", Wire.Encode(cancelEvents.Last()));
    Check(!File.Exists(Path.Combine(cancelDir, "slow.mp4")), "Cancelled remux published mp4");
    Check(!Directory.EnumerateFiles(cancelDir, ".imgzip-*.tmp.mp4", SearchOption.AllDirectories).Any(), "Cancelled remux leaked .tmp.mp4");
});
await Test("NAS transport fixture: remux-ts probes nasFfmpegAvailable and maps in-place output to UNC", async () =>
{
    var key = Path.Combine(scratch, "private-key-reference");
    if (!File.Exists(key)) await File.WriteAllTextAsync(key, "fixture, not a key");
    var request = Request([@"\\NAS\photos\trip\clip.ts"], new() { TaskKind = "remux-ts" }) with
    {
        Engine = "nas", SshPath = engine,
        Config = new() { Server = "NAS", User = "nas", KeyPath = key, Port = 2222, NasHosts = ["NAS"] }
    };
    var missingFf = await Execute(request with { Operation = "probe", Config = request.Config with { Server = "missing-ffmpeg" } });
    Check(missingFf.Last().Connected && missingFf.Last().NasAvailable && !missingFf.Last().NasFfmpegAvailable, Wire.Encode(missingFf.Last()));
    var readyFf = await Execute(request with { Operation = "probe" });
    Check(readyFf.Last().NasFfmpegAvailable, Wire.Encode(readyFf.Last()));
    var events = await Execute(request);
    Check(events.Last().State == "succeeded" && events.Last().OpenOutput == @"\\NAS\photos\trip", Wire.Encode(events.Last()));
});
Console.WriteLine($"\n{checks} checks passed. No visual or interactive browser/Windows validation performed.");
Console.WriteLine("Evidence: " + scratch);

}

sealed class FakeWorker : IWorkerClient
{
    public string JobId { get; private set; } = "";
    public TaskCompletionSource? PauseRun { get; set; }
    public string RunState { get; set; } = "unknown";
    public bool HoldRuns { get; set; }
    public List<WorkerRequest> RunRequests { get; } = [];
    public int ActiveRuns;
    public int MaxActiveRuns;
    public int ActiveNas;
    public int MaxActiveNas;
    public bool PcAvailable { get; set; } = true;
    public bool NasAvailable { get; set; } = true;
    public bool PcFfmpegAvailable { get; set; } = true;
    public bool NasFfmpegAvailable { get; set; } = true;
    public int NasCores { get; set; } = 4;
    public long NasMemoryMb { get; set; } = 4096;
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void ReleaseRuns() => release.TrySetResult();
    public async Task ExecuteAsync(WorkerRequest request, Action<WorkerEvent> onEvent)
    {
        if (request.Operation == "probe") { onEvent(new() { JobId = request.JobId, Type = "probe", PcAvailable = PcAvailable, NasAvailable = NasAvailable, PcFfmpegAvailable = PcFfmpegAvailable, NasFfmpegAvailable = NasFfmpegAvailable, Connected = true, NasCores = NasCores, NasMemoryMb = NasMemoryMb }); return; }
        JobId = request.JobId;
        if (request.Operation == "cancel") { onEvent(new() { JobId = request.JobId, Type = "finished", State = "cancelled" }); return; }
        if (request.Operation == "inspect") { onEvent(new() { JobId = request.JobId, Type = "finished", State = "succeeded" }); return; }
        var tracked = request.Operation == "run";
        if (tracked)
        {
            RunRequests.Add(request);
            Interlocked.Increment(ref ActiveRuns);
            MaxActiveRuns = Math.Max(MaxActiveRuns, ActiveRuns);
            if (request.Engine == "nas") { Interlocked.Increment(ref ActiveNas); MaxActiveNas = Math.Max(MaxActiveNas, ActiveNas); }
            onEvent(new() { JobId = request.JobId, Type = "manifest", State = "ready", Total = 1, Completed = 0 });
        }
        try
        {
            if (tracked && PauseRun is not null) await PauseRun.Task;
            if (tracked && HoldRuns) await release.Task;
            var state = tracked ? RunState : "unknown";
            if (tracked) onEvent(new() { JobId = request.JobId, Type = "file", State = state == "failed" ? "failed" : "succeeded", Index = 0, Total = 1, Completed = 1, Succeeded = state == "failed" ? 0 : 1, Failed = state == "failed" ? 1 : 0 });
            onEvent(new() { JobId = request.JobId, Type = "finished", State = state, Total = tracked ? 1 : 0, Completed = tracked ? 1 : 0, Succeeded = tracked && state != "failed" ? 1 : 0, Failed = tracked && state == "failed" ? 1 : 0 });
        }
        finally
        {
            if (tracked)
            {
                Interlocked.Decrement(ref ActiveRuns);
                if (request.Engine == "nas") Interlocked.Decrement(ref ActiveNas);
            }
        }
    }
}

sealed class SerialTestContext : SynchronizationContext, IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();
    public override void Post(SendOrPostCallback callback, object? state) => queue.Add((callback, state));
    public void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Test run timed out");
            if (queue.TryTake(out var item, 100)) item.Callback(item.State);
        }
    }
    public void Dispose() => queue.Dispose();
}
