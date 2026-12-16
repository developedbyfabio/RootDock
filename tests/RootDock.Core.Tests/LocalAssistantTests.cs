using System.Text;
using System.Text.Json;
using RootDock.Core.Assistant;
using RootDock.Core.LocalShell;
using RootDock.Core.MultiExec;
using RootDock.Core.Sessions;
using RootDock.Core.Sftp;

namespace RootDock.Core.Tests;

/// <summary>O assistente e o painel de arquivos numa aba de terminal local (este computador).</summary>
public sealed class LocalAssistantTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rootdock-tests", Guid.NewGuid().ToString("N"));

    public LocalAssistantTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string PowerShell => LocalShells.PowerShellPath(LocalShellKind.PowerShell);

    private string File_(string name, string content)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // ---------- estado do shell ----------

    [Fact]
    public void State_file_is_parsed_and_incomplete_writes_are_ignored()
    {
        Assert.Equal(new LocalShellState(12, false, 7, @"C:\Users\ana", true), PowerShellIntegration.Parse("P\n12\n7\nC:\\Users\\ana\n."));
        Assert.Equal(new LocalShellState(3, true, 0, @"D:\x y", true), PowerShellIntegration.Parse("C\n3\n0\nD:\\x y\n."));
        Assert.False(PowerShellIntegration.Parse("p\n1\n0\nC:\\\n.")!.StartMarks);
        Assert.Equal(-1, PowerShellIntegration.Parse("P\n1\n-1\nC:\\\n.")!.ExitCode);
        Assert.Null(PowerShellIntegration.Parse("P\n12\n7\nC:\\Users"));
        Assert.Null(PowerShellIntegration.Parse(""));
        Assert.Null(PowerShellIntegration.Parse("X\n1\n0\nC:\\\n."));
    }

    [Fact]
    public void Only_powershell_shells_take_the_integration()
    {
        Assert.True(PowerShellIntegration.Supports(LocalShellKind.PowerShell));
        Assert.True(PowerShellIntegration.Supports(LocalShellKind.Pwsh));
        Assert.False(PowerShellIntegration.Supports(LocalShellKind.Cmd));
        Assert.False(PowerShellIntegration.Supports(LocalShellKind.Wsl));
    }

    // ---------- terminal de verdade ----------

    /// <summary>Um PowerShell real atrás do ConPTY, com a integração carregada, como numa aba do RootDock.</summary>
    private sealed class LiveShell : IDisposable
    {
        private readonly ConPtyConnection _connection;
        private readonly string _state;
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();

        public LiveShell(string folder)
        {
            var init = Path.Combine(folder, "init.txt");
            _state = Path.Combine(folder, "shell.state");
            // O histórico de comandos da pessoa que roda os testes não recebe o que é digitado aqui.
            File.WriteAllText(init, "Set-PSReadLineOption -HistorySaveStyle SaveNothing\r\n" + PowerShellIntegration.Script, new UTF8Encoding(true));
            var shell = LocalShells.Resolve(LocalShellKind.PowerShell)!;
            _connection = new ConPtyConnection($"{shell.CommandLine} {PowerShellIntegration.Arguments}", folder, new Dictionary<string, string>
            {
                [PowerShellIntegration.InitVariable] = init,
                [PowerShellIntegration.StateVariable] = _state,
            });
            Visible = new PowerShellVisibleShell(text => _connection.Write(Encoding.UTF8.GetBytes(text)), Read, _state + PowerShellIntegration.RunFlagSuffix);
            _connection.DataReceived += data =>
            {
                var chars = new char[data.Length + 4];
                var count = _decoder.GetChars(data.Span, chars, flush: false);
                Visible.Feed(chars.AsSpan(0, count));
            };
        }

        public PowerShellVisibleShell Visible { get; }

        public LocalShellState? Read()
        {
            try
            {
                using var stream = new FileStream(_state, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return PowerShellIntegration.Parse(reader.ReadToEnd());
            }
            catch (IOException)
            {
                return null;
            }
        }

        public async Task StartAsync(CancellationToken ct)
        {
            await _connection.ConnectAsync(120, 30, ct);
            _connection.Start();
            for (var i = 0; i < 400 && Read() is null; i++)
            {
                await Task.Delay(50, ct);
            }

            Assert.NotNull(Read());
        }

        public void Dispose() => _connection.Dispose();
    }

    [Fact]
    public async Task Visible_powershell_reports_output_exit_code_and_folder()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_root, "sub pasta")).FullName;
        using var shell = new LiveShell(_root);
        await shell.StartAsync(Ct);
        var first = shell.Read()!;
        Assert.False(first.Busy);
        Assert.True(first.StartMarks);
        Assert.Equal(_root, first.Directory, ignoreCase: true);

        var ok = await shell.Visible.RunAsync("1..3 | ForEach-Object { \"linha $_\" }", TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, ok.ExitCode);
        Assert.Equal("linha 1\nlinha 2\nlinha 3\n", ok.Output);

        // Programa que sai com erro: vale o código dele.
        var native = await shell.Visible.RunAsync("cmd /c exit 7", TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(7, native.ExitCode);

        // Erro do próprio PowerShell depois de um programa que falhou: não repete o código antigo.
        var missing = await shell.Visible.RunAsync("comando-que-nao-existe-rootdock", TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("comando-que-nao-existe-rootdock", missing.Output);

        var moved = await shell.Visible.RunAsync("Set-Location -LiteralPath 'sub pasta'; (Get-Location).Path", TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, moved.ExitCode);
        Assert.Equal(sub, moved.Output.Trim(), ignoreCase: true);
        Assert.Equal(sub, shell.Read()!.Directory, ignoreCase: true);
    }

    [Fact]
    public async Task Visible_powershell_interrupts_a_command_that_passes_the_time_limit()
    {
        using var shell = new LiveShell(_root);
        await shell.StartAsync(Ct);

        await Assert.ThrowsAsync<TimeoutException>(() => shell.Visible.RunAsync("Start-Sleep -Seconds 60", TimeSpan.FromSeconds(2), Ct));

        // Ctrl+C devolveu o prompt: o terminal aceita o comando seguinte.
        var after = await shell.Visible.RunAsync("'de volta'", TimeSpan.FromSeconds(30), Ct);
        Assert.Equal("de volta\n", after.Output);
    }

    [Fact]
    public async Task Visible_powershell_refuses_multiline_and_missing_integration()
    {
        var none = new PowerShellVisibleShell(_ => { }, () => null, Path.Combine(_root, "x.run"));
        var busy = new PowerShellVisibleShell(_ => { }, () => new LocalShellState(4, true, 0, _root, true), Path.Combine(_root, "y.run"));

        await Assert.ThrowsAsync<VisibleShellUnavailableException>(() => none.RunAsync("a\nb", TimeSpan.FromSeconds(1), Ct));
        await Assert.ThrowsAsync<VisibleShellUnavailableException>(() => none.RunAsync("dir", TimeSpan.FromSeconds(1), Ct));
        await Assert.ThrowsAsync<VisibleShellUnavailableException>(() => busy.RunAsync("dir", TimeSpan.FromSeconds(1), Ct));
    }

    // ---------- comando por fora ----------

    [Fact]
    public async Task Hidden_command_returns_output_error_and_exit_code()
    {
        var ok = await LocalCommandRunner.RunAsync(PowerShell, "Write-Output 'ação concluída'; (Get-Location).Path", _root, TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(0, ok.ExitCode);
        var lines = ok.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("ação concluída", lines[0]);
        Assert.Equal(_root, lines[1], ignoreCase: true);

        var native = await LocalCommandRunner.RunAsync(PowerShell, "cmd /c \"echo falhou 1>&2 & exit 5\"", _root, TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(5, native.ExitCode);
        Assert.Contains("falhou", native.Error);

        var multi = await LocalCommandRunner.RunAsync(PowerShell, "$total = 0\nforeach ($n in 1..4) {\n  $total += $n\n}\n\"total=$total\"", _root, TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(0, multi.ExitCode);
        Assert.Equal("total=10", multi.Output.Trim());

        var failed = await LocalCommandRunner.RunAsync(PowerShell, "Get-Item 'Z:\\nao\\existe\\rootdock'", _root, TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(1, failed.ExitCode);
        Assert.NotEqual("", failed.Error.Trim());
    }

    [Fact]
    public async Task Hidden_command_is_killed_at_the_time_limit_and_has_no_keyboard()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => LocalCommandRunner.RunAsync(PowerShell, "Start-Sleep -Seconds 60", _root, TimeSpan.FromSeconds(2), Ct));

        // Sem teclado: quem pede uma resposta recebe erro em vez de ficar esperando para sempre.
        var asked = await LocalCommandRunner.RunAsync(PowerShell, "Read-Host 'nome'", _root, TimeSpan.FromSeconds(60), Ct);
        Assert.NotEqual(0, asked.ExitCode);
    }

    // ---------- arquivos deste computador ----------

    [Fact]
    public void Windows_paths_combine_and_go_up_to_the_drive()
    {
        var paths = PathStyle.Windows;
        Assert.Equal(@"C:\a\b", paths.Combine(@"C:\a", "b"));
        Assert.Equal(@"C:\b", paths.Combine(@"C:\", "b"));
        Assert.Equal(@"C:\a\x\y", paths.Combine(@"C:\a", "x/y"));
        Assert.Equal(@"C:\a", paths.Parent(@"C:\a\b"));
        Assert.Equal(@"C:\", paths.Parent(@"C:\a"));
        Assert.Equal(@"C:\", paths.Parent(@"C:\"));
        Assert.Equal(@"\\srv\pasta", paths.Parent(@"\\srv\pasta\x"));
        Assert.Equal(@"\\srv\pasta", paths.Parent(@"\\srv\pasta"));
        Assert.Equal("b.txt", paths.Name(@"C:\a\b.txt"));

        Assert.Equal("/a/b", PathStyle.Posix.Combine("/a", "b"));
        Assert.Equal("/", PathStyle.Posix.Parent("/a"));
    }

    [Fact]
    public async Task Local_file_system_lists_creates_renames_and_reads()
    {
        using var files = new LocalFileSystem();
        File_("a.txt", "abc");
        var hidden = File_("oculto.txt", "x");
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        await files.CreateDirectoryAsync(Path.Combine(_root, "pasta"), Ct);
        await files.CreateEmptyFileAsync(Path.Combine(_root, "novo.txt"), Ct);
        await Assert.ThrowsAsync<IOException>(() => files.CreateEmptyFileAsync(Path.Combine(_root, "novo.txt"), Ct));

        var list = await files.ListAsync(_root, Ct);
        Assert.Equal(["a.txt", "novo.txt", "oculto.txt", "pasta"], list.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.True(list.Single(e => e.Name == "pasta").IsDirectory);
        Assert.True(list.Single(e => e.Name == "oculto.txt").IsHidden);
        Assert.False(list.Single(e => e.Name == "a.txt").IsHidden);
        Assert.Equal(3, list.Single(e => e.Name == "a.txt").Size);
        Assert.StartsWith("d", list.Single(e => e.Name == "pasta").Permissions);

        await files.RenameAsync(Path.Combine(_root, "a.txt"), Path.Combine(_root, "b.txt"), Ct);
        Assert.True(await files.ExistsAsync(Path.Combine(_root, "b.txt"), Ct));
        Assert.False(await files.ExistsAsync(Path.Combine(_root, "a.txt"), Ct));
        await Assert.ThrowsAsync<IOException>(() => files.RenameAsync(Path.Combine(_root, "b.txt"), Path.Combine(_root, "novo.txt"), Ct));

        await files.WriteAllBytesAsync(Path.Combine(_root, "b.txt"), "novo conteúdo"u8.ToArray(), Ct);
        Assert.Equal("novo conteúdo", Encoding.UTF8.GetString(await files.ReadAllBytesAsync(Path.Combine(_root, "b.txt"), 1024, Ct)));
        var large = await Assert.ThrowsAsync<IOException>(() => files.ReadAllBytesAsync(Path.Combine(_root, "b.txt"), 4, Ct));
        Assert.Contains("grande demais", large.Message);

        Assert.Equal((false, 14L), await files.StatAsync(Path.Combine(_root, "b.txt"), Ct) is { } stat ? (stat.IsDirectory, stat.Size) : default);
        Assert.Null(await files.StatAsync(Path.Combine(_root, "nada"), Ct));
        Assert.True(await files.IsDirectoryAsync(Path.Combine(_root, "pasta"), Ct));
    }

    [Fact]
    public async Task Local_copy_keeps_both_files_unless_told_to_overwrite()
    {
        using var files = new LocalFileSystem();
        var source = File_("origem.txt", "dados");
        var target = Path.Combine(_root, "destino", "origem.txt");

        await files.UploadFileAsync(source, Path.Combine(_root, "copia.txt"), null, Ct);
        Assert.Equal("dados", File.ReadAllText(Path.Combine(_root, "copia.txt")));

        Assert.Equal(target, await files.DownloadFileAsync(source, target, null, Ct));
        var second = await files.DownloadFileAsync(source, target, null, Ct);
        Assert.Equal(Path.Combine(_root, "destino", "origem (1).txt"), second);
        await Assert.ThrowsAsync<IOException>(() => files.UploadFileAsync(source, source, null, Ct));
        Assert.Equal("dados", File.ReadAllText(source)); // copiar sobre si mesmo não apaga o arquivo
    }

    // ---------- busca ----------

    [Fact]
    public void Local_search_finds_text_and_skips_binaries_and_dependencies()
    {
        File_("src\\app.cs", "class App {\n    void Salvar() { }\n}\n");
        File_("src\\util.txt", "nada aqui\nSALVAR tudo\n");
        File_("node_modules\\lib\\x.cs", "void Salvar() { }\n");
        File.WriteAllBytes(Path.Combine(_root, "src", "dados.bin"), [0, 1, 2, (byte)'S', (byte)'a', (byte)'l', (byte)'v', (byte)'a', (byte)'r', 0]);
        string[] skip = [".git", "node_modules"];

        var exact = LocalFileSearch.Search("Salvar", _root, null, false, skip, 50, Ct);
        Assert.Equal([Path.Combine(_root, "src", "app.cs") + ":2:    void Salvar() { }"], exact);

        var any = LocalFileSearch.Search("salvar", _root, null, true, skip, 50, Ct);
        Assert.Equal(2, any.Count);

        var onlyText = LocalFileSearch.Search("salvar", _root, "*.txt", true, skip, 50, Ct);
        Assert.Equal([Path.Combine(_root, "src", "util.txt") + ":2:SALVAR tudo"], onlyText);

        Assert.Single(LocalFileSearch.Search("salvar", _root, null, true, skip, 1, Ct));
        Assert.Throws<IOException>(() => LocalFileSearch.Search("(", _root, null, false, skip, 50, Ct));
        Assert.Throws<IOException>(() => LocalFileSearch.Search("x", Path.Combine(_root, "nao-existe"), null, false, skip, 50, Ct));
    }

    [Fact]
    public void Local_find_matches_names_and_path_endings()
    {
        File_("app\\Http\\UserController.cs", "");
        File_("app\\Models\\User.cs", "");
        File_("config\\app.json", "");
        File_(".git\\config\\app.json", "");
        string[] skip = [".git"];

        Assert.Equal([Path.Combine(_root, "app", "Http", "UserController.cs")], LocalFileSearch.Find("*Controller.cs", _root, skip, 50, Ct));
        Assert.Equal([Path.Combine(_root, "config", "app.json")], LocalFileSearch.Find("config/*.json", _root, skip, 50, Ct));
        Assert.Equal([Path.Combine(_root, "config", "app.json")], LocalFileSearch.Find("config\\app.json", _root, skip, 50, Ct));
        Assert.Empty(LocalFileSearch.Find("*.php", _root, skip, 50, Ct));
    }

    // ---------- ferramentas ----------

    private sealed class ThisComputer(string cwd) : IAssistantHost
    {
        private readonly LocalFileSystem _files = new();

        public string Label => "este computador";

        public bool IsLocal => true;

        public string? TerminalDirectory => cwd;

        public Task<CommandResult> RunAsync(string command, string? folder, TimeSpan timeout, CancellationToken ct) =>
            LocalCommandRunner.RunAsync(PowerShell, command, folder ?? cwd, timeout, ct);

        public Task<CommandResult> QueryAsync(string command, TimeSpan timeout, CancellationToken ct) =>
            throw new InvalidOperationException("Neste computador as buscas não passam pelo shell.");

        public void Remember(string note)
        {
        }

        public string ReadTerminal(int lines) => "";

        public void TypeInTerminal(string text)
        {
        }

        public Task<byte[]> ReadFileAsync(string path, long maxBytes, CancellationToken ct) => _files.ReadAllBytesAsync(path, maxBytes, ct);

        public Task WriteFileAsync(string path, byte[] content, CancellationToken ct) => _files.WriteAllBytesAsync(path, content, ct);

        public Task<bool> ExistsAsync(string path, CancellationToken ct) => _files.ExistsAsync(path, ct);

        public async Task<IReadOnlyList<AssistantFileEntry>> ListAsync(string path, CancellationToken ct) =>
            (await _files.ListAsync(path, ct)).Select(e => new AssistantFileEntry(e.Name, e.IsDirectory, e.IsSymlink, e.Size, e.Modified, e.Permissions)).ToList();
    }

    private async Task<ToolResult> ToolAsync(string name, object input) =>
        await new AssistantTools(new ThisComputer(_root)).ExecuteAsync(new ToolCall("c1", name, JsonSerializer.SerializeToElement(input)), Ct);

    [Fact]
    public async Task Tools_work_on_windows_paths_of_this_computer()
    {
        var file = Path.Combine(_root, "notas.txt");

        var created = await ToolAsync(AssistantTools.WriteFile, new { path = file, content = "um\ndois\n" });
        Assert.False(created.IsError, created.Content);
        Assert.Equal("um\r\ndois\r\n", File.ReadAllText(file)); // arquivo novo no Windows: CRLF

        var edited = await ToolAsync(AssistantTools.EditFile, new { path = file.Replace('\\', '/'), old_text = "dois", new_text = "três" });
        Assert.False(edited.IsError, edited.Content);
        Assert.Equal("um\r\ntrês\r\n", File.ReadAllText(file));

        var read = await ToolAsync(AssistantTools.ReadFile, new { path = file });
        Assert.Equal("1\tum\n2\ttrês\n3\t\n", read.Content);

        var listed = await ToolAsync(AssistantTools.ListDirectory, new { path = _root });
        Assert.Contains("arquivo\t", listed.Content);
        Assert.Contains("notas.txt", listed.Content);

        var searched = await ToolAsync(AssistantTools.SearchFiles, new { pattern = "tr.s", path = _root });
        Assert.Equal(file + ":2:três", searched.Content);

        var found = await ToolAsync(AssistantTools.FindFiles, new { pattern = "*.txt", path = _root });
        Assert.Equal(file, found.Content);

        var ran = await ToolAsync(AssistantTools.RunCommand, new { command = "(Get-Content -LiteralPath notas.txt).Count" });
        Assert.Equal("2\n[código de retorno: 0]", ran.Content);
    }

    [Fact]
    public async Task Tools_refuse_linux_and_relative_paths_on_this_computer()
    {
        foreach (var path in (string[])["/etc/hosts", "notas.txt", "..\\x.txt"])
        {
            var result = await ToolAsync(AssistantTools.ReadFile, new { path });
            Assert.True(result.IsError);
            Assert.Contains("caminho absoluto do Windows", result.Content);
        }
    }

    // ---------- o que o console do Windows manda para a tela ----------

    [Fact]
    public void Terminal_text_follows_the_windows_console_redraw_of_the_typed_line()
    {
        // O console redesenha a linha digitada voltando à coluna do começo dela.
        var raw = "PS C:\\Windows> \u001b[93mGet-Chil\u001b[m\u001b[3;16H\u001b[93mGet-ChildItem\u001b[m C:\\\r\nsaida\r\n";
        Assert.Equal("PS C:\\Windows> Get-ChildItem C:\\\nsaida", TerminalText.Tail(raw, 10));

        // Apagar N caracteres e andar N colunas.
        Assert.Equal("PS>    x", TerminalText.Tail("PS> abc\u001b[1;5H\u001b[3X\u001b[3Cx", 10));
    }
}
