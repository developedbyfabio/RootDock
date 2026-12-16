using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RootDock.Core.Text;

namespace RootDock.Core.Assistant;

/// <summary>
/// As buscas do assistente quando ele age neste computador: no servidor elas são grep, find e awk;
/// no Windows esses programas não existem, então o próprio RootDock percorre as pastas.
/// </summary>
public static class LocalFileSearch
{
    private const int MaxLineChars = 400;
    private const long MaxFileBytes = 20 * 1024 * 1024;

    /// <summary>Texto ou expressão regular dentro dos arquivos, como "arquivo:linha:trecho".</summary>
    public static IReadOnlyList<string> Search(
        string pattern, string path, string? glob, bool ignoreCase, IReadOnlyCollection<string> skippedDirectories, int max, CancellationToken ct)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            throw new IOException("Expressão regular inválida: " + ex.Message);
        }

        var name = string.IsNullOrEmpty(glob) ? null : Glob(glob, wholePath: false);
        var matches = new List<string>();
        foreach (var file in Files(path, skippedDirectories, ct))
        {
            if (name is not null && !name.IsMatch(Path.GetFileName(file)))
            {
                continue;
            }

            try
            {
                SearchFile(file, regex, matches, max, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // arquivo em uso ou sem permissão: segue para o próximo
            }

            if (matches.Count >= max)
            {
                break;
            }
        }

        return matches;
    }

    /// <summary>Arquivos pelo nome, com curingas; com barra no padrão, casa com o fim do caminho.</summary>
    public static IReadOnlyList<string> Find(string pattern, string path, IReadOnlyCollection<string> skippedDirectories, int max, CancellationToken ct)
    {
        var whole = pattern.Contains('/') || pattern.Contains('\\');
        var regex = Glob(whole ? pattern.Replace('\\', '/').TrimStart('/') : pattern, whole);
        var found = new List<string>();
        foreach (var file in Files(path, skippedDirectories, ct))
        {
            if (regex.IsMatch(whole ? file.Replace('\\', '/') : Path.GetFileName(file)))
            {
                found.Add(file);
                if (found.Count >= max)
                {
                    break;
                }
            }
        }

        return found;
    }

    /// <summary>As linhas pedidas de um arquivo grande, numeradas, sem carregar o arquivo inteiro.</summary>
    public static string ReadLines(string path, int offset, int limit, int maxLineChars)
    {
        var text = new StringBuilder();
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            if (number < offset)
            {
                continue;
            }

            if (number >= offset + limit)
            {
                break;
            }

            text.Append(CultureInfo.InvariantCulture, $"{number}\t{(line.Length > maxLineChars ? line[..maxLineChars] : line)}\n");
        }

        return text.ToString();
    }

    private static void SearchFile(string file, Regex regex, List<string> matches, int max, CancellationToken ct)
    {
        var info = new FileInfo(file);
        if (info.Length == 0 || info.Length > MaxFileBytes)
        {
            return;
        }

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[(int)Math.Min(8192, info.Length)];
        var read = stream.Read(head, 0, head.Length);
        if (TextFile.LooksBinary(head.AsSpan(0, read)))
        {
            return;
        }

        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            if ((number & 0x3FF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            bool hit;
            try
            {
                hit = regex.IsMatch(line);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (hit)
            {
                matches.Add($"{file}:{number}:{(line.Length > MaxLineChars ? line[..MaxLineChars] : line)}");
                if (matches.Count >= max)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Os arquivos de uma pasta e das subpastas (ou o próprio arquivo), pulando o que não dá para abrir.</summary>
    private static IEnumerable<string> Files(string path, IReadOnlyCollection<string> skippedDirectories, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            yield return path;
            yield break;
        }

        if (!Directory.Exists(path))
        {
            throw new IOException("Pasta não encontrada: " + path);
        }

        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string[] files;
            string[] children;
            try
            {
                files = Directory.GetFiles(directory);
                children = Directory.GetDirectories(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                yield return file;
            }

            Array.Sort(children, StringComparer.OrdinalIgnoreCase);
            for (var i = children.Length - 1; i >= 0; i--)
            {
                var child = children[i];
                if (skippedDirectories.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    // Junções e links de pasta podem dar a volta e não acabar nunca.
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                pending.Push(child);
            }
        }
    }

    private static Regex Glob(string pattern, bool wholePath)
    {
        var body = Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);
        return new Regex((wholePath ? "(?:^|/)" : "^") + body + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
