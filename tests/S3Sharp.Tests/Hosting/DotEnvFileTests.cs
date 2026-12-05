using S3Sharp.Hosting;
using Xunit;

namespace S3Sharp.Tests.Hosting;

public sealed class DotEnvFileTests
{
    [Fact]
    public void Parse_SkipsCommentsBlankLinesAndUnpairedLines()
    {
        var values = DotEnvFile.Parse(new[]
        {
            "# S3Sharp standalone configuration",
            string.Empty,
            "   ",
            "S3SHARP_CONSOLE_USER=admin",
            "this line has no equals sign",
            "=orphan",
        });

        var pair = Assert.Single(values);
        Assert.Equal("S3SHARP_CONSOLE_USER", pair.Key);
        Assert.Equal("admin", pair.Value);
    }

    [Fact]
    public void Parse_HandlesExportsQuotesAndTrailingComments()
    {
        var values = DotEnvFile.Parse(new[]
        {
            "export S3SHARP_CONSOLE_PASSWORD = \"p@ss word\" ",
            "S3SHARP_DATA_DIR='./data dir'",
            "S3SHARP_PORT=9000 # listen here",
            "S3SHARP_HOST=\"quoted\" # comment after a quoted value",
            "EMPTY=",
        });

        Assert.Equal("p@ss word", values["S3SHARP_CONSOLE_PASSWORD"]);
        Assert.Equal("./data dir", values["S3SHARP_DATA_DIR"]);
        Assert.Equal("9000", values["S3SHARP_PORT"]);
        Assert.Equal("quoted", values["S3SHARP_HOST"]);
        Assert.Equal(string.Empty, values["EMPTY"]);
    }

    [Fact]
    public void Parse_UnescapesDoubleQuotedValuesOnly()
    {
        var values = DotEnvFile.Parse(new[]
        {
            "ESCAPED=\"line1\\nline2\\t\\\"quoted\\\"\\\\end\"",
            "LITERAL='line1\\nline2'",
        });

        Assert.Equal("line1\nline2\t\"quoted\"\\end", values["ESCAPED"]);
        Assert.Equal("line1\\nline2", values["LITERAL"]);
    }

    [Fact]
    public void Load_FillsVariablesThatTheProcessDoesNotSet()
    {
        using var file = new TempEnvFile("S3SHARP_TEST_DOTENV_FILL=" + Guid.NewGuid().ToString("N"));
        var key = KeyOf(file);

        try
        {
            Environment.SetEnvironmentVariable(key, null);

            Assert.Equal(file.FilePath, DotEnvFile.Load("/nonexistent", "/nonexistent", file.FilePath));
            Assert.Equal(file.Value, Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Fact]
    public void Load_DoesNotOverwriteTheProcessEnvironment()
    {
        using var file = new TempEnvFile("S3SHARP_TEST_DOTENV_KEEP=from-file");
        var key = KeyOf(file);

        try
        {
            Environment.SetEnvironmentVariable(key, "from-environment");
            DotEnvFile.Load("/nonexistent", "/nonexistent", file.FilePath);

            Assert.Equal("from-environment", Environment.GetEnvironmentVariable(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Fact]
    public void Load_ReturnsNullWhenTheFileIsMissing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "s3sharp-dotenv-" + Guid.NewGuid().ToString("N"), ".env");

        Assert.Null(DotEnvFile.Load("/nonexistent", "/nonexistent", missing));
    }

    [Fact]
    public void Find_PrefersTheWorkingDirectoryThenTheContentRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "s3sharp-dotenv-" + Guid.NewGuid().ToString("N"));
        var working = Path.Combine(root, "working");
        var content = Path.Combine(root, "content");
        Directory.CreateDirectory(working);
        Directory.CreateDirectory(content);

        try
        {
            Assert.Null(DotEnvFile.Find(content, working, explicitPath: null));

            var contentFile = Path.Combine(content, ".env");
            File.WriteAllText(contentFile, "CONTENT=1");
            Assert.Equal(contentFile, DotEnvFile.Find(content, working, explicitPath: null));

            var workingFile = Path.Combine(working, ".env");
            File.WriteAllText(workingFile, "WORKING=1");
            Assert.Equal(workingFile, DotEnvFile.Find(content, working, explicitPath: null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string KeyOf(TempEnvFile file) => file.Content.Split('=')[0];

    private sealed class TempEnvFile : IDisposable
    {
        private readonly string _directory;

        public TempEnvFile(string content)
        {
            Content = content;
            _directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "s3sharp-dotenv-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            FilePath = System.IO.Path.Combine(_directory, ".env");
            File.WriteAllText(FilePath, content + Environment.NewLine);
        }

        public string Content { get; }

        public string FilePath { get; }

        public string Value => Content[(Content.IndexOf('=') + 1)..];

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
