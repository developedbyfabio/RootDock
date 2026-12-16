using System.Globalization;

namespace RootDock.Core.LocalShell;

/// <summary>O que o PowerShell de um terminal local informou por último.</summary>
/// <param name="Sequence">Conta os prompts mostrados: aumenta a cada comando terminado.</param>
/// <param name="Busy">Um comando foi enviado e o prompt ainda não voltou.</param>
/// <param name="ExitCode">Resultado do último comando (0 = deu certo).</param>
/// <param name="Directory">Pasta atual do shell (sempre do sistema de arquivos).</param>
/// <param name="StartMarks">O shell avisa quando um comando começa (PSReadLine carregado); sem isso, <see cref="Busy"/> nunca fica verdadeiro.</param>
public sealed record LocalShellState(long Sequence, bool Busy, int ExitCode, string Directory, bool StartMarks);

/// <summary>
/// Integração com o PowerShell de um terminal local (Windows PowerShell e PowerShell 7), no mesmo
/// arranjo da integração de shell do VS Code: um trecho carregado na abertura embrulha o prompt.
/// A cada prompt o shell grava a pasta atual e o resultado do último comando num arquivo próprio
/// da aba, que o RootDock acompanha. É por arquivo, e não por marcas na saída, porque o console do
/// Windows 10 descarta as sequências que não conhece antes de elas chegarem ao terminal.
/// </summary>
public static class PowerShellIntegration
{
    public const string InitVariable = "ROOTDOCK_SHELL_INIT";
    public const string StateVariable = "ROOTDOCK_SHELL_STATE";

    /// <summary>
    /// Argumentos que carregam a integração depois do perfil da pessoa. O trecho é lido como texto
    /// (e não como arquivo .ps1) para valer também onde a política de execução bloqueia scripts.
    /// Se algo falhar, o shell abre normalmente, só sem a integração.
    /// </summary>
    public const string Arguments =
        "-NoExit -Command \"try { . ([scriptblock]::Create([IO.File]::ReadAllText($env:" + InitVariable + "))) } catch {}\"";

    /// <summary>Sufixo do arquivo que avisa o shell de que o RootDock espera o fim de um comando.</summary>
    public const string RunFlagSuffix = ".run";

    /// <summary>Pausa do shell em cada aviso (começo e fim do comando) quando o RootDock espera o comando (ms).</summary>
    public const int SettleMilliseconds = 120;

    /// <summary>
    /// O trecho carregado no shell. Guarda e devolve o resultado do último comando ($? e
    /// $LASTEXITCODE) para o prompt da pessoa (oh-my-posh, starship) continuar mostrando o erro.
    /// </summary>
    public static string Script { get; } = string.Join("\r\n",
    [
        "# RootDock: informa a pasta atual e o fim de cada comando deste terminal.",
        "if ($env:" + StateVariable + " -and -not (Get-Variable -Name __rootdock -Scope Global -ErrorAction Ignore)) {",
        "  $global:__rootdock = @{ Seq = 0; State = $env:" + StateVariable + "; Prompt = $function:prompt; ReadLine = $null; Error = $null; Pagers = $null }",
        // Programas abertos por este shell não herdam os caminhos da integração.
        "  Remove-Item -Path Env:" + StateVariable + ", Env:" + InitVariable + " -ErrorAction Ignore",
        "  function global:__rootdock_write([string]$kind, [int]$exit) {",
        "    try {",
        "      $rd = $global:__rootdock",
        "      $dir = (Get-Location -PSProvider FileSystem).ProviderPath",
        "      [IO.File]::WriteAllText($rd.State, \"$kind`n$($rd.Seq)`n$exit`n$dir`n.\")",
        "    } catch {}",
        "  }",
        "  function global:prompt {",
        "    $ok = $?",
        "    $code = $global:LASTEXITCODE",
        "    $rd = $global:__rootdock",
        // Programa que saiu com erro não entra em $Error; erro do próprio PowerShell entra. Assim um
        // $LASTEXITCODE antigo não é confundido com o resultado deste comando.
        "    $first = if ($Error.Count -gt 0) { $Error[0] } else { $null }",
        "    $fresh = -not [object]::ReferenceEquals($first, $rd.Error)",
        "    $rd.Error = $first",
        "    $exit = 0",
        "    if (-not $ok) { if (-not $fresh -and $code -is [int] -and $code -ne 0) { $exit = $code } else { $exit = 1 } }",
        // O RootDock espera este comando: dá tempo de a saída chegar ao terminal antes do aviso, e
        // de o aviso ser visto antes de o prompt ser desenhado.
        "    $waiting = [IO.File]::Exists($rd.State + '" + RunFlagSuffix + "')",
        "    if ($waiting) { Start-Sleep -Milliseconds " + SettleMilliseconds.ToString(CultureInfo.InvariantCulture) + " }",
        "    if ($rd.Pagers) {",
        "      foreach ($name in @($rd.Pagers.Keys)) { [Environment]::SetEnvironmentVariable($name, $rd.Pagers[$name]) }",
        "      $rd.Pagers = $null",
        "    }",
        "    $rd.Seq++",
        "    if ($rd.ReadLine) { __rootdock_write 'P' $exit } else { __rootdock_write 'p' $exit }",
        "    if ($waiting) { Start-Sleep -Milliseconds " + SettleMilliseconds.ToString(CultureInfo.InvariantCulture) + " }",
        "    $global:LASTEXITCODE = $code",
        "    if (-not $ok) { Write-Error 'rootdock' -ErrorAction Ignore }",
        "    & $rd.Prompt",
        "  }",
        "  if (Get-Module -Name PSReadLine) {",
        "    $global:__rootdock.ReadLine = $function:PSConsoleHostReadLine",
        "    function global:PSConsoleHostReadLine {",
        "      $line = & $global:__rootdock.ReadLine",
        "      if ($line -and \"$line\".Trim()) {",
        "        __rootdock_write 'C' 0",
        // Dá tempo de o RootDock ver que o comando começou antes de a saída dele aparecer.
        "        if ([IO.File]::Exists($global:__rootdock.State + '" + RunFlagSuffix + "')) {",
        // Comando do assistente: sem paginador (git log, por exemplo, ficaria esperando uma tecla). O prompt devolve como estava.
        "          $global:__rootdock.Pagers = @{ GIT_PAGER = $env:GIT_PAGER; PAGER = $env:PAGER }",
        "          $env:GIT_PAGER = 'cat'; $env:PAGER = 'cat'",
        "          Start-Sleep -Milliseconds " + SettleMilliseconds.ToString(CultureInfo.InvariantCulture),
        "        }",
        "      }",
        "      $line",
        "    }",
        "  }",
        "}",
        "",
    ]);

    /// <summary>Lê o arquivo de estado; null se está incompleto (gravação em andamento) ou não é nosso.</summary>
    public static LocalShellState? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var lines = text.Split('\n');
        if (lines.Length != 5 || lines[4] != "." || lines[0] is not ("P" or "p" or "C") || lines[3].Length == 0 ||
            !long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) ||
            !int.TryParse(lines[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exit))
        {
            return null;
        }

        return new LocalShellState(sequence, lines[0] == "C", exit, lines[3], lines[0] != "p");
    }

    /// <summary>Este shell aceita a integração?</summary>
    public static bool Supports(Sessions.LocalShellKind kind) => kind is Sessions.LocalShellKind.PowerShell or Sessions.LocalShellKind.Pwsh;
}
