using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia.Headless;
using NetVips;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;

namespace PhotoWeaving.App.Tests;

/// <summary>Async test bodies on the headless UI thread: awaits resume on the dispatcher, so posted jobs keep running.</summary>
internal static class UiAsync
{
    public static void Run(Func<Task> body, int timeoutSeconds = 60)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(UiAsync).Assembly)
            .Dispatch(async () =>
            {
                await body();
                return true;
            }, cts.Token)
            .GetAwaiter().GetResult();
    }

    /// <summary>Yields to the dispatcher until <paramref name="condition"/> holds.</summary>
    public static async Task Until(Func<bool> condition, string what, int timeoutMs = 20000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Timed out after {timeoutMs} ms waiting for: {what}");
            await Task.Delay(10);
        }
    }
}

/// <summary>Clock moved by hand; timers fire synchronously inside <see cref="Advance"/>.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by)
    {
        var target = _now + by;
        while (true)
        {
            var next = _timers.Where(t => t.Due is { } d && d <= target).OrderBy(t => t.Due).FirstOrDefault();
            if (next is null) break;
            _now = next.Due!.Value;
            next.Fire();
        }
        _now = target;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period;

        public DateTimeOffset? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            return true;
        }

        public void Fire()
        {
            Due = _period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan ? Due + _period : null;
            callback(state);
        }

        public void Dispose()
        {
            Due = null;
            clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Scripted <see cref="IProjectDialogs"/>: answers set by the test, every message recorded.</summary>
internal sealed class ScriptedDialogs : IProjectDialogs
{
    public string? OpenPath { get; set; }
    public string? SavePath { get; set; }
    public IReadOnlyList<string> SourceFiles { get; set; } = [];
    public string? RelinkTarget { get; set; }
    public SaveChangesAnswer SaveChanges { get; set; } = SaveChangesAnswer.Cancel;
    public RecoveryAnswer Recover { get; set; } = RecoveryAnswer.Later;
    public int SourcePickerCalls { get; private set; }
    public int SaveQuestions { get; private set; }
    public List<RecoveryCandidate> RecoveryOffers { get; } = [];
    public List<(string Title, string Message)> Messages { get; } = [];

    public Task<string?> PickProjectToOpenAsync() => Task.FromResult(OpenPath);
    public Task<string?> PickProjectToSaveAsync(string suggestedFileName) => Task.FromResult(SavePath);

    public Task<IReadOnlyList<string>> PickSourceFilesAsync()
    {
        SourcePickerCalls++;
        return Task.FromResult(SourceFiles);
    }

    public Task<string?> PickRelinkTargetAsync(string missingPath) => Task.FromResult(RelinkTarget);

    public Task<SaveChangesAnswer> AskSaveChangesAsync(string projectName)
    {
        SaveQuestions++;
        return Task.FromResult(SaveChanges);
    }

    public Task<RecoveryAnswer> AskRecoverAsync(RecoveryCandidate candidate)
    {
        RecoveryOffers.Add(candidate);
        return Task.FromResult(Recover);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        Messages.Add((title, message));
        return Task.CompletedTask;
    }
    public string? ExportFolder { get; set; }
    public string? CacheDirectory { get; set; }
    public bool ReplaceFiles { get; set; }
    public List<IReadOnlyList<string>> OverwriteQuestions { get; } = [];

    public Task<string?> PickExportFolderAsync(string currentFolder) => Task.FromResult(ExportFolder);
    public Task<string?> PickCacheDirectoryAsync(string currentDirectory) => Task.FromResult(CacheDirectory);

    public Task<bool> ConfirmOverwriteAsync(IReadOnlyList<string> fileNames)
    {
        OverwriteQuestions.Add(fileNames);
        return Task.FromResult(ReplaceFiles);
    }

    /// <summary>Answer to the question before clearing unused cache files.</summary>
    public bool ClearCache { get; set; }

    public int ClearCacheQuestions { get; private set; }

    public Task<bool> ConfirmClearUnusedCacheAsync()
    {
        ClearCacheQuestions++;
        return Task.FromResult(ClearCache);
    }
}

/// <summary>
/// One test's world: a temporary root with generated images, application settings (cache and recovery inside the
/// root), scripted dialogs, a manual clock and the project view model. Create and dispose on the UI thread.
/// </summary>
internal sealed class ProjectWorld : IAsyncDisposable
{
    private readonly DirectoryInfo _root;

    public ProjectWorld()
    {
        _root = Directory.CreateTempSubdirectory("pw-project-");
        Settings = AppSettings.Defaults(Path.Combine(_root.FullName, "app"));
        Vm = new ProjectViewModel(Settings, Dialogs, Clock);
    }

    public string Root => _root.FullName;
    public AppSettings Settings { get; }
    public ScriptedDialogs Dialogs { get; } = new();
    public ManualClock Clock { get; } = new();
    public ProjectViewModel Vm { get; }
    public SourcesViewModel Sources => Vm.Sources;

    public string PathIn(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>Second view model on the same settings (a restart after a crash).</summary>
    public ProjectViewModel Restart(ScriptedDialogs dialogs) => new(Settings, dialogs, Clock);

    /// <summary>Flat RGB image in the root; the extension picks the format (PNG lossless, JPEG q 95).</summary>
    public string WriteImage(string name, int width, int height, byte r, byte g, byte b)
    {
        var path = PathIn(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = (Image.Black(width, height, bands: 3) + new double[] { r, g, b }).Cast(Enums.BandFormat.Uchar);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".png": image.Pngsave(path, compression: 1); break;
            case ".jpg": image.Jpegsave(path, q: 95); break;
            default: throw new ArgumentException("Unsupported test image extension.", nameof(name));
        }
        return path;
    }

    public async Task ImportAsync(params string[] files)
    {
        Dialogs.SourceFiles = files;
        await Sources.ImportAsync();
    }

    public Task UntilReady(int count) => UiAsync.Until(
        () => Sources.Items.Count == count && Sources.Items.All(i => i.State == SourceItemState.Ready),
        $"{count} sources ready (now: {string.Join(", ", Sources.Items.Select(i => i.State))})");

    public static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    public async ValueTask DisposeAsync()
    {
        await Vm.DisposeAsync();
        Localizer.Instance.SetCulture(Localizer.English);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _root.Delete(recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(50);
            }
        }
    }

    /// <summary>Runs <paramref name="body"/> in a fresh world on the UI thread and disposes it afterwards.</summary>
    public static void Run(Func<ProjectWorld, Task> body) => UiAsync.Run(async () =>
    {
        var world = new ProjectWorld();
        try
        {
            await body(world);
        }
        finally
        {
            await world.DisposeAsync();
        }
    });
}
