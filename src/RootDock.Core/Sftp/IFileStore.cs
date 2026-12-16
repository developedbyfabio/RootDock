namespace RootDock.Core.Sftp;

/// <summary>
/// Os arquivos que o painel "Arquivos", o editor e o assistente manipulam: os do servidor (SFTP)
/// ou os deste computador, quando a aba é um terminal local.
/// </summary>
public interface IFileStore : IFileTransport
{
    /// <summary>Como os caminhos são escritos aqui ("/" no servidor, "\" no Windows).</summary>
    PathStyle Paths { get; }

    /// <summary>Se o caminho (ou o destino do link) é uma pasta.</summary>
    Task<bool> IsDirectoryAsync(string path, CancellationToken ct);

    /// <summary>Atributos do destino (segue links): pasta, tamanho e data. Null se não existe.</summary>
    Task<(bool IsDirectory, long Size, DateTime Modified)?> StatAsync(string path, CancellationToken ct);

    /// <summary>Nomes de usuários e grupos, para mostrar "root" em vez de "0". Vazio quando não se aplica.</summary>
    Task<(IReadOnlyDictionary<int, string> Users, IReadOnlyDictionary<int, string> Groups)> GetAccountNamesAsync(CancellationToken ct);

    /// <summary>Escreve o conteúdo do arquivo em <paramref name="output"/>.</summary>
    Task CopyToAsync(string remotePath, Stream output, CancellationToken ct);

    Task CreateEmptyFileAsync(string path, CancellationToken ct);

    /// <summary>Lê o arquivo inteiro. Recusa arquivos maiores que o limite (mensagem com "grande demais").</summary>
    Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken ct);

    /// <summary>Grava o conteúdo no próprio arquivo, mantendo dono e permissões.</summary>
    Task WriteAllBytesAsync(string path, byte[] content, CancellationToken ct);

    /// <summary>Permissões no formato do chmod. Só onde existem (servidor).</summary>
    Task ChangePermissionsAsync(string path, short mode, CancellationToken ct);
}

/// <summary>Regras de caminho de um sistema de arquivos: o do servidor (POSIX) ou o do Windows.</summary>
public sealed class PathStyle
{
    private PathStyle(bool windows) => IsWindows = windows;

    public static PathStyle Posix { get; } = new(false);

    public static PathStyle Windows { get; } = new(true);

    public bool IsWindows { get; }

    public string Combine(string directory, string name)
    {
        if (!IsWindows)
        {
            return RemotePath.Combine(directory, name);
        }

        name = name.Replace('/', '\\');
        return directory.EndsWith('\\') || directory.EndsWith('/') ? directory + name : directory + "\\" + name;
    }

    /// <summary>A pasta que contém o caminho; a raiz (ou a unidade) devolve ela mesma.</summary>
    public string Parent(string path)
    {
        if (!IsWindows)
        {
            return RemotePath.Parent(path);
        }

        var trimmed = path.TrimEnd('\\', '/');
        var index = trimmed.LastIndexOfAny(['\\', '/']);
        if (index < 0 || trimmed.StartsWith(@"\\", StringComparison.Ordinal) && trimmed.Count(c => c is '\\' or '/') <= 3)
        {
            // "C:" (raiz da unidade) ou "\\servidor\pasta" (raiz do compartilhamento).
            return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : path;
        }

        var parent = trimmed[..index];
        return parent.Length == 2 && parent[1] == ':' ? parent + "\\" : parent;
    }

    public string Name(string path)
    {
        if (!IsWindows)
        {
            return RemotePath.Name(path);
        }

        var trimmed = path.TrimEnd('\\', '/');
        var index = trimmed.LastIndexOfAny(['\\', '/']);
        return index < 0 ? trimmed : trimmed[(index + 1)..];
    }
}
