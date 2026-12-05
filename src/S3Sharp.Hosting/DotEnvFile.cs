using System.Text;

namespace S3Sharp.Hosting;

/// <summary>
/// Loads a <c>.env</c> file into the process environment before the host reads
/// its settings, so the standalone host can be configured without a shell.
/// </summary>
/// <remarks>
/// The format is the usual <c>KEY=VALUE</c>: blank lines and lines starting with
/// <c>#</c> are ignored, an optional <c>export</c> prefix is accepted, and a
/// value may be wrapped in single or double quotes (double quotes understand
/// <c>\n</c>, <c>\r</c>, <c>\t</c>, <c>\\</c> and <c>\"</c>). Values already
/// present in the process environment are never overwritten, so containers and
/// CI keep injecting plain variables.
/// </remarks>
public static class DotEnvFile
{
    /// <summary>Set this to load a file other than the ones searched by default.</summary>
    public const string PathVariable = "S3SHARP_ENV_FILE";

    /// <summary>
    /// Loads the first <c>.env</c> found at <paramref name="explicitPath"/>,
    /// in the working directory, or in the content root, in that order.
    /// </summary>
    /// <param name="contentRoot">Usually the project or publish directory.</param>
    /// <param name="workingDirectory">Usually the directory the host was started from.</param>
    /// <param name="explicitPath">
    /// Overrides the search. Left <see langword="null"/>, the
    /// <c>S3SHARP_ENV_FILE</c> variable is used when it is set.
    /// </param>
    /// <returns>The file that was read, or <see langword="null"/> when none was found.</returns>
    public static string? Load(string contentRoot, string workingDirectory, string? explicitPath = null)
    {
        var path = Find(
            contentRoot, workingDirectory, explicitPath ?? Environment.GetEnvironmentVariable(PathVariable));
        if (path is null)
        {
            return null;
        }

        foreach (var pair in Parse(File.ReadLines(path)))
        {
            // Empty counts as unset: an empty variable in the shell must not
            // hide a real value in the file.
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(pair.Key)))
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }

        return path;
    }

    internal static string? Find(string contentRoot, string workingDirectory, string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            return File.Exists(full) ? full : null;
        }

        foreach (var directory in new[] { workingDirectory, contentRoot })
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            var candidate = Path.Combine(Path.GetFullPath(directory), ".env");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    internal static Dictionary<string, string> Parse(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                // Not a pair; a leading comment or a stray line must not stop
                // the rest of the file from loading.
                continue;
            }

            var key = line[..separator].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            values[key] = Unquote(line[(separator + 1)..].Trim());
        }

        return values;
    }

    private static string Unquote(string value)
    {
        if (value.Length > 0 && (value[0] == '"' || value[0] == '\''))
        {
            var quote = value[0];
            for (var index = 1; index < value.Length; index++)
            {
                if (quote == '"' && value[index] == '\\')
                {
                    index++;
                    continue;
                }

                if (value[index] != quote)
                {
                    continue;
                }

                var inner = value[1..index];
                return quote == '"' ? Unescape(inner) : inner;
            }
        }

        // An unquoted value ends at the first " #" so a comment can trail it.
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        return comment < 0 ? value : value[..comment].TrimEnd();
    }

    private static string Unescape(string value)
    {
        if (value.IndexOf('\\') < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character != '\\' || index == value.Length - 1)
            {
                builder.Append(character);
                continue;
            }

            index++;
            builder.Append(value[index] switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '\\' => '\\',
                '"' => '"',
                _ => value[index],
            });
        }

        return builder.ToString();
    }
}
