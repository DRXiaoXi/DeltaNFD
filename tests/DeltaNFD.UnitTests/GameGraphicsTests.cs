using System.Text;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests;

public sealed class GameGraphicsTests
{
    const string Header = "[/Script/GPGlobalDefines.ClientVideoSettingHD]";

    [Theory]
    [InlineData(0, "False")]
    [InlineData(1, "True")]
    [InlineData(2, "True")]
    public void SyncOnlyTheVideoSection(int mode, string value)
    {
        var data = Encoding.UTF8.GetBytes("\uFEFF" + Header + "\r\n中文=不变\r\nnvidiareflex =False\r\nNVIDIAReflex=True\r\nNVIDIAReflexMode=0\r\n[Other]\r\nNVIDIAReflex=False");
        var edited = GameGraphics.Reflex(data, mode, out _);
        Assert.Equal("\uFEFF" + Header + $"\r\nNVIDIAReflexMode={mode}\r\nNVIDIAReflex={value}\r\n中文=不变\r\n[Other]\r\nNVIDIAReflex=False", Encoding.UTF8.GetString(edited));
        Assert.Equal(edited, GameGraphics.Reflex(edited, mode, out _));
        Assert.Equal("\uFEFF" + Header + $"\r\nNVIDIAReflexMode={mode}\r\n中文=不变\r\n[Other]\r\nNVIDIAReflex=False",
            Encoding.UTF8.GetString(GameGraphics.Reflex(edited, -1, out _)));
    }

    [Fact]
    public void RejectUnknownOrRepeatedSection()
    {
        foreach (var text in new[] { "[Other]", Header + "\n" + Header, Header + "\0" })
            Assert.Throws<IOException>(() => GameGraphics.Reflex(Encoding.UTF8.GetBytes(text), 1, out _));
    }

    [Fact]
    public void BackupConflictAndUndo()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "UserSystemSettingHD.ini");
            var original = Header + "\nQuality=3\n";
            File.WriteAllText(file, original);
            var hash = GameGraphics.Hash(file);
            GameGraphics.Apply(file, hash, 2, null);
            Assert.Equal(original, File.ReadAllText(Assert.Single(Directory.GetFiles(dir.FullName, "*.bak"))));
            Assert.Throws<IOException>(() => GameGraphics.Apply(file, hash, 0, null));
            GameGraphics.Apply(file, GameGraphics.Hash(file), -1, null);
            Assert.Equal(Header + "\nNVIDIAReflexMode=2\nQuality=3\n", File.ReadAllText(file));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(5)]
    public void RejectRetiredAndUnknownFsrModes(int mode)
    {
        var plan = new FsrPlan("root", "target", "original", "source", mode, 0, 300);
        Assert.Throws<IOException>(() => plan.Replacement);
        Assert.Throws<IOException>(() => FsrMonitor.Save(plan, true));
        Assert.Throws<IOException>(() => FsrMonitor.Start(plan, true));
    }

    [Fact]
    public void RejectForeignDll()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "amd_fidelityfx_dx12.dll");
            File.WriteAllText(file, "fixture");
            var hash = GameGraphics.Hash(file);
            Assert.Throws<IOException>(() => GameGraphics.Apply(file, hash, 4, file));
            Assert.Throws<IOException>(() => GameGraphics.Apply(file, hash, 3, file));
            Assert.Throws<IOException>(() => GameGraphics.Apply(file, hash, -1, null));
            Assert.Equal(hash, GameGraphics.Hash(file));
        }
        finally { dir.Delete(true); }
    }
}
