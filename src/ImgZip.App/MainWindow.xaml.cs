using System.Diagnostics;
using System.Text.Json;
using ImgZip.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace ImgZip.App;
public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    private readonly ConfigStore store;
    private readonly string[] initialPaths;
    private bool loaded;
    private bool allowClose;
    private bool showingClose;
    private bool synchronizingTheme;
    private bool synchronizingEngine;
    private bool synchronizingTaskKind;

    private readonly (int X, int Y)? cascadeOffset;
    private readonly CompressionTaskViewModel? recoveredTask;
    private readonly Action? onInitialized;
    public MainWindow(IWorkerClient worker, ConfigStore store, TaskCoordinator coordinator, string[] initialPaths, (int X, int Y)? cascadeOffset = null, CompressionTaskViewModel? recoveredTask = null, Action? onInitialized = null)
    {
        this.store = store;
        this.initialPaths = initialPaths;
        this.cascadeOffset = cascadeOffset;
        this.recoveredTask = recoveredTask;
        this.onInitialized = onInitialized;
        ViewModel = new MainViewModel(worker, store, Path.Combine(AppContext.BaseDirectory, "bin", "caesiumclt.exe"), action => DispatcherQueue.TryEnqueue(() => action()), null, coordinator);
        InitializeComponent();
        Root.DataContext = ViewModel;
        Title = "ImgZip · 图片压缩与 TS 封装";
        // 系统绘制的标准标题栏在深色下不受我们控制（DWM 属性在此环境无效），改为自绘标题栏。
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Closing += Window_Closing;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModel.Config)) ApplyTheme();
            else if (e.PropertyName is nameof(ViewModel.EngineIndex) or nameof(ViewModel.NasEligible) or nameof(ViewModel.CanEdit)) SyncEngineButtons();
            if (e.PropertyName is nameof(ViewModel.TaskKind) or nameof(ViewModel.HasMixedSourceKinds) or nameof(ViewModel.CanEdit)) SyncTaskKindButtons();
        };
        Root.ActualThemeChanged += (_, _) => ApplyCaptionTheme();
    }
    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (loaded) return;
        loaded = true;
        ApplyWindowPlacement();
        await Safe(async () =>
        {
            await ViewModel.InitializeAsync(); ApplyTheme();
            SyncEngineButtons();
            SyncTaskKindButtons();
            if (recoveredTask is not null) ViewModel.ClaimRecoveredTask(recoveredTask);
            else if (initialPaths.Length > 0) await ViewModel.SetSourcesAsync(initialPaths);
            onInitialized?.Invoke();
        });
    }
    private void ApplyTheme()
    {
        Root.RequestedTheme = ViewModel.Config.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        synchronizingTheme = true;
        ThemeSelector.SelectedIndex = ViewModel.Config.Theme switch { "light" => 1, "dark" => 2, _ => 0 };
        synchronizingTheme = false;
        ApplyCaptionTheme();
    }
    private void ApplyCaptionTheme()
    {
        var dark = Root.ActualTheme == ElementTheme.Dark;
        var foreground = dark ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(255, 31, 31, 31);
        var inactiveForeground = dark ? Windows.UI.Color.FromArgb(255, 148, 148, 148) : Windows.UI.Color.FromArgb(255, 120, 120, 120);
        var hoverBackground = dark ? Windows.UI.Color.FromArgb(255, 51, 51, 51) : Windows.UI.Color.FromArgb(255, 233, 233, 233);
        var pressedBackground = dark ? Windows.UI.Color.FromArgb(255, 68, 68, 68) : Windows.UI.Color.FromArgb(255, 214, 214, 214);
        // 标题栏本身由系统绘制：必须显式给背景/前景，否则系统主题与应用主题相反时会出现白底白图标。
        var barBackground = dark ? Windows.UI.Color.FromArgb(255, 31, 31, 31) : Windows.UI.Color.FromArgb(255, 243, 243, 243);
        AppWindow.TitleBar.BackgroundColor = barBackground;
        AppWindow.TitleBar.InactiveBackgroundColor = barBackground;
        AppWindow.TitleBar.ForegroundColor = foreground;
        AppWindow.TitleBar.InactiveForegroundColor = inactiveForeground;
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = foreground;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = inactiveForeground;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = hoverBackground;
        // 悬停/按下时系统默认前景色会与自定义底色冲突，必须显式给出对比色。
        AppWindow.TitleBar.ButtonHoverForegroundColor = foreground;
        AppWindow.TitleBar.ButtonPressedBackgroundColor = pressedBackground;
        AppWindow.TitleBar.ButtonPressedForegroundColor = foreground;
        try
        {
            // 自绘标题栏：给系统按钮预留右侧空间，并让标题栏随主题着色。
            // 注意：不要用 AppWindow.TitleBar.Height 覆盖 XAML 高度——该值是物理像素，
            // 在 150% 缩放下会让自绘标题栏比系统按钮区域高一截，文字看似底部对齐。
            // XAML 固定 32dip 与系统标题栏默认高度一致，会随 DPI 自动换算。
            AppTitleBar.Padding = new Thickness(0, 0, AppWindow.TitleBar.RightInset, 0);
            AppTitleBar.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(barBackground);
        }
        catch { }
    }
    private sealed record WindowState(int X, int Y, int W, int H);
    private string WindowStatePath => Path.Combine(store.DirectoryPath, "window-state.json");
    private WindowState? LoadWindowState()
    {
        try
        {
            if (!File.Exists(WindowStatePath)) return null;
            return JsonSerializer.Deserialize<WindowState>(File.ReadAllText(WindowStatePath));
        }
        catch { return null; }
    }
    private void SaveWindowPlacement()
    {
        try
        {
            Directory.CreateDirectory(store.DirectoryPath);
            var state = new WindowState(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
            File.WriteAllText(WindowStatePath, JsonSerializer.Serialize(state));
        }
        catch { }
    }
    private void ApplyWindowPlacement()
    {
        try
        {
            var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var saved = LoadWindowState();
            if (saved is not null && saved.W >= 320 && saved.H >= 240
                && DisplayArea.GetFromPoint(new PointInt32(saved.X + 40, saved.Y + 40), DisplayAreaFallback.None) is not null)
            {
                // 跟随上次位置；尺寸按当前工作区夹取，避免换了显示器/分辨率后超出屏幕。
                var w = Math.Min(saved.W, work.Width);
                var h = Math.Min(saved.H, work.Height);
                var x = Math.Clamp(saved.X, work.X, work.X + Math.Max(0, work.Width - w));
                var y = Math.Clamp(saved.Y, work.Y, work.Y + Math.Max(0, work.Height - h));
                // 多窗口时按级联偏移错开，避免全部叠在同一位置；超出工作区后回绕。
                if (cascadeOffset is { } offset)
                {
                    x = Math.Clamp(x + offset.X, work.X, work.X + Math.Max(0, work.Width - w));
                    y = Math.Clamp(y + offset.Y, work.Y, work.Y + Math.Max(0, work.Height - h));
                }
                AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
                return;
            }
            var logicalW = Math.Min(860, Math.Max(480, work.Width / scale - 40));
            var logicalH = Math.Min(740, Math.Max(360, work.Height / scale - 40));
            var width = (int)(logicalW * scale);
            var height = (int)(logicalH * scale);
            var defaultX = work.X + Math.Max(0, (work.Width - width) / 2);
            var defaultY = work.Y + Math.Max(0, (work.Height - height) / 2);
            if (cascadeOffset is { } cascade)
            {
                defaultX = Math.Clamp(defaultX + cascade.X, work.X, work.X + Math.Max(0, work.Width - Math.Min(width, work.Width)));
                defaultY = Math.Clamp(defaultY + cascade.Y, work.Y, work.Y + Math.Max(0, work.Height - Math.Min(height, work.Height)));
            }
            AppWindow.MoveAndResize(new RectInt32(defaultX, defaultY, Math.Min(width, work.Width), Math.Min(height, work.Height)));
        }
        catch { }
    }
    private async Task Safe(Func<Task> action)
    {
        try { await action(); } catch (Exception ex) { ViewModel.Message = ex.Message; }
    }
    private void InitializePicker(object picker) => WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
    private async void Files_Click(object sender, RoutedEventArgs e) => await Safe(async () =>
    {
        var picker = new FileOpenPicker(); InitializePicker(picker);
        foreach (var extension in new[] { ".jpg", ".jpeg", ".png", ".webp", ".ts" }) picker.FileTypeFilter.Add(extension);
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0) await ViewModel.SetSourcesAsync(files.Select(file => file.Path));
    });
    private async void Folder_Click(object sender, RoutedEventArgs e) => await Safe(async () =>
    {
        var picker = new FolderPicker(); picker.FileTypeFilter.Add("*"); InitializePicker(picker);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) await ViewModel.SetSourcesAsync([folder.Path]);
    });
    private void Source_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = ViewModel.CanEdit && e.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.Caption = "作为处理来源";
    }
    private async void Source_Drop(object sender, DragEventArgs e) => await Safe(async () =>
    {
        if (ViewModel.CanEdit && e.DataView.Contains(StandardDataFormats.StorageItems))
            await ViewModel.SetSourcesAsync((await e.DataView.GetStorageItemsAsync()).Select(item => item.Path));
    });
    private void Clear_Click(object sender, RoutedEventArgs e) => ViewModel.ClearSources();
    private async void CopySkippedFiles_Click(object sender, RoutedEventArgs e) =>
        await Safe(() => ViewModel.SetCopySkippedFilesAsync((sender as CheckBox)?.IsChecked == true));
    private void Preset_Click(object sender, RoutedEventArgs e) => ViewModel.SelectPreset((string)((FrameworkElement)sender).Tag);
    private async void Start_Click(object sender, RoutedEventArgs e) => await Safe(ViewModel.StartAsync);
    private async void Cancel_Click(object sender, RoutedEventArgs e) => await Safe(ViewModel.CancelAsync);
    private async void Inspect_Click(object sender, RoutedEventArgs e) => await Safe(ViewModel.InspectAsync);
    private static CompressionTaskViewModel? TaskOf(object sender) => (sender as FrameworkElement)?.DataContext as CompressionTaskViewModel;
    private async void TaskCancel_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } task) await Safe(() => ViewModel.CancelTaskAsync(task));
    }
    private async void TaskInspect_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } task) await Safe(() => ViewModel.InspectTaskAsync(task));
    }
    private async void TaskResume_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } task) await Safe(() => ViewModel.ResumeTaskAsync(task));
    }
    private async void TaskOpen_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } task) await OpenFolderAsync(task.OpenOutputPath);
    }
    private async void TaskFailures_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } task) await ShowFailuresAsync(task.Failures);
    }
    private void SyncEngineButtons()
    {
        synchronizingEngine = true;
        try
        {
            EnginePcButton.IsChecked = ViewModel.EngineIndex == 0;
            EngineNasButton.IsChecked = ViewModel.EngineIndex == 1;
            EnginePcButton.IsEnabled = ViewModel.CanEdit;
            EngineNasButton.IsEnabled = ViewModel.CanEdit && ViewModel.NasEligible;
        }
        finally { synchronizingEngine = false; }
    }
    private async void EngineButton_Click(object sender, RoutedEventArgs e)
    {
        if (synchronizingEngine) return;
        var index = (sender as FrameworkElement)?.Tag as string == "nas" ? 1 : 0;
        if (index == 1 && !ViewModel.NasEligible) { SyncEngineButtons(); return; }
        if (ViewModel.EngineIndex != index)
        {
            ViewModel.EngineIndex = index;
            // 点击即记：下一次拖入来源时 last 模式能立刻沿用这次的选择。
            await Safe(() => ViewModel.SetLastEngineAsync(index == 1 ? "nas" : "pc"));
            if (loaded) await Safe(ViewModel.ProbeSelectedAsync);
        }
        SyncEngineButtons();
    }
    private void SyncTaskKindButtons()
    {
        synchronizingTaskKind = true;
        try
        {
            TaskImageButton.IsChecked = ViewModel.IsImageTask;
            TaskRemuxTsButton.IsChecked = ViewModel.IsRemuxTsTask;
            TaskImageButton.IsEnabled = ViewModel.CanEdit;
            TaskRemuxTsButton.IsEnabled = ViewModel.CanEdit;
        }
        finally { synchronizingTaskKind = false; }
    }
    private void TaskKindButton_Click(object sender, RoutedEventArgs e)
    {
        if (synchronizingTaskKind) return;
        var kind = (sender as FrameworkElement)?.Tag as string == "remux-ts" ? "remux-ts" : "image";
        ViewModel.SelectTaskKind(kind);
        SyncTaskKindButtons();
    }
    private async void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!loaded || synchronizingTheme) return;
        await Safe(() => ViewModel.SetThemeAsync(ThemeSelector.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "system" }));
    }
    private async void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        await OpenFolderAsync(ViewModel.OpenOutputPath);
    }
    private async Task OpenFolderAsync(string path)
    {
        try
        {
            var exists = await Task.Run(() => Directory.Exists(path));
            if (!exists) { ViewModel.Message = "输出目录当前不可访问，请检查共享连接。"; return; }
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add(path);
            Process.Start(start)?.Dispose();
        }
        catch (Exception ex) { ViewModel.Message = ex.Message; }
    }
    private async void Failures_Click(object sender, RoutedEventArgs e) => await ShowFailuresAsync(ViewModel.Failures);
    private async Task ShowFailuresAsync(IEnumerable<string> failures) => await Safe(async () =>
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = ViewModel.IsRemuxTsTask ? "未完成的视频" : "未完成的图片", CloseButtonText = "关闭",
            Content = new ScrollViewer { MaxHeight = 350, Content = new TextBlock { Text = string.Join("\n\n", failures), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } }
        };
        await dialog.ShowAsync();
    });
    private async void Settings_Click(object sender, RoutedEventArgs e) => await Safe(async () =>
    {
        var dialog = new SettingsDialog(ViewModel, WinRT.Interop.WindowNative.GetWindowHandle(this)) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
        await dialog.ShowAsync();
    });
    private async void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        SaveWindowPlacement();
        if (allowClose)
        {
            ViewModel.Coordinator.ReleaseTerminal(ViewModel.CurrentTask?.JobId);
            ViewModel.Attachment.Dispose();
            return;
        }
        // 点 X 直接强制关闭本窗口的任务：杀进程树、清暂存、写终态。
        // 只结束这个窗口自己那一个任务——其他窗口的任务不受影响。
        if (!ViewModel.CurrentTaskUnfinished)
        {
            ViewModel.Coordinator.ReleaseTerminal(ViewModel.CurrentTask?.JobId);
            ViewModel.Attachment.Dispose();
            return;
        }
        args.Cancel = true;
        if (showingClose) return;
        showingClose = true;
        try
        {
            var report = await ViewModel.ForceCloseAsync();
            if (!report.FullyStopped || report.CleanupErrors.Count > 0)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                    Title = "任务关闭未完全确认",
                    Content = new TextBlock { Text = ViewModel.Message, TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = "仍要关闭",
                    CloseButtonText = "留在此窗口"
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            allowClose = true;
            ViewModel.Coordinator.ReleaseTerminal(ViewModel.CurrentTask?.JobId);
            ViewModel.Attachment.Dispose();
            Close();
        }
        catch (Exception ex) { ViewModel.Message = $"关闭失败：{ex.Message}"; }
        finally { showingClose = false; }
    }
}
