using System.Text.RegularExpressions;

// Wiring checks inspect actual XAML elements and method declarations. Do not match examples in comments.
internal static class PlayerDeskSources
{
    internal static string AppDirectory
    {
        get
        {
            var explicitRoot = Environment.GetEnvironmentVariable("DELTANFD_UI_SOURCE_ROOT");
            var root = new DirectoryInfo(string.IsNullOrWhiteSpace(explicitRoot) ? AppContext.BaseDirectory : Path.GetFullPath(explicitRoot));
            while (root is not null && !(File.Exists(Path.Combine(root.FullName, "DeltaNFD.sln")) && File.Exists(Path.Combine(root.FullName, "src/DeltaNFD/MainWindow.xaml"))))
                root = string.IsNullOrWhiteSpace(explicitRoot) ? root.Parent : null;
            return Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("UI source unavailable; use a build under the source root or DELTANFD_UI_SOURCE_ROOT."), "src/DeltaNFD");
        }
    }

    private static readonly Regex Trivia = new("""@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|//[^\r\n]*|/\*[\s\S]*?\*/""", RegexOptions.CultureInvariant);
    internal static string Code(string path) => Trivia.Replace(File.ReadAllText(path), match => match.Value.StartsWith('/') ? " " : match.Value);

    // Our WinUI partials use one member per four-space indented declaration. Restrict assertions to
    // the selected member, so a gate mentioned in a different callback cannot satisfy a forwarding check.
    internal static string Member(string code, string name)
    {
        var declaration = new Regex(@"(?m)^    (?:private|public|internal|protected)\s+[^=;{}\r\n]*?\b" + Regex.Escape(name) + @"\s*\(");
        var start = declaration.Match(code);
        if (!start.Success) throw new InvalidDataException("Expected UI member not found: " + name);
        var end = new Regex(@"(?m)^    (?:private|public|internal|protected)\s+").Match(code, start.Index + start.Length);
        return end.Success ? code[start.Index..end.Index] : code[start.Index..];
    }
}
