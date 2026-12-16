using System.Text;
using RootDock.Core.LocalShell;
using RootDock.Core.MultiExec;

namespace RootDock.Core.Assistant;

/// <summary>
/// Roda os comandos do assistente no PowerShell que a pessoa está vendo (terminal local),
/// digitando como ela digitaria, e acompanha cada um até o fim. O começo e o fim do comando vêm
/// do arquivo de estado da integração (<see cref="PowerShellIntegration"/>), e a saída é o que
/// passou pelo terminal entre um e outro.
/// </summary>
public sealed class PowerShellVisibleShell
{
    private const int MaxRawChars = 1024 * 1024;

    private readonly Action<string> _type;
    private readonly Func<LocalShellState?> _read;
    private readonly string _runFlag;
    private readonly object _gate = new();
    private Run? _run;

    /// <param name="type">Digita no terminal visível (como o teclado).</param>
    /// <param name="read">Lê agora o estado que o shell gravou (null = ainda não informou nada).</param>
    /// <param name="runFlagPath">Arquivo que avisa o shell de que há um comando sendo acompanhado.</param>
    public PowerShellVisibleShell(Action<string> type, Func<LocalShellState?> read, string runFlagPath)
    {
        _type = type;
        _read = read;
        _runFlag = runFlagPath;
    }

    /// <summary>De quanto em quanto tempo o estado é conferido durante um comando.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(25);

    /// <summary>Espera depois de limpar a linha (Esc), para o console não juntar o Esc com a tecla seguinte.</summary>
    public TimeSpan ClearDelay { get; init; } = TimeSpan.FromMilliseconds(120);

    /// <summary>Quanto tempo esperar o shell avisar que o comando começou, antes de concluir que o foco é de outro programa.</summary>
    public TimeSpan StartWait { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Recebe tudo o que o shell manda para o terminal (thread de leitura).</summary>
    public void Feed(ReadOnlySpan<char> text)
    {
        lock (_gate)
        {
            if (_run is not { } run || text.IsEmpty)
            {
                return;
            }

            run.Raw.Append(text);
            if (run.Raw.Length > MaxRawChars)
            {
                // Saída enorme: fica o começo e o fim (o meio não caberia na conversa de qualquer forma).
                const string Omitted = "\n[... saída omitida ...]\n";
                var head = MaxRawChars / 4;
                if (!run.Trimmed)
                {
                    run.Trimmed = true;
                    run.Raw.Insert(head, Omitted);
                }

                var from = head + Omitted.Length;
                run.Raw.Remove(from, run.Raw.Length - from - MaxRawChars / 2);
            }
        }
    }

    /// <summary>O terminal fechou: quem espera um comando é liberado com erro.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_run is { } run)
            {
                run.Closed = true;
            }
        }
    }

    /// <summary>
    /// Digita o comando no terminal e espera o prompt voltar. Devolve o que apareceu na tela e o
    /// código de retorno. Cancelar ou estourar o tempo manda Ctrl+C para o comando.
    /// </summary>
    public async Task<CommandResult> RunAsync(string command, TimeSpan timeout, CancellationToken ct)
    {
        if (command.Contains('\n', StringComparison.Ordinal))
        {
            throw new VisibleShellUnavailableException("comando de várias linhas");
        }

        var before = _read() ?? throw new VisibleShellUnavailableException("este terminal abriu sem a integração do RootDock; feche a aba e abra outra");
        if (before.Busy)
        {
            throw new VisibleShellUnavailableException("há um comando ou programa em andamento no terminal");
        }

        var run = new Run();
        lock (_gate)
        {
            if (_run is not null)
            {
                throw new VisibleShellUnavailableException("o terminal está ocupado com outro comando do assistente");
            }

            _run = run;
        }

        try
        {
            try
            {
                await File.WriteAllTextAsync(_runFlag, "", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new VisibleShellUnavailableException("não consegui avisar o shell deste terminal");
            }

            // Esc limpa o que estiver digitado pela metade (no PSReadLine, Ctrl+U não faz isso).
            _type("\u001b");
            await Task.Delay(ClearDelay, ct).ConfigureAwait(false);
            lock (_gate)
            {
                run.Raw.Clear();
            }

            _type(command + "\r");
            var typed = Environment.TickCount64;
            var limited = timeout > TimeSpan.Zero && timeout < TimeSpan.FromDays(20);
            var lastIdle = typed;
            while (true)
            {
                try
                {
                    await Task.Delay(Poll, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await InterruptAsync(before).ConfigureAwait(false);
                    throw;
                }

                bool closed;
                lock (_gate)
                {
                    closed = run.Closed;
                }

                if (closed)
                {
                    throw new IOException("O terminal foi fechado durante o comando.");
                }

                var now = Environment.TickCount64;
                var state = _read();
                if (state is not null && state.Sequence > before.Sequence)
                {
                    return Finish(run, state.Busy ? null : state.ExitCode);
                }

                if (state is { Busy: true } && !run.SawStart)
                {
                    // O shell avisou que o comando começou e segura a saída por um instante: o que chegou
                    // até aqui é só o eco do que foi digitado. Se o aviso foi visto tarde demais (máquina
                    // ocupada), não dá para garantir isso, e o eco sai depois, pela primeira linha.
                    run.SawStart = true;
                    // Espera o eco terminar de chegar e confere o relógio DEPOIS da espera: só apaga se o shell
                    // com certeza ainda está na pausa (contada do último instante em que ele estava parado).
                    await Task.Delay(30, CancellationToken.None).ConfigureAwait(false);
                    if (Environment.TickCount64 - lastIdle < PowerShellIntegration.SettleMilliseconds - 30)
                    {
                        lock (_gate)
                        {
                            run.Raw.Clear();
                        }

                        run.EchoRemoved = true;
                    }
                }
                else if (!run.SawStart)
                {
                    lastIdle = now;
                    if (before.StartMarks && now - typed > StartWait.TotalMilliseconds)
                    {
                        throw new IOException(
                            "O comando foi digitado no terminal, mas o shell não avisou que ele começou (outro programa pode estar com o " +
                            "teclado). Use read_terminal para ver o que aconteceu.");
                    }
                }

                if (limited && now - typed > timeout.TotalMilliseconds)
                {
                    await InterruptAsync(before).ConfigureAwait(false);
                    throw new TimeoutException();
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _run = null;
            }

            try
            {
                File.Delete(_runFlag);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // o próximo comando recria; sem ele o shell só não faz as pausas
            }
        }
    }

    private CommandResult Finish(Run run, int? exit)
    {
        string raw;
        lock (_gate)
        {
            raw = run.Raw.ToString();
        }

        if (!run.EchoRemoved)
        {
            // A primeira linha é o eco do próprio comando.
            var newline = raw.IndexOf('\n', StringComparison.Ordinal);
            raw = newline >= 0 ? raw[(newline + 1)..] : "";
        }

        var text = TerminalText.Tail(raw, int.MaxValue);
        return new CommandResult(exit, text.Length > 0 ? text + "\n" : "", "");
    }

    /// <summary>Ctrl+C no comando em andamento e uma espera curta pelo prompt.</summary>
    private async Task InterruptAsync(LocalShellState before)
    {
        _type("\u0003");
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            if (_read() is { } state && state.Sequence > before.Sequence)
            {
                return;
            }
        }
    }

    private sealed class Run
    {
        public StringBuilder Raw { get; } = new();

        public bool SawStart { get; set; }

        public bool EchoRemoved { get; set; }

        public bool Trimmed { get; set; }

        public bool Closed { get; set; }
    }
}
