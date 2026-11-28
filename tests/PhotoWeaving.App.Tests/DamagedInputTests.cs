using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Damaged project, source and recovery files through the view model. Every case
/// ends with a message from the resources or an error state of the source, the open project as it was, the damaged
/// file not rewritten and no exception.
/// </summary>
public sealed class DamagedInputTests(ITestOutputHelper output)
{
    private static readonly string[] ProjectErrorKeys =
    [
        "ProjectFile_Error_NotFound", "ProjectFile_Error_Unreadable", "ProjectFile_Error_NotProjectFile",
        "ProjectFile_Error_NewerVersion", "ProjectFile_Error_Corrupt", "ProjectFile_Error_InvalidModel",
    ];

    private static readonly string[] ImportErrorKeys =
    [
        "Import_Error_UnsupportedFormat", "Import_Error_Corrupt", "Import_Error_TooLarge", "Import_Error_Cmyk",
        "Import_Error_Inaccessible",
    ];

    /// <summary>Damages <paramref name="bytes"/> the way a broken copy or a crashed writer would.</summary>
    internal static byte[] Damage(byte[] bytes, string damage)
    {
        switch (damage)
        {
            case "empty":
                return [];
            case "truncated":
                return bytes[..(bytes.Length / 2)];
            case "garbage":
                var copy = bytes.ToArray();
                var rng = new Random(11);
                for (var i = copy.Length / 3; i < Math.Min(copy.Length, copy.Length / 3 + 64); i++) copy[i] = (byte)rng.Next(256);
                return copy;
            case "not-json":
                return [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3];
            case "noise":
                var noise = new byte[4096];
                new Random(5).NextBytes(noise);
                return noise;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, null);
        }
    }

    private static void AssertMessage(ScriptedDialogs dialogs, string titleKey, string fileName, string[] reasonKeys)
    {
        var (title, message) = Assert.Single(dialogs.Messages);
        Assert.Equal(Localizer.Instance[titleKey], title);
        var expected = reasonKeys.Select(k => $"{fileName}: {Localizer.Instance[k]}").ToArray();
        Assert.Contains(message, expected);
    }

    /// <summary>Current project: one ready source and a strip set, saved to <c>current.pweave</c>.</summary>
    private static async Task<(string Project, string Source)> SavedProjectAsync(ProjectWorld w)
    {
        var source = w.WriteImage("img/a.png", 240, 160, 200, 60, 60);
        await w.ImportAsync(source);
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        await w.UntilReady(1);
        w.Dialogs.SavePath = w.PathIn("current.pweave");
        Assert.True(await w.Vm.SaveAsAsync());
        return (w.PathIn("current.pweave"), source);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("garbage")]
    [InlineData("not-json")]
    public void Damaged_project_file_shows_a_message_and_keeps_the_open_project(string damage) => ProjectWorld.Run(async w =>
    {
        Localizer.Instance.SetCulture(Localizer.Polish);
        var (current, source) = await SavedProjectAsync(w);
        var sourceSum = ProjectWorld.Sha256(source);
        var damaged = w.PathIn("other.pweave");
        File.WriteAllBytes(damaged, Damage(File.ReadAllBytes(current), damage));
        var damagedBytes = File.ReadAllBytes(damaged);
        var before = w.Vm.Project;
        var undo = w.Vm.UndoCount;

        w.Dialogs.OpenPath = damaged;
        Assert.False(await w.Vm.OpenAsync());

        AssertMessage(w.Dialogs, "Open_Failed_Title", "other.pweave", ProjectErrorKeys);
        Assert.Same(before, w.Vm.Project);
        Assert.Equal(current, w.Vm.FilePath);
        Assert.False(w.Vm.IsDirty);
        Assert.Equal(undo, w.Vm.UndoCount);
        Assert.Equal(SourceItemState.Ready, Assert.Single(w.Sources.Items).State);
        Assert.Equal(damagedBytes, File.ReadAllBytes(damaged));
        Assert.Equal(sourceSum, ProjectWorld.Sha256(source));
    });

    /// <summary>
    /// <paramref name="outcome"/>: "message" when the header check at import rejects the file, "failed" when the header
    /// is readable and the source fails while its proxy is read (each case has one expected result).
    /// </summary>
    [Theory]
    [InlineData("empty.png", "empty", "message")]
    [InlineData("cut.png", "truncated", "failed")]
    [InlineData("cut.jpg", "truncated", "failed")]
    [InlineData("noise.jpg", "noise", "message")]
    [InlineData("noise.tif", "noise", "message")]
    [InlineData("hole.png", "garbage", "failed")]
    public void Damaged_source_file_gives_a_message_or_an_error_state_and_stays_unchanged(string name, string damage, string outcome) =>
        ProjectWorld.Run(async w =>
        {
            Localizer.Instance.SetCulture(Localizer.Polish);
            var good = w.WriteImage("img/good.png", 240, 160, 60, 200, 60);
            await w.ImportAsync(good);
            await w.UntilReady(1);
            var template = Path.GetExtension(name) == ".png"
                ? w.WriteImage("img/template.png", 640, 480, 30, 30, 220)
                : w.WriteImage("img/template.jpg", 640, 480, 30, 30, 220);
            var bad = w.PathIn("bad", name);
            Directory.CreateDirectory(Path.GetDirectoryName(bad)!);
            File.WriteAllBytes(bad, Damage(File.ReadAllBytes(template), damage));
            var badSum = ProjectWorld.Sha256(bad);
            var goodSum = ProjectWorld.Sha256(good);
            var before = w.Vm.Project;

            await w.ImportAsync(bad);

            Assert.Contains(outcome, new[] { "message", "failed" });
            if (outcome == "message")
            {
                AssertMessage(w.Dialogs, "Import_Failed_Title", name, ImportErrorKeys);
                Assert.Same(before, w.Vm.Project);
                output.WriteLine($"{name}: message {w.Dialogs.Messages[0].Message}");
            }
            else
            {
                // The header was readable: the source is added and fails while its proxy is read.
                Assert.Empty(w.Dialogs.Messages);
                Assert.Equal(2, w.Vm.Project.Sources.Count);
                Assert.Equal(before.Sources[0], w.Vm.Project.Sources[0]);
                Assert.Equal(before.Canvas, w.Vm.Project.Canvas);
                var row = w.Sources.Items[1];
                await UiAsync.Until(() => row.State == SourceItemState.Failed, $"failed state (now {row.State})");
                Assert.True(row.IsError);
                Assert.Contains(row.DetailText, ImportErrorKeys.Select(k => Localizer.Instance[k]));
                Assert.Null(w.Sources.GetProxy(row.Id));
                output.WriteLine($"{name}: added, state {row.State}, {row.DetailText}");
                Assert.True(w.Vm.Undo());
                Assert.Equal(before, w.Vm.Project);
            }
            Assert.Equal(SourceItemState.Ready, w.Sources.Items[0].State);
            Assert.NotNull(w.Sources.GetProxy(before.Sources[0].Id));
            Assert.Equal(badSum, ProjectWorld.Sha256(bad));
            Assert.Equal(goodSum, ProjectWorld.Sha256(good));
        });

    [Fact]
    public void Source_damaged_after_saving_opens_in_an_error_state_without_touching_the_file() => ProjectWorld.Run(async w =>
    {
        var (project, source) = await SavedProjectAsync(w);
        Assert.True(await w.Vm.NewAsync());
        await w.Vm.DisposeAsync();
        File.WriteAllBytes(source, Damage(File.ReadAllBytes(source), "truncated"));
        var sum = ProjectWorld.Sha256(source);

        var dialogs = new ScriptedDialogs { OpenPath = project };
        var vm = w.Restart(dialogs);
        try
        {
            Assert.True(await vm.OpenAsync());
            var row = Assert.Single(vm.Sources.Items);
            await UiAsync.Until(() => row.State is SourceItemState.Failed or SourceItemState.Missing, $"error state (now {row.State})");
            Assert.True(row.IsError);
            Assert.True(row.CanRelink);
            Assert.False(vm.IsDirty);
            Assert.Empty(dialogs.Messages);
            Assert.Equal(ProjectFile.Load(project).Project, vm.Project);
        }
        finally
        {
            await vm.DisposeAsync();
        }
        Assert.Equal(sum, ProjectWorld.Sha256(source));
    });

    [Theory]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("not-json")]
    public void Damaged_recovery_file_at_start_is_skipped_with_a_message(string damage) => ProjectWorld.Run(async w =>
    {
        Localizer.Instance.SetCulture(Localizer.Polish);
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(AutosaveOutcome.Written, w.Vm.AutosaveTick());
        var recovery = w.Vm.LastAutosavePath!;
        await w.Vm.DisposeAsync(); // crash: the recovery file stays
        File.WriteAllBytes(recovery, Damage(File.ReadAllBytes(recovery), damage));
        var bytes = File.ReadAllBytes(recovery);

        var dialogs = new ScriptedDialogs { Recover = RecoveryAnswer.Recover };
        var vm = w.Restart(dialogs);
        try
        {
            var empty = vm.Project;
            Assert.False(await vm.OfferStartupRecoveryAsync());
            Assert.Single(dialogs.RecoveryOffers);
            AssertMessage(dialogs, "Recovery_Failed_Title", Path.GetFileName(recovery), ProjectErrorKeys);
            Assert.Same(empty, vm.Project);
            Assert.False(vm.IsDirty);
            Assert.Null(vm.FilePath);
        }
        finally
        {
            await vm.DisposeAsync();
        }
        Assert.Equal(bytes, File.ReadAllBytes(recovery));
    });

    [Fact]
    public void Damaged_recovery_file_of_an_opened_project_falls_back_to_the_project_file() => ProjectWorld.Run(async w =>
    {
        var (project, _) = await SavedProjectAsync(w);
        var saved = w.Vm.Project;
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(AutosaveOutcome.Written, w.Vm.AutosaveTick());
        var recovery = w.Vm.LastAutosavePath!;
        await w.Vm.DisposeAsync();
        File.WriteAllBytes(recovery, Damage(File.ReadAllBytes(recovery), "garbage"));
        File.SetLastWriteTimeUtc(recovery, File.GetLastWriteTimeUtc(project).AddMinutes(1));

        var dialogs = new ScriptedDialogs { Recover = RecoveryAnswer.Recover, OpenPath = project };
        var vm = w.Restart(dialogs);
        try
        {
            Assert.True(await vm.OpenAsync());
            Assert.Single(dialogs.RecoveryOffers);
            AssertMessage(dialogs, "Recovery_Failed_Title", Path.GetFileName(recovery), ProjectErrorKeys);
            Assert.Equal(saved, vm.Project);
            Assert.Equal(project, vm.FilePath);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            await vm.DisposeAsync();
        }
    });
}
