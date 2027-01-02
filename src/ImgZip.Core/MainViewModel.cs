using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ImgZip.Core;

public partial class MainViewModel : ObservableObject
{
    private readonly IWorkerClient worker;
    private readonly ConfigStore store;
    private readonly string enginePath;
    private WorkerRequest? primaryRequest;
    private string[] sources = [];
    private bool initializing = true;
    private bool hasConfigurationError;
    private int probeGeneration;
    private bool probeCompleted;
    private bool nasAvailable;
    private bool nasConnected;
    private string lastProbeMessage = "";
    private bool taskKindPinnedByUser;

    [ObservableProperty] private AppConfig config = new();
    [ObservableProperty] private string taskKind = "image";
    [ObservableProperty] private bool hasMixedSourceKinds;
    [ObservableProperty] private string state = "empty";
    [ObservableProperty] private string message = "";
    [ObservableProperty] private string sourceTitle = "将文件或文件夹拖到这里";
    [ObservableProperty] private string sourcePath = "支持 JPG、PNG、WebP（自动跳过动图）及 TS 视频封装";
    [ObservableProperty] private string sourceSummary = "添加来源后开始";
    [ObservableProperty] private string outputPath = "选择来源后自动生成";
    [ObservableProperty] private string openOutputPath = "";
    [ObservableProperty] private string resultSummary = "原始图片保持不变";
    [ObservableProperty] private string engineStatus = "正在检测本机引擎…";
    [ObservableProperty] private string currentFile = "";
    [ObservableProperty] private int engineIndex;
    [ObservableProperty] private int formatIndex = 1;
    [ObservableProperty] private int resizeIndex = 1;
    [ObservableProperty] private double quality = 90;
    [ObservableProperty] private double pixels = 4000;
    [ObservableProperty] private double maxSize;
    [ObservableProperty] private double threads = 4;
    [ObservableProperty] private bool lossless;
    [ObservableProperty] private bool noUpscale = true;
    [ObservableProperty] private bool recurse;
    [ObservableProperty] private bool copySkippedFiles;
    [ObservableProperty] private bool folderSource;
    [ObservableProperty] private bool dryRun;
    [ObservableProperty] private bool pcAvailable;
    [ObservableProperty] private bool pcFfmpegAvailable;
    [ObservableProperty] private bool nasFfmpegAvailable;
    /// <summary>NAS 探测结果：1a 由协调者持有，窗口同步一份可绑定的副本。</summary>
    [ObservableProperty] private int nasCores;
    [ObservableProperty] private long nasMemoryMb;
    [ObservableProperty] private bool advancedExpanded;
    [ObservableProperty] private bool checking;
    [ObservableProperty] private int total;
    [ObservableProperty] private int completed;
    [ObservableProperty] private string preset = "archive-jpeg";
    /// <summary>
    /// 本窗口呈现的任务。阶段 2a 只新增，不取代 <see cref="Tasks"/>：
    /// 任务被路由到本窗口时（<c>SetPrimary</c>）写入，窗口关闭或任务被移除后仍保留，供结果态展示。
    /// </summary>
    [ObservableProperty] private CompressionTaskViewModel? currentTask;
    public ObservableCollection<string> Failures { get; } = [];

    /// <summary>应用级任务协调者；未显式传入时自建一个，行为与拆分前的单窗口一致。</summary>
    public TaskCoordinator Coordinator { get; }
    public TaskCoordinator.Attachment Attachment { get; }

    public MainViewModel(IWorkerClient worker, ConfigStore store, string enginePath, Action<Action>? dispatch = null, ITaskStore? taskStore = null)
        : this(worker, store, enginePath, dispatch, taskStore, null) { }

    /// <summary>协调者参数只能追加在末尾，保持既有位置参数调用不变。</summary>
    public MainViewModel(IWorkerClient worker, ConfigStore store, string enginePath, Action<Action>? dispatch, ITaskStore? taskStore, TaskCoordinator? coordinator)
    {
        this.worker = worker; this.store = store; this.enginePath = enginePath;
        // C2：dispatch 与 taskStore 必须原样透传给协调者，漏任一都会破坏既有测试的语义。
        Coordinator = coordinator ?? new TaskCoordinator(worker, taskStore ?? new TaskStore(store.DirectoryPath), dispatch);
        // 回调按窗口挂接：协调者只通知持有该任务的窗口，Detach 后不再收到事件。
        Attachment = Coordinator.Attach(SetPrimary, Mirror, NotifyTasks, NotifyDerived, notice => Message = notice, () => OnConfigChanged());
        initializing = false;
    }
    private void OnConfigChanged()
    {
        // 协调者的配置是权威副本；窗口跟随，但不再各自落盘覆盖。
        Config = Coordinator.Config;
        CopySkippedFiles = Config.CopySkippedFiles;
    }

    // ---- 草稿（新建任务）状态 ----
    public bool IsRunning => State is "preparing" or "running" or "cancelling";
    public bool IsLocked => IsRunning || State == "unknown";
    public bool IsUnknown => State == "unknown";
    /// <summary>
    /// 草稿区的编辑控件是否可用。窗口一旦承办任务就不再接受修改——
    /// 任务进行中仍要显示草稿（用户刚确认的设置、来源、输出路径都还要看得到），
    /// 但不能改，否则改的是草稿、跑的是快照，界面上又分不清哪个生效。
    /// </summary>
    public bool CanEdit => Coordinator.TasksReady && CurrentTask is null;
    public bool HasUnfinishedTasks => Coordinator.HasUnfinishedTasks;
    /// <summary>本窗口是否还有一个未结束的任务。窗口的关闭守卫与"运行中"判断都基于它。</summary>
    public bool CurrentTaskUnfinished => CurrentTask is { TerminalConfirmed: false };
    /// <summary>本窗口是否已经承办了一个任务（已提交或已恢复）。</summary>
    public bool HasCurrentTask => CurrentTask is not null;
    /// <summary>草稿里是否已经有来源。双击启动时用来判断「这个空白窗口还能不能复用」。</summary>
    public bool HasSources => sources.Length > 0;
    /// <summary>
    /// 草稿区是否显示。**窗口活多久就显示多久**：任务进行中、结束后都不收起，
    /// 用户随时能回看这一批的来源、预设、执行位置与输出路径。
    ///
    /// 草稿区一旦承办任务即转为只读（<see cref="CanEdit"/> 为 false），「开始压缩」入口消失
    /// （<see cref="ShowStartButton"/>），模型层也拒绝新的来源。**单次使用由这两者约束，
    /// 不靠隐藏来实现**——隐藏只会留下一个占着屏幕、只有底部一条任务卡片的空壳。
    ///
    /// 这里刻意返回常量：它是一条**具名不变量**，被 XAML 的可见性绑定和「草稿永不收起」的
    /// 测试共同引用。改成任何基于 <see cref="CurrentTask"/> 的判据都会让草稿区在任务开始或
    /// 结束时消失，那正是 0.5.0 的问题 1 与问题 2。不要"化简"成表达式。
    /// </summary>
    public bool ShowDraft => true;
    /// <summary>
    /// 窗口底部那行草稿文案（「原始图片保持不变」）是否显示。
    /// 只在窗口**还没有承办任何任务**时显示：任务结束后这句话不再成立，
    /// 真实结果由任务卡片自述（「成功 N · 节省 X%」），这里不重复也不臆造。
    /// </summary>
    public bool IsImageTask => TaskKind == "image";
    public bool IsRemuxTsTask => TaskKind == "remux-ts";
    public string OutputHeading => IsRemuxTsTask ? "输出到源目录" : "输出到新文件夹";
    public bool ShowDraftHint => ShowDraft && CurrentTask is null;
    public bool CanStart => CanEdit && sources.Length > 0 && (IsRemuxTsTask
        ? (EngineIndex == 1 ? NasEligible : PcFfmpegAvailable || DryRun)
        : (EngineIndex == 1 ? NasEligible : PcAvailable || DryRun));
    /// <summary>草稿是否可启动新任务。窗口只做一次任务，承办后不再启动第二个。</summary>
    public bool CanStartTask => CanStart;
    /// <summary>是否显示「开始压缩」按钮。窗口承办任务后这个入口就该消失，而不是留一个点不动的灰按钮。</summary>
    public bool ShowStartButton => CurrentTask is null;
    public bool CanCancel => State is "preparing" or "running";
    public bool CanInspect => State == "unknown" && !Checking;
    public bool CanOpenOutput => !IsLocked && State is "succeeded" or "partial" && !string.IsNullOrEmpty(OpenOutputPath);
    public bool HasMessage => !string.IsNullOrEmpty(Message);
    public bool HasFailures => Failures.Count > 0;
    /// <summary>应用内是否有任务（池级）。阶段 2 起窗口不再持有任务集合，判据上移到协调者。</summary>
    public bool HasTasks => Coordinator.Tasks.Count > 0;
    public bool IsIndeterminate => State == "preparing" || (IsRunning && Total == 0);
    public bool CanSetQuality => !Lossless;
    public bool CanResize => ResizeIndex != 0;
    public bool CanCopySkippedFiles => CanEdit && FolderSource && IsImageTask;
    public bool NasEligible => !string.IsNullOrWhiteSpace(Config.Server) && sources.Length > 0 && sources.All(p => p.StartsWith(@"\\") || LooksLikeMappedDrive(p));
    public bool JpegSelected => Preset == "archive-jpeg";
    public bool WebpSelected => Preset == "archive-webp";
    public bool ShareSelected => Preset == "webp-share";
    public double Progress => Total == 0 ? 0 : 100d * Completed / Total;
    public string ProgressText => $"{Completed} / {Total}";
    public string StartText => DryRun ? "开始预演" : IsRemuxTsTask ? "开始封装" : "开始压缩";
    public int EffectivePcConcurrency => Coordinator.EffectivePcConcurrency;
    public int EffectiveNasConcurrency => Coordinator.EffectiveNasConcurrency;
    public string NasConcurrencyText
    {
        get
        {
            var hardware = NasCores > 0 ? Math.Min(NasCores, 4) : 4;
            var detected = NasCores > 0 ? $"NAS {NasCores} 核" : "NAS 核数待探测";
            return $"NAS 并发 {EffectiveNasConcurrency}（上限 {hardware}，{detected}）";
        }
    }
    /// <summary>
    /// 本窗口任务的一句话摘要。阶段 2 起窗口只陈述自己那一个任务，
    /// 池级统计由 <see cref="TaskCoordinator.Tasks"/> 承担。
    /// </summary>
    public string TaskSummary
    {
        get
        {
            if (CurrentTask is not { } task) return "暂无任务";
            var concurrency = task.IsRemuxTs
                ? (task.EngineIndex == 1 ? "NAS 串行封装" : "PC 顺序封装")
                : task.EngineIndex == 1
                    ? $"NAS 并发 {EffectiveNasConcurrency}"
                    : $"PC 并发 {EffectivePcConcurrency}";
            var progress = task.ProgressText is { Length: > 0 } text ? $" · {text}" : "";
            return $"{task.StateTitle} · {task.EngineName} · {concurrency}{progress}";
        }
    }
    public string StateTitle => State switch
    {
        "empty" => "添加图片即可开始", "ready" => "准备就绪", "preparing" => "正在准备…",
        "running" => DryRun ? "正在预演…" : IsRemuxTsTask ? "正在封装…" : "正在压缩…",
        "cancelling" => "正在取消…", "cancelled" => "任务已取消",
        "succeeded" => IsRemuxTsTask ? "封装完成" : "压缩完成",
        "partial" => IsRemuxTsTask ? "部分视频未完成" : "部分图片未完成",
        "failed" => "任务未完成", "dryRun" => "预演完成", "unknown" => "任务状态尚未确认",
        "emptyResult" => IsRemuxTsTask ? "没有可封装的 TS 视频" : "没有可压缩的图片", _ => State
    };
    public string AdvancedSummary => $"{(Lossless ? "无损" : double.IsFinite(Quality) ? $"{Quality:0} 质量" : "未设置")} · {(ResizeIndex == 0 ? "原始尺寸" : double.IsFinite(Pixels) ? $"{Pixels:0} px" : "未设置")} · {(NoUpscale ? "不放大小图" : "允许放大")}";

    private static readonly ConcurrentDictionary<string, (bool IsNetwork, DateTimeOffset ExpiresAt)> DriveTypeCache = new(StringComparer.OrdinalIgnoreCase);
    private static bool LooksLikeMappedDrive(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 3 || path[1] != ':') return false;
        var root = path[..3];
        var now = DateTimeOffset.UtcNow;
        if (DriveTypeCache.TryGetValue(root, out var cached) && cached.ExpiresAt > now) return cached.IsNetwork;
        var isNetwork = false;
        try { isNetwork = new DriveInfo(root).DriveType == DriveType.Network; } catch { }
        DriveTypeCache[root] = (isNetwork, now.AddSeconds(10));
        return isNetwork;
    }
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (initializing) return;
        if (e.PropertyName is nameof(FormatIndex) or nameof(ResizeIndex) or nameof(Quality) or nameof(Pixels) or nameof(MaxSize) or nameof(Lossless) or nameof(NoUpscale))
        {
            if (Preset != "custom") Preset = "custom";
        }
        if (e.PropertyName == nameof(Recurse) && CanEdit && FolderSource && sources.Length == 1)
        {
            RefreshSourceKindDetection();
        }
        if (e.PropertyName is nameof(State) or nameof(Total) or nameof(Completed) or nameof(DryRun) or nameof(Lossless) or nameof(ResizeIndex) or nameof(EngineIndex) or nameof(Config) or nameof(PcAvailable) or nameof(PcFfmpegAvailable) or nameof(NasFfmpegAvailable) or nameof(NasCores) or nameof(NasMemoryMb) or nameof(Checking) or nameof(Message) or nameof(Preset) or nameof(Quality) or nameof(Pixels) or nameof(NoUpscale) or nameof(CopySkippedFiles) or nameof(FolderSource) or nameof(CurrentTask) or nameof(TaskKind) or nameof(HasMixedSourceKinds)) NotifyDerived();
    }
    private void NotifyDerived()
    {
        foreach (var name in new[] { nameof(IsRunning), nameof(IsLocked), nameof(IsUnknown), nameof(CanEdit), nameof(CanStart), nameof(CanStartTask), nameof(ShowStartButton), nameof(CanCancel), nameof(CanInspect), nameof(CanOpenOutput), nameof(HasMessage), nameof(HasFailures), nameof(HasTasks), nameof(HasUnfinishedTasks), nameof(CurrentTaskUnfinished), nameof(HasCurrentTask), nameof(ShowDraft), nameof(ShowDraftHint), nameof(HasSources), nameof(IsIndeterminate), nameof(CanSetQuality), nameof(CanResize), nameof(CanCopySkippedFiles), nameof(NasEligible), nameof(Progress), nameof(ProgressText), nameof(StartText), nameof(StateTitle), nameof(AdvancedSummary), nameof(TaskSummary), nameof(EffectivePcConcurrency), nameof(EffectiveNasConcurrency), nameof(NasConcurrencyText), nameof(JpegSelected), nameof(WebpSelected), nameof(ShareSelected), nameof(IsImageTask), nameof(IsRemuxTsTask), nameof(OutputHeading) }) base.OnPropertyChanged(new PropertyChangedEventArgs(name));
    }
    // ShowDraft 不再依赖任务状态（窗口活多久就显示多久），但 ShowDraftHint 依赖
    // CurrentTask 是否为空：任务路由到本窗口的那一刻 CurrentTask 才被赋值，因此这里
    // 与 NotifyDerived 都要补发，否则底部那行草稿文案会漏掉一次显隐切换。
    private void NotifyTasks()
    {
        OnPropertyChanged(nameof(TaskSummary)); OnPropertyChanged(nameof(HasTasks)); OnPropertyChanged(nameof(HasUnfinishedTasks));
        OnPropertyChanged(nameof(CurrentTaskUnfinished)); OnPropertyChanged(nameof(ShowDraft)); OnPropertyChanged(nameof(ShowDraftHint));
        OnPropertyChanged(nameof(ShowStartButton));
        OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanStartTask)); OnPropertyChanged(nameof(CanStart));
    }

    public async Task InitializeAsync()
    {
        // 配置是全局权威副本：只有首次初始化的窗口读盘并写入协调者，后续窗口直接沿用同一份。
        if (!Coordinator.ConfigLoaded)
        {
            try { Config = await store.LoadAsync(); CopySkippedFiles = Config.CopySkippedFiles; }
            catch (Exception ex) { hasConfigurationError = true; Message = $"配置无法读取，原文件已保留。请在设置中导入或保存有效配置：{ex.Message}"; }
            Coordinator.AdoptConfig(Config);
        }
        else
        {
            Config = Coordinator.Config;
            CopySkippedFiles = Config.CopySkippedFiles;
        }
        await Coordinator.EnsureRecoveredAsync();
        Coordinator.MarkReady(); NotifyDerived();
        await ProbeSelectedAsync();
    }

    /// <summary>让本窗口认领一条重启时恢复但尚未分配给窗口的任务。</summary>
    public void ClaimRecoveredTask(CompressionTaskViewModel task) => Coordinator.ClaimTask(Attachment, task);
    public void SelectPreset(string name)
    {
        var options = CompressionOptions.ForPreset(name, new());
        initializing = true;
        FormatIndex = options.Format == "jpeg" ? 1 : 2; Quality = options.Quality; ResizeIndex = 1; Pixels = options.Pixels;
        Lossless = false; MaxSize = 0; NoUpscale = true; Preset = name;
        initializing = false; NotifyDerived();
    }
    /// <summary>切换当前草稿的任务类型（图片压缩 / TS 封装）。承办任务后拒绝修改。</summary>
    public void SelectTaskKind(string kind)
    {
        if (!CanEdit || kind is not ("image" or "remux-ts")) return;
        taskKindPinnedByUser = true;
        TaskKind = kind;
        ApplyTaskKindPresentation();
        if (probeCompleted) UpdateEngineStatus();
        NotifyDerived();
    }

    /// <summary>
    /// 识别来源内容偏向图片还是 TS 视频。
    /// 纯 TS → (remux-ts, false)；同时含图片与 TS → (image, true)；其余 → (image, false)。
    /// 文件夹扫描遇双类同时存在即早停，并忽略符号链接与无权限子目录，避免卡 UI。
    /// </summary>
    public static (string TaskKind, bool HasMixed) DetectSourceKind(string[] paths, bool recurse)
    {
        if (paths.Length == 0) return ("image", false);
        if (paths.Length == 1 && Directory.Exists(paths[0]))
        {
            var hasImage = false;
            var hasTs = false;
            var pending = new Stack<string>();
            pending.Push(paths[0]);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(current); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (var entry in entries)
                {
                    FileAttributes attrs;
                    try { attrs = File.GetAttributes(entry); }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (recurse) pending.Push(entry);
                        continue;
                    }
                    var ext = Path.GetExtension(entry);
                    if (ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)) hasTs = true;
                    else if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)) hasImage = true;
                    if (hasImage && hasTs) return ("image", true);
                }
            }
            return hasTs ? ("remux-ts", false) : ("image", false);
        }
        var anyTs = paths.Any(p => Path.GetExtension(p).Equals(".ts", StringComparison.OrdinalIgnoreCase));
        var allTs = anyTs && paths.All(p => Path.GetExtension(p).Equals(".ts", StringComparison.OrdinalIgnoreCase));
        if (allTs) return ("remux-ts", false);
        if (anyTs) return ("image", true);
        return ("image", false);
    }

    private void RefreshSourceKindDetection()
    {
        var (detected, mixed) = DetectSourceKind(sources, Recurse);
        HasMixedSourceKinds = mixed;
        if (!taskKindPinnedByUser && TaskKind != detected)
        {
            TaskKind = detected;
            ApplyTaskKindPresentation();
            if (probeCompleted) UpdateEngineStatus();
        }
    }

    private void ApplyTaskKindPresentation()
    {
        if (sources.Length == 0) return;
        if (sources.Length > 1)
            SourceTitle = IsRemuxTsTask ? $"已选择 {sources.Length} 个 TS 视频" : $"已选择 {sources.Length} 张图片";
        OutputPath = IsRemuxTsTask ? "源目录同级（同名 .mp4，已存在自动跳过）" : "源目录_compressed（已存在时自动编号）";
        ResultSummary = IsRemuxTsTask ? "原 TS 文件保持不变" : "原始图片保持不变";
    }

    public async Task SetSourcesAsync(IEnumerable<string> selection)
    {
        // 草稿在任务承办后是只读的：界面上按钮已禁用，但拖放/命令行仍在事件层可达，
        // 所以把约束落在模型上，而不是只靠 XAML 的 IsEnabled。
        if (!CanEdit) return;
        var paths = selection.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) return;
        if (paths.Length > 1 && (paths.Any(Directory.Exists) || paths.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1))
        { Message = "请选择一个文件夹，或同一目录内的多个文件。"; return; }
        if (paths.Length == 1 && !paths[0].StartsWith(@"\\")
            && string.Equals(
                paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetPathRoot(paths[0])?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        { Message = "请选择子文件夹，不要直接选择磁盘根目录。"; return; }
        sources = paths;
        FolderSource = paths.Length == 1 && Directory.Exists(paths[0]);
        taskKindPinnedByUser = false;
        var (detectedKind, mixedKinds) = DetectSourceKind(paths, Recurse);
        TaskKind = detectedKind;
        HasMixedSourceKinds = mixedKinds;
        var title = paths.Length > 1
            ? (IsRemuxTsTask ? $"已选择 {paths.Length} 个 TS 视频" : $"已选择 {paths.Length} 张图片")
            : Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        SourceTitle = string.IsNullOrWhiteSpace(title) ? paths[0] : title;
        SourcePath = string.Join("; ", paths); SourceSummary = "开始前将统计当前处理范围";
        ApplyTaskKindPresentation();
        State = "ready"; Message = "";
        var eligible = NasEligible;
        var chosen = PickEngine(Config.EngineMode, eligible, Config.LastEngine);
        // 偏好是 NAS 但来源够不着 NAS：说清楚，否则用户会觉得这个默认值时灵时不灵。
        fallbackNotice =
            Config.EngineMode == "last" && Config.LastEngine == "nas" && !eligible
                ? "来源在本机，已临时切到 PC（记住的偏好是 NAS）。"
                : "";
        OnPropertyChanged(nameof(FallbackNotice));
        OnPropertyChanged(nameof(HasFallbackNotice));
        EngineIndex = chosen;
        NotifyDerived();
        await ProbeSelectedAsync();
    }
    public void ClearSources()
    {
        if (!CanEdit) return;
        sources = []; FolderSource = false; TaskKind = "image"; HasMixedSourceKinds = false; taskKindPinnedByUser = false;
        State = "empty"; SourceTitle = "将文件或文件夹拖到这里"; SourcePath = "支持 JPG、PNG、WebP（自动跳过动图）及 TS 视频封装";
        SourceSummary = "添加来源后开始"; OutputPath = "选择来源后自动生成"; ResultSummary = "原始图片保持不变"; Message = "";
        fallbackNotice = ""; OnPropertyChanged(nameof(FallbackNotice)); OnPropertyChanged(nameof(HasFallbackNotice));
        if (probeCompleted) UpdateEngineStatus();
        NotifyDerived();
    }
    private WorkerRequest Request(string operation, string? engine = null) => new()
    {
        Operation = operation, Engine = engine ?? (EngineIndex == 1 ? "nas" : "pc"), Sources = sources.ToArray(),
        Config = Config with { NasHosts = Config.NasHosts.ToArray() }, EnginePath = enginePath, StateDirectory = store.DirectoryPath
    };
    private void UpdateEngineStatus()
    {
        if (EngineIndex == 0)
        {
            EngineStatus = IsRemuxTsTask
                ? (PcFfmpegAvailable ? "本机 FFmpeg 就绪" : "未在系统 PATH 检测到 ffmpeg，请先安装并确认 PATH")
                : (PcAvailable ? "本机引擎就绪" : "本机引擎缺失，请重新安装应用");
            return;
        }
        var memoryText = NasMemoryMb > 0 ? $" · 可用内存 {Display.Bytes(NasMemoryMb * 1024 * 1024)}" : "";
        if (IsRemuxTsTask)
        {
            EngineStatus = NasFfmpegAvailable
                ? $"NAS FFmpeg 就绪 · 串行封装（I/O 保护）{memoryText}"
                : nasConnected
                    ? "SSH 已连接；NAS 未检测到 ffmpeg，无法封装 TS"
                    : string.IsNullOrWhiteSpace(lastProbeMessage) ? "NAS 未连接，请检查设置" : lastProbeMessage;
            return;
        }
        EngineStatus = nasAvailable
            ? $"NAS 引擎就绪 · {NasConcurrencyText}{memoryText}"
            : nasConnected
                ? "SSH 已连接；NAS 引擎或必要工具缺失，请查看设置说明"
                : string.IsNullOrWhiteSpace(lastProbeMessage) ? "NAS 未连接，请检查设置" : lastProbeMessage;
    }
    public async Task ProbeSelectedAsync()
    {
        var generation = ++probeGeneration;
        var request = Request("probe");
        probeCompleted = false;
        EngineStatus = "正在检测…";
        try
        {
            if (request.Engine == "nas" && Config.ValidateConnection() is { } validation) { EngineStatus = validation; return; }
            WorkerEvent? result = null;
            await worker.ExecuteAsync(request, e => result = e);
            if (generation != probeGeneration) return;
            probeCompleted = true;
            if (request.Engine == "pc")
            {
                PcAvailable = result?.PcAvailable == true;
                PcFfmpegAvailable = result?.PcFfmpegAvailable == true;
            }
            else
            {
                var cores = result?.NasCores > 0 ? result.NasCores : 0;
                var memory = result?.NasMemoryMb > 0 ? result.NasMemoryMb : 0;
                Coordinator.SetNasProbeResult(cores, memory);
                NasCores = cores; NasMemoryMb = memory;
                nasAvailable = result?.NasAvailable == true;
                NasFfmpegAvailable = result?.NasFfmpegAvailable == true;
                nasConnected = result?.Connected == true;
                lastProbeMessage = result?.Message ?? "";
            }
            UpdateEngineStatus();
        }
        catch (Exception ex) { if (generation == probeGeneration) EngineStatus = ex.Message; }
    }
    public async Task SetThemeAsync(string theme)
    {
        if (theme is not ("system" or "light" or "dark")) return;
        if (hasConfigurationError) { Config = Config with { Theme = theme }; Message = "主题已临时生效。请先在设置中修复配置，避免覆盖无法读取的原文件。"; return; }
        try
        {
            // 读-改-写：避免另一个窗口在此期间保存的连接设置被本窗口的整份配置覆盖。
            await Coordinator.UpdateConfigAsync(config => config with { Theme = theme }, updated => store.SaveAsync(updated));
            Config = Coordinator.Config;
        }
        catch (Exception ex) { Config = Config with { Theme = theme }; Message = $"主题无法保存：{ex.Message}"; }
    }
    public async Task SetCopySkippedFilesAsync(bool value)
    {
        CopySkippedFiles = value;
        if (hasConfigurationError) { Config = Config with { CopySkippedFiles = value }; Message = "选项已临时生效。请先在设置中修复配置，避免覆盖无法读取的原文件。"; return; }
        try
        {
            await Coordinator.UpdateConfigAsync(config => config with { CopySkippedFiles = value }, updated => store.SaveAsync(updated));
            Config = Coordinator.Config;
        }
        catch (Exception ex) { Config = Config with { CopySkippedFiles = value }; Message = $"复制其他文件偏好无法保存：{ex.Message}"; }
    }
    /// <summary>记住用户手动选过的引擎。失败只提示，不阻塞本次切换。</summary>
    public async Task SetLastEngineAsync(string engine)
    {
        if (engine is not ("pc" or "nas")) return;
        if (hasConfigurationError) return;
        try
        {
            await Coordinator.UpdateConfigAsync(config => config with { LastEngine = engine }, updated => store.SaveAsync(updated));
            Config = Coordinator.Config;
        }
        catch (Exception ex) { Config = Config with { LastEngine = engine }; Message = $"引擎偏好无法保存：{ex.Message}"; }
    }
    /// <summary>
    /// 按模式决定默认引擎。资格与偏好分离：模式算出的候选若通不过资格检查，
    /// 本次回落 PC，但**不改写** <see cref="AppConfig.LastEngine"/>——
    /// 否则「记住上次选择」会退化成「记住最后实际运行的引擎」。
    /// </summary>
    public static int PickEngine(string mode, bool nasEligible, string lastEngine)
    {
        // 模式只决定「候选」；资格是硬约束，候选通不过就回落 PC。
        var candidate = mode switch
        {
            "fixedPc" => "pc",
            "last" => lastEngine,
            _ => nasEligible ? "nas" : "pc"
        };
        return candidate == "nas" && !nasEligible ? 0 : candidate == "nas" ? 1 : 0;
    }
    /// <summary>回落说明；没有发生回落时返回空串。</summary>
    public string FallbackNotice => fallbackNotice;
    public bool HasFallbackNotice => fallbackNotice.Length > 0;
    private string fallbackNotice = "";
    public async Task SaveConnectionAsync(AppConfig draft)
    {
        if (!string.IsNullOrWhiteSpace(draft.Server) && draft.ValidateConnection() is { } validation) throw new ArgumentException(validation);
        if (hasConfigurationError && File.Exists(store.FilePath)) File.Copy(store.FilePath, store.FilePath + $".invalid-{DateTime.Now:yyyyMMddHHmmss}", false);
        try
        {
            await Coordinator.UpdateConfigAsync(
                config => draft.Normalize() with { Theme = config.Theme, CopySkippedFiles = config.CopySkippedFiles, LastEngine = config.LastEngine },
                updated => store.SaveAsync(updated));
            Config = Coordinator.Config; hasConfigurationError = false;
        }
        catch
        {
            // 保存失败时窗口仍显示草稿，方便重试；不写入协调者。
            Config = draft.Normalize() with { Theme = Config.Theme, CopySkippedFiles = Config.CopySkippedFiles, LastEngine = Config.LastEngine };
            throw;
        }
        await ProbeSelectedAsync();
    }
    public async Task<WorkerEvent> TestConnectionAsync(AppConfig draft)
    {
        if (draft.ValidateConnection() is { } error) throw new ArgumentException(error);
        WorkerEvent? result = null;
        await worker.ExecuteAsync(Request("probe", "nas") with { Config = draft }, e => result = e);
        return result ?? throw new IOException("没有收到连接测试结果。");
    }
    private CompressionOptions BuildOptions()
    {
        static int Integer(double value, string field)
        {
            if (!double.IsFinite(value) || value != Math.Truncate(value) || value > int.MaxValue || value < int.MinValue) throw new ArgumentException($"{field}需为有效整数。");
            return (int)value;
        }
        if (!Lossless && (!double.IsFinite(MaxSize) || MaxSize != Math.Truncate(MaxSize) || MaxSize < 0 || MaxSize > 9_007_199_254_740_991)) throw new ArgumentException("目标体积需为有效的非负整数字节。");
        var formats = new[] { "keep", "jpeg", "webp", "png" }; var resizes = new[] { "none", "long", "short", "width", "height" };
        if (FormatIndex < 0 || FormatIndex >= formats.Length || ResizeIndex < 0 || ResizeIndex >= resizes.Length) throw new ArgumentException("请选择格式和缩放方式。");
        return new()
        {
            TaskKind = TaskKind, Preset = Preset, Format = formats[FormatIndex], Resize = resizes[ResizeIndex], Quality = Lossless ? 90 : Integer(Quality, "质量"),
            Pixels = ResizeIndex == 0 ? 0 : Integer(Pixels, "尺寸"), MaxSize = Lossless ? 0 : (long)MaxSize,
            Threads = Integer(Threads, "线程数"), NoUpscale = ResizeIndex != 0 && NoUpscale, Lossless = Lossless, Recurse = Recurse,
            CopySkippedFiles = CopySkippedFiles && FolderSource && IsImageTask, DryRun = DryRun
        };
    }
}
