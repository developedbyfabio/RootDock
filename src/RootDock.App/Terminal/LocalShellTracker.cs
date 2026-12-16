using System.IO;
using System.Security.Cryptography;
using System.Text;
using RootDock.App.Services;
using RootDock.Core.LocalShell;

namespace RootDock.App.Terminal;

/// <summary>
/// Acompanha o PowerShell de uma aba de terminal local: prepara os arquivos da integração (o
/// trecho que o shell carrega e o arquivo em que ele informa a pasta atual e o fim de cada
/// comando) e avisa a cada mudança. Os arquivos ficam na pasta temporária e somem com a aba.
/// </summary>
public sealed class LocalShellTracker : IDisposable
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "RootDock", "shell");
    private static readonly Lazy<string?> Init = new(WriteInit);

    private readonly FileSystemWatcher? _watcher;
    private readonly object _gate = new();
    private LocalShellState? _current;
    private bool _disposed;

    private LocalShellTracker(string statePath, string initPath)
    {
        StatePath = statePath;
        Environment = new Dictionary<string, string>
        {
            [PowerShellIntegration.InitVariable] = initPath,
            [PowerShellIntegration.StateVariable] = statePath,
        };
        try
        {
            _watcher = new FileSystemWatcher(Folder, Path.GetFileName(statePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            };
            _watcher.Changed += (_, _) => Refresh();
            _watcher.Created += (_, _) => Refresh();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Error("Terminal local: acompanhar o shell", ex);
        }
    }

    /// <summary>Onde o shell grava o estado dele.</summary>
    public string StatePath { get; }

    /// <summary>Variáveis de ambiente com que o shell precisa abrir para carregar a integração.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>O último estado lido (null até o primeiro prompt aparecer).</summary>
    public LocalShellState? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>O shell informou algo novo (chamado de uma thread de trabalho).</summary>
    public event Action<LocalShellState>? Changed;

    /// <summary>Prepara a integração para uma aba; null se não deu para gravar os arquivos (o shell abre sem ela).</summary>
    public static LocalShellTracker? Create()
    {
        if (Init.Value is not { } init)
        {
            return null;
        }

        try
        {
            var state = Path.Combine(Folder, $"{System.Environment.ProcessId}-{Guid.NewGuid():N}.state");
            return new LocalShellTracker(state, init);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Terminal local: preparar a integração", ex);
            return null;
        }
    }

    /// <summary>Lê o arquivo agora (sem esperar o aviso do sistema) e devolve o estado.</summary>
    public LocalShellState? Refresh()
    {
        LocalShellState? state = null;
        for (var attempt = 0; attempt < 3 && state is null; attempt++)
        {
            try
            {
                using var stream = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                state = PowerShellIntegration.Parse(reader.ReadToEnd());
            }
            catch (FileNotFoundException)
            {
                return Current;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // o shell está gravando agora
            }

            if (state is null)
            {
                Thread.Sleep(8);
            }
        }

        if (state is null)
        {
            return Current;
        }

        bool changed;
        lock (_gate)
        {
            if (_disposed)
            {
                return state;
            }

            changed = state != _current;
            _current = state;
        }

        if (changed)
        {
            Changed?.Invoke(state);
        }

        return state;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _watcher?.Dispose();
        foreach (var file in (string[])[StatePath, StatePath + PowerShellIntegration.RunFlagSuffix])
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // fica na pasta temporária
            }
        }
    }

    /// <summary>Grava o trecho da integração uma vez por execução (o nome leva o conteúdo, para versões diferentes não se atropelarem).</summary>
    private static string? WriteInit()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var script = PowerShellIntegration.Script;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script)))[..12].ToLowerInvariant();
            var path = Path.Combine(Folder, $"integration-{hash}.txt");
            if (!File.Exists(path) || File.ReadAllText(path) != script)
            {
                File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }

            // Sobras de abas que não fecharam direito (o RootDock foi encerrado à força).
            foreach (var old in Directory.EnumerateFiles(Folder, "*.state*"))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > TimeSpan.FromDays(2))
                {
                    try
                    {
                        File.Delete(old);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Terminal local: gravar a integração do PowerShell", ex);
            return null;
        }
    }
}
