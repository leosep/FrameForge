using Microsoft.Win32;
using Xunit;

namespace FrameForge.Tests;

// Uses a temporary backup folder and the HKCU\Software\FrameForgeTests key only: no real tweak is applied.
public sealed class EngineTests : IDisposable
{
    const string Sub = @"Software\FrameForgeTests";
    const string Key = @"HKCU\" + Sub;
    readonly string dir = Path.Combine(Path.GetTempPath(), "FrameForgeTests-" + Guid.NewGuid().ToString("N"));
    static void Quiet(string _) { }

    public EngineTests() { Wipe(); Directory.CreateDirectory(dir); Engine.Dir = dir; Engine.Load(); }
    public void Dispose() { Wipe(); Directory.Delete(dir, true); }
    static void Wipe() => Registry.CurrentUser.DeleteSubKeyTree(Sub, false);

    static object? Get(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Sub);
        return k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }
    static void Set(string name, object value, RegistryValueKind kind)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Sub);
        k.SetValue(name, value, kind);
    }
    static Tweak New(string name = "t") => new() { Name = name };
    string FileOf(string name) => Path.Combine(dir, name);

    [Fact]
    public void SelfTestPasses()
    {
        var log = new List<string>();
        Assert.True(Engine.SelfTest(log.Add), string.Join("\n", log));
    }

    public static TheoryData<object, RegistryValueKind> Originals => new()
    {
        { 7, RegistryValueKind.DWord },
        { -1, RegistryValueKind.DWord },
        { 1L << 40, RegistryValueKind.QWord },
        { "ñ", RegistryValueKind.String },
        { "%TEMP%\\x", RegistryValueKind.ExpandString },
        { new[] { "a", "b c" }, RegistryValueKind.MultiString },
        { new byte[] { 0, 255 }, RegistryValueKind.Binary },
    };

    [Theory, MemberData(nameof(Originals))]
    public void RevertRestoresValueAndTypeAfterReapplyAndRestart(object original, RegistryValueKind kind)
    {
        Set("v", original, kind);
        var t = New().D(Key, "v", 1);
        Engine.Apply(t, Quiet);
        Engine.Apply(t, Quiet); // must not take our own value as the original
        Engine.Load();          // as after restarting the app
        Assert.True(Engine.IsApplied(t));
        Engine.Revert(t, Quiet);
        Assert.Equal(original, Get("v"));
        using var k = Registry.CurrentUser.OpenSubKey(Sub);
        Assert.Equal(kind, k!.GetValueKind("v"));
        Assert.False(Engine.HasBackup(t));
    }

    [Fact]
    public void RevertRecreatesADeletedKey()
    {
        Set("v", 7, RegistryValueKind.DWord);
        var t = New().D(Key, "v", 1);
        Engine.Apply(t, Quiet);
        Wipe();
        Engine.Revert(t, Quiet);
        Assert.Equal(7, Get("v"));
    }

    [Fact]
    public void FailedApplyCanStillBeReverted()
    {
        var t = New().D(Key, "v", 1).Do("exit 3").Undo($"reg add {Key} /v undone /d yes /f");
        var ex = Assert.Throws<InvalidOperationException>(() => Engine.Apply(t, Quiet));
        Assert.Contains("exit code 3", ex.Message);
        Engine.Load();
        Assert.True(Engine.HasBackup(t));
        Engine.Revert(t, Quiet);
        Assert.Null(Get("v"));
        Assert.Equal("yes", Get("undone"));
    }

    [Fact]
    public void FailedRevertKeepsTheOriginalForARetry()
    {
        File.WriteAllText(FileOf("cmdbackup.json"), """{"Applied::t":"x","Orig":"saved"}""");
        Engine.Load();
        var bad = New().Undo("echo {orig:Orig:def}", "exit 1");
        Assert.Throws<InvalidOperationException>(() => Engine.Revert(bad, Quiet));
        Assert.Equal("saved", Engine.SubstituteOrig("{orig:Orig:def}", new()));
        Engine.Revert(New().Undo("echo {orig:Orig:def}"), Quiet);
        Assert.Equal("def", Engine.SubstituteOrig("{orig:Orig:def}", new()));
    }

    [Fact]
    public void UnsafeSavedValueIsNotPutInACommand()
    {
        File.WriteAllText(FileOf("cmdbackup.json"), """{"Orig":"1 & calc"}""");
        Engine.Load();
        Assert.Equal("def", Engine.SubstituteOrig("{orig:Orig:def}", new()));
    }

    [Fact]
    public void DamagedBackupIsRecoveredAndKept()
    {
        Set("v", 7, RegistryValueKind.DWord);
        var t = New().D(Key, "v", 1);
        Engine.Apply(t, Quiet); // saves twice: the previous copy already has the original
        File.WriteAllText(FileOf("backup.json"), "{\"trunc");
        Engine.Load();
        Assert.NotEmpty(Engine.Warnings);
        Assert.Single(Directory.GetFiles(dir, "backup.json.corrupt-*"));
        Engine.Revert(t, Quiet);
        Assert.Equal(7, Get("v"));
    }

    [Fact]
    public void NothingChangesIfBackupsCannotBeRead()
    {
        File.WriteAllText(FileOf("backup.json"), "{}");
        using (new FileStream(FileOf("backup.json"), FileMode.Open, FileAccess.Read, FileShare.None)) Engine.Load();
        Assert.NotNull(Engine.LoadError);
        Assert.Throws<InvalidOperationException>(() => Engine.Apply(New().D(Key, "v", 1), Quiet));
        Assert.Null(Get("v"));
    }

    [Fact]
    public void NothingChangesIfBackupsCannotBeSaved()
    {
        Directory.CreateDirectory(FileOf("backup.json.tmp")); // blocks the write
        Assert.ThrowsAny<Exception>(() => Engine.Apply(New().D(Key, "v", 1), Quiet));
        Assert.Null(Get("v"));
    }

    [Fact]
    public void BackupsFromVersion102StillRevert()
    {
        Set("v", 1, RegistryValueKind.DWord);
        File.WriteAllText(FileOf("backup.json"), """{"HKCU\\Software\\FrameForgeTests|v":{"Existed":true,"Kind":4,"Value":"7"}}""");
        Engine.Load();
        var t = New().D(Key, "v", 1);
        Assert.True(Engine.HasBackup(t));
        Engine.Revert(t, Quiet);
        Assert.Equal(7, Get("v"));
    }

    [Fact]
    public void SharedStringsKeepOtherSettings()
    {
        Set("v", "VRROptimizeEnable=1;SwapEffectUpgradeEnable=0;", RegistryValueKind.String);
        var t = New().Pairs(Key, "v", "SwapEffectUpgradeEnable=1;");
        Engine.Apply(t, Quiet);
        Assert.Equal("VRROptimizeEnable=1;SwapEffectUpgradeEnable=1;", Get("v"));
        Engine.Revert(t, Quiet);
        Assert.Equal("VRROptimizeEnable=1;SwapEffectUpgradeEnable=0;", Get("v"));
    }

    [Theory]
    [InlineData(null, "~ NEW")]
    [InlineData("~ RUNASADMIN", "~ RUNASADMIN NEW")]
    [InlineData("WIN8RTM", "~ WIN8RTM NEW")]
    [InlineData("~ new", "~ new")]
    public void CompatibilityFlagsAreAdded(string? current, string expected)
        => Assert.Equal(expected, Engine.Merged(new(Key, "v", "~ NEW", RegistryValueKind.String, Merge.Flags), current));

    [Theory]
    [InlineData("Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance)", "High performance")]
    [InlineData("GUID de plan de energía: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (Alto rendimiento (PC))\r\n", "Alto rendimiento (PC)")]
    public void ActivePlanIsParsed(string output, string name)
        => Assert.Equal(("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", name), Engine.ParseActiveScheme(output));

    [Fact]
    public void ActivePlanIsReadFromThisPc()
        => Assert.NotEmpty(Engine.ParseActiveScheme(Engine.Run("powercfg /getactivescheme").Output).Guid);

    [Theory]
    [InlineData("identifier {current}\r\ndisabledynamictick      Yes\r\n", "yes")]
    [InlineData("disabledynamictick      Sí", "yes")]
    [InlineData("disabledynamictick      No", "no")]
    [InlineData("nx      OptIn", null)]
    public void BcdFlagIsParsed(string output, string? expected)
        => Assert.Equal(expected, Engine.ParseBcdFlag(output, "disabledynamictick"));

    [Fact]
    public void ServiceStartTokenIsReadFromTheRegistry()
    {
        Assert.Contains(Engine.ServiceStartToken("EventLog"), new[] { "auto", "delayed-auto" });
        Assert.Null(Engine.ServiceStartToken("FrameForgeNoSuchService"));
    }

    [Fact]
    public void RunReportsPowerShellErrorsAsText()
    {
        var r = Engine.Run("ps:Get-Item 'C:\\no-such-item-ff'; 'continued'");
        Assert.NotEqual(0, r.ExitCode);
        Assert.DoesNotContain("CLIXML", r.Output);
        Assert.DoesNotContain("continued", r.Output);
        Assert.Contains("no-such-item-ff", r.Output);
    }

    [Fact]
    public void RunTimesOutAndDoesNotWaitForInput()
    {
        Assert.Throws<TimeoutException>(() => Engine.Run("ping -n 30 127.0.0.1", 500));
        Assert.NotNull(Engine.Run("set /p x=Question?", 20000));
    }

    [Fact]
    public void CleanOnlyDeletesOldFilesOutsideDotnetFolder()
    {
        string root = FileOf("tmp"), old = Path.Combine(root, "a", "b", "old.tmp"), recent = Path.Combine(root, "c", "new.tmp"), lib = Path.Combine(root, ".net", "App", "lib.dll");
        foreach (var f in new[] { old, recent, lib }) { Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, "1234"); }
        var past = DateTime.UtcNow.AddDays(-5);
        foreach (var p in new[] { old, lib }) { File.SetCreationTimeUtc(p, past); File.SetLastWriteTimeUtc(p, past); }
        foreach (var p in new[] { Path.Combine(root, "a", "b"), Path.Combine(root, "a") }) { Directory.SetCreationTimeUtc(p, past); Directory.SetLastWriteTimeUtc(p, past); }
        Assert.Equal(4, Engine.CleanDir(root, DateTime.UtcNow.AddDays(-1)));
        Assert.False(Directory.Exists(Path.Combine(root, "a")));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(lib));
    }

    [Fact]
    public void OptimizedGamesAreFoundForRevertAll()
    {
        File.WriteAllText(FileOf("backup.json"), """{"HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers|D:\\Games\\x.exe":{"Existed":false,"Kind":0,"Value":null}}""");
        Engine.Load();
        Assert.Equal(@"D:\Games\x.exe", Assert.Single(Engine.OptimizedGames()).Name);
    }

    [Fact]
    public void CatalogIsConsistent()
    {
        var all = TweakCatalog.All();
        Assert.Equal(25, all.Count);
        Assert.Equal(all.Count, all.Select(t => t.Name).Distinct().Count());
        Assert.All(all, t => Assert.True(t.Reg.Count + t.ApplyCmds.Count > 0, t.Name));
        Assert.All(all, t => Assert.Equal(t.ApplyCmds.Count > 0, t.RevertCmds.Count > 0));
        var values = all.SelectMany(t => t.Reg).Select(r => r.Path + "|" + r.Name).ToList();
        Assert.Equal(values.Count, values.Distinct(StringComparer.OrdinalIgnoreCase).Count()); // a shared value would break revert
        Assert.All(all.SelectMany(t => t.RevertCmds), c => Assert.DoesNotContain("{orig", Engine.SubstituteOrig(c, new())));
    }
}
