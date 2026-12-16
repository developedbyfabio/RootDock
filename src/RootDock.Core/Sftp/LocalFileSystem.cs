using Microsoft.VisualBasic.FileIO;

namespace RootDock.Core.Sftp;

/// <summary>
/// Os arquivos deste computador, para o painel "Arquivos" de um terminal local e para o
/// assistente quando ele age aqui. Excluir manda para a Lixeira, como o Explorador.
/// </summary>
public sealed class LocalFileSystem : IFileStore
{
    private volatile bool _disposed;

    public string HomeDirectory { get; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public bool IsConnected => !_disposed;

    public string Protocol => "Local";

    public PathStyle Paths => PathStyle.Windows;

    public void Dispose() => _disposed = true;

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct) =>
        Task.Run<IReadOnlyList<RemoteEntry>>(() =>
        {
            var list = new List<RemoteEntry>();
            foreach (var item in new DirectoryInfo(Folder(path)).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                list.Add(ToEntry(item));
            }

            return list;
        }, ct);

    public Task<RemoteEntry> GetAsync(string path, CancellationToken ct) =>
        Task.Run(() => ToEntry(Info(path) ?? throw new FileNotFoundException("Arquivo não encontrado: " + path)), ct);

    public Task<bool> ExistsAsync(string path, CancellationToken ct) =>
        Task.Run(() => File.Exists(path) || Directory.Exists(path), ct);

    public Task<bool> IsDirectoryAsync(string path, CancellationToken ct) => Task.Run(() => Directory.Exists(path), ct);

    public Task<(bool IsDirectory, long Size, DateTime Modified)?> StatAsync(string path, CancellationToken ct) =>
        Task.Run<(bool, long, DateTime)?>(() => Info(path) switch
        {
            DirectoryInfo directory => (true, 0, directory.LastWriteTime),
            FileInfo file => (false, file.Length, file.LastWriteTime),
            _ => null,
        }, ct);

    public Task<(IReadOnlyDictionary<int, string> Users, IReadOnlyDictionary<int, string> Groups)> GetAccountNamesAsync(CancellationToken ct) =>
        Task.FromResult<(IReadOnlyDictionary<int, string>, IReadOnlyDictionary<int, string>)>((new Dictionary<int, string>(), new Dictionary<int, string>()));

    public Task CopyToAsync(string remotePath, Stream output, CancellationToken ct) =>
        Task.Run(async () =>
        {
            await using var input = OpenRead(remotePath);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }, ct);

    /// <summary>Copia para outro lugar deste computador; sem <paramref name="overwrite"/>, salva como "nome (1)".</summary>
    public Task<string> DownloadFileAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct,
        Func<bool>? keepPartial = null, bool resume = false, bool overwrite = false) =>
        Task.Run(async () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            var target = overwrite ? localPath : LocalFiles.UniquePath(localPath);
            await CopyAsync(remotePath, target, progress, ct).ConfigureAwait(false);
            return target;
        }, ct);

    public Task UploadFileAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) =>
        Task.Run(() => CopyAsync(localPath, remotePath, progress, ct), ct);

    public Task CreateDirectoryAsync(string path, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                throw new IOException($"Já existe um item chamado '{Path.GetFileName(path)}'.");
            }

            Directory.CreateDirectory(path);
        }, ct);

    public Task CreateEmptyFileAsync(string path, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                throw new IOException($"Já existe um item chamado '{Path.GetFileName(path)}'.");
            }

            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        }, ct);

    public Task RenameAsync(string from, string to, CancellationToken ct) =>
        Task.Run(() =>
        {
            // Trocar só maiúsculas e minúsculas do nome é o mesmo item no Windows.
            if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && (File.Exists(to) || Directory.Exists(to)))
            {
                throw new IOException($"Já existe um item chamado '{Path.GetFileName(to)}'.");
            }

            if (Directory.Exists(from))
            {
                Directory.Move(from, to);
            }
            else
            {
                File.Move(from, to);
            }
        }, ct);

    public Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken ct) =>
        Task.Run(async () =>
        {
            if (Directory.Exists(path))
            {
                throw new IOException("É uma pasta, não um arquivo.");
            }

            await using var stream = OpenRead(path);
            if (stream.Length > maxBytes)
            {
                throw new IOException($"Arquivo grande demais para o editor ({stream.Length / 1024 / 1024} MB). Abra num programa externo.");
            }

            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return bytes;
        }, ct);

    public Task WriteAllBytesAsync(string path, byte[] content, CancellationToken ct) =>
        Task.Run(async () =>
        {
            // No próprio arquivo (sem cópia temporária): as permissões dele continuam as mesmas.
            await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
        }, ct);

    public Task ChangePermissionsAsync(string path, short mode, CancellationToken ct) =>
        throw new NotSupportedException("Permissões no formato do chmod não existem no Windows.");

    /// <summary>Manda para a Lixeira (o que o Explorador faria). Em unidades sem Lixeira, exclui de vez.</summary>
    public Task DeleteAsync(RemoteEntry entry, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (Directory.Exists(entry.FullPath) && !entry.IsSymlink)
            {
                FileSystem.DeleteDirectory(entry.FullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            }
            else if (Directory.Exists(entry.FullPath))
            {
                Directory.Delete(entry.FullPath); // link de pasta: remove o link, não o destino
            }
            else
            {
                FileSystem.DeleteFile(entry.FullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            }
        }, ct);

    /// <summary>"C:" vira "C:\" (senão o Windows lista a pasta atual da unidade, e não a raiz).</summary>
    private static string Folder(string path) => path.Length == 2 && path[1] == ':' ? path + "\\" : path;

    private static FileSystemInfo? Info(string path)
    {
        var folder = Folder(path);
        return Directory.Exists(folder) ? new DirectoryInfo(folder) : File.Exists(path) ? new FileInfo(path) : null;
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);

    private static async Task CopyAsync(string from, string to, IProgress<long>? progress, CancellationToken ct)
    {
        if (string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("A origem e o destino são o mesmo arquivo.");
        }

        var completed = false;
        try
        {
            await using var input = OpenRead(from);
            await using var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                progress?.Report(done);
            }

            completed = true;
        }
        finally
        {
            if (!completed)
            {
                try
                {
                    File.Delete(to); // cópia pela metade não fica para trás
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        File.SetLastWriteTime(to, File.GetLastWriteTime(from));
    }

    private static RemoteEntry ToEntry(FileSystemInfo item)
    {
        var attributes = item.Attributes;
        var directory = (attributes & FileAttributes.Directory) != 0;
        long size = 0;
        if (!directory && item is FileInfo file)
        {
            try
            {
                size = file.Length;
            }
            catch (IOException)
            {
                // arquivo sumiu entre listar e ler o tamanho
            }
        }

        return new RemoteEntry(item.Name.Length > 0 ? item.Name : item.FullName, item.FullName, directory,
            (attributes & FileAttributes.ReparsePoint) != 0, size, item.LastWriteTime, Mode(attributes), 0, 0)
        {
            Hidden = (attributes & FileAttributes.Hidden) != 0,
        };
    }

    /// <summary>Atributos no formato que o PowerShell mostra na coluna "Mode": d a r h s l.</summary>
    internal static string Mode(FileAttributes attributes)
    {
        Span<char> mode =
        [
            (attributes & FileAttributes.Directory) != 0 ? 'd' : '-',
            (attributes & FileAttributes.Archive) != 0 ? 'a' : '-',
            (attributes & FileAttributes.ReadOnly) != 0 ? 'r' : '-',
            (attributes & FileAttributes.Hidden) != 0 ? 'h' : '-',
            (attributes & FileAttributes.System) != 0 ? 's' : '-',
            (attributes & FileAttributes.ReparsePoint) != 0 ? 'l' : '-',
        ];
        return new string(mode);
    }
}
