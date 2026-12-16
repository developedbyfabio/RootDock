using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using RootDock.Core.MultiExec;

namespace RootDock.Core.LocalShell;

/// <summary>
/// Roda um comando do assistente neste computador, num PowerShell à parte (sem janela e sem
/// teclado), e devolve a saída e o código de retorno. É o equivalente local do canal próprio da
/// conexão SSH: cada chamada começa do zero, na pasta pedida.
/// </summary>
public static class LocalCommandRunner
{
    private const string ScriptVariable = "ROOTDOCK_RUN_SCRIPT";

    /// <summary>Teto do que é guardado de cada saída (começo e fim; o meio é descartado).</summary>
    private const int MaxChars = 2 * 1024 * 1024;

    /// <summary>
    /// O comando é lido de um arquivo temporário como texto (e não executado como .ps1), para valer
    /// também onde a política de execução bloqueia scripts e para não ter limite de tamanho.
    /// </summary>
    private const string Bootstrap = ". ([scriptblock]::Create([IO.File]::ReadAllText($env:" + ScriptVariable + ")))";

    /// <param name="shellPath">powershell.exe ou pwsh.exe.</param>
    /// <exception cref="TimeoutException">O comando passou do tempo e foi encerrado.</exception>
    public static async Task<CommandResult> RunAsync(string shellPath, string command, string? workingDirectory, TimeSpan timeout, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "RootDock");
        Directory.CreateDirectory(folder);
        var script = Path.Combine(folder, $"run-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(script, Wrap(command), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct).ConfigureAwait(false);
        try
        {
            var info = new ProcessStartInfo(shellPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = workingDirectory is { Length: > 0 } && Directory.Exists(workingDirectory)
                    ? workingDirectory
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            foreach (var argument in (string[])["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Bootstrap])
            {
                info.ArgumentList.Add(argument);
            }

            info.Environment[ScriptVariable] = script;
            // Sem paginador: não há teclado para apertar "q".
            info.Environment["GIT_PAGER"] = "cat";
            info.Environment["PAGER"] = "cat";

            using var process = new Process { StartInfo = info };
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                throw new IOException("Não foi possível abrir o PowerShell: " + ex.Message, ex);
            }

            process.StandardInput.Close(); // quem pedir uma resposta pelo teclado recebe fim de entrada
            var output = ReadAsync(process.StandardOutput);
            var error = ReadAsync(process.StandardError);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout > TimeSpan.Zero && timeout < TimeSpan.FromDays(20))
            {
                limit.CancelAfter(timeout);
            }

            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException();
            }

            // Um programa filho que ficou rodando segura a saída aberta: espera pouco por ela.
            var both = Task.WhenAll(output, error);
            if (await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5), ct)).ConfigureAwait(false) != both)
            {
                Kill(process);
            }

            return new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        finally
        {
            try
            {
                File.Delete(script);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // fica na pasta temporária; não atrapalha o comando
            }
        }
    }

    /// <summary>
    /// O comando com o preparo em volta: saída em UTF-8, sem barra de progresso, tabelas largas, e
    /// o código de retorno do último comando como código de saída.
    /// </summary>
    internal static string Wrap(string command) =>
        "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\r\n" +
        "$OutputEncoding = [Console]::OutputEncoding\r\n" +
        "$ProgressPreference = 'SilentlyContinue'\r\n" +
        "try { $Host.UI.RawUI.BufferSize = New-Object Management.Automation.Host.Size(240, 3000) } catch {}\r\n" +
        command.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n" +
        "if (-not $?) { if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }; exit 1 }\r\n" +
        "exit 0\r\n";

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // já terminou
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        var trimmed = false;
        const string Omitted = "\n[... saída omitida ...]\n";
        const int Head = MaxChars / 4;
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                text.Append(buffer, 0, read);
                if (text.Length > MaxChars)
                {
                    if (!trimmed)
                    {
                        trimmed = true;
                        text.Insert(Head, Omitted);
                    }

                    var from = Head + Omitted.Length;
                    text.Remove(from, text.Length - from - MaxChars / 2);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // processo encerrado no meio da leitura: vale o que já chegou
        }

        return text.ToString().Replace("\r\n", "\n");
    }
}
