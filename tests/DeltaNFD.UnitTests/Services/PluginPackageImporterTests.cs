using System.IO.Compression;
using System.Text;
using DeltaNFD.Services.Plugins;

namespace DeltaNFD.UnitTests.Services;

[Trait("Category", "Plugins")]
public sealed class PluginPackageImporterTests
{
    private const string ValidManifestJson = """
        {
          "schemaVersion": 1,
          "id": "org.example.zip-dir-regression",
          "name": "目录条目回归测试",
          "author": "Test",
          "version": "1.0.0",
          "protocolVersion": "1.0",
          "hostCompatibility": { "minInclusive": "0.83.0", "maxExclusive": "2.0.0" },
          "backend": { "entry": "backend/test.exe", "architecture": "x64" },
          "permissions": [],
          "capabilities": { "continuous": false, "offlineAutonomous": false },
          "operations": [
            { "id": "probe", "title": "只读检查", "mutating": false, "reversible": false, "targetScoped": false, "timeoutSeconds": 30 }
          ]
        }
        """;

    private const string ValidUiJson = """
        {
          "schemaVersion": 1,
          "controls": [
            { "id": "title", "type": "text", "text": "回归测试" },
            { "id": "run", "type": "button", "label": "执行", "operationId": "probe" }
          ]
        }
        """;

    [Fact]
    public void ImportExtractsExplicitEmptyDirectoryEntriesAndFiles()
    {
        using var scope = new TempPluginScope();
        var zipPath = scope.CreatePackage(archive =>
        {
            // Explicit zero-byte directory entry followed by files inside it.
            _ = archive.CreateEntry("backend/");
            WriteEntry(archive, "backend/test.exe", "MZ-DUMMY");
            WriteEntry(archive, "backend/test.txt", "hello-plugin");
            WriteEntry(archive, "manifest.json", ValidManifestJson);
            WriteEntry(archive, "ui.json", ValidUiJson);
            WriteEntry(archive, "README.md", "# Test");
            WriteEntry(archive, "LICENSE.txt", "MIT");
        });

        var result = scope.Importer.Import(zipPath, scope.PluginsRoot);

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.Entry);
        var installedTxt = Path.Combine(result.Entry!.InstallDirectory, "backend", "test.txt");
        Assert.True(File.Exists(installedTxt));
        Assert.Equal("hello-plugin", File.ReadAllText(installedTxt, Encoding.UTF8));
        Assert.DoesNotContain(result.Entry.Files, f => f.Path.EndsWith('/'));
        Assert.Contains(result.Entry.Files, f => f.Path == "backend/test.txt");
    }

    [Theory]
    [InlineData("backend/", "non-empty-dir-bytes", "不为空")]
    [InlineData("/", "", "为空")]
    [InlineData("../evil/", "", "不允许 . 或 ..")]
    [InlineData("backend/../evil/", "", "不允许 . 或 ..")]
    [InlineData("C:/evil/", "", "不允许绝对路径")]
    public void ImportRejectsMalformedOrTraversalDirectoryEntries(string dirEntryName, string payload, string expectedMessagePart)
    {
        using var scope = new TempPluginScope();
        var zipPath = scope.CreatePackage(archive =>
        {
            WriteEntry(archive, dirEntryName, payload);
            WriteEntry(archive, "backend/test.exe", "MZ-DUMMY");
            WriteEntry(archive, "manifest.json", ValidManifestJson);
            WriteEntry(archive, "ui.json", ValidUiJson);
            WriteEntry(archive, "README.md", "# Test");
            WriteEntry(archive, "LICENSE.txt", "MIT");
        });

        var result = scope.Importer.Import(zipPath, scope.PluginsRoot);

        Assert.False(result.Succeeded);
        Assert.Contains(expectedMessagePart, result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(scope.PluginsRoot, "org.example.zip-dir-regression")));
    }

    [Fact]
    public void ImportRejectsCaseFoldedDuplicateDirectoryEntry()
    {
        using var scope = new TempPluginScope();
        var zipPath = scope.CreatePackage(archive =>
        {
            _ = archive.CreateEntry("backend/");
            _ = archive.CreateEntry("BACKEND/");
            WriteEntry(archive, "backend/test.exe", "MZ-DUMMY");
            WriteEntry(archive, "manifest.json", ValidManifestJson);
            WriteEntry(archive, "ui.json", ValidUiJson);
            WriteEntry(archive, "README.md", "# Test");
            WriteEntry(archive, "LICENSE.txt", "MIT");
        });

        var result = scope.Importer.Import(zipPath, scope.PluginsRoot);

        Assert.False(result.Succeeded);
        Assert.Contains("重复", result.Error, StringComparison.Ordinal);
    }

    private static void WriteEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private sealed class TempPluginScope : IDisposable
    {
        private readonly string _root;
        public string PluginsRoot { get; }
        public PluginPackageImporter Importer { get; }

        public TempPluginScope()
        {
            _root = Path.Combine(Path.GetTempPath(), "deltanfd-plugin-imp-test-" + Guid.NewGuid().ToString("N"));
            PluginsRoot = Path.Combine(_root, "Plugins");
            Directory.CreateDirectory(PluginsRoot);
            var index = new PluginPackageIndex(Path.Combine(PluginsRoot, "index.json"));
            Importer = new PluginPackageImporter(index);
        }

        public string CreatePackage(Action<ZipArchive> populate)
        {
            var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".dnfdplugin");
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            populate(archive);
            return path;
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch { }
        }
    }
}
